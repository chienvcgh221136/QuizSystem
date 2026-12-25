using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using QuizApi.Controllers;
using QuizApi.Models;
using QuizApi.Services;
using QuizApi.Services.Tutor;
using Xunit;

namespace QuizApi.Tests
{
    public class TutorSecurityHardeningTests
    {
        private sealed class CapturingChatClient : IGroqChatClient
        {
            public sealed record Call(string SystemPrompt, List<ChatMessage> History, string UserMessage);
            public List<Call> Calls { get; } = new();
            public Func<string, List<ChatMessage>, string, GroqRequestOptions?, CancellationToken, Task<GroqCompletionResult>> Handler { get; set; }
                = (_, _, _, _, _) => Task.FromResult(new GroqCompletionResult("OK", GroqCompletionStatus.Complete, "stop", true, "test-model", null));

            public Task<string> ChatAsync(string systemPrompt, List<ChatMessage> history, string userMessage, int? maxTokens = null, CancellationToken cancellationToken = default)
                => Task.FromResult("legacy");

            public async Task<GroqCompletionResult> ChatDetailedAsync(
                string systemPrompt,
                List<ChatMessage> history,
                string userMessage,
                GroqRequestOptions? options = null,
                CancellationToken cancellationToken = default)
            {
                Calls.Add(new Call(systemPrompt, history ?? new List<ChatMessage>(), userMessage));
                return await Handler(systemPrompt, history ?? new List<ChatMessage>(), userMessage, options, cancellationToken);
            }
        }

        private sealed class ScriptedTutorStreamClient : IGroqTutorClient
        {
            public sealed record Call(string SystemPrompt, List<ChatMessage> History, string UserMessage);
            public List<Call> Calls { get; } = new();
            public Func<Call, CancellationToken, IAsyncEnumerable<GroqStreamEvent>> StreamHandler { get; set; }
                = DefaultStream;

            private static async IAsyncEnumerable<GroqStreamEvent> DefaultStream(
                Call _,
                [EnumeratorCancellation] CancellationToken ct)
            {
                await Task.Yield();
                ct.ThrowIfCancellationRequested();
                yield return GroqStreamEvent.Delta("Xin chào");
                yield return GroqStreamEvent.Completed(new GroqCompletionResult("Xin chào", GroqCompletionStatus.Complete, "stop", true, "test-model", null));
            }

            public async IAsyncEnumerable<string> StreamChatAsync(
                string systemPrompt,
                List<ChatMessage> history,
                string userMessage,
                int? maxTokens = null,
                string? imageDataUrl = null,
                [EnumeratorCancellation] CancellationToken cancellationToken = default)
            {
                await Task.CompletedTask;
                yield break;
            }

            public async IAsyncEnumerable<GroqStreamEvent> StreamChatEventsAsync(
                string systemPrompt,
                List<ChatMessage> history,
                string userMessage,
                GroqRequestOptions? options = null,
                string? imageDataUrl = null,
                [EnumeratorCancellation] CancellationToken cancellationToken = default)
            {
                var call = new Call(systemPrompt, history ?? new List<ChatMessage>(), userMessage);
                Calls.Add(call);
                await foreach (var evt in StreamHandler(call, cancellationToken))
                {
                    yield return evt;
                }
            }
        }

        private static (SqliteConnection Conn, QuizDbContext Db) CreateDb()
        {
            var conn = TestSqliteSchemaHelper.CreateFullConnection();
            var options = new DbContextOptionsBuilder<QuizDbContext>()
                .UseSqlite(conn)
                .Options;
            return (conn, new QuizDbContext(options));
        }

        private static ClaimsPrincipal BuildPrincipal(int? userId, string? username, string role = "User", string? jti = null)
        {
            var claims = new List<Claim>();
            if (userId.HasValue)
            {
                claims.Add(new Claim(ClaimTypes.NameIdentifier, userId.Value.ToString()));
            }
            if (!string.IsNullOrWhiteSpace(username))
            {
                claims.Add(new Claim(ClaimTypes.Name, username));
            }
            if (!string.IsNullOrWhiteSpace(jti))
            {
                claims.Add(new Claim(JwtRegisteredClaimNames.Jti, jti));
            }
            claims.Add(new Claim(ClaimTypes.Role, role));

            var identity = string.IsNullOrWhiteSpace(username) && !userId.HasValue
                ? new ClaimsIdentity()
                : new ClaimsIdentity(claims, "TestAuth");
            return new ClaimsPrincipal(identity);
        }

        private static ChatbotController CreateChatbotController(
            QuizDbContext db,
            IGroqChatClient chatClient,
            ClaimsPrincipal principal,
            IGroqTutorClient? tutorClient = null,
            UserAiDailyQuotaService? dailyQuota = null,
            TutorSecurityGuard? securityGuard = null,
            Stream? responseBody = null)
        {
            var controller = new ChatbotController(
                chatClient,
                db,
                new FileParserService(),
                tutorClient: tutorClient,
                dailyQuota: dailyQuota,
                tutorSecurityGuard: securityGuard);

            var httpContext = new DefaultHttpContext { User = principal };
            if (responseBody != null)
            {
                httpContext.Response.Body = responseBody;
            }
            controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
            return controller;
        }

        private static ServiceProvider BuildWrongQuestionServiceProvider(IGroqChatClient chatClient)
        {
            var services = new ServiceCollection();
            services.AddSingleton<IGroqChatClient>(chatClient);
            return services.BuildServiceProvider();
        }

        private static ExamResultsController CreateExamResultsController(
            QuizDbContext db,
            IGroqChatClient chatClient,
            ClaimsPrincipal principal,
            UserAiDailyQuotaService? dailyQuota = null,
            WrongQuestionAiCacheService? cache = null,
            ActiveUserAiRegistry? registry = null,
            ExamSessionFinalizationService? finalizationService = null,
            TutorSecurityGuard? securityGuard = null)
        {
            var sp = BuildWrongQuestionServiceProvider(chatClient);
            var wrongSvc = new WrongQuestionService(
                db,
                NullLogger<WrongQuestionService>.Instance,
                sp,
                dailyQuota: dailyQuota,
                aiCache: cache);

            var fin = finalizationService ?? new ExamSessionFinalizationService(
                db,
                wrongSvc,
                NullLogger<ExamSessionFinalizationService>.Instance);

            var guard = securityGuard ?? new TutorSecurityGuard(
                db,
                fin,
                registry,
                NullLogger<TutorSecurityGuard>.Instance);

            var controller = new ExamResultsController(
                db,
                wrongSvc,
                NullLogger<ExamResultsController>.Instance,
                fin,
                guard,
                registry);

            controller.ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = principal }
            };
            return controller;
        }

        private static JsonElement ParseJson(object? value)
        {
            var json = JsonSerializer.Serialize(value);
            return JsonDocument.Parse(json).RootElement.Clone();
        }

        private static JsonElement ParseStreamBodyAsJson(MemoryStream stream)
        {
            stream.Position = 0;
            var text = new StreamReader(stream, Encoding.UTF8).ReadToEnd();
            return JsonDocument.Parse(text).RootElement.Clone();
        }

        // ──────────────────────────────────────────────────────────────────────────
        // 1. RBAC Admin from DB (never JWT claim) & Users.IsActive fail-closed
        // ──────────────────────────────────────────────────────────────────────────

        [Fact]
        public async Task DowngradedAdminWithStaleAdminJwt_DoesNotGetAdminRoleOrUnassignedExams()
        {
            using var setup = CreateDb().Conn;
            var options = new DbContextOptionsBuilder<QuizDbContext>().UseSqlite(setup).Options;
            await using var db = new QuizDbContext(options);

            // DB role đã bị hạ từ Admin -> User, nhưng JWT vẫn còn claim Role=Admin
            var user = new User
            {
                Username = "downgraded_user",
                PasswordHash = "h",
                FullName = "Downgraded User",
                Role = "User",
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            };
            db.Users.Add(user);

            var publicExam = new Exam
            {
                Title = "Đề Công Khai",
                Category = "Toán",
                Level = "Sơ cấp",
                TimeLimit = 30,
                TotalScore = 10,
                Status = "Published",
                AccessMode = "Public",
                CreatedBy = "admin",
                CreatedAt = DateTime.UtcNow
            };
            var secretAssignedExam = new Exam
            {
                Title = "Đề Kiểm Tra Mật Chưa Giao",
                Category = "Bảo mật",
                Level = "Cao cấp",
                TimeLimit = 45,
                TotalScore = 10,
                Status = "Published",
                AccessMode = "Assigned",
                CreatedBy = "admin",
                CreatedAt = DateTime.UtcNow
            };
            db.Exams.AddRange(publicExam, secretAssignedExam);
            await db.SaveChangesAsync();

            var guard = new TutorSecurityGuard(db);
            var staleAdminPrincipal = BuildPrincipal(user.UserId, user.Username, role: "Admin");

            var check = await guard.ValidateStudentAiAccessAsync(staleAdminPrincipal, blockWhenExamInProgress: true);
            Assert.True(check.Allowed);
            Assert.False(check.IsAdmin);

            var chatClient = new CapturingChatClient();
            var controller = CreateChatbotController(db, chatClient, staleAdminPrincipal, securityGuard: guard);
            var res = await controller.Tutor(new ChatRequest { Message = "Gợi ý đề thi cho mình" });

            Assert.IsType<OkObjectResult>(res);
            var prompt = chatClient.Calls.Single().SystemPrompt;
            Assert.Contains($"[CARD_EXAM|{publicExam.ExamId}|Đề Công Khai|Toán]", prompt);
            Assert.DoesNotContain("Đề Kiểm Tra Mật Chưa Giao", prompt);
            Assert.DoesNotContain($"[CARD_EXAM|{secretAssignedExam.ExamId}|", prompt);
        }

        [Theory]
        [InlineData(false)] // IsActive = false
        [InlineData(true)]  // UserId không tồn tại trong bảng Users
        public async Task InactiveOrMissingUser_BlockedWith403AccountInactive_AcrossAll5Endpoints_AndZeroQuotaUsed(bool missingUser)
        {
            using var conn = CreateDb().Conn;
            var options = new DbContextOptionsBuilder<QuizDbContext>().UseSqlite(conn).Options;
            await using var db = new QuizDbContext(options);

            int targetUserId = 9999;
            string targetUsername = "ghost_user";
            if (!missingUser)
            {
                var inactive = new User
                {
                    Username = "locked_student",
                    PasswordHash = "h",
                    FullName = "Locked",
                    Role = "User",
                    IsActive = false,
                    CreatedAt = DateTime.UtcNow
                };
                db.Users.Add(inactive);
                await db.SaveChangesAsync();
                targetUserId = inactive.UserId;
                targetUsername = inactive.Username!;
            }

            var principal = BuildPrincipal(targetUserId, targetUsername, role: "User");
            var quota = new UserAiDailyQuotaService(new AiResilienceOptions { UserDailyLimit = 30 });
            var chatClient = new CapturingChatClient();
            var streamClient = new ScriptedTutorStreamClient();
            var guard = new TutorSecurityGuard(db);

            // 1) GET /tutor/history
            var botCtrl1 = CreateChatbotController(db, chatClient, principal, streamClient, quota, guard);
            var histRes = Assert.IsType<ObjectResult>(await botCtrl1.GetTutorHistory());
            Assert.Equal(StatusCodes.Status403Forbidden, histRes.StatusCode);
            Assert.Equal("ACCOUNT_INACTIVE", ParseJson(histRes.Value).GetProperty("code").GetString());

            // 2) POST /tutor
            var tutorRes = Assert.IsType<ObjectResult>(await botCtrl1.Tutor(new ChatRequest { Message = "Hỏi bài" }));
            Assert.Equal(StatusCodes.Status403Forbidden, tutorRes.StatusCode);
            Assert.Equal("ACCOUNT_INACTIVE", ParseJson(tutorRes.Value).GetProperty("code").GetString());

            // 3) POST /tutor/stream (trả JSON 403, không mở text/event-stream)
            using var streamBody = new MemoryStream();
            var botCtrlStream = CreateChatbotController(db, chatClient, principal, streamClient, quota, guard, streamBody);
            await botCtrlStream.TutorStream(new ChatRequest { Message = "Hỏi bài" });
            Assert.Equal(StatusCodes.Status403Forbidden, botCtrlStream.Response.StatusCode);
            Assert.StartsWith("application/json", botCtrlStream.Response.ContentType);
            Assert.Equal("ACCOUNT_INACTIVE", ParseStreamBodyAsJson(streamBody).GetProperty("code").GetString());

            // 4) POST /tutor/continue/stream
            using var contBody = new MemoryStream();
            var botCtrlCont = CreateChatbotController(db, chatClient, principal, streamClient, quota, guard, contBody);
            await botCtrlCont.TutorContinueStream(new TutorContinueRequest { MessageId = 1 });
            Assert.Equal(StatusCodes.Status403Forbidden, botCtrlCont.Response.StatusCode);
            Assert.StartsWith("application/json", botCtrlCont.Response.ContentType);
            Assert.Equal("ACCOUNT_INACTIVE", ParseStreamBodyAsJson(contBody).GetProperty("code").GetString());

            // 5) POST /wrong-questions/{id}/ask-ai
            var examCtrl = CreateExamResultsController(db, chatClient, principal, quota, securityGuard: guard);
            var askAiRes = Assert.IsType<ObjectResult>(await examCtrl.AskAiWrongQuestion(1, CancellationToken.None));
            Assert.Equal(StatusCodes.Status403Forbidden, askAiRes.StatusCode);
            Assert.Equal("ACCOUNT_INACTIVE", ParseJson(askAiRes.Value).GetProperty("code").GetString());

            // 6) DELETE /history?scope=tutor cũng chặn ACCOUNT_INACTIVE
            var clearRes = Assert.IsType<ObjectResult>(await botCtrl1.ClearHistory("tutor"));
            Assert.Equal(StatusCodes.Status403Forbidden, clearRes.StatusCode);
            Assert.Equal("ACCOUNT_INACTIVE", ParseJson(clearRes.Value).GetProperty("code").GetString());

            // Xác minh 0 lượt LLM và 0 Daily Quota bị trừ / tồn đọng
            var todayKey = AppTimeHelper.NowVietnam().ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            var quotaSnap = quota.GetDaySnapshotForTesting(targetUserId, todayKey);
            Assert.Empty(chatClient.Calls);
            Assert.Empty(streamClient.Calls);
            Assert.Equal(0, quotaSnap.UsedCount);
            Assert.Equal(0, quotaSnap.ActiveReservedCount);
        }

        // ──────────────────────────────────────────────────────────────────────────
        // 2. In_Progress Guard, GracePeriod, Lazy Finalize, Fail-closed Invalid State
        // ──────────────────────────────────────────────────────────────────────────

        [Theory]
        [InlineData(false)] // Còn hạn làm bài
        [InlineData(true)]  // Hết giờ nhưng vẫn trong GracePeriod 60s
        public async Task ActiveInProgressSession_BlocksAll5EndpointsWith403ExamInProgress_ZeroQuotaAndNoDbClaim(bool inGracePeriod)
        {
            using var conn = CreateDb().Conn;
            var options = new DbContextOptionsBuilder<QuizDbContext>().UseSqlite(conn).Options;
            await using var db = new QuizDbContext(options);

            var student = new User
            {
                Username = "exam_student",
                PasswordHash = "h",
                FullName = "Exam Student",
                Role = "User",
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            };
            db.Users.Add(student);

            var exam = new Exam
            {
                Title = "Đề Thi Đang Làm",
                Category = "C#",
                Level = "Sơ cấp",
                TimeLimit = 30,
                TotalScore = 10,
                Status = "Published",
                AccessMode = "Public",
                CreatedBy = "admin",
                CreatedAt = DateTime.UtcNow
            };
            db.Exams.Add(exam);
            await db.SaveChangesAsync();

            var nowVn = AppTimeHelper.NowVietnam();
            var deadline = inGracePeriod ? nowVn.AddSeconds(-20) : nowVn.AddMinutes(15);

            var inProgress = new ExamResult
            {
                ExamId = exam.ExamId,
                UserId = student.UserId,
                StartTime = deadline.AddMinutes(-30),
                EffectiveDeadline = deadline,
                TimeLimitMinutes = 30,
                Status = "In_Progress",
                SnapshotVersion = 1,
                ScoringVersion = ScoringVersionHelper.Scale10V1
            };
            db.ExamResults.Add(inProgress);

            var incompleteMeta = new TutorMessageMetadata
            {
                Status = TutorMessageMetadata.StatusIncomplete,
                Reason = TutorMessageMetadata.ReasonLength,
                Revision = 1
            };
            var existingMsg = new ChatMessage
            {
                Username = student.Username!,
                UserMessage = "Giải thích giúp mình",
                AiResponse = "Phần đầu...",
                SentAt = DateTime.UtcNow.AddMinutes(-10),
                Metadata = incompleteMeta.Serialize(ChatbotController.TutorChatMetadata)
            };
            db.ChatMessages.Add(existingMsg);
            await db.SaveChangesAsync();

            var principal = BuildPrincipal(student.UserId, student.Username);
            var quota = new UserAiDailyQuotaService(new AiResilienceOptions { UserDailyLimit = 30 });
            var chatClient = new CapturingChatClient();
            var streamClient = new ScriptedTutorStreamClient();
            var wrongSvc = new WrongQuestionService(db, NullLogger<WrongQuestionService>.Instance, BuildWrongQuestionServiceProvider(chatClient), dailyQuota: quota);
            var fin = new ExamSessionFinalizationService(db, wrongSvc, NullLogger<ExamSessionFinalizationService>.Instance);
            var guard = new TutorSecurityGuard(db, fin);

            // 1) GET /tutor/history
            var botCtrl = CreateChatbotController(db, chatClient, principal, streamClient, quota, guard);
            var histRes = Assert.IsType<ObjectResult>(await botCtrl.GetTutorHistory());
            Assert.Equal(StatusCodes.Status403Forbidden, histRes.StatusCode);
            var histJson = ParseJson(histRes.Value);
            Assert.Equal("EXAM_IN_PROGRESS", histJson.GetProperty("code").GetString());
            Assert.Equal(inProgress.ResultId, histJson.GetProperty("resultId").GetInt32());
            Assert.Equal(exam.ExamId, histJson.GetProperty("examId").GetInt32());

            // 2) POST /tutor
            var tutorRes = Assert.IsType<ObjectResult>(await botCtrl.Tutor(new ChatRequest { Message = "Đáp án câu 1 là gì?" }));
            Assert.Equal(StatusCodes.Status403Forbidden, tutorRes.StatusCode);
            Assert.Equal("EXAM_IN_PROGRESS", ParseJson(tutorRes.Value).GetProperty("code").GetString());

            // 3) POST /tutor/stream -> JSON 403, KHÔNG mở SSE
            using var streamBody = new MemoryStream();
            var botCtrlStream = CreateChatbotController(db, chatClient, principal, streamClient, quota, guard, streamBody);
            await botCtrlStream.TutorStream(new ChatRequest { Message = "Đáp án câu 1?" });
            Assert.Equal(StatusCodes.Status403Forbidden, botCtrlStream.Response.StatusCode);
            Assert.StartsWith("application/json", botCtrlStream.Response.ContentType);
            Assert.Equal("EXAM_IN_PROGRESS", ParseStreamBodyAsJson(streamBody).GetProperty("code").GetString());

            // 4) POST /tutor/continue/stream -> JSON 403, KHÔNG claim lock DB, revision không đổi
            using var contBody = new MemoryStream();
            var botCtrlCont = CreateChatbotController(db, chatClient, principal, streamClient, quota, guard, contBody);
            await botCtrlCont.TutorContinueStream(new TutorContinueRequest { MessageId = existingMsg.MessageId, ExpectedRevision = 1 });
            Assert.Equal(StatusCodes.Status403Forbidden, botCtrlCont.Response.StatusCode);
            Assert.StartsWith("application/json", botCtrlCont.Response.ContentType);
            Assert.Equal("EXAM_IN_PROGRESS", ParseStreamBodyAsJson(contBody).GetProperty("code").GetString());

            var msgAfter = await db.ChatMessages.AsNoTracking().SingleAsync(m => m.MessageId == existingMsg.MessageId);
            var metaAfter = TutorMessageMetadata.ParseOrLegacy(msgAfter.Metadata, ChatbotController.TutorChatMetadata);
            Assert.False(metaAfter.IsContinuing);
            Assert.Equal(1, metaAfter.Revision);

            // 5) POST /wrong-questions/{id}/ask-ai -> 403 EXAM_IN_PROGRESS, 0 quota, 0 LLM
            var examCtrl = CreateExamResultsController(db, chatClient, principal, quota, finalizationService: fin, securityGuard: guard);
            var askAiRes = Assert.IsType<ObjectResult>(await examCtrl.AskAiWrongQuestion(1, CancellationToken.None));
            Assert.Equal(StatusCodes.Status403Forbidden, askAiRes.StatusCode);
            Assert.Equal("EXAM_IN_PROGRESS", ParseJson(askAiRes.Value).GetProperty("code").GetString());

            // 6) DELETE /history?scope=tutor vẫn cho phép (blockWhenExamInProgress == false)
            var delRes = await botCtrl.ClearHistory("tutor");
            Assert.IsType<OkObjectResult>(delRes);

            var todayKey = AppTimeHelper.NowVietnam().ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            var quotaSnap = quota.GetDaySnapshotForTesting(student.UserId, todayKey);
            Assert.Empty(chatClient.Calls);
            Assert.Empty(streamClient.Calls);
            Assert.Equal(0, quotaSnap.UsedCount);
            Assert.Equal(0, quotaSnap.ActiveReservedCount);
        }

        [Fact]
        public async Task ExpiredInProgressSession_PastGraceEndTime_LazyFinalizesAndAllowsTutor()
        {
            using var conn = CreateDb().Conn;
            var options = new DbContextOptionsBuilder<QuizDbContext>().UseSqlite(conn).Options;
            await using var db = new QuizDbContext(options);

            var student = new User
            {
                Username = "expired_student",
                PasswordHash = "h",
                FullName = "Expired Student",
                Role = "User",
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            };
            db.Users.Add(student);

            var exam = new Exam
            {
                Title = "Đề Quá Hạn",
                Category = "SQL",
                Level = "Sơ cấp",
                TimeLimit = 15,
                TotalScore = 10,
                Status = "Published",
                AccessMode = "Public",
                CreatedBy = "admin",
                CreatedAt = DateTime.UtcNow
            };
            db.Exams.Add(exam);
            await db.SaveChangesAsync();

            var nowVn = AppTimeHelper.NowVietnam();
            // Đã quá cả EffectiveDeadline lẫn GracePeriod 60s
            var expiredResult = new ExamResult
            {
                ExamId = exam.ExamId,
                UserId = student.UserId,
                StartTime = nowVn.AddMinutes(-30),
                EffectiveDeadline = nowVn.AddMinutes(-5),
                TimeLimitMinutes = 15,
                Status = "In_Progress",
                SnapshotVersion = 0, // Legacy phiên không cần snapshot -> tự chốt Expired
                ScoringVersion = ScoringVersionHelper.Scale10V1
            };
            db.ExamResults.Add(expiredResult);
            await db.SaveChangesAsync();

            var chatClient = new CapturingChatClient { Handler = (_, _, _, _, _) => Task.FromResult(new GroqCompletionResult("Chào bạn!", GroqCompletionStatus.Complete, "stop", true, "m", null)) };
            var wrongSvc = new WrongQuestionService(db, NullLogger<WrongQuestionService>.Instance, BuildWrongQuestionServiceProvider(chatClient));
            var fin = new ExamSessionFinalizationService(db, wrongSvc, NullLogger<ExamSessionFinalizationService>.Instance);
            var guard = new TutorSecurityGuard(db, fin);
            var principal = BuildPrincipal(student.UserId, student.Username);

            var controller = CreateChatbotController(db, chatClient, principal, securityGuard: guard);
            var res = await controller.Tutor(new ChatRequest { Message = "Chào gia sư" });
            Assert.IsType<OkObjectResult>(res);

            var updated = await db.ExamResults.AsNoTracking().SingleAsync(r => r.ResultId == expiredResult.ResultId);
            Assert.Equal("Expired", updated.Status);
        }

        [Fact]
        public async Task InvalidInProgressSession_CannotComputeGraceTime_FailsClosedWith503WhenRecent_AndAllowsWhenStaleOver24h()
        {
            using var conn = CreateDb().Conn;
            var options = new DbContextOptionsBuilder<QuizDbContext>().UseSqlite(conn).Options;
            await using var db = new QuizDbContext(options);

            var student = new User
            {
                Username = "invalid_timing_student",
                PasswordHash = "h",
                FullName = "Timing Student",
                Role = "User",
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            };
            db.Users.Add(student);

            var brokenExam = new Exam
            {
                Title = "Đề Thiếu TimeLimit",
                Category = "Toán",
                Level = "Sơ cấp",
                TimeLimit = 0, // <= 0 -> TryGetEffectiveEndAndGraceTime == false
                TotalScore = 10,
                Status = "Published",
                AccessMode = "Public",
                CreatedBy = "admin",
                CreatedAt = DateTime.UtcNow
            };
            db.Exams.Add(brokenExam);
            await db.SaveChangesAsync();

            var nowVn = AppTimeHelper.NowVietnam();
            var recentBroken = new ExamResult
            {
                ExamId = brokenExam.ExamId,
                UserId = student.UserId,
                StartTime = nowVn.AddHours(-2), // < 24h -> PHẢI fail-closed 503
                EffectiveDeadline = null,
                TimeLimitMinutes = null,
                Status = "In_Progress",
                SnapshotVersion = 0
            };
            db.ExamResults.Add(recentBroken);
            await db.SaveChangesAsync();

            var guard = new TutorSecurityGuard(db);
            var principal = BuildPrincipal(student.UserId, student.Username);

            var checkRecent = await guard.ValidateStudentAiAccessAsync(principal, blockWhenExamInProgress: true);
            Assert.False(checkRecent.Allowed);
            Assert.Equal(StatusCodes.Status503ServiceUnavailable, checkRecent.HttpStatusCode);
            Assert.Equal("EXAM_SESSION_STATE_INVALID", checkRecent.ErrorCode);

            // Chuyển StartTime sang > 24h (bản ghi rác quá cũ) -> bỏ qua kèm warning, không khóa vĩnh viễn
            recentBroken.StartTime = nowVn.AddHours(-30);
            await db.SaveChangesAsync();

            var checkStale = await guard.ValidateStudentAiAccessAsync(principal, blockWhenExamInProgress: true);
            Assert.True(checkStale.Allowed);
        }

        // ──────────────────────────────────────────────────────────────────────────
        // 3. TOCTOU Race Condition: StartExam commits while Tutor / TutorStream in-flight
        // ──────────────────────────────────────────────────────────────────────────

        [Fact]
        public async Task RaceCondition_StartExamWhileTutorInFlight_CancelsLlmImmediatelyAndReturns403WithoutSaving()
        {
            using var conn = CreateDb().Conn;
            var options = new DbContextOptionsBuilder<QuizDbContext>().UseSqlite(conn).Options;
            await using var dbTutor = new QuizDbContext(options);
            await using var dbExam = new QuizDbContext(options);

            var student = new User
            {
                Username = "race_student",
                PasswordHash = "h",
                FullName = "Race Student",
                Role = "User",
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            };
            dbTutor.Users.Add(student);

            var q = new QuestionBank
            {
                Category = "C#",
                Level = "Sơ cấp",
                Content = "1 + 1 = ?",
                OptionA = "1",
                OptionB = "2",
                CorrectOption = "B",
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            };
            dbTutor.QuestionBank.Add(q);

            var exam = new Exam
            {
                Title = "Đề Race Test",
                Category = "C#",
                Level = "Sơ cấp",
                TimeLimit = 30,
                TotalScore = 10,
                Status = "Published",
                AccessMode = "Public",
                CreatedBy = "admin",
                CreatedAt = DateTime.UtcNow
            };
            dbTutor.Exams.Add(exam);
            await dbTutor.SaveChangesAsync();

            dbTutor.ExamQuestions.Add(new ExamQuestion { ExamId = exam.ExamId, QuestionId = q.QuestionId, OrderIndex = 1 });
            await dbTutor.SaveChangesAsync();

            var registry = new ActiveUserAiRegistry();
            var llmStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var llmCanceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            var chatClient = new CapturingChatClient
            {
                Handler = async (_, _, _, _, ct) =>
                {
                    llmStarted.TrySetResult(true);
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(30), ct);
                        return new GroqCompletionResult("Đáp án bí mật", GroqCompletionStatus.Complete, "stop", true, "m", null);
                    }
                    catch (OperationCanceledException)
                    {
                        llmCanceled.TrySetResult(true);
                        throw;
                    }
                }
            };

            var principal = BuildPrincipal(student.UserId, student.Username);
            var guardTutor = new TutorSecurityGuard(dbTutor, null, registry);
            var botCtrl = CreateChatbotController(dbTutor, chatClient, principal, securityGuard: guardTutor);
            var examCtrl = CreateExamResultsController(dbExam, new CapturingChatClient(), principal, registry: registry);

            var tutorTask = botCtrl.Tutor(new ChatRequest { Message = "Giải bài giúp mình" });
            Assert.True(await llmStarted.Task.WaitAsync(TimeSpan.FromSeconds(5)));

            // Học viên bấm StartExam trong lúc Tutor đang chờ LLM
            var startRes = await examCtrl.StartExam(new StartExamRequest { ExamId = exam.ExamId });
            Assert.IsType<OkObjectResult>(startRes);

            // LLM phải bị hủy ngay lập tức bởi ActiveUserAiRegistry
            Assert.True(await llmCanceled.Task.WaitAsync(TimeSpan.FromSeconds(5)));

            var tutorActionResult = Assert.IsType<ObjectResult>(await tutorTask.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(StatusCodes.Status403Forbidden, tutorActionResult.StatusCode);
            var errJson = ParseJson(tutorActionResult.Value);
            Assert.Equal("EXAM_IN_PROGRESS", errJson.GetProperty("code").GetString());
            Assert.Equal(exam.ExamId, errJson.GetProperty("examId").GetInt32());

            // Không được lưu ChatMessages
            Assert.Empty(await dbTutor.ChatMessages.AsNoTracking().ToListAsync());
        }

        [Fact]
        public async Task RaceCondition_StartExamWhileTutorStreamInFlight_EmitsExamInProgressSseErrorAndSavesNothing()
        {
            using var conn = CreateDb().Conn;
            var options = new DbContextOptionsBuilder<QuizDbContext>().UseSqlite(conn).Options;
            await using var dbTutor = new QuizDbContext(options);
            await using var dbExam = new QuizDbContext(options);

            var student = new User
            {
                Username = "race_stream_student",
                PasswordHash = "h",
                FullName = "Race Stream",
                Role = "User",
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            };
            dbTutor.Users.Add(student);

            var q = new QuestionBank
            {
                Category = "Toán",
                Level = "Sơ cấp",
                Content = "2 + 2 = ?",
                OptionA = "3",
                OptionB = "4",
                CorrectOption = "B",
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            };
            dbTutor.QuestionBank.Add(q);

            var exam = new Exam
            {
                Title = "Đề Race Stream",
                Category = "Toán",
                Level = "Sơ cấp",
                TimeLimit = 30,
                TotalScore = 10,
                Status = "Published",
                AccessMode = "Public",
                CreatedBy = "admin",
                CreatedAt = DateTime.UtcNow
            };
            dbTutor.Exams.Add(exam);
            await dbTutor.SaveChangesAsync();

            dbTutor.ExamQuestions.Add(new ExamQuestion { ExamId = exam.ExamId, QuestionId = q.QuestionId, OrderIndex = 1 });
            await dbTutor.SaveChangesAsync();

            var registry = new ActiveUserAiRegistry();
            var streamStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            async IAsyncEnumerable<GroqStreamEvent> SlowStream(
                ScriptedTutorStreamClient.Call _,
                [EnumeratorCancellation] CancellationToken ct)
            {
                streamStarted.TrySetResult(true);
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
                yield return GroqStreamEvent.Delta("Đáp án không được phép lộ");
            }

            var streamClient = new ScriptedTutorStreamClient { StreamHandler = SlowStream };
            using var sseBody = new MemoryStream();
            var principal = BuildPrincipal(student.UserId, student.Username);
            var guardTutor = new TutorSecurityGuard(dbTutor, null, registry);
            var botCtrl = CreateChatbotController(dbTutor, new CapturingChatClient(), principal, streamClient, securityGuard: guardTutor, responseBody: sseBody);
            var examCtrl = CreateExamResultsController(dbExam, new CapturingChatClient(), principal, registry: registry);

            var streamTask = botCtrl.TutorStream(new ChatRequest { Message = "Giải bài" });
            Assert.True(await streamStarted.Task.WaitAsync(TimeSpan.FromSeconds(5)));

            var startRes = await examCtrl.StartExam(new StartExamRequest { ExamId = exam.ExamId });
            Assert.IsType<OkObjectResult>(startRes);

            await streamTask.WaitAsync(TimeSpan.FromSeconds(5));

            sseBody.Position = 0;
            var rawSse = new StreamReader(sseBody, Encoding.UTF8).ReadToEnd();
            Assert.Contains("\"type\":\"error\"", rawSse);
            Assert.Contains("\"code\":\"EXAM_IN_PROGRESS\"", rawSse);
            Assert.DoesNotContain("Đáp án không được phép lộ", rawSse);
            Assert.Empty(await dbTutor.ChatMessages.AsNoTracking().ToListAsync());
        }

        // ──────────────────────────────────────────────────────────────────────────
        // 4. Exam RBAC (5 Published exams) & ResultId ownership (404 IDOR protection)
        // ──────────────────────────────────────────────────────────────────────────

        [Fact]
        public async Task Tutor_ExamListRbac_OnlyIncludesPublicAndOpenAssigned_AndExcludesInProgressSection()
        {
            using var conn = CreateDb().Conn;
            var options = new DbContextOptionsBuilder<QuizDbContext>().UseSqlite(conn).Options;
            await using var db = new QuizDbContext(options);

            var admin = new User { Username = "admin_seed", PasswordHash = "h", FullName = "Admin", Role = "Admin", IsActive = true, CreatedAt = DateTime.UtcNow };
            var student = new User { Username = "student_rbac", PasswordHash = "h", FullName = "Student", Role = "User", IsActive = true, CreatedAt = DateTime.UtcNow };
            db.Users.AddRange(admin, student);
            await db.SaveChangesAsync();

            var ePublic = new Exam { Title = "Đề 1 Public", Category = "Toán", Level = "Sơ cấp", TimeLimit = 30, TotalScore = 10, Status = "Published", AccessMode = "Public", CreatedBy = "admin", CreatedAt = DateTime.UtcNow };
            var eAssignedNotGranted = new Exam { Title = "Đề 2 Assigned Chưa Giao", Category = "Toán", Level = "Sơ cấp", TimeLimit = 30, TotalScore = 10, Status = "Published", AccessMode = "Assigned", CreatedBy = "admin", CreatedAt = DateTime.UtcNow };
            var eAssignedRevoked = new Exam { Title = "Đề 3 Assigned Đã Thu Hồi", Category = "Toán", Level = "Sơ cấp", TimeLimit = 30, TotalScore = 10, Status = "Published", AccessMode = "Assigned", CreatedBy = "admin", CreatedAt = DateTime.UtcNow };
            var eAssignedUpcoming = new Exam { Title = "Đề 4 Assigned Chưa Mở", Category = "Toán", Level = "Sơ cấp", TimeLimit = 30, TotalScore = 10, Status = "Published", AccessMode = "Assigned", CreatedBy = "admin", CreatedAt = DateTime.UtcNow };
            var eAssignedOpen = new Exam { Title = "Đề 5 Assigned Đang Mở", Category = "Toán", Level = "Sơ cấp", TimeLimit = 30, TotalScore = 10, Status = "Published", AccessMode = "Assigned", CreatedBy = "admin", CreatedAt = DateTime.UtcNow };
            db.Exams.AddRange(ePublic, eAssignedNotGranted, eAssignedRevoked, eAssignedUpcoming, eAssignedOpen);
            await db.SaveChangesAsync();

            var nowVn = AppTimeHelper.NowVietnam();
            var asgRevoked = new ExamAssignment { ExamId = eAssignedRevoked.ExamId, Title = "Đợt 3", OpenAt = nowVn.AddHours(-1), DueAt = nowVn.AddHours(2), IsActive = true, CreatedBy = admin.UserId, CreatedAt = DateTime.UtcNow };
            var asgUpcoming = new ExamAssignment { ExamId = eAssignedUpcoming.ExamId, Title = "Đợt 4", OpenAt = nowVn.AddHours(2), DueAt = nowVn.AddHours(5), IsActive = true, CreatedBy = admin.UserId, CreatedAt = DateTime.UtcNow };
            var asgOpen = new ExamAssignment { ExamId = eAssignedOpen.ExamId, Title = "Đợt 5", OpenAt = nowVn.AddHours(-1), DueAt = nowVn.AddHours(2), IsActive = true, CreatedBy = admin.UserId, CreatedAt = DateTime.UtcNow };
            db.ExamAssignments.AddRange(asgRevoked, asgUpcoming, asgOpen);
            await db.SaveChangesAsync();

            db.ExamAssignmentRecipients.AddRange(
                new ExamAssignmentRecipient { AssignmentId = asgRevoked.AssignmentId, UserId = student.UserId, SourceType = "Direct", IsActive = false, GrantedAt = DateTime.UtcNow.AddHours(-2), RevokedAt = DateTime.UtcNow.AddMinutes(-30), RevokedReason = "Removed" },
                new ExamAssignmentRecipient { AssignmentId = asgUpcoming.AssignmentId, UserId = student.UserId, SourceType = "Direct", IsActive = true, GrantedAt = DateTime.UtcNow },
                new ExamAssignmentRecipient { AssignmentId = asgOpen.AssignmentId, UserId = student.UserId, SourceType = "Direct", IsActive = true, GrantedAt = DateTime.UtcNow }
            );
            await db.SaveChangesAsync();

            var chatClient = new CapturingChatClient();
            var principal = BuildPrincipal(student.UserId, student.Username);
            var controller = CreateChatbotController(db, chatClient, principal);

            var res = await controller.Tutor(new ChatRequest { Message = "Gợi ý đề thi" });
            Assert.IsType<OkObjectResult>(res);

            var prompt = chatClient.Calls.Single().SystemPrompt;
            Assert.Contains($"[CARD_EXAM|{ePublic.ExamId}|Đề 1 Public|Toán]", prompt);
            Assert.Contains($"[CARD_EXAM|{eAssignedOpen.ExamId}|Đề 5 Assigned Đang Mở|Toán]", prompt);
            Assert.DoesNotContain("Đề 2 Assigned Chưa Giao", prompt);
            Assert.DoesNotContain("Đề 3 Assigned Đã Thu Hồi", prompt);
            Assert.DoesNotContain("Đề 4 Assigned Chưa Mở", prompt);
            Assert.DoesNotContain("[ĐỀ THI ĐANG LÀM DỞ]", prompt);
        }

        [Fact]
        public async Task Tutor_ExplicitResultId_OtherUserOrNonExistent_Returns404ResultNotFound_NoSilentFallback()
        {
            using var conn = CreateDb().Conn;
            var options = new DbContextOptionsBuilder<QuizDbContext>().UseSqlite(conn).Options;
            await using var db = new QuizDbContext(options);

            var studentA = new User { Username = "student_a", PasswordHash = "h", FullName = "A", Role = "User", IsActive = true, CreatedAt = DateTime.UtcNow };
            var studentB = new User { Username = "student_b", PasswordHash = "h", FullName = "B", Role = "User", IsActive = true, CreatedAt = DateTime.UtcNow };
            db.Users.AddRange(studentA, studentB);

            var exam = new Exam { Title = "Đề Chung", Category = "IT", Level = "Sơ cấp", TimeLimit = 30, TotalScore = 10, Status = "Published", AccessMode = "Public", CreatedBy = "admin", CreatedAt = DateTime.UtcNow };
            db.Exams.Add(exam);
            await db.SaveChangesAsync();

            var resultA = new ExamResult { ExamId = exam.ExamId, UserId = studentA.UserId, StartTime = DateTime.UtcNow.AddHours(-2), SubmitTime = DateTime.UtcNow.AddHours(-1), Score = 9, Status = "Submitted", SnapshotVersion = 1 };
            var resultB = new ExamResult { ExamId = exam.ExamId, UserId = studentB.UserId, StartTime = DateTime.UtcNow.AddHours(-2), SubmitTime = DateTime.UtcNow.AddHours(-1), Score = 5, Status = "Submitted", SnapshotVersion = 1 };
            db.ExamResults.AddRange(resultA, resultB);
            await db.SaveChangesAsync();

            var chatClient = new CapturingChatClient();
            var controller = CreateChatbotController(db, chatClient, BuildPrincipal(studentA.UserId, studentA.Username));

            // Truyền ResultId thuộc studentB -> 404 RESULT_NOT_FOUND
            var otherUserRes = Assert.IsType<NotFoundObjectResult>(await controller.Tutor(new ChatRequest { Message = "Phân tích bài này", ResultId = resultB.ResultId }));
            Assert.Equal("RESULT_NOT_FOUND", ParseJson(otherUserRes.Value).GetProperty("code").GetString());

            // Truyền ResultId không tồn tại -> 404 RESULT_NOT_FOUND
            var missingRes = Assert.IsType<NotFoundObjectResult>(await controller.Tutor(new ChatRequest { Message = "Phân tích bài này", ResultId = 99999 }));
            Assert.Equal("RESULT_NOT_FOUND", ParseJson(missingRes.Value).GetProperty("code").GetString());

            Assert.Empty(chatClient.Calls);
        }

        // ──────────────────────────────────────────────────────────────────────────
        // 5. Two-way PII Masking, StreamUnmasker, ContinueStream, Log Redaction
        // ──────────────────────────────────────────────────────────────────────────

        [Fact]
        public void TutorPiiMasker_MasksEmailsAndPhonesCarefully_PreservesMathAndExampleDomains()
        {
            var masker = new TutorPiiMasker();

            var input =
                "Email thật: nguyễn.văn.a@gmail.com và lặp lại nguyễn.văn.a@gmail.com, email thứ hai: sv01@fpt.edu.vn. " +
                "Domain mẫu: user@example.com, admin@example.org, dev@test.com. " +
                "SĐT quốc tế: +84 912 345 678 và +84987654321. " +
                "SĐT phân cách: 091 234 5678, 0912.345.678, 0912-345-678. " +
                "SĐT viết liền có ngữ cảnh: sđt mình là 0912345678 và zalo: 0351234567.";

            var masked = masker.Mask(input);

            // Email thật bị che nhất quán
            Assert.DoesNotContain("nguyễn.văn.a@gmail.com", masked);
            Assert.DoesNotContain("sv01@fpt.edu.vn", masked);
            Assert.Contains("[EMAIL_1] và lặp lại [EMAIL_1]", masked);
            Assert.Contains("[EMAIL_2]", masked);

            // Domain mẫu được giữ nguyên
            Assert.Contains("user@example.com", masked);
            Assert.Contains("admin@example.org", masked);
            Assert.Contains("dev@test.com", masked);

            // SĐT thật bị che
            Assert.DoesNotContain("+84 912 345 678", masked);
            Assert.DoesNotContain("+84987654321", masked);
            Assert.DoesNotContain("091 234 5678", masked);
            Assert.DoesNotContain("0912.345.678", masked);
            Assert.DoesNotContain("0912-345-678", masked);
            Assert.Contains("sđt mình là [SDT_", masked);
            Assert.Contains("zalo: [SDT_", masked);

            // Unmask khôi phục nguyên văn 100%, giữ nguyên placeholder lạ do LLM tự bịa
            var llmReply = masked + " và giữ nguyên [EMAIL_99] [SDT_88]";
            var unmasked = masker.Unmask(llmReply);
            Assert.Equal(input + " và giữ nguyên [EMAIL_99] [SDT_88]", unmasked);

            // Lượt hỏi bài toán độc lập: dãy số 10 chữ số (kể cả đầu 09/03), ngày tháng, số thập phân KHÔNG bị che
            var mathMasker = new TutorPiiMasker();
            var mathPrompt = "Cho dãy số 0912345678, 0987654321 và 0351234567, ngày 08-12-2026, số thực 0.123456789 và 1.0912345678.";
            var mathMasked = mathMasker.Mask(mathPrompt);
            Assert.False(mathMasker.HasMappings);
            Assert.Equal(mathPrompt, mathMasked);
        }

        [Fact]
        public void TutorPiiStreamUnmasker_HandlesSplitChunksAdjacentPlaceholdersUnknownAndFlush()
        {
            var masker = new TutorPiiMasker();
            var masked = masker.Mask("Liên hệ an@gmail.com hoặc sđt: 0912345678");
            Assert.Contains("[EMAIL_1]", masked);
            Assert.Contains("[SDT_1]", masked);

            var unmasker = masker.CreateStreamUnmasker();
            var chunks = new[]
            {
                "",
                "Gửi tới ",
                "[",
                "EM",
                "AIL_1",
                "][SD",
                "T_1] và ",
                "[EMAIL_99] ",
                "cuối [EMAIL_1"
            };

            var output = new StringBuilder();
            foreach (var c in chunks)
            {
                output.Append(unmasker.Push(c));
            }
            output.Append(unmasker.Flush());
            // Flush idempotent
            output.Append(unmasker.Flush());

            Assert.Equal("Gửi tới an@gmail.com0912345678 và [EMAIL_99] cuối [EMAIL_1", output.ToString());
        }

        [Fact]
        public async Task TutorStream_PiiMaskingWithResetBufferAndContinueStream_NeverLeaksPiiToLlmOrPlaceholdersToDb()
        {
            using var conn = CreateDb().Conn;
            var options = new DbContextOptionsBuilder<QuizDbContext>().UseSqlite(conn).Options;
            await using var db = new QuizDbContext(options);

            var student = new User { Username = "pii_student", PasswordHash = "h", FullName = "PII", Role = "User", IsActive = true, CreatedAt = DateTime.UtcNow };
            db.Users.Add(student);
            await db.SaveChangesAsync();

            var principal = BuildPrincipal(student.UserId, student.Username);

            // Turn 1: TutorStream có ResetBuffer (provider fallback) + cắt ngang [EMAIL_1] và bị Truncated để test ContinueStream
            async IAsyncEnumerable<GroqStreamEvent> StreamWithFallbackAndTruncation(
                ScriptedTutorStreamClient.Call call,
                [EnumeratorCancellation] CancellationToken ct)
            {
                await Task.Yield();
                // Provider 1 dừng giữa chừng khi đang giữ buffer dở dang "[EM" -> ResetBuffer phải xóa sạch buffer cũ
                yield return GroqStreamEvent.Delta("[EM");
                yield return GroqStreamEvent.ResetBuffer();
                // Provider 2 trả về placeholder bị cắt qua nhiều chunk
                yield return GroqStreamEvent.Delta("Mình đã nhận email [EM");
                yield return GroqStreamEvent.Delta("AIL_1] và số [SDT_");
                yield return GroqStreamEvent.Delta("1], phần đầu");
                yield return GroqStreamEvent.Completed(new GroqCompletionResult(
                    "Mình đã nhận email [EMAIL_1] và số [SDT_1], phần đầu",
                    GroqCompletionStatus.Truncated,
                    "length",
                    true,
                    "fallback-model",
                    null));
            }

            var streamClient = new ScriptedTutorStreamClient { StreamHandler = StreamWithFallbackAndTruncation };
            using var body1 = new MemoryStream();
            var ctrl1 = CreateChatbotController(db, new CapturingChatClient(), principal, streamClient, responseBody: body1);

            await ctrl1.TutorStream(new ChatRequest { Message = "Email mình là hoa@gmail.com, sđt là 0912345678" });

            // LLM không thấy email/SĐT thật
            var call1 = streamClient.Calls.Single();
            Assert.DoesNotContain("hoa@gmail.com", call1.UserMessage);
            Assert.DoesNotContain("0912345678", call1.UserMessage);
            Assert.Contains("[EMAIL_1]", call1.UserMessage);
            Assert.Contains("[SDT_1]", call1.UserMessage);

            // SSE output đã unmask sạch sẽ & không dính buffer "[EM" cũ từ ResetBuffer
            body1.Position = 0;
            var sse1 = new StreamReader(body1, Encoding.UTF8).ReadToEnd();
            Assert.DoesNotContain("[EMMình", sse1);
            Assert.DoesNotContain("[EMAIL_1]", sse1);
            Assert.DoesNotContain("[SDT_1]", sse1);
            Assert.Contains("hoa@gmail.com", sse1);
            Assert.Contains("0912345678", sse1);

            // DB lưu dữ liệu thật đã unmask (không lưu placeholder thô hay buffer cũ)
            var savedMsg = await db.ChatMessages.AsNoTracking().SingleAsync();
            Assert.Equal("Mình đã nhận email hoa@gmail.com và số 0912345678, phần đầu", savedMsg.AiResponse);

            // Turn 2: TutorContinueStream tiếp tục câu trả lời trên -> mask lại lịch sử & neo, unmask phần nối
            async IAsyncEnumerable<GroqStreamEvent> ContinueStreamHandler(
                ScriptedTutorStreamClient.Call call,
                [EnumeratorCancellation] CancellationToken ct)
            {
                await Task.Yield();
                yield return GroqStreamEvent.Delta(" và tiếp tục gửi về [EMAIL_1] qua số [SDT_1].");
                yield return GroqStreamEvent.Completed(new GroqCompletionResult(
                    " và tiếp tục gửi về [EMAIL_1] qua số [SDT_1].",
                    GroqCompletionStatus.Complete,
                    "stop",
                    true,
                    "fallback-model",
                    null));
            }

            var streamClient2 = new ScriptedTutorStreamClient { StreamHandler = ContinueStreamHandler };
            using var body2 = new MemoryStream();
            var ctrl2 = CreateChatbotController(db, new CapturingChatClient(), principal, streamClient2, responseBody: body2);

            await ctrl2.TutorContinueStream(new TutorContinueRequest { MessageId = savedMsg.MessageId, ExpectedRevision = 1 });

            var contCall = streamClient2.Calls.Single();
            Assert.DoesNotContain("hoa@gmail.com", contCall.UserMessage);
            Assert.DoesNotContain("0912345678", contCall.UserMessage);
            Assert.All(contCall.History, h =>
            {
                Assert.DoesNotContain("hoa@gmail.com", h.UserMessage ?? string.Empty);
                Assert.DoesNotContain("hoa@gmail.com", h.AiResponse ?? string.Empty);
                Assert.DoesNotContain("0912345678", h.UserMessage ?? string.Empty);
                Assert.DoesNotContain("0912345678", h.AiResponse ?? string.Empty);
            });

            var finalMsg = await db.ChatMessages.AsNoTracking().SingleAsync(m => m.MessageId == savedMsg.MessageId);
            Assert.DoesNotContain("[EMAIL_1]", finalMsg.AiResponse);
            Assert.DoesNotContain("[SDT_1]", finalMsg.AiResponse);
            Assert.Contains("gửi về hoa@gmail.com qua số 0912345678.", finalMsg.AiResponse);
        }

        [Fact]
        public async Task Tutor_ErrorLogs_DoNotEchoRawPiiFromExceptionMessage()
        {
            using var conn = CreateDb().Conn;
            var options = new DbContextOptionsBuilder<QuizDbContext>().UseSqlite(conn).Options;
            await using var db = new QuizDbContext(options);

            var student = new User { Username = "log_student", PasswordHash = "h", FullName = "Log", Role = "User", IsActive = true, CreatedAt = DateTime.UtcNow };
            db.Users.Add(student);
            await db.SaveChangesAsync();

            var secretEmail = "bi.mat.hoc.vien@gmail.com";
            var secretPhone = "0988777666";

            var throwingClient = new CapturingChatClient
            {
                Handler = (_, _, _, _, _) => throw new InvalidOperationException($"Upstream echoed: {secretEmail} / {secretPhone}")
            };

            var controller = CreateChatbotController(db, throwingClient, BuildPrincipal(student.UserId, student.Username));
            var originalOut = Console.Out;
            using var sw = new StringWriter();
            Console.SetOut(sw);
            try
            {
                var res = Assert.IsType<ObjectResult>(await controller.Tutor(new ChatRequest { Message = $"Liên hệ {secretEmail} sđt {secretPhone}" }));
                Assert.Equal(StatusCodes.Status503ServiceUnavailable, res.StatusCode);
            }
            finally
            {
                Console.SetOut(originalOut);
            }

            var capturedLogs = sw.ToString();
            Assert.DoesNotContain(secretEmail, capturedLogs);
            Assert.DoesNotContain(secretPhone, capturedLogs);
        }

        // ──────────────────────────────────────────────────────────────────────────
        // 6. History Sanitization, IsBlocked & Corrupted Metadata Compatibility
        // ──────────────────────────────────────────────────────────────────────────

        [Fact]
        public async Task TutorMessageMetadata_HandlesLegacyCorruptedAndBlocked_FiltersHistoryAndGetTutorHistoryCorrectly()
        {
            const string session = ChatbotController.TutorChatMetadata;

            // ParseOrLegacy an toàn với null, legacy không có |{json}, JSON cũ thiếu blocked, JSON hỏng cú pháp
            var mNull = TutorMessageMetadata.ParseOrLegacy(null, session);
            Assert.True(mNull.IsComplete);
            Assert.False(mNull.IsBlocked);

            var mLegacy = TutorMessageMetadata.ParseOrLegacy(session, session);
            Assert.True(mLegacy.IsComplete);
            Assert.False(mLegacy.IsBlocked);

            var mOldJson = TutorMessageMetadata.ParseOrLegacy($"{session}|{{\"v\":1,\"status\":\"complete\",\"rev\":2}}", session);
            Assert.True(mOldJson.IsComplete);
            Assert.False(mOldJson.IsBlocked);
            Assert.Equal(2, mOldJson.Revision);

            var mCorrupt = TutorMessageMetadata.ParseOrLegacy($"{session}|{{not-valid-json", session);
            Assert.True(mCorrupt.IsComplete);
            Assert.False(mCorrupt.IsBlocked);

            // Kiểm tra end-to-end với DB: complete, incomplete, blocked, empty AiResponse
            using var conn = CreateDb().Conn;
            var options = new DbContextOptionsBuilder<QuizDbContext>().UseSqlite(conn).Options;
            await using var db = new QuizDbContext(options);

            var student = new User { Username = "hist_filter_user", PasswordHash = "h", FullName = "Hist", Role = "User", IsActive = true, CreatedAt = DateTime.UtcNow };
            db.Users.Add(student);
            await db.SaveChangesAsync();

            var completeMeta = new TutorMessageMetadata { Status = TutorMessageMetadata.StatusComplete, IsBlocked = false };
            var incompleteMeta = new TutorMessageMetadata { Status = TutorMessageMetadata.StatusIncomplete, Reason = TutorMessageMetadata.ReasonLength, IsBlocked = false };
            var blockedMeta = new TutorMessageMetadata { Status = TutorMessageMetadata.StatusComplete, IsBlocked = true };

            db.ChatMessages.AddRange(
                new ChatMessage { Username = student.Username!, UserMessage = "Câu hợp lệ", AiResponse = "Đáp hợp lệ", SentAt = DateTime.UtcNow.AddMinutes(-5), Metadata = completeMeta.Serialize(session) },
                new ChatMessage { Username = student.Username!, UserMessage = "Câu bị cắt", AiResponse = "Đáp bị cắt", SentAt = DateTime.UtcNow.AddMinutes(-4), Metadata = incompleteMeta.Serialize(session) },
                new ChatMessage { Username = student.Username!, UserMessage = "Câu bị chặn", AiResponse = "Đáp bị chặn", SentAt = DateTime.UtcNow.AddMinutes(-3), Metadata = blockedMeta.Serialize(session) },
                new ChatMessage { Username = student.Username!, UserMessage = "Câu rỗng đáp", AiResponse = "   ", SentAt = DateTime.UtcNow.AddMinutes(-2), Metadata = completeMeta.Serialize(session) }
            );
            await db.SaveChangesAsync();

            var chatClient = new CapturingChatClient();
            var controller = CreateChatbotController(db, chatClient, BuildPrincipal(student.UserId, student.Username));

            // GetTutorHistory: ẩn blocked, GIỮ incomplete và complete
            var histOk = Assert.IsType<OkObjectResult>(await controller.GetTutorHistory());
            var histJson = ParseJson(histOk.Value).GetProperty("messages");
            var histTexts = histJson.EnumerateArray().Select(e => e.GetProperty("text").GetString()).ToList();
            Assert.Contains("Câu hợp lệ", histTexts);
            Assert.Contains("Câu bị cắt", histTexts);
            Assert.DoesNotContain("Câu bị chặn", histTexts);
            Assert.DoesNotContain("Đáp bị chặn", histTexts);

            // Tutor LLM history: CHỈ giữ complete & !blocked & non-empty UserMessage/AiResponse
            var tutorOk = Assert.IsType<OkObjectResult>(await controller.Tutor(new ChatRequest { Message = "Câu hỏi mới" }));
            var llmHistory = chatClient.Calls.Single().History;
            Assert.Single(llmHistory);
            Assert.Equal("Câu hợp lệ", llmHistory[0].UserMessage);
        }
    }
}
