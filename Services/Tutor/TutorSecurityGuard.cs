using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using QuizApi.Models;

namespace QuizApi.Services.Tutor
{
    public sealed record TutorAccessCheckResult(
        bool Allowed,
        int? UserId,
        string? Username,
        bool IsAdmin,
        int HttpStatusCode = StatusCodes.Status200OK,
        string? ErrorCode = null,
        string? ErrorMessage = null,
        int? ActiveResultId = null,
        int? ActiveExamId = null,
        ActiveUserAiTurn? ActiveTurn = null);

    public sealed record TutorVisibleExamSummary(
        int ExamId,
        string? Title,
        string? Category);

    public sealed class UserExamAiGateLockHandle : IAsyncDisposable
    {
        private readonly SemaphoreSlim? _semaphore;
        private int _disposed;

        public bool Acquired { get; }
        public string LockName { get; }

        public UserExamAiGateLockHandle(string lockName, bool acquired, SemaphoreSlim? semaphore = null)
        {
            LockName = lockName;
            Acquired = acquired;
            _semaphore = semaphore;
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0 && Acquired && _semaphore != null)
            {
                _semaphore.Release();
            }
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>
    /// Cổng khóa tuần tự hóa ngắn hạn theo UserId (Lớp 1 chống TOCTOU giữa StartExam và AI học viên).
    /// Dùng sp_getapplock (@LockOwner='Transaction') trên SQL Server và SemaphoreSlim trên SQLite/InMemory.
    /// KHÔNG BAO GIỜ giữ khóa này trong lúc gọi LLM.
    /// </summary>
    public static class UserExamAiGateLock
    {
        public const int DefaultTimeoutMs = 2000;
        private static readonly ConcurrentDictionary<int, SemaphoreSlim> InProcessLocks = new();

        public static string BuildLockName(int userId) => $"quizchat_user_exam_gate_{userId}";

        public static async Task<UserExamAiGateLockHandle> AcquireAsync(
            QuizDbContext context,
            IDbContextTransaction? transaction,
            int userId,
            int timeoutMs = DefaultTimeoutMs,
            CancellationToken cancellationToken = default)
        {
            var lockName = BuildLockName(userId);
            if (userId <= 0)
            {
                return new UserExamAiGateLockHandle(lockName, acquired: false);
            }

            if (context.Database.IsSqlServer())
            {
                if (transaction == null)
                {
                    throw new InvalidOperationException("UserExamAiGateLock requires an active transaction on SQL Server.");
                }

                var dbConn = context.Database.GetDbConnection();
                await using var cmd = dbConn.CreateCommand();
                cmd.Transaction = transaction.GetDbTransaction();
                cmd.CommandText = @"
                    DECLARE @res INT;
                    EXEC @res = sp_getapplock
                        @Resource = @LockResource,
                        @LockMode = N'Exclusive',
                        @LockOwner = N'Transaction',
                        @LockTimeout = @LockTimeoutMs;
                    SELECT @res;";

                var resParam = cmd.CreateParameter();
                resParam.ParameterName = "@LockResource";
                resParam.Value = lockName;
                cmd.Parameters.Add(resParam);

                var timeoutParam = cmd.CreateParameter();
                timeoutParam.ParameterName = "@LockTimeoutMs";
                timeoutParam.Value = Math.Max(0, timeoutMs);
                cmd.Parameters.Add(timeoutParam);

                var scalar = await cmd.ExecuteScalarAsync(cancellationToken);
                var lockResult = Convert.ToInt32(scalar);
                return new UserExamAiGateLockHandle(lockName, acquired: lockResult >= 0, semaphore: null);
            }

            var sem = InProcessLocks.GetOrAdd(userId, _ => new SemaphoreSlim(1, 1));
            bool entered = await sem.WaitAsync(Math.Max(0, timeoutMs), cancellationToken);
            return new UserExamAiGateLockHandle(lockName, acquired: entered, semaphore: entered ? sem : null);
        }
    }

    /// <summary>
    /// Tập trung kiểm soát bảo mật & chống gian lận cho toàn bộ phân hệ AI học viên:
    /// 1) Xác thực Users.IsActive và quyền Admin 100% từ Database (không nâng quyền từ JWT claim cũ).
    /// 2) Chặn In_Progress fail-closed có lazy-finalize phiên đã quá GraceEndTime & đồng bộ UserExamAiGateLock + ActiveUserAiRegistry.
    /// 3) Lọc RBAC đề thi Published/Public/Assigned(Open) bằng đúng 2 truy vấn, 0 N+1.
    /// </summary>
    public sealed class TutorSecurityGuard
    {
        public const string UnauthorizedCode = "UNAUTHORIZED";
        public const string AccountInactiveCode = "ACCOUNT_INACTIVE";
        public const string ExamInProgressCode = "EXAM_IN_PROGRESS";
        public const string ExamSessionStateInvalidCode = "EXAM_SESSION_STATE_INVALID";
        public const string AiProviderBusyCode = "AI_PROVIDER_BUSY";
        public const string ResultNotFoundCode = "RESULT_NOT_FOUND";

        public const string ExamInProgressMessage =
            "Bạn đang có bài thi chưa hoàn thành nên tạm thời không thể sử dụng Gia sư AI. Vui lòng hoàn tất hoặc nộp bài thi trước.";

        public const string AccountInactiveMessage =
            "Tài khoản không tồn tại hoặc đã bị vô hiệu hóa.";

        public const string ExamSessionStateInvalidMessage =
            "Không thể xác minh trạng thái phiên thi đang mở. Vui lòng kiểm tra lại bài thi hoặc liên hệ quản trị viên.";

        private static readonly TimeSpan StaleInvalidSessionThreshold = TimeSpan.FromHours(24);

        private readonly QuizDbContext _context;
        private readonly ExamSessionFinalizationService? _finalizationService;
        private readonly ActiveUserAiRegistry? _activeUserAiRegistry;
        private readonly ILogger<TutorSecurityGuard> _logger;

        public TutorSecurityGuard(
            QuizDbContext context,
            ExamSessionFinalizationService? finalizationService = null,
            ActiveUserAiRegistry? activeUserAiRegistry = null,
            ILogger<TutorSecurityGuard>? logger = null)
        {
            _context = context;
            _finalizationService = finalizationService;
            _activeUserAiRegistry = activeUserAiRegistry;
            _logger = logger ?? NullLogger<TutorSecurityGuard>.Instance;
        }

        public async Task<TutorAccessCheckResult> ValidateStudentAiAccessAsync(
            ClaimsPrincipal? user,
            bool blockWhenExamInProgress,
            CancellationToken ct = default,
            bool registerActiveTurn = false)
        {
            int? parsedUserId = null;
            var idClaim = user?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (int.TryParse(idClaim, out int uid) && uid > 0)
            {
                parsedUserId = uid;
            }

            var identityName = user?.Identity?.Name?.Trim();
            if (!parsedUserId.HasValue && string.IsNullOrWhiteSpace(identityName))
            {
                return new TutorAccessCheckResult(
                    Allowed: false,
                    UserId: null,
                    Username: null,
                    IsAdmin: false,
                    HttpStatusCode: StatusCodes.Status401Unauthorized,
                    ErrorCode: UnauthorizedCode,
                    ErrorMessage: "Thông tin xác thực không hợp lệ.");
            }

            // Nguồn sự thật duy nhất về IsActive và Role là bảng Users trong Database
            var userEntity = parsedUserId.HasValue
                ? await _context.Users
                    .AsNoTracking()
                    .FirstOrDefaultAsync(u => u.UserId == parsedUserId.Value, ct)
                : await _context.Users
                    .AsNoTracking()
                    .FirstOrDefaultAsync(u => u.Username == identityName, ct);

            if (userEntity == null || userEntity.IsActive != true)
            {
                return new TutorAccessCheckResult(
                    Allowed: false,
                    UserId: userEntity?.UserId ?? parsedUserId,
                    Username: userEntity?.Username ?? identityName,
                    IsAdmin: false,
                    HttpStatusCode: StatusCodes.Status403Forbidden,
                    ErrorCode: AccountInactiveCode,
                    ErrorMessage: AccountInactiveMessage);
            }

            var resolvedUsername = !string.IsNullOrWhiteSpace(userEntity.Username)
                ? userEntity.Username.Trim()
                : identityName;

            if (string.IsNullOrWhiteSpace(resolvedUsername))
            {
                return new TutorAccessCheckResult(
                    Allowed: false,
                    UserId: userEntity.UserId,
                    Username: null,
                    IsAdmin: false,
                    HttpStatusCode: StatusCodes.Status401Unauthorized,
                    ErrorCode: UnauthorizedCode,
                    ErrorMessage: "Thông tin xác thực không hợp lệ.");
            }

            // Quyền Admin CHỈ đọc từ Users.Role trong DB (tuyệt đối không dùng || user.IsInRole("Admin"))
            bool isAdmin = string.Equals(userEntity.Role, "Admin", StringComparison.OrdinalIgnoreCase);

            if (!blockWhenExamInProgress)
            {
                return new TutorAccessCheckResult(
                    Allowed: true,
                    UserId: userEntity.UserId,
                    Username: resolvedUsername,
                    IsAdmin: isAdmin);
            }

            // Kiểm tra phiên In_Progress bên trong cổng khóa ngắn hạn UserExamAiGateLock (tối đa 2 vòng nếu cần lazy-finalize)
            for (int pass = 1; pass <= 2; pass++)
            {
                List<int> expiredToFinalize;
                DateTime evaluationNow;

                bool useTx = _context.Database.IsRelational() && _context.Database.CurrentTransaction == null;
                IDbContextTransaction? tx = useTx
                    ? await _context.Database.BeginTransactionAsync(ct)
                    : null;

                try
                {
                    await using var gateLock = await UserExamAiGateLock.AcquireAsync(
                        _context,
                        tx,
                        userEntity.UserId,
                        UserExamAiGateLock.DefaultTimeoutMs,
                        ct);

                    if (!gateLock.Acquired)
                    {
                        if (tx != null) await tx.RollbackAsync(ct);
                        return new TutorAccessCheckResult(
                            Allowed: false,
                            UserId: userEntity.UserId,
                            Username: resolvedUsername,
                            IsAdmin: isAdmin,
                            HttpStatusCode: StatusCodes.Status503ServiceUnavailable,
                            ErrorCode: AiProviderBusyCode,
                            ErrorMessage: "Hệ thống đang xử lý trạng thái bài thi của bạn. Vui lòng thử lại sau ít giây.");
                    }

                    evaluationNow = AppTimeHelper.NowVietnam();
                    var eval = await EvaluateInProgressSessionsAsync(userEntity.UserId, evaluationNow, ct);

                    if (eval.BlockingResult != null)
                    {
                        if (tx != null) await tx.RollbackAsync(ct);
                        return eval.BlockingResult with
                        {
                            UserId = userEntity.UserId,
                            Username = resolvedUsername,
                            IsAdmin = isAdmin
                        };
                    }

                    expiredToFinalize = eval.ExpiredResultIds;

                    // Nếu không còn phiên quá hạn cần chốt, hoặc đã chạy vòng 2 (hoặc không có finalizationService):
                    // đăng ký ActiveTurn ngay trong lúc vẫn đang giữ GateLock rồi nhả GateLock trước khi gọi LLM.
                    if (expiredToFinalize.Count == 0 || pass == 2 || _finalizationService == null)
                    {
                        ActiveUserAiTurn? activeTurn = registerActiveTurn && _activeUserAiRegistry != null
                            ? _activeUserAiRegistry.Register(userEntity.UserId)
                            : null;

                        if (tx != null) await tx.CommitAsync(ct);

                        return new TutorAccessCheckResult(
                            Allowed: true,
                            UserId: userEntity.UserId,
                            Username: resolvedUsername,
                            IsAdmin: isAdmin,
                            ActiveTurn: activeTurn);
                    }

                    if (tx != null) await tx.CommitAsync(ct);
                }
                finally
                {
                    if (tx != null)
                    {
                        await tx.DisposeAsync();
                    }
                }

                // Chốt thụ động các phiên đã quá GraceEndTime BÊN NGOÀI GateLock để tránh giữ khóa chồng chéo / nested transaction
                foreach (var expiredResultId in expiredToFinalize)
                {
                    try
                    {
                        await _finalizationService!.TryFinalizeExpiredSessionAsync(
                            expiredResultId,
                            expectedUserId: userEntity.UserId,
                            nowOverride: evaluationNow,
                            cancellationToken: ct);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(
                            "Lazy finalization failed for expired ResultId={ResultId}, UserId={UserId} ({ErrorType}).",
                            expiredResultId,
                            userEntity.UserId,
                            ex.GetType().Name);
                    }
                }
            }

            // Không thể xảy ra theo luồng vòng lặp trên, nhưng giữ fail-closed an toàn
            return new TutorAccessCheckResult(
                Allowed: false,
                UserId: userEntity.UserId,
                Username: resolvedUsername,
                IsAdmin: isAdmin,
                HttpStatusCode: StatusCodes.Status503ServiceUnavailable,
                ErrorCode: ExamSessionStateInvalidCode,
                ErrorMessage: ExamSessionStateInvalidMessage);
        }

        /// <summary>
        /// Chốt kiểm tra DB cuối cùng trước khi lưu/trả kết quả non-stream (Tutor, AskAiWrongQuestion),
        /// ngăn đua micro-second giữa StartExam commit và bước ghi response.
        /// </summary>
        public async Task<TutorAccessCheckResult> CheckActiveInProgressFinalAsync(
            int userId,
            CancellationToken ct = default)
        {
            if (userId <= 0)
            {
                return new TutorAccessCheckResult(
                    Allowed: false,
                    UserId: null,
                    Username: null,
                    IsAdmin: false,
                    HttpStatusCode: StatusCodes.Status401Unauthorized,
                    ErrorCode: UnauthorizedCode,
                    ErrorMessage: "Thông tin xác thực không hợp lệ.");
            }

            var eval = await EvaluateInProgressSessionsAsync(userId, AppTimeHelper.NowVietnam(), ct);
            if (eval.BlockingResult != null)
            {
                return eval.BlockingResult with { UserId = userId };
            }

            return new TutorAccessCheckResult(
                Allowed: true,
                UserId: userId,
                Username: null,
                IsAdmin: false);
        }

        /// <summary>
        /// Lọc danh mục đề thi chưa làm cho Gia sư AI:
        /// - Admin (từ DB): 1 truy vấn Published chưa làm.
        /// - Học viên: đúng 2 truy vấn SQL (0 N+1), chỉ giữ Public và Assigned đang Open theo ExamAssignmentQueryHelper.AggregateForUser.
        /// </summary>
        public async Task<List<TutorVisibleExamSummary>> GetVisibleUnattemptedExamsForTutorAsync(
            int userId,
            bool isAdmin,
            IReadOnlySet<int> excludedExamIds,
            int maxCount,
            CancellationToken ct = default)
        {
            if (maxCount <= 0)
            {
                return new List<TutorVisibleExamSummary>();
            }

            if (isAdmin)
            {
                return await _context.Exams
                    .AsNoTracking()
                    .Where(e => e.Status == "Published" && !excludedExamIds.Contains(e.ExamId))
                    .OrderByDescending(e => e.ExamId)
                    .Take(maxCount)
                    .Select(e => new TutorVisibleExamSummary(e.ExamId, e.Title, e.Category))
                    .ToListAsync(ct);
            }

            // Truy vấn 1 (nguồn duy nhất cho quyền Assigned)
            var activeAssignments = await (
                from rec in _context.ExamAssignmentRecipients.AsNoTracking()
                join asg in _context.ExamAssignments.AsNoTracking() on rec.AssignmentId equals asg.AssignmentId
                where rec.UserId == userId && rec.IsActive && asg.IsActive
                select asg
            ).ToListAsync(ct);

            var assignmentsByExamId = activeAssignments
                .GroupBy(a => a.ExamId)
                .ToDictionary(g => g.Key, g => g.ToList());
            var candidateAssignedExamIds = assignmentsByExamId.Keys.ToHashSet();

            // Truy vấn 2: lấy ứng viên Exams Public hoặc Assigned thuộc tập được giao active
            var candidateExams = await _context.Exams
                .AsNoTracking()
                .Where(e => e.Status == "Published"
                            && !excludedExamIds.Contains(e.ExamId)
                            && (string.IsNullOrEmpty(e.AccessMode)
                                || e.AccessMode == "Public"
                                || (e.AccessMode == "Assigned" && candidateAssignedExamIds.Contains(e.ExamId))))
                .Select(e => new
                {
                    e.ExamId,
                    e.Title,
                    e.Category,
                    e.AccessMode,
                    e.TimeLimit
                })
                .ToListAsync(ct);

            var now = AppTimeHelper.NowVietnam();
            var visible = new List<TutorVisibleExamSummary>(Math.Min(maxCount, candidateExams.Count));

            foreach (var exam in candidateExams.OrderByDescending(e => e.ExamId))
            {
                bool isAssigned = string.Equals(exam.AccessMode, "Assigned", StringComparison.OrdinalIgnoreCase);
                if (!isAssigned)
                {
                    visible.Add(new TutorVisibleExamSummary(exam.ExamId, exam.Title, exam.Category));
                }
                else if (assignmentsByExamId.TryGetValue(exam.ExamId, out var examAssignments))
                {
                    var aggregated = ExamAssignmentQueryHelper.AggregateForUser(examAssignments, exam.TimeLimit, now);
                    if (string.Equals(aggregated.AvailabilityStatus, "Open", StringComparison.Ordinal))
                    {
                        visible.Add(new TutorVisibleExamSummary(exam.ExamId, exam.Title, exam.Category));
                    }
                }

                if (visible.Count >= maxCount)
                {
                    break;
                }
            }

            return visible;
        }

        public static object BuildErrorPayload(TutorAccessCheckResult check)
        {
            if (check.ActiveResultId.HasValue || check.ActiveExamId.HasValue)
            {
                return new
                {
                    message = check.ErrorMessage,
                    code = check.ErrorCode,
                    resultId = check.ActiveResultId,
                    examId = check.ActiveExamId
                };
            }

            return new
            {
                message = check.ErrorMessage,
                code = check.ErrorCode
            };
        }

        public static object BuildExamInterruptedPayload(int? resultId, int? examId)
        {
            if (resultId.HasValue || examId.HasValue)
            {
                return new
                {
                    message = ExamInProgressMessage,
                    code = ExamInProgressCode,
                    resultId,
                    examId
                };
            }

            return new
            {
                message = ExamInProgressMessage,
                code = ExamInProgressCode
            };
        }

        private async Task<(TutorAccessCheckResult? BlockingResult, List<int> ExpiredResultIds)> EvaluateInProgressSessionsAsync(
            int userId,
            DateTime now,
            CancellationToken ct)
        {
            var inProgressSessions = await _context.ExamResults
                .AsNoTracking()
                .Where(r => r.UserId == userId && r.Status == "In_Progress")
                .OrderByDescending(r => r.StartTime)
                .ThenByDescending(r => r.ResultId)
                .ToListAsync(ct);

            if (inProgressSessions.Count == 0)
            {
                return (null, new List<int>());
            }

            var examIdsNeedingTimeLimit = inProgressSessions
                .Where(r => !r.EffectiveDeadline.HasValue && !r.TimeLimitMinutes.HasValue)
                .Select(r => r.ExamId)
                .Distinct()
                .ToList();

            var examStubs = examIdsNeedingTimeLimit.Count > 0
                ? await _context.Exams
                    .AsNoTracking()
                    .Where(e => examIdsNeedingTimeLimit.Contains(e.ExamId))
                    .Select(e => new { e.ExamId, e.TimeLimit })
                    .ToDictionaryAsync(e => e.ExamId, e => new Exam { ExamId = e.ExamId, TimeLimit = e.TimeLimit }, ct)
                : new Dictionary<int, Exam>();

            var expiredIds = new List<int>();
            foreach (var session in inProgressSessions)
            {
                examStubs.TryGetValue(session.ExamId, out var examStub);
                if (ExamTimingHelper.TryGetEffectiveEndAndGraceTime(session, examStub, out _, out var graceEndTime))
                {
                    if (now <= graceEndTime)
                    {
                        // Trường hợp 1: Còn hạn hoặc trong GracePeriod -> chặn ngay 403 EXAM_IN_PROGRESS
                        var blocking = new TutorAccessCheckResult(
                            Allowed: false,
                            UserId: userId,
                            Username: null,
                            IsAdmin: false,
                            HttpStatusCode: StatusCodes.Status403Forbidden,
                            ErrorCode: ExamInProgressCode,
                            ErrorMessage: ExamInProgressMessage,
                            ActiveResultId: session.ResultId,
                            ActiveExamId: session.ExamId);
                        return (blocking, expiredIds);
                    }

                    // Trường hợp 2: Đã quá GraceEndTime -> chốt thụ động sang Expired
                    expiredIds.Add(session.ResultId);
                }
                else
                {
                    // Trường hợp 3: Không tính được thời gian -> KHÔNG fail-open
                    if (session.StartTime.HasValue && (now - session.StartTime.Value) > StaleInvalidSessionThreshold)
                    {
                        _logger.LogWarning(
                            "Ignoring stale invalid In_Progress session (>24h) ResultId={ResultId}, UserId={UserId}.",
                            session.ResultId,
                            userId);
                        continue;
                    }

                    _logger.LogError(
                        "Cannot verify effective end/grace time for In_Progress session ResultId={ResultId}, UserId={UserId}. Blocking fail-closed.",
                        session.ResultId,
                        userId);

                    var invalidBlocking = new TutorAccessCheckResult(
                        Allowed: false,
                        UserId: userId,
                        Username: null,
                        IsAdmin: false,
                        HttpStatusCode: StatusCodes.Status503ServiceUnavailable,
                        ErrorCode: ExamSessionStateInvalidCode,
                        ErrorMessage: ExamSessionStateInvalidMessage,
                        ActiveResultId: session.ResultId,
                        ActiveExamId: session.ExamId);
                    return (invalidBlocking, expiredIds);
                }
            }

            return (null, expiredIds);
        }
    }
}
