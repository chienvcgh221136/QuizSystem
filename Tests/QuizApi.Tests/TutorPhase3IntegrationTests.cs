using System;
using System.Collections.Generic;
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
    public class TutorPhase3IntegrationTests
    {
        private sealed class ScriptedChatClient : IGroqChatClient
        {
            public List<(string SystemPrompt, List<ChatMessage> History, string UserMessage)> Calls { get; } = new();
            public Func<string, List<ChatMessage>, string, GroqRequestOptions?, CancellationToken, Task<GroqCompletionResult>> Handler { get; set; }
                = (_, _, _, _, _) => Task.FromResult(new GroqCompletionResult(
                    "Đây là câu trả lời lý thuyết đầy đủ dài hơn bốn mươi ký tự để kiểm tra bộ nhớ đệm tầng 1.",
                    GroqCompletionStatus.Complete, "stop", true, "test-model", null));

            public Task<string> ChatAsync(string systemPrompt, List<ChatMessage> history, string userMessage, int? maxTokens = null, CancellationToken cancellationToken = default)
                => Task.FromResult("legacy");

            public Task<GroqCompletionResult> ChatDetailedAsync(string systemPrompt, List<ChatMessage> history, string userMessage, GroqRequestOptions? options = null, CancellationToken cancellationToken = default)
            {
                Calls.Add((systemPrompt, history ?? new List<ChatMessage>(), userMessage));
                return Handler(systemPrompt, history ?? new List<ChatMessage>(), userMessage, options, cancellationToken);
            }
        }

        private sealed class ScriptedStreamTutorClient : IGroqTutorClient
        {
            public List<(string SystemPrompt, List<ChatMessage> History, string UserMessage)> Calls { get; } = new();
            public Func<string, List<ChatMessage>, string, CancellationToken, IAsyncEnumerable<GroqStreamEvent>> Handler { get; set; }
                = DefaultStream;

            private static async IAsyncEnumerable<GroqStreamEvent> DefaultStream(
                string _,
                List<ChatMessage> __,
                string ___,
                [EnumeratorCancellation] CancellationToken ct)
            {
                await Task.Yield();
                ct.ThrowIfCancellationRequested();
                const string text = "Stack hoạt động theo cơ chế LIFO, còn Queue hoạt động theo cơ chế FIFO rất rõ ràng.";
                yield return GroqStreamEvent.Delta(text.Substring(0, 35));
                await Task.Yield();
                yield return GroqStreamEvent.Delta(text.Substring(35));
                yield return GroqStreamEvent.Completed(new GroqCompletionResult(text, GroqCompletionStatus.Complete, "stop", true, "test-model", null));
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
                Calls.Add((systemPrompt, history ?? new List<ChatMessage>(), userMessage));
                await foreach (var evt in Handler(systemPrompt, history ?? new List<ChatMessage>(), userMessage, cancellationToken))
                {
                    yield return evt;
                }
            }
        }

        private static ServiceProvider BuildServiceProvider(
            SqliteConnection conn,
            IGroqChatClient chatClient,
            IGroqTutorClient streamClient,
            TutorLiveRunHub hub,
            TutorLayer1CacheService cache,
            ActiveUserAiRegistry registry,
            UserAiDailyQuotaService quota)
        {
            var services = new ServiceCollection();
            services.AddDbContext<QuizDbContext>(o => o.UseSqlite(conn));
            services.AddSingleton(chatClient);
            services.AddSingleton(streamClient);
            services.AddSingleton(hub);
            services.AddSingleton(cache);
            services.AddSingleton(registry);
            services.AddSingleton(quota);
            services.AddSingleton(new AiResilienceOptions { DailyQuotaEnabled = true, UserDailyLimit = 30, AdminDailyLimit = 0 });
            services.AddScoped<WrongQuestionService>(sp => new WrongQuestionService(
                sp.GetRequiredService<QuizDbContext>(),
                NullLogger<WrongQuestionService>.Instance,
                sp,
                dailyQuota: quota));
            services.AddScoped<ExamSessionFinalizationService>(sp => new ExamSessionFinalizationService(
                sp.GetRequiredService<QuizDbContext>(),
                sp.GetRequiredService<WrongQuestionService>(),
                NullLogger<ExamSessionFinalizationService>.Instance));
            services.AddScoped<TutorSecurityGuard>(sp => new TutorSecurityGuard(
                sp.GetRequiredService<QuizDbContext>(),
                sp.GetRequiredService<ExamSessionFinalizationService>(),
                registry,
                NullLogger<TutorSecurityGuard>.Instance));
            services.AddScoped<TutorConversationService>();
            services.AddScoped<TutorTurnExecutor>();
            return services.BuildServiceProvider();
        }

        private static ClaimsPrincipal BuildPrincipal(int userId, string username, string role = "User")
        {
            var claims = new List<Claim>
            {
                new(ClaimTypes.NameIdentifier, userId.ToString()),
                new(ClaimTypes.Name, username),
                new(ClaimTypes.Role, role)
            };
            return new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"));
        }

        private static TutorConversationsController CreateController(
            ServiceProvider sp,
            ClaimsPrincipal principal,
            Stream? responseBody = null)
        {
            var scope = sp.CreateScope();
            var ctrl = new TutorConversationsController(
                scope.ServiceProvider.GetRequiredService<TutorSecurityGuard>(),
                scope.ServiceProvider.GetRequiredService<TutorConversationService>(),
                scope.ServiceProvider.GetRequiredService<TutorLiveRunHub>(),
                scope.ServiceProvider.GetRequiredService<UserAiDailyQuotaService>(),
                sp.GetRequiredService<IServiceScopeFactory>());

            var http = new DefaultHttpContext { User = principal };
            if (responseBody != null) http.Response.Body = responseBody;
            ctrl.ControllerContext = new ControllerContext { HttpContext = http };
            return ctrl;
        }

        private static JsonElement ParseJson(object? value)
            => JsonDocument.Parse(JsonSerializer.Serialize(value)).RootElement.Clone();

        [Fact]
        public async Task LiveRun_Ask_EmitsDataBuocAndReplaysOnReconnect_PersistsSingleMessage()
        {
            using var conn = TestSqliteSchemaHelper.CreateFullConnection();
            var hub = new TutorLiveRunHub();
            var cache = new TutorLayer1CacheService();
            var registry = new ActiveUserAiRegistry();
            var quota = new UserAiDailyQuotaService(new AiResilienceOptions { DailyQuotaEnabled = true, UserDailyLimit = 30 });
            var chatClient = new ScriptedChatClient();
            var streamClient = new ScriptedStreamTutorClient();
            await using var sp = BuildServiceProvider(conn, chatClient, streamClient, hub, cache, registry, quota);

            int userId;
            using (var seedScope = sp.CreateScope())
            {
                var db = seedScope.ServiceProvider.GetRequiredService<QuizDbContext>();
                var u = new User { Username = "live_student", PasswordHash = "h", FullName = "Nguyễn Bình", Role = "User", IsActive = true, CreatedAt = DateTime.UtcNow };
                db.Users.Add(u);
                await db.SaveChangesAsync();
                userId = u.UserId;
            }

            var principal = BuildPrincipal(userId, "live_student");
            var ctrlStart = CreateController(sp, principal);
            var startRes = Assert.IsType<ObjectResult>(await ctrlStart.StartRun(new ChatRequest
            {
                Message = "Phân biệt Stack và Queue trong cấu trúc dữ liệu?"
            }));
            Assert.Equal(StatusCodes.Status202Accepted, startRes.StatusCode);

            var startJson = ParseJson(startRes.Value);
            var runId = startJson.GetProperty("runId").GetString()!;
            var convId = startJson.GetProperty("conversationId").GetInt32();
            Assert.True(convId > 0);

            // Nghe SSE lần 1 tới khi xong
            using var sseBody1 = new MemoryStream();
            var ctrlEvents1 = CreateController(sp, principal, sseBody1);
            await ctrlEvents1.StreamRunEvents(runId, afterSeq: 0, CancellationToken.None);

            sseBody1.Position = 0;
            var raw1 = new StreamReader(sseBody1, Encoding.UTF8).ReadToEnd();
            Assert.Contains("\"type\":\"data-buoc\"", raw1);
            Assert.Contains("\"type\":\"delta\"", raw1);
            Assert.Contains("\"type\":\"done\"", raw1);
            Assert.Contains("\"quota\":", raw1);

            // Mô phỏng F5: reconnect bằng afterSeq=0 vẫn nhận đầy đủ replay
            using var sseBody2 = new MemoryStream();
            var ctrlEvents2 = CreateController(sp, principal, sseBody2);
            await ctrlEvents2.StreamRunEvents(runId, afterSeq: 0, CancellationToken.None);
            sseBody2.Position = 0;
            var raw2 = new StreamReader(sseBody2, Encoding.UTF8).ReadToEnd();
            Assert.Contains("\"type\":\"done\"", raw2);

            using (var checkScope = sp.CreateScope())
            {
                var db = checkScope.ServiceProvider.GetRequiredService<QuizDbContext>();
                var saved = await db.ChatMessages.SingleAsync();
                Assert.Equal(convId, saved.ConversationId);
                Assert.Contains("LIFO", saved.AiResponse);
            }
        }

        [Fact]
        public async Task LiveRun_Layer1CacheHit_UsesZeroLlmAndZeroQuota_AndOmitsStudentMemoryOnMiss()
        {
            using var conn = TestSqliteSchemaHelper.CreateFullConnection();
            var hub = new TutorLiveRunHub();
            var cache = new TutorLayer1CacheService();
            var registry = new ActiveUserAiRegistry();
            var quota = new UserAiDailyQuotaService(new AiResilienceOptions { DailyQuotaEnabled = true, UserDailyLimit = 30 });
            var chatClient = new ScriptedChatClient();
            var streamClient = new ScriptedStreamTutorClient();
            await using var sp = BuildServiceProvider(conn, chatClient, streamClient, hub, cache, registry, quota);

            int userAId, userBId;
            using (var seedScope = sp.CreateScope())
            {
                var db = seedScope.ServiceProvider.GetRequiredService<QuizDbContext>();
                var uA = new User { Username = "cache_a", PasswordHash = "h", FullName = "Trần Minh", Role = "User", IsActive = true, CreatedAt = DateTime.UtcNow };
                var uB = new User { Username = "cache_b", PasswordHash = "h", FullName = "Lê Hoa", Role = "User", IsActive = true, CreatedAt = DateTime.UtcNow };
                db.Users.AddRange(uA, uB);
                var exam = new Exam { Title = "Đề Bí Mật Điểm 4.5", Category = "CS", Level = "Sơ cấp", TimeLimit = 30, TotalScore = 10, Status = "Published", AccessMode = "Public", CreatedBy = "admin", CreatedAt = DateTime.UtcNow };
                db.Exams.Add(exam);
                await db.SaveChangesAsync();
                db.ExamResults.Add(new ExamResult { ExamId = exam.ExamId, UserId = uA.UserId, StartTime = DateTime.UtcNow.AddHours(-2), SubmitTime = DateTime.UtcNow.AddHours(-1), Score = 4.5, Status = "Submitted", SnapshotVersion = 1 });
                await db.SaveChangesAsync();
                userAId = uA.UserId;
                userBId = uB.UserId;
            }

            // Học viên A hỏi câu lý thuyết thuần lượt đầu -> Cache Miss, SystemPrompt KHÔNG được chứa <student_memory> hay điểm 4.5
            var principalA = BuildPrincipal(userAId, "cache_a");
            var startA = Assert.IsType<ObjectResult>(await CreateController(sp, principalA).StartRun(new ChatRequest
            {
                Message = "Phân biệt Stack và Queue trong cấu trúc dữ liệu?"
            }));
            var runIdA = ParseJson(startA.Value).GetProperty("runId").GetString()!;
            using (var bodyA = new MemoryStream())
            {
                await CreateController(sp, principalA, bodyA).StreamRunEvents(runIdA, 0, CancellationToken.None);
            }

            Assert.Single(streamClient.Calls);
            Assert.DoesNotContain("<student_memory>", streamClient.Calls[0].SystemPrompt);
            Assert.DoesNotContain("Đề Bí Mật Điểm 4.5", streamClient.Calls[0].SystemPrompt);

            // Học viên B hỏi biến thể không dấu/chữ thường -> Cache HIT: 0 LLM call, 0 quota trừ của B
            var principalB = BuildPrincipal(userBId, "cache_b");
            var startB = Assert.IsType<ObjectResult>(await CreateController(sp, principalB).StartRun(new ChatRequest
            {
                Message = "phan biet stack va queue trong cau truc du lieu"
            }));
            var runIdB = ParseJson(startB.Value).GetProperty("runId").GetString()!;
            using var bodyB = new MemoryStream();
            await CreateController(sp, principalB, bodyB).StreamRunEvents(runIdB, 0, CancellationToken.None);

            bodyB.Position = 0;
            var rawB = new StreamReader(bodyB, Encoding.UTF8).ReadToEnd();
            Assert.Contains("\"fromCache\":true", rawB);
            Assert.Single(streamClient.Calls); // KHÔNG tăng lời gọi LLM!

            var quotaB = quota.GetQuotaSnapshot(userBId, "User");
            Assert.Equal(0, quotaB.UsedToday);
            Assert.Equal(30, quotaB.Remaining);
        }

        [Fact]
        public async Task LiveRun_StartExamMidRun_CancelsImmediatelyEmitsExamInProgressAndSavesNothing()
        {
            using var conn = TestSqliteSchemaHelper.CreateFullConnection();
            var hub = new TutorLiveRunHub();
            var cache = new TutorLayer1CacheService();
            var registry = new ActiveUserAiRegistry();
            var quota = new UserAiDailyQuotaService(new AiResilienceOptions { DailyQuotaEnabled = true, UserDailyLimit = 30 });
            var streamStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            async IAsyncEnumerable<GroqStreamEvent> SlowStream(
                string _,
                List<ChatMessage> __,
                string ___,
                [EnumeratorCancellation] CancellationToken ct)
            {
                streamStarted.TrySetResult(true);
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
                yield return GroqStreamEvent.Delta("Đáp án cấm lộ");
            }

            var streamClient = new ScriptedStreamTutorClient { Handler = SlowStream };
            await using var sp = BuildServiceProvider(conn, new ScriptedChatClient(), streamClient, hub, cache, registry, quota);

            int userId, examId;
            using (var seedScope = sp.CreateScope())
            {
                var db = seedScope.ServiceProvider.GetRequiredService<QuizDbContext>();
                var u = new User { Username = "race_live", PasswordHash = "h", FullName = "Race", Role = "User", IsActive = true, CreatedAt = DateTime.UtcNow };
                var q = new QuestionBank { Category = "IT", Level = "Sơ cấp", Content = "1+1=?", OptionA = "1", OptionB = "2", CorrectOption = "B", IsActive = true, CreatedAt = DateTime.UtcNow };
                var exam = new Exam { Title = "Đề Race Live", Category = "IT", Level = "Sơ cấp", TimeLimit = 30, TotalScore = 10, Status = "Published", AccessMode = "Public", CreatedBy = "admin", CreatedAt = DateTime.UtcNow };
                db.Users.Add(u);
                db.QuestionBank.Add(q);
                db.Exams.Add(exam);
                await db.SaveChangesAsync();
                db.ExamQuestions.Add(new ExamQuestion { ExamId = exam.ExamId, QuestionId = q.QuestionId, OrderIndex = 1 });
                await db.SaveChangesAsync();
                userId = u.UserId;
                examId = exam.ExamId;
            }

            var principal = BuildPrincipal(userId, "race_live");
            var startRes = Assert.IsType<ObjectResult>(await CreateController(sp, principal).StartRun(new ChatRequest
            {
                Message = "Giải thích về thuật toán sắp xếp nhanh QuickSort?"
            }));
            var runId = ParseJson(startRes.Value).GetProperty("runId").GetString()!;

            Assert.True(await streamStarted.Task.WaitAsync(TimeSpan.FromSeconds(5)));

            // StartExam cắt ngang lượt chạy sống qua ActiveUserAiRegistry
            using (var examScope = sp.CreateScope())
            {
                var db = examScope.ServiceProvider.GetRequiredService<QuizDbContext>();
                var wrongSvc = examScope.ServiceProvider.GetRequiredService<WrongQuestionService>();
                var fin = examScope.ServiceProvider.GetRequiredService<ExamSessionFinalizationService>();
                var guard = examScope.ServiceProvider.GetRequiredService<TutorSecurityGuard>();
                var examCtrl = new ExamResultsController(db, wrongSvc, NullLogger<ExamResultsController>.Instance, fin, guard, registry);
                examCtrl.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = principal } };
                var examStartRes = await examCtrl.StartExam(new StartExamRequest { ExamId = examId });
                Assert.IsType<OkObjectResult>(examStartRes);
            }

            // Đợi run kết thúc ExamInterrupted (không gọi StreamRunEvents vì user đã In_Progress sẽ bị chặn 403 ngay ở guard)
            var run = hub.GetRunForUser(userId, runId)!;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (run.State == TutorLiveRunState.Running && sw.Elapsed < TimeSpan.FromSeconds(5))
            {
                await Task.Delay(25);
            }
            Assert.Equal(TutorLiveRunState.ExamInterrupted, run.State);

            using (var checkScope = sp.CreateScope())
            {
                var db = checkScope.ServiceProvider.GetRequiredService<QuizDbContext>();
                Assert.Empty(await db.ChatMessages.AsNoTracking().ToListAsync());
            }
        }

        [Fact]
        public async Task LiveRun_DeleteConversationMidRun_CancelsRunAndSavesNoOrphanedMessage()
        {
            using var conn = TestSqliteSchemaHelper.CreateFullConnection();
            var hub = new TutorLiveRunHub();
            var cache = new TutorLayer1CacheService();
            var registry = new ActiveUserAiRegistry();
            var quota = new UserAiDailyQuotaService(new AiResilienceOptions { DailyQuotaEnabled = true, UserDailyLimit = 30 });
            var deltaSent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            async IAsyncEnumerable<GroqStreamEvent> SlowWithPartial(
                string _,
                List<ChatMessage> __,
                string ___,
                [EnumeratorCancellation] CancellationToken ct)
            {
                yield return GroqStreamEvent.Delta("Phần đầu đang viết dở...");
                deltaSent.TrySetResult(true);
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
            }

            var streamClient = new ScriptedStreamTutorClient { Handler = SlowWithPartial };
            await using var sp = BuildServiceProvider(conn, new ScriptedChatClient(), streamClient, hub, cache, registry, quota);

            int userId;
            using (var seedScope = sp.CreateScope())
            {
                var db = seedScope.ServiceProvider.GetRequiredService<QuizDbContext>();
                var u = new User { Username = "del_midrun", PasswordHash = "h", FullName = "Del", Role = "User", IsActive = true, CreatedAt = DateTime.UtcNow };
                db.Users.Add(u);
                await db.SaveChangesAsync();
                userId = u.UserId;
            }

            var principal = BuildPrincipal(userId, "del_midrun");
            var startRes = Assert.IsType<ObjectResult>(await CreateController(sp, principal).StartRun(new ChatRequest
            {
                Message = "Giải thích thuật toán Dijkstra từng bước?"
            }));
            var startJson = ParseJson(startRes.Value);
            var runId = startJson.GetProperty("runId").GetString()!;
            var convId = startJson.GetProperty("conversationId").GetInt32();

            Assert.True(await deltaSent.Task.WaitAsync(TimeSpan.FromSeconds(5)));

            // Xóa hội thoại trong lúc run đang stream
            var delRes = await CreateController(sp, principal).DeleteConversation(convId);
            Assert.IsType<OkObjectResult>(delRes);

            var run = hub.GetRunForUser(userId, runId)!;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (run.State == TutorLiveRunState.Running && sw.Elapsed < TimeSpan.FromSeconds(5))
            {
                await Task.Delay(25);
            }
            Assert.NotEqual(TutorLiveRunState.Running, run.State);

            // Không được để lại ChatMessage mồ côi và không được ném lỗi FK
            using (var checkScope = sp.CreateScope())
            {
                var db = checkScope.ServiceProvider.GetRequiredService<QuizDbContext>();
                Assert.Empty(await db.TutorConversations.AsNoTracking().ToListAsync());
                Assert.Empty(await db.ChatMessages.AsNoTracking().ToListAsync());
            }
        }

        [Fact]
        public async Task LiveRun_ContinueIncompleteMessage_StreamsViaHubAndUpdatesMessage()
        {
            using var conn = TestSqliteSchemaHelper.CreateFullConnection();
            var hub = new TutorLiveRunHub();
            var cache = new TutorLayer1CacheService();
            var registry = new ActiveUserAiRegistry();
            var quota = new UserAiDailyQuotaService(new AiResilienceOptions { DailyQuotaEnabled = true, UserDailyLimit = 30 });

            async IAsyncEnumerable<GroqStreamEvent> ContinueHandler(
                string _,
                List<ChatMessage> __,
                string ___,
                [EnumeratorCancellation] CancellationToken ct)
            {
                await Task.Yield();
                yield return GroqStreamEvent.Delta(" và kết thúc hoàn chỉnh.");
                yield return GroqStreamEvent.Completed(new GroqCompletionResult(" và kết thúc hoàn chỉnh.", GroqCompletionStatus.Complete, "stop", true, "m", null));
            }

            var streamClient = new ScriptedStreamTutorClient { Handler = ContinueHandler };
            await using var sp = BuildServiceProvider(conn, new ScriptedChatClient(), streamClient, hub, cache, registry, quota);

            int userId, convId, msgId;
            using (var seedScope = sp.CreateScope())
            {
                var db = seedScope.ServiceProvider.GetRequiredService<QuizDbContext>();
                var u = new User { Username = "cont_live", PasswordHash = "h", FullName = "Cont", Role = "User", IsActive = true, CreatedAt = DateTime.UtcNow };
                db.Users.Add(u);
                await db.SaveChangesAsync();
                userId = u.UserId;

                var conv = new TutorConversation { UserId = u.UserId, Title = "Hội thoại dở", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
                db.TutorConversations.Add(conv);
                await db.SaveChangesAsync();
                convId = conv.ConversationId;

                var meta = new TutorMessageMetadata { Status = TutorMessageMetadata.StatusIncomplete, Reason = TutorMessageMetadata.ReasonLength, Revision = 1 };
                var msg = new ChatMessage
                {
                    Username = u.Username!,
                    ConversationId = convId,
                    UserMessage = "Trình bày cây nhị phân tìm kiếm",
                    AiResponse = "Cây nhị phân tìm kiếm có tính chất",
                    SentAt = DateTime.UtcNow.AddMinutes(-2),
                    Metadata = meta.Serialize(TutorConversationService.BuildSessionPrefix(convId))
                };
                db.ChatMessages.Add(msg);
                await db.SaveChangesAsync();
                msgId = msg.MessageId;
            }

            var principal = BuildPrincipal(userId, "cont_live");
            var startRes = Assert.IsType<ObjectResult>(await CreateController(sp, principal).StartContinueRun(new TutorContinueRequest
            {
                MessageId = msgId,
                ExpectedRevision = 1
            }));
            Assert.Equal(StatusCodes.Status202Accepted, startRes.StatusCode);
            var runId = ParseJson(startRes.Value).GetProperty("runId").GetString()!;

            using var body = new MemoryStream();
            await CreateController(sp, principal, body).StreamRunEvents(runId, 0, CancellationToken.None);
            body.Position = 0;
            var raw = new StreamReader(body, Encoding.UTF8).ReadToEnd();
            Assert.Contains("\"type\":\"done\"", raw);

            using (var checkScope = sp.CreateScope())
            {
                var db = checkScope.ServiceProvider.GetRequiredService<QuizDbContext>();
                var updated = await db.ChatMessages.SingleAsync(m => m.MessageId == msgId);
                Assert.Equal("Cây nhị phân tìm kiếm có tính chất và kết thúc hoàn chỉnh.", updated.AiResponse);
                var parsedMeta = TutorMessageMetadata.ParseOrLegacy(updated.Metadata, TutorConversationService.BuildSessionPrefix(convId));
                Assert.True(parsedMeta.IsComplete);
                Assert.Equal(1, parsedMeta.SuccessContinueCount);
            }
        }

        [Fact]
        public async Task ConversationsAndFeedbackEndpoints_EnforceSecurityGuardAndAntiIdor_AndQuotaWorks()
        {
            using var conn = TestSqliteSchemaHelper.CreateFullConnection();
            var hub = new TutorLiveRunHub();
            var cache = new TutorLayer1CacheService();
            var registry = new ActiveUserAiRegistry();
            var quota = new UserAiDailyQuotaService(new AiResilienceOptions { DailyQuotaEnabled = true, UserDailyLimit = 30 });
            await using var sp = BuildServiceProvider(conn, new ScriptedChatClient(), new ScriptedStreamTutorClient(), hub, cache, registry, quota);

            int userAId, userBId, inactiveId;
            using (var seedScope = sp.CreateScope())
            {
                var db = seedScope.ServiceProvider.GetRequiredService<QuizDbContext>();
                var uA = new User { Username = "idor_a", PasswordHash = "h", FullName = "A", Role = "User", IsActive = true, CreatedAt = DateTime.UtcNow };
                var uB = new User { Username = "idor_b", PasswordHash = "h", FullName = "B", Role = "User", IsActive = true, CreatedAt = DateTime.UtcNow };
                var uInactive = new User { Username = "idor_locked", PasswordHash = "h", FullName = "Locked", Role = "User", IsActive = false, CreatedAt = DateTime.UtcNow };
                db.Users.AddRange(uA, uB, uInactive);
                await db.SaveChangesAsync();
                userAId = uA.UserId;
                userBId = uB.UserId;
                inactiveId = uInactive.UserId;
            }

            var pA = BuildPrincipal(userAId, "idor_a");
            var pB = BuildPrincipal(userBId, "idor_b");
            var pInactive = BuildPrincipal(inactiveId, "idor_locked");

            // Tài khoản khóa bị chặn 403 ACCOUNT_INACTIVE ở cả /conversations và /quota
            var lockedList = Assert.IsType<ObjectResult>(await CreateController(sp, pInactive).ListConversations());
            Assert.Equal(StatusCodes.Status403Forbidden, lockedList.StatusCode);
            var lockedQuota = Assert.IsType<ObjectResult>(await CreateController(sp, pInactive).GetQuota());
            Assert.Equal(StatusCodes.Status403Forbidden, lockedQuota.StatusCode);

            // User A tạo hội thoại & kiểm tra quota
            var created = Assert.IsType<ObjectResult>(await CreateController(sp, pA).CreateConversation(new CreateTutorConversationRequest { Title = "Riêng tư A" }));
            Assert.Equal(StatusCodes.Status201Created, created.StatusCode);
            int convAId = ParseJson(created.Value).GetProperty("conversationId").GetInt32();

            var quotaRes = Assert.IsType<OkObjectResult>(await CreateController(sp, pA).GetQuota());
            Assert.Equal(30, ParseJson(quotaRes.Value).GetProperty("remaining").GetInt32());

            // User B không thể xem tin, đổi tên, xóa hay chạy vào hội thoại của User A -> 404
            Assert.IsType<NotFoundObjectResult>(await CreateController(sp, pB).GetConversationMessages(convAId));
            Assert.IsType<NotFoundObjectResult>(await CreateController(sp, pB).RenameConversation(convAId, new RenameTutorConversationRequest { Title = "Hack" }));
            Assert.IsType<NotFoundObjectResult>(await CreateController(sp, pB).DeleteConversation(convAId));
            Assert.IsType<NotFoundObjectResult>(await CreateController(sp, pB).StartRun(new ChatRequest { Message = "Hỏi ké vào hội thoại A", ConversationId = convAId }));
        }

        [Fact]
        public async Task AdminTutorTurns_StayIsolatedFromAdminChatbotHistoryAndClearAdmin()
        {
            using var conn = TestSqliteSchemaHelper.CreateFullConnection();
            var hub = new TutorLiveRunHub();
            var cache = new TutorLayer1CacheService();
            var registry = new ActiveUserAiRegistry();
            var quota = new UserAiDailyQuotaService(new AiResilienceOptions { DailyQuotaEnabled = true, UserDailyLimit = 30, AdminDailyLimit = 0 });
            var chatClient = new ScriptedChatClient();
            var streamClient = new ScriptedStreamTutorClient();
            await using var sp = BuildServiceProvider(conn, chatClient, streamClient, hub, cache, registry, quota);

            int adminId;
            using (var seedScope = sp.CreateScope())
            {
                var db = seedScope.ServiceProvider.GetRequiredService<QuizDbContext>();
                var admin = new User { Username = "admin_iso", PasswordHash = "h", FullName = "Admin", Role = "Admin", IsActive = true, CreatedAt = DateTime.UtcNow };
                db.Users.Add(admin);
                await db.SaveChangesAsync();
                adminId = admin.UserId;

                db.ChatMessages.Add(new ChatMessage
                {
                    Username = "admin_iso",
                    UserMessage = "Tạo đề SQL 10 câu",
                    AiResponse = "Đã tạo đề",
                    SentAt = DateTime.UtcNow,
                    Metadata = "{\"schemaVersion\":2,\"draftId\":\"admin-draft-1\"}"
                });
                await db.SaveChangesAsync();
            }

            var adminPrincipal = BuildPrincipal(adminId, "admin_iso", "Admin");
            var startRes = Assert.IsType<ObjectResult>(await CreateController(sp, adminPrincipal).StartRun(new ChatRequest
            {
                Message = "Giải thích nguyên lý hoạt động của chỉ mục B-Tree trong SQL?"
            }));
            var runId = ParseJson(startRes.Value).GetProperty("runId").GetString()!;
            using (var body = new MemoryStream())
            {
                await CreateController(sp, adminPrincipal, body).StreamRunEvents(runId, 0, CancellationToken.None);
            }

            // Admin gọi ClearHistory("admin") trên ChatbotController -> chỉ xóa tin Admin, giữ nguyên tin Tutor
            using (var checkScope = sp.CreateScope())
            {
                var db = checkScope.ServiceProvider.GetRequiredService<QuizDbContext>();
                var botCtrl = new ChatbotController(
                    chatClient,
                    db,
                    new FileParserService(),
                    tutorClient: streamClient,
                    tutorSecurityGuard: checkScope.ServiceProvider.GetRequiredService<TutorSecurityGuard>(),
                    tutorConversationService: checkScope.ServiceProvider.GetRequiredService<TutorConversationService>(),
                    tutorLayer1Cache: cache,
                    tutorLiveRunHub: hub,
                    tutorTurnExecutor: checkScope.ServiceProvider.GetRequiredService<TutorTurnExecutor>());
                botCtrl.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = adminPrincipal } };

                Assert.IsType<OkObjectResult>(await botCtrl.ClearHistory("admin"));

                var remaining = await db.ChatMessages.AsNoTracking().ToListAsync();
                Assert.Single(remaining);
                Assert.StartsWith("tutor_chat_v6:conv_", remaining[0].Metadata);
            }
        }

        [Fact]
        public async Task DeleteUser_WithTutorConversationsAndMessages_DeletesCleanlyWithoutFkViolation()
        {
            using var conn = TestSqliteSchemaHelper.CreateFullConnection();
            var hub = new TutorLiveRunHub();
            var cache = new TutorLayer1CacheService();
            var registry = new ActiveUserAiRegistry();
            var quota = new UserAiDailyQuotaService(new AiResilienceOptions { DailyQuotaEnabled = true, UserDailyLimit = 30 });
            await using var sp = BuildServiceProvider(conn, new ScriptedChatClient(), new ScriptedStreamTutorClient(), hub, cache, registry, quota);

            int adminId, studentId, convId;
            using (var seedScope = sp.CreateScope())
            {
                var db = seedScope.ServiceProvider.GetRequiredService<QuizDbContext>();
                var admin = new User { Username = "admin_del", PasswordHash = "h", FullName = "Admin", Role = "Admin", IsActive = true, CreatedAt = DateTime.UtcNow };
                var student = new User { Username = "student_del", PasswordHash = "h", FullName = "Student", Role = "User", IsActive = false, CreatedAt = DateTime.UtcNow };
                db.Users.AddRange(admin, student);
                await db.SaveChangesAsync();
                adminId = admin.UserId;
                studentId = student.UserId;

                var conv = new TutorConversation
                {
                    UserId = studentId,
                    Title = "Hội thoại trước khi xóa tài khoản",
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                };
                db.TutorConversations.Add(conv);
                await db.SaveChangesAsync();
                convId = conv.ConversationId;

                db.ChatMessages.Add(new ChatMessage
                {
                    Username = student.Username!,
                    ConversationId = convId,
                    UserMessage = "Stack là gì?",
                    AiResponse = "Stack là cấu trúc dữ liệu LIFO.",
                    SentAt = DateTime.UtcNow,
                    Metadata = new TutorMessageMetadata().Serialize(TutorConversationService.BuildSessionPrefix(convId))
                });
                await db.SaveChangesAsync();
            }

            // Giả lập có lượt chạy sống của học viên trước khi Admin xóa tài khoản
            Assert.True(hub.TryStartRun(studentId, convId, "ask", null, out var liveRun, out _));
            Assert.NotNull(liveRun);

            using (var deleteScope = sp.CreateScope())
            {
                var db = deleteScope.ServiceProvider.GetRequiredService<QuizDbContext>();
                var usersCtrl = new UsersController(
                    db,
                    Microsoft.Extensions.Logging.Abstractions.NullLogger<UsersController>.Instance,
                    syncService: null,
                    tutorLiveRunHub: hub);
                usersCtrl.ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext { User = BuildPrincipal(adminId, "admin_del", "Admin") }
                };

                var result = await usersCtrl.DeleteUser(studentId);
                Assert.IsType<NoContentResult>(result);
                Assert.True(liveRun!.IsDeletedByConversationRemoval);
                Assert.True(liveRun.Token.IsCancellationRequested);

                Assert.Null(await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.UserId == studentId));
                Assert.Empty(await db.TutorConversations.AsNoTracking().Where(c => c.UserId == studentId).ToListAsync());
                Assert.Empty(await db.ChatMessages.AsNoTracking().Where(m => m.ConversationId == convId).ToListAsync());
            }
        }
    }
}
