using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using QuizApi.Models;
using QuizApi.Services;
using Xunit;

namespace QuizApi.Tests
{
    public class ResilientAiClientTests
    {
        private sealed class DelegateHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, string, int, CancellationToken, Task<HttpResponseMessage>> _fn;
            private int _count;
            public int CallCount => Volatile.Read(ref _count);
            public List<string> RequestedUrls { get; } = new();

            public DelegateHandler(Func<HttpRequestMessage, string, int, CancellationToken, Task<HttpResponseMessage>> fn)
            {
                _fn = fn;
            }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var idx = Interlocked.Increment(ref _count);
                RequestedUrls.Add(request.RequestUri?.ToString() ?? string.Empty);
                var body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : string.Empty;
                return await _fn(request, body, idx, cancellationToken);
            }
        }

        private sealed class MidStreamFailingStream : Stream
        {
            private readonly byte[] _firstChunk;
            private bool _sentFirst;

            public MidStreamFailingStream(string firstChunk)
            {
                _firstChunk = Encoding.UTF8.GetBytes(firstChunk);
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

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (!_sentFirst)
                {
                    _sentFirst = true;
                    Buffer.BlockCopy(_firstChunk, 0, buffer, offset, _firstChunk.Length);
                    return _firstChunk.Length;
                }
                throw new IOException("Simulated mid-stream TCP reset");
            }

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (!_sentFirst)
                {
                    _sentFirst = true;
                    _firstChunk.CopyTo(buffer.Span);
                    return ValueTask.FromResult(_firstChunk.Length);
                }
                throw new IOException("Simulated mid-stream TCP reset");
            }
        }

        private static (ResilientAiClient Client, ProviderHealthTracker Health, DelegateHandler GroqHandler, DelegateHandler GeminiHandler)
            BuildClient(
                Func<HttpRequestMessage, string, int, CancellationToken, Task<HttpResponseMessage>> groqFn,
                Func<HttpRequestMessage, string, int, CancellationToken, Task<HttpResponseMessage>> geminiFn,
                AiResilienceOptions? options = null,
                ProviderHealthTracker? health = null)
        {
            options ??= new AiResilienceOptions
            {
                GroqTextModel = "openai/gpt-oss-20b",
                GroqTextFallbackModels = new[] { "openai/gpt-oss-120b" },
                GroqVisionModel = "qwen/qwen3.8-27b",
                GeminiApiKey = "test-gemini-key",
                GeminiTextModel = "gemini-3.5-flash-lite",
                GeminiTextFallbackModels = new[] { "gemini-3.8-flash" },
                GeminiVisionModel = "gemini-3.8-flash",
                GeminiVisionFallbackModels = new[] { "gemini-3.5-flash-lite" }
            };

            var cfg = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["GroqSettings:ApiKey"] = "test-groq-key",
                    ["GroqSettings:Model"] = options.GroqTextModel,
                    ["GroqSettings:VisionModel"] = options.GroqVisionModel
                })
                .Build();

            var groqHandler = new DelegateHandler(groqFn);
            var geminiHandler = new DelegateHandler(geminiFn);
            var groq = new GroqService(new HttpClient(groqHandler), cfg, new GroqQuotaTracker(options), options);
            var gemini = new GeminiFallbackService(new HttpClient(geminiHandler), options, new GeminiBulkhead(options));
            health ??= new ProviderHealthTracker(options);
            var client = new ResilientAiClient(groq, gemini, health, options, retryDelayProvider: _ => TimeSpan.Zero);
            return (client, health, groqHandler, geminiHandler);
        }

        private static HttpResponseMessage GeminiOk(string text, string finishReason = "STOP")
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
                usageMetadata = new { promptTokenCount = 10, candidatesTokenCount = 5, totalTokenCount = 15 }
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        }

        [Fact]
        public async Task ProviderHealthTracker_SingletonTwoTierAndSingleHalfOpenProbe()
        {
            var now = new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);
            var options = new AiResilienceOptions
            {
                ProviderCbCooldownSeconds = 30,
                ModelCbCooldownSeconds = 20,
                HalfOpenProbeTimeoutSeconds = 30
            };
            var tracker = new ProviderHealthTracker(options, () => now);
            tracker.RegisterCredentialFingerprint(AiProviderKind.Groq, "fp-groq-1");
            tracker.RegisterCredentialFingerprint(AiProviderKind.Gemini, ""); // disabled -> ignored

            // Open Groq Provider CB via 401 AuthError
            var p1 = tracker.TryAcquirePermit(AiProviderKind.Groq, "openai/gpt-oss-20b");
            Assert.True(p1.Allowed);
            tracker.RecordFailure(p1, new GroqApiException(HttpStatusCode.Unauthorized, GroqFailureKind.AuthError, "AI_AUTH_ERROR", "bad key"));

            Assert.True(tracker.IsCircuitOpen(AiProviderKind.Groq));
            // All models of Groq are skipped while Provider CB is Open
            Assert.False(tracker.TryAcquirePermit(AiProviderKind.Groq, "openai/gpt-oss-120b").Allowed);

            // Re-registering same fingerprint keeps Open CB intact
            tracker.RegisterCredentialFingerprint(AiProviderKind.Groq, "fp-groq-1");
            Assert.True(tracker.IsCircuitOpen(AiProviderKind.Groq));

            // Advance past cooldown -> 5 concurrent TryAcquirePermit grant HalfOpen probe to strictly 1 caller
            now = now.AddSeconds(31);
            var probeResults = await Task.WhenAll(Enumerable.Range(0, 5)
                .Select(_ => Task.Run(() => tracker.TryAcquirePermit(AiProviderKind.Groq, "openai/gpt-oss-20b"))));
            var granted = probeResults.Where(r => r.Allowed).ToList();
            Assert.Single(granted);
            Assert.True(granted[0].IsProviderHalfOpenProbe);

            // RecordCancelled releases HalfOpen probe cleanly without re-opening CB
            tracker.RecordCancelled(granted[0]);
            var nextProbe = tracker.TryAcquirePermit(AiProviderKind.Groq, "openai/gpt-oss-20b");
            Assert.True(nextProbe.Allowed);
            tracker.RecordSuccess(nextProbe);
            Assert.False(tracker.IsCircuitOpen(AiProviderKind.Groq));

            // Build client with shared tracker (registers Groq's actual key fingerprint), then open Qwen Vision Model CB
            var (client, _, _, _) = BuildClient(
                (_, _, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)),
                (_, _, _, _) => Task.FromResult(GeminiOk("ok")),
                options,
                tracker);

            var qwenPermit = tracker.TryAcquirePermit(AiProviderKind.Groq, "qwen/qwen3.8-27b");
            tracker.RecordFailure(qwenPermit, new GroqApiException(HttpStatusCode.NotFound, GroqFailureKind.ModelUnavailable, "MODEL_UNAVAILABLE", "gone"));
            Assert.True(tracker.IsCircuitOpen(AiProviderKind.Groq, "qwen/qwen3.8-27b"));
            Assert.False(client.RequiresConservativeVisionBatching);

            // Registering a NEW valid fingerprint resets ONLY Groq's CBs
            tracker.RegisterCredentialFingerprint(AiProviderKind.Groq, "fp-groq-2");
            Assert.False(tracker.IsCircuitOpen(AiProviderKind.Groq, "qwen/qwen3.8-27b"));
        }

        [Fact]
        public async Task ResilientAiClient_Groq401Or403OrOrg429_OpensGroqProviderCbAndFallsBackToGemini()
        {
            foreach (var (status, body) in new[]
            {
                (HttpStatusCode.Unauthorized, "{\"error\":{\"message\":\"Invalid API key\"}}"),
                (HttpStatusCode.Forbidden, "{\"error\":{\"message\":\"Org blocked\"}}"),
                (HttpStatusCode.TooManyRequests, "{\"error\":{\"message\":\"Rate limit reached on output tokens per minute (OTPM)\"}}")
            })
            {
                var (client, health, groqHandler, geminiHandler) = BuildClient(
                    (_, _, _, _) => Task.FromResult(new HttpResponseMessage(status)
                    {
                        Content = new StringContent(body, Encoding.UTF8, "application/json")
                    }),
                    (_, _, _, _) => Task.FromResult(GeminiOk("Gemini rescued")));

                var res = await client.ChatDetailedAsync("sys", new List<ChatMessage>(), "hi");

                Assert.Equal("Gemini rescued", res.Content);
                Assert.Equal(1, groqHandler.CallCount); // Stopped intra-Groq fallback immediately
                Assert.Equal(1, geminiHandler.CallCount);
                Assert.True(health.IsCircuitOpen(AiProviderKind.Groq));
            }
        }

        [Fact]
        public async Task ResilientAiClient_NeverFallsBackOnSafetyBlock_ContextTooLong_OrCallerCancel()
        {
            // 1. SAFETY block -> never falls back to second model
            var (clientSafety, _, _, geminiSafetyHandler) = BuildClient(
                (_, _, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)),
                (_, _, _, _) => Task.FromResult(GeminiOk(string.Empty, finishReason: "SAFETY")));
            var safetyRes = await clientSafety.ChatDetailedAsync("sys", new List<ChatMessage>(), "hi");
            Assert.True(safetyRes.IsSafetyBlocked);
            Assert.Equal(1, geminiSafetyHandler.CallCount);

            // 2. 413 ContextTooLong -> never falls back to Gemini
            var (client413, _, groq413, gemini413) = BuildClient(
                (_, _, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.RequestEntityTooLarge)
                {
                    Content = new StringContent("{\"error\":{\"message\":\"context_length_exceeded\"}}", Encoding.UTF8, "application/json")
                }),
                (_, _, _, _) => Task.FromResult(GeminiOk("should not run")));
            var ex413 = await Assert.ThrowsAsync<GroqApiException>(() =>
                client413.ChatDetailedAsync("sys", new List<ChatMessage>(), "hi"));
            Assert.Equal(GroqFailureKind.ContextTooLong, ex413.FailureKind);
            Assert.Equal(1, groq413.CallCount);
            Assert.Equal(0, gemini413.CallCount);

            // 3. Caller cancellation -> never falls back to Gemini
            using var cts = new CancellationTokenSource();
            var (clientCancel, _, _, geminiCancel) = BuildClient(
                async (_, _, _, ct) =>
                {
                    cts.Cancel();
                    await Task.Delay(5000, ct);
                    return new HttpResponseMessage(HttpStatusCode.OK);
                },
                (_, _, _, _) => Task.FromResult(GeminiOk("should not run")));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                clientCancel.ChatDetailedAsync("sys", new List<ChatMessage>(), "hi", cancellationToken: cts.Token));
            Assert.Equal(0, geminiCancel.CallCount);
        }

        [Fact]
        public async Task ResilientAiClient_Streaming_NeverFallbacksAfterDeltaEmitted_AllowsFallbackIfBufferedAndDiscarded()
        {
            // 1. Streaming: Groq emits delta ("Trong C#...") then dies mid-stream -> Interrupted, Gemini NEVER called
            var (clientStream, _, _, geminiStreamHandler) = BuildClient(
                (_, _, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new MidStreamFailingStream("data: {\"choices\":[{\"delta\":{\"content\":\"Trong C#...\"}}]}\n\n"))
                }),
                (_, _, _, _) => Task.FromResult(GeminiOk("Gemini should never concatenate")));

            var streamCtx = new AiExecutionContext("c-stream", "l-stream", "r-stream", "TutorStream", DateTimeOffset.UtcNow.AddMinutes(2));
            var deltas = new List<string>();
            GroqCompletionResult? completed = null;
            using (AiExecutionScope.Begin(streamCtx))
            {
                await foreach (var evt in clientStream.StreamChatEventsAsync("sys", new List<ChatMessage>(), "hi"))
                {
                    if (evt.Type == GroqStreamEventType.Delta)
                    {
                        streamCtx.RecordEmittedDeltaToClient();
                        deltas.Add(evt.DeltaContent!);
                    }
                    else if (evt.Type == GroqStreamEventType.Completed)
                    {
                        completed = evt.Completion;
                    }
                }
            }

            Assert.Equal("Trong C#...", string.Concat(deltas));
            Assert.NotNull(completed);
            Assert.Equal(GroqCompletionStatus.Interrupted, completed!.Status);
            Assert.Equal(0, geminiStreamHandler.CallCount);
            Assert.True(streamCtx.ProviderOutputObserved);

            // 2. Non-stream pre-emit Truncated -> old buffer discarded, fallback returns clean Gemini answer, ProviderOutputObserved stays true
            var (clientBuf, _, groqBuf, geminiBuf) = BuildClient(
                (_, _, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"choices\":[{\"finish_reason\":\"length\",\"message\":{\"content\":\"Partial Groq text\"}}]}",
                        Encoding.UTF8, "application/json")
                }),
                (_, _, _, _) => Task.FromResult(GeminiOk("Clean complete Gemini answer")));

            var bufCtx = new AiExecutionContext("c-buf", "l-buf", "r-buf", "Ask", DateTimeOffset.UtcNow.AddMinutes(2));
            GroqCompletionResult cleanResult;
            using (AiExecutionScope.Begin(bufCtx))
            {
                cleanResult = await clientBuf.ChatDetailedAsync("sys", new List<ChatMessage>(), "hi");
            }

            Assert.Equal("Clean complete Gemini answer", cleanResult.Content);
            Assert.DoesNotContain("Partial Groq", cleanResult.Content);
            Assert.Equal(GroqCompletionStatus.Complete, cleanResult.Status);
            Assert.True(bufCtx.ProviderOutputObserved);
            Assert.False(bufCtx.HasEmittedDeltaToClient);
            Assert.True(groqBuf.CallCount >= 1);
            Assert.Equal(1, geminiBuf.CallCount);
        }

        [Fact]
        public async Task ResilientAiClient_Transient5xxRetry_AndAttemptBudgetCap()
        {
            // 1. Single transient 503 retries once and succeeds
            var (clientRetry, _, groqRetry, geminiRetry) = BuildClient(
                (_, _, callIdx, _) =>
                {
                    if (callIdx == 1)
                    {
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                        {
                            Content = new StringContent("{\"error\":{\"message\":\"temporary 503\"}}", Encoding.UTF8, "application/json")
                        });
                    }
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            "{\"choices\":[{\"finish_reason\":\"stop\",\"message\":{\"content\":\"Recovered on retry\"}}]}",
                            Encoding.UTF8, "application/json")
                    });
                },
                (_, _, _, _) => Task.FromResult(GeminiOk("unused")));

            var ok = await clientRetry.ChatDetailedAsync("sys", new List<ChatMessage>(), "hi");
            Assert.Equal("Recovered on retry", ok.Content);
            Assert.Equal(2, groqRetry.CallCount);
            Assert.Equal(0, geminiRetry.CallCount);

            // 2. Persistent 503 respects MaxSingleTurnProviderAttempts cap and DeadlineUtc
            var tightOptions = new AiResilienceOptions
            {
                GroqTextModel = "openai/gpt-oss-20b",
                GroqTextFallbackModels = new[] { "openai/gpt-oss-120b" },
                GeminiApiKey = "test-gemini-key",
                GeminiTextModel = "gemini-3.5-flash-lite",
                GeminiTextFallbackModels = new[] { "gemini-3.8-flash" },
                MaxRetryPerProviderAttempt = 1,
                MaxSingleTurnProviderAttempts = 3,
                ProviderCbFailureThreshold = 10,
                ModelCbFailureThreshold = 10
            };

            var (clientCap, _, groqCap, geminiCap) = BuildClient(
                (_, _, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)),
                (_, _, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)),
                tightOptions);

            await Assert.ThrowsAsync<GroqApiException>(() =>
                clientCap.ChatDetailedAsync("sys", new List<ChatMessage>(), "hi"));
            Assert.Equal(3, groqCap.CallCount + geminiCap.CallCount);
        }
    }
}
