using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using QuizApi.Models;
using QuizApi.Services;
using QuizApi.Services.ExamAssistant;
using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using BCrypt.Net;
namespace QuizApi.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    [Authorize(Roles = "Admin")]
    public class UsersController : ControllerBase
    {
        private static readonly SemaphoreSlim _excelCommitLock = new(1, 1);
        internal static SemaphoreSlim ExcelCommitLockForTesting => _excelCommitLock;
        internal static TimeSpan CommitLockTimeout { get; set; } = TimeSpan.FromSeconds(15);
        internal static TimeSpan SqlAppLockTimeout { get; set; } = TimeSpan.FromSeconds(15);

        private static readonly HashSet<string> AllowedExcelContentTypes = new(StringComparer.OrdinalIgnoreCase)
        {
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            "application/octet-stream",
            "application/zip",
            "application/x-zip-compressed"
        };

        private readonly QuizDbContext _context;
        private readonly ILogger<UsersController> _logger;
        private readonly ExamAssignmentSyncService _syncService;

        public UsersController(QuizDbContext context)
            : this(context, NullLogger<UsersController>.Instance, null)
        {
        }

        [ActivatorUtilitiesConstructor]
        public UsersController(QuizDbContext context, ILogger<UsersController> logger, ExamAssignmentSyncService? syncService = null)
        {
            _context = context;
            _logger = logger ?? NullLogger<UsersController>.Instance;
            _syncService = syncService ?? new ExamAssignmentSyncService(context);
        }

        private async Task<int?> ResolveCurrentAdminUserIdAsync()
        {
            var idClaim = User?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (int.TryParse(idClaim, out int userId) && userId > 0)
            {
                bool exists = await _context.Users.AsNoTracking().AnyAsync(u => u.UserId == userId);
                if (exists) return userId;
            }

            var username = User?.Identity?.Name;
            if (!string.IsNullOrWhiteSpace(username))
            {
                var user = await _context.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Username == username);
                if (user != null) return user.UserId;
            }

            return null;
        }

        [HttpGet]
        public async Task<ActionResult<IEnumerable<object>>> GetUsers()
        {
            return await _context.Users
                .Select(u => new {
                    u.UserId,
                    u.Username,
                    u.FullName,
                    u.Email,
                    u.Role,
                    IsActive = u.IsActive == true,
                    u.CreatedAt
                })
                .ToListAsync();
        }

        [HttpGet("{id}")]
        public async Task<ActionResult<object>> GetUser(int id)
        {
            var user = await _context.Users
                .Select(u => new {
                    u.UserId,
                    u.Username,
                    u.FullName,
                    u.Email,
                    u.Role,
                    IsActive = u.IsActive == true,
                    u.CreatedAt
                })
                .FirstOrDefaultAsync(u => u.UserId == id);

            if (user == null) return NotFound();
            return user;
        }

        [HttpPost]
        public async Task<ActionResult<User>> CreateUser(User user)
        {
            user.Username = user.Username?.Trim();
            user.FullName = user.FullName?.Trim();
            user.Email = user.Email?.Trim();

            if (string.IsNullOrWhiteSpace(user.Username))
                return BadRequest(new { message = "Username is required" });

            if (await _context.Users.AnyAsync(u => u.Username != null && u.Username.ToLower() == user.Username.ToLower()))
                return BadRequest(new { message = "Username already exists" });

            string rawPassWord= string.IsNullOrEmpty(user.PasswordHash) ? "123456" : user.PasswordHash;
            user.PasswordHash = BCrypt.Net.BCrypt.HashPassword(rawPassWord);
            user.IsActive ??= true;
            
            user.CreatedAt = System.DateTime.Now;
            try
            {
                _context.Users.Add(user);
                await _context.SaveChangesAsync();
            }
            catch (DbUpdateException ex)
            {
                return BadRequest(new { message = "Không thể tạo người dùng. Có thể username hoặc dữ liệu bị trùng/không hợp lệ.", error = ex.InnerException?.Message ?? ex.Message });
            }

            return CreatedAtAction(nameof(GetUser), new { id = user.UserId }, user);
        }

        [HttpPut("{id}")]
        public async Task<IActionResult> UpdateUser(int id, User user)
        {
            if (id != user.UserId) return BadRequest();

            var adminId = await ResolveCurrentAdminUserIdAsync();

            for (int attempt = 1; attempt <= ExamAssignmentSyncService.MaxConcurrencyAttempts; attempt++)
            {
                var now = AppTimeHelper.NowVietnam();
                await using var transaction = await _context.Database.BeginTransactionAsync();
                try
                {
                    var existing = await _context.Users.FindAsync(id);
                    if (existing == null)
                    {
                        await transaction.RollbackAsync();
                        return NotFound();
                    }

                    bool wasActive = existing.IsActive == true;
                    bool nextActive = user.IsActive ?? wasActive;

                    user.FullName = user.FullName?.Trim();
                    user.Email = user.Email?.Trim();

                    existing.FullName = user.FullName;
                    existing.Email = user.Email;
                    existing.Role = user.Role;
                    if (!string.IsNullOrEmpty(user.PasswordHash))
                        existing.PasswordHash = BCrypt.Net.BCrypt.HashPassword(user.PasswordHash);
                    if (user.IsActive.HasValue)
                        existing.IsActive = user.IsActive;

                    await _context.SaveChangesAsync();

                    // Đồng bộ quyền nhận đề khi thay đổi trạng thái kích hoạt tài khoản (Section 4.4.B mục 7)
                    if (wasActive && !nextActive)
                    {
                        await _syncService.RevokeActiveRecipientsForDeactivatedUserAsync(id, adminId, now);
                    }
                    else if (!wasActive && nextActive && string.Equals(existing.Role, "User", StringComparison.OrdinalIgnoreCase))
                    {
                        await _syncService.SyncAssignmentsForReactivatedUserAsync(id, adminId, now);
                    }

                    await transaction.CommitAsync();
                    return NoContent();
                }
                catch (DbUpdateConcurrencyException)
                {
                    await transaction.RollbackAsync();
                    if (!UserExists(id)) return NotFound();
                    throw;
                }
                catch (Exception ex) when (attempt < ExamAssignmentSyncService.MaxConcurrencyAttempts && ExamAssignmentSyncService.IsRetryableConcurrencyException(ex))
                {
                    await transaction.RollbackAsync();
                    _context.ChangeTracker.Clear();
                    await Task.Delay(Random.Shared.Next(20, 51));
                }
                catch (DbUpdateException ex)
                {
                    await transaction.RollbackAsync();
                    return BadRequest(new { message = "Không thể cập nhật người dùng. Dữ liệu không hợp lệ.", error = ex.InnerException?.Message ?? ex.Message });
                }
                catch
                {
                    await transaction.RollbackAsync();
                    throw;
                }
            }

            return StatusCode(500, new { message = "Không thể cập nhật người dùng do xung đột đồng thời. Vui lòng thử lại." });
        }

        [HttpDelete("{id}")]
        public async Task<IActionResult> DeleteUser(int id)
        {
            var user = await _context.Users.FindAsync(id);
            if (user == null) return NotFound();

            // Quy tắc 4.4.B mục 7: chặn 409 Conflict nếu user có bất kỳ lịch sử/tham chiếu NO ACTION mới nào
            bool hasNoActionReferences =
                await _context.StudentGroups.AsNoTracking().AnyAsync(g => g.CreatedBy == id || g.DeletedBy == id)
                || await _context.StudentGroupMembers.AsNoTracking().AnyAsync(m => m.UserId == id || m.AddedBy == id || m.RemovedBy == id)
                || await _context.ExamAssignments.AsNoTracking().AnyAsync(a => a.CreatedBy == id || a.CancelledBy == id)
                || await _context.ExamAssignmentTargets.AsNoTracking().AnyAsync(t => t.UserId == id)
                || await _context.ExamAssignmentRecipients.AsNoTracking().AnyAsync(r => r.UserId == id)
                || await _context.ExamAssignmentRecipientHistory.AsNoTracking().AnyAsync(h => h.ChangedBy == id)
                || await _context.ExamResultAssignmentLinks.AsNoTracking()
                    .AnyAsync(l => _context.ExamResults.Any(r => r.ResultId == l.ResultId && r.UserId == id));

            if (hasNoActionReferences)
            {
                return Conflict(new
                {
                    message = "Không thể xóa vĩnh viễn tài khoản vì đã phát sinh lịch sử nhóm học viên hoặc giao đề thi. Vui lòng vô hiệu hóa tài khoản (IsActive = false) thay vì xóa.",
                    code = "USER_HAS_ASSIGNMENT_HISTORY"
                });
            }

            await using var transaction = await _context.Database.BeginTransactionAsync();
            try
            {
                // Xóa dữ liệu phụ thuộc có FK ON DELETE NO ACTION trước khi xóa User
                await _context.WrongQuestionProgress
                    .Where(p => p.UserId == id)
                    .ExecuteDeleteAsync();

                await _context.UserAnswers
                    .Where(a => _context.ExamResults.Any(r => r.UserId == id && r.ResultId == a.ResultId))
                    .ExecuteDeleteAsync();

                await _context.ExamSnapshotQuestions
                    .Where(s => _context.ExamResults.Any(r => r.UserId == id && r.ResultId == s.ResultId))
                    .ExecuteDeleteAsync();

                await _context.ExamResults
                    .Where(r => r.UserId == id)
                    .ExecuteDeleteAsync();

                await _context.Exams
                    .Where(e => e.ApprovedBy == id)
                    .ExecuteUpdateAsync(s => s.SetProperty(e => e.ApprovedBy, (int?)null));

                await _context.Notifications
                    .Where(n => n.UserId == id)
                    .ExecuteDeleteAsync();

                if (!string.IsNullOrWhiteSpace(user.Username))
                {
                    await _context.ChatMessages
                        .Where(m => m.Username == user.Username)
                        .ExecuteDeleteAsync();
                }

                _context.Users.Remove(user);
                await _context.SaveChangesAsync();

                await transaction.CommitAsync();
                return NoContent();
            }
            catch (DbUpdateException ex)
            {
                await transaction.RollbackAsync();
                return BadRequest(new
                {
                    message = "Không thể xóa người dùng do dữ liệu ràng buộc liên quan.",
                    error = ex.InnerException?.Message ?? ex.Message
                });
            }
        }

        [HttpGet("{id}/history")]
        public async Task<ActionResult<IEnumerable<object>>> GetUserHistory(int id)
        {
            var rawHistory = await _context.ExamResults
                .AsNoTracking()
                .Where(r => r.UserId == id && (r.Status == "Submitted" || r.Status == "Expired"))
                .Join(_context.Exams.AsNoTracking(),
                    r => r.ExamId,
                    e => e.ExamId,
                    (r, e) => new
                    {
                        r.ResultId,
                        e.Title,
                        r.Score,
                        ExamTotalScore = e.TotalScore,
                        r.StartTime,
                        r.SubmitTime,
                        r.Status,
                        r.Percentage,
                        r.ScoringVersion,
                        r.SnapshotVersion,
                        r.CorrectAnswers,
                        r.TotalQuestions,
                        Duration = r.SubmitTime != null && r.StartTime != null ? (r.SubmitTime - r.StartTime) : null
                    })
                .OrderByDescending(r => r.SubmitTime)
                .ToListAsync();

            return Ok(rawHistory.Select(h =>
            {
                var metrics = ScoringVersionHelper.ResolveResultMetrics(
                    h.Status,
                    h.ScoringVersion,
                    h.Score,
                    h.Percentage,
                    h.ExamTotalScore,
                    legacyNullPassedWhenMissing: true);

                return new
                {
                    h.ResultId,
                    h.Title,
                    h.Score,
                    TotalScore = metrics.MaxScore,
                    Duration = h.Duration.HasValue ? $"{(int)System.Math.Max(0, h.Duration.Value.TotalMinutes)} phút {h.Duration.Value.Seconds} giây" : "N/A",
                    SubmitTime = h.SubmitTime?.ToString("dd/MM/yyyy HH:mm"),
                    h.Status,
                    Percentage = metrics.Percentage,
                    Passed = metrics.Passed,
                    h.ScoringVersion,
                    h.SnapshotVersion,
                    h.CorrectAnswers,
                    h.TotalQuestions
                };
            }));
        }

        [HttpGet("{id}/created-exams")]
        public async Task<ActionResult<IEnumerable<object>>> GetAdminCreatedExams(int id)
        {
            var targetUser = await _context.Users
                .AsNoTracking()
                .FirstOrDefaultAsync(u => u.UserId == id);
            if (targetUser == null)
            {
                return NotFound(new { message = "Không tìm thấy người dùng." });
            }

            var targetUsername = targetUser.Username ?? string.Empty;
            var targetUsernameLower = targetUsername.ToLower();

            var linkedExamIds = new HashSet<int>();
            if (!string.IsNullOrWhiteSpace(targetUsername))
            {
                try
                {
                    var chatMessages = await _context.ChatMessages
                        .AsNoTracking()
                        .Where(m => m.Username == targetUsername &&
                                    !string.IsNullOrEmpty(m.Metadata) &&
                                    m.Metadata.Contains("linkedExamId"))
                        .ToListAsync();

                    foreach (var msg in chatMessages)
                    {
                        var snap = DraftLockAndLinkService.TryParseDraftMessage(msg);
                        if (snap?.Metadata.LinkedExamId is int linkedId && linkedId > 0)
                        {
                            linkedExamIds.Add(linkedId);
                        }
                    }
                }
                catch (System.Data.Common.DbException)
                {
                    // Bỏ qua an toàn nếu schema kiểm thử không tạo bảng ChatMessages
                }
            }

            var createdExams = await _context.Exams
                .AsNoTracking()
                .Where(e =>
                    (e.CreatedBy != null && e.CreatedBy.ToLower() == targetUsernameLower) ||
                    linkedExamIds.Contains(e.ExamId) ||
                    (e.CreatedBy == "AI" && e.ApprovedBy == id))
                .OrderByDescending(e => e.CreatedAt)
                .ThenByDescending(e => e.ExamId)
                .ToListAsync();

            var examIds = createdExams.Select(e => e.ExamId).ToList();

            var questionCounts = examIds.Count > 0
                ? await _context.ExamQuestions
                    .AsNoTracking()
                    .Where(eq => examIds.Contains(eq.ExamId))
                    .GroupBy(eq => eq.ExamId)
                    .Select(g => new { ExamId = g.Key, Count = g.Count() })
                    .ToDictionaryAsync(x => x.ExamId, x => x.Count)
                : new Dictionary<int, int>();

            var attemptCounts = examIds.Count > 0
                ? await _context.ExamResults
                    .AsNoTracking()
                    .Where(r => examIds.Contains(r.ExamId) && (r.Status == "Submitted" || r.Status == "Expired"))
                    .GroupBy(r => r.ExamId)
                    .Select(g => new { ExamId = g.Key, Count = g.Count() })
                    .ToDictionaryAsync(x => x.ExamId, x => x.Count)
                : new Dictionary<int, int>();

            return Ok(createdExams.Select(e => new
            {
                e.ExamId,
                Title = e.Title ?? "Đề thi chưa đặt tên",
                Category = e.Category ?? "Chung",
                Level = e.Level ?? "Trung cấp",
                e.TimeLimit,
                e.TotalScore,
                Status = string.IsNullOrWhiteSpace(e.Status) ? "Draft" : e.Status,
                AccessMode = string.IsNullOrWhiteSpace(e.AccessMode) ? "Public" : e.AccessMode,
                e.CreatedBy,
                CreatedByAI = string.Equals(e.CreatedBy, "AI", StringComparison.OrdinalIgnoreCase) ||
                              linkedExamIds.Contains(e.ExamId),
                CreatedAt = e.CreatedAt?.ToString("dd/MM/yyyy HH:mm"),
                ApprovedAt = e.ApprovedAt?.ToString("dd/MM/yyyy HH:mm"),
                QuestionCount = questionCounts.TryGetValue(e.ExamId, out var qc) ? qc : 0,
                AttemptCount = attemptCounts.TryGetValue(e.ExamId, out var ac) ? ac : 0
            }));
        }

        [HttpGet("import-template")]
        public IActionResult DownloadImportTemplate()
        {
            var bytes = UserExcelHelper.GenerateImportTemplate();
            return File(
                bytes,
                "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                "MauNhapHocSinh.xlsx");
        }

        [HttpPost("import-excel/preview")]
        [RequestSizeLimit(6_291_456)]
        public async Task<IActionResult> PreviewExcelImport(
            IFormFile? file,
            [FromForm] string? defaultPassword,
            CancellationToken cancellationToken = default)
        {
            if (!ValidateUploadedExcelFile(file, out var fileError))
            {
                return BadRequest(new { message = fileError });
            }

            var defaultPwdErr = UserExcelHelper.ValidateDefaultPassword(defaultPassword);
            if (defaultPwdErr != null)
            {
                return BadRequest(new { message = defaultPwdErr });
            }

            UserExcelParseResult parsed;
            try
            {
                using var stream = file!.OpenReadStream();
                parsed = UserExcelHelper.ParseExcelWorkbook(stream, defaultPassword);
            }
            catch (Exception)
            {
                return BadRequest(new { message = "Không thể đọc file Excel. Vui lòng kiểm tra file .xlsx không bị hỏng." });
            }

            if (!string.IsNullOrWhiteSpace(parsed.HeaderError))
            {
                return Ok(new UserExcelImportPreviewResponse
                {
                    HeaderError = parsed.HeaderError,
                    TotalRows = 0,
                    Rows = new List<UserExcelImportPreviewRowDto>()
                });
            }

            var existingUsernamesList = await _context.Users
                .AsNoTracking()
                .Where(u => u.Username != null)
                .Select(u => u.Username!)
                .ToListAsync(cancellationToken);

            var existingUsernames = new HashSet<string>(existingUsernamesList, StringComparer.OrdinalIgnoreCase);

            foreach (var row in parsed.Rows)
            {
                if (string.Equals(row.Status, "valid", StringComparison.Ordinal) &&
                    existingUsernames.Contains(row.Username))
                {
                    row.Status = "duplicate_in_db";
                    row.Message = "Tên đăng nhập đã tồn tại trong hệ thống.";
                }
            }

            return Ok(new UserExcelImportPreviewResponse
            {
                HeaderError = null,
                TotalRows = parsed.TotalRows,
                ValidCount = parsed.Rows.Count(r => r.Status == "valid"),
                InvalidCount = parsed.Rows.Count(r => r.Status == "invalid"),
                DuplicateInFileCount = parsed.Rows.Count(r => r.Status == "duplicate_in_file"),
                DuplicateInDbCount = parsed.Rows.Count(r => r.Status == "duplicate_in_db"),
                Rows = parsed.Rows
            });
        }

        [HttpPost("import-excel/commit")]
        [RequestSizeLimit(6_291_456)]
        public async Task<IActionResult> CommitExcelImport(
            IFormFile? file,
            [FromForm] string? defaultPassword,
            [FromForm] int[]? selectedRowNumbers,
            CancellationToken cancellationToken = default)
        {
            if (!ValidateUploadedExcelFile(file, out var fileError))
            {
                return BadRequest(new { message = fileError });
            }

            UserExcelCommitParseResult commitParsed;
            try
            {
                using var stream = file!.OpenReadStream();
                commitParsed = UserExcelHelper.ParseForCommit(stream, defaultPassword, selectedRowNumbers);
            }
            catch (Exception)
            {
                return BadRequest(new { message = "Không thể đọc file Excel. Vui lòng kiểm tra file .xlsx không bị hỏng." });
            }

            if (!string.IsNullOrWhiteSpace(commitParsed.ErrorMessage))
            {
                return BadRequest(new { message = commitParsed.ErrorMessage });
            }

            bool semaphoreAcquired = false;
            try
            {
                semaphoreAcquired = await _excelCommitLock.WaitAsync(CommitLockTimeout, cancellationToken);
                if (!semaphoreAcquired)
                {
                    return Conflict(new { message = "Hệ thống đang xử lý một lượt import khác. Vui lòng thử lại sau giây lát." });
                }

                await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);

                if (_context.Database.IsSqlServer())
                {
                    var dbConn = _context.Database.GetDbConnection();
                    await using var lockCmd = dbConn.CreateCommand();
                    lockCmd.Transaction = transaction.GetDbTransaction();
                    lockCmd.CommandText = @"
                        DECLARE @res INT;
                        EXEC @res = sp_getapplock
                            @Resource = N'QuizApi_Users_ExcelImportCommit',
                            @LockMode = N'Exclusive',
                            @LockOwner = N'Transaction',
                            @LockTimeout = @LockTimeoutMs;
                        SELECT @res;";
                    var timeoutParam = lockCmd.CreateParameter();
                    timeoutParam.ParameterName = "@LockTimeoutMs";
                    timeoutParam.Value = Math.Max(0, (int)SqlAppLockTimeout.TotalMilliseconds);
                    lockCmd.Parameters.Add(timeoutParam);

                    var lockResult = Convert.ToInt32(await lockCmd.ExecuteScalarAsync(cancellationToken));
                    if (lockResult < 0)
                    {
                        await transaction.RollbackAsync(CancellationToken.None);
                        return Conflict(new { message = "Hệ thống đang xử lý một lượt import khác. Vui lòng thử lại sau giây lát." });
                    }
                }

                var existingUsernamesList = await _context.Users
                    .AsNoTracking()
                    .Where(u => u.Username != null)
                    .Select(u => u.Username!)
                    .ToListAsync(cancellationToken);

                var existingUsernames = new HashSet<string>(existingUsernamesList, StringComparer.OrdinalIgnoreCase);

                var createdUsers = new List<UserExcelImportCreatedItemDto>();
                var skippedUsers = new List<UserExcelImportSkippedItemDto>();
                var importTimestamp = DateTime.Now;

                foreach (var candidate in commitParsed.Candidates)
                {
                    if (existingUsernames.Contains(candidate.Username))
                    {
                        skippedUsers.Add(new UserExcelImportSkippedItemDto
                        {
                            RowNumber = candidate.RowNumber,
                            Username = candidate.Username,
                            Reason = "Tên đăng nhập đã tồn tại trong hệ thống."
                        });
                        continue;
                    }

                    var newUser = new User
                    {
                        Username = candidate.Username,
                        PasswordHash = BCrypt.Net.BCrypt.HashPassword(candidate.PlainPassword),
                        FullName = candidate.FullName,
                        Email = candidate.Email,
                        Role = "User",
                        IsActive = true,
                        CreatedAt = importTimestamp
                    };

                    var savepointName = $"sp_user_import_{candidate.RowNumber}";
                    await transaction.CreateSavepointAsync(savepointName, cancellationToken);
                    try
                    {
                        _context.Users.Add(newUser);
                        await _context.SaveChangesAsync(cancellationToken);
                        await transaction.ReleaseSavepointAsync(savepointName, cancellationToken);

                        existingUsernames.Add(candidate.Username);
                        createdUsers.Add(new UserExcelImportCreatedItemDto
                        {
                            UserId = newUser.UserId,
                            Username = newUser.Username!,
                            FullName = newUser.FullName!,
                            Email = newUser.Email,
                            Role = newUser.Role!
                        });
                    }
                    catch (DbUpdateException ex) when (IsUniqueUsernameConstraintViolation(ex))
                    {
                        await transaction.RollbackToSavepointAsync(savepointName, CancellationToken.None);
                        _context.Entry(newUser).State = EntityState.Detached;

                        if (!await IsTransactionUsableAsync(transaction, cancellationToken))
                        {
                            throw new InvalidOperationException("Database transaction became unusable after savepoint rollback.", ex);
                        }

                        existingUsernames.Add(candidate.Username);
                        skippedUsers.Add(new UserExcelImportSkippedItemDto
                        {
                            RowNumber = candidate.RowNumber,
                            Username = candidate.Username,
                            Reason = "Tên đăng nhập đã tồn tại trong hệ thống (được tạo đồng thời bởi tiến trình khác)."
                        });
                    }
                }

                await transaction.CommitAsync(cancellationToken);

                var adminId = User?.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? "unknown";
                var adminUsername = User?.FindFirst(ClaimTypes.Name)?.Value ?? "unknown";
                _logger.LogInformation(
                    "Admin {AdminUserId} ({AdminUsername}) imported {CreatedCount} student accounts via Excel (skipped {SkippedDuplicates} duplicates).",
                    adminId,
                    adminUsername,
                    createdUsers.Count,
                    skippedUsers.Count);

                return Ok(new UserExcelImportCommitResponse
                {
                    CreatedCount = createdUsers.Count,
                    SkippedDuplicates = skippedUsers.Count,
                    CreatedUsers = createdUsers,
                    SkippedUsers = skippedUsers
                });
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                _context.ChangeTracker.Clear();
                return StatusCode(499, new { message = "Yêu cầu import đã bị hủy." });
            }
            catch (Exception ex)
            {
                _context.ChangeTracker.Clear();
                _logger.LogError(ex, "Lỗi hệ thống khi lưu danh sách học sinh từ file Excel.");
                return StatusCode(500, new { message = "Lỗi hệ thống khi lưu danh sách người dùng." });
            }
            finally
            {
                if (semaphoreAcquired)
                {
                    _excelCommitLock.Release();
                }
            }
        }

        private static bool ValidateUploadedExcelFile(IFormFile? file, out string? errorMessage)
        {
            errorMessage = null;
            if (file == null || file.Length == 0)
            {
                errorMessage = "Vui lòng chọn một file Excel (.xlsx).";
                return false;
            }

            if (!file.FileName.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase))
            {
                errorMessage = "Chỉ hỗ trợ định dạng Excel (.xlsx).";
                return false;
            }

            if (file.Length > UserExcelHelper.MaxImportFileBytes)
            {
                errorMessage = "File Excel vượt quá dung lượng tối đa 5MB.";
                return false;
            }

            if (!string.IsNullOrWhiteSpace(file.ContentType) && !AllowedExcelContentTypes.Contains(file.ContentType))
            {
                errorMessage = "Loại file không hợp lệ. Vui lòng chọn đúng file Excel (.xlsx).";
                return false;
            }

            return true;
        }

        private static bool IsUniqueUsernameConstraintViolation(DbUpdateException ex)
        {
            if (ex.InnerException is SqlException sqlEx)
            {
                return sqlEx.Number == 2627 || sqlEx.Number == 2601;
            }

            if (ex.InnerException != null &&
                string.Equals(ex.InnerException.GetType().FullName, "Microsoft.Data.Sqlite.SqliteException", StringComparison.Ordinal))
            {
                var errorCodeProp = ex.InnerException.GetType().GetProperty("SqliteErrorCode");
                var errorCode = errorCodeProp?.GetValue(ex.InnerException) as int?;
                return errorCode == 19 &&
                       ex.InnerException.Message.Contains("UNIQUE constraint failed", StringComparison.OrdinalIgnoreCase) &&
                       ex.InnerException.Message.Contains("Username", StringComparison.OrdinalIgnoreCase);
            }

            return false;
        }

        private async Task<bool> IsTransactionUsableAsync(IDbContextTransaction transaction, CancellationToken cancellationToken)
        {
            var dbTx = transaction.GetDbTransaction();
            if (dbTx?.Connection == null || dbTx.Connection.State != ConnectionState.Open)
            {
                return false;
            }

            if (_context.Database.IsSqlServer())
            {
                await using var stateCmd = dbTx.Connection.CreateCommand();
                stateCmd.Transaction = dbTx;
                stateCmd.CommandText = "SELECT XACT_STATE();";
                var state = Convert.ToInt32(await stateCmd.ExecuteScalarAsync(cancellationToken));
                return state == 1;
            }

            return true;
        }

        private bool UserExists(int id) => _context.Users.Any(e => e.UserId == id);
    }

    public sealed class UserExcelImportPreviewResponse
    {
        public string? HeaderError { get; set; }
        public int TotalRows { get; set; }
        public int ValidCount { get; set; }
        public int InvalidCount { get; set; }
        public int DuplicateInFileCount { get; set; }
        public int DuplicateInDbCount { get; set; }
        public List<UserExcelImportPreviewRowDto> Rows { get; set; } = new();
    }

    public sealed class UserExcelImportCreatedItemDto
    {
        public int UserId { get; set; }
        public string Username { get; set; } = string.Empty;
        public string FullName { get; set; } = string.Empty;
        public string? Email { get; set; }
        public string Role { get; set; } = "User";
    }

    public sealed class UserExcelImportSkippedItemDto
    {
        public int RowNumber { get; set; }
        public string Username { get; set; } = string.Empty;
        public string Reason { get; set; } = string.Empty;
    }

    public sealed class UserExcelImportCommitResponse
    {
        public int CreatedCount { get; set; }
        public int SkippedDuplicates { get; set; }
        public List<UserExcelImportCreatedItemDto> CreatedUsers { get; set; } = new();
        public List<UserExcelImportSkippedItemDto> SkippedUsers { get; set; } = new();
    }
}
