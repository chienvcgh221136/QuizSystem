using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using QuizApi.Models;
using QuizApi.Services;
using QuizApi.Services.Tutor;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;

namespace QuizApi.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    [Authorize]
    public class ExamResultsController : ControllerBase
    {
        private readonly QuizDbContext _context;
        private readonly WrongQuestionService _wrongQuestionService;
        private readonly ILogger<ExamResultsController> _logger;
        private readonly ExamSessionFinalizationService _finalizationService;
        private readonly TutorSecurityGuard _tutorSecurityGuard;
        private readonly ActiveUserAiRegistry? _activeUserAiRegistry;

        public ExamResultsController(
            QuizDbContext context,
            WrongQuestionService wrongQuestionService,
            ILogger<ExamResultsController> logger)
            : this(context, wrongQuestionService, logger, null, null, null)
        {
        }

        [ActivatorUtilitiesConstructor]
        public ExamResultsController(
            QuizDbContext context,
            WrongQuestionService wrongQuestionService,
            ILogger<ExamResultsController> logger,
            ExamSessionFinalizationService? finalizationService = null,
            TutorSecurityGuard? tutorSecurityGuard = null,
            ActiveUserAiRegistry? activeUserAiRegistry = null)
        {
            _context = context;
            _wrongQuestionService = wrongQuestionService;
            _logger = logger;
            _finalizationService = finalizationService
                ?? new ExamSessionFinalizationService(context, wrongQuestionService, NullLogger<ExamSessionFinalizationService>.Instance);
            _activeUserAiRegistry = activeUserAiRegistry;
            _tutorSecurityGuard = tutorSecurityGuard
                ?? new TutorSecurityGuard(context, _finalizationService, _activeUserAiRegistry, NullLogger<TutorSecurityGuard>.Instance);
        }

        private bool TryGetCurrentUserId(out int userId)
        {
            userId = 0;
            var userIdClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            return int.TryParse(userIdClaim, out userId) && userId > 0;
        }

        private static bool IsUniqueConstraintViolation(DbUpdateException ex)
        {
            Exception? current = ex.InnerException;
            while (current != null)
            {
                if (current is SqlException sqlEx && (sqlEx.Number == 2627 || sqlEx.Number == 2601))
                    return true;

                // Hỗ trợ test provider không phải SqlClient khi kiểm tra unique constraint
                if (current.Message.Contains("UNIQUE constraint failed", StringComparison.OrdinalIgnoreCase)
                    || current.Message.Contains("UQ_OneAttempt", StringComparison.OrdinalIgnoreCase))
                    return true;

                current = current.InnerException;
            }

            return false;
        }

        private void DetachFailedAttemptEntries()
        {
            var entries = _context.ChangeTracker.Entries()
                .Where(e => (e.Entity is ExamResult || e.Entity is ExamSnapshotQuestion || e.Entity is UserAnswer || e.Entity is ExamResultAssignmentLink)
                            && (e.State == EntityState.Added || e.State == EntityState.Modified))
                .ToList();

            foreach (var entry in entries)
            {
                entry.State = EntityState.Detached;
            }
        }

        private Task<ExamResult?> LockExamResultForUpdateAsync(int resultId, int userId, bool trackEntity)
        {
            return _finalizationService.LockExamResultForUpdateAsync(resultId, userId, trackEntity);
        }

        private static bool ValidateSubmitSnapshotIntegrity(
            ExamResult result,
            IReadOnlyList<ExamSnapshotQuestion> snapshotQuestions,
            out string reason)
        {
            if (!result.TotalQuestions.HasValue || result.TotalQuestions.Value <= 0)
            {
                reason = "Tổng số câu hỏi của phiên thi (TotalQuestions) không hợp lệ.";
                return false;
            }

            if (snapshotQuestions.Count == 0)
            {
                reason = "Không tìm thấy câu hỏi nào trong snapshot của phiên thi.";
                return false;
            }

            if (snapshotQuestions.Count != result.TotalQuestions.Value)
            {
                reason = $"Số lượng câu hỏi trong snapshot ({snapshotQuestions.Count}) không khớp với TotalQuestions ({result.TotalQuestions.Value}).";
                return false;
            }

            var seenQuestionIds = new HashSet<int>(snapshotQuestions.Count);
            for (int i = 0; i < snapshotQuestions.Count; i++)
            {
                var sq = snapshotQuestions[i];

                if (sq.QuestionId <= 0)
                {
                    reason = "Snapshot chứa QuestionId không hợp lệ.";
                    return false;
                }

                if (!seenQuestionIds.Add(sq.QuestionId))
                {
                    reason = $"Snapshot chứa QuestionId {sq.QuestionId} bị trùng lặp.";
                    return false;
                }

                if (sq.QuestionOrder != i + 1)
                {
                    reason = $"Thứ tự QuestionOrder trong snapshot không hợp lệ hoặc không liên tục tại vị trí {i + 1}.";
                    return false;
                }

                if (string.IsNullOrWhiteSpace(sq.QuestionContent)
                    || string.IsNullOrWhiteSpace(sq.OptionA)
                    || string.IsNullOrWhiteSpace(sq.OptionB))
                {
                    reason = $"Câu hỏi {sq.QuestionId} trong snapshot bị thiếu nội dung hoặc đáp án bắt buộc.";
                    return false;
                }

                var correctOption = (sq.CorrectOption ?? string.Empty).Trim().ToUpperInvariant();
                if (correctOption is not ("A" or "B" or "C" or "D"))
                {
                    reason = $"Câu hỏi {sq.QuestionId} trong snapshot có CorrectOption không hợp lệ.";
                    return false;
                }
            }

            reason = string.Empty;
            return true;
        }

        private const int SubmitGracePeriodSeconds = ExamTimingHelper.SubmitGracePeriodSeconds;

        private enum SubmitWindowClassification
        {
            SubmittedWithinTime,
            SubmittedWithinGrace,
            Expired
        }

        private readonly record struct SubmitTimeEvaluation(
            DateTime SubmitTime,
            DateTime EndTime,
            DateTime GraceEndTime,
            SubmitWindowClassification Classification);

        private static bool TryEvaluateSubmitTime(
            ExamResult result,
            Exam? exam,
            DateTime submitTime,
            out SubmitTimeEvaluation evaluation)
        {
            evaluation = default;

            if (!ExamTimingHelper.TryGetEffectiveEndAndGraceTime(result, exam, out var endTime, out var graceEndTime))
            {
                return false;
            }

            var classification = submitTime <= endTime
                ? SubmitWindowClassification.SubmittedWithinTime
                : submitTime <= graceEndTime
                    ? SubmitWindowClassification.SubmittedWithinGrace
                    : SubmitWindowClassification.Expired;

            evaluation = new SubmitTimeEvaluation(submitTime, endTime, graceEndTime, classification);
            return true;
        }

        private static bool TryValidateAndNormalizeSubmitPayload(
            SubmitExamRequest? request,
            IReadOnlyList<ExamSnapshotQuestion> snapshotQuestions,
            out Dictionary<int, string?> normalizedAnswers,
            out IActionResult? errorResult)
        {
            normalizedAnswers = new Dictionary<int, string?>();
            errorResult = null;

            var rawAnswers = request?.Answers;
            if (rawAnswers == null || rawAnswers.Count == 0)
            {
                return true;
            }

            if (rawAnswers.Count > snapshotQuestions.Count)
            {
                errorResult = new BadRequestObjectResult(new
                {
                    message = $"Số lượng câu trả lời ({rawAnswers.Count}) vượt quá tổng số câu hỏi của đề thi ({snapshotQuestions.Count})."
                });
                return false;
            }

            var snapshotMap = snapshotQuestions.ToDictionary(s => s.QuestionId);
            normalizedAnswers = new Dictionary<int, string?>(rawAnswers.Count);

            foreach (var item in rawAnswers)
            {
                if (item == null || item.QuestionId <= 0)
                {
                    errorResult = new BadRequestObjectResult(new { message = "QuestionId không hợp lệ." });
                    return false;
                }

                if (normalizedAnswers.ContainsKey(item.QuestionId))
                {
                    errorResult = new BadRequestObjectResult(new
                    {
                        message = $"QuestionId {item.QuestionId} bị trùng lặp trong cùng request."
                    });
                    return false;
                }

                if (!snapshotMap.TryGetValue(item.QuestionId, out var snapshotQuestion))
                {
                    errorResult = new BadRequestObjectResult(new
                    {
                        message = $"Câu hỏi {item.QuestionId} không thuộc snapshot của phiên làm bài này.",
                        code = "QUESTION_NOT_IN_SNAPSHOT",
                        questionId = item.QuestionId
                    });
                    return false;
                }

                string? normalizedOption = string.IsNullOrWhiteSpace(item.SelectedOption)
                    ? null
                    : item.SelectedOption.Trim().ToUpperInvariant();

                if (normalizedOption != null)
                {
                    if (normalizedOption is not ("A" or "B" or "C" or "D"))
                    {
                        errorResult = new BadRequestObjectResult(new
                        {
                            message = $"Đáp án '{item.SelectedOption}' cho câu {item.QuestionId} không hợp lệ.",
                            code = "INVALID_SELECTED_OPTION"
                        });
                        return false;
                    }

                    if (normalizedOption == "C" && string.IsNullOrWhiteSpace(snapshotQuestion.OptionC))
                    {
                        errorResult = new BadRequestObjectResult(new
                        {
                            message = $"Câu {item.QuestionId} không có lựa chọn C trong snapshot.",
                            code = "INVALID_SELECTED_OPTION"
                        });
                        return false;
                    }

                    if (normalizedOption == "D" && string.IsNullOrWhiteSpace(snapshotQuestion.OptionD))
                    {
                        errorResult = new BadRequestObjectResult(new
                        {
                            message = $"Câu {item.QuestionId} không có lựa chọn D trong snapshot.",
                            code = "INVALID_SELECTED_OPTION"
                        });
                        return false;
                    }
                }

                normalizedAnswers.Add(item.QuestionId, normalizedOption);
            }

            return true;
        }

        private const string ScoringVersionScale10V1 = ScoringVersionHelper.Scale10V1;
        private const decimal Scale10MaxScore = ScoringVersionHelper.Scale10MaxScore;
        private const decimal PassPercentageThreshold = ScoringVersionHelper.PassPercentageThreshold;

        private readonly record struct SubmitScoringSummary(
            int TotalQuestions,
            int CorrectAnswers,
            int WrongCount,
            int BlankCount,
            int TotalAnswered,
            decimal Score,
            decimal Percentage,
            decimal MaxScore,
            bool Passed,
            string ScoringVersion);

        private static SubmitScoringSummary CalculateScale10Scoring(
            int totalQuestions,
            IReadOnlyCollection<UserAnswer> finalUserAnswers)
        {
            int totalAnswered = finalUserAnswers.Count(a => !string.IsNullOrWhiteSpace(a.SelectedOption));
            int correctAnswers = finalUserAnswers.Count(a => !string.IsNullOrWhiteSpace(a.SelectedOption) && a.IsCorrect);
            int wrongCount = totalAnswered - correctAnswers;
            int blankCount = totalQuestions - totalAnswered;

            decimal score = Math.Round(
                ((decimal)correctAnswers / totalQuestions) * Scale10MaxScore,
                2,
                MidpointRounding.AwayFromZero);

            decimal percentage = Math.Round(
                ((decimal)correctAnswers / totalQuestions) * 100m,
                2,
                MidpointRounding.AwayFromZero);

            bool passed = percentage >= PassPercentageThreshold;

            return new SubmitScoringSummary(
                totalQuestions,
                correctAnswers,
                wrongCount,
                blankCount,
                totalAnswered,
                score,
                percentage,
                Scale10MaxScore,
                passed,
                ScoringVersionScale10V1);
        }

        private static ResolvedResultMetrics ResolveResultMetrics(
            string? status,
            string? scoringVersion,
            double? score,
            decimal? storedPercentage,
            double? examTotalScore)
        {
            return ScoringVersionHelper.ResolveResultMetrics(
                status,
                scoringVersion,
                score,
                storedPercentage,
                examTotalScore,
                legacyNullPassedWhenMissing: false);
        }

        private static int CalculateRemainingSeconds(ExamResult result, Exam? exam, DateTime serverTime)
        {
            return ExamTimingHelper.CalculateRemainingSeconds(result, exam, serverTime);
        }

        private static ExamSessionResponse BuildExamSessionResponse(
            ExamResult result,
            Exam? exam,
            List<ExamSessionQuestionDto> questions,
            bool resumed,
            string message,
            List<SavedAnswerDto>? savedAnswers = null)
        {
            var serverTime = AppTimeHelper.NowVietnam();
            var startTime = result.StartTime ?? serverTime;
            var timeLimitMinutes = result.TimeLimitMinutes ?? exam?.TimeLimit ?? 0;
            bool hasWindow = ExamTimingHelper.TryGetEffectiveEndAndGraceTime(result, exam, out var effectiveEndTime, out var graceEndTime);
            var remainingSeconds = hasWindow
                ? (int)Math.Max(0, Math.Floor((effectiveEndTime - serverTime).TotalSeconds))
                : 0;
            bool inGracePeriod = hasWindow && serverTime > effectiveEndTime && serverTime <= graceEndTime;
            bool isReadOnly = hasWindow && serverTime > effectiveEndTime;

            return new ExamSessionResponse
            {
                Message = message,
                Resumed = resumed,
                ResultId = result.ResultId,
                ExamId = result.ExamId,
                AssignmentId = result.AssignmentId,
                SnapshotVersion = result.SnapshotVersion,
                ExitCount = result.ExitCount,
                ExamInfo = new ExamSessionInfoDto
                {
                    ExamId = result.ExamId,
                    Title = exam?.Title,
                    Description = exam?.Description,
                    Category = exam?.Category,
                    TimeLimit = timeLimitMinutes
                },
                StartTime = AppTimeHelper.ToVietnamOffset(startTime),
                ServerTime = AppTimeHelper.ToVietnamOffset(serverTime),
                EffectiveDeadline = hasWindow ? AppTimeHelper.ToVietnamOffset(effectiveEndTime) : null,
                RemainingSeconds = remainingSeconds,
                IsReadOnly = isReadOnly,
                InGracePeriod = inGracePeriod,
                TotalQuestions = result.TotalQuestions ?? questions.Count,
                Questions = questions,
                SavedAnswers = savedAnswers ?? new List<SavedAnswerDto>()
            };
        }

        private async Task<IActionResult> LoadExistingSnapshotSessionAsync(
            ExamResult result,
            Exam? exam,
            bool resumed,
            string message)
        {
            var questions = await _context.ExamSnapshotQuestions
                .AsNoTracking()
                .Where(s => s.ResultId == result.ResultId)
                .OrderBy(s => s.QuestionOrder)
                .Select(s => new ExamSessionQuestionDto
                {
                    QuestionId = s.QuestionId,
                    QuestionContent = s.QuestionContent,
                    OptionA = s.OptionA,
                    OptionB = s.OptionB,
                    OptionC = s.OptionC,
                    OptionD = s.OptionD,
                    QuestionOrder = s.QuestionOrder,
                    ImageUrl = s.ImageUrl
                })
                .ToListAsync();

            if (questions.Count == 0 || (result.TotalQuestions.HasValue && questions.Count != result.TotalQuestions.Value))
            {
                return StatusCode(500, new
                {
                    message = "Dữ liệu snapshot của phiên thi không đầy đủ.",
                    code = "SNAPSHOT_INCOMPLETE",
                    resultId = result.ResultId
                });
            }

            var rawSavedAnswers = await _context.UserAnswers
                .AsNoTracking()
                .Where(ua => ua.ResultId == result.ResultId && ua.SelectedOption != null)
                .OrderBy(ua => ua.QuestionId)
                .Select(ua => new
                {
                    ua.QuestionId,
                    ua.SelectedOption
                })
                .ToListAsync();

            var savedAnswers = rawSavedAnswers
                .Where(ua => !string.IsNullOrWhiteSpace(ua.SelectedOption))
                .Select(ua => new SavedAnswerDto
                {
                    QuestionId = ua.QuestionId,
                    SelectedOption = ua.SelectedOption!.Trim().ToUpperInvariant()
                })
                .ToList();

            return Ok(BuildExamSessionResponse(result, exam, questions, resumed, message, savedAnswers));
        }

        private async Task<List<ExamAssignment>> LoadActiveRecipientAssignmentsAsync(int examId, int userId)
        {
            return await (from r in _context.ExamAssignmentRecipients.AsNoTracking()
                          join a in _context.ExamAssignments.AsNoTracking() on r.AssignmentId equals a.AssignmentId
                          where r.UserId == userId
                                && r.IsActive
                                && a.ExamId == examId
                                && a.IsActive
                          select a)
                .ToListAsync();
        }

        [HttpPost("start")]
        public async Task<IActionResult> StartExam([FromBody] StartExamRequest? request)
        {
            try
            {
                // (1) Xác thực User.IsActive == true và Role == "User" (Admin preview bị từ chối 403 ADMIN_PREVIEW_READONLY)
                if (!TryGetCurrentUserId(out int userId))
                    return Unauthorized(new { message = "Thông tin xác thực không hợp lệ." });

                var currentUser = await _context.Users
                    .AsNoTracking()
                    .FirstOrDefaultAsync(u => u.UserId == userId);

                if (currentUser == null || currentUser.IsActive != true)
                {
                    return StatusCode(StatusCodes.Status403Forbidden, new
                    {
                        message = "Tài khoản không tồn tại hoặc đã bị vô hiệu hóa.",
                        code = "ACCOUNT_INACTIVE"
                    });
                }

                if (User.IsInRole("Admin") || !string.Equals(currentUser.Role, "User", StringComparison.OrdinalIgnoreCase))
                {
                    return StatusCode(StatusCodes.Status403Forbidden, new
                    {
                        message = "Tài khoản Quản trị viên chỉ hỗ trợ xem trước, không thể tạo lượt thi chính thức.",
                        code = "ADMIN_PREVIEW_READONLY"
                    });
                }

                if (request == null || request.ExamId <= 0)
                    return BadRequest(new { message = "ExamId không hợp lệ." });

                var exam = await _context.Exams
                    .AsNoTracking()
                    .FirstOrDefaultAsync(e => e.ExamId == request.ExamId);

                // (2)-(4) Tìm ExamResult hiện có của (ExamId, UserId) TRƯỚC khi kiểm tra Published/AccessMode/recipient/lịch
                var existing = await _context.ExamResults
                    .AsNoTracking()
                    .FirstOrDefaultAsync(r => r.ExamId == request.ExamId && r.UserId == userId);

                if (existing != null)
                {
                    if (existing.Status == "In_Progress")
                    {
                        if (existing.SnapshotVersion == 1)
                        {
                            _activeUserAiRegistry?.CancelAllForUser(userId, existing.ResultId, existing.ExamId);
                            return await LoadExistingSnapshotSessionAsync(
                                existing, exam, resumed: true, "Bạn đang làm dở bài này.");
                        }

                        return Conflict(new
                        {
                            message = "Phiên làm bài hiện tại chưa có snapshot hợp lệ hoặc đang được khởi tạo.",
                            code = "SNAPSHOT_NOT_READY",
                            resultId = existing.ResultId,
                            snapshotVersion = existing.SnapshotVersion
                        });
                    }

                    if (existing.Status == "Submitted" || existing.Status == "Expired")
                    {
                        return Conflict(new
                        {
                            message = "Bạn đã hoàn thành bài thi này. Mỗi người dùng chỉ được làm một lần cho mỗi đề thi.",
                            code = "EXAM_ALREADY_ATTEMPTED",
                            resultId = existing.ResultId,
                            status = existing.Status
                        });
                    }

                    return Conflict(new
                    {
                        message = "Lượt thi đã tồn tại và không thể tạo lượt mới.",
                        code = "EXAM_ALREADY_ATTEMPTED",
                        resultId = existing.ResultId,
                        status = existing.Status
                    });
                }

                // (5) Chỉ khi chưa có ExamResult mới kiểm tra tồn tại đề, Published, TimeLimit > 0, quyền nhận đề và lịch Open
                if (exam == null)
                    return NotFound(new { message = "Không tìm thấy đề thi." });

                if (exam.Status != "Published")
                    return BadRequest(new { message = "Đề thi này chưa được công bố." });

                if (!exam.TimeLimit.HasValue || exam.TimeLimit.Value <= 0)
                    return BadRequest(new { message = "Thời gian làm bài của đề thi không hợp lệ." });

                bool isAssignedMode = string.Equals(exam.AccessMode, "Assigned", StringComparison.OrdinalIgnoreCase);
                if (isAssignedMode)
                {
                    var preNow = AppTimeHelper.NowVietnam();
                    var activeUserAssignments = await LoadActiveRecipientAssignmentsAsync(exam.ExamId, userId);
                    var preAggregated = ExamAssignmentQueryHelper.AggregateForUser(activeUserAssignments, exam.TimeLimit, preNow);

                    if (preAggregated.AvailabilityStatus == "None")
                    {
                        return StatusCode(StatusCodes.Status403Forbidden, new
                        {
                            message = "Bạn không có quyền truy cập đề thi này.",
                            code = "EXAM_NOT_ASSIGNED"
                        });
                    }

                    if (preAggregated.AvailabilityStatus == "Upcoming")
                    {
                        return StatusCode(StatusCodes.Status403Forbidden, new
                        {
                            message = "Đề thi chưa đến giờ mở.",
                            code = "EXAM_NOT_OPEN_YET",
                            openAt = AppTimeHelper.ToVietnamOffset(preAggregated.DisplayOpenAt),
                            serverTime = AppTimeHelper.ToVietnamOffset(preNow)
                        });
                    }

                    if (preAggregated.AvailabilityStatus == "Overdue")
                    {
                        return StatusCode(StatusCodes.Status403Forbidden, new
                        {
                            message = "Đã quá hạn nộp bài, bạn không thể bắt đầu lượt thi mới.",
                            code = "EXAM_OVERDUE",
                            dueAt = AppTimeHelper.ToVietnamOffset(preAggregated.DisplayDueAt),
                            serverTime = AppTimeHelper.ToVietnamOffset(preNow)
                        });
                    }
                }

                using var transaction = await _context.Database.BeginTransactionAsync();
                try
                {
                    // Lớp 1 chống TOCTOU: khóa cổng theo UserId TRƯỚC ExamLockHelper.LockExamAsync để giữ thứ tự khóa cố định
                    await using var userExamGateLock = await UserExamAiGateLock.AcquireAsync(
                        _context,
                        transaction,
                        userId,
                        UserExamAiGateLock.DefaultTimeoutMs);

                    if (!userExamGateLock.Acquired)
                    {
                        await transaction.RollbackAsync();
                        return StatusCode(StatusCodes.Status503ServiceUnavailable, new
                        {
                            message = "Hệ thống đang xử lý phiên thi của bạn. Vui lòng thử lại sau ít giây.",
                            code = TutorSecurityGuard.AiProviderBusyCode
                        });
                    }

                    // Khóa dòng Exam bằng UPDLOCK, HOLDLOCK (thứ tự khóa UserExamAiGate -> Exams -> QuestionBank) trước khi đọc câu hỏi & tạo snapshot
                    var lockedExam = await ExamLockHelper.LockExamAsync(_context, request.ExamId);
                    if (lockedExam == null)
                    {
                        await transaction.RollbackAsync();
                        return NotFound(new { message = "Không tìm thấy đề thi." });
                    }

                    if (lockedExam.Status != "Published")
                    {
                        await transaction.RollbackAsync();
                        return BadRequest(new { message = "Đề thi này chưa được công bố." });
                    }

                    if (!lockedExam.TimeLimit.HasValue || lockedExam.TimeLimit.Value <= 0)
                    {
                        await transaction.RollbackAsync();
                        return BadRequest(new { message = "Thời gian làm bài của đề thi không hợp lệ." });
                    }

                    exam = lockedExam;
                    isAssignedMode = string.Equals(exam.AccessMode, "Assigned", StringComparison.OrdinalIgnoreCase);

                    // Kiểm tra và nạp toàn bộ câu hỏi nguồn BÊN TRONG transaction đã khóa Exam
                    var examQuestionCount = await _context.ExamQuestions
                        .AsNoTracking()
                        .CountAsync(eq => eq.ExamId == request.ExamId);

                    if (examQuestionCount == 0)
                    {
                        await transaction.RollbackAsync();
                        return BadRequest(new { message = "Đề thi này chưa có câu hỏi nào." });
                    }

                    var rawQuestions = await (from eq in _context.ExamQuestions.AsNoTracking()
                                              join q in _context.QuestionBank.AsNoTracking()
                                                  on eq.QuestionId equals q.QuestionId
                                              where eq.ExamId == request.ExamId
                                              select new
                                              {
                                                  eq.OrderIndex,
                                                  q.QuestionId,
                                                  q.Content,
                                                  q.OptionA,
                                                  q.OptionB,
                                                  q.OptionC,
                                                  q.OptionD,
                                                  q.CorrectOption,
                                                  q.ImageUrl,
                                                  q.Explanation
                                              })
                                             .ToListAsync();

                    if (rawQuestions.Count == 0 || rawQuestions.Count != examQuestionCount)
                    {
                        await transaction.RollbackAsync();
                        return BadRequest(new { message = "Đề thi chứa câu hỏi không tồn tại trong ngân hàng câu hỏi." });
                    }

                    var orderedQuestions = rawQuestions
                        .OrderBy(x => x.OrderIndex ?? int.MaxValue)
                        .ThenBy(x => x.QuestionId)
                        .ToList();

                    var invalidDetails = new List<string>();
                    var normalizedCorrectOptions = new Dictionary<int, string>(orderedQuestions.Count);

                    foreach (var q in orderedQuestions)
                    {
                        if (string.IsNullOrWhiteSpace(q.Content))
                            invalidDetails.Add($"Câu {q.QuestionId}: Content rỗng");

                        if (string.IsNullOrWhiteSpace(q.OptionA))
                            invalidDetails.Add($"Câu {q.QuestionId}: OptionA rỗng");
                        else if (q.OptionA.Length > 500)
                            invalidDetails.Add($"Câu {q.QuestionId}: OptionA vượt quá 500 ký tự");

                        if (string.IsNullOrWhiteSpace(q.OptionB))
                            invalidDetails.Add($"Câu {q.QuestionId}: OptionB rỗng");
                        else if (q.OptionB.Length > 500)
                            invalidDetails.Add($"Câu {q.QuestionId}: OptionB vượt quá 500 ký tự");

                        if (q.OptionC != null && q.OptionC.Length > 500)
                            invalidDetails.Add($"Câu {q.QuestionId}: OptionC vượt quá 500 ký tự");

                        if (q.OptionD != null && q.OptionD.Length > 500)
                            invalidDetails.Add($"Câu {q.QuestionId}: OptionD vượt quá 500 ký tự");

                        if (q.ImageUrl != null && q.ImageUrl.Length > 500)
                            invalidDetails.Add($"Câu {q.QuestionId}: ImageUrl vượt quá 500 ký tự");

                        var correctOpt = (q.CorrectOption ?? string.Empty).Trim().ToUpperInvariant();
                        if (correctOpt is not ("A" or "B" or "C" or "D"))
                            invalidDetails.Add($"Câu {q.QuestionId}: CorrectOption '{q.CorrectOption}' không hợp lệ");
                        else
                            normalizedCorrectOptions[q.QuestionId] = correctOpt;
                    }

                    if (invalidDetails.Count > 0)
                    {
                        await transaction.RollbackAsync();
                        return BadRequest(new
                        {
                            message = "Đề thi chứa câu hỏi không hợp lệ, không thể bắt đầu.",
                            errors = invalidDetails
                        });
                    }

                    var startedAt = AppTimeHelper.NowVietnam();
                    var durationEnd = startedAt.AddMinutes(exam.TimeLimit.Value);
                    DateTime effectiveDeadline = durationEnd;
                    int? representativeAssignmentId = null;
                    var effectiveAssignments = new List<ExamAssignment>();

                    if (isAssignedMode)
                    {
                        var txAssignments = await LoadActiveRecipientAssignmentsAsync(exam.ExamId, userId);
                        var txAggregated = ExamAssignmentQueryHelper.AggregateForUser(txAssignments, exam.TimeLimit, startedAt);

                        if (txAggregated.AvailabilityStatus != "Open")
                        {
                            await transaction.RollbackAsync();
                            return txAggregated.AvailabilityStatus switch
                            {
                                "Upcoming" => StatusCode(StatusCodes.Status403Forbidden, new
                                {
                                    message = "Đề thi chưa đến giờ mở.",
                                    code = "EXAM_NOT_OPEN_YET",
                                    openAt = AppTimeHelper.ToVietnamOffset(txAggregated.DisplayOpenAt),
                                    serverTime = AppTimeHelper.ToVietnamOffset(startedAt)
                                }),
                                "Overdue" => StatusCode(StatusCodes.Status403Forbidden, new
                                {
                                    message = "Đã quá hạn nộp bài, bạn không thể bắt đầu lượt thi mới.",
                                    code = "EXAM_OVERDUE",
                                    dueAt = AppTimeHelper.ToVietnamOffset(txAggregated.DisplayDueAt),
                                    serverTime = AppTimeHelper.ToVietnamOffset(startedAt)
                                }),
                                _ => StatusCode(StatusCodes.Status403Forbidden, new
                                {
                                    message = "Bạn không có quyền truy cập đề thi này.",
                                    code = "EXAM_NOT_ASSIGNED"
                                })
                            };
                        }

                        effectiveAssignments = txAggregated.EffectiveAssignments;
                        representativeAssignmentId = txAggregated.RepresentativeAssignment?.AssignmentId;
                        if (txAggregated.EffectiveDueAt.HasValue && txAggregated.EffectiveDueAt.Value < durationEnd)
                        {
                            effectiveDeadline = txAggregated.EffectiveDueAt.Value;
                        }
                    }

                    var result = new ExamResult
                    {
                        ExamId = exam.ExamId,
                        UserId = userId,
                        StartTime = startedAt,
                        Status = "In_Progress",
                        SnapshotVersion = 0,
                        ScoringVersion = "SCALE10_V1",
                        TotalQuestions = orderedQuestions.Count,
                        TimeLimitMinutes = exam.TimeLimit.Value,
                        AssignmentId = representativeAssignmentId,
                        EffectiveDeadline = effectiveDeadline
                    };

                    _context.ExamResults.Add(result);
                    await _context.SaveChangesAsync();

                    // Chốt bất biến liên kết kết quả với toàn bộ các đợt giao đang Open (ExamResultAssignmentLinks)
                    if (effectiveAssignments.Count > 0)
                    {
                        foreach (var a in effectiveAssignments)
                        {
                            _context.ExamResultAssignmentLinks.Add(new ExamResultAssignmentLink
                            {
                                ResultId = result.ResultId,
                                AssignmentId = a.AssignmentId,
                                CreatedAt = startedAt
                            });
                        }
                    }

                    var snapshots = new List<ExamSnapshotQuestion>(orderedQuestions.Count);
                    for (int i = 0; i < orderedQuestions.Count; i++)
                    {
                        var q = orderedQuestions[i];
                        snapshots.Add(new ExamSnapshotQuestion
                        {
                            ResultId = result.ResultId,
                            ExamId = exam.ExamId,
                            QuestionId = q.QuestionId,
                            QuestionContent = q.Content,
                            OptionA = q.OptionA,
                            OptionB = q.OptionB,
                            OptionC = q.OptionC,
                            OptionD = q.OptionD,
                            CorrectOption = normalizedCorrectOptions[q.QuestionId],
                            QuestionOrder = i + 1,
                            ImageUrl = q.ImageUrl,
                            Explanation = q.Explanation,
                            SnapshotVersion = 1,
                            CreatedAt = startedAt
                        });
                    }

                    _context.ExamSnapshotQuestions.AddRange(snapshots);
                    await _context.SaveChangesAsync();

                    // Xác minh toàn bộ snapshot đã lưu đầy đủ trước khi bật SnapshotVersion = 1
                    var persistedSnapshots = await _context.ExamSnapshotQuestions
                        .AsNoTracking()
                        .Where(s => s.ResultId == result.ResultId)
                        .OrderBy(s => s.QuestionOrder)
                        .ToListAsync();

                    bool snapshotValid =
                        persistedSnapshots.Count == orderedQuestions.Count
                        && persistedSnapshots.Select(s => s.QuestionId).Distinct().Count() == orderedQuestions.Count
                        && persistedSnapshots.Select(s => s.QuestionId).SequenceEqual(orderedQuestions.Select(q => q.QuestionId))
                        && persistedSnapshots.Select(s => s.QuestionOrder).SequenceEqual(Enumerable.Range(1, orderedQuestions.Count))
                        && persistedSnapshots.All(s =>
                            !string.IsNullOrWhiteSpace(s.QuestionContent)
                            && !string.IsNullOrWhiteSpace(s.OptionA)
                            && !string.IsNullOrWhiteSpace(s.OptionB)
                            && (s.CorrectOption is "A" or "B" or "C" or "D"));

                    if (!snapshotValid)
                    {
                        await transaction.RollbackAsync();
                        return StatusCode(500, new
                        {
                            message = "Không thể xác minh tính toàn vẹn của snapshot đề thi."
                        });
                    }

                    result.SnapshotVersion = 1;
                    await _context.SaveChangesAsync();
                    await transaction.CommitAsync();

                    // Lớp 2 chống TOCTOU: hủy ngay mọi lượt AI học viên đang chạy sau khi commit In_Progress
                    _activeUserAiRegistry?.CancelAllForUser(userId, result.ResultId, exam.ExamId);

                    var responseDtos = persistedSnapshots.Select(s => new ExamSessionQuestionDto
                    {
                        QuestionId = s.QuestionId,
                        QuestionContent = s.QuestionContent,
                        OptionA = s.OptionA,
                        OptionB = s.OptionB,
                        OptionC = s.OptionC,
                        OptionD = s.OptionD,
                        QuestionOrder = s.QuestionOrder,
                        ImageUrl = s.ImageUrl
                    }).ToList();

                    return Ok(BuildExamSessionResponse(
                        result,
                        exam,
                        responseDtos,
                        resumed: false,
                        message: $"Bắt đầu làm bài '{exam.Title}'. Chúc bạn làm bài tốt!"));
                }
                catch (DbUpdateException dbEx) when (IsUniqueConstraintViolation(dbEx))
                {
                    await transaction.RollbackAsync();
                    DetachFailedAttemptEntries();

                    var concurrent = await _context.ExamResults
                        .AsNoTracking()
                        .FirstOrDefaultAsync(r => r.ExamId == request.ExamId && r.UserId == userId);

                    if (concurrent == null)
                    {
                        return Conflict(new
                        {
                            message = "Không thể khởi tạo phiên thi do xung đột đồng thời. Vui lòng thử lại.",
                            code = "CONCURRENT_START_CONFLICT"
                        });
                    }

                    if (concurrent.Status == "In_Progress")
                    {
                        if (concurrent.SnapshotVersion == 1)
                        {
                            _activeUserAiRegistry?.CancelAllForUser(userId, concurrent.ResultId, concurrent.ExamId);
                            return await LoadExistingSnapshotSessionAsync(
                                concurrent, exam, resumed: true, "Bạn đang làm dở bài này.");
                        }

                        return Conflict(new
                        {
                            message = "Phiên làm bài đang được khởi tạo hoặc chưa có snapshot hợp lệ. Vui lòng thử lại.",
                            code = "SNAPSHOT_NOT_READY",
                            resultId = concurrent.ResultId,
                            snapshotVersion = concurrent.SnapshotVersion
                        });
                    }

                    return Conflict(new
                    {
                        message = "Bạn đã hoàn thành bài thi này. Mỗi người dùng chỉ được làm một lần cho mỗi đề thi.",
                        code = "EXAM_ALREADY_ATTEMPTED",
                        resultId = concurrent.ResultId,
                        status = concurrent.Status
                    });
                }
                catch
                {
                    await transaction.RollbackAsync();
                    throw;
                }
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "Lỗi hệ thống.", error = ex.Message });
            }
        }

        [HttpGet("{resultId}/session")]
        public async Task<IActionResult> GetExamSession(int resultId)
        {
            try
            {
                if (!TryGetCurrentUserId(out int userId))
                    return Unauthorized(new { message = "Thông tin xác thực không hợp lệ." });

                if (resultId <= 0)
                    return BadRequest(new { message = "ResultId không hợp lệ." });

                var result = await _context.ExamResults
                    .AsNoTracking()
                    .FirstOrDefaultAsync(r => r.ResultId == resultId && r.UserId == userId);

                if (result == null)
                    return NotFound(new { message = "Không tìm thấy phiên làm bài." });

                if (result.Status != "In_Progress")
                {
                    return Conflict(new
                    {
                        message = "Phiên làm bài đã kết thúc.",
                        code = result.Status == "Expired" ? "EXAM_EXPIRED" : "EXAM_ALREADY_SUBMITTED",
                        resultId = result.ResultId,
                        status = result.Status
                    });
                }

                if (result.SnapshotVersion != 1)
                {
                    return Conflict(new
                    {
                        message = "Phiên làm bài này chưa có dữ liệu snapshot hợp lệ.",
                        code = "SNAPSHOT_NOT_READY",
                        resultId = result.ResultId,
                        snapshotVersion = result.SnapshotVersion
                    });
                }

                var exam = await _context.Exams
                    .AsNoTracking()
                    .FirstOrDefaultAsync(e => e.ExamId == result.ExamId);

                var now = AppTimeHelper.NowVietnam();
                if (ExamTimingHelper.TryGetEffectiveEndAndGraceTime(result, exam, out _, out var graceEndTime)
                    && now > graceEndTime)
                {
                    // Quá GraceEndTime -> chốt thụ động Expired idempotent và trả trạng thái đã hoàn tất để FE điều hướng sang kết quả
                    var outcome = await _finalizationService.TryFinalizeExpiredSessionAsync(result.ResultId, userId, now);
                    var finalStatus = outcome.FinalStatus ?? "Expired";
                    return Conflict(new
                    {
                        message = "Phiên làm bài đã hết thời gian và được hệ thống chốt kết quả.",
                        code = finalStatus == "Expired" ? "EXAM_EXPIRED" : "EXAM_ALREADY_SUBMITTED",
                        resultId = result.ResultId,
                        status = finalStatus
                    });
                }

                return await LoadExistingSnapshotSessionAsync(
                    result, exam, resumed: true, "Khôi phục phiên làm bài thành công.");
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "Lỗi hệ thống.", error = ex.Message });
            }
        }

        [HttpPut("{resultId}/answers")]
        public async Task<IActionResult> SaveAnswers(int resultId, [FromBody] SaveAnswersRequest? request)
        {
            try
            {
                if (!TryGetCurrentUserId(out int userId))
                    return Unauthorized(new { message = "Thông tin xác thực không hợp lệ." });

                if (resultId <= 0)
                    return BadRequest(new { message = "ResultId không hợp lệ." });

                if (request == null || request.Answers == null || request.Answers.Count == 0)
                    return BadRequest(new { message = "Danh sách câu trả lời không được để trống." });

                var result = await _context.ExamResults
                    .AsNoTracking()
                    .FirstOrDefaultAsync(r => r.ResultId == resultId && r.UserId == userId);

                if (result == null)
                    return NotFound(new { message = "Không tìm thấy phiên làm bài." });

                if (result.Status != "In_Progress")
                {
                    return Conflict(new
                    {
                        message = "Phiên làm bài đã kết thúc, không thể lưu đáp án.",
                        code = result.Status == "Expired" ? "EXAM_EXPIRED" : "EXAM_ALREADY_SUBMITTED",
                        resultId = result.ResultId,
                        status = result.Status
                    });
                }

                if (result.SnapshotVersion != 1)
                {
                    return Conflict(new
                    {
                        message = "Phiên làm bài này chưa có dữ liệu snapshot hợp lệ.",
                        code = "SNAPSHOT_NOT_READY",
                        resultId = result.ResultId,
                        snapshotVersion = result.SnapshotVersion
                    });
                }

                Exam? exam = null;
                if (!result.EffectiveDeadline.HasValue && !result.TimeLimitMinutes.HasValue)
                {
                    exam = await _context.Exams
                        .AsNoTracking()
                        .FirstOrDefaultAsync(e => e.ExamId == result.ExamId);
                }

                var serverTime = AppTimeHelper.NowVietnam();
                if (!ExamTimingHelper.TryGetEffectiveEndTime(result, exam, out var effectiveEndTime)
                    || serverTime > effectiveEndTime)
                {
                    return Conflict(new
                    {
                        message = "Đã hết thời gian làm bài.",
                        code = "EXAM_TIME_EXPIRED",
                        resultId = result.ResultId,
                        serverTime = AppTimeHelper.ToVietnamOffset(serverTime),
                        remainingSeconds = 0
                    });
                }

                var snapshotQuestions = await _context.ExamSnapshotQuestions
                    .AsNoTracking()
                    .Where(s => s.ResultId == resultId)
                    .Select(s => new
                    {
                        s.QuestionId,
                        s.OptionC,
                        s.OptionD
                    })
                    .ToListAsync();

                if (snapshotQuestions.Count == 0 || (result.TotalQuestions.HasValue && snapshotQuestions.Count != result.TotalQuestions.Value))
                {
                    return StatusCode(500, new
                    {
                        message = "Dữ liệu snapshot của phiên thi không đầy đủ.",
                        code = "SNAPSHOT_INCOMPLETE",
                        resultId = result.ResultId
                    });
                }

                int maxAllowed = result.TotalQuestions ?? snapshotQuestions.Count;
                if (request.Answers.Count > maxAllowed)
                {
                    return BadRequest(new
                    {
                        message = $"Số lượng câu trả lời ({request.Answers.Count}) vượt quá tổng số câu hỏi của đề thi ({maxAllowed})."
                    });
                }

                var snapshotMap = snapshotQuestions.ToDictionary(s => s.QuestionId);
                var seenQuestionIds = new HashSet<int>(request.Answers.Count);
                var normalizedItems = new List<(int QuestionId, string? SelectedOption)>(request.Answers.Count);

                foreach (var item in request.Answers)
                {
                    if (item == null || item.QuestionId <= 0)
                        return BadRequest(new { message = "QuestionId không hợp lệ." });

                    if (!seenQuestionIds.Add(item.QuestionId))
                    {
                        return BadRequest(new
                        {
                            message = $"QuestionId {item.QuestionId} bị trùng lặp trong cùng request."
                        });
                    }

                    if (!snapshotMap.TryGetValue(item.QuestionId, out var snapshotQuestion))
                    {
                        return BadRequest(new
                        {
                            message = $"Câu hỏi {item.QuestionId} không thuộc snapshot của phiên làm bài này.",
                            code = "QUESTION_NOT_IN_SNAPSHOT",
                            questionId = item.QuestionId
                        });
                    }

                    string? normalizedOption = string.IsNullOrWhiteSpace(item.SelectedOption)
                        ? null
                        : item.SelectedOption.Trim().ToUpperInvariant();

                    if (normalizedOption != null)
                    {
                        if (normalizedOption is not ("A" or "B" or "C" or "D"))
                        {
                            return BadRequest(new
                            {
                                message = $"Đáp án '{item.SelectedOption}' cho câu {item.QuestionId} không hợp lệ.",
                                code = "INVALID_SELECTED_OPTION"
                            });
                        }

                        if (normalizedOption == "C" && string.IsNullOrWhiteSpace(snapshotQuestion.OptionC))
                        {
                            return BadRequest(new
                            {
                                message = $"Câu {item.QuestionId} không có lựa chọn C trong snapshot.",
                                code = "INVALID_SELECTED_OPTION"
                            });
                        }

                        if (normalizedOption == "D" && string.IsNullOrWhiteSpace(snapshotQuestion.OptionD))
                        {
                            return BadRequest(new
                            {
                                message = $"Câu {item.QuestionId} không có lựa chọn D trong snapshot.",
                                code = "INVALID_SELECTED_OPTION"
                            });
                        }
                    }

                    normalizedItems.Add((item.QuestionId, normalizedOption));
                }

                var questionIds = normalizedItems.Select(i => i.QuestionId).ToList();
                string? concurrentTerminalStatus = null;
                int totalAnswered = 0;
                ExamResult? lockedResult = null;

                for (int attempt = 0; attempt < 2; attempt++)
                {
                    await using var transaction = await _context.Database.BeginTransactionAsync();
                    try
                    {
                        lockedResult = await LockExamResultForUpdateAsync(resultId, userId, trackEntity: false);
                        if (lockedResult == null)
                        {
                            await transaction.RollbackAsync();
                            return NotFound(new { message = "Không tìm thấy phiên làm bài." });
                        }

                        if (lockedResult.Status != "In_Progress")
                        {
                            await transaction.RollbackAsync();
                            concurrentTerminalStatus = lockedResult.Status;
                            break;
                        }

                        if (lockedResult.SnapshotVersion != 1)
                        {
                            await transaction.RollbackAsync();
                            return Conflict(new
                            {
                                message = "Phiên làm bài này chưa có dữ liệu snapshot hợp lệ.",
                                code = "SNAPSHOT_NOT_READY",
                                resultId = lockedResult.ResultId,
                                snapshotVersion = lockedResult.SnapshotVersion
                            });
                        }

                        var savedAt = AppTimeHelper.NowVietnam();
                        if (!ExamTimingHelper.TryGetEffectiveEndTime(lockedResult, exam, out var lockedEndTime)
                            || savedAt > lockedEndTime)
                        {
                            await transaction.RollbackAsync();
                            return Conflict(new
                            {
                                message = "Đã hết thời gian làm bài.",
                                code = "EXAM_TIME_EXPIRED",
                                resultId = lockedResult.ResultId,
                                serverTime = AppTimeHelper.ToVietnamOffset(savedAt),
                                remainingSeconds = 0
                            });
                        }

                        var existingMap = await _context.UserAnswers
                            .Where(ua => ua.ResultId == resultId && questionIds.Contains(ua.QuestionId))
                            .ToDictionaryAsync(ua => ua.QuestionId);

                        foreach (var (questionId, selectedOption) in normalizedItems)
                        {
                            if (existingMap.TryGetValue(questionId, out var existingAnswer))
                            {
                                existingAnswer.SelectedOption = selectedOption;
                                existingAnswer.IsCorrect = false;
                                existingAnswer.AnsweredAt = savedAt;
                            }
                            else if (selectedOption != null)
                            {
                                _context.UserAnswers.Add(new UserAnswer
                                {
                                    ResultId = resultId,
                                    QuestionId = questionId,
                                    SelectedOption = selectedOption,
                                    IsCorrect = false,
                                    AnsweredAt = savedAt
                                });
                            }
                        }

                        await _context.SaveChangesAsync();

                        totalAnswered = await _context.UserAnswers
                            .AsNoTracking()
                            .CountAsync(ua => ua.ResultId == resultId && ua.SelectedOption != null);

                        await transaction.CommitAsync();
                        break;
                    }
                    catch (DbUpdateException dbEx) when (attempt == 0 && IsUniqueConstraintViolation(dbEx))
                    {
                        await transaction.RollbackAsync();
                        DetachFailedAttemptEntries();
                    }
                    catch
                    {
                        await transaction.RollbackAsync();
                        throw;
                    }
                }

                if (concurrentTerminalStatus != null)
                {
                    return Conflict(new
                    {
                        message = "Phiên làm bài đã kết thúc, không thể lưu đáp án.",
                        code = concurrentTerminalStatus == "Expired" ? "EXAM_EXPIRED" : "EXAM_ALREADY_SUBMITTED",
                        resultId = lockedResult?.ResultId ?? result.ResultId,
                        status = concurrentTerminalStatus
                    });
                }

                var responseTime = AppTimeHelper.NowVietnam();
                var remainingAfterSave = CalculateRemainingSeconds(lockedResult ?? result, exam, responseTime);

                return Ok(new SaveAnswersResponse
                {
                    Message = "Đã lưu câu trả lời.",
                    ResultId = resultId,
                    SavedCount = normalizedItems.Count,
                    TotalAnswered = totalAnswered,
                    ServerTime = AppTimeHelper.ToVietnamOffset(responseTime),
                    RemainingSeconds = remainingAfterSave
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "Lỗi hệ thống.", error = ex.Message });
            }
        }

        private async Task<(bool Ok, IActionResult? ErrorResult, SubmitScoringSummary Summary, string FinalStatus, DateTime SubmitTime)> FinalizeExamAttemptInTransactionAsync(
            ExamResult result,
            SubmitExamRequest? request,
            DateTime submitNow,
            int userId)
        {
            if (result.SnapshotVersion == 0)
            {
                return (false, Conflict(new
                {
                    message = "Phiên làm bài chưa có snapshot hợp lệ, không thể nộp bài.",
                    code = "SNAPSHOT_NOT_READY",
                    resultId = result.ResultId,
                    snapshotVersion = result.SnapshotVersion
                }), default, string.Empty, submitNow);
            }

            if (result.SnapshotVersion != 1)
            {
                return (false, Conflict(new
                {
                    message = "Phiên bản snapshot của phiên làm bài không được hỗ trợ.",
                    code = "SNAPSHOT_VERSION_UNSUPPORTED",
                    resultId = result.ResultId,
                    snapshotVersion = result.SnapshotVersion
                }), default, string.Empty, submitNow);
            }

            var snapshotQuestions = await _context.ExamSnapshotQuestions
                .AsNoTracking()
                .Where(s => s.ResultId == result.ResultId)
                .OrderBy(s => s.QuestionOrder)
                .ToListAsync();

            if (!ValidateSubmitSnapshotIntegrity(result, snapshotQuestions, out var snapshotInvalidReason))
            {
                return (false, Conflict(new
                {
                    message = "Dữ liệu snapshot của phiên thi không hợp lệ hoặc không đầy đủ.",
                    code = "SNAPSHOT_INVALID",
                    resultId = result.ResultId,
                    snapshotVersion = result.SnapshotVersion,
                    reason = snapshotInvalidReason
                }), default, string.Empty, submitNow);
            }

            Exam? examForTiming = null;
            if (!result.EffectiveDeadline.HasValue && !result.TimeLimitMinutes.HasValue)
            {
                examForTiming = await _context.Exams
                    .AsNoTracking()
                    .FirstOrDefaultAsync(e => e.ExamId == result.ExamId);
            }

            if (!TryEvaluateSubmitTime(result, examForTiming, submitNow, out var timeEvaluation))
            {
                return (false, StatusCode(500, new
                {
                    message = "Dữ liệu thời gian của phiên thi không hợp lệ.",
                    code = "SESSION_TIME_INVALID",
                    resultId = result.ResultId
                }), default, string.Empty, submitNow);
            }

            var submitTime = timeEvaluation.SubmitTime;
            var submitClassification = timeEvaluation.Classification;

            // Quy tắc 4.5.A & 4.5.C: Sau EffectiveEndTime (cả Grace Period lẫn Expired),
            // BỎ QUA toàn bộ payload đáp án mới, chỉ chấm từ UserAnswers đã lưu trong DB.
            bool allowAnswerPayload = submitClassification == SubmitWindowClassification.SubmittedWithinTime;
            Dictionary<int, string?> submittedAnswersMap;
            if (!allowAnswerPayload)
            {
                submittedAnswersMap = new Dictionary<int, string?>();
            }
            else
            {
                if (!TryValidateAndNormalizeSubmitPayload(
                    request,
                    snapshotQuestions,
                    out submittedAnswersMap,
                    out var payloadErrorResult))
                {
                    return (false, payloadErrorResult!, default, string.Empty, submitNow);
                }
            }

            var existingAnswers = await _context.UserAnswers
                .Where(ua => ua.ResultId == result.ResultId)
                .ToDictionaryAsync(ua => ua.QuestionId);

            var finalUserAnswers = new List<UserAnswer>(snapshotQuestions.Count);

            // Hợp nhất Snapshot + Autosave + Payload theo Phương án A (không tạo UserAnswer cho câu chưa từng trả lời)
            foreach (var snapshot in snapshotQuestions)
            {
                existingAnswers.TryGetValue(snapshot.QuestionId, out var existingUa);

                string? payloadOption = null;
                bool hasSubmittedOverride = allowAnswerPayload
                    && submittedAnswersMap.TryGetValue(snapshot.QuestionId, out payloadOption);

                string? selectedOption;
                if (hasSubmittedOverride)
                {
                    selectedOption = payloadOption;
                }
                else if (existingUa != null)
                {
                    selectedOption = WrongQuestionService.NormalizeSelectedOption(existingUa.SelectedOption);
                }
                else
                {
                    selectedOption = null;
                }

                bool isCorrect = !string.IsNullOrEmpty(selectedOption)
                    && string.Equals(snapshot.CorrectOption.Trim(), selectedOption, StringComparison.OrdinalIgnoreCase);

                if (existingUa != null)
                {
                    if (hasSubmittedOverride && !string.Equals(
                        WrongQuestionService.NormalizeSelectedOption(existingUa.SelectedOption),
                        selectedOption,
                        StringComparison.Ordinal))
                    {
                        existingUa.SelectedOption = selectedOption;
                        existingUa.AnsweredAt = submitTime;
                    }

                    existingUa.IsCorrect = isCorrect;
                    finalUserAnswers.Add(existingUa);
                }
                else if (selectedOption != null)
                {
                    var newUa = new UserAnswer
                    {
                        ResultId = result.ResultId,
                        QuestionId = snapshot.QuestionId,
                        SelectedOption = selectedOption,
                        IsCorrect = isCorrect,
                        AnsweredAt = submitTime
                    };
                    _context.UserAnswers.Add(newUa);
                    finalUserAnswers.Add(newUa);
                }
            }

            var scoringSummary = CalculateScale10Scoring(snapshotQuestions.Count, finalUserAnswers);
            var finalStatus = submitClassification == SubmitWindowClassification.Expired
                ? "Expired"
                : "Submitted";

            result.TotalQuestions = scoringSummary.TotalQuestions;
            result.CorrectAnswers = scoringSummary.CorrectAnswers;
            result.Score = (double)scoringSummary.Score;
            result.Percentage = scoringSummary.Percentage;
            result.ScoringVersion = scoringSummary.ScoringVersion;
            result.SubmitTime = submitTime;
            result.Status = finalStatus;

            // Đồng bộ WrongQuestionProgress theo toàn bộ ExamSnapshotQuestions LEFT JOIN finalUserAnswers (bao gồm cả câu bỏ trống)
            var finalAnswerMap = finalUserAnswers.ToDictionary(ua => ua.QuestionId);
            var missedQuestionIds = snapshotQuestions
                .Select(sq => sq.QuestionId)
                .Where(qId =>
                {
                    if (!finalAnswerMap.TryGetValue(qId, out var ua))
                        return true;

                    var normalized = WrongQuestionService.NormalizeSelectedOption(ua.SelectedOption);
                    if (normalized == null)
                        return true;

                    return !ua.IsCorrect;
                })
                .Distinct()
                .OrderBy(qId => qId)
                .ToList();

            await _wrongQuestionService.SyncMissedQuestionsInTransactionAsync(
                userId,
                result.ResultId,
                submitTime,
                missedQuestionIds);

            return (true, null, scoringSummary, finalStatus, submitTime);
        }

        [HttpGet("active-session")]
        public async Task<IActionResult> GetActiveSession()
        {
            try
            {
                if (!TryGetCurrentUserId(out int userId))
                    return Unauthorized(new { message = "Thông tin xác thực không hợp lệ." });

                var active = await _context.ExamResults
                    .AsNoTracking()
                    .Where(r => r.UserId == userId && r.Status == "In_Progress")
                    .OrderByDescending(r => r.StartTime)
                    .ThenByDescending(r => r.ResultId)
                    .FirstOrDefaultAsync();

                if (active == null)
                    return Ok(new { hasActiveSession = false });

                var exam = await _context.Exams
                    .AsNoTracking()
                    .Where(e => e.ExamId == active.ExamId)
                    .Select(e => new { e.Title, e.TimeLimit })
                    .FirstOrDefaultAsync();

                var now = AppTimeHelper.NowVietnam();
                var examStub = exam == null ? null : new Exam { TimeLimit = exam.TimeLimit };
                if (!ExamTimingHelper.TryGetEffectiveEndAndGraceTime(active, examStub, out var effectiveEndTime, out var graceEndTime))
                {
                    return Ok(new { hasActiveSession = false });
                }

                if (now > graceEndTime)
                {
                    // Chốt thụ động Expired theo cơ chế idempotent
                    await _finalizationService.TryFinalizeExpiredSessionAsync(active.ResultId, userId, now);
                    return Ok(new
                    {
                        hasActiveSession = false,
                        expiredResultId = active.ResultId
                    });
                }

                int remainingSeconds = (int)Math.Max(0, Math.Floor((effectiveEndTime - now).TotalSeconds));
                bool inGracePeriod = now > effectiveEndTime && now <= graceEndTime;

                return Ok(new
                {
                    hasActiveSession = true,
                    resultId = active.ResultId,
                    examId = active.ExamId,
                    examTitle = exam?.Title,
                    exitCount = active.ExitCount,
                    remainingSeconds,
                    isReadOnly = inGracePeriod,
                    inGracePeriod,
                    effectiveDeadline = AppTimeHelper.ToVietnamOffset(effectiveEndTime),
                    serverTime = AppTimeHelper.ToVietnamOffset(now)
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "GetActiveSession failed.");
                return StatusCode(500, new { message = "Lỗi hệ thống.", error = ex.Message });
            }
        }

        [HttpPost("{resultId}/exit")]
        public async Task<IActionResult> RecordExamExit(int resultId, [FromBody] SubmitExamRequest? request = null)
        {
            try
            {
                if (!TryGetCurrentUserId(out int userId))
                    return Unauthorized(new { message = "Thông tin xác thực không hợp lệ." });

                if (resultId <= 0)
                    return BadRequest(new { message = "ResultId không hợp lệ." });

                for (int attempt = 1; attempt <= WrongQuestionService.MaxConcurrencyAttempts; attempt++)
                {
                    var exitNow = AppTimeHelper.NowVietnam();
                    await using var transaction = await _context.Database.BeginTransactionAsync();
                    try
                    {
                        var result = await LockExamResultForUpdateAsync(resultId, userId, trackEntity: true);
                        if (result == null)
                        {
                            await transaction.RollbackAsync();
                            return NotFound(new { message = "Không tìm thấy phiên làm bài." });
                        }

                        if (result.Status != "In_Progress")
                        {
                            await transaction.RollbackAsync();
                            return Ok(new
                            {
                                forcedSubmit = false,
                                alreadyCompleted = true,
                                exitCount = result.ExitCount,
                                remainingExits = 0,
                                resultId = result.ResultId,
                                status = result.Status,
                                message = "Phiên làm bài đã kết thúc."
                            });
                        }

                        result.ExitCount += 1;

                        if (result.ExitCount == 1)
                        {
                            if (request?.Answers != null && request.Answers.Count > 0 && result.SnapshotVersion == 1)
                            {
                                Exam? exitExam = null;
                                if (!result.EffectiveDeadline.HasValue && !result.TimeLimitMinutes.HasValue)
                                {
                                    exitExam = await _context.Exams
                                        .AsNoTracking()
                                        .FirstOrDefaultAsync(e => e.ExamId == result.ExamId);
                                }

                                // Quy tắc 4.5.A: chỉ lưu nháp đáp án mới khi now <= EffectiveEndTime
                                var withinTime = TryEvaluateSubmitTime(result, exitExam, exitNow, out var eval)
                                    && eval.Classification == SubmitWindowClassification.SubmittedWithinTime;

                                if (withinTime)
                                {
                                    var snapshotQuestions = await _context.ExamSnapshotQuestions
                                        .AsNoTracking()
                                        .Where(s => s.ResultId == resultId)
                                        .OrderBy(s => s.QuestionOrder)
                                        .ToListAsync();

                                    if (TryValidateAndNormalizeSubmitPayload(request, snapshotQuestions, out var draftMap, out _))
                                    {
                                        var existingMap = await _context.UserAnswers
                                            .Where(ua => ua.ResultId == resultId && draftMap.Keys.Contains(ua.QuestionId))
                                            .ToDictionaryAsync(ua => ua.QuestionId);

                                        foreach (var (qId, opt) in draftMap)
                                        {
                                            if (existingMap.TryGetValue(qId, out var existingUa))
                                            {
                                                existingUa.SelectedOption = opt;
                                                existingUa.IsCorrect = false;
                                                existingUa.AnsweredAt = exitNow;
                                            }
                                            else if (opt != null)
                                            {
                                                _context.UserAnswers.Add(new UserAnswer
                                                {
                                                    ResultId = resultId,
                                                    QuestionId = qId,
                                                    SelectedOption = opt,
                                                    IsCorrect = false,
                                                    AnsweredAt = exitNow
                                                });
                                            }
                                        }
                                    }
                                }
                            }

                            await _context.SaveChangesAsync();
                            await transaction.CommitAsync();

                            return Ok(new
                            {
                                forcedSubmit = false,
                                alreadyCompleted = false,
                                exitCount = result.ExitCount,
                                remainingExits = 1,
                                resultId = result.ResultId,
                                status = result.Status,
                                message = "Bạn đã thoát khỏi bài thi lần 1. Nếu thoát thêm lần nữa, hệ thống sẽ cưỡng chế nộp bài."
                            });
                        }

                        // Lần thoát thứ 2 trở lên: cưỡng chế nộp bài
                        var finalizeOutcome = await FinalizeExamAttemptInTransactionAsync(result, request, exitNow, userId);
                        if (!finalizeOutcome.Ok)
                        {
                            await transaction.RollbackAsync();
                            return finalizeOutcome.ErrorResult!;
                        }

                        await _context.SaveChangesAsync();
                        await transaction.CommitAsync();

                        return Ok(new
                        {
                            forcedSubmit = true,
                            alreadyCompleted = false,
                            exitCount = result.ExitCount,
                            remainingExits = 0,
                            resultId = result.ResultId,
                            status = finalizeOutcome.FinalStatus,
                            scoringVersion = finalizeOutcome.Summary.ScoringVersion,
                            score = finalizeOutcome.Summary.Score,
                            maxScore = finalizeOutcome.Summary.MaxScore,
                            percentage = finalizeOutcome.Summary.Percentage,
                            passed = finalizeOutcome.Summary.Passed,
                            message = "Bạn đã thoát khỏi bài thi lần thứ 2. Hệ thống đã cưỡng chế nộp bài thi."
                        });
                    }
                    catch (Exception ex) when (attempt < WrongQuestionService.MaxConcurrencyAttempts && WrongQuestionService.IsRetryableConcurrencyException(ex))
                    {
                        await transaction.RollbackAsync();
                        _context.ChangeTracker.Clear();
                        await Task.Delay(Random.Shared.Next(20, 51));
                    }
                    catch
                    {
                        await transaction.RollbackAsync();
                        _context.ChangeTracker.Clear();
                        throw;
                    }
                }

                return StatusCode(500, new
                {
                    message = "Đã xảy ra lỗi hệ thống. Vui lòng thử lại sau.",
                    code = "INTERNAL_SERVER_ERROR"
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "RecordExamExit failed for ResultId={ResultId}", resultId);
                return StatusCode(500, new
                {
                    message = "Đã xảy ra lỗi hệ thống. Vui lòng thử lại sau.",
                    code = "INTERNAL_SERVER_ERROR"
                });
            }
        }

        [HttpPost("{resultId}/submit")]
        public async Task<IActionResult> SubmitExam(int resultId, [FromBody] SubmitExamRequest? request)
        {
            try
            {
                if (!TryGetCurrentUserId(out int userId))
                    return Unauthorized();

                for (int attempt = 1; attempt <= WrongQuestionService.MaxConcurrencyAttempts; attempt++)
                {
                    var submitNow = AppTimeHelper.NowVietnam();
                    ExamResult? result;

                    await using var transaction = await _context.Database.BeginTransactionAsync();
                    try
                    {
                        result = await LockExamResultForUpdateAsync(resultId, userId, trackEntity: true);
                        if (result == null || result.Status != "In_Progress")
                        {
                            await transaction.RollbackAsync();
                            return NotFound(new { message = "Không tìm thấy bài thi đang làm." });
                        }

                        var finalizeOutcome = await FinalizeExamAttemptInTransactionAsync(result, request, submitNow, userId);
                        if (!finalizeOutcome.Ok)
                        {
                            await transaction.RollbackAsync();
                            return finalizeOutcome.ErrorResult!;
                        }

                        await _context.SaveChangesAsync();
                        await transaction.CommitAsync();

                        var scoringSummary = finalizeOutcome.Summary;
                        var finalStatus = finalizeOutcome.FinalStatus;
                        var submitTime = finalizeOutcome.SubmitTime;

                        int totalMinutesTaken = result.StartTime.HasValue
                            ? (int)Math.Max(0, Math.Floor((submitTime - result.StartTime.Value).TotalMinutes))
                            : 0;

                        return Ok(new
                        {
                            message = finalStatus == "Expired"
                                ? "Hết thời gian nộp bài, hệ thống đã ghi nhận kết quả từ đáp án đã lưu."
                                : "Nộp bài thành công!",
                            resultId = result.ResultId,
                            status = finalStatus,
                            scoringVersion = scoringSummary.ScoringVersion,
                            score = scoringSummary.Score,
                            maxScore = scoringSummary.MaxScore,
                            percentage = scoringSummary.Percentage,
                            passed = scoringSummary.Passed,
                            totalQuestions = scoringSummary.TotalQuestions,
                            correctAnswers = scoringSummary.CorrectAnswers,
                            correctCount = scoringSummary.CorrectAnswers,
                            wrongCount = scoringSummary.WrongCount,
                            blankCount = scoringSummary.BlankCount,
                            totalAnswered = scoringSummary.TotalAnswered,
                            timeTaken = $"{totalMinutesTaken} phút"
                        });
                    }
                    catch (Exception ex) when (attempt < WrongQuestionService.MaxConcurrencyAttempts && WrongQuestionService.IsRetryableConcurrencyException(ex))
                    {
                        await transaction.RollbackAsync();
                        _context.ChangeTracker.Clear();
                        _logger.LogWarning(
                            ex,
                            "Transient concurrency error during SubmitExam (ResultId={ResultId}, UserId={UserId}, Attempt={Attempt}/{Max})",
                            resultId, userId, attempt, WrongQuestionService.MaxConcurrencyAttempts);
                        await Task.Delay(Random.Shared.Next(20, 51));
                    }
                    catch
                    {
                        await transaction.RollbackAsync();
                        _context.ChangeTracker.Clear();
                        throw;
                    }
                }

                return StatusCode(500, new
                {
                    message = "Đã xảy ra lỗi hệ thống. Vui lòng thử lại sau.",
                    code = "INTERNAL_SERVER_ERROR"
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "SubmitExam failed for ResultId={ResultId}", resultId);
                return StatusCode(500, new
                {
                    message = "Đã xảy ra lỗi hệ thống. Vui lòng thử lại sau.",
                    code = "INTERNAL_SERVER_ERROR"
                });
            }
        }

        [HttpGet("{resultId}")]
        public async Task<IActionResult> GetResult(int resultId)
        {
            try
            {
                if (!TryGetCurrentUserId(out int userId))
                    return Unauthorized(new { message = "Thông tin xác thực không hợp lệ." });

                if (resultId <= 0)
                    return BadRequest(new { message = "ResultId không hợp lệ." });

                bool isAdmin = User.IsInRole("Admin");
                var result = await _context.ExamResults
                    .AsNoTracking()
                    .FirstOrDefaultAsync(r => r.ResultId == resultId && (isAdmin || r.UserId == userId));

                if (result == null)
                    return NotFound(new { message = "Không tìm thấy kết quả bài thi." });

                if (result.Status == "In_Progress")
                {
                    return Conflict(new
                    {
                        message = "Bài thi đang trong quá trình làm, chưa thể xem kết quả.",
                        code = "EXAM_IN_PROGRESS",
                        resultId = result.ResultId,
                        status = result.Status
                    });
                }

                if (result.Status != "Submitted" && result.Status != "Expired")
                {
                    return Conflict(new
                    {
                        message = "Trạng thái bài thi không hợp lệ để xem kết quả.",
                        code = "EXAM_RESULT_UNAVAILABLE",
                        resultId = result.ResultId,
                        status = result.Status
                    });
                }

                var exam = await _context.Exams
                    .AsNoTracking()
                    .Where(e => e.ExamId == result.ExamId)
                    .Select(e => new { e.Title, e.TotalScore })
                    .FirstOrDefaultAsync();

                var metrics = ResolveResultMetrics(
                    result.Status,
                    result.ScoringVersion,
                    result.Score,
                    result.Percentage,
                    exam?.TotalScore);

                if (result.SnapshotVersion >= 1)
                {
                    var snapshotQuestions = await _context.ExamSnapshotQuestions
                        .AsNoTracking()
                        .Where(s => s.ResultId == resultId)
                        .OrderBy(s => s.QuestionOrder)
                        .ToListAsync();

                    var userAnswerMap = await _context.UserAnswers
                        .AsNoTracking()
                        .Where(ua => ua.ResultId == resultId)
                        .ToDictionaryAsync(ua => ua.QuestionId);

                    var snapshotAnswers = snapshotQuestions.Select(sq =>
                    {
                        userAnswerMap.TryGetValue(sq.QuestionId, out var ua);

                        string? selectedOption = ua == null || string.IsNullOrWhiteSpace(ua.SelectedOption)
                            ? null
                            : ua.SelectedOption.Trim().ToUpperInvariant();

                        bool isCorrect = ua != null && !string.IsNullOrEmpty(selectedOption) && ua.IsCorrect;

                        return new
                        {
                            questionId = sq.QuestionId,
                            questionOrder = sq.QuestionOrder,
                            content = sq.QuestionContent,
                            optionA = sq.OptionA,
                            optionB = sq.OptionB,
                            optionC = sq.OptionC,
                            optionD = sq.OptionD,
                            selectedOption,
                            correctOption = sq.CorrectOption.Trim(),
                            isCorrect,
                            explanation = sq.Explanation,
                            imageUrl = sq.ImageUrl
                        };
                    }).ToList();

                    int snapshotTotalQuestions = snapshotQuestions.Count;
                    int correctCount = snapshotAnswers.Count(a => a.isCorrect);
                    int totalAnswered = snapshotAnswers.Count(a => a.selectedOption != null);
                    int wrongCount = totalAnswered - correctCount;
                    int blankCount = snapshotTotalQuestions - totalAnswered;

                    return Ok(new
                    {
                        ResultInfo = new
                        {
                            result.ResultId,
                            ExamTitle = exam?.Title,
                            result.Score,
                            MaxScore = metrics.MaxScore,
                            Percentage = metrics.Percentage,
                            Passed = metrics.Passed,
                            result.ScoringVersion,
                            result.SnapshotVersion,
                            TotalQuestions = result.TotalQuestions ?? snapshotTotalQuestions,
                            CorrectAnswers = result.CorrectAnswers ?? correctCount,
                            result.StartTime,
                            result.SubmitTime,
                            result.Status,
                            result.ExitCount
                        },
                        Summary = new
                        {
                            TotalQuestions = snapshotTotalQuestions,
                            Correct = correctCount,
                            Wrong = wrongCount,
                            Blank = blankCount,
                            TotalAnswered = totalAnswered
                        },
                        Answers = snapshotAnswers
                    });
                }

                // Legacy SnapshotVersion == 0: giữ nguyên đường đọc từ QuestionBank/UserAnswers, không tự diễn giải lại điểm lịch sử
                var legacyAnswers = await (from ua in _context.UserAnswers.AsNoTracking()
                                           join q in _context.QuestionBank.AsNoTracking() on ua.QuestionId equals q.QuestionId
                                           where ua.ResultId == resultId
                                           orderby ua.AnswerId
                                           select new
                                           {
                                               ua.QuestionId,
                                               q.Content,
                                               q.OptionA,
                                               q.OptionB,
                                               q.OptionC,
                                               q.OptionD,
                                               ua.SelectedOption,
                                               CorrectOption = q.CorrectOption,
                                               ua.IsCorrect,
                                               q.ScorePerQuestion,
                                               q.Explanation,
                                               q.ImageUrl
                                           }).ToListAsync();

                int legacyCorrect = legacyAnswers.Count(a => a.IsCorrect == true);
                int legacyWrong = legacyAnswers.Count(a => a.IsCorrect == false);
                int legacyTotalAnswered = legacyAnswers.Count(a => !string.IsNullOrWhiteSpace(a.SelectedOption));
                int legacyTotalQuestions = result.TotalQuestions ?? legacyAnswers.Count;

                return Ok(new
                {
                    ResultInfo = new
                    {
                        result.ResultId,
                        ExamTitle = exam?.Title,
                        result.Score,
                        MaxScore = metrics.MaxScore,
                        Percentage = metrics.Percentage,
                        Passed = metrics.Passed,
                        result.ScoringVersion,
                        result.SnapshotVersion,
                        TotalQuestions = legacyTotalQuestions,
                        CorrectAnswers = result.CorrectAnswers ?? legacyCorrect,
                        result.StartTime,
                        result.SubmitTime,
                        result.Status,
                        result.ExitCount
                    },
                    Summary = new
                    {
                        TotalQuestions = legacyAnswers.Count,
                        Correct = legacyCorrect,
                        Wrong = legacyWrong,
                        Blank = Math.Max(0, legacyTotalQuestions - legacyTotalAnswered),
                        TotalAnswered = legacyTotalAnswered
                    },
                    Answers = legacyAnswers
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "Lỗi hệ thống.", error = ex.Message });
            }
        }

        [HttpGet("my-history")]
        public async Task<IActionResult> GetMyHistory()
        {
            try
            {
                if (!TryGetCurrentUserId(out int userId))
                    return Unauthorized(new { message = "Thông tin xác thực không hợp lệ." });

                var rawHistory = await (from r in _context.ExamResults.AsNoTracking()
                                        join e in _context.Exams.AsNoTracking() on r.ExamId equals e.ExamId
                                        where r.UserId == userId
                                        orderby r.StartTime descending
                                        select new
                                        {
                                            r.ResultId,
                                            e.ExamId,
                                            e.Title,
                                            e.Category,
                                            r.Score,
                                            ExamTotalScore = e.TotalScore,
                                            r.StartTime,
                                            r.SubmitTime,
                                            r.Status,
                                            r.Percentage,
                                            r.CorrectAnswers,
                                            r.TotalQuestions,
                                            r.ScoringVersion,
                                            r.SnapshotVersion
                                        }).ToListAsync();

                var history = rawHistory.Select(item =>
                {
                    var metrics = ResolveResultMetrics(
                        item.Status,
                        item.ScoringVersion,
                        item.Score,
                        item.Percentage,
                        item.ExamTotalScore);

                    return new
                    {
                        item.ResultId,
                        item.ExamId,
                        item.Title,
                        item.Category,
                        item.Score,
                        MaxScore = metrics.MaxScore,
                        item.StartTime,
                        item.SubmitTime,
                        item.Status,
                        Percentage = metrics.Percentage,
                        Passed = metrics.Passed,
                        item.CorrectAnswers,
                        item.TotalQuestions,
                        item.ScoringVersion,
                        item.SnapshotVersion
                    };
                }).ToList();

                return Ok(history);
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "Lỗi hệ thống.", error = ex.Message });
            }
        }

        [HttpGet("wrong-questions")]
        public async Task<IActionResult> GetWrongQuestions(
            [FromQuery] int page = 1,
            [FromQuery] int pageSize = 10,
            [FromQuery] string? search = null,
            [FromQuery] int? examId = null,
            [FromQuery] string? category = null)
        {
            try
            {
                if (!TryGetCurrentUserId(out int userId))
                    return Unauthorized(new { message = "Thông tin xác thực không hợp lệ." });

                var response = await _wrongQuestionService.GetWrongQuestionsAsync(
                    userId, page, pageSize, search, examId, category);

                return Ok(response);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "GetWrongQuestions failed.");
                return StatusCode(500, new
                {
                    message = "Đã xảy ra lỗi hệ thống. Vui lòng thử lại sau.",
                    code = "INTERNAL_SERVER_ERROR"
                });
            }
        }

        [HttpPost("wrong-questions/{questionId}/practice")]
        public async Task<IActionResult> PracticeWrongQuestion(
            int questionId,
            [FromBody] PracticeWrongQuestionRequest? request)
        {
            try
            {
                if (!TryGetCurrentUserId(out int userId))
                    return Unauthorized(new { message = "Thông tin xác thực không hợp lệ." });

                if (questionId <= 0)
                {
                    return BadRequest(new
                    {
                        message = "QuestionId không hợp lệ.",
                        code = "INVALID_QUESTION_ID"
                    });
                }

                var selectedOption = WrongQuestionService.NormalizeSelectedOption(request?.SelectedOption);
                if (selectedOption is not ("A" or "B" or "C" or "D"))
                {
                    return BadRequest(new
                    {
                        message = "Đáp án lựa chọn không hợp lệ. Vui lòng chọn A, B, C hoặc D.",
                        code = "INVALID_SELECTED_OPTION"
                    });
                }

                var outcome = await _wrongQuestionService.PracticeWrongQuestionAsync(
                    userId, questionId, selectedOption);

                return outcome.StatusCode switch
                {
                    200 => Ok(outcome.Data),
                    400 => BadRequest(new { message = outcome.Message, code = outcome.Code }),
                    404 => NotFound(new { message = outcome.Message, code = outcome.Code }),
                    409 => Conflict(new { message = outcome.Message, code = outcome.Code, questionId = outcome.QuestionId }),
                    _ => StatusCode(500, new { message = outcome.Message, code = outcome.Code })
                };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "PracticeWrongQuestion failed for QuestionId={QuestionId}", questionId);
                return StatusCode(500, new
                {
                    message = "Đã xảy ra lỗi hệ thống. Vui lòng thử lại sau.",
                    code = "INTERNAL_SERVER_ERROR"
                });
            }
        }

        [HttpPost("wrong-questions/{questionId}/dismiss")]
        public async Task<IActionResult> DismissWrongQuestion(int questionId)
        {
            try
            {
                if (!TryGetCurrentUserId(out int userId))
                    return Unauthorized(new { message = "Thông tin xác thực không hợp lệ." });

                if (questionId <= 0)
                {
                    return BadRequest(new
                    {
                        message = "QuestionId không hợp lệ.",
                        code = "INVALID_QUESTION_ID"
                    });
                }

                var outcome = await _wrongQuestionService.DismissWrongQuestionAsync(userId, questionId);

                return outcome.StatusCode switch
                {
                    200 => Ok(outcome.Data),
                    400 => BadRequest(new { message = outcome.Message, code = outcome.Code }),
                    404 => NotFound(new { message = outcome.Message, code = outcome.Code }),
                    409 => Conflict(new { message = outcome.Message, code = outcome.Code, questionId = outcome.QuestionId }),
                    _ => StatusCode(500, new { message = outcome.Message, code = outcome.Code })
                };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "DismissWrongQuestion failed for QuestionId={QuestionId}", questionId);
                return StatusCode(500, new
                {
                    message = "Đã xảy ra lỗi hệ thống. Vui lòng thử lại sau.",
                    code = "INTERNAL_SERVER_ERROR"
                });
            }
        }

        [HttpPost("wrong-questions/{questionId}/ask-ai")]
        [EnableRateLimiting("WrongQuestionsAskAiPolicy")]
        public async Task<IActionResult> AskAiWrongQuestion(
            int questionId,
            CancellationToken cancellationToken)
        {
            ActiveUserAiTurn? activeTurn = null;
            try
            {
                var access = await _tutorSecurityGuard.ValidateStudentAiAccessAsync(
                    User,
                    blockWhenExamInProgress: true,
                    ct: cancellationToken,
                    registerActiveTurn: true);

                if (!access.Allowed || !access.UserId.HasValue)
                {
                    var payload = TutorSecurityGuard.BuildErrorPayload(access);
                    return access.HttpStatusCode == StatusCodes.Status401Unauthorized
                        ? Unauthorized(payload)
                        : StatusCode(access.HttpStatusCode, payload);
                }

                activeTurn = access.ActiveTurn;
                int userId = access.UserId.Value;

                if (questionId <= 0)
                {
                    return BadRequest(new
                    {
                        message = "QuestionId không hợp lệ.",
                        code = "INVALID_QUESTION_ID"
                    });
                }

                if (activeTurn?.InterruptedByExam == true)
                {
                    return StatusCode(
                        StatusCodes.Status403Forbidden,
                        TutorSecurityGuard.BuildExamInterruptedPayload(activeTurn.InterruptResultId, activeTurn.InterruptExamId));
                }

                var userRole = access.IsAdmin ? "Admin" : "User";
                var correlationId = Request.Headers["X-Correlation-Id"].FirstOrDefault();
                using var linkedCts = activeTurn != null
                    ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, activeTurn.Token)
                    : null;
                var effectiveCt = linkedCts?.Token ?? cancellationToken;

                var outcome = await _wrongQuestionService.AskAiWrongQuestionAsync(
                    userId, questionId, effectiveCt, userRole, correlationId);

                if (activeTurn?.InterruptedByExam == true)
                {
                    return StatusCode(
                        StatusCodes.Status403Forbidden,
                        TutorSecurityGuard.BuildExamInterruptedPayload(activeTurn.InterruptResultId, activeTurn.InterruptExamId));
                }

                // Chốt kiểm tra DB cuối trước khi trả 200 OK (chống đua micro-second với StartExam)
                if (outcome.StatusCode == 200)
                {
                    var finalCheck = await _tutorSecurityGuard.CheckActiveInProgressFinalAsync(userId, cancellationToken);
                    if (!finalCheck.Allowed)
                    {
                        return StatusCode(finalCheck.HttpStatusCode, TutorSecurityGuard.BuildErrorPayload(finalCheck));
                    }
                }

                if (outcome.RetryAfterSeconds.HasValue)
                {
                    Response.Headers["Retry-After"] = outcome.RetryAfterSeconds.Value.ToString();
                }

                return outcome.StatusCode switch
                {
                    200 => Ok(outcome.Data),
                    400 => BadRequest(new { message = outcome.Message, code = outcome.Code }),
                    404 => NotFound(new { message = outcome.Message, code = outcome.Code }),
                    409 => Conflict(new { message = outcome.Message, code = outcome.Code, questionId = outcome.QuestionId }),
                    413 => StatusCode(413, new { message = outcome.Message, code = outcome.Code }),
                    429 => StatusCode(429, new { message = outcome.Message, code = outcome.Code, retryAfterSeconds = outcome.RetryAfterSeconds }),
                    503 => StatusCode(503, new { message = outcome.Message, code = outcome.Code }),
                    504 => StatusCode(504, new { message = outcome.Message, code = outcome.Code }),
                    _ => StatusCode(500, new { message = outcome.Message, code = outcome.Code })
                };
            }
            catch (OperationCanceledException) when (activeTurn?.InterruptedByExam == true)
            {
                return StatusCode(
                    StatusCodes.Status403Forbidden,
                    TutorSecurityGuard.BuildExamInterruptedPayload(activeTurn.InterruptResultId, activeTurn.InterruptExamId));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return new EmptyResult();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "AskAiWrongQuestion failed for QuestionId={QuestionId}", questionId);
                return StatusCode(500, new
                {
                    message = "Đã xảy ra lỗi hệ thống. Vui lòng thử lại sau.",
                    code = "INTERNAL_SERVER_ERROR"
                });
            }
            finally
            {
                activeTurn?.Dispose();
            }
        }
    }


    public class StartExamRequest
    {
        public int ExamId { get; set; }
    }

    public class SubmitExamRequest
    {
        public List<AnswerItem> Answers { get; set; } = new();
    }

    public class AnswerItem
    {
        public int QuestionId { get; set; }
        public string? SelectedOption { get; set; }
    }

    public class ExamSessionResponse
    {
        public string Message { get; set; } = string.Empty;
        public bool Resumed { get; set; }
        public int ResultId { get; set; }
        public int ExamId { get; set; }
        public int? AssignmentId { get; set; }
        public int SnapshotVersion { get; set; }
        public int ExitCount { get; set; }
        public ExamSessionInfoDto ExamInfo { get; set; } = new();
        public DateTimeOffset StartTime { get; set; }
        public DateTimeOffset ServerTime { get; set; }
        public DateTimeOffset? EffectiveDeadline { get; set; }
        public int RemainingSeconds { get; set; }
        public bool IsReadOnly { get; set; }
        public bool InGracePeriod { get; set; }
        public int TotalQuestions { get; set; }
        public List<ExamSessionQuestionDto> Questions { get; set; } = new();
        public List<SavedAnswerDto> SavedAnswers { get; set; } = new();
    }

    public class ExamSessionInfoDto
    {
        public int ExamId { get; set; }
        public string? Title { get; set; }
        public string? Description { get; set; }
        public string? Category { get; set; }
        public int TimeLimit { get; set; }
    }

    public class ExamSessionQuestionDto
    {
        public int QuestionId { get; set; }
        public string QuestionContent { get; set; } = string.Empty;
        public string OptionA { get; set; } = string.Empty;
        public string OptionB { get; set; } = string.Empty;
        public string? OptionC { get; set; }
        public string? OptionD { get; set; }
        public int QuestionOrder { get; set; }
        public string? ImageUrl { get; set; }
    }

    public class SavedAnswerDto
    {
        public int QuestionId { get; set; }
        public string? SelectedOption { get; set; }
    }

    public class SaveAnswersRequest
    {
        public List<SaveAnswerItemDto> Answers { get; set; } = new();
    }

    public class SaveAnswerItemDto
    {
        public int QuestionId { get; set; }
        public string? SelectedOption { get; set; }
    }

    public class SaveAnswersResponse
    {
        public string Message { get; set; } = string.Empty;
        public int ResultId { get; set; }
        public int SavedCount { get; set; }
        public int TotalAnswered { get; set; }
        public DateTimeOffset ServerTime { get; set; }
        public int RemainingSeconds { get; set; }
    }
}
