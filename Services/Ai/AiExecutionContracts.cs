using System;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Extensions.Logging;

namespace QuizApi.Services
{
    public enum AiProviderKind
    {
        Groq,
        Gemini
    }

    public enum AiRateLimitScope
    {
        None,
        ModelRateLimit,
        OrganizationRateLimit,
        ProjectRateLimit,
        DailyLimit,
        Unknown
    }

    public enum AiExecutionMilestone
    {
        ReservationCreated = 0,
        ProviderRequestDispatched = 1,
        ProviderOutputObserved = 2
    }

    public enum AiUsageStatus
    {
        Exact,
        Estimated,
        Unknown
    }

    public sealed record AiExecutionOutcome(
        AiExecutionMilestone FinalMilestone,
        bool ProviderOutputObserved,
        bool PostDispatchTimeoutOrDrop,
        bool ExplicitSuccess,
        bool IsSafetyBlocked)
    {
        public static AiExecutionOutcome CacheHitSuccess() =>
            new(
                FinalMilestone: AiExecutionMilestone.ReservationCreated,
                ProviderOutputObserved: false,
                PostDispatchTimeoutOrDrop: false,
                ExplicitSuccess: true,
                IsSafetyBlocked: false);
    }

    public sealed class AiExecutionContext
    {
        private readonly object _syncRoot = new();
        private int _milestone = (int)AiExecutionMilestone.ReservationCreated;
        private int _hasEmittedDeltaToClient;
        private int _providerAttemptCount;
        private int _chunkCount;
        private int _fallbackCount;
        private int _postDispatchTimeoutOrDrop;
        private int _isSafetyBlocked;

        private AiProviderKind? _lastProvider;
        private string? _lastModel;
        private GroqUsageInfo? _lastUsage;
        private AiUsageStatus _usageStatus = AiUsageStatus.Unknown;

        public string CorrelationId { get; }
        public string LogicalRequestId { get; }
        public string? ReservationId { get; }
        public string Feature { get; }
        public DateTimeOffset StartedAtUtc { get; }
        public DateTimeOffset DeadlineUtc { get; }

        public AiExecutionContext(
            string correlationId,
            string logicalRequestId,
            string? reservationId,
            string feature,
            DateTimeOffset deadlineUtc,
            DateTimeOffset? startedAtUtc = null)
        {
            CorrelationId = string.IsNullOrWhiteSpace(correlationId)
                ? Guid.NewGuid().ToString("N")
                : correlationId;
            LogicalRequestId = string.IsNullOrWhiteSpace(logicalRequestId)
                ? Guid.NewGuid().ToString("N")
                : logicalRequestId;
            ReservationId = reservationId;
            Feature = string.IsNullOrWhiteSpace(feature) ? "Unknown" : feature;
            StartedAtUtc = startedAtUtc ?? DateTimeOffset.UtcNow;
            DeadlineUtc = deadlineUtc;
        }

        public bool HasEmittedDeltaToClient => Volatile.Read(ref _hasEmittedDeltaToClient) != 0;

        public bool ProviderOutputObserved =>
            (AiExecutionMilestone)Volatile.Read(ref _milestone) >= AiExecutionMilestone.ProviderOutputObserved;

        public AiExecutionMilestone FinalMilestone => (AiExecutionMilestone)Volatile.Read(ref _milestone);

        public int ProviderAttemptCount => Volatile.Read(ref _providerAttemptCount);
        public int ChunkCount => Volatile.Read(ref _chunkCount);
        public int FallbackCount => Volatile.Read(ref _fallbackCount);
        public bool PostDispatchTimeoutOrDrop => Volatile.Read(ref _postDispatchTimeoutOrDrop) != 0;
        public bool IsSafetyBlocked => Volatile.Read(ref _isSafetyBlocked) != 0;

        public AiProviderKind? LastProvider
        {
            get { lock (_syncRoot) { return _lastProvider; } }
        }

        public string? LastModel
        {
            get { lock (_syncRoot) { return _lastModel; } }
        }

        public GroqUsageInfo? LastUsage
        {
            get { lock (_syncRoot) { return _lastUsage; } }
        }

        public AiUsageStatus UsageStatus
        {
            get { lock (_syncRoot) { return _usageStatus; } }
        }

        public TimeSpan GetRemainingBudget(DateTimeOffset? utcNow = null)
        {
            var now = utcNow ?? DateTimeOffset.UtcNow;
            var remaining = DeadlineUtc - now;
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }

        public void RecordDispatched()
        {
            AdvanceMilestone(AiExecutionMilestone.ProviderRequestDispatched);
        }

        public void RecordOutputObserved()
        {
            AdvanceMilestone(AiExecutionMilestone.ProviderOutputObserved);
        }

        public void RecordEmittedDeltaToClient()
        {
            Volatile.Write(ref _hasEmittedDeltaToClient, 1);
            AdvanceMilestone(AiExecutionMilestone.ProviderOutputObserved);
        }

        public int IncrementProviderAttempt() => Interlocked.Increment(ref _providerAttemptCount);

        public bool TryConsumeProviderAttempt(int maxAttempts)
        {
            if (maxAttempts <= 0)
            {
                return false;
            }

            while (true)
            {
                var current = Volatile.Read(ref _providerAttemptCount);
                if (current >= maxAttempts)
                {
                    return false;
                }

                if (Interlocked.CompareExchange(ref _providerAttemptCount, current + 1, current) == current)
                {
                    return true;
                }
            }
        }

        public int IncrementChunkCount() => Interlocked.Increment(ref _chunkCount);

        public int IncrementFallback() => Interlocked.Increment(ref _fallbackCount);

        public void SetProviderModel(AiProviderKind provider, string model)
        {
            lock (_syncRoot)
            {
                _lastProvider = provider;
                _lastModel = model;
            }
        }

        public void SetUsage(GroqUsageInfo? usage, AiUsageStatus status)
        {
            lock (_syncRoot)
            {
                if (status == AiUsageStatus.Unknown || usage == null)
                {
                    if (_lastUsage == null)
                    {
                        _usageStatus = AiUsageStatus.Unknown;
                    }
                    return;
                }

                if (_lastUsage == null)
                {
                    _lastUsage = usage;
                    _usageStatus = status;
                }
                else
                {
                    _lastUsage = new GroqUsageInfo(
                        PromptTokens: _lastUsage.PromptTokens + usage.PromptTokens,
                        CompletionTokens: _lastUsage.CompletionTokens + usage.CompletionTokens,
                        TotalTokens: _lastUsage.TotalTokens + usage.TotalTokens,
                        ReasoningTokens: (_lastUsage.ReasoningTokens ?? 0) + (usage.ReasoningTokens ?? 0));
                    if (status == AiUsageStatus.Estimated)
                    {
                        _usageStatus = AiUsageStatus.Estimated;
                    }
                }
            }
        }

        public void MarkPostDispatchTimeoutOrDrop()
        {
            AdvanceMilestone(AiExecutionMilestone.ProviderRequestDispatched);
            Volatile.Write(ref _postDispatchTimeoutOrDrop, 1);
        }

        public void MarkSafetyBlocked()
        {
            Volatile.Write(ref _isSafetyBlocked, 1);
        }

        public AiExecutionOutcome ToOutcome(bool explicitSuccess = false)
        {
            var milestone = FinalMilestone;
            return new AiExecutionOutcome(
                FinalMilestone: milestone,
                ProviderOutputObserved: milestone >= AiExecutionMilestone.ProviderOutputObserved,
                PostDispatchTimeoutOrDrop: PostDispatchTimeoutOrDrop,
                ExplicitSuccess: explicitSuccess,
                IsSafetyBlocked: IsSafetyBlocked);
        }

        private void AdvanceMilestone(AiExecutionMilestone target)
        {
            var targetInt = (int)target;
            while (true)
            {
                var current = Volatile.Read(ref _milestone);
                if (current >= targetInt)
                {
                    return;
                }

                if (Interlocked.CompareExchange(ref _milestone, targetInt, current) == current)
                {
                    return;
                }
            }
        }
    }

    public static class AiExecutionScope
    {
        private static readonly AsyncLocal<AiExecutionContext?> CurrentContext = new();

        public static AiExecutionContext? Current => CurrentContext.Value;

        public static IDisposable Begin(AiExecutionContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            var prior = CurrentContext.Value;
            CurrentContext.Value = context;
            return new ScopeLease(prior);
        }

        private sealed class ScopeLease : IDisposable
        {
            private readonly AiExecutionContext? _prior;
            private int _disposed;

            public ScopeLease(AiExecutionContext? prior)
            {
                _prior = prior;
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                {
                    return;
                }

                CurrentContext.Value = _prior;
            }
        }
    }

    public interface IVisionBatchingPolicy
    {
        bool RequiresConservativeVisionBatching { get; }
        int MaxVisionImagesPerRequest { get; }
    }

    public sealed record AiUsageLogEntry(
        string CorrelationId,
        string LogicalRequestId,
        string? ReservationId,
        string UserIdHash,
        string Feature,
        AiProviderKind? Provider,
        string? Model,
        int ProviderAttemptCount,
        int ChunkCount,
        AiUsageStatus UsageStatus,
        int? PromptTokens,
        int? CompletionTokens,
        DateTimeOffset StartedAtUtc,
        DateTimeOffset CompletedAtUtc,
        long DurationMs,
        int FallbackCount,
        string CacheStatus,
        string Outcome,
        string? FailureReason);

    public interface IAiUsageLogger
    {
        void Log(AiUsageLogEntry entry);
        string ComputeUserIdHash(int userId);
        string NormalizeCorrelationId(string? incoming);
    }

    public sealed class StructuredAiUsageLogger : IAiUsageLogger
    {
        private static readonly Regex ValidCorrelationIdRegex =
            new("^[A-Za-z0-9\\-_\\.]{1,64}$", RegexOptions.Compiled);

        private readonly ILogger<StructuredAiUsageLogger> _logger;
        private readonly byte[] _hmacSecret;

        public StructuredAiUsageLogger(
            ILogger<StructuredAiUsageLogger> logger,
            AiResilienceOptions options)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            ArgumentNullException.ThrowIfNull(options);

            if (!string.IsNullOrWhiteSpace(options.LogHashSecret))
            {
                _hmacSecret = Encoding.UTF8.GetBytes(options.LogHashSecret.Trim());
            }
            else
            {
                _hmacSecret = RandomNumberGenerator.GetBytes(32);
            }
        }

        public string ComputeUserIdHash(int userId)
        {
            var payload = Encoding.UTF8.GetBytes(userId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            var hash = HMACSHA256.HashData(_hmacSecret, payload);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        public string NormalizeCorrelationId(string? incoming)
        {
            if (!string.IsNullOrWhiteSpace(incoming))
            {
                var trimmed = incoming.Trim();
                if (ValidCorrelationIdRegex.IsMatch(trimmed))
                {
                    return trimmed;
                }
            }

            return Guid.NewGuid().ToString("N");
        }

        public void Log(AiUsageLogEntry entry)
        {
            ArgumentNullException.ThrowIfNull(entry);

            int? promptTokens = entry.UsageStatus == AiUsageStatus.Unknown ? null : entry.PromptTokens;
            int? completionTokens = entry.UsageStatus == AiUsageStatus.Unknown ? null : entry.CompletionTokens;

            _logger.LogInformation(
                "AIUsage CorrelationId={CorrelationId} LogicalRequestId={LogicalRequestId} ReservationId={ReservationId} UserIdHash={UserIdHash} Feature={Feature} Provider={Provider} Model={Model} ProviderAttemptCount={ProviderAttemptCount} ChunkCount={ChunkCount} UsageStatus={UsageStatus} PromptTokens={PromptTokens} CompletionTokens={CompletionTokens} StartedAtUtc={StartedAtUtc} CompletedAtUtc={CompletedAtUtc} DurationMs={DurationMs} FallbackCount={FallbackCount} CacheStatus={CacheStatus} Outcome={Outcome} FailureReason={FailureReason}",
                entry.CorrelationId,
                entry.LogicalRequestId,
                entry.ReservationId,
                entry.UserIdHash,
                entry.Feature,
                entry.Provider?.ToString() ?? "None",
                entry.Model ?? "None",
                entry.ProviderAttemptCount,
                entry.ChunkCount,
                entry.UsageStatus.ToString(),
                promptTokens,
                completionTokens,
                entry.StartedAtUtc,
                entry.CompletedAtUtc,
                entry.DurationMs,
                entry.FallbackCount,
                entry.CacheStatus,
                entry.Outcome,
                entry.FailureReason ?? string.Empty);
        }
    }
}
