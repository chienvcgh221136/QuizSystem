using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IdentityModel.Tokens.Jwt;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using QuizApi.Controllers;
using QuizApi.Models;
using QuizApi.Services;
using QuizApi.Services.ExamAssistant;
using QuizApi.Services.Tutor;
using Xunit;

namespace QuizApi.Tests
{
    public class TutorContinuationAndLockTests
    {
        private sealed class ScriptedGroqTutorClient : IGroqTutorClient
        {
            public sealed record CallRecord(
                string SystemPrompt,
                List<ChatMessage> History,
                string UserMessage,
                GroqRequestOptions? Options,
                string? ImageDataUrl);

            public List<CallRecord> Calls { get; } = new();
            public Func<int, CallRecord, CancellationToken, IAsyncEnumerable<GroqStreamEvent>>? StreamFactory { get; set; }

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
                var rec = new CallRecord(systemPrompt, history ?? new List<ChatMessage>(), userMessage, options, imageDataUrl);
                Calls.Add(rec);
                int idx = Calls.Count;
                if (StreamFactory == null)
                {
                    yield return GroqStreamEvent.Completed(new GroqCompletionResult(
                        string.Empty, GroqCompletionStatus.Complete, "stop", true, "openai/gpt-oss-20b", null));
                    yield break;
                }

                await foreach (var evt in StreamFactory(idx, rec, cancellationToken))
                {
                    yield return evt;
                }
            }
        }

        private sealed class ScriptedGroqChatClient : IGroqChatClient
        {
            public Func<string, List<ChatMessage>, string, GroqRequestOptions?, CancellationToken, Task<GroqCompletionResult>> Handler { get; set; }
                = (_, _, _, _, _) => Task.FromResult(new GroqCompletionResult("OK", GroqCompletionStatus.Complete, "stop", true, "openai/gpt-oss-20b", null));

            public Task<string> ChatAsync(string systemPrompt, List<ChatMessage> history, string userMessage, int? maxTokens = null, CancellationToken cancellationToken = default)
                => Task.FromResult("legacy");

            public Task<GroqCompletionResult> ChatDetailedAsync(string systemPrompt, List<ChatMessage> history, string userMessage, GroqRequestOptions? options = null, CancellationToken cancellationToken = default)
                => Handler(systemPrompt, history, userMessage, options, cancellationToken);
        }

        private sealed class StubHttpClientFactory : IHttpClientFactory
        {
            private readonly HttpMessageHandler _handler;
            public StubHttpClientFactory(HttpMessageHandler handler) => _handler = handler;
            public HttpClient CreateClient(string name) => new HttpClient(_handler, disposeHandler: false);
        }

        private sealed class StubHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _fn;
            public StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fn) => _fn = fn;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => _fn(request, cancellationToken);
        }

        private sealed class TestWebHostEnv : IWebHostEnvironment
        {
            public string WebRootPath { get; set; } = string.Empty;
            public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
            public string ApplicationName { get; set; } = "QuizApi.Tests";
            public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
            public string ContentRootPath { get; set; } = string.Empty;
            public string EnvironmentName { get; set; } = "Development";
        }

        private static (SqliteConnection Conn, QuizDbContext Db) CreateSqliteDb()
        {
            var conn = TestSqliteSchemaHelper.CreateFullConnection();
            var options = new DbContextOptionsBuilder<QuizDbContext>()
                .UseSqlite(conn)
                .Options;
            var db = new QuizDbContext(options);
            return (conn, db);
        }

        private static ChatbotController CreateController(
            QuizDbContext db,
            IGroqChatClient? chatClient = null,
            IGroqTutorClient? tutorClient = null,
            int userId = 1,
            string username = "student1",
            string role = "User",
            string? jti = "session-jti-1",
            MemoryStream? responseBody = null,
            IWebHostEnvironment? env = null,
            IConfiguration? config = null,
            IHttpClientFactory? httpClientFactory = null)
        {
            var controller = new ChatbotController(
                chatClient ?? new ScriptedGroqChatClient(),
                db,
                new FileParserService(),
                tutorClient: tutorClient,
                webHostEnvironment: env ?? new TestWebHostEnv(),
                configuration: config,
                httpClientFactory: httpClientFactory);

            var claims = new List<Claim>
            {
                new(ClaimTypes.NameIdentifier, userId.ToString()),
                new(ClaimTypes.Name, username),
                new(ClaimTypes.Role, role)
            };
            if (!string.IsNullOrWhiteSpace(jti))
            {
                claims.Add(new Claim(JwtRegisteredClaimNames.Jti, jti));
            }

            var httpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"))
            };
            if (responseBody != null)
            {
                httpContext.Response.Body = responseBody;
            }
            controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
            return controller;
        }

        private static async IAsyncEnumerable<GroqStreamEvent> YieldEventsAsync(
            IEnumerable<GroqStreamEvent> events,
            int delayPerEventMs = 0,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            foreach (var evt in events)
            {
                ct.ThrowIfCancellationRequested();
                if (delayPerEventMs > 0)
                    await Task.Delay(delayPerEventMs, ct);
                yield return evt;
            }
        }

        // ─────────────────────────────────────────────────────────────────────
        // 1. TutorStreamSanitizer Idempotent Flush
        // ─────────────────────────────────────────────────────────────────────
        [Fact]
        public void TutorStreamSanitizer_Flush_IsIdempotentAndEmitsHeldTextOnce()
        {
            var sanitizer = new ChatbotController.TutorStreamSanitizer();
            var p1 = sanitizer.Push("Đáp án nằm ở [NGU");
            Assert.Equal("Đáp án nằm ở ", p1);

            var flush1 = sanitizer.Flush();
            Assert.Equal("[NGU", flush1);

            var flush2 = sanitizer.Flush();
            Assert.Equal(string.Empty, flush2);
            Assert.Equal(string.Empty, sanitizer.Push("extra after flush"));
        }

        // ─────────────────────────────────────────────────────────────────────
        // 2. Boundary Stitcher (4 tình huống Bước 0 + bảo tồn văn bản hợp lệ)
        // ─────────────────────────────────────────────────────────────────────
        [Fact]
        public void BoundaryStitcher_HandlesAll4Task0ScenariosConservatively()
        {
            // 1. Mid-LaTeX overlap (= \frac{10!}{)
            var existingLatex = "Thay số:\n$$A_{10}^3 = \\frac{10!}{";
            var contLatex = "= \\frac{10!}{(10-3)!} = 720.$$";
            var resLatex = TutorContinuationHelper.StitchHead(existingLatex, contLatex);
            Assert.Equal(13, resLatex.TrimmedOverlapChars);
            Assert.Equal("$$A_{10}^3 = \\frac{10!}{(10-3)!} = 720.$$", existingLatex.Substring(existingLatex.IndexOf("$$")) + resLatex.EmitSegment);

            // 2. Mid-code block with duplicate ```csharp\n fence
            var existingCode = "```csharp\npublic int Search(int[] a, int t) {\n    if (a[m] ==";
            var contCode = "```csharp\n= t) return m;\n}\n```";
            var resCode = TutorContinuationHelper.StitchHead(existingCode, contCode);
            Assert.True(resCode.StrippedDuplicateFence);
            Assert.Equal(1, resCode.TrimmedOverlapChars);
            Assert.StartsWith(" t) return m;", resCode.EmitSegment);

            // 3. Mid-Markdown table row where continuation jumps to next row starting with '|'
            var existingTable = "| Cấu trúc | Ghi chú |\n| --- | --- |\n| `LinkedList` | Chèn đầu";
            var contTable = "| `HashSet` | O(1) |";
            var resTable = TutorContinuationHelper.StitchHead(existingTable, contTable);
            Assert.True(resTable.InsertedBoundarySeparator);
            Assert.Equal(" |\n| `HashSet` | O(1) |", resTable.EmitSegment);

            // 4. Mid-Vietnamese prose missing space
            var existingProse = "luồng hiện tại trả về ThreadPool mà không bị";
            var contProse = "chặn (block) trong lúc chờ I/O.";
            var resProse = TutorContinuationHelper.StitchHead(existingProse, contProse);
            Assert.True(resProse.InsertedBoundarySeparator);
            Assert.Equal(" chặn (block) trong lúc chờ I/O.", resProse.EmitSegment);

            // 5. Không tự ý sửa ký hiệu $ hay | hợp lệ trong văn bản bình thường
            var normalExisting = "Giá sản phẩm là $50 và dùng toán tử | trong bitwise.";
            var normalCont = " Ngoài ra có $100.";
            var resNormal = TutorContinuationHelper.StitchHead(normalExisting, normalCont);
            Assert.Equal(normalCont, resNormal.EmitSegment);
        }

        // ─────────────────────────────────────────────────────────────────────
        // 3. Buffer 240 ký tự ngăn overlap 150 ký tự lọt ra SSE delta
        // ─────────────────────────────────────────────────────────────────────
        [Fact]
        public async Task TutorContinueStream_240CharBuffer_Prevents150CharOverlapLeakingToSse()
        {
            var (conn, db) = CreateSqliteDb();
            using var _ = conn;
            await using var __ = db;

            var repeated150 = new string('A', 75) + new string('B', 75); // 150 chars
            var existingPartial = "Phần mở đầu giải thích: " + repeated150;
            var sessionMeta = $"{ChatbotController.TutorChatMetadata}:jti-buf";
            var initMeta = new TutorMessageMetadata
            {
                Status = TutorMessageMetadata.StatusIncomplete,
                Reason = TutorMessageMetadata.ReasonLength,
                Revision = 1
            };

            db.Users.Add(new User { UserId = 1, Username = "student1", PasswordHash = "h", FullName = "S1", Role = "User", IsActive = true, CreatedAt = DateTime.UtcNow });
            var msg = new ChatMessage
            {
                Username = "student1",
                UserMessage = "Giải thích tiếp",
                AiResponse = existingPartial,
                SentAt = DateTime.UtcNow,
                Metadata = initMeta.Serialize(sessionMeta)
            };
            db.ChatMessages.Add(msg);
            await db.SaveChangesAsync();

            var tutorClient = new ScriptedGroqTutorClient
            {
                StreamFactory = (_, _, ct) => YieldEventsAsync(new[]
                {
                    // Phát từng đoạn nhỏ 50 ký tự có 150 ký tự trùng đầu
                    GroqStreamEvent.Delta(repeated150.Substring(0, 50)),
                    GroqStreamEvent.Delta(repeated150.Substring(50, 50)),
                    GroqStreamEvent.Delta(repeated150.Substring(100, 50)),
                    GroqStreamEvent.Delta(" PHẦN_MỚI_1"),
                    GroqStreamEvent.Delta(" PHẦN_MỚI_2_KẾT_THÚC."),
                    GroqStreamEvent.Completed(new GroqCompletionResult(
                        repeated150 + " PHẦN_MỚI_1 PHẦN_MỚI_2_KẾT_THÚC.",
                        GroqCompletionStatus.Complete, "stop", true, "openai/gpt-oss-20b", null))
                }, ct: ct)
            };

            using var sseBody = new MemoryStream();
            var controller = CreateController(db, tutorClient: tutorClient, jti: "jti-buf", responseBody: sseBody);
            await controller.TutorContinueStream(new TutorContinueRequest { MessageId = msg.MessageId, ExpectedRevision = 1 });

            sseBody.Position = 0;
            var rawSse = new StreamReader(sseBody, Encoding.UTF8).ReadToEnd();
            var deltaLines = rawSse.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Where(l => l.Contains("\"type\":\"delta\""))
                .ToList();

            var emittedDeltas = string.Concat(deltaLines.Select(l =>
            {
                using var doc = JsonDocument.Parse(l.Substring("data: ".Length));
                return doc.RootElement.GetProperty("content").GetString();
            }));

            // 150 ký tự trùng tuyệt đối không lọt ra SSE delta!
            Assert.DoesNotContain("AAAA", emittedDeltas);
            Assert.Equal(" PHẦN_MỚI_1 PHẦN_MỚI_2_KẾT_THÚC.", emittedDeltas);
            Assert.Contains("\"type\":\"done\"", rawSse);

            var updated = await db.ChatMessages.AsNoTracking().SingleAsync(m => m.MessageId == msg.MessageId);
            Assert.Equal(existingPartial + " PHẦN_MỚI_1 PHẦN_MỚI_2_KẾT_THÚC.", updated.AiResponse);
            var finalMeta = TutorMessageMetadata.ParseOrLegacy(updated.Metadata, sessionMeta);
            Assert.True(finalMeta.IsComplete);
            Assert.Equal(3, finalMeta.Revision); // 1 -> 2 (claim) -> 3 (commit)
            Assert.Equal(1, finalMeta.SuccessContinueCount);
        }

        // ─────────────────────────────────────────────────────────────────────
        // 4. Audit Metadata: Legacy + Incomplete loại khỏi History + Cách ly Admin
        // ─────────────────────────────────────────────────────────────────────
        [Fact]
        public async Task TutorMetadata_ExcludesIncompleteFromNewHistory_IncludesInGetHistoryAndClear_IsolatesAdmin()
        {
            var (conn, db) = CreateSqliteDb();
            using var _ = conn;
            await using var __ = db;

            var sessionMeta = $"{ChatbotController.TutorChatMetadata}:jti-audit";
            db.Users.Add(new User { UserId = 1, Username = "admin1", PasswordHash = "h", FullName = "A1", Role = "Admin", IsActive = true, CreatedAt = DateTime.UtcNow });
            db.ChatMessages.AddRange(
                // Admin message
                new ChatMessage { Username = "admin1", UserMessage = "Tạo đề C#", AiResponse = "Draft C#", SentAt = DateTime.UtcNow.AddMinutes(-10), Metadata = "{\"intent\":\"create_exam\",\"questions\":[]}" },
                // Legacy complete tutor message
                new ChatMessage { Username = "admin1", UserMessage = "Legacy Q", AiResponse = "Legacy A", SentAt = DateTime.UtcNow.AddMinutes(-5), Metadata = sessionMeta },
                // New incomplete tutor message
                new ChatMessage
                {
                    Username = "admin1",
                    UserMessage = "Incomplete Q",
                    AiResponse = "Incomplete partial...",
                    SentAt = DateTime.UtcNow.AddMinutes(-2),
                    Metadata = new TutorMessageMetadata { Status = TutorMessageMetadata.StatusIncomplete, Reason = TutorMessageMetadata.ReasonLength, Revision = 1 }.Serialize(sessionMeta)
                });
            await db.SaveChangesAsync();

            // 1. GetTutorHistory trả cả Legacy và Incomplete (kèm status/canContinue)
            var ctrlHist = CreateController(db, username: "admin1", role: "Admin", jti: "jti-audit");
            var histOk = Assert.IsType<OkObjectResult>(await ctrlHist.GetTutorHistory());
            using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(histOk.Value)))
            {
                var msgs = doc.RootElement.GetProperty("messages");
                Assert.Equal(4, msgs.GetArrayLength());
                Assert.Equal("complete", msgs[1].GetProperty("status").GetString());
                Assert.Equal("incomplete", msgs[3].GetProperty("status").GetString());
                Assert.True(msgs[3].GetProperty("canContinue").GetBoolean());
            }

            // 2. Câu hỏi mới chỉ nạp lượt Complete vào history gửi lên LLM (bỏ qua Incomplete Q)
            var scriptedTutor = new ScriptedGroqTutorClient
            {
                StreamFactory = (_, _, ct) => YieldEventsAsync(new[]
                {
                    GroqStreamEvent.Delta("Xong!"),
                    GroqStreamEvent.Completed(new GroqCompletionResult("Xong!", GroqCompletionStatus.Complete, "stop", true, "openai/gpt-oss-20b", null))
                }, ct: ct)
            };
            using var body = new MemoryStream();
            var ctrlNew = CreateController(db, tutorClient: scriptedTutor, username: "admin1", role: "Admin", jti: "jti-audit", responseBody: body);
            await ctrlNew.TutorStream(new ChatRequest { Message = "Câu hỏi mới" });

            var sentHistory = scriptedTutor.Calls.Single().History;
            Assert.Single(sentHistory);
            Assert.Equal("Legacy Q", sentHistory[0].UserMessage);

            // 3. DraftLockAndLinkService bỏ qua mọi bản ghi tutor_chat_v6...|{json}
            var allMsgs = await db.ChatMessages.AsNoTracking().ToListAsync();
            Assert.Equal(1, allMsgs.Count(m => DraftLockAndLinkService.TryParseDraftMessage(m) != null));

            // 4. ClearHistory("tutor") xóa sạch cả legacy lẫn |{json}, giữ nguyên bản ghi Admin
            var clearRes = await ctrlHist.ClearHistory("tutor");
            Assert.IsType<OkObjectResult>(clearRes);
            var remaining = await db.ChatMessages.AsNoTracking().ToListAsync();
            Assert.Single(remaining);
            Assert.Equal("Tạo đề C#", remaining[0].UserMessage);
        }

        // ─────────────────────────────────────────────────────────────────────
        // 5. Chống Continue đồng thời, ExpectedRevision, Complete rỗng (errCont), TTL Superseded
        // ─────────────────────────────────────────────────────────────────────
        [Fact]
        public async Task TutorContinueStream_ConcurrentRequests_BlocksSecondWith409()
        {
            var (conn, db1) = CreateSqliteDb();
            using var _ = conn;
            await using var __ = db1;
            await using var db2 = new QuizDbContext(new DbContextOptionsBuilder<QuizDbContext>().UseSqlite(conn).Options);

            var sessionMeta = $"{ChatbotController.TutorChatMetadata}:jti-conc";
            db1.Users.Add(new User { UserId = 1, Username = "student1", PasswordHash = "h", FullName = "S1", Role = "User", IsActive = true, CreatedAt = DateTime.UtcNow });
            var msg = new ChatMessage
            {
                Username = "student1",
                UserMessage = "Hỏi khó",
                AiResponse = "Đoạn 1...",
                SentAt = DateTime.UtcNow,
                Metadata = new TutorMessageMetadata { Status = TutorMessageMetadata.StatusIncomplete, Reason = TutorMessageMetadata.ReasonLength, Revision = 1 }.Serialize(sessionMeta)
            };
            db1.ChatMessages.Add(msg);
            await db1.SaveChangesAsync();

            var tcsEnteredStream = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var tcsReleaseStream = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var slowTutor = new ScriptedGroqTutorClient
            {
                StreamFactory = (_, _, ct) => SlowStream(ct)
            };

            async IAsyncEnumerable<GroqStreamEvent> SlowStream([EnumeratorCancellation] CancellationToken ct)
            {
                tcsEnteredStream.TrySetResult();
                await tcsReleaseStream.Task.WaitAsync(ct);
                yield return GroqStreamEvent.Delta(" đoạn 2.");
                yield return GroqStreamEvent.Completed(new GroqCompletionResult(" đoạn 2.", GroqCompletionStatus.Complete, "stop", true, "openai/gpt-oss-20b", null));
            }

            using var body1 = new MemoryStream();
            using var body2 = new MemoryStream();
            var ctrl1 = CreateController(db1, tutorClient: slowTutor, jti: "jti-conc", responseBody: body1);
            var ctrl2 = CreateController(db2, tutorClient: slowTutor, jti: "jti-conc", responseBody: body2);

            var task1 = ctrl1.TutorContinueStream(new TutorContinueRequest { MessageId = msg.MessageId, ExpectedRevision = 1 });
            await tcsEnteredStream.Task;

            // Request 2 đến khi request 1 đã claim xong và đang stream Groq -> phải nhận ngay 409 CONTINUE_IN_PROGRESS / REVISION_CONFLICT
            await ctrl2.TutorContinueStream(new TutorContinueRequest { MessageId = msg.MessageId });
            Assert.Equal(StatusCodes.Status409Conflict, ctrl2.Response.StatusCode);
            body2.Position = 0;
            var err2 = new StreamReader(body2, Encoding.UTF8).ReadToEnd();
            Assert.Contains("CONTINUE_IN_PROGRESS", err2);

            tcsReleaseStream.SetResult();
            await task1;
            Assert.Equal(StatusCodes.Status200OK, ctrl1.Response.StatusCode);
            Assert.Single(slowTutor.Calls);
        }

        [Fact]
        public async Task TutorContinueStream_CompleteWithEmptyContent_IncrementsErrContAndBlocksAfter3()
        {
            var (conn, db) = CreateSqliteDb();
            using var _ = conn;
            await using var __ = db;

            var sessionMeta = $"{ChatbotController.TutorChatMetadata}:jti-empty";
            db.Users.Add(new User { UserId = 1, Username = "student1", PasswordHash = "h", FullName = "S1", Role = "User", IsActive = true, CreatedAt = DateTime.UtcNow });
            var msg = new ChatMessage
            {
                Username = "student1",
                UserMessage = "Hỏi tiếp",
                AiResponse = "Đang dở",
                SentAt = DateTime.UtcNow,
                Metadata = new TutorMessageMetadata { Status = TutorMessageMetadata.StatusIncomplete, Reason = TutorMessageMetadata.ReasonLength, Revision = 1 }.Serialize(sessionMeta)
            };
            db.ChatMessages.Add(msg);
            await db.SaveChangesAsync();

            var emptyCompleteTutor = new ScriptedGroqTutorClient
            {
                StreamFactory = (_, _, ct) => YieldEventsAsync(new[]
                {
                    GroqStreamEvent.Completed(new GroqCompletionResult(string.Empty, GroqCompletionStatus.Complete, "stop", true, "openai/gpt-oss-20b", null))
                }, ct: ct)
            };

            for (int attempt = 1; attempt <= 3; attempt++)
            {
                using var sse = new MemoryStream();
                var ctrl = CreateController(db, tutorClient: emptyCompleteTutor, jti: "jti-empty", responseBody: sse);
                await ctrl.TutorContinueStream(new TutorContinueRequest { MessageId = msg.MessageId });

                sse.Position = 0;
                var txt = new StreamReader(sse, Encoding.UTF8).ReadToEnd();
                Assert.Contains("EMPTY_CONTINUATION", txt);

                var row = await db.ChatMessages.AsNoTracking().SingleAsync(m => m.MessageId == msg.MessageId);
                var meta = TutorMessageMetadata.ParseOrLegacy(row.Metadata, sessionMeta);
                Assert.True(meta.IsIncomplete);
                Assert.Equal(0, meta.SuccessContinueCount);
                Assert.Equal(attempt, meta.FailedContinueCount);
            }

            // Lần thứ 4 phải bị chặn bằng 409 CONTINUE_FAILURE_LIMIT_REACHED
            using var blockedBody = new MemoryStream();
            var ctrl4 = CreateController(db, tutorClient: emptyCompleteTutor, jti: "jti-empty", responseBody: blockedBody);
            await ctrl4.TutorContinueStream(new TutorContinueRequest { MessageId = msg.MessageId });
            Assert.Equal(StatusCodes.Status409Conflict, ctrl4.Response.StatusCode);
            blockedBody.Position = 0;
            Assert.Contains("CONTINUE_FAILURE_LIMIT_REACHED", new StreamReader(blockedBody, Encoding.UTF8).ReadToEnd());
        }

        [Fact]
        public async Task TutorContinueStream_SupersededAfterTtl_OldRequestEmitsSupersededAndDoesNotOverwriteDb()
        {
            var (conn, db1) = CreateSqliteDb();
            using var _ = conn;
            await using var __ = db1;
            await using var db2 = new QuizDbContext(new DbContextOptionsBuilder<QuizDbContext>().UseSqlite(conn).Options);

            var sessionMeta = $"{ChatbotController.TutorChatMetadata}:jti-ttl";
            db1.Users.Add(new User { UserId = 1, Username = "student1", PasswordHash = "h", FullName = "S1", Role = "User", IsActive = true, CreatedAt = DateTime.UtcNow });
            var msg = new ChatMessage
            {
                Username = "student1",
                UserMessage = "Hỏi",
                AiResponse = "Phần 1",
                SentAt = DateTime.UtcNow,
                Metadata = new TutorMessageMetadata { Status = TutorMessageMetadata.StatusIncomplete, Reason = TutorMessageMetadata.ReasonLength, Revision = 1 }.Serialize(sessionMeta)
            };
            db1.ChatMessages.Add(msg);
            await db1.SaveChangesAsync();

            var oldEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseOld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var oldTutor = new ScriptedGroqTutorClient
            {
                StreamFactory = (_, _, ct) => OldStream(ct)
            };

            async IAsyncEnumerable<GroqStreamEvent> OldStream([EnumeratorCancellation] CancellationToken ct)
            {
                oldEntered.TrySetResult();
                await releaseOld.Task.WaitAsync(ct);
                yield return GroqStreamEvent.Delta(" OLD_STALE_TEXT");
                yield return GroqStreamEvent.Completed(new GroqCompletionResult(" OLD_STALE_TEXT", GroqCompletionStatus.Complete, "stop", true, "openai/gpt-oss-20b", null));
            }

            using var bodyOld = new MemoryStream();
            var ctrlOld = CreateController(db1, tutorClient: oldTutor, jti: "jti-ttl", responseBody: bodyOld);
            var oldTask = ctrlOld.TutorContinueStream(new TutorContinueRequest { MessageId = msg.MessageId });
            await oldEntered.Task;

            // Giả lập claim cũ đã quá TTL 150s -> request mới thu hồi claim và hoàn thành trước
            var rowToAge = await db2.ChatMessages.SingleAsync(m => m.MessageId == msg.MessageId);
            var agedMeta = TutorMessageMetadata.ParseOrLegacy(rowToAge.Metadata, sessionMeta);
            agedMeta.ContinueStartedAtUtc = DateTimeOffset.UtcNow.AddSeconds(-200);
            rowToAge.Metadata = agedMeta.Serialize(sessionMeta);
            await db2.SaveChangesAsync();

            var newTutor = new ScriptedGroqTutorClient
            {
                StreamFactory = (_, _, ct) => YieldEventsAsync(new[]
                {
                    GroqStreamEvent.Delta(" NEW_AUTHORITATIVE_TEXT"),
                    GroqStreamEvent.Completed(new GroqCompletionResult(" NEW_AUTHORITATIVE_TEXT", GroqCompletionStatus.Complete, "stop", true, "openai/gpt-oss-20b", null))
                }, ct: ct)
            };
            using var bodyNew = new MemoryStream();
            var ctrlNew = CreateController(db2, tutorClient: newTutor, jti: "jti-ttl", responseBody: bodyNew);
            await ctrlNew.TutorContinueStream(new TutorContinueRequest { MessageId = msg.MessageId });

            // Bây giờ request cũ kết thúc -> phát hiện lệch nonce, KHÔNG ghi đè DB và phát STREAM_SUPERSEDED
            releaseOld.SetResult();
            await oldTask;

            bodyOld.Position = 0;
            var oldSse = new StreamReader(bodyOld, Encoding.UTF8).ReadToEnd();
            Assert.Contains("STREAM_SUPERSEDED", oldSse);
            Assert.DoesNotContain("\"type\":\"done\"", oldSse);

            var finalRow = await db2.ChatMessages.AsNoTracking().SingleAsync(m => m.MessageId == msg.MessageId);
            Assert.Equal("Phần 1 NEW_AUTHORITATIVE_TEXT", finalRow.AiResponse);
        }

        // ─────────────────────────────────────────────────────────────────────
        // 6. Client ngắt kết nối (RequestAborted) vẫn lưu DB thành công bằng persistCts độc lập
        // ─────────────────────────────────────────────────────────────────────
        [Fact]
        public async Task TutorStream_WhenClientAbortsMidStream_PersistsIncompleteWithIndependentToken()
        {
            var (conn, db) = CreateSqliteDb();
            using var _ = conn;
            await using var __ = db;

            var sessionMeta = $"{ChatbotController.TutorChatMetadata}:jti-abort";
            db.Users.Add(new User { UserId = 1, Username = "student1", PasswordHash = "h", FullName = "S1", Role = "User", IsActive = true, CreatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();

            using var clientCts = new CancellationTokenSource();
            var abortingTutor = new ScriptedGroqTutorClient
            {
                StreamFactory = (_, _, ct) => StreamThenAbort(ct)
            };

            async IAsyncEnumerable<GroqStreamEvent> StreamThenAbort([EnumeratorCancellation] CancellationToken ct)
            {
                yield return GroqStreamEvent.Delta("Phần đã stream trước khi dừng");
                clientCts.Cancel();
                await Task.Yield();
                ct.ThrowIfCancellationRequested();
            }

            using var body = new MemoryStream();
            var ctrl = CreateController(db, tutorClient: abortingTutor, jti: "jti-abort", responseBody: body);
            await ctrl.TutorStream(new ChatRequest { Message = "Hỏi dài" }, clientCts.Token);

            // Dù clientCt đã bị hủy, DB vẫn phải lưu thành công phần đã stream với reason = "client_aborted"
            var saved = await db.ChatMessages.AsNoTracking().SingleAsync();
            Assert.Equal("Phần đã stream trước khi dừng", saved.AiResponse);
            var meta = TutorMessageMetadata.ParseOrLegacy(saved.Metadata, sessionMeta);
            Assert.True(meta.IsIncomplete);
            Assert.Equal(TutorMessageMetadata.ReasonClientAborted, meta.Reason);

            // Không được cố ghi SSE error sau khi client đã ngắt kết nối
            body.Position = 0;
            var rawSse = new StreamReader(body, Encoding.UTF8).ReadToEnd();
            Assert.DoesNotContain("\"type\":\"error\"", rawSse);
        }

        // ─────────────────────────────────────────────────────────────────────
        // 7. Bảo mật imgSrc: Fail-closed CloudName, Pre-Uri traversal, Redirect, Magic Bytes, Symlink/Junction
        // ─────────────────────────────────────────────────────────────────────
        [Fact]
        public async Task ResolveSafeImageDataUrlAsync_EnforcesCloudinaryFailClosed_RawTraversal_AndLocalReparsePoint()
        {
            var prevCloud = Environment.GetEnvironmentVariable("CLOUDINARY_CLOUD_NAME");
            var tempRoot = Path.Combine(Path.GetTempPath(), $"quiz_img_sec_{Guid.NewGuid():N}");
            var outsideDir = Path.Combine(Path.GetTempPath(), $"quiz_img_out_{Guid.NewGuid():N}");
            var uploadDir = Path.Combine(tempRoot, "uploads", "question-images");
            Directory.CreateDirectory(uploadDir);
            Directory.CreateDirectory(outsideDir);

            byte[] validPng = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00 };
            byte[] fakeText = Encoding.UTF8.GetBytes("not an image at all");

            await File.WriteAllBytesAsync(Path.Combine(uploadDir, "ok.png"), validPng);
            await File.WriteAllBytesAsync(Path.Combine(uploadDir, "bad_magic.png"), fakeText);
            await File.WriteAllBytesAsync(Path.Combine(outsideDir, "secret.png"), validPng);

            try
            {
                Environment.SetEnvironmentVariable("CLOUDINARY_CLOUD_NAME", null);
                var (conn, db) = CreateSqliteDb();
                using var _ = conn;
                await using var __ = db;

                var env = new TestWebHostEnv { WebRootPath = tempRoot };

                // 1. Fail-closed khi thiếu Cloudinary:CloudName
                Assert.False(ChatbotController.ValidateCloudinaryImageUrl(
                    "https://res.cloudinary.com/anycloud/image/upload/v1/q.png", configuredCloudName: null));

                // 2. Chặn pre-Uri traversal, double-encoding, SSRF, sai CloudName
                Assert.True(ChatbotController.ValidateCloudinaryImageUrl(
                    "https://res.cloudinary.com/mycloud/image/upload/v1/question-images/q1.png", "mycloud"));
                Assert.False(ChatbotController.ValidateCloudinaryImageUrl(
                    "https://res.cloudinary.com/othercloud/image/upload/v1/q1.png", "mycloud"));
                Assert.False(ChatbotController.ValidateCloudinaryImageUrl(
                    "https://res.cloudinary.com/mycloud/image/upload/../secret/q1.png", "mycloud"));
                Assert.False(ChatbotController.ValidateCloudinaryImageUrl(
                    "https://res.cloudinary.com/mycloud/image/upload/%2e%2e/q1.png", "mycloud"));
                Assert.False(ChatbotController.ValidateCloudinaryImageUrl(
                    "https://res.cloudinary.com/mycloud/image/upload/%252e%252e/q1.png", "mycloud"));
                Assert.False(ChatbotController.ValidateCloudinaryImageUrl(
                    "http://169.254.169.254/latest/meta-data/", "mycloud"));
                Assert.False(ChatbotController.ValidateCloudinaryImageUrl(
                    "https://res.cloudinary.com/mycloud/image/upload/q1.png\\evil", "mycloud"));

                // 3. Tải Cloudinary với CloudName hợp lệ + kiểm tra HTTP 302 redirect bị từ chối
                var cfg = new ConfigurationBuilder()
                    .AddInMemoryCollection(new Dictionary<string, string?> { ["Cloudinary:CloudName"] = "mycloud" })
                    .Build();

                var okHandler = new StubHandler((_, _) =>
                {
                    var resp = new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(validPng)
                    };
                    resp.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
                    return Task.FromResult(resp);
                });
                var ctrlCloudOk = CreateController(db, env: env, config: cfg, httpClientFactory: new StubHttpClientFactory(okHandler));
                var cloudDataUrl = await ctrlCloudOk.ResolveSafeImageDataUrlAsync(
                    "https://res.cloudinary.com/mycloud/image/upload/v1/question-images/q1.png", CancellationToken.None);
                Assert.NotNull(cloudDataUrl);
                Assert.StartsWith("data:image/png;base64,", cloudDataUrl);

                // Redirect 302 phải bị từ chối
                var redirectHandler = new StubHandler((_, _) =>
                {
                    var resp = new HttpResponseMessage(HttpStatusCode.Found);
                    resp.Headers.Location = new Uri("http://127.0.0.1/internal");
                    return Task.FromResult(resp);
                });
                var ctrlRedirect = CreateController(db, env: env, config: cfg, httpClientFactory: new StubHttpClientFactory(redirectHandler));
                Assert.Null(await ctrlRedirect.ResolveSafeImageDataUrlAsync(
                    "https://res.cloudinary.com/mycloud/image/upload/v1/question-images/q1.png", CancellationToken.None));

                // 4. Local file hợp lệ vs sai magic bytes
                var localOk = await ctrlCloudOk.ResolveSafeImageDataUrlAsync("/uploads/question-images/ok.png", CancellationToken.None);
                Assert.StartsWith("data:image/png;base64,", localOk);
                Assert.Null(await ctrlCloudOk.ResolveSafeImageDataUrlAsync("/uploads/question-images/bad_magic.png", CancellationToken.None));

                // 5. NTFS Junction / Symbolic link trỏ ra ngoài uploads/question-images phải bị chặn
                if (OperatingSystem.IsWindows())
                {
                    var junctionPath = Path.Combine(uploadDir, "linked_out");
                    using var proc = Process.Start(new ProcessStartInfo
                    {
                        FileName = "cmd.exe",
                        Arguments = $"/c mklink /J \"{junctionPath}\" \"{outsideDir}\"",
                        CreateNoWindow = true,
                        UseShellExecute = false
                    });
                    proc?.WaitForExit(5000);

                    if (Directory.Exists(junctionPath))
                    {
                        var junctionRes = await ctrlCloudOk.ResolveSafeImageDataUrlAsync(
                            "/uploads/question-images/linked_out/secret.png", CancellationToken.None);
                        Assert.Null(junctionRes);
                    }
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable("CLOUDINARY_CLOUD_NAME", prevCloud);
                try
                {
                    var junctionPath = Path.Combine(uploadDir, "linked_out");
                    if (Directory.Exists(junctionPath)) Directory.Delete(junctionPath);
                }
                catch { }
                try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
                try { if (Directory.Exists(outsideDir)) Directory.Delete(outsideDir, recursive: true); } catch { }
            }
        }

        // ─────────────────────────────────────────────────────────────────────
        // 8. File Extract bị cắt (finish_reason = "length") không được coi là hoàn chỉnh
        // ─────────────────────────────────────────────────────────────────────
        [Fact]
        public async Task Ask_FileImport_WhenTruncatedJsonRepaired_StillMarksIsTruncatedAndWarning()
        {
            var (conn, db) = CreateSqliteDb();
            using var _ = conn;
            await using var __ = db;

            var truncatedJson = "{\"title\":\"Đề C#\",\"category\":\"C#\",\"level\":\"Trung cấp\",\"questions\":[{\"text\":\"C# là gì?\",\"type\":\"Multiple Choice\",\"level\":\"Trung cấp\",\"options\":[\"A\",\"B\",\"C\",\"D\"],\"answer\":\"A\"}";
            var chatClient = new ScriptedGroqChatClient
            {
                Handler = (_, _, _, _, _) => Task.FromResult(new GroqCompletionResult(
                    truncatedJson,
                    GroqCompletionStatus.Truncated,
                    "length",
                    true,
                    "openai/gpt-oss-20b",
                    null))
            };

            var ctrl = CreateController(db, chatClient: chatClient, username: "admin1", role: "Admin");
            var res = await ctrl.Ask(new ChatRequest
            {
                Message = "Tạo đề từ tệp",
                FileName = "test.txt",
                FileContent = "Câu 1: C# là gì? A. A B. B C. C D. D"
            });

            var ok = Assert.IsType<OkObjectResult>(res);
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value));
            Assert.True(doc.RootElement.GetProperty("isTruncated").GetBoolean());
            Assert.Equal("length", doc.RootElement.GetProperty("finishReason").GetString());
            Assert.Contains("chạm giới hạn độ dài", doc.RootElement.GetProperty("warning").GetString() ?? string.Empty);
        }
    }
}
