using System;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using QuizApi.Models;
using QuizApi.Services;
using QuizApi.Services.Tutor;

namespace QuizApi.Controllers
{
    public sealed class CreateTutorConversationRequest
    {
        public string? Title { get; set; }
    }

    public sealed class RenameTutorConversationRequest
    {
        public string? Title { get; set; }
    }

    public sealed class TutorMessageFeedbackRequest
    {
        public short? Feedback { get; set; }
    }

    /// <summary>
    /// Controller chuyên biệt cho phân hệ Gia sư AI Học viên (Pha 3):
    /// đa hội thoại bền vững theo UserId, đánh giá Thích/Không thích, quota ngày, và lượt chạy sống SSE + data-buoc.
    /// Mọi endpoint đều đi qua TutorSecurityGuard (Pha 0).
    /// </summary>
    [Authorize]
    [ApiController]
    [Route("api/tutor")]
    public class TutorConversationsController : ControllerBase
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
        };

        private readonly TutorSecurityGuard _securityGuard;
        private readonly TutorConversationService _conversationService;
        private readonly TutorLiveRunHub _liveRunHub;
        private readonly UserAiDailyQuotaService? _dailyQuota;
        private readonly IServiceScopeFactory _scopeFactory;

        public TutorConversationsController(
            TutorSecurityGuard securityGuard,
            TutorConversationService conversationService,
            TutorLiveRunHub liveRunHub,
            UserAiDailyQuotaService? dailyQuota,
            IServiceScopeFactory scopeFactory)
        {
            _securityGuard = securityGuard;
            _conversationService = conversationService;
            _liveRunHub = liveRunHub;
            _dailyQuota = dailyQuota;
            _scopeFactory = scopeFactory;
        }

        private IActionResult BuildAccessDenied(TutorAccessCheckResult access)
        {
            var payload = TutorSecurityGuard.BuildErrorPayload(access);
            return access.HttpStatusCode == StatusCodes.Status401Unauthorized
                ? Unauthorized(payload)
                : StatusCode(access.HttpStatusCode, payload);
        }

        [HttpGet("conversations")]
        public async Task<IActionResult> ListConversations(CancellationToken ct = default)
        {
            var access = await _securityGuard.ValidateStudentAiAccessAsync(User, blockWhenExamInProgress: true, ct: ct);
            if (!access.Allowed || !access.UserId.HasValue || string.IsNullOrWhiteSpace(access.Username))
            {
                return BuildAccessDenied(access);
            }

            var userId = access.UserId.Value;
            var conversations = await _conversationService.ListConversationsAsync(
                userId,
                access.Username,
                convId => _liveRunHub.GetActiveRunIdForConversation(userId, convId),
                ct);

            return Ok(new { conversations });
        }

        [HttpPost("conversations")]
        public async Task<IActionResult> CreateConversation(
            [FromBody] CreateTutorConversationRequest? request = null,
            CancellationToken ct = default)
        {
            var access = await _securityGuard.ValidateStudentAiAccessAsync(User, blockWhenExamInProgress: true, ct: ct);
            if (!access.Allowed || !access.UserId.HasValue)
            {
                return BuildAccessDenied(access);
            }

            var (conv, errorCode, errorMessage) = await _conversationService.CreateConversationAsync(
                access.UserId.Value,
                request?.Title,
                ct);

            if (conv == null)
            {
                return BadRequest(new { message = errorMessage, code = errorCode });
            }

            return StatusCode(StatusCodes.Status201Created, new
            {
                conversationId = conv.ConversationId,
                title = conv.Title,
                createdAt = conv.CreatedAt,
                updatedAt = conv.UpdatedAt,
                messageCount = 0,
                lastPreview = (string?)null,
                activeRunId = (string?)null
            });
        }

        [HttpPatch("conversations/{conversationId:int}")]
        public async Task<IActionResult> RenameConversation(
            int conversationId,
            [FromBody] RenameTutorConversationRequest? request,
            CancellationToken ct = default)
        {
            var access = await _securityGuard.ValidateStudentAiAccessAsync(User, blockWhenExamInProgress: true, ct: ct);
            if (!access.Allowed || !access.UserId.HasValue)
            {
                return BuildAccessDenied(access);
            }

            var (conv, errorCode, errorMessage) = await _conversationService.RenameConversationAsync(
                access.UserId.Value,
                conversationId,
                request?.Title,
                ct);

            if (conv == null)
            {
                if (errorCode == TutorConversationService.ConversationNotFoundCode)
                {
                    return NotFound(new { message = errorMessage, code = errorCode });
                }
                return BadRequest(new { message = errorMessage, code = errorCode });
            }

            return Ok(new
            {
                conversationId = conv.ConversationId,
                title = conv.Title,
                updatedAt = conv.UpdatedAt
            });
        }

        [HttpDelete("conversations/{conversationId:int}")]
        public async Task<IActionResult> DeleteConversation(int conversationId, CancellationToken ct = default)
        {
            var access = await _securityGuard.ValidateStudentAiAccessAsync(User, blockWhenExamInProgress: false, ct: ct);
            if (!access.Allowed || !access.UserId.HasValue)
            {
                return BuildAccessDenied(access);
            }

            var userId = access.UserId.Value;
            var deleted = await _conversationService.DeleteConversationAsync(
                userId,
                conversationId,
                onBeforeDeleteAsync: cid => _liveRunHub.CancelAndWaitRunsForConversationAsync(userId, cid),
                ct);

            if (!deleted)
            {
                return NotFound(new
                {
                    message = "Không tìm thấy cuộc trò chuyện.",
                    code = TutorConversationService.ConversationNotFoundCode
                });
            }

            return Ok(new { deleted = true, conversationId });
        }

        [HttpGet("conversations/{conversationId:int}/messages")]
        public async Task<IActionResult> GetConversationMessages(int conversationId, CancellationToken ct = default)
        {
            var access = await _securityGuard.ValidateStudentAiAccessAsync(User, blockWhenExamInProgress: true, ct: ct);
            if (!access.Allowed || !access.UserId.HasValue)
            {
                return BuildAccessDenied(access);
            }

            var userId = access.UserId.Value;
            var conv = await _conversationService.GetOwnedConversationAsync(userId, conversationId, ct);
            if (conv == null)
            {
                return NotFound(new
                {
                    message = "Không tìm thấy cuộc trò chuyện.",
                    code = TutorConversationService.ConversationNotFoundCode
                });
            }

            var messages = await _conversationService.GetMessagesAsync(userId, conversationId, ct);
            var sanitized = (messages ?? new()).Select(m => new
            {
                messageId = m.MessageId,
                userMessage = m.UserMessage,
                aiResponse = ChatbotController.SanitizeTutorOutput(m.AiResponse),
                sentAt = m.SentAt,
                status = m.Status,
                reason = m.Reason,
                revision = m.Revision,
                canContinue = m.CanContinue,
                continueCount = m.ContinueCount,
                maxContinueCount = m.MaxContinueCount,
                feedback = m.Feedback,
                fromCache = m.FromCache
            });

            return Ok(new
            {
                conversationId = conv.ConversationId,
                title = conv.Title,
                activeRunId = _liveRunHub.GetActiveRunIdForConversation(userId, conversationId),
                messages = sanitized
            });
        }

        [HttpPut("messages/{messageId:int}/feedback")]
        public async Task<IActionResult> SetMessageFeedback(
            int messageId,
            [FromBody] TutorMessageFeedbackRequest? request,
            CancellationToken ct = default)
        {
            var access = await _securityGuard.ValidateStudentAiAccessAsync(User, blockWhenExamInProgress: true, ct: ct);
            if (!access.Allowed || !access.UserId.HasValue || string.IsNullOrWhiteSpace(access.Username))
            {
                return BuildAccessDenied(access);
            }

            var (found, invalidValue, updatedValue) = await _conversationService.SetMessageFeedbackAsync(
                access.UserId.Value,
                access.Username,
                messageId,
                request?.Feedback,
                ct);

            if (invalidValue)
            {
                return BadRequest(new
                {
                    message = "Giá trị đánh giá không hợp lệ (chỉ chấp nhận 1, -1 hoặc null).",
                    code = "INVALID_FEEDBACK"
                });
            }

            if (!found)
            {
                return NotFound(new
                {
                    message = "Không tìm thấy tin nhắn.",
                    code = "MESSAGE_NOT_FOUND"
                });
            }

            return Ok(new { messageId, feedback = updatedValue });
        }

        [HttpGet("quota")]
        public async Task<IActionResult> GetQuota(CancellationToken ct = default)
        {
            var access = await _securityGuard.ValidateStudentAiAccessAsync(User, blockWhenExamInProgress: false, ct: ct);
            if (!access.Allowed || !access.UserId.HasValue)
            {
                return BuildAccessDenied(access);
            }

            var role = access.IsAdmin ? "Admin" : "User";
            if (_dailyQuota == null)
            {
                return Ok(new
                {
                    enabled = false,
                    isUnlimitedBypass = true,
                    dailyLimit = 0,
                    usedToday = 0,
                    remaining = 0,
                    retryAfterSeconds = 0
                });
            }

            var snap = _dailyQuota.GetQuotaSnapshot(access.UserId.Value, role);
            return Ok(new
            {
                enabled = snap.Enabled,
                isUnlimitedBypass = snap.IsUnlimitedBypass,
                dailyLimit = snap.DailyLimit,
                usedToday = snap.UsedToday,
                remaining = snap.Remaining,
                retryAfterSeconds = snap.RetryAfterSeconds,
                resetsAtVietnam = snap.ResetsAtVietnam
            });
        }

        [HttpPost("runs")]
        [EnableRateLimiting("ChatbotTutorPolicy")]
        public async Task<IActionResult> StartRun([FromBody] ChatRequest? request, CancellationToken ct = default)
        {
            var access = await _securityGuard.ValidateStudentAiAccessAsync(
                User,
                blockWhenExamInProgress: true,
                ct: ct,
                registerActiveTurn: true);

            if (!access.Allowed || !access.UserId.HasValue || string.IsNullOrWhiteSpace(access.Username))
            {
                access.ActiveTurn?.Dispose();
                return BuildAccessDenied(access);
            }

            var activeTurn = access.ActiveTurn;
            bool transferredTurn = false;
            try
            {
                var trimmed = request?.Message?.Trim();
                if (string.IsNullOrWhiteSpace(trimmed))
                {
                    return BadRequest(new { message = "Tin nhắn không được để trống.", code = "EMPTY_MESSAGE" });
                }

                if (trimmed.Length > ChatbotController.MaxTutorMessageChars)
                {
                    return BadRequest(new
                    {
                        message = $"Tin nhắn không được vượt quá {ChatbotController.MaxTutorMessageChars} ký tự.",
                        code = "MESSAGE_TOO_LONG"
                    });
                }

                var userId = access.UserId.Value;
                var (conv, convErrCode, convErrMsg) = await _conversationService.ResolveOrCreateConversationForSendAsync(
                    userId,
                    access.Username,
                    request?.ConversationId,
                    trimmed,
                    ct);

                if (conv == null)
                {
                    if (convErrCode == TutorConversationService.ConversationNotFoundCode)
                    {
                        return NotFound(new { message = convErrMsg, code = convErrCode });
                    }
                    return BadRequest(new { message = convErrMsg, code = convErrCode });
                }

                if (!_liveRunHub.TryStartRun(userId, conv.ConversationId, "ask", null, out var run, out var existingRunId) || run == null)
                {
                    return Conflict(new
                    {
                        message = "Cuộc trò chuyện này đang có câu trả lời chưa hoàn tất. Vui lòng đợi hoặc bấm Dừng.",
                        code = "RUN_ALREADY_ACTIVE",
                        activeRunId = existingRunId,
                        conversationId = conv.ConversationId
                    });
                }

                var correlationId = Request?.Headers["X-Correlation-Id"].FirstOrDefault() ?? Guid.NewGuid().ToString("N");
                var safeRequestCopy = new ChatRequest
                {
                    Message = trimmed,
                    ResultId = request?.ResultId,
                    QuestionOrder = request?.QuestionOrder,
                    QuestionId = request?.QuestionId,
                    ConversationId = conv.ConversationId
                };
                var accessSnapshot = access with { ActiveTurn = null };

                transferredTurn = true;
                _ = Task.Run(async () =>
                {
                    await using var scope = _scopeFactory.CreateAsyncScope();
                    var executor = scope.ServiceProvider.GetRequiredService<TutorTurnExecutor>();
                    await executor.ExecuteLiveAskRunAsync(
                        run,
                        accessSnapshot,
                        safeRequestCopy,
                        conv.ConversationId,
                        activeTurn,
                        correlationId);
                });

                return StatusCode(StatusCodes.Status202Accepted, new
                {
                    runId = run.RunId,
                    conversationId = conv.ConversationId,
                    conversationTitle = conv.Title
                });
            }
            finally
            {
                if (!transferredTurn)
                {
                    activeTurn?.Dispose();
                }
            }
        }

        [HttpPost("runs/continue")]
        [EnableRateLimiting("ChatbotTutorPolicy")]
        public async Task<IActionResult> StartContinueRun([FromBody] TutorContinueRequest? request, CancellationToken ct = default)
        {
            var access = await _securityGuard.ValidateStudentAiAccessAsync(
                User,
                blockWhenExamInProgress: true,
                ct: ct,
                registerActiveTurn: true);

            if (!access.Allowed || !access.UserId.HasValue || string.IsNullOrWhiteSpace(access.Username))
            {
                access.ActiveTurn?.Dispose();
                return BuildAccessDenied(access);
            }

            var activeTurn = access.ActiveTurn;
            bool transferredTurn = false;
            try
            {
                if (request == null || request.MessageId <= 0)
                {
                    return BadRequest(new { message = "MessageId không hợp lệ.", code = "INVALID_MESSAGE_ID" });
                }

                var userId = access.UserId.Value;
                await _conversationService.EnsureLegacyMigratedAsync(userId, access.Username, ct);

                int? targetConvId;
                await using (var lookupScope = _scopeFactory.CreateAsyncScope())
                {
                    var db = lookupScope.ServiceProvider.GetRequiredService<QuizDbContext>();
                    targetConvId = await db.ChatMessages
                        .AsNoTracking()
                        .Where(m => m.MessageId == request.MessageId && m.ConversationId.HasValue)
                        .Select(m => m.ConversationId)
                        .FirstOrDefaultAsync(ct);
                }

                if (!targetConvId.HasValue)
                {
                    return NotFound(new { message = "Không tìm thấy tin nhắn cần tiếp tục.", code = "MESSAGE_NOT_FOUND" });
                }

                var conv = await _conversationService.GetOwnedConversationAsync(userId, targetConvId.Value, ct);
                if (conv == null)
                {
                    return NotFound(new { message = "Không tìm thấy tin nhắn cần tiếp tục.", code = "MESSAGE_NOT_FOUND" });
                }

                if (!_liveRunHub.TryStartRun(userId, conv.ConversationId, "continue", request.MessageId, out var run, out var existingRunId) || run == null)
                {
                    return Conflict(new
                    {
                        message = "Cuộc trò chuyện này đang có câu trả lời chưa hoàn tất.",
                        code = "RUN_ALREADY_ACTIVE",
                        activeRunId = existingRunId,
                        conversationId = conv.ConversationId
                    });
                }

                var correlationId = Request?.Headers["X-Correlation-Id"].FirstOrDefault() ?? Guid.NewGuid().ToString("N");
                var accessSnapshot = access with { ActiveTurn = null };
                var targetMsgId = request.MessageId;
                var expectedRev = request.ExpectedRevision;

                transferredTurn = true;
                _ = Task.Run(async () =>
                {
                    await using var scope = _scopeFactory.CreateAsyncScope();
                    var executor = scope.ServiceProvider.GetRequiredService<TutorTurnExecutor>();
                    await executor.ExecuteLiveContinueRunAsync(
                        run,
                        accessSnapshot,
                        targetMsgId,
                        expectedRev,
                        activeTurn,
                        correlationId);
                });

                return StatusCode(StatusCodes.Status202Accepted, new
                {
                    runId = run.RunId,
                    conversationId = conv.ConversationId,
                    messageId = targetMsgId
                });
            }
            finally
            {
                if (!transferredTurn)
                {
                    activeTurn?.Dispose();
                }
            }
        }

        [HttpGet("runs/active")]
        public async Task<IActionResult> GetActiveRuns([FromQuery] int? conversationId = null, CancellationToken ct = default)
        {
            var access = await _securityGuard.ValidateStudentAiAccessAsync(User, blockWhenExamInProgress: true, ct: ct);
            if (!access.Allowed || !access.UserId.HasValue)
            {
                return BuildAccessDenied(access);
            }

            var runs = _liveRunHub.GetActiveRuns(access.UserId.Value, conversationId);
            return Ok(new { runs });
        }

        [HttpGet("runs/{runId}/events")]
        public async Task StreamRunEvents(
            string runId,
            [FromQuery] long? afterSeq = null,
            CancellationToken ct = default)
        {
            async Task WriteJsonErrorAsync(int statusCode, object payload)
            {
                if (ct.IsCancellationRequested) return;
                Response.StatusCode = statusCode;
                Response.ContentType = "application/json; charset=utf-8";
                await Response.WriteAsync(JsonSerializer.Serialize(payload, JsonOptions), ct);
            }

            var access = await _securityGuard.ValidateStudentAiAccessAsync(User, blockWhenExamInProgress: true, ct: ct);
            if (!access.Allowed || !access.UserId.HasValue)
            {
                await WriteJsonErrorAsync(access.HttpStatusCode, TutorSecurityGuard.BuildErrorPayload(access));
                return;
            }

            var run = _liveRunHub.GetRunForUser(access.UserId.Value, runId);
            if (run == null)
            {
                await WriteJsonErrorAsync(StatusCodes.Status404NotFound, new
                {
                    message = "Không tìm thấy lượt trả lời đang chạy hoặc đã hết thời gian lưu tạm.",
                    code = "RUN_NOT_FOUND"
                });
                return;
            }

            long effectiveAfterSeq = afterSeq.GetValueOrDefault(0);
            if (effectiveAfterSeq <= 0 && Request?.Headers.TryGetValue("Last-Event-ID", out var headerVal) == true)
            {
                if (long.TryParse(headerVal.FirstOrDefault(), out var parsedHeaderSeq) && parsedHeaderSeq > 0)
                {
                    effectiveAfterSeq = parsedHeaderSeq;
                }
            }

            Response.StatusCode = StatusCodes.Status200OK;
            Response.ContentType = "text/event-stream; charset=utf-8";
            Response.Headers.CacheControl = "no-cache";
            Response.Headers["X-Accel-Buffering"] = "no";

            try
            {
                await foreach (var evt in run.SubscribeAsync(effectiveAfterSeq, ct))
                {
                    if (ct.IsCancellationRequested) break;
                    await Response.WriteAsync($"id: {evt.Seq}\ndata: {evt.PayloadJson}\n\n", ct);
                    await Response.Body.FlushAsync(ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Client đóng kết nối / F5: lượt chạy sống trên server vẫn tiếp tục bình thường
            }
        }

        [HttpPost("runs/{runId}/cancel")]
        public async Task<IActionResult> CancelRun(string runId, CancellationToken ct = default)
        {
            var access = await _securityGuard.ValidateStudentAiAccessAsync(User, blockWhenExamInProgress: false, ct: ct);
            if (!access.Allowed || !access.UserId.HasValue)
            {
                return BuildAccessDenied(access);
            }

            var cancelled = _liveRunHub.CancelRunForUser(access.UserId.Value, runId);
            if (!cancelled)
            {
                return NotFound(new
                {
                    message = "Không tìm thấy lượt trả lời đang chạy.",
                    code = "RUN_NOT_FOUND"
                });
            }

            return Ok(new { cancelled = true, runId });
        }
    }
}
