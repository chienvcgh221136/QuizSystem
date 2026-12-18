using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using QuizApi.Controllers;
using QuizApi.Models;
using QuizApi.Services;
using Xunit;

namespace QuizApi.Tests
{
    public class GroqServiceReliabilityTests
    {
        private sealed class StubHttpMessageHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;
            public List<string> CapturedBodies { get; } = new();

            public StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
            {
                _handler = handler;
            }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (request.Content != null)
                {
                    CapturedBodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));
                }
                return await _handler(request, cancellationToken);
            }
        }

        private static GroqService CreateGroqService(
            StubHttpMessageHandler handler,
            string textModel = "openai/gpt-oss-20b",
            string visionModel = "qwen/qwen3.8-27b",
            GroqQuotaTracker? tracker = null,
            TimeSpan? httpTimeout = null)
        {
            var prevKey = Environment.GetEnvironmentVariable("GROQ_API_KEY");
            var prevModel = Environment.GetEnvironmentVariable("GROQ_MODEL");
            var prevVision = Environment.GetEnvironmentVariable("GROQ_VISION_MODEL");
            try
            {
                Environment.SetEnvironmentVariable("GROQ_API_KEY", null);
                Environment.SetEnvironmentVariable("GROQ_MODEL", null);
                Environment.SetEnvironmentVariable("GROQ_VISION_MODEL", null);

                var config = new ConfigurationBuilder()
                    .AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["GroqSettings:ApiKey"] = "test-key-not-real",
                        ["GroqSettings:Model"] = textModel,
                        ["GroqSettings:VisionModel"] = visionModel
                    })
                    .Build();

                var httpClient = new HttpClient(handler);
                if (httpTimeout.HasValue)
                {
                    httpClient.Timeout = httpTimeout.Value;
                }
                return new GroqService(httpClient, config, tracker);
            }
            finally
            {
                Environment.SetEnvironmentVariable("GROQ_API_KEY", prevKey);
                Environment.SetEnvironmentVariable("GROQ_MODEL", prevModel);
                Environment.SetEnvironmentVariable("GROQ_VISION_MODEL", prevVision);
            }
        }

        private static HttpResponseMessage CreateSseResponse(params string[] sseLines)
        {
            var payload = string.Join("\n", sseLines) + "\n";
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "text/event-stream")
            };
            return resp;
        }

        [Fact]
        public void ResolveEffectiveReasoningEffort_RespectsModelFamilies()
        {
            Assert.Equal("low", GroqService.ResolveEffectiveReasoningEffort("openai/gpt-oss-20b", "low"));
            Assert.Equal("medium", GroqService.ResolveEffectiveReasoningEffort("openai/gpt-oss-120b", "MEDIUM"));
            Assert.Null(GroqService.ResolveEffectiveReasoningEffort("openai/gpt-oss-20b", "none"));

            // Qwen 3.8 không được nhận low/medium/high (sẽ bật reasoning đốt OTPM)
            Assert.Null(GroqService.ResolveEffectiveReasoningEffort("qwen/qwen3.8-27b", "low"));
            Assert.Null(GroqService.ResolveEffectiveReasoningEffort("qwen/qwen3.8-27b", "medium"));
            Assert.Equal("none", GroqService.ResolveEffectiveReasoningEffort("qwen/qwen3.8-27b", "none"));

            // Llama không hỗ trợ reasoning_effort
            Assert.Null(GroqService.ResolveEffectiveReasoningEffort("llama-3.3-70b-versatile", "low"));
        }

        [Fact]
        public async Task StreamChatEventsAsync_StopWithDone_ReturnsCompleteWithUsage()
        {
            var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(CreateSseResponse(
                "data: {\"choices\":[{\"delta\":{\"content\":\"Xin \"}}]}",
                "data: {\"choices\":[{\"delta\":{\"content\":\"chào!\"}}]}",
                "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":50,\"completion_tokens\":12,\"total_tokens\":62,\"completion_tokens_details\":{\"reasoning_tokens\":3}}}",
                "data: [DONE]")));

            var svc = CreateGroqService(handler);
            var deltas = new List<string>();
            GroqCompletionResult? completed = null;

            await foreach (var evt in svc.StreamChatEventsAsync(
                "sys", new List<ChatMessage>(), "hi",
                new GroqRequestOptions(MaxTokens: 3000, ReasoningEffort: "low")))
            {
                if (evt.Type == GroqStreamEventType.Delta && evt.DeltaContent != null)
                    deltas.Add(evt.DeltaContent);
                else if (evt.Type == GroqStreamEventType.Completed)
                    completed = evt.Completion;
            }

            Assert.Equal("Xin chào!", string.Concat(deltas));
            Assert.NotNull(completed);
            Assert.Equal(GroqCompletionStatus.Complete, completed!.Status);
            Assert.Equal("stop", completed.FinishReason);
            Assert.True(completed.ReceivedDone);
            Assert.Equal(12, completed.Usage?.CompletionTokens);
            Assert.Equal(3, completed.Usage?.ReasoningTokens);

            // Kiểm tra payload đã gửi reasoning_effort = "low" và max_tokens = 3000 cho openai/gpt-oss-20b
            Assert.Single(handler.CapturedBodies);
            using var reqDoc = JsonDocument.Parse(handler.CapturedBodies[0]);
            Assert.Equal(3000, reqDoc.RootElement.GetProperty("max_tokens").GetInt32());
            Assert.Equal("low", reqDoc.RootElement.GetProperty("reasoning_effort").GetString());
        }

        [Fact]
        public async Task StreamChatEventsAsync_LengthFinishReason_ReturnsTruncated()
        {
            var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(CreateSseResponse(
                "data: {\"choices\":[{\"delta\":{\"content\":\"Đoạn đang dở\"}}]}",
                "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"length\"}],\"usage\":{\"prompt_tokens\":40,\"completion_tokens\":1200,\"total_tokens\":1240}}",
                "data: [DONE]")));

            var svc = CreateGroqService(handler);
            GroqCompletionResult? completed = null;
            await foreach (var evt in svc.StreamChatEventsAsync("sys", new List<ChatMessage>(), "hi"))
            {
                if (evt.Type == GroqStreamEventType.Completed) completed = evt.Completion;
            }

            Assert.NotNull(completed);
            Assert.Equal(GroqCompletionStatus.Truncated, completed!.Status);
            Assert.Equal("length", completed.FinishReason);
            Assert.True(completed.ReceivedDone);
        }

        [Fact]
        public async Task StreamChatEventsAsync_EofBeforeDone_ReturnsInterrupted()
        {
            var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(CreateSseResponse(
                "data: {\"choices\":[{\"delta\":{\"content\":\"Mới được một nửa\"}}]}")));

            var svc = CreateGroqService(handler);
            GroqCompletionResult? completed = null;
            await foreach (var evt in svc.StreamChatEventsAsync("sys", new List<ChatMessage>(), "hi"))
            {
                if (evt.Type == GroqStreamEventType.Completed) completed = evt.Completion;
            }

            Assert.NotNull(completed);
            Assert.Equal(GroqCompletionStatus.Interrupted, completed!.Status);
            Assert.False(completed.ReceivedDone);
            Assert.Null(completed.FinishReason);
        }

        [Fact]
        public async Task StreamChatEventsAsync_DoneWithoutFinishReason_ReturnsInterrupted()
        {
            var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(CreateSseResponse(
                "data: {\"choices\":[{\"delta\":{\"content\":\"Không có finish_reason\"}}]}",
                "data: [DONE]")));

            var svc = CreateGroqService(handler);
            GroqCompletionResult? completed = null;
            await foreach (var evt in svc.StreamChatEventsAsync("sys", new List<ChatMessage>(), "hi"))
            {
                if (evt.Type == GroqStreamEventType.Completed) completed = evt.Completion;
            }

            Assert.NotNull(completed);
            Assert.Equal(GroqCompletionStatus.Interrupted, completed!.Status);
            Assert.True(completed.ReceivedDone);
        }

        [Fact]
        public async Task GroqService_ErrorMapping_Separates429From413And404And503()
        {
            // 1. 429 với "tokens per minute" phải là RateLimited (KHÔNG bị map nhầm sang 413)
            var h429 = new StubHttpMessageHandler((_, _) =>
            {
                var resp = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent(
                        "{\"error\":{\"message\":\"Rate limit reached on output tokens per minute (OTPM): Limit 1000, Used 850, Requested 600. Please try again in 17.4s.\"}}",
                        Encoding.UTF8, "application/json")
                };
                return Task.FromResult(resp);
            });
            var svc429 = CreateGroqService(h429);
            var ex429 = await Assert.ThrowsAsync<GroqApiException>(() =>
                svc429.ChatDetailedAsync("s", new List<ChatMessage>(), "u"));
            Assert.Equal(GroqFailureKind.RateLimited, ex429.FailureKind);
            Assert.Equal("RATE_LIMITED", ex429.ErrorCode);
            Assert.Equal(18, ex429.RetryAfterSeconds);
            Assert.Equal(1000, ex429.ReportedLimit);
            Assert.Equal(850, ex429.ReportedUsed);

            // 2. 404 model_not_found -> ModelUnavailable
            var h404 = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("{\"error\":{\"code\":\"model_not_found\"}}", Encoding.UTF8, "application/json")
            }));
            var ex404 = await Assert.ThrowsAsync<GroqApiException>(() =>
                CreateGroqService(h404).ChatDetailedAsync("s", new List<ChatMessage>(), "u"));
            Assert.Equal(GroqFailureKind.ModelUnavailable, ex404.FailureKind);
            Assert.Equal("MODEL_UNAVAILABLE", ex404.ErrorCode);

            // 3. 413 context_length_exceeded -> ContextTooLong
            var h413 = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.RequestEntityTooLarge)
            {
                Content = new StringContent("{\"error\":{\"message\":\"context_length_exceeded\"}}", Encoding.UTF8, "application/json")
            }));
            var ex413 = await Assert.ThrowsAsync<GroqApiException>(() =>
                CreateGroqService(h413).ChatDetailedAsync("s", new List<ChatMessage>(), "u"));
            Assert.Equal(GroqFailureKind.ContextTooLong, ex413.FailureKind);
            Assert.Equal("CONTEXT_TOO_LONG", ex413.ErrorCode);

            // 4. HttpRequestException -> NetworkError
            var hNet = new StubHttpMessageHandler((_, _) => throw new HttpRequestException("Connection reset"));
            var exNet = await Assert.ThrowsAsync<GroqApiException>(() =>
                CreateGroqService(hNet).ChatDetailedAsync("s", new List<ChatMessage>(), "u"));
            Assert.Equal(GroqFailureKind.NetworkError, exNet.FailureKind);
        }

        [Fact]
        public async Task GroqService_DistinguishesCallerCancellationFromHttpClientTimeout()
        {
            // 1. Caller token bị hủy -> ném nguyên OperationCanceledException (KHÔNG bọc thành GroqApiException)
            using var callerCts = new CancellationTokenSource();
            var hCancel = new StubHttpMessageHandler(async (_, ct) =>
            {
                await Task.Delay(5000, ct);
                return new HttpResponseMessage(HttpStatusCode.OK);
            });
            callerCts.CancelAfter(40);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                CreateGroqService(hCancel).ChatDetailedAsync("s", new List<ChatMessage>(), "u", cancellationToken: callerCts.Token));

            // 2. HttpClient.Timeout hết hạn trong khi callerCt CHƯA hủy -> GroqApiException(HttpClientTimeout)
            var hTimeout = new StubHttpMessageHandler(async (_, ct) =>
            {
                await Task.Delay(5000, ct);
                return new HttpResponseMessage(HttpStatusCode.OK);
            });
            var svcShortTimeout = CreateGroqService(hTimeout, httpTimeout: TimeSpan.FromMilliseconds(80));
            var exTimeout = await Assert.ThrowsAsync<GroqApiException>(() =>
                svcShortTimeout.ChatDetailedAsync("s", new List<ChatMessage>(), "u", cancellationToken: CancellationToken.None));
            Assert.Equal(GroqFailureKind.HttpClientTimeout, exTimeout.FailureKind);
            Assert.Equal("UPSTREAM_TIMEOUT", exTimeout.ErrorCode);
        }

        [Fact]
        public async Task GroqQuotaTracker_ConcurrentReservations_NeverExceedOtpmLimit()
        {
            var now = new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero);
            var tracker = new GroqQuotaTracker(() => now);

            var tasks = Enumerable.Range(0, 6)
                .Select(_ => Task.Run(() => tracker.TryReserveVisionBudget("qwen/qwen3.8-27b", requestedCeiling: 600)))
                .ToArray();

            var results = await Task.WhenAll(tasks);
            var grantedList = results.Where(r => r.Allowed).ToList();
            var deniedList = results.Where(r => !r.Allowed).ToList();

            Assert.True(grantedList.Sum(r => r.GrantedMaxTokens) <= GroqQuotaTracker.DefaultConservativeOtpmLimit);
            Assert.NotEmpty(deniedList);
            Assert.All(deniedList, d => Assert.True(d.RetryAfterSeconds > 0));
        }

        [Fact]
        public void GroqQuotaTracker_SettleWithoutUsageAnd429UsedSync_NeverChargesZeroOrDoubleCounts()
        {
            var now = new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero);
            var tracker = new GroqQuotaTracker(() => now);

            // 1. Reserve 300 -> Settle CompletedWithUsage(300)
            var r1 = tracker.TryReserveVisionBudget("qwen/qwen3.8-27b", requestedCeiling: 300);
            Assert.True(r1.Allowed);
            tracker.SettleReservation(r1.Handle, GroqQuotaSettlementOutcome.CompletedWithUsage, actualCompletionTokens: 300);
            Assert.Equal(300, tracker.GetSnapshotForTesting("qwen/qwen3.8-27b").TrackedUsed);

            // 2. Reserve 250 -> Settle CompletedWithoutUsage (Usage == null) -> phải giữ bảo thủ >= 250, KHÔNG về 0
            var r2 = tracker.TryReserveVisionBudget("qwen/qwen3.8-27b", requestedCeiling: 250);
            Assert.True(r2.Allowed);
            tracker.SettleReservation(r2.Handle, GroqQuotaSettlementOutcome.CompletedWithoutUsage, emittedChars: 100);
            Assert.Equal(550, tracker.GetSnapshotForTesting("qwen/qwen3.8-27b").TrackedUsed);

            // 3. Gặp 429 báo Limit 1000, Used 850 -> externalOffset = 850 - 550 = 300 (không cộng trùng 550)
            tracker.RecordRateLimit("qwen/qwen3.8-27b", retryAfterSeconds: 15, reportedLimit: 1000, reportedUsed: 850);
            var snap1 = tracker.GetSnapshotForTesting("qwen/qwen3.8-27b");
            Assert.Equal(550, snap1.TrackedUsed);
            Assert.Equal(300, snap1.ExternalOffset);

            // 4. Lỗi 429 liên tiếp thứ 2 cũng báo Used 850 -> ghi đè externalOffset = 300 (KHÔNG cộng dồn thành 600)
            tracker.RecordRateLimit("qwen/qwen3.8-27b", retryAfterSeconds: 15, reportedLimit: 1000, reportedUsed: 850);
            var snap2 = tracker.GetSnapshotForTesting("qwen/qwen3.8-27b");
            Assert.Equal(300, snap2.ExternalOffset);

            // 5. Trong cooldown -> fail-fast
            var blocked = tracker.TryReserveVisionBudget("qwen/qwen3.8-27b", requestedCeiling: 400);
            Assert.False(blocked.Allowed);
            Assert.True(blocked.RetryAfterSeconds is >= 14 and <= 16);

            // 6. Hết 65 giây -> cửa sổ ledger & externalOffset đều giải phóng
            now = now.AddSeconds(65);
            var afterReset = tracker.TryReserveVisionBudget("qwen/qwen3.8-27b", requestedCeiling: 900);
            Assert.True(afterReset.Allowed);
            Assert.Equal(900, afterReset.GrantedMaxTokens);
        }

        [Fact]
        public async Task GroqService_VisionPaths_PassGrantedMaxTokensDirectlyToGroqPayload()
        {
            var now = new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero);
            var tracker = new GroqQuotaTracker(() => now);
            // Đã dùng 400 tokens trước đó -> ngân sách còn lại chỉ còn 600
            var pre = tracker.TryReserveVisionBudget("qwen/qwen3.8-27b", 400);
            tracker.SettleReservation(pre.Handle, GroqQuotaSettlementOutcome.CompletedWithUsage, actualCompletionTokens: 400);

            var handler = new StubHttpMessageHandler((req, _) =>
            {
                var accept = req.Headers.Accept.ToString();
                if (accept.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(CreateSseResponse(
                        "data: {\"choices\":[{\"delta\":{\"content\":\"OK\"}}]}",
                        "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":100,\"completion_tokens\":50,\"total_tokens\":150}}",
                        "data: [DONE]"));
                }

                var json = "{\"choices\":[{\"finish_reason\":\"stop\",\"message\":{\"content\":\"[]\"}}],\"usage\":{\"prompt_tokens\":100,\"completion_tokens\":40,\"total_tokens\":140}}";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                });
            });

            var svc = CreateGroqService(handler, visionModel: "qwen/qwen3.8-27b", tracker: tracker);

            // Đường 1: Tutor Vision (StreamChatEventsAsync) -> dù caller yêu cầu 900, phải truyền đúng GrantedMaxTokens = 600
            await foreach (var _ in svc.StreamChatEventsAsync(
                "sys", new List<ChatMessage>(), "xem ảnh",
                new GroqRequestOptions(MaxTokens: 900, ReasoningEffort: "low"),
                imageDataUrl: "data:image/png;base64,iVBORw0KGgo="))
            { }

            using (var doc1 = JsonDocument.Parse(handler.CapturedBodies[0]))
            {
                Assert.Equal(600, doc1.RootElement.GetProperty("max_tokens").GetInt32());
                Assert.False(doc1.RootElement.TryGetProperty("reasoning_effort", out _));
            }

            // Sau khi dùng thêm 50 -> ngân sách còn 550
            // Đường 2: Vision Exam Extract (ChatWithVisionDetailedAsync) -> phải truyền đúng GrantedMaxTokens = 550
            var extractRes = await svc.ChatWithVisionDetailedAsync(
                "extract", new List<string> { "AAAA" },
                new GroqRequestOptions(MaxTokens: 900));
            Assert.Equal(GroqCompletionStatus.Complete, extractRes.Status);

            using (var doc2 = JsonDocument.Parse(handler.CapturedBodies[1]))
            {
                Assert.Equal(550, doc2.RootElement.GetProperty("max_tokens").GetInt32());
            }
        }

        private sealed class DetailedFakeGroqChatClient : IGroqChatClient
        {
            public GroqRequestOptions? LastOptions { get; private set; }
            public Func<GroqRequestOptions?, Task<GroqCompletionResult>> Handler { get; set; } =
                _ => Task.FromResult(new GroqCompletionResult("OK", GroqCompletionStatus.Complete, "stop", true, "openai/gpt-oss-20b", null));

            public Task<string> ChatAsync(string systemPrompt, List<ChatMessage> history, string userMessage, int? maxTokens = null, CancellationToken cancellationToken = default)
                => Task.FromResult("legacy");

            public Task<GroqCompletionResult> ChatDetailedAsync(string systemPrompt, List<ChatMessage> history, string userMessage, GroqRequestOptions? options = null, CancellationToken cancellationToken = default)
            {
                LastOptions = options;
                return Handler(options);
            }
        }

        [Fact]
        public async Task WrongQuestionService_Uses2000TokensLowEffort_AndMaps429AndTruncated()
        {
            using var conn = TestSqliteSchemaHelper.CreateFullConnection();
            var dbOptions = new DbContextOptionsBuilder<QuizDbContext>()
                .UseSqlite(conn)
                .AddInterceptors(new SqliteHintRewriteInterceptor())
                .Options;
            await using var db = new QuizDbContext(dbOptions);

            db.Users.Add(new User { UserId = 1, Username = "u1", PasswordHash = "h", FullName = "U1", Role = "User", IsActive = true, CreatedAt = DateTime.UtcNow });
            db.Exams.Add(new Exam
            {
                ExamId = 1,
                Title = "Đề Toán",
                Category = "Toán",
                Level = "Trung cấp",
                TimeLimit = 30,
                TotalScore = 10,
                Status = "Published",
                CreatedBy = "admin",
                CreatedAt = DateTime.UtcNow
            });
            db.QuestionBank.Add(new QuestionBank
            {
                QuestionId = 10,
                Category = "Toán",
                Level = "Trung cấp",
                Content = "2+2=?",
                OptionA = "3",
                OptionB = "4",
                OptionC = "5",
                OptionD = "6",
                CorrectOption = "B",
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            });
            db.ExamResults.Add(new ExamResult
            {
                ResultId = 100,
                UserId = 1,
                ExamId = 1,
                StartTime = DateTime.UtcNow.AddMinutes(-10),
                SubmitTime = DateTime.UtcNow.AddMinutes(-5),
                Score = 0,
                Status = "Submitted",
                SnapshotVersion = 0,
                ScoringVersion = ScoringVersionHelper.Scale10V1
            });
            db.UserAnswers.Add(new UserAnswer
            {
                ResultId = 100,
                QuestionId = 10,
                SelectedOption = "A",
                IsCorrect = false
            });
            db.WrongQuestionProgress.Add(new WrongQuestionProgress
            {
                UserId = 1,
                QuestionId = 10,
                IsMastered = true,
                IsDismissed = false,
                LastMissedResultId = 100,
                LastMissedAt = DateTime.UtcNow.AddMinutes(-5)
            });
            await db.SaveChangesAsync();

            // 1. Trả về Truncated (finish_reason == "length")
            var fake = new DetailedFakeGroqChatClient
            {
                Handler = _ => Task.FromResult(new GroqCompletionResult(
                    "Giải thích bị cắt giữa chừng...",
                    GroqCompletionStatus.Truncated,
                    "length",
                    true,
                    "openai/gpt-oss-20b",
                    null))
            };
            var sp1 = new ServiceCollection().AddSingleton<IGroqChatClient>(fake).BuildServiceProvider();
            var svc1 = new WrongQuestionService(db, NullLogger<WrongQuestionService>.Instance, sp1);
            var outcome1 = await svc1.AskAiWrongQuestionAsync(1, 10);

            Assert.Equal(200, outcome1.StatusCode);
            Assert.Equal(2000, fake.LastOptions?.MaxTokens);
            Assert.Equal("low", fake.LastOptions?.ReasoningEffort);
            Assert.True(outcome1.Data!.IsTruncated);
            Assert.Equal("length", outcome1.Data.FinishReason);

            // 2. Ném GroqApiException 429 -> trả 429 RATE_LIMITED + RetryAfterSeconds
            var fake429 = new DetailedFakeGroqChatClient
            {
                Handler = _ => throw new GroqApiException(
                    HttpStatusCode.TooManyRequests,
                    GroqFailureKind.RateLimited,
                    "RATE_LIMITED",
                    "429",
                    retryAfterSeconds: 22)
            };
            var sp2 = new ServiceCollection().AddSingleton<IGroqChatClient>(fake429).BuildServiceProvider();
            var svc2 = new WrongQuestionService(db, NullLogger<WrongQuestionService>.Instance, sp2);
            var outcome2 = await svc2.AskAiWrongQuestionAsync(1, 10);

            Assert.Equal(429, outcome2.StatusCode);
            Assert.Equal("RATE_LIMITED", outcome2.Code);
            Assert.Equal(22, outcome2.RetryAfterSeconds);
        }

        private sealed class RateLimitedVisionClient : IGroqVisionClient
        {
            public List<int> BatchSizesAttempted { get; } = new();

            public Task<string> ChatWithVisionAsync(string systemPrompt, List<string> base64JpegImages, CancellationToken cancellationToken = default)
                => throw new NotImplementedException();

            public Task<GroqCompletionResult> ChatWithVisionDetailedAsync(
                string systemPrompt,
                List<string> base64JpegImages,
                GroqRequestOptions? options = null,
                CancellationToken cancellationToken = default)
            {
                BatchSizesAttempted.Add(base64JpegImages.Count);
                throw new GroqApiException(
                    HttpStatusCode.TooManyRequests,
                    GroqFailureKind.RateLimited,
                    "RATE_LIMITED",
                    "429 OTPM exceeded",
                    retryAfterSeconds: 25);
            }
        }

        [Fact]
        public async Task ExamsController_Vision429WithLongRetryAfter_DoesNotSplitImagesAndReturns429()
        {
            using var conn = TestSqliteSchemaHelper.CreateFullConnection();
            await using var db = new QuizDbContext(new DbContextOptionsBuilder<QuizDbContext>().UseSqlite(conn).Options);

            // Tạo docx giả lập chứa 2 ảnh nhúng tối giản bằng DocumentFormat.OpenXml không cần thiết — gọi trực tiếp private method qua reflection để kiểm chứng đúng nhánh InvokeVisionOrChatWithRetryAsync
            var visionClient = new RateLimitedVisionClient();
            var cfg = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Cloudinary:CloudName"] = "test-cloud",
                    ["Cloudinary:ApiKey"] = "test-key",
                    ["Cloudinary:ApiSecret"] = "test-secret"
                })
                .Build();
            var controller = new ExamsController(db, new FileParserService(), visionClient, new CloudinaryService(cfg));
            controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

            var method = typeof(ExamsController).GetMethod(
                "InvokeVisionOrChatWithRetryAsync",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            Assert.NotNull(method);

            var chunkErrors = new List<string>();
            var task = (Task)method!.Invoke(controller, new object[]
            {
                "prompt",
                new List<string> { "img1", "img2" },
                false,
                chunkErrors,
                CancellationToken.None
            })!;
            await task;

            // Khi gặp 429 với Retry-After = 25s (> 15s): chỉ gọi ĐÚNG 1 lần [2], TUYỆT ĐỐI không tách thành [2, 1, 1]
            Assert.Equal(new[] { 2 }, visionClient.BatchSizesAttempted);
            Assert.Single(chunkErrors);
        }
    }
}
