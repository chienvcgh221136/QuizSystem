using System;
using System.Collections.Generic;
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
    public class GroqQuotaAndFallbackTests
    {
        private sealed class SequenceHttpHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, string, int, HttpResponseMessage> _responder;
            private int _callIndex;
            public List<string> RequestedModels { get; } = new();

            public SequenceHttpHandler(Func<HttpRequestMessage, string, int, HttpResponseMessage> responder)
            {
                _responder = responder;
            }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var body = request.Content != null
                    ? await request.Content.ReadAsStringAsync(cancellationToken)
                    : string.Empty;
                var model = string.Empty;
                if (!string.IsNullOrWhiteSpace(body))
                {
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty("model", out var m))
                    {
                        model = m.GetString() ?? string.Empty;
                    }
                }
                RequestedModels.Add(model);
                var idx = Interlocked.Increment(ref _callIndex);
                return _responder(request, model, idx);
            }
        }

        [Fact]
        public void GroqQuotaTracker_SharedOrgOtpmFormula_CalculatesAvailableGrantedAtomicallyAcrossModels()
        {
            var now = new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);
            var tracker = new GroqQuotaTracker(() => now, visionOtpmLimit: 1000);

            // Model A: 300 completed + 200 active reserved
            var r1 = tracker.TryReserveVisionBudget("qwen/qwen3.8-27b", requestedCeiling: 300);
            Assert.True(r1.Allowed);
            tracker.SettleReservation(r1.Handle, GroqQuotaSettlementOutcome.CompletedWithUsage, actualCompletionTokens: 300);

            var r2 = tracker.TryReserveVisionBudget("qwen/qwen3.8-27b", requestedCeiling: 200, minViableTokens: 200);
            Assert.True(r2.Allowed);

            // Model B (another qwen model): MUST share the same org OTPM ledger -> Available = 1000 - 300 - 200 = 500 (NEVER 900)
            var r3 = tracker.TryReserveVisionBudget("qwen/qwen3.8-27b-alt", requestedCeiling: 900);
            Assert.True(r3.Allowed);
            Assert.Equal(500, r3.GrantedMaxTokens);

            // Settle r3 with 300 completion tokens (leaving 300 + 300 completed + 200 active = 800 used -> Available = 200 < 250)
            tracker.SettleReservation(r3.Handle, GroqQuotaSettlementOutcome.CompletedWithUsage, actualCompletionTokens: 300);
            var denied = tracker.TryReserveVisionBudget("qwen/qwen3.8-27b-alt", requestedCeiling: 900, minViableTokens: 250);
            Assert.False(denied.Allowed);
            Assert.True(denied.RetryAfterSeconds > 0);
        }

        [Fact]
        public void GroqQuotaTracker_DispatchedReservation_Survives150sTtlUntilActualSettle()
        {
            var now = new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);
            var tracker = new GroqQuotaTracker(() => now, visionOtpmLimit: 1000);

            // Dispatched reservation survives >150s TTL until actual settle
            var dispatched = tracker.TryReserveVisionBudget("qwen/qwen3.8-27b", requestedCeiling: 600);
            Assert.True(dispatched.Allowed);
            Assert.NotNull(dispatched.Handle);
            dispatched.Handle!.MarkDispatched();
            Assert.True(dispatched.Handle.HasDispatched);

            // Undispatched reservation expires cleanly at +151s with 0 ledger tokens
            var undispatched = tracker.TryReserveVisionBudget("qwen/qwen3.8-27b", requestedCeiling: 250);
            Assert.True(undispatched.Allowed);
            Assert.False(undispatched.Handle!.HasDispatched);

            now = now.AddSeconds(160);
            var snapMid = tracker.GetSnapshotForTesting("qwen/qwen3.8-27b");
            Assert.Equal(600, snapMid.ActiveReserved);
            Assert.Equal(0, snapMid.TrackedUsed);

            // Actual settle happens at +250s -> 60s CompletedLedger window starts at +250s (expires at +310s)
            now = now.AddSeconds(90); // total +250s
            tracker.SettleReservation(dispatched.Handle, GroqQuotaSettlementOutcome.CompletedWithUsage, actualCompletionTokens: 600);

            var snapAt250 = tracker.GetSnapshotForTesting("qwen/qwen3.8-27b");
            Assert.Equal(0, snapAt250.ActiveReserved);
            Assert.Equal(600, snapAt250.TrackedUsed);

            now = now.AddSeconds(55); // +305s (< +310s) -> still in CompletedLedger
            Assert.Equal(600, tracker.GetSnapshotForTesting("qwen/qwen3.8-27b").TrackedUsed);

            now = now.AddSeconds(6); // +311s (> +310s) -> expired from CompletedLedger
            Assert.Equal(0, tracker.GetSnapshotForTesting("qwen/qwen3.8-27b").TrackedUsed);
        }

        [Fact]
        public void GroqQuotaTracker_VisionOtpmLimitZero_TreatsLimitAsUnknown()
        {
            var now = new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);
            var tracker = new GroqQuotaTracker(() => now, visionOtpmLimit: 0);

            var r1 = tracker.TryReserveVisionBudget("qwen/qwen3.8-27b", requestedCeiling: 900);
            var r2 = tracker.TryReserveVisionBudget("qwen/qwen3.8-27b", requestedCeiling: 900);
            Assert.True(r1.Allowed);
            Assert.True(r2.Allowed);
            Assert.Equal(900, r1.GrantedMaxTokens);
            Assert.Equal(900, r2.GrantedMaxTokens);
        }

        [Fact]
        public void GroqRateLimitClassifier_SeparatesModelOrgProjectDailyAndUnknown()
        {
            var modelResp = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            var modelScope = GroqRateLimitClassifier.Classify(
                modelResp,
                "{\"error\":{\"message\":\"Rate limit reached for model `openai/gpt-oss-20b` on requests per minute (RPM): Limit 30, Used 30.\"}}");
            Assert.Equal(AiRateLimitScope.ModelRateLimit, modelScope);

            var orgResp = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            var orgScope = GroqRateLimitClassifier.Classify(
                orgResp,
                "{\"error\":{\"message\":\"Rate limit reached on output tokens per minute (OTPM): Limit 1000, Used 950.\"}}");
            Assert.Equal(AiRateLimitScope.OrganizationRateLimit, orgScope);

            var projectResp = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            var projectScope = GroqRateLimitClassifier.Classify(
                projectResp,
                "{\"error\":{\"message\":\"Project rate limit exceeded for workspace.\"}}");
            Assert.Equal(AiRateLimitScope.ProjectRateLimit, projectScope);

            var dailyResp = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            var dailyScope = GroqRateLimitClassifier.Classify(
                dailyResp,
                "{\"error\":{\"message\":\"Rate limit reached on tokens per day (TPD): Limit 100000, Used 100000.\"}}");
            Assert.Equal(AiRateLimitScope.DailyLimit, dailyScope);

            var unknownResp = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            var unknownScope = GroqRateLimitClassifier.Classify(unknownResp, "{}");
            Assert.Equal(AiRateLimitScope.Unknown, unknownScope);
        }

        [Fact]
        public async Task GroqService_TextFallback_SwitchesOnModelRateLimit_StopsOnOrgOrUnknown429()
        {
            var prevKey = Environment.GetEnvironmentVariable("GROQ_API_KEY");
            var prevModel = Environment.GetEnvironmentVariable("GROQ_MODEL");
            var prevFallback = Environment.GetEnvironmentVariable("GROQ_FALLBACK_MODELS");
            try
            {
                Environment.SetEnvironmentVariable("GROQ_API_KEY", null);
                Environment.SetEnvironmentVariable("GROQ_MODEL", null);
                Environment.SetEnvironmentVariable("GROQ_FALLBACK_MODELS", null);

                var cfg = new ConfigurationBuilder()
                    .AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["GroqSettings:ApiKey"] = "test-key",
                        ["GroqSettings:Model"] = "openai/gpt-oss-20b",
                        ["GroqSettings:FallbackModels:0"] = "openai/gpt-oss-120b"
                    })
                    .Build();

                // Case 1: Model-level 429 on primary -> falls back to openai/gpt-oss-120b and succeeds
                var handlerModel429 = new SequenceHttpHandler((_, model, _) =>
                {
                    if (model == "openai/gpt-oss-20b")
                    {
                        return new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                        {
                            Content = new StringContent(
                                "{\"error\":{\"message\":\"Rate limit reached for model `openai/gpt-oss-20b` on requests per minute (RPM): Limit 30, Used 30.\"}}",
                                Encoding.UTF8, "application/json")
                        };
                    }

                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            "{\"choices\":[{\"finish_reason\":\"stop\",\"message\":{\"content\":\"Fallback ok\"}}]}",
                            Encoding.UTF8, "application/json")
                    };
                });

                var svc1 = new GroqService(new HttpClient(handlerModel429), cfg);
                var result = await svc1.ChatDetailedAsync("sys", new List<ChatMessage>(), "hi");
                Assert.Equal("Fallback ok", result.Content);
                Assert.Equal("openai/gpt-oss-120b", result.ModelUsed);
                Assert.Equal(new[] { "openai/gpt-oss-20b", "openai/gpt-oss-120b" }, handlerModel429.RequestedModels);

                // Case 2: Ambiguous / Org 429 on primary -> does NOT try second Groq model
                var handlerUnknown429 = new SequenceHttpHandler((_, _, _) =>
                    new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                    {
                        Content = new StringContent("{\"error\":{\"message\":\"Too many requests\"}}", Encoding.UTF8, "application/json")
                    });

                var svc2 = new GroqService(new HttpClient(handlerUnknown429), cfg);
                var ex = await Assert.ThrowsAsync<GroqApiException>(() =>
                    svc2.ChatDetailedAsync("sys", new List<ChatMessage>(), "hi"));
                Assert.Equal(GroqFailureKind.RateLimited, ex.FailureKind);
                Assert.Equal(AiRateLimitScope.Unknown, ex.RateLimitScope);
                Assert.Single(handlerUnknown429.RequestedModels);
            }
            finally
            {
                Environment.SetEnvironmentVariable("GROQ_API_KEY", prevKey);
                Environment.SetEnvironmentVariable("GROQ_MODEL", prevModel);
                Environment.SetEnvironmentVariable("GROQ_FALLBACK_MODELS", prevFallback);
            }
        }

        [Fact]
        public void GroqQuotaTracker_DispatchedQwen429BeforeGeneration_ReleasesReservedWithoutAddingToLedgerOrDoubleCountingExternalOffset()
        {
            var now = new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);
            var tracker = new GroqQuotaTracker(() => now, visionOtpmLimit: 1000);

            // Subcase A: CompletedLedger = 300, concurrent ActiveReservation = 100
            var rCompleted = tracker.TryReserveVisionBudget("qwen/qwen3.8-27b", requestedCeiling: 300);
            tracker.SettleReservation(rCompleted.Handle, GroqQuotaSettlementOutcome.CompletedWithUsage, actualCompletionTokens: 300);

            var rConcurrent = tracker.TryReserveVisionBudget("qwen/qwen3.8-27b", requestedCeiling: 100, minViableTokens: 100);
            Assert.True(rConcurrent.Allowed);

            var rRejected = tracker.TryReserveVisionBudget("qwen/qwen3.8-27b", requestedCeiling: 500);
            Assert.True(rRejected.Allowed);
            rRejected.Handle!.MarkDispatched();

            // Rejected with 429 reporting Limit 1000, Used 550
            tracker.SettleReservation(
                rRejected.Handle,
                GroqQuotaSettlementOutcome.RateLimited429,
                retryAfterSeconds: 10,
                reportedLimit: 1000,
                reportedUsed: 550);

            var snapA = tracker.GetSnapshotForTesting("qwen/qwen3.8-27b");
            Assert.Equal(100, snapA.ActiveReserved);  // 500 removed, 100 concurrent remains
            Assert.Equal(300, snapA.TrackedUsed);     // 0 added to CompletedLedger
            Assert.Equal(150, snapA.ExternalOffset);  // max(0, 550 - 300 - 100) = 150

            // Subcase B: Monotonic ExternalOffset in same 60s window when another 429 reports lower Used=400
            tracker.RecordRateLimit("qwen/qwen3.8-27b", retryAfterSeconds: 10, reportedLimit: 1000, reportedUsed: 400);
            var snapB = tracker.GetSnapshotForTesting("qwen/qwen3.8-27b");
            Assert.Equal(150, snapB.ExternalOffset);  // max(150, max(0, 400 - 300 - 100)) = 150
        }
    }
}
