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
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using QuizApi.Controllers;
using QuizApi.Models;
using QuizApi.Services;
using QuizApi.Services.ExamAssistant;
using Xunit;

namespace QuizApi.Tests
{
    public class AiReviewFindingsRegressionTests
    {
        private sealed class FakeHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, string, int, CancellationToken, Task<HttpResponseMessage>> _fn;
            private int _count;
            public int CallCount => Volatile.Read(ref _count);

            public FakeHandler(Func<HttpRequestMessage, string, int, CancellationToken, Task<HttpResponseMessage>> fn)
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

        private sealed class FailingBodyStream : Stream
        {
            private readonly byte[]? _firstChunk;
            private bool _sentFirst;

            public FailingBodyStream(string? firstChunk = null)
            {
                _firstChunk = firstChunk != null ? Encoding.UTF8.GetBytes(firstChunk) : null;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override int Read(byte[] buffer, int offset, int count) => throw new IOException("Stream read failed");
            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (_firstChunk != null && !_sentFirst)
                {
                    _sentFirst = true;
                    _firstChunk.CopyTo(buffer.Span);
                    return ValueTask.FromResult(_firstChunk.Length);
                }
                throw new IOException("Stream read failed after headers");
            }
        }

        private sealed class FakePagesParser : FileParserService
        {
            private readonly List<string> _pages;
            public FakePagesParser(List<string> pages) => _pages = pages;
            public override Task<ParsedDocument> ExtractFromPdfAsync(Stream stream, int? maxPages = null) =>
                Task.FromResult(new ParsedDocument { PageImages = _pages });
        }

        // Critical #1: Program.cs must NOT overwrite AddHttpClient<T> 300s timeout with bare AddScoped<T>()
        [Fact]
        public void Critical1_ProgramDiRegistration_Keeps300sHttpClientTimeoutWithoutBareScopedOverwrite()
        {
            var programPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "Program.cs"));
            var programCs = File.ReadAllText(programPath);

            Assert.DoesNotContain("AddScoped<QuizApi.Services.GroqService>();", programCs);
            Assert.DoesNotContain("AddScoped<QuizApi.Services.GeminiFallbackService>();", programCs);
            Assert.Contains("FromMinutes(5)", programCs);
        }

        // Critical #2: Pre-canceled caller entering ExecuteSingleFlightAsync must refund reservation immediately (never leak)
        [Fact]
        public async Task Critical2_SingleFlight_PreCanceledCallerRefundsReservationWithoutLeak()
        {
            var options = new AiResilienceOptions { UserDailyLimit = 5 };
            var quota = new UserAiDailyQuotaService(options);
            using var cache = new WrongQuestionAiCacheService(options, quota);

            var reserve = quota.TryReserve(77, "User");
            Assert.True(reserve.Allowed);
            Assert.NotNull(reserve.Handle);

            using var cts = new CancellationTokenSource();
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                cache.ExecuteSingleFlightAsync(
                    "k-precanceled",
                    reserve.Handle,
                    TimeSpan.FromSeconds(30),
                    (_, _) => throw new InvalidOperationException("Should not execute"),
                    cts.Token));

            var snap = quota.GetDaySnapshotForTesting(77, reserve.Handle!.DayKey);
            Assert.Equal(0, snap.UsedCount);
            Assert.Equal(0, snap.ActiveReservedCount);
        }

        // Critical #3: Non-OTPM 429 (RPM=30 or TPD=500000) on Qwen Vision must NOT corrupt KnownOtpmLimit or ExternalOffset
        [Fact]
        public async Task Critical3_GroqQwenVision_NonOtpm429RpmOrTpd_DoesNotOverwriteKnownOtpmLimit()
        {
            var cfg = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["GroqSettings:ApiKey"] = "test-key",
                    ["GroqSettings:VisionModel"] = "qwen/qwen3.8-27b"
                })
                .Build();
            var options = new AiResilienceOptions { GroqVisionOtpmLimit = 1000 };

            // Case A: RPM 429 with Limit 30, Used 30 -> KnownOtpmLimit MUST remain 1000 (not 30!)
            var trackerRpm = new GroqQuotaTracker(options);
            var hRpm = new FakeHandler((_, _, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent(
                    "{\"error\":{\"message\":\"Rate limit reached on requests per minute (RPM): Limit 30, Used 30.\"}}",
                    Encoding.UTF8, "application/json")
            }));
            var groqRpm = new GroqService(new HttpClient(hRpm), cfg, trackerRpm, options);
            await Assert.ThrowsAsync<GroqApiException>(() =>
                groqRpm.ChatWithVisionDetailedAsync("extract", new List<string> { Convert.ToBase64String(new byte[] { 1, 2 }) }));
            var snapRpm = trackerRpm.GetSnapshotForTesting("qwen/qwen3.8-27b");
            Assert.Equal(1000, snapRpm.KnownLimit);
            Assert.Equal(0, snapRpm.ExternalOffset);

            // Case B: TPD 429 with Limit 500000, Used 500000 -> KnownOtpmLimit MUST remain 1000 (not 500000!)
            var trackerTpd = new GroqQuotaTracker(options);
            var hTpd = new FakeHandler((_, _, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent(
                    "{\"error\":{\"message\":\"Rate limit reached on tokens per day (TPD): Limit 500000, Used 500000.\"}}",
                    Encoding.UTF8, "application/json")
            }));
            var groqTpd = new GroqService(new HttpClient(hTpd), cfg, trackerTpd, options);
            await Assert.ThrowsAsync<GroqApiException>(() =>
                groqTpd.ChatWithVisionDetailedAsync("extract", new List<string> { Convert.ToBase64String(new byte[] { 1, 2 }) }));
            var snapTpd = trackerTpd.GetSnapshotForTesting("qwen/qwen3.8-27b");
            Assert.Equal(1000, snapTpd.KnownLimit);
            Assert.Equal(0, snapTpd.ExternalOffset);
        }

        // Important #1: Stream produces buffered delta while HasEmittedDeltaToClient == false, then dies -> emits ResetBuffer and falls back cleanly to Gemini
        [Fact]
        public async Task Important1_ResilientStream_BufferedPreEmitFailure_EmitsResetBufferAndFallsBackToGemini()
        {
            var options = new AiResilienceOptions
            {
                GroqTextModel = "openai/gpt-oss-20b",
                GroqTextFallbackModels = Array.Empty<string>(),
                GeminiApiKey = "test-gemini-key",
                GeminiTextModel = "gemini-3.5-flash-lite",
                MaxRetryPerProviderAttempt = 0
            };
            var cfg = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["GroqSettings:ApiKey"] = "test-groq-key" })
                .Build();

            var groqHandler = new FakeHandler((_, _, _, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new FailingBodyStream("data: {\"choices\":[{\"delta\":{\"content\":\"Buffered Groq prefix\"}}]}\n\n"))
                }));
            var geminiHandler = new FakeHandler((_, _, _, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"Clean Gemini stream answer\"}]},\"finishReason\":\"STOP\"}]}\n\n",
                        Encoding.UTF8, "text/event-stream")
                }));

            var client = new ResilientAiClient(
                new GroqService(new HttpClient(groqHandler), cfg, new GroqQuotaTracker(options), options),
                new GeminiFallbackService(new HttpClient(geminiHandler), options, new GeminiBulkhead(options)),
                new ProviderHealthTracker(options),
                options,
                retryDelayProvider: _ => TimeSpan.Zero);

            // Simulate buffered stream where caller has NOT emitted to client yet (HasEmittedDeltaToClient == false)
            var ctx = new AiExecutionContext("c-imp1", "l-imp1", "r-imp1", "TutorContinueStream", DateTimeOffset.UtcNow.AddMinutes(2));
            var buffer = new StringBuilder();
            bool sawResetBuffer = false;
            GroqCompletionResult? finalCompletion = null;

            using (AiExecutionScope.Begin(ctx))
            {
                await foreach (var evt in client.StreamChatEventsAsync("sys", new List<ChatMessage>(), "hi"))
                {
                    if (evt.Type == GroqStreamEventType.ResetBuffer)
                    {
                        sawResetBuffer = true;
                        buffer.Clear();
                    }
                    else if (evt.Type == GroqStreamEventType.Delta)
                    {
                        // Still buffering, NOT yet emitted to client!
                        buffer.Append(evt.DeltaContent);
                    }
                    else if (evt.Type == GroqStreamEventType.Completed)
                    {
                        finalCompletion = evt.Completion;
                    }
                }
            }

            Assert.True(sawResetBuffer);
            Assert.Equal("Clean Gemini stream answer", buffer.ToString());
            Assert.DoesNotContain("Buffered Groq", buffer.ToString());
            Assert.Equal(GroqCompletionStatus.Complete, finalCompletion!.Status);
            Assert.True(ctx.ProviderOutputObserved);
            Assert.Equal(1, geminiHandler.CallCount);
        }

        // Important #2: Groq stream fails on body read after 200 OK headers before any delta -> sets PostDispatchTimeoutOrDrop = true
        [Fact]
        public async Task Important2_GroqStream_BodyIoFailureAfter200Headers_MarksPostDispatchTimeoutOrDrop()
        {
            var cfg = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["GroqSettings:ApiKey"] = "test-groq-key" })
                .Build();
            var handler = new FakeHandler((_, _, _, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new FailingBodyStream(firstChunk: null))
                }));
            var groq = new GroqService(new HttpClient(handler), cfg);
            var ctx = new AiExecutionContext("c-imp2", "l-imp2", "r-imp2", "TutorStream", DateTimeOffset.UtcNow.AddMinutes(2));

            using (AiExecutionScope.Begin(ctx))
            {
                await Assert.ThrowsAsync<GroqApiException>(async () =>
                {
                    await foreach (var _ in groq.StreamChatEventsAsync("sys", new List<ChatMessage>(), "hi")) { }
                });
            }

            Assert.True(ctx.PostDispatchTimeoutOrDrop);
            Assert.False(ctx.ProviderOutputObserved);
            Assert.Equal(AiExecutionMilestone.ProviderRequestDispatched, ctx.FinalMilestone);
        }

        // Important #3: ExamsController enforces MaxChunkBytes before calling AI and never double-retries ResilientAiClient
        [Fact]
        public async Task Important3_ExamsController_RejectsOversizedVisionChunkBeforeCallingAi()
        {
            await using var conn = SqliteQuizTestFixture.CreateInitializedConnection();
            await using var db = SqliteQuizTestFixture.CreateDbContext(conn);

            var options = new AiResilienceOptions
            {
                MaxChunkBytes = 100,
                MaxTotalVisionBytes = 200,
                AdminDailyLimit = 5
            };
            var quota = new UserAiDailyQuotaService(options);
            var dummyCloudinary = new CloudinaryService(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Cloudinary:CloudName"] = "c",
                    ["Cloudinary:ApiKey"] = "k",
                    ["Cloudinary:ApiSecret"] = "s"
                }).Build());

            var oversizedPage = Convert.ToBase64String(new byte[256]);
            var parser = new FakePagesParser(new List<string> { oversizedPage });

            int visionCalls = 0;
            var visionClient = new StubVisionClient(() =>
            {
                Interlocked.Increment(ref visionCalls);
                return Task.FromResult("[]");
            });

            var controller = new ExamsController(db, parser, visionClient, dummyCloudinary, quota, null, options);
            var httpCtx = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                {
                    new Claim(ClaimTypes.NameIdentifier, "55"),
                    new Claim(ClaimTypes.Role, "Admin")
                }, "TestAuth"))
            };
            controller.ControllerContext = new ControllerContext { HttpContext = httpCtx };

            using var ms = new MemoryStream(new byte[] { 1, 2, 3 });
            var res = await controller.ParseDocumentWithVision(new FormFile(ms, 0, ms.Length, "file", "oversized.pdf"));

            Assert.IsType<BadRequestObjectResult>(res);
            Assert.Equal(0, visionCalls);
            Assert.Equal(0, quota.GetDaySnapshotForTesting(55, AppTimeHelper.NowVietnam().ToString("yyyy-MM-dd")).UsedCount);
        }

        // Important #4: ExamIntentRouter.RouteAsync propagates OperationCanceledException instead of swallowing it
        [Fact]
        public async Task Important4_ExamIntentRouter_PropagatesOperationCanceledException()
        {
            using var cts = new CancellationTokenSource();
            var fakeChat = new FakeGroqChatClient
            {
                OnBeforeReturnAsync = (_, _) =>
                {
                    cts.Cancel();
                    throw new OperationCanceledException(cts.Token);
                }
            };
            var router = new ExamIntentRouter(fakeChat);
            var inventory = new BankInventoryDto
            {
                Categories = new List<CategoryInventoryDto>
                {
                    new() { Category = "C#", Total = 20 }
                }
            };

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                router.RouteAsync(
                    "Nhờ bạn cân nhắc giúp tôi nên xây dựng đề C# theo hướng nào cho sinh viên năm 2",
                    inventory,
                    openDraft: null,
                    hasOpenDraftContext: false,
                    compactHistory: new List<ChatMessage>(),
                    cancellationToken: cts.Token));
        }

        // Important #6a: Early break out of StreamChatEventsAsync releases HalfOpen probe permit immediately
        [Fact]
        public async Task Important6_ResilientStream_EarlyBreakReleasesHalfOpenProbe_And5xxDoesNotShortenRestrictedCooldown()
        {
            var now = new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);
            var options = new AiResilienceOptions
            {
                GroqTextModel = "openai/gpt-oss-20b",
                GroqTextFallbackModels = Array.Empty<string>(),
                GeminiApiKey = "",
                ProviderCbFailureThreshold = 1,
                ProviderCbCooldownSeconds = 45,
                ProviderCbRestrictedCooldownSeconds = 900,
                HalfOpenProbeTimeoutSeconds = 30
            };

            // Part A: 5xx failure must NOT overwrite longer 900s restricted cooldown with 45s
            var health = new ProviderHealthTracker(options, () => now);
            var pRestricted = health.TryAcquirePermit(AiProviderKind.Groq, "openai/gpt-oss-20b");
            health.RecordFailure(pRestricted, new GroqApiException(HttpStatusCode.Forbidden, GroqFailureKind.AuthError, "AI_AUTH_ERROR", "403"), isProjectRestricted: true);
            // Simulate concurrent in-flight 5xx completing right after 403 opened 900s cooldown
            health.RecordFailure(pRestricted, new GroqApiException(HttpStatusCode.ServiceUnavailable, GroqFailureKind.UpstreamError, "AI_SERVICE_UNAVAILABLE", "503"));
            now = now.AddSeconds(100); // > 45s, < 900s -> MUST still be open!
            Assert.True(health.IsCircuitOpen(AiProviderKind.Groq));

            // Part B: Early break from StreamChatEventsAsync during HalfOpen probe releases probe slot cleanly
            now = now.AddSeconds(850); // past 900s -> HalfOpen
            var cfg = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["GroqSettings:ApiKey"] = "test-groq-key" })
                .Build();
            var sseHandler = new FakeHandler((_, _, _, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "data: {\"choices\":[{\"delta\":{\"content\":\"First\"}}]}\n\n" +
                        "data: {\"choices\":[{\"delta\":{\"content\":\"Second\"}}]}\n\n" +
                        "data: [DONE]\n\n",
                        Encoding.UTF8, "text/event-stream")
                }));

            var client = new ResilientAiClient(
                new GroqService(new HttpClient(sseHandler), cfg, new GroqQuotaTracker(options), options),
                new GeminiFallbackService(new HttpClient(sseHandler), options, new GeminiBulkhead(options)),
                health,
                options);

            await foreach (var evt in client.StreamChatEventsAsync("sys", new List<ChatMessage>(), "hi"))
            {
                if (evt.Type == GroqStreamEventType.Delta)
                {
                    break; // early consumer exit before Completed!
                }
            }

            // Probe slot MUST be released immediately (NOT stuck for 30s)
            var nextPermit = health.TryAcquirePermit(AiProviderKind.Groq, "openai/gpt-oss-20b");
            Assert.True(nextPermit.Allowed);
        }

        private sealed class StubVisionClient : IGroqVisionClient
        {
            private readonly Func<Task<string>> _fn;
            public StubVisionClient(Func<Task<string>> fn) => _fn = fn;
            public Task<string> ChatWithVisionAsync(string systemPrompt, List<string> base64JpegImages, CancellationToken cancellationToken = default) => _fn();
        }
    }
}
