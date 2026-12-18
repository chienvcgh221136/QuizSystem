using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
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
using QuizApi.Services.Tutor;
using Xunit;

namespace QuizApi.Tests
{
    public class AiEndpointsQuotaAndSimulationTests
    {
        private sealed class FakePageFileParserService : FileParserService
        {
            private readonly List<string> _pages;
            public int? LastMaxPagesArg { get; private set; }

            public FakePageFileParserService(List<string> pages)
            {
                _pages = pages;
            }

            public override Task<ParsedDocument> ExtractFromPdfAsync(Stream stream, int? maxPages = null)
            {
                LastMaxPagesArg = maxPages;
                var limited = maxPages.HasValue && maxPages.Value > 0
                    ? _pages.Take(maxPages.Value).ToList()
                    : _pages.ToList();
                return Task.FromResult(new ParsedDocument { PageImages = limited });
            }
        }

        private sealed class DelegateHttpHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, string, int, CancellationToken, Task<HttpResponseMessage>> _fn;
            private int _count;
            public int CallCount => Volatile.Read(ref _count);

            public DelegateHttpHandler(Func<HttpRequestMessage, string, int, CancellationToken, Task<HttpResponseMessage>> fn)
            {
                _fn = fn;
            }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var idx = Interlocked.Increment(ref _count);
                var body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : string.Empty;
                return await _fn(request, body, idx, cancellationToken);
            }
        }

        private sealed class MidStreamFailStream : Stream
        {
            private readonly byte[] _first;
            private bool _sent;
            public MidStreamFailStream(string firstChunk) => _first = Encoding.UTF8.GetBytes(firstChunk);
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override int Read(byte[] buffer, int offset, int count)
            {
                if (!_sent)
                {
                    _sent = true;
                    Buffer.BlockCopy(_first, 0, buffer, offset, _first.Length);
                    return _first.Length;
                }
                throw new IOException("Mid-stream failure");
            }
            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (!_sent)
                {
                    _sent = true;
                    _first.CopyTo(buffer.Span);
                    return ValueTask.FromResult(_first.Length);
                }
                throw new IOException("Mid-stream failure");
            }
        }

        private sealed class ControllableVisionClient : IGroqVisionClient, IVisionBatchingPolicy
        {
            private readonly Func<int, string, List<string>, CancellationToken, Task<GroqCompletionResult>> _fn;
            private int _callIndex;
            public int CallCount => Volatile.Read(ref _callIndex);
            public bool RequiresConservativeVisionBatching { get; set; }
            public int MaxVisionImagesPerRequest { get; set; } = 3;

            public ControllableVisionClient(Func<int, string, List<string>, CancellationToken, Task<GroqCompletionResult>> fn)
            {
                _fn = fn;
            }

            public async Task<string> ChatWithVisionAsync(string systemPrompt, List<string> base64JpegImages, CancellationToken cancellationToken = default)
            {
                var res = await ChatWithVisionDetailedAsync(systemPrompt, base64JpegImages, null, cancellationToken);
                return res.Content;
            }

            public Task<GroqCompletionResult> ChatWithVisionDetailedAsync(
                string systemPrompt,
                List<string> base64JpegImages,
                GroqRequestOptions? options = null,
                CancellationToken cancellationToken = default)
            {
                var idx = Interlocked.Increment(ref _callIndex);
                return _fn(idx, systemPrompt, base64JpegImages, cancellationToken);
            }
        }

        private static DefaultHttpContext CreateHttpContextForUser(int userId, string username, string role = "User")
        {
            var httpContext = new DefaultHttpContext();
            httpContext.Response.Body = new MemoryStream();
            var claims = new[]
            {
                new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
                new Claim(ClaimTypes.Name, username),
                new Claim(ClaimTypes.Role, role),
                new Claim("jti", "sess-1")
            };
            httpContext.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"));
            return httpContext;
        }

        private static string ReadResponseBody(HttpContext ctx)
        {
            ctx.Response.Body.Position = 0;
            using var reader = new StreamReader(ctx.Response.Body, Encoding.UTF8, leaveOpen: true);
            return reader.ReadToEnd();
        }

        [Fact]
        public async Task ChatbotController_TutorStream_And_TutorContinueStream_ReturnHttp429JsonBeforeSseHeadersWhenQuotaExhausted()
        {
            await using var conn = SqliteQuizTestFixture.CreateInitializedConnection();
            await using var db = SqliteQuizTestFixture.CreateDbContext(conn);

            db.Users.Add(new User
            {
                UserId = 1,
                Username = "sv1",
                PasswordHash = "hash",
                FullName = "SV 1",
                Role = "User",
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            });
            var incompleteMeta = new TutorMessageMetadata
            {
                Status = TutorMessageMetadata.StatusIncomplete,
                Reason = TutorMessageMetadata.ReasonLength,
                Revision = 1
            };
            var msg = new ChatMessage
            {
                Username = "sv1",
                UserMessage = "Giải thích đệ quy",
                AiResponse = "Đệ quy là...",
                SentAt = DateTime.UtcNow,
                Metadata = incompleteMeta.Serialize($"{ChatbotController.TutorChatMetadata}:sess-1")
            };
            db.ChatMessages.Add(msg);
            await db.SaveChangesAsync();

            var options = new AiResilienceOptions { UserDailyLimit = 1 };
            var quota = new UserAiDailyQuotaService(options);
            // Exhaust user 1's single daily slot
            var first = quota.TryReserve(1, "User");
            Assert.True(quota.Commit(first.Handle));

            var fakeChat = new FakeGroqChatClient();
            var fakeTutor = new FakeGroqTutorClient();
            var usageLogger = new StructuredAiUsageLogger(NullLogger<StructuredAiUsageLogger>.Instance, options);

            // 1. TutorStream preflight 429 JSON BEFORE text/event-stream headers
            {
                var controller = new ChatbotController(
                    fakeChat, db, new FileParserService(), fakeTutor,
                    dailyQuota: quota, usageLogger: usageLogger, aiOptions: options);
                var ctx = CreateHttpContextForUser(1, "sv1", "User");
                controller.ControllerContext = new ControllerContext { HttpContext = ctx };

                await controller.TutorStream(new ChatRequest { Message = "Hỏi thêm về OOP" }, CancellationToken.None);

                Assert.Equal(429, ctx.Response.StatusCode);
                Assert.StartsWith("application/json", ctx.Response.ContentType, StringComparison.OrdinalIgnoreCase);
                var body = ReadResponseBody(ctx);
                Assert.Contains("AI_DAILY_QUOTA_EXCEEDED", body);
                using var doc = JsonDocument.Parse(body);
                Assert.True(doc.RootElement.GetProperty("retryAfterSeconds").GetInt32() > 0);
                Assert.Empty(fakeTutor.Calls);
                Assert.Empty(fakeChat.CapturedCalls);
            }

            // 2. TutorContinueStream preflight 429 JSON BEFORE text/event-stream headers
            {
                var controller = new ChatbotController(
                    fakeChat, db, new FileParserService(), fakeTutor,
                    dailyQuota: quota, usageLogger: usageLogger, aiOptions: options);
                var ctx = CreateHttpContextForUser(1, "sv1", "User");
                controller.ControllerContext = new ControllerContext { HttpContext = ctx };

                await controller.TutorContinueStream(new TutorContinueRequest { MessageId = msg.MessageId, ExpectedRevision = 1 }, CancellationToken.None);

                Assert.Equal(429, ctx.Response.StatusCode);
                Assert.StartsWith("application/json", ctx.Response.ContentType, StringComparison.OrdinalIgnoreCase);
                var body = ReadResponseBody(ctx);
                Assert.Contains("AI_DAILY_QUOTA_EXCEEDED", body);
                using var doc = JsonDocument.Parse(body);
                Assert.True(doc.RootElement.GetProperty("retryAfterSeconds").GetInt32() > 0);
                Assert.Empty(fakeTutor.Calls);
            }
        }

        [Fact]
        public async Task ChatbotController_TutorStream_And_TutorContinueStream_NoGeminiFallbackAfterDeltaEmitted()
        {
            await using var conn = SqliteQuizTestFixture.CreateInitializedConnection();
            await using var db = SqliteQuizTestFixture.CreateDbContext(conn);

            db.Users.Add(new User
            {
                UserId = 2,
                Username = "sv2",
                PasswordHash = "hash",
                FullName = "SV 2",
                Role = "User",
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            });
            var incompleteMeta = new TutorMessageMetadata
            {
                Status = TutorMessageMetadata.StatusIncomplete,
                Reason = TutorMessageMetadata.ReasonLength,
                Revision = 1
            };
            var existingMsg = new ChatMessage
            {
                Username = "sv2",
                UserMessage = "Hỏi tiếp",
                AiResponse = "Phần mở đầu rất rõ ràng",
                SentAt = DateTime.UtcNow,
                Metadata = incompleteMeta.Serialize($"{ChatbotController.TutorChatMetadata}:sess-1")
            };
            db.ChatMessages.Add(existingMsg);
            await db.SaveChangesAsync();

            var options = new AiResilienceOptions
            {
                GroqTextModel = "openai/gpt-oss-20b",
                GroqTextFallbackModels = new[] { "openai/gpt-oss-120b" },
                GeminiApiKey = "test-gemini-key",
                UserDailyLimit = 10
            };
            var cfg = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["GroqSettings:ApiKey"] = "test-groq-key" })
                .Build();

            var longEmittedChunk = new string('A', 260) + " — đoạn nội dung dài vượt quá ngưỡng ContinuationHeadBufferChars (240 ký tự) để đảm bảo SSE delta đã thực sự gửi tới Frontend.";
            var groqHandler = new DelegateHttpHandler((_, _, _, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new MidStreamFailStream(
                        $"data: {{\"choices\":[{{\"delta\":{{\"content\":\"{longEmittedChunk}\"}}}}]}}\n\n"))
                }));
            var geminiHandler = new DelegateHttpHandler((_, _, _, _) =>
                throw new InvalidOperationException("Gemini must NEVER be called after client delta emitted"));

            var groq = new GroqService(new HttpClient(groqHandler), cfg, new GroqQuotaTracker(options), options);
            var gemini = new GeminiFallbackService(new HttpClient(geminiHandler), options, new GeminiBulkhead(options));
            var health = new ProviderHealthTracker(options);
            var resilient = new ResilientAiClient(groq, gemini, health, options, retryDelayProvider: _ => TimeSpan.Zero);
            var quota = new UserAiDailyQuotaService(options);

            // 1. TutorStream
            {
                var controller = new ChatbotController(resilient, db, new FileParserService(), resilient, dailyQuota: quota, aiOptions: options);
                var ctx = CreateHttpContextForUser(2, "sv2", "User");
                controller.ControllerContext = new ControllerContext { HttpContext = ctx };

                await controller.TutorStream(new ChatRequest { Message = "Giải thích LINQ" }, CancellationToken.None);

                Assert.Equal(0, geminiHandler.CallCount);
                var sse = ReadResponseBody(ctx);
                Assert.Contains("\"type\":\"incomplete\"", sse);
                var today = AppTimeHelper.NowVietnam().ToString("yyyy-MM-dd");
                Assert.Equal(1, quota.GetDaySnapshotForTesting(2, today).UsedCount);
            }

            // 2. TutorContinueStream
            {
                var controller = new ChatbotController(resilient, db, new FileParserService(), resilient, dailyQuota: quota, aiOptions: options);
                var ctx = CreateHttpContextForUser(2, "sv2", "User");
                controller.ControllerContext = new ControllerContext { HttpContext = ctx };

                await controller.TutorContinueStream(
                    new TutorContinueRequest { MessageId = existingMsg.MessageId, ExpectedRevision = 1 },
                    CancellationToken.None);

                Assert.Equal(0, geminiHandler.CallCount);
                var sse = ReadResponseBody(ctx);
                Assert.Contains("\"type\":\"incomplete\"", sse);
                var today = AppTimeHelper.NowVietnam().ToString("yyyy-MM-dd");
                Assert.Equal(2, quota.GetDaySnapshotForTesting(2, today).UsedCount);
            }
        }

        [Fact]
        public async Task ChatbotController_Ask_EnforcesSingleShared180sTimeoutAndSingleReservation()
        {
            await using var conn = SqliteQuizTestFixture.CreateInitializedConnection();
            await using var db = SqliteQuizTestFixture.CreateDbContext(conn);

            db.Users.Add(new User
            {
                UserId = 5,
                Username = "admin1",
                PasswordHash = "hash",
                FullName = "Admin 1",
                Role = "Admin",
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();

            var options = new AiResilienceOptions
            {
                UserDailyLimit = 10,
                AdminDailyLimit = 5, // explicitly capped to verify single reservation count
                AskTotalTimeoutSeconds = 180
            };
            var quota = new UserAiDailyQuotaService(options);

            // 1. Unauthenticated request gets 401 without touching quota or AI
            {
                var fakeAi = new FakeGroqChatClient();
                var controller = new ChatbotController(fakeAi, db, new FileParserService(), dailyQuota: quota, aiOptions: options);
                var anonCtx = new DefaultHttpContext();
                controller.ControllerContext = new ControllerContext { HttpContext = anonCtx };

                var unauthResult = await controller.Ask(new ChatRequest { Message = "Tạo đề C#" }, CancellationToken.None);
                Assert.IsType<UnauthorizedObjectResult>(unauthResult);
                Assert.Empty(fakeAi.CapturedCalls);
            }

            // 2. Authenticated Ask shares single 180s DeadlineUtc and consumes strictly 1 reservation
            {
                DateTimeOffset? observedDeadline = null;
                var fakeAi = new FakeGroqChatClient
                {
                    ResponseToReturn = "{\"category\":\"C#\",\"level\":\"Trung cấp\",\"questions\":[{\"text\":\"Q1\",\"options\":[\"A\",\"B\",\"C\",\"D\"],\"answer\":\"A\"}],\"message\":\"OK\"}",
                    OnBeforeReturnAsync = (_, _) =>
                    {
                        observedDeadline = AiExecutionScope.Current?.DeadlineUtc;
                        AiExecutionScope.Current?.RecordDispatched();
                        AiExecutionScope.Current?.RecordOutputObserved();
                        return Task.CompletedTask;
                    }
                };
                var controller = new ChatbotController(fakeAi, db, new FileParserService(), dailyQuota: quota, aiOptions: options);
                var ctx = CreateHttpContextForUser(5, "admin1", "Admin");
                controller.ControllerContext = new ControllerContext { HttpContext = ctx };

                var before = DateTimeOffset.UtcNow;
                var res = await controller.Ask(new ChatRequest { Message = "Tạo đề từ file", FileContent = "Câu 1: 1+1=?" }, CancellationToken.None);

                Assert.IsType<OkObjectResult>(res);
                Assert.NotNull(observedDeadline);
                var deltaSec = (observedDeadline!.Value - before).TotalSeconds;
                Assert.InRange(deltaSec, 170, 190);

                var today = AppTimeHelper.NowVietnam().ToString("yyyy-MM-dd");
                Assert.Equal(1, quota.GetDaySnapshotForTesting(5, today).UsedCount);
                Assert.Equal(0, quota.GetDaySnapshotForTesting(5, today).ActiveReservedCount);
            }
        }

        [Fact]
        public async Task ExamsController_ParseVision_Enforces270sBudget_OrderedMerge_15ChunkCap_AndPartialCommit()
        {
            await using var conn = SqliteQuizTestFixture.CreateInitializedConnection();
            await using var db = SqliteQuizTestFixture.CreateDbContext(conn);

            var options = new AiResilienceOptions
            {
                AdminDailyLimit = 5, // explicitly finite to assert Commit vs Refund!
                VisionTotalTimeoutSeconds = 270,
                VisionReservationTtlSeconds = 360,
                MaxPdfPages = 30,
                MaxVisionChunks = 15,
                MaxConcurrentVisionChunks = 2
            };
            var quota = new UserAiDailyQuotaService(options);
            var dummyCloudinary = new CloudinaryService(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Cloudinary:CloudName"] = "test-cloud",
                    ["Cloudinary:ApiKey"] = "test-key",
                    ["Cloudinary:ApiSecret"] = "test-secret"
                })
                .Build());

            // Subcase A: 4 chunks (8 pages @ 2 pages/chunk), chunk 1 & 2 succeed (chunk 2 returns faster than chunk 1),
            // chunk 3 fails with 429 -> merged strictly in ascending order Q1 then Q2, 1 reservation Committed!
            {
                var pages = Enumerable.Range(1, 8).Select(i => Convert.ToBase64String(new byte[] { (byte)i })).ToList();
                var parser = new FakePageFileParserService(pages);
                var vision = new ControllableVisionClient(async (_, prompt, _, ct) =>
                {
                    AiExecutionScope.Current?.RecordDispatched();
                    if (prompt.Contains("trang 1 đến 2"))
                    {
                        await Task.Delay(60, ct); // slower than chunk 2 to prove ordered merge!
                        AiExecutionScope.Current?.RecordOutputObserved();
                        return new GroqCompletionResult("[{\"Text\":\"Chunk1Question\",\"Options\":[\"A\",\"B\",\"C\",\"D\"],\"Answer\":\"A\"}]", GroqCompletionStatus.Complete, "stop", true, "m", null);
                    }
                    if (prompt.Contains("trang 3 đến 4"))
                    {
                        AiExecutionScope.Current?.RecordOutputObserved();
                        return new GroqCompletionResult("[{\"Text\":\"Chunk2Question\",\"Options\":[\"A\",\"B\",\"C\",\"D\"],\"Answer\":\"B\"}]", GroqCompletionStatus.Complete, "stop", true, "m", null);
                    }
                    throw new GroqApiException(HttpStatusCode.TooManyRequests, GroqFailureKind.RateLimited, "RATE_LIMITED", "429", retryAfterSeconds: 30);
                });

                var controller = new ExamsController(db, parser, vision, dummyCloudinary, quota, null, options);
                controller.ControllerContext = new ControllerContext { HttpContext = CreateHttpContextForUser(7, "admin7", "Admin") };

                using var ms = new MemoryStream(new byte[] { 1, 2, 3 });
                var formFile = new FormFile(ms, 0, ms.Length, "file", "test.pdf");
                var res = await controller.ParseDocumentWithVision(formFile);
                var ok = Assert.IsType<OkObjectResult>(res);

                var json = JsonSerializer.SerializeToElement(ok.Value);
                var questions = json.GetProperty("questions");
                Assert.Equal(2, questions.GetArrayLength());
                Assert.Equal("Chunk1Question", questions[0].GetProperty("Text").GetString());
                Assert.Equal("Chunk2Question", questions[1].GetProperty("Text").GetString());
                Assert.Equal(30, parser.LastMaxPagesArg);

                var today = AppTimeHelper.NowVietnam().ToString("yyyy-MM-dd");
                Assert.Equal(1, quota.GetDaySnapshotForTesting(7, today).UsedCount);
                Assert.Equal(0, quota.GetDaySnapshotForTesting(7, today).ActiveReservedCount);
            }

            // Subcase B: All chunks rejected with pre-generation 429 -> 1 logical reservation Refunded!
            {
                var pages = Enumerable.Range(1, 4).Select(i => Convert.ToBase64String(new byte[] { (byte)i })).ToList();
                var parser = new FakePageFileParserService(pages);
                var vision = new ControllableVisionClient((_, _, _, _) =>
                {
                    AiExecutionScope.Current?.RecordDispatched();
                    throw new GroqApiException(HttpStatusCode.TooManyRequests, GroqFailureKind.RateLimited, "RATE_LIMITED", "429", retryAfterSeconds: 30);
                });

                var controller = new ExamsController(db, parser, vision, dummyCloudinary, quota, null, options);
                controller.ControllerContext = new ControllerContext { HttpContext = CreateHttpContextForUser(8, "admin8", "Admin") };

                using var ms = new MemoryStream(new byte[] { 1, 2, 3 });
                var formFile = new FormFile(ms, 0, ms.Length, "file", "fail.pdf");
                var res = await controller.ParseDocumentWithVision(formFile);
                Assert.IsType<OkObjectResult>(res);

                var today = AppTimeHelper.NowVietnam().ToString("yyyy-MM-dd");
                Assert.Equal(0, quota.GetDaySnapshotForTesting(8, today).UsedCount);
                Assert.Equal(0, quota.GetDaySnapshotForTesting(8, today).ActiveReservedCount);
            }

            // Subcase C: 15-chunk cap enforced (40 pages capped to 30 pages -> 15 chunks @ 2 pages/chunk)
            {
                var pages = Enumerable.Range(1, 40).Select(i => Convert.ToBase64String(new byte[] { (byte)(i % 250) })).ToList();
                var parser = new FakePageFileParserService(pages);
                var vision = new ControllableVisionClient((_, _, _, _) =>
                {
                    AiExecutionScope.Current?.RecordDispatched();
                    AiExecutionScope.Current?.RecordOutputObserved();
                    return Task.FromResult(new GroqCompletionResult("[]", GroqCompletionStatus.Complete, "stop", true, "m", null));
                });

                var controller = new ExamsController(db, parser, vision, dummyCloudinary, quota, null, options);
                controller.ControllerContext = new ControllerContext { HttpContext = CreateHttpContextForUser(9, "admin9", "Admin") };

                using var ms = new MemoryStream(new byte[] { 1, 2, 3 });
                var formFile = new FormFile(ms, 0, ms.Length, "file", "big.pdf");
                await controller.ParseDocumentWithVision(formFile);

                Assert.Equal(30, parser.LastMaxPagesArg);
                Assert.Equal(15, vision.CallCount);
            }
        }

        // ═══════════════════════════════════════════════════════════════════════
        // Task 8: 8 Deterministic Integration & Concurrency Simulation Scenarios
        // ═══════════════════════════════════════════════════════════════════════

        private sealed class CapturingUsageLogger : IAiUsageLogger
        {
            private readonly StructuredAiUsageLogger _inner;
            private readonly object _sync = new();
            public List<AiUsageLogEntry> Entries { get; } = new();

            public CapturingUsageLogger(AiResilienceOptions options)
            {
                _inner = new StructuredAiUsageLogger(NullLogger<StructuredAiUsageLogger>.Instance, options);
            }

            public void Log(AiUsageLogEntry entry)
            {
                _inner.Log(entry);
                lock (_sync)
                {
                    Entries.Add(entry);
                }
            }

            public string ComputeUserIdHash(int userId) => _inner.ComputeUserIdHash(userId);
            public string NormalizeCorrelationId(string? incoming) => _inner.NormalizeCorrelationId(incoming);
        }

        private static async Task<(SqliteConnection Keeper, string ConnString, int QuestionId)> CreateSharedWrongQuestionDbForSimAsync(int[] userIds)
        {
            var connString = $"Data Source=sim_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
            var keeper = new SqliteConnection(connString);
            await keeper.OpenAsync();
            using (var schemaConn = SqliteQuizTestFixture.CreateInitializedConnection())
            {
                schemaConn.BackupDatabase(keeper);
            }

            await using var seedConn = new SqliteConnection(connString);
            await seedConn.OpenAsync();
            await using var db = SqliteQuizTestFixture.CreateDbContext(seedConn);

            const int questionId = 300;
            int resultId = 500;
            foreach (var uid in userIds)
            {
                await SqliteQuizTestFixture.SeedMissedQuestionAsync(
                    db,
                    userId: uid,
                    examId: 20,
                    resultId: resultId++,
                    questionId: questionId,
                    content: "Thuật toán sắp xếp nhanh (QuickSort) có độ phức tạp trung bình là gì?",
                    optionA: "O(n)",
                    optionB: "O(n log n)",
                    optionC: "O(n^2)",
                    optionD: "O(log n)",
                    correctOption: "B",
                    explanation: "Trung bình là O(n log n).",
                    createProgress: true,
                    isMastered: false,
                    isDismissed: false);
            }
            return (keeper, connString, questionId);
        }

        private static async Task<(SqliteConnection Conn, QuizDbContext Db)> OpenSimDbAsync(string connString)
        {
            var conn = new SqliteConnection(connString);
            await conn.OpenAsync();
            using (var pragma = conn.CreateCommand())
            {
                pragma.CommandText = "PRAGMA busy_timeout = 5000;";
                await pragma.ExecuteNonQueryAsync();
            }
            return (conn, SqliteQuizTestFixture.CreateDbContext(conn));
        }

        private static HttpResponseMessage BuildGeminiOkResponse(string text, int promptTokens = 30, int completionTokens = 15, string finishReason = "STOP")
        {
            var json = JsonSerializer.Serialize(new
            {
                candidates = new[]
                {
                    new
                    {
                        content = new { parts = new[] { new { text } } },
                        finishReason
                    }
                },
                usageMetadata = new
                {
                    promptTokenCount = promptTokens,
                    candidatesTokenCount = completionTokens,
                    totalTokenCount = promptTokens + completionTokens
                }
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        }

        [Fact]
        public async Task Simulation_10DistinctUsersConcurrent_IndependentQuotas()
        {
            var options = new AiResilienceOptions { UserDailyLimit = 5 };
            var quota = new UserAiDailyQuotaService(options);
            var usageLogger = new CapturingUsageLogger(options);

            var tasks = Enumerable.Range(1, 10).Select(uid => Task.Run(async () =>
            {
                var reserve = quota.TryReserve(uid, "User");
                Assert.True(reserve.Allowed);
                await Task.Delay(10);
                Assert.True(quota.SettleByOutcome(reserve.Handle, new AiExecutionOutcome(AiExecutionMilestone.ProviderOutputObserved, true, false, true, false)));
                return reserve.Handle!;
            })).ToArray();

            var handles = await Task.WhenAll(tasks);
            foreach (var h in handles)
            {
                var snap = quota.GetDaySnapshotForTesting(h.UserId, h.DayKey);
                Assert.Equal(1, snap.UsedCount);
                Assert.Equal(0, snap.ActiveReservedCount);
            }
        }

        [Fact]
        public async Task Simulation_10ConcurrentRequestsSameUserId_AtomicReservationWithConcurrentCleanup()
        {
            var options = new AiResilienceOptions { UserDailyLimit = 3 };
            var quota = new UserAiDailyQuotaService(options);

            using var cleanupCts = new CancellationTokenSource();
            var cleanupTask = Task.Run(async () =>
            {
                while (!cleanupCts.IsCancellationRequested)
                {
                    quota.CleanupExpiredAndOldSettled();
                    await Task.Yield();
                }
            });

            var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Task.Run(async () =>
            {
                var r = quota.TryReserve(42, "User");
                if (r.Allowed)
                {
                    await Task.Delay(15);
                    quota.Commit(r.Handle);
                }
                return r;
            })));

            cleanupCts.Cancel();
            await cleanupTask;

            var allowed = results.Where(r => r.Allowed).ToList();
            var denied = results.Where(r => !r.Allowed).ToList();
            Assert.Equal(3, allowed.Count);
            Assert.Equal(7, denied.Count);
            Assert.All(denied, d => Assert.True(d.RetryAfterSeconds > 0));

            var snap = quota.GetDaySnapshotForTesting(42, allowed[0].Handle!.DayKey);
            Assert.Equal(3, snap.UsedCount);
            Assert.Equal(0, snap.ActiveReservedCount);
        }

        [Fact]
        public async Task Simulation_10ConcurrentStudentsSameCacheKey_Groq429FallsBackToGemini()
        {
            var userIds = Enumerable.Range(1, 10).ToArray();
            var (keeper, connString, questionId) = await CreateSharedWrongQuestionDbForSimAsync(userIds);
            await using var _ = keeper;

            var options = new AiResilienceOptions
            {
                GroqTextModel = "openai/gpt-oss-20b",
                GroqTextFallbackModels = new[] { "openai/gpt-oss-120b" },
                GeminiApiKey = "test-gemini-key",
                GeminiTextModel = "gemini-3.5-flash-lite",
                UserDailyLimit = 30,
                LogHashSecret = "sim-hmac-secret"
            };
            var cfg = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["GroqSettings:ApiKey"] = "test-groq-key" })
                .Build();

            var geminiStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseGemini = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var groqHandler = new DelegateHttpHandler((_, body, _, _) =>
            {
                if (body.Contains("openai/gpt-oss-20b"))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                    {
                        Content = new StringContent(
                            "{\"error\":{\"message\":\"Rate limit reached for model `openai/gpt-oss-20b` on requests per minute (RPM).\"}}",
                            Encoding.UTF8, "application/json")
                    });
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent(
                        "{\"error\":{\"message\":\"Rate limit reached on organization limit (OTPM).\"}}",
                        Encoding.UTF8, "application/json")
                });
            });

            var geminiHandler = new DelegateHttpHandler(async (_, _, _, _) =>
            {
                geminiStarted.TrySetResult();
                await releaseGemini.Task;
                return BuildGeminiOkResponse("Gợi ý QuickSort chuẩn từ Gemini.", promptTokens: 45, completionTokens: 22);
            });

            var groq = new GroqService(new HttpClient(groqHandler), cfg, new GroqQuotaTracker(options), options);
            var gemini = new GeminiFallbackService(new HttpClient(geminiHandler), options, new GeminiBulkhead(options));
            var health = new ProviderHealthTracker(options);
            var resilient = new ResilientAiClient(groq, gemini, health, options, retryDelayProvider: _ => TimeSpan.Zero);

            var quota = new UserAiDailyQuotaService(options);
            using var cache = new WrongQuestionAiCacheService(options, quota);
            var usageLogger = new CapturingUsageLogger(options);

            var sp = new ServiceCollection()
                .AddSingleton<IGroqChatClient>(resilient)
                .BuildServiceProvider();

            // Launch leader (user 1) first to guarantee flight is Open, then launch users 2..10 while Gemini is in flight
            var leaderTask = Task.Run(async () =>
            {
                var (c, db) = await OpenSimDbAsync(connString);
                await using var _c = c;
                await using var _db = db;
                var svc = new WrongQuestionService(db, NullLogger<WrongQuestionService>.Instance, sp, quota, cache, usageLogger, options);
                return (UserId: 1, Outcome: await svc.AskAiWrongQuestionAsync(1, questionId, CancellationToken.None));
            });

            await geminiStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var waiterTasks = Enumerable.Range(2, 9).Select(uid => Task.Run(async () =>
            {
                var (c, db) = await OpenSimDbAsync(connString);
                await using var _c = c;
                await using var _db = db;
                var svc = new WrongQuestionService(db, NullLogger<WrongQuestionService>.Instance, sp, quota, cache, usageLogger, options);
                return (UserId: uid, Outcome: await svc.AskAiWrongQuestionAsync(uid, questionId, CancellationToken.None));
            })).ToArray();

            await Task.Delay(200);

            // Dismiss user 10 mid-flight -> user 10 MUST receive 404 via its own independent Phase 3a SQL recheck!
            {
                var (c, dismissDb) = await OpenSimDbAsync(connString);
                await using var _c = c;
                await using var _db = dismissDb;
                var prog10 = await dismissDb.WrongQuestionProgress.FirstAsync(p => p.UserId == 10 && p.QuestionId == questionId);
                prog10.IsDismissed = true;
                prog10.DismissedAt = AppTimeHelper.NowVietnam();
                await dismissDb.SaveChangesAsync();
            }

            releaseGemini.SetResult();

            var allResults = new List<(int UserId, AskAiOutcome Outcome)> { await leaderTask };
            allResults.AddRange(await Task.WhenAll(waiterTasks));

            Assert.Equal(2, groqHandler.CallCount); // 20b model-429 -> 120b org-429
            Assert.Equal(1, geminiHandler.CallCount); // Strictly 1 logical AI execution!

            var active9 = allResults.Where(r => r.UserId != 10).ToList();
            Assert.Equal(9, active9.Count);
            Assert.All(active9, r =>
            {
                Assert.Equal(200, r.Outcome.StatusCode);
                Assert.Equal("Gợi ý QuickSort chuẩn từ Gemini.", r.Outcome.Data!.Answer);
            });

            var dismissed10 = allResults.Single(r => r.UserId == 10);
            Assert.Equal(404, dismissed10.Outcome.StatusCode);

            var today = AppTimeHelper.NowVietnam().ToString("yyyy-MM-dd");
            foreach (var uid in userIds)
            {
                var snap = quota.GetDaySnapshotForTesting(uid, today);
                Assert.Equal(1, snap.UsedCount);
                Assert.Equal(0, snap.ActiveReservedCount);
            }

            // Usage logs recorded HMAC UserIdHash and Exact usage from Gemini
            Assert.Equal(10, usageLogger.Entries.Count);
            Assert.Contains(usageLogger.Entries, e =>
                e.Provider == AiProviderKind.Gemini &&
                e.UsageStatus == AiUsageStatus.Exact &&
                e.PromptTokens == 45 &&
                e.CompletionTokens == 22 &&
                e.UserIdHash == usageLogger.ComputeUserIdHash(1));
        }

        [Fact]
        public async Task Simulation_SingleFlightLeaderCanceled_WaitersContinueAndSucceed()
        {
            var options = new AiResilienceOptions { UserDailyLimit = 10 };
            var quota = new UserAiDailyQuotaService(options);
            using var cache = new WrongQuestionAiCacheService(options, quota);

            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var hLeader = quota.TryReserve(1, "User").Handle!;
            var hW1 = quota.TryReserve(2, "User").Handle!;
            var hW2 = quota.TryReserve(3, "User").Handle!;

            using var leaderCts = new CancellationTokenSource();
            var leaderTask = cache.ExecuteSingleFlightAsync("k-sim-lead", hLeader, TimeSpan.FromSeconds(30), async (ctx, ct) =>
            {
                ctx.RecordDispatched();
                started.TrySetResult();
                await release.Task.WaitAsync(ct);
                ctx.RecordOutputObserved();
                return new SingleFlightExecutionOutcome(
                    true,
                    new GroqCompletionResult("Completed despite leader cancel", GroqCompletionStatus.Complete, "stop", true, "m", null),
                    null,
                    ctx.ToOutcome(explicitSuccess: true),
                    true);
            }, leaderCts.Token);

            await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var w1Task = cache.ExecuteSingleFlightAsync("k-sim-lead", hW1, TimeSpan.FromSeconds(30), (_, _) => throw new InvalidOperationException(), CancellationToken.None);
            var w2Task = cache.ExecuteSingleFlightAsync("k-sim-lead", hW2, TimeSpan.FromSeconds(30), (_, _) => throw new InvalidOperationException(), CancellationToken.None);

            await Task.Delay(50);
            leaderCts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => leaderTask);

            release.SetResult();
            var r1 = await w1Task;
            var r2 = await w2Task;

            Assert.True(r1.Success);
            Assert.True(r2.Success);
            Assert.Equal("Completed despite leader cancel", r1.Completion!.Content);
            Assert.Equal("Completed despite leader cancel", r2.Completion!.Content);
            Assert.Equal(1, quota.GetDaySnapshotForTesting(1, hLeader.DayKey).UsedCount);
            Assert.Equal(1, quota.GetDaySnapshotForTesting(2, hW1.DayKey).UsedCount);
            Assert.Equal(1, quota.GetDaySnapshotForTesting(3, hW2.DayKey).UsedCount);
        }

        [Fact]
        public async Task Simulation_SingleFlightWaiterCanceledMidFlight_ReservationSettlesOnImmutableOutcome()
        {
            var options = new AiResilienceOptions { UserDailyLimit = 10, RefundOnPostDispatchTimeout = false };
            var quota = new UserAiDailyQuotaService(options);
            using var cache = new WrongQuestionAiCacheService(options, quota);

            // Post-dispatch timeout -> Commit for both Leader and departed Waiter
            var dispatched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finishTimeout = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var hL = quota.TryReserve(11, "User").Handle!;
            var hW = quota.TryReserve(12, "User").Handle!;

            var lTask = cache.ExecuteSingleFlightAsync("k-sim-timeout", hL, TimeSpan.FromSeconds(30), async (ctx, _) =>
            {
                ctx.RecordDispatched();
                dispatched.TrySetResult();
                await finishTimeout.Task;
                ctx.MarkPostDispatchTimeoutOrDrop();
                return new SingleFlightExecutionOutcome(false, null, AskAiOutcome.Error(504, "UPSTREAM_TIMEOUT", "timeout"), ctx.ToOutcome(), false);
            }, CancellationToken.None);

            await dispatched.Task.WaitAsync(TimeSpan.FromSeconds(3));
            using var wCts = new CancellationTokenSource();
            var wTask = cache.ExecuteSingleFlightAsync("k-sim-timeout", hW, TimeSpan.FromSeconds(30), (_, _) => throw new InvalidOperationException(), wCts.Token);
            await Task.Delay(40);
            wCts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wTask);

            Assert.Equal(1, quota.GetDaySnapshotForTesting(12, hW.DayKey).ActiveReservedCount);
            finishTimeout.SetResult();
            await lTask;

            Assert.Equal(1, quota.GetDaySnapshotForTesting(11, hL.DayKey).UsedCount);
            Assert.Equal(1, quota.GetDaySnapshotForTesting(12, hW.DayKey).UsedCount);
            Assert.Equal(0, quota.GetDaySnapshotForTesting(12, hW.DayKey).ActiveReservedCount);
        }

        [Fact]
        public async Task Simulation_StreamErrorAfterClientDeltaEmitted_NoCrossProviderConcatenation()
        {
            // Verified end-to-end across ResilientAiClient with mid-stream failure after client delta emitted
            var options = new AiResilienceOptions { GeminiApiKey = "test-gemini-key", UserDailyLimit = 10 };
            var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["GroqSettings:ApiKey"] = "test-groq-key" }).Build();

            var groqHandler = new DelegateHttpHandler((_, _, _, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new MidStreamFailStream("data: {\"choices\":[{\"delta\":{\"content\":\"Phần 1 từ Groq\"}}]}\n\n"))
                }));
            var geminiHandler = new DelegateHttpHandler((_, _, _, _) =>
                throw new InvalidOperationException("Must not call Gemini after client delta emitted"));

            var resilient = new ResilientAiClient(
                new GroqService(new HttpClient(groqHandler), cfg, new GroqQuotaTracker(options), options),
                new GeminiFallbackService(new HttpClient(geminiHandler), options, new GeminiBulkhead(options)),
                new ProviderHealthTracker(options),
                options,
                retryDelayProvider: _ => TimeSpan.Zero);

            var quota = new UserAiDailyQuotaService(options);
            var h = quota.TryReserve(21, "User").Handle!;
            var ctx = new AiExecutionContext("c-s6", "l-s6", h.ReservationId, "TutorStream", DateTimeOffset.UtcNow.AddMinutes(2));

            var emitted = new StringBuilder();
            GroqCompletionResult? completed = null;
            using (AiExecutionScope.Begin(ctx))
            {
                await foreach (var evt in resilient.StreamChatEventsAsync("sys", new List<ChatMessage>(), "hi"))
                {
                    if (evt.Type == GroqStreamEventType.Delta)
                    {
                        ctx.RecordEmittedDeltaToClient();
                        emitted.Append(evt.DeltaContent);
                    }
                    else if (evt.Type == GroqStreamEventType.Completed)
                    {
                        completed = evt.Completion;
                    }
                }
            }
            quota.SettleByOutcome(h, ctx.ToOutcome());

            Assert.Equal("Phần 1 từ Groq", emitted.ToString());
            Assert.Equal(GroqCompletionStatus.Interrupted, completed!.Status);
            Assert.Equal(0, geminiHandler.CallCount);
            Assert.Equal(1, quota.GetDaySnapshotForTesting(21, h.DayKey).UsedCount);
        }

        [Fact]
        public async Task Simulation_BufferedOutputDiscardedBeforeClientEmit_FallbacksCleanlyAndCommitsQuota()
        {
            var options = new AiResilienceOptions { GeminiApiKey = "test-gemini-key", UserDailyLimit = 10 };
            var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["GroqSettings:ApiKey"] = "test-groq-key" }).Build();

            var groqHandler = new DelegateHttpHandler((_, _, _, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"choices\":[{\"finish_reason\":\"length\",\"message\":{\"content\":\"Buffered Groq cut\"}}]}", Encoding.UTF8, "application/json")
                }));
            var geminiHandler = new DelegateHttpHandler((_, _, _, _) =>
                Task.FromResult(BuildGeminiOkResponse("Complete clean Gemini output")));

            var resilient = new ResilientAiClient(
                new GroqService(new HttpClient(groqHandler), cfg, new GroqQuotaTracker(options), options),
                new GeminiFallbackService(new HttpClient(geminiHandler), options, new GeminiBulkhead(options)),
                new ProviderHealthTracker(options),
                options,
                retryDelayProvider: _ => TimeSpan.Zero);

            var quota = new UserAiDailyQuotaService(options);
            var h = quota.TryReserve(22, "User").Handle!;
            var ctx = new AiExecutionContext("c-s7", "l-s7", h.ReservationId, "Ask", DateTimeOffset.UtcNow.AddMinutes(2));

            GroqCompletionResult res;
            using (AiExecutionScope.Begin(ctx))
            {
                res = await resilient.ChatDetailedAsync("sys", new List<ChatMessage>(), "hi");
            }
            quota.SettleByOutcome(h, ctx.ToOutcome());

            Assert.Equal("Complete clean Gemini output", res.Content);
            Assert.DoesNotContain("Buffered Groq", res.Content);
            Assert.True(ctx.ProviderOutputObserved);
            Assert.Equal(1, quota.GetDaySnapshotForTesting(22, h.DayKey).UsedCount);
        }

        [Fact]
        public async Task Simulation_MultiChunkVisionAndParallelText_PerRequestAttemptBudgetOrderAndBulkheadIsolation()
        {
            var options = new AiResilienceOptions
            {
                GroqTextModel = "openai/gpt-oss-20b",
                GroqTextFallbackModels = Array.Empty<string>(),
                GroqVisionModel = "qwen/qwen3.8-27b",
                GroqVisionFallbackModels = Array.Empty<string>(),
                GeminiApiKey = "test-gemini-key",
                GeminiTextModel = "gemini-3.5-flash-lite",
                GeminiVisionModel = "gemini-3.8-flash",
                GeminiMaxConcurrency = 4,
                GeminiVisionMaxConcurrency = 2,
                GeminiQueueTimeoutMs = 5000,
                VisionTotalTimeoutSeconds = 270,
                MaxConcurrentVisionChunks = 2,
                MaxTotalVisionProviderAttempts = 60,
                AdminDailyLimit = 0,
                UserDailyLimit = 30
            };
            var cfg = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["GroqSettings:ApiKey"] = "test-groq-key" })
                .Build();

            int activeGeminiVision = 0;
            int maxObservedGeminiVision = 0;

            var groqHandler = new DelegateHttpHandler((_, _, _, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("{\"error\":{\"message\":\"Rate limit reached on organization limit (OTPM).\"}}", Encoding.UTF8, "application/json")
                }));

            var geminiHandler = new DelegateHttpHandler(async (_, body, _, ct) =>
            {
                bool isVision = body.Contains("inlineData", StringComparison.Ordinal);
                if (isVision)
                {
                    var cur = Interlocked.Increment(ref activeGeminiVision);
                    int snapshotMax;
                    do
                    {
                        snapshotMax = Volatile.Read(ref maxObservedGeminiVision);
                    } while (cur > snapshotMax && Interlocked.CompareExchange(ref maxObservedGeminiVision, cur, snapshotMax) != snapshotMax);

                    try
                    {
                        using var reqDoc = JsonDocument.Parse(body);
                        var promptText = reqDoc.RootElement.GetProperty("contents")[0].GetProperty("parts")[0].GetProperty("text").GetString() ?? string.Empty;
                        string label = promptText.Contains("trang 1 đến 2") ? "C0"
                            : promptText.Contains("trang 3 đến 4") ? "C1"
                            : promptText.Contains("trang 5 đến 6") ? "C2"
                            : "C3";
                        await Task.Delay(label == "C0" ? 45 : 15, ct);
                        var qJson = $"[{{\"Text\":\"{label}-Question\",\"Options\":[\"A\",\"B\",\"C\",\"D\"],\"Answer\":\"A\"}}]";
                        return BuildGeminiOkResponse(qJson, 50, 25);
                    }
                    finally
                    {
                        Interlocked.Decrement(ref activeGeminiVision);
                    }
                }
                else
                {
                    await Task.Delay(15, ct);
                    return BuildGeminiOkResponse("Text reply OK", 20, 10);
                }
            });

            var bulkhead = new GeminiBulkhead(options);
            var health = new ProviderHealthTracker(options);
            var quota = new UserAiDailyQuotaService(options);
            var usageLogger = new CapturingUsageLogger(options);
            var dummyCloudinary = new CloudinaryService(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Cloudinary:CloudName"] = "test-cloud",
                    ["Cloudinary:ApiKey"] = "test-key",
                    ["Cloudinary:ApiSecret"] = "test-secret"
                })
                .Build());

            ResilientAiClient CreateScopedClient() =>
                new(
                    new GroqService(new HttpClient(groqHandler), cfg, new GroqQuotaTracker(options), options),
                    new GeminiFallbackService(new HttpClient(geminiHandler), options, bulkhead),
                    health,
                    options,
                    usageLogger,
                    retryDelayProvider: _ => TimeSpan.Zero);

            // Launch 2 concurrent 4-chunk Vision requests (8 pages @ 2 pages/chunk once Groq CB opens or 1 page/chunk) + 10 parallel Text requests
            // Pre-open Groq CB via 1 quick failed probe so both Vision requests run 2-page chunks (4 chunks each) directly on Gemini concurrently!
            await CreateScopedClient().ChatDetailedAsync("sys", new List<ChatMessage>(), "warmup");
            Assert.True(health.IsCircuitOpen(AiProviderKind.Groq));

            var pages8 = Enumerable.Range(1, 8).Select(i => Convert.ToBase64String(new byte[] { (byte)i })).ToList();

            var visionTasks = Enumerable.Range(1, 2).Select(vIdx => Task.Run(async () =>
            {
                await using var conn = SqliteQuizTestFixture.CreateInitializedConnection();
                await using var db = SqliteQuizTestFixture.CreateDbContext(conn);
                var client = CreateScopedClient();
                var parser = new FakePageFileParserService(pages8);
                var controller = new ExamsController(db, parser, client, dummyCloudinary, quota, usageLogger, options);
                controller.ControllerContext = new ControllerContext { HttpContext = CreateHttpContextForUser(900 + vIdx, $"admin{vIdx}", "Admin") };

                using var ms = new MemoryStream(new byte[] { 1, 2, 3 });
                var formFile = new FormFile(ms, 0, ms.Length, "file", $"doc{vIdx}.pdf");
                var res = await controller.ParseDocumentWithVision(formFile);
                var ok = Assert.IsType<OkObjectResult>(res);
                var payload = JsonSerializer.SerializeToElement(ok.Value);
                return payload.GetProperty("questions").EnumerateArray().Select(q => q.GetProperty("Text").GetString()!).ToList();
            })).ToArray();

            var textTasks = Enumerable.Range(1, 10).Select(tIdx => Task.Run(async () =>
            {
                var client = CreateScopedClient();
                var ctx = new AiExecutionContext($"ct-{tIdx}", $"lt-{tIdx}", null, "Tutor", DateTimeOffset.UtcNow.AddMinutes(2));
                using (AiExecutionScope.Begin(ctx))
                {
                    var res = await client.ChatDetailedAsync("sys", new List<ChatMessage>(), $"Q{tIdx}");
                    return res.Content;
                }
            })).ToArray();

            var visionResults = await Task.WhenAll(visionTasks);
            var textResults = await Task.WhenAll(textTasks);

            // Bulkhead isolation: Gemini Vision concurrency NEVER exceeded VisionMaxConcurrency (2)!
            Assert.True(maxObservedGeminiVision <= 2, $"Observed concurrent Gemini Vision = {maxObservedGeminiVision} > 2");
            Assert.Equal(4, bulkhead.CurrentTotalAvailable);
            Assert.Equal(2, bulkhead.CurrentVisionAvailable);

            // Both Vision requests merged strictly in ascending order C0..C3!
            Assert.All(visionResults, qs => Assert.Equal(new[] { "C0-Question", "C1-Question", "C2-Question", "C3-Question" }, qs));
            Assert.All(textResults, r => Assert.Equal("Text reply OK", r));

            // Usage logs recorded per-request ProviderAttemptCount, ChunkCount, and Exact UsageStatus for both Vision requests
            var visionLogs = usageLogger.Entries.Where(e => e.Feature == "ExamsParseVision").ToList();
            Assert.Equal(2, visionLogs.Count);
            Assert.All(visionLogs, log =>
            {
                Assert.Equal(4, log.ChunkCount);
                Assert.Equal(4, log.ProviderAttemptCount);
                Assert.Equal(AiUsageStatus.Exact, log.UsageStatus);
            });
        }
    }
}
