using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using QuizApi.Services;
using Xunit;

namespace QuizApi.Tests
{
    public class AiConfigurationAndQuotaTests
    {
        private sealed class CapturingLogger<T> : ILogger<T>
        {
            public List<(LogLevel Level, string Message, IReadOnlyList<KeyValuePair<string, object?>> State)> Entries { get; } = new();

            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                var pairs = state is IEnumerable<KeyValuePair<string, object?>> kvs
                    ? kvs.ToList()
                    : new List<KeyValuePair<string, object?>>();
                Entries.Add((logLevel, formatter(state, exception), pairs));
            }
        }

        private static IDisposable ClearAiEnvVars()
        {
            var keys = new[]
            {
                "GROQ_MODEL", "GROQ_FALLBACK_MODELS", "GROQ_VISION_MODEL", "GROQ_VISION_FALLBACK_MODELS",
                "GROQ_VISION_OTPM_LIMIT", "GEMINI_API_KEY", "GEMINI_TEXT_MODEL", "GEMINI_TEXT_FALLBACK_MODELS",
                "GEMINI_VISION_MODEL", "GEMINI_VISION_FALLBACK_MODELS", "AI_USER_DAILY_LIMIT", "AI_ADMIN_DAILY_LIMIT",
                "AI_LOG_HASH_SECRET"
            };
            var previous = keys.ToDictionary(k => k, Environment.GetEnvironmentVariable);
            foreach (var key in keys)
            {
                Environment.SetEnvironmentVariable(key, null);
            }
            return new EnvRestoreScope(previous);
        }

        private sealed class EnvRestoreScope : IDisposable
        {
            private readonly Dictionary<string, string?> _previous;
            public EnvRestoreScope(Dictionary<string, string?> previous) => _previous = previous;
            public void Dispose()
            {
                foreach (var kv in _previous)
                {
                    Environment.SetEnvironmentVariable(kv.Key, kv.Value);
                }
            }
        }

        [Fact]
        public void AiResilienceOptions_Defaults_ExcludeDeprecatedModelsAndMatchSpec()
        {
            using var _ = ClearAiEnvVars();
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();

            var options = AiResilienceOptions.FromConfiguration(config);

            Assert.Equal("openai/gpt-oss-20b", options.GroqTextModel);
            Assert.Contains("openai/gpt-oss-120b", options.GroqTextFallbackModels);
            Assert.DoesNotContain("llama-3.3-70b-versatile", options.GroqTextFallbackModels);
            Assert.DoesNotContain("llama-3.1-8b-instant", options.GroqTextFallbackModels);

            Assert.Equal("qwen/qwen3.8-27b", options.GroqVisionModel);
            Assert.DoesNotContain("qwen/qwen3.6-27b", options.GroqVisionFallbackModels);
            Assert.DoesNotContain("meta-models/muse-spark-open", options.GroqVisionFallbackModels);

            Assert.Equal("gemini-3.5-flash-lite", options.GeminiTextModel);
            Assert.Contains("gemini-3.8-flash", options.GeminiTextFallbackModels);
            Assert.Equal("gemini-3.8-flash", options.GeminiVisionModel);
            Assert.Contains("gemini-3.5-flash-lite", options.GeminiVisionFallbackModels);

            Assert.Equal(30, options.UserDailyLimit);
            Assert.Equal(0, options.AdminDailyLimit);
            Assert.Equal(4, options.GeminiMaxConcurrency);
            Assert.Equal(2, options.GeminiVisionMaxConcurrency);
            Assert.Equal(30, options.MaxPdfPages);
            Assert.Equal(15, options.MaxVisionChunks);
        }

        [Fact]
        public void AiConfigurationValidator_RejectsTextModelInVisionList_InvalidBulkhead_AndInsufficientReservationTtl()
        {
            var textInVision = new AiResilienceOptions
            {
                GroqVisionFallbackModels = new[] { "openai/gpt-oss-20b" }
            };
            Assert.Throws<InvalidOperationException>(() => AiConfigurationValidator.Validate(textInVision));

            var invalidBulkhead = new AiResilienceOptions
            {
                GeminiMaxConcurrency = 2,
                GeminiVisionMaxConcurrency = 3
            };
            Assert.Throws<InvalidOperationException>(() => AiConfigurationValidator.Validate(invalidBulkhead));

            var badStandardTtl = new AiResilienceOptions
            {
                AskTotalTimeoutSeconds = 180,
                StandardReservationTtlSeconds = 239
            };
            Assert.Throws<InvalidOperationException>(() => AiConfigurationValidator.Validate(badStandardTtl));

            var badVisionTtl = new AiResilienceOptions
            {
                VisionTotalTimeoutSeconds = 270,
                VisionReservationTtlSeconds = 329
            };
            Assert.Throws<InvalidOperationException>(() => AiConfigurationValidator.Validate(badVisionTtl));
        }

        [Fact]
        public void AiConfigurationValidator_AllowsMissingGeminiKey_AndSkipsGeminiModelValidation()
        {
            var options = new AiResilienceOptions
            {
                GeminiApiKey = "",
                GeminiTextModel = "",
                GeminiVisionModel = ""
            };

            var ex = Record.Exception(() => AiConfigurationValidator.Validate(options));
            Assert.Null(ex);
        }

        [Fact]
        public void StructuredAiUsageLogger_UsesHmacSha256_NormalizesCorrelationId_AndPreservesUnknownUsage()
        {
            var options = new AiResilienceOptions
            {
                LogHashSecret = "unit-test-hmac-secret-key"
            };
            var capturingLogger = new CapturingLogger<StructuredAiUsageLogger>();
            var usageLogger = new StructuredAiUsageLogger(capturingLogger, options);

            var hash1 = usageLogger.ComputeUserIdHash(42);
            var hash2 = usageLogger.ComputeUserIdHash(42);
            var plainSha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("42"))).ToLowerInvariant();

            Assert.Equal(hash1, hash2);
            Assert.NotEqual(plainSha256, hash1);
            Assert.Equal(64, hash1.Length);

            Assert.Equal("req-valid_123.ok", usageLogger.NormalizeCorrelationId("req-valid_123.ok"));

            var oversized = new string('a', 65);
            var normalizedOversized = usageLogger.NormalizeCorrelationId(oversized);
            Assert.NotEqual(oversized, normalizedOversized);
            Assert.True(Guid.TryParse(normalizedOversized, out _));

            var injected = "abc\r\n<script>";
            var normalizedInjected = usageLogger.NormalizeCorrelationId(injected);
            Assert.NotEqual(injected, normalizedInjected);
            Assert.True(Guid.TryParse(normalizedInjected, out _));

            usageLogger.Log(new AiUsageLogEntry(
                CorrelationId: "corr-1",
                LogicalRequestId: "log-1",
                ReservationId: "res-1",
                UserIdHash: hash1,
                Feature: "Tutor",
                Provider: AiProviderKind.Groq,
                Model: "openai/gpt-oss-20b",
                ProviderAttemptCount: 1,
                ChunkCount: 1,
                UsageStatus: AiUsageStatus.Unknown,
                PromptTokens: 0,
                CompletionTokens: 0,
                StartedAtUtc: DateTimeOffset.UtcNow.AddSeconds(-1),
                CompletedAtUtc: DateTimeOffset.UtcNow,
                DurationMs: 1000,
                FallbackCount: 0,
                CacheStatus: "None",
                Outcome: "Completed",
                FailureReason: null));

            Assert.Single(capturingLogger.Entries);
            var entry = capturingLogger.Entries[0];
            var promptPair = entry.State.First(kv => kv.Key == "PromptTokens");
            var completionPair = entry.State.First(kv => kv.Key == "CompletionTokens");
            Assert.Null(promptPair.Value);
            Assert.Null(completionPair.Value);
        }

        [Fact]
        public async Task AiExecutionContext_And_Scope_ThreadSafeMilestones_DeadlineBudget_AndRestoreOnException()
        {
            var start = new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);
            var outer = new AiExecutionContext("outer-corr", "logical-outer", "res-outer", "Ask", start.AddSeconds(180));
            var inner = new AiExecutionContext("inner-corr", "logical-inner", "res-inner", "Tutor", start.AddSeconds(120));

            Assert.Null(AiExecutionScope.Current);

            using (AiExecutionScope.Begin(outer))
            {
                Assert.Same(outer, AiExecutionScope.Current);

                Assert.Throws<InvalidOperationException>((Action)(() =>
                {
                    using (AiExecutionScope.Begin(inner))
                    {
                        Assert.Same(inner, AiExecutionScope.Current);
                        throw new InvalidOperationException("boom");
                    }
                }));
                Assert.Same(outer, AiExecutionScope.Current);

                Assert.Throws<OperationCanceledException>((Action)(() =>
                {
                    using (AiExecutionScope.Begin(inner))
                    {
                        throw new OperationCanceledException();
                    }
                }));
                Assert.Same(outer, AiExecutionScope.Current);

                var tasks = Enumerable.Range(0, 16).Select(i => Task.Run(() =>
                {
                    outer.RecordDispatched();
                    outer.IncrementProviderAttempt();
                    if (i % 2 == 0)
                    {
                        outer.RecordOutputObserved();
                    }
                })).ToArray();

                await Task.WhenAll(tasks);

                Assert.Equal(16, outer.ProviderAttemptCount);
                Assert.True(outer.ProviderOutputObserved);
                Assert.Equal(AiExecutionMilestone.ProviderOutputObserved, outer.FinalMilestone);
                Assert.Equal("outer-corr", outer.CorrelationId);

                var budget1 = outer.GetRemainingBudget(start.AddSeconds(10));
                var budget2 = outer.GetRemainingBudget(start.AddSeconds(50));
                var budgetExpired = outer.GetRemainingBudget(start.AddSeconds(200));
                Assert.True(budget1 > budget2);
                Assert.Equal(TimeSpan.FromSeconds(170), budget1);
                Assert.Equal(TimeSpan.FromSeconds(130), budget2);
                Assert.Equal(TimeSpan.Zero, budgetExpired);
            }

            Assert.Null(AiExecutionScope.Current);
        }

        [Fact]
        public async Task DailyQuota_ConcurrentLastSlotRace_AllowsExactlyOneRequest()
        {
            var options = new AiResilienceOptions { UserDailyLimit = 1, DailyQuotaEnabled = true };
            var fixedUtc = new DateTimeOffset(2026, 12, 18, 5, 0, 0, TimeSpan.Zero);
            var svc = new UserAiDailyQuotaService(options, () => fixedUtc);

            var tasks = Enumerable.Range(0, 8)
                .Select(_ => Task.Run(() => svc.TryReserve(1, "User")))
                .ToArray();
            var results = await Task.WhenAll(tasks);

            var allowed = results.Where(r => r.Allowed).ToList();
            var denied = results.Where(r => !r.Allowed).ToList();

            Assert.Single(allowed);
            Assert.Equal(7, denied.Count);
            Assert.All(denied, r =>
            {
                Assert.False(r.CapacitySaturated);
                Assert.True(r.RetryAfterSeconds > 0);
            });
        }

        [Fact]
        public void DailyQuota_StateTransitions_AreIdempotentAndTerminal()
        {
            var options = new AiResilienceOptions
            {
                UserDailyLimit = 5,
                StandardReservationTtlSeconds = 300
            };
            var nowUtc = new DateTimeOffset(2026, 12, 18, 5, 0, 0, TimeSpan.Zero);
            var svc = new UserAiDailyQuotaService(options, () => nowUtc);

            var r1 = svc.TryReserve(10, "User");
            Assert.True(r1.Allowed);
            Assert.NotNull(r1.Handle);
            Assert.True(svc.Refund(r1.Handle));
            Assert.False(svc.Refund(r1.Handle));
            Assert.False(svc.Commit(r1.Handle));

            var snap1 = svc.GetDaySnapshotForTesting(10, r1.Handle!.DayKey);
            Assert.Equal(0, snap1.UsedCount);
            Assert.Equal(0, snap1.ActiveReservedCount);

            var r2 = svc.TryReserve(10, "User");
            Assert.True(svc.Commit(r2.Handle));
            Assert.False(svc.Commit(r2.Handle));
            Assert.False(svc.Refund(r2.Handle));

            var snap2 = svc.GetDaySnapshotForTesting(10, r2.Handle!.DayKey);
            Assert.Equal(1, snap2.UsedCount);
            Assert.Equal(0, snap2.ActiveReservedCount);

            var r3 = svc.TryReserve(10, "User", TimeSpan.FromSeconds(10));
            Assert.True(r3.Allowed);
            nowUtc = nowUtc.AddSeconds(15);
            svc.CleanupExpiredAndOldSettled();

            Assert.False(svc.Commit(r3.Handle));
            Assert.False(svc.Refund(r3.Handle));
            var snap3 = svc.GetDaySnapshotForTesting(10, r3.Handle!.DayKey);
            Assert.Equal(1, snap3.UsedCount);
            Assert.Equal(0, snap3.ActiveReservedCount);
        }

        [Fact]
        public void DailyQuota_MidnightVietnamRollover_AndExpiredSlotRelease()
        {
            var options = new AiResilienceOptions { UserDailyLimit = 2 };
            // 2026-12-18 23:59:55 VN == 2026-12-18 16:59:55 UTC
            var nowUtc = new DateTimeOffset(2026, 12, 18, 16, 59, 55, TimeSpan.Zero);
            var svc = new UserAiDailyQuotaService(options, () => nowUtc);

            var beforeMidnight1 = svc.TryReserve(20, "User", TimeSpan.FromSeconds(300));
            var beforeMidnight2 = svc.TryReserve(20, "User", TimeSpan.FromSeconds(300));
            Assert.True(beforeMidnight1.Allowed);
            Assert.True(beforeMidnight2.Allowed);
            Assert.Equal("2026-12-18", beforeMidnight1.Handle!.DayKey);

            // Advance to 2026-12-19 00:00:05 VN
            nowUtc = nowUtc.AddSeconds(10);
            var afterMidnight = svc.TryReserve(20, "User", TimeSpan.FromSeconds(600));
            Assert.True(afterMidnight.Allowed);
            Assert.Equal("2026-12-19", afterMidnight.Handle!.DayKey);
            Assert.Equal(1, afterMidnight.UsedToday);

            // Commit first old-day reservation -> updates 2026-12-18 only
            Assert.True(svc.Commit(beforeMidnight1.Handle));
            // Expire second old-day reservation (advance +305s -> 2026-12-19 00:05:10 VN; afterMidnight still active)
            nowUtc = nowUtc.AddSeconds(305);
            svc.CleanupExpiredAndOldSettled();

            var oldDaySnap = svc.GetDaySnapshotForTesting(20, "2026-12-18");
            Assert.Equal(1, oldDaySnap.UsedCount);
            Assert.Equal(0, oldDaySnap.ActiveReservedCount);

            var newDaySnap = svc.GetDaySnapshotForTesting(20, "2026-12-19");
            Assert.Equal(1, newDaySnap.UsedCount);
            Assert.Equal(1, newDaySnap.ActiveReservedCount);
        }

        [Fact]
        public void DailyQuota_AdminUnlimitedAndDisabledBypass_AndCapacityCapFailClosed()
        {
            var options = new AiResilienceOptions
            {
                DailyQuotaEnabled = true,
                UserDailyLimit = 5,
                AdminDailyLimit = 0,
                MaxInMemoryReservations = 2
            };
            var nowUtc = new DateTimeOffset(2026, 12, 18, 5, 0, 0, TimeSpan.Zero);
            var svc = new UserAiDailyQuotaService(options, () => nowUtc);

            var adminRes = svc.TryReserve(99, "Admin");
            Assert.True(adminRes.Allowed);
            Assert.True(adminRes.IsUnlimitedBypass);
            Assert.Null(adminRes.Handle);

            var disabledSvc = new UserAiDailyQuotaService(
                new AiResilienceOptions { DailyQuotaEnabled = false, MaxInMemoryReservations = 1 },
                () => nowUtc);
            var disabledRes = disabledSvc.TryReserve(1, "User");
            Assert.True(disabledRes.Allowed);
            Assert.True(disabledRes.IsUnlimitedBypass);
            Assert.Null(disabledRes.Handle);

            // Fill capacity with 2 active Reserved holds (not expired)
            var h1 = svc.TryReserve(1, "User", TimeSpan.FromSeconds(300));
            var h2 = svc.TryReserve(2, "User", TimeSpan.FromSeconds(300));
            Assert.True(h1.Allowed);
            Assert.True(h2.Allowed);

            // Cleanup must NOT delete active Reserved holds
            svc.CleanupExpiredAndOldSettled();

            var third = svc.TryReserve(3, "User", TimeSpan.FromSeconds(300));
            Assert.False(third.Allowed);
            Assert.True(third.CapacitySaturated);

            var snap1 = svc.GetDaySnapshotForTesting(1, h1.Handle!.DayKey);
            Assert.Equal(1, snap1.UsedCount);
            Assert.Equal(1, snap1.ActiveReservedCount);
        }

        [Fact]
        public void DailyQuota_SettleByOutcome_FollowsExactPolicyTable()
        {
            var nowUtc = new DateTimeOffset(2026, 12, 18, 5, 0, 0, TimeSpan.Zero);

            // Policy RefundOnPostDispatchTimeout = false (default)
            var svcCommitTimeout = new UserAiDailyQuotaService(
                new AiResilienceOptions { UserDailyLimit = 20, RefundOnPostDispatchTimeout = false },
                () => nowUtc);

            // 1. Validation/internal error before dispatch -> Refund
            var h1 = svcCommitTimeout.TryReserve(1, "User").Handle!;
            svcCommitTimeout.SettleByOutcome(h1, new AiExecutionOutcome(AiExecutionMilestone.ReservationCreated, false, false, false, false));
            Assert.Equal(0, svcCommitTimeout.GetDaySnapshotForTesting(1, h1.DayKey).UsedCount);

            // 2. Provider HTTP rejection before generation -> Refund
            var h2 = svcCommitTimeout.TryReserve(1, "User").Handle!;
            svcCommitTimeout.SettleByOutcome(h2, new AiExecutionOutcome(AiExecutionMilestone.ProviderRequestDispatched, false, false, false, false));
            Assert.Equal(0, svcCommitTimeout.GetDaySnapshotForTesting(1, h2.DayKey).UsedCount);

            // 3. Safety block without output -> Refund
            var h3 = svcCommitTimeout.TryReserve(1, "User").Handle!;
            svcCommitTimeout.SettleByOutcome(h3, new AiExecutionOutcome(AiExecutionMilestone.ProviderRequestDispatched, false, false, false, true));
            Assert.Equal(0, svcCommitTimeout.GetDaySnapshotForTesting(1, h3.DayKey).UsedCount);

            // 4. Output observed (even if safety blocked after partial output) -> Commit
            var h4 = svcCommitTimeout.TryReserve(1, "User").Handle!;
            svcCommitTimeout.SettleByOutcome(h4, new AiExecutionOutcome(AiExecutionMilestone.ProviderOutputObserved, true, false, false, true));
            Assert.Equal(1, svcCommitTimeout.GetDaySnapshotForTesting(1, h4.DayKey).UsedCount);

            // 5. Post-dispatch timeout/drop with RefundOnPostDispatchTimeout=false -> Commit
            var h5 = svcCommitTimeout.TryReserve(1, "User").Handle!;
            svcCommitTimeout.SettleByOutcome(h5, new AiExecutionOutcome(AiExecutionMilestone.ProviderRequestDispatched, false, true, false, false));
            Assert.Equal(2, svcCommitTimeout.GetDaySnapshotForTesting(1, h5.DayKey).UsedCount);

            // 6. Post-dispatch timeout/drop with RefundOnPostDispatchTimeout=true -> Refund
            var svcRefundTimeout = new UserAiDailyQuotaService(
                new AiResilienceOptions { UserDailyLimit = 20, RefundOnPostDispatchTimeout = true },
                () => nowUtc);
            var h6 = svcRefundTimeout.TryReserve(2, "User").Handle!;
            svcRefundTimeout.SettleByOutcome(h6, new AiExecutionOutcome(AiExecutionMilestone.ProviderRequestDispatched, false, true, false, false));
            Assert.Equal(0, svcRefundTimeout.GetDaySnapshotForTesting(2, h6.DayKey).UsedCount);
        }

        [Fact]
        public void DailyQuota_CacheHitWithoutProviderDispatch_CommitsWithExplicitSuccess()
        {
            var nowUtc = new DateTimeOffset(2026, 12, 18, 5, 0, 0, TimeSpan.Zero);
            var svc = new UserAiDailyQuotaService(new AiResilienceOptions { UserDailyLimit = 5 }, () => nowUtc);

            var res = svc.TryReserve(7, "User");
            Assert.True(res.Allowed);
            Assert.True(svc.SettleByOutcome(res.Handle, AiExecutionOutcome.CacheHitSuccess()));

            var snap = svc.GetDaySnapshotForTesting(7, res.Handle!.DayKey);
            Assert.Equal(1, snap.UsedCount);
            Assert.Equal(0, snap.ActiveReservedCount);
        }
    }
}
