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
using QuizApi.Models;
using QuizApi.Services;
using Xunit;

namespace QuizApi.Tests
{
    public class GeminiFallbackAndBulkheadTests
    {
        private sealed class RecordingHttpHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, string, CancellationToken, Task<HttpResponseMessage>> _responder;
            public List<HttpRequestMessage> Requests { get; } = new();
            public List<string> Bodies { get; } = new();

            public RecordingHttpHandler(Func<HttpRequestMessage, string, CancellationToken, Task<HttpResponseMessage>> responder)
            {
                _responder = responder;
            }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Requests.Add(request);
                var body = request.Content != null
                    ? await request.Content.ReadAsStringAsync(cancellationToken)
                    : string.Empty;
                Bodies.Add(body);
                return await _responder(request, body, cancellationToken);
            }
        }

        private sealed class ChunkedReadStream : Stream
        {
            private readonly byte[][] _chunks;
            private int _chunkIndex;
            private int _offset;

            public ChunkedReadStream(params string[] chunks)
            {
                _chunks = chunks.Select(c => Encoding.UTF8.GetBytes(c)).ToArray();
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
                while (_chunkIndex < _chunks.Length)
                {
                    var current = _chunks[_chunkIndex];
                    var remaining = current.Length - _offset;
                    if (remaining <= 0)
                    {
                        _chunkIndex++;
                        _offset = 0;
                        continue;
                    }

                    var toCopy = Math.Min(count, remaining);
                    Buffer.BlockCopy(current, _offset, buffer, offset, toCopy);
                    _offset += toCopy;
                    return toCopy;
                }

                return 0;
            }

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var temp = new byte[buffer.Length];
                var read = Read(temp, 0, temp.Length);
                if (read > 0)
                {
                    temp.AsSpan(0, read).CopyTo(buffer.Span);
                }
                return ValueTask.FromResult(read);
            }
        }

        [Fact]
        public async Task GeminiFallbackService_DisabledWhenKeyMissing_NeverCallsHttp()
        {
            var handler = new RecordingHttpHandler((_, _, _) =>
                throw new InvalidOperationException("HTTP must never be called when Gemini is disabled."));

            var options = new AiResilienceOptions { GeminiApiKey = "" };
            var service = new GeminiFallbackService(new HttpClient(handler), options, new GeminiBulkhead(options));

            Assert.False(service.IsEnabled);
            Assert.Equal(string.Empty, service.CredentialFingerprint);

            var ex = await Assert.ThrowsAsync<GroqApiException>(() =>
                service.ChatWithModelAsync("gemini-3.5-flash-lite", "sys", new List<ChatMessage>(), "hi", null, CancellationToken.None));
            Assert.True(ex.FailureKind is GroqFailureKind.AuthError or GroqFailureKind.ModelUnavailable);
            Assert.Empty(handler.Requests);
        }

        [Fact]
        public async Task GeminiFallbackService_NonStreamAndVision_UsesXGoogApiKeyHeader_OmitsDeprecatedSampling_AndSetsThinkingLow()
        {
            var handler = new RecordingHttpHandler((_, _, _) =>
            {
                var responseJson = JsonSerializer.Serialize(new
                {
                    candidates = new[]
                    {
                        new
                        {
                            content = new
                            {
                                parts = new object[]
                                {
                                    new { text = "hidden reasoning", thought = true },
                                    new { text = "Visible answer" }
                                }
                            },
                            finishReason = "STOP"
                        }
                    },
                    usageMetadata = new
                    {
                        promptTokenCount = 40,
                        candidatesTokenCount = 15,
                        totalTokenCount = 65,
                        thoughtsTokenCount = 10
                    }
                });
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
                });
            });

            var options = new AiResilienceOptions
            {
                GeminiApiKey = "secret-gemini-key-123",
                GeminiThinkingLevel = "LOW"
            };
            var service = new GeminiFallbackService(new HttpClient(handler), options, new GeminiBulkhead(options));

            var execCtx = new AiExecutionContext("c1", "l1", "r1", "Tutor", DateTimeOffset.UtcNow.AddMinutes(2));
            GroqCompletionResult result;
            using (AiExecutionScope.Begin(execCtx))
            {
                result = await service.ChatWithModelAsync(
                    "gemini-3.5-flash-lite",
                    "You are a tutor",
                    new List<ChatMessage> { new() { UserMessage = "Q1", AiResponse = "A1" } },
                    "Explain C#",
                    new GroqRequestOptions(MaxTokens: 1024),
                    CancellationToken.None);
            }

            Assert.Equal("Visible answer", result.Content);
            Assert.Equal(GroqCompletionStatus.Complete, result.Status);
            Assert.Equal(40, result.Usage?.PromptTokens);
            Assert.Equal(15, result.Usage?.CompletionTokens);
            Assert.Equal(10, result.Usage?.ReasoningTokens);
            Assert.True(execCtx.ProviderOutputObserved);
            Assert.False(execCtx.HasEmittedDeltaToClient);

            Assert.Single(handler.Requests);
            var req = handler.Requests[0];
            Assert.DoesNotContain("key=", req.RequestUri!.Query, StringComparison.OrdinalIgnoreCase);
            Assert.True(req.Headers.TryGetValues("x-goog-api-key", out var keyValues));
            Assert.Equal("secret-gemini-key-123", keyValues.Single());

            using var bodyDoc = JsonDocument.Parse(handler.Bodies[0]);
            var root = bodyDoc.RootElement;
            Assert.True(root.TryGetProperty("systemInstruction", out _));
            Assert.True(root.TryGetProperty("contents", out _));
            var genConfig = root.GetProperty("generationConfig");
            Assert.Equal(1024, genConfig.GetProperty("maxOutputTokens").GetInt32());
            Assert.Equal("LOW", genConfig.GetProperty("thinkingConfig").GetProperty("thinkingLevel").GetString());
            Assert.False(genConfig.TryGetProperty("temperature", out _));
            Assert.False(genConfig.TryGetProperty("topP", out _));
            Assert.False(genConfig.TryGetProperty("topK", out _));
        }

        [Fact]
        public async Task GeminiFallbackService_SseParser_HandlesSplitChunks_MultiLineData_SkipsThoughts_AndMapsFinishReasons()
        {
            var options = new AiResilienceOptions { GeminiApiKey = "test-gemini-key" };

            // 1. Split JSON across 3 chunks + multi-line data: + thought:true (skipped) + normal text + STOP
            var sseHandler1 = new RecordingHttpHandler((_, _, _) =>
            {
                var stream = new ChunkedReadStream(
                    "data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"thinking...\",\"thought\":true}]}}]}\n\n",
                    "data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"Xin ",
                    "chào \"}]}}]}\n\n",
                    "data: {\"candidates\":[{\"content\":\n",
                    "data: {\"parts\":[{\"text\":\"bạn!\"}]},\"finishReason\":\"STOP\"}],\"usageMetadata\":{\"promptTokenCount\":20,\"candidatesTokenCount\":5,\"totalTokenCount\":25}}\n\n");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(stream)
                });
            });

            var svc1 = new GeminiFallbackService(new HttpClient(sseHandler1), options, new GeminiBulkhead(options));
            var deltas = new List<string>();
            GroqCompletionResult? completed1 = null;
            await foreach (var evt in svc1.StreamChatWithModelAsync("gemini-3.5-flash-lite", "sys", new List<ChatMessage>(), "hi", null, null, CancellationToken.None))
            {
                if (evt.Type == GroqStreamEventType.Delta) deltas.Add(evt.DeltaContent!);
                if (evt.Type == GroqStreamEventType.Completed) completed1 = evt.Completion;
            }
            Assert.Equal("Xin chào bạn!", string.Concat(deltas));
            Assert.Equal(GroqCompletionStatus.Complete, completed1!.Status);
            Assert.False(completed1.IsSafetyBlocked);

            // 2. Thought-only response must NOT trigger ProviderOutputObserved
            var thoughtOnlyHandler = new RecordingHttpHandler((_, _, _) =>
            {
                var stream = new ChunkedReadStream(
                    "data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"internal thought\",\"thought\":true}]},\"finishReason\":\"STOP\"}]}\n\n");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(stream)
                });
            });
            var svcThought = new GeminiFallbackService(new HttpClient(thoughtOnlyHandler), options, new GeminiBulkhead(options));
            var ctxThought = new AiExecutionContext("c2", "l2", "r2", "Tutor", DateTimeOffset.UtcNow.AddMinutes(2));
            using (AiExecutionScope.Begin(ctxThought))
            {
                await foreach (var _ in svcThought.StreamChatWithModelAsync("gemini-3.5-flash-lite", "sys", new List<ChatMessage>(), "hi", null, null, CancellationToken.None)) { }
            }
            Assert.False(ctxThought.ProviderOutputObserved);

            // 3. SAFETY finishReason -> Interrupted + IsSafetyBlocked = true
            var safetyHandler = new RecordingHttpHandler((_, _, _) =>
            {
                var stream = new ChunkedReadStream(
                    "data: {\"candidates\":[{\"finishReason\":\"SAFETY\"}]}\n\n");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(stream)
                });
            });
            var svcSafety = new GeminiFallbackService(new HttpClient(safetyHandler), options, new GeminiBulkhead(options));
            GroqCompletionResult? completedSafety = null;
            await foreach (var evt in svcSafety.StreamChatWithModelAsync("gemini-3.5-flash-lite", "sys", new List<ChatMessage>(), "hi", null, null, CancellationToken.None))
            {
                if (evt.Type == GroqStreamEventType.Completed) completedSafety = evt.Completion;
            }
            Assert.Equal(GroqCompletionStatus.Interrupted, completedSafety!.Status);
            Assert.True(completedSafety.IsSafetyBlocked);

            // 4. MAX_TOKENS -> Truncated
            var maxTokHandler = new RecordingHttpHandler((_, _, _) =>
            {
                var stream = new ChunkedReadStream(
                    "data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"Part 1\"}]},\"finishReason\":\"MAX_TOKENS\"}]}\n\n");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(stream)
                });
            });
            var svcMax = new GeminiFallbackService(new HttpClient(maxTokHandler), options, new GeminiBulkhead(options));
            GroqCompletionResult? completedMax = null;
            await foreach (var evt in svcMax.StreamChatWithModelAsync("gemini-3.5-flash-lite", "sys", new List<ChatMessage>(), "hi", null, null, CancellationToken.None))
            {
                if (evt.Type == GroqStreamEventType.Completed) completedMax = evt.Completion;
            }
            Assert.Equal(GroqCompletionStatus.Truncated, completedMax!.Status);

            // 5. Unexpected EOF mid-event without trailing blank line -> Interrupted, no malformed output emitted
            var eofHandler = new RecordingHttpHandler((_, _, _) =>
            {
                var stream = new ChunkedReadStream(
                    "data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"Good\"}]}}]}\n\n",
                    "data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"Half");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(stream)
                });
            });
            var svcEof = new GeminiFallbackService(new HttpClient(eofHandler), options, new GeminiBulkhead(options));
            var eofDeltas = new List<string>();
            GroqCompletionResult? completedEof = null;
            await foreach (var evt in svcEof.StreamChatWithModelAsync("gemini-3.5-flash-lite", "sys", new List<ChatMessage>(), "hi", null, null, CancellationToken.None))
            {
                if (evt.Type == GroqStreamEventType.Delta) eofDeltas.Add(evt.DeltaContent!);
                if (evt.Type == GroqStreamEventType.Completed) completedEof = evt.Completion;
            }
            Assert.Equal("Good", string.Concat(eofDeltas));
            Assert.Equal(GroqCompletionStatus.Interrupted, completedEof!.Status);
        }

        [Fact]
        public async Task GeminiFallbackService_VisionValidation_SupportsJpegPngWebpPdf_RejectsInvalidMimeAndOversized()
        {
            var okHandler = new RecordingHttpHandler((_, _, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"[]\"}]},\"finishReason\":\"STOP\"}]}",
                        Encoding.UTF8, "application/json")
                }));

            var options = new AiResilienceOptions
            {
                GeminiApiKey = "test-key",
                MaxChunkBytes = 1024
            };
            var svc = new GeminiFallbackService(new HttpClient(okHandler), options, new GeminiBulkhead(options));

            var smallB64 = Convert.ToBase64String(new byte[] { 1, 2, 3, 4 });
            var validItems = new List<string>
            {
                smallB64, // raw base64 -> image/jpeg
                $"data:image/png;base64,{smallB64}",
                $"data:image/webp;base64,{smallB64}",
                $"data:application/pdf;base64,{smallB64}"
            };

            var ok = await svc.ChatWithVisionModelAsync("gemini-3.8-flash", "extract", validItems, null, CancellationToken.None);
            Assert.Equal("[]", ok.Content);

            // Invalid MIME -> BadRequest
            var badMimeEx = await Assert.ThrowsAsync<GroqApiException>(() =>
                svc.ChatWithVisionModelAsync("gemini-3.8-flash", "extract", new List<string> { $"data:application/x-msdownload;base64,{smallB64}" }, null, CancellationToken.None));
            Assert.Equal(GroqFailureKind.BadRequest, badMimeEx.FailureKind);

            // Oversized (> 1024 decoded bytes) -> BadRequest
            var oversizedB64 = Convert.ToBase64String(new byte[2048]);
            var oversizedEx = await Assert.ThrowsAsync<GroqApiException>(() =>
                svc.ChatWithVisionModelAsync("gemini-3.8-flash", "extract", new List<string> { oversizedB64 }, null, CancellationToken.None));
            Assert.Equal(GroqFailureKind.BadRequest, oversizedEx.FailureKind);
        }

        [Fact]
        public void GeminiErrorClassifier_Classifies400_401_403Billing_404_429Scopes_And5xx()
        {
            var r400 = GeminiErrorClassifier.Classify(new HttpResponseMessage(HttpStatusCode.BadRequest), "{\"error\":{\"status\":\"INVALID_ARGUMENT\"}}");
            Assert.Equal(GroqFailureKind.BadRequest, r400.FailureKind);

            var r401 = GeminiErrorClassifier.Classify(new HttpResponseMessage(HttpStatusCode.Unauthorized), "{\"error\":{\"status\":\"UNAUTHENTICATED\"}}");
            Assert.Equal(GroqFailureKind.AuthError, r401.FailureKind);

            var r403 = GeminiErrorClassifier.Classify(new HttpResponseMessage(HttpStatusCode.Forbidden), "{\"error\":{\"status\":\"PERMISSION_DENIED\",\"details\":[{\"reason\":\"BILLING_DISABLED\"}]}}");
            Assert.Equal(GroqFailureKind.AuthError, r403.FailureKind);
            Assert.True(r403.IsProjectRestricted);

            var r404 = GeminiErrorClassifier.Classify(new HttpResponseMessage(HttpStatusCode.NotFound), "{\"error\":{\"status\":\"NOT_FOUND\"}}");
            Assert.Equal(GroqFailureKind.ModelUnavailable, r404.FailureKind);

            var r429Model = GeminiErrorClassifier.Classify(
                new HttpResponseMessage(HttpStatusCode.TooManyRequests),
                "{\"error\":{\"status\":\"RESOURCE_EXHAUSTED\",\"details\":[{\"@type\":\"type.googleapis.com/google.rpc.QuotaFailure\",\"violations\":[{\"quotaId\":\"GenerateRequestsPerMinutePerModel\"}]},{\"@type\":\"type.googleapis.com/google.rpc.RetryInfo\",\"retryDelay\":\"12s\"}]}}");
            Assert.Equal(GroqFailureKind.RateLimited, r429Model.FailureKind);
            Assert.Equal(AiRateLimitScope.ModelRateLimit, r429Model.RateLimitScope);
            Assert.Equal(12, r429Model.RetryAfterSeconds);

            var r429Project = GeminiErrorClassifier.Classify(
                new HttpResponseMessage(HttpStatusCode.TooManyRequests),
                "{\"error\":{\"status\":\"RESOURCE_EXHAUSTED\",\"details\":[{\"@type\":\"type.googleapis.com/google.rpc.QuotaFailure\",\"violations\":[{\"quotaId\":\"GenerateRequestsPerMinutePerProject\"}]}]}}");
            Assert.Equal(AiRateLimitScope.ProjectRateLimit, r429Project.RateLimitScope);

            var r429Daily = GeminiErrorClassifier.Classify(
                new HttpResponseMessage(HttpStatusCode.TooManyRequests),
                "{\"error\":{\"status\":\"RESOURCE_EXHAUSTED\",\"message\":\"GenerateRequestsPerDay limit exceeded\"}}");
            Assert.Equal(AiRateLimitScope.DailyLimit, r429Daily.RateLimitScope);

            var r429Unknown = GeminiErrorClassifier.Classify(new HttpResponseMessage(HttpStatusCode.TooManyRequests), "{}");
            Assert.Equal(AiRateLimitScope.Unknown, r429Unknown.RateLimitScope);

            var r503 = GeminiErrorClassifier.Classify(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable), "{\"error\":{\"status\":\"UNAVAILABLE\"}}");
            Assert.Equal(GroqFailureKind.UpstreamError, r503.FailureKind);
        }

        [Fact]
        public async Task GeminiBulkhead_IsolatesVisionSlots_PreventsDeadlock_Returns503OnTimeout_AndCleansUpOnCancelOrException()
        {
            var options = new AiResilienceOptions
            {
                GeminiMaxConcurrency = 4,
                GeminiVisionMaxConcurrency = 2,
                GeminiQueueTimeoutMs = 80
            };
            var bulkhead = new GeminiBulkhead(options);

            // 1. 2 Vision slots occupied -> 3rd Vision times out with 503 AI_PROVIDER_BUSY; 2 Text slots still succeed immediately
            using (var v1 = await bulkhead.AcquireAsync(isVision: true, CancellationToken.None))
            using (var v2 = await bulkhead.AcquireAsync(isVision: true, CancellationToken.None))
            {
                var busyEx = await Assert.ThrowsAsync<GroqApiException>(() =>
                    bulkhead.AcquireAsync(isVision: true, CancellationToken.None));
                Assert.Equal(HttpStatusCode.ServiceUnavailable, busyEx.StatusCode);
                Assert.Equal(GroqFailureKind.ProviderBusy, busyEx.FailureKind);
                Assert.Equal("AI_PROVIDER_BUSY", busyEx.ErrorCode);

                using var t1 = await bulkhead.AcquireAsync(isVision: false, CancellationToken.None);
                using var t2 = await bulkhead.AcquireAsync(isVision: false, CancellationToken.None);
                Assert.Equal(0, bulkhead.CurrentTotalAvailable);
                Assert.Equal(0, bulkhead.CurrentVisionAvailable);
            }

            Assert.Equal(4, bulkhead.CurrentTotalAvailable);
            Assert.Equal(2, bulkhead.CurrentVisionAvailable);

            // 2. Text occupies all 4 total slots -> Vision arrives and cancels during WaitAsync -> OCE (not 503) & zero leak
            using (var t1 = await bulkhead.AcquireAsync(isVision: false, CancellationToken.None))
            using (var t2 = await bulkhead.AcquireAsync(isVision: false, CancellationToken.None))
            using (var t3 = await bulkhead.AcquireAsync(isVision: false, CancellationToken.None))
            using (var t4 = await bulkhead.AcquireAsync(isVision: false, CancellationToken.None))
            {
                using var cts = new CancellationTokenSource(20);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    bulkhead.AcquireAsync(isVision: true, cts.Token));
                // Vision semaphore MUST have been released when totalSemaphore wait was canceled
                Assert.Equal(2, bulkhead.CurrentVisionAvailable);
            }

            Assert.Equal(4, bulkhead.CurrentTotalAvailable);
            Assert.Equal(2, bulkhead.CurrentVisionAvailable);

            // 3. Exception inside acquired scope still releases both semaphores cleanly
            Assert.Throws<InvalidOperationException>((Action)(() =>
            {
                using var lease = bulkhead.AcquireAsync(isVision: true, CancellationToken.None).GetAwaiter().GetResult();
                throw new InvalidOperationException("work failed");
            }));
            Assert.Equal(4, bulkhead.CurrentTotalAvailable);
            Assert.Equal(2, bulkhead.CurrentVisionAvailable);
        }
    }
}
