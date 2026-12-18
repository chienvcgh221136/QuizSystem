using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;

namespace QuizApi.Services
{
    public enum GroqQuotaSettlementOutcome
    {
        CompletedWithUsage,
        CompletedWithoutUsage,
        CanceledOrTimedOutAfterSend,
        RateLimited429,
        RejectedBeforeGeneration
    }

    public sealed class GroqQuotaReservationHandle
    {
        private int _settled;
        private int _dispatched;

        public string ReservationId { get; }
        public string Model { get; }
        public int ReservedTokens { get; }
        public DateTimeOffset CreatedAtUtc { get; }
        public DateTimeOffset ExpiresAtUtc { get; }
        public bool HasDispatched => Volatile.Read(ref _dispatched) != 0;

        internal GroqQuotaReservationHandle(
            string reservationId,
            string model,
            int reservedTokens,
            DateTimeOffset createdAtUtc,
            DateTimeOffset expiresAtUtc)
        {
            ReservationId = reservationId;
            Model = model;
            ReservedTokens = reservedTokens;
            CreatedAtUtc = createdAtUtc;
            ExpiresAtUtc = expiresAtUtc;
        }

        public void MarkDispatched() => Volatile.Write(ref _dispatched, 1);

        internal bool TryMarkSettled() => Interlocked.Exchange(ref _settled, 1) == 0;
    }

    public sealed record GroqQuotaReservationResult(
        bool Allowed,
        int GrantedMaxTokens,
        int? RetryAfterSeconds,
        GroqQuotaReservationHandle? Handle);

    /// <summary>
    /// Singleton in-memory theo dõi ngân sách OTPM-only (Output Tokens Per Minute) ở cấp Organization
    /// dùng chung cho mọi model Vision thuộc phạm vi OTPM (qwen/*), kết hợp cooldown riêng theo từng model.
    /// </summary>
    public sealed class GroqQuotaTracker
    {
        public const int DefaultConservativeOtpmLimit = 1000;
        public const int DefaultConservativeVisionCeiling = 900;
        public const int MinViableVisionOutputTokens = 250;
        public static readonly TimeSpan LedgerWindow = TimeSpan.FromSeconds(60);
        public static readonly TimeSpan ReservationTtl = TimeSpan.FromSeconds(150);
        public static readonly TimeSpan DeadTaskThreshold = TimeSpan.FromSeconds(360);
        public static readonly TimeSpan VisionRequestTimeout = TimeSpan.FromSeconds(120);

        private sealed class OrganizationQuotaState
        {
            public readonly object SyncRoot = new();
            public readonly Queue<(DateTimeOffset ExpiresAtUtc, int Tokens)> CompletedLedger = new();
            public readonly Dictionary<string, GroqQuotaReservationHandle> ActiveReservations = new(StringComparer.Ordinal);
            public int KnownOtpmLimit;
            public int ExternalOffset;
            public DateTimeOffset? ExternalOffsetExpiresAtUtc;
            public DateTimeOffset? CooldownUntilUtc;

            public OrganizationQuotaState(int initialLimit)
            {
                KnownOtpmLimit = initialLimit;
            }
        }

        private sealed class ModelQuotaState
        {
            public readonly object SyncRoot = new();
            public DateTimeOffset? CooldownUntilUtc;
        }

        private readonly OrganizationQuotaState _orgState;
        private readonly ConcurrentDictionary<string, ModelQuotaState> _modelStates = new(StringComparer.OrdinalIgnoreCase);
        private readonly Func<DateTimeOffset> _utcNowProvider;

        public GroqQuotaTracker(
            Func<DateTimeOffset>? utcNowProvider = null,
            int visionOtpmLimit = DefaultConservativeOtpmLimit)
        {
            _utcNowProvider = utcNowProvider ?? (() => DateTimeOffset.UtcNow);
            _orgState = new OrganizationQuotaState(visionOtpmLimit > 0 ? visionOtpmLimit : 0);
        }

        public GroqQuotaTracker(AiResilienceOptions options, Func<DateTimeOffset>? utcNowProvider = null)
            : this(utcNowProvider, options?.GroqVisionOtpmLimit ?? DefaultConservativeOtpmLimit)
        {
        }

        public bool IsOtpmLimitKnown
        {
            get
            {
                lock (_orgState.SyncRoot)
                {
                    return _orgState.KnownOtpmLimit > 0;
                }
            }
        }

        public static bool IsOtpmTrackedVisionModel(string? model)
        {
            if (string.IsNullOrWhiteSpace(model)) return false;
            return model.Trim().StartsWith("qwen/", StringComparison.OrdinalIgnoreCase);
        }

        public void RecordModelRateLimit(string model, int retryAfterSeconds)
        {
            if (string.IsNullOrWhiteSpace(model)) return;
            var state = _modelStates.GetOrAdd(model.Trim(), _ => new ModelQuotaState());
            var now = _utcNowProvider();
            var candidate = now.AddSeconds(Math.Max(1, retryAfterSeconds));

            lock (state.SyncRoot)
            {
                if (!state.CooldownUntilUtc.HasValue || candidate > state.CooldownUntilUtc.Value)
                {
                    state.CooldownUntilUtc = candidate;
                }
            }
        }

        public bool IsModelInCooldown(string model, out int retryAfterSeconds)
        {
            retryAfterSeconds = 0;
            if (string.IsNullOrWhiteSpace(model) || !_modelStates.TryGetValue(model.Trim(), out var state))
            {
                return false;
            }

            var now = _utcNowProvider();
            lock (state.SyncRoot)
            {
                if (state.CooldownUntilUtc.HasValue && state.CooldownUntilUtc.Value > now)
                {
                    retryAfterSeconds = Math.Max(1, (int)Math.Ceiling((state.CooldownUntilUtc.Value - now).TotalSeconds));
                    return true;
                }

                state.CooldownUntilUtc = null;
                return false;
            }
        }

        public void RecordOrgRateLimit(int retryAfterSeconds)
        {
            var now = _utcNowProvider();
            var candidate = now.AddSeconds(Math.Max(1, retryAfterSeconds));

            lock (_orgState.SyncRoot)
            {
                if (!_orgState.CooldownUntilUtc.HasValue || candidate > _orgState.CooldownUntilUtc.Value)
                {
                    _orgState.CooldownUntilUtc = candidate;
                }
            }
        }

        public bool IsOrgInCooldown(out int retryAfterSeconds)
        {
            retryAfterSeconds = 0;
            var now = _utcNowProvider();

            lock (_orgState.SyncRoot)
            {
                if (_orgState.CooldownUntilUtc.HasValue && _orgState.CooldownUntilUtc.Value > now)
                {
                    retryAfterSeconds = Math.Max(1, (int)Math.Ceiling((_orgState.CooldownUntilUtc.Value - now).TotalSeconds));
                    return true;
                }

                _orgState.CooldownUntilUtc = null;
                return false;
            }
        }

        public GroqQuotaReservationResult TryReserveVisionBudget(
            string model,
            int requestedCeiling = DefaultConservativeVisionCeiling,
            int minViableTokens = MinViableVisionOutputTokens)
        {
            if (string.IsNullOrWhiteSpace(model))
                throw new ArgumentException("Model name cannot be empty.", nameof(model));

            var normalizedModel = model.Trim();
            if (IsModelInCooldown(normalizedModel, out var modelWait))
            {
                return new GroqQuotaReservationResult(false, 0, modelWait, null);
            }

            int safeCeiling = Math.Clamp(requestedCeiling, 1, DefaultConservativeVisionCeiling);
            int safeMinViable = Math.Clamp(minViableTokens, 1, safeCeiling);
            var now = _utcNowProvider();

            lock (_orgState.SyncRoot)
            {
                PurgeExpiredLocked(_orgState, now);

                if (_orgState.CooldownUntilUtc.HasValue && _orgState.CooldownUntilUtc.Value > now)
                {
                    int waitSeconds = Math.Max(1, (int)Math.Ceiling((_orgState.CooldownUntilUtc.Value - now).TotalSeconds));
                    return new GroqQuotaReservationResult(false, 0, waitSeconds, null);
                }

                // Unknown OTPM limit (<= 0): allow without proactive 1000-token blocking
                if (_orgState.KnownOtpmLimit <= 0)
                {
                    var unknownId = Guid.NewGuid().ToString("N");
                    var unknownHandle = new GroqQuotaReservationHandle(
                        unknownId,
                        normalizedModel,
                        safeCeiling,
                        now,
                        now.Add(ReservationTtl));
                    _orgState.ActiveReservations[unknownId] = unknownHandle;
                    return new GroqQuotaReservationResult(true, safeCeiling, null, unknownHandle);
                }

                int trackedUsed = SumCompletedLocked(_orgState);
                int externalUsed = GetExternalOffsetLocked(_orgState, now);
                int reserved = SumReservedLocked(_orgState);
                int available = Math.Max(0, _orgState.KnownOtpmLimit - trackedUsed - externalUsed - reserved);
                int granted = Math.Min(safeCeiling, available);

                if (granted < safeMinViable)
                {
                    int waitSeconds = EstimateWaitSecondsLocked(_orgState, now);
                    return new GroqQuotaReservationResult(false, 0, waitSeconds, null);
                }

                var reservationId = Guid.NewGuid().ToString("N");
                var handle = new GroqQuotaReservationHandle(
                    reservationId,
                    normalizedModel,
                    granted,
                    now,
                    now.Add(ReservationTtl));

                _orgState.ActiveReservations[reservationId] = handle;
                return new GroqQuotaReservationResult(true, granted, null, handle);
            }
        }

        public void SettleReservation(
            GroqQuotaReservationHandle? handle,
            GroqQuotaSettlementOutcome outcome,
            int? actualCompletionTokens = null,
            int? emittedChars = null,
            int? retryAfterSeconds = null,
            int? reportedLimit = null,
            int? reportedUsed = null)
        {
            if (handle == null || !handle.TryMarkSettled())
                return;

            var now = _utcNowProvider();

            lock (_orgState.SyncRoot)
            {
                PurgeExpiredLocked(_orgState, now);
                // Strictly remove rejected/settled reservation BEFORE reconciling ExternalOffset
                _orgState.ActiveReservations.Remove(handle.ReservationId);

                switch (outcome)
                {
                    case GroqQuotaSettlementOutcome.CompletedWithUsage:
                    {
                        int charged = Math.Max(0, actualCompletionTokens ?? handle.ReservedTokens);
                        if (charged > 0)
                        {
                            _orgState.CompletedLedger.Enqueue((now.Add(LedgerWindow), charged));
                        }
                        break;
                    }
                    case GroqQuotaSettlementOutcome.CompletedWithoutUsage:
                    {
                        int estimatedFromChars = emittedChars.HasValue && emittedChars.Value > 0
                            ? (int)Math.Ceiling(emittedChars.Value / 2.5)
                            : 0;
                        int charged = Math.Max(handle.ReservedTokens, estimatedFromChars);
                        if (charged > 0)
                        {
                            _orgState.CompletedLedger.Enqueue((now.Add(LedgerWindow), charged));
                        }
                        break;
                    }
                    case GroqQuotaSettlementOutcome.CanceledOrTimedOutAfterSend:
                    {
                        int charged = actualCompletionTokens.HasValue && actualCompletionTokens.Value > 0
                            ? actualCompletionTokens.Value
                            : handle.ReservedTokens;
                        if (charged > 0)
                        {
                            _orgState.CompletedLedger.Enqueue((now.Add(LedgerWindow), charged));
                        }
                        break;
                    }
                    case GroqQuotaSettlementOutcome.RateLimited429:
                    {
                        ApplyRateLimitLocked(_orgState, now, retryAfterSeconds, reportedLimit, reportedUsed);
                        break;
                    }
                    case GroqQuotaSettlementOutcome.RejectedBeforeGeneration:
                    default:
                        break;
                }
            }
        }

        public void RecordRateLimit(
            string model,
            int? retryAfterSeconds,
            int? reportedLimit = null,
            int? reportedUsed = null)
        {
            if (string.IsNullOrWhiteSpace(model)) return;
            var now = _utcNowProvider();

            lock (_orgState.SyncRoot)
            {
                PurgeExpiredLocked(_orgState, now);
                ApplyRateLimitLocked(_orgState, now, retryAfterSeconds, reportedLimit, reportedUsed);
            }
        }

        internal (int KnownLimit, int TrackedUsed, int ExternalOffset, int ActiveReserved, DateTimeOffset? CooldownUntilUtc) GetSnapshotForTesting(string model)
        {
            var now = _utcNowProvider();
            lock (_orgState.SyncRoot)
            {
                PurgeExpiredLocked(_orgState, now);
                return (
                    _orgState.KnownOtpmLimit,
                    SumCompletedLocked(_orgState),
                    GetExternalOffsetLocked(_orgState, now),
                    SumReservedLocked(_orgState),
                    _orgState.CooldownUntilUtc);
            }
        }

        private static void ApplyRateLimitLocked(
            OrganizationQuotaState org,
            DateTimeOffset now,
            int? retryAfterSeconds,
            int? reportedLimit,
            int? reportedUsed)
        {
            int waitSeconds = Math.Max(1, retryAfterSeconds ?? 10);
            var candidateCooldown = now.AddSeconds(waitSeconds);
            if (!org.CooldownUntilUtc.HasValue || candidateCooldown > org.CooldownUntilUtc.Value)
            {
                org.CooldownUntilUtc = candidateCooldown;
            }

            if (reportedLimit.HasValue && reportedLimit.Value > 0)
            {
                org.KnownOtpmLimit = reportedLimit.Value;
            }

            if (reportedUsed.HasValue && reportedUsed.Value >= 0)
            {
                int completedLedgerTokens = SumCompletedLocked(org);
                int otherActiveReservedTokens = SumReservedLocked(org);
                int activeExistingExternalOffset = GetExternalOffsetLocked(org, now);

                int computed = Math.Max(0, reportedUsed.Value - completedLedgerTokens - otherActiveReservedTokens);
                int reconciled = Math.Max(activeExistingExternalOffset, computed);
                org.ExternalOffset = reconciled;
                org.ExternalOffsetExpiresAtUtc = reconciled > 0
                    ? now.Add(LedgerWindow)
                    : null;
            }
        }

        private static void PurgeExpiredLocked(OrganizationQuotaState org, DateTimeOffset now)
        {
            while (org.CompletedLedger.Count > 0 && org.CompletedLedger.Peek().ExpiresAtUtc <= now)
            {
                org.CompletedLedger.Dequeue();
            }

            if (org.ActiveReservations.Count > 0)
            {
                List<(string Id, GroqQuotaReservationHandle Handle, bool MoveToLedger)>? expiredEntries = null;
                foreach (var kvp in org.ActiveReservations)
                {
                    var handle = kvp.Value;
                    if (!handle.HasDispatched && handle.ExpiresAtUtc <= now)
                    {
                        expiredEntries ??= new List<(string, GroqQuotaReservationHandle, bool)>();
                        expiredEntries.Add((kvp.Key, handle, false));
                    }
                    else if (handle.HasDispatched && (now - handle.CreatedAtUtc) >= DeadTaskThreshold)
                    {
                        // Abnormal dead-thread fallback (> VisionTotalAiTimeout = 270s)
                        expiredEntries ??= new List<(string, GroqQuotaReservationHandle, bool)>();
                        expiredEntries.Add((kvp.Key, handle, true));
                    }
                }

                if (expiredEntries != null)
                {
                    foreach (var (id, handle, moveToLedger) in expiredEntries)
                    {
                        org.ActiveReservations.Remove(id);
                        if (moveToLedger && handle.TryMarkSettled() && handle.ReservedTokens > 0)
                        {
                            org.CompletedLedger.Enqueue((now.Add(LedgerWindow), handle.ReservedTokens));
                        }
                    }
                }
            }

            if (org.ExternalOffsetExpiresAtUtc.HasValue && org.ExternalOffsetExpiresAtUtc.Value <= now)
            {
                org.ExternalOffset = 0;
                org.ExternalOffsetExpiresAtUtc = null;
            }

            if (org.CooldownUntilUtc.HasValue && org.CooldownUntilUtc.Value <= now)
            {
                org.CooldownUntilUtc = null;
            }
        }

        private static int SumCompletedLocked(OrganizationQuotaState org)
        {
            int total = 0;
            foreach (var entry in org.CompletedLedger)
            {
                total += entry.Tokens;
            }
            return total;
        }

        private static int GetExternalOffsetLocked(OrganizationQuotaState org, DateTimeOffset now)
        {
            return org.ExternalOffsetExpiresAtUtc.HasValue && org.ExternalOffsetExpiresAtUtc.Value > now
                ? org.ExternalOffset
                : 0;
        }

        private static int SumReservedLocked(OrganizationQuotaState org)
        {
            int total = 0;
            foreach (var res in org.ActiveReservations.Values)
            {
                total += res.ReservedTokens;
            }
            return total;
        }

        private static int EstimateWaitSecondsLocked(OrganizationQuotaState org, DateTimeOffset now)
        {
            DateTimeOffset? earliest = null;
            if (org.CompletedLedger.Count > 0)
            {
                earliest = org.CompletedLedger.Peek().ExpiresAtUtc;
            }
            if (org.ExternalOffsetExpiresAtUtc.HasValue && org.ExternalOffsetExpiresAtUtc.Value > now)
            {
                if (!earliest.HasValue || org.ExternalOffsetExpiresAtUtc.Value < earliest.Value)
                {
                    earliest = org.ExternalOffsetExpiresAtUtc.Value;
                }
            }

            if (earliest.HasValue && earliest.Value > now)
            {
                return Math.Clamp((int)Math.Ceiling((earliest.Value - now).TotalSeconds), 1, 60);
            }

            return 5;
        }
    }
}
