using System;
using System.Collections.Concurrent;
using System.Threading;

namespace QuizApi.Services
{
    public enum AiDailyQuotaState
    {
        Reserved,
        Committed,
        Refunded,
        Expired
    }

    public sealed record AiDailyQuotaReservationHandle(
        string ReservationId,
        int UserId,
        string DayKey,
        bool IsUnlimitedBypass,
        DateTimeOffset ExpiresAtUtc);

    public sealed record AiDailyQuotaReserveResult(
        bool Allowed,
        bool CapacitySaturated,
        int DailyLimit,
        int UsedToday,
        int RetryAfterSeconds,
        AiDailyQuotaReservationHandle? Handle,
        bool IsUnlimitedBypass = false);

    public sealed record AiDailyQuotaSnapshot(
        bool Enabled,
        bool IsUnlimitedBypass,
        int DailyLimit,
        int UsedToday,
        int Remaining,
        int RetryAfterSeconds,
        DateTimeOffset ResetsAtVietnam);

    public sealed class UserAiDailyQuotaService
    {
        private static readonly TimeSpan SettledRetention = TimeSpan.FromHours(24);

        private readonly AiResilienceOptions _options;
        private readonly Func<DateTimeOffset>? _utcClock;

        private readonly ConcurrentDictionary<(int UserId, string DayKey), UserDayBucket> _buckets = new();
        private readonly ConcurrentDictionary<string, ReservationRecord> _reservations = new();
        private int _reservationCount;

        private sealed class UserDayBucket
        {
            public object SyncRoot { get; } = new();
            public int CommittedCount;
            public int ActiveReservedCount;
        }

        private sealed class ReservationRecord
        {
            public object SyncRoot { get; } = new();
            public string ReservationId { get; }
            public int UserId { get; }
            public string DayKey { get; }
            public DateTimeOffset ExpiresAtUtc { get; }
            public AiDailyQuotaState State;
            public DateTimeOffset? SettledAtUtc;

            public ReservationRecord(string reservationId, int userId, string dayKey, DateTimeOffset expiresAtUtc)
            {
                ReservationId = reservationId;
                UserId = userId;
                DayKey = dayKey;
                ExpiresAtUtc = expiresAtUtc;
                State = AiDailyQuotaState.Reserved;
            }
        }

        public UserAiDailyQuotaService(AiResilienceOptions options, Func<DateTimeOffset>? utcClock = null)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _utcClock = utcClock;
        }

        private (DateTimeOffset NowUtc, DateTimeOffset NowVn) GetCurrentTimes()
        {
            if (_utcClock != null)
            {
                var utc = _utcClock().ToUniversalTime();
                return (utc, utc.ToOffset(AppTimeHelper.VietnamOffset));
            }

            var vnLocal = AppTimeHelper.NowVietnam();
            var vnOffset = AppTimeHelper.ToVietnamOffset(vnLocal);
            return (vnOffset.ToUniversalTime(), vnOffset);
        }

        public AiDailyQuotaReserveResult TryReserve(int userId, string? role, TimeSpan? reservationTtl = null)
        {
            if (!_options.DailyQuotaEnabled)
            {
                return new AiDailyQuotaReserveResult(
                    Allowed: true,
                    CapacitySaturated: false,
                    DailyLimit: 0,
                    UsedToday: 0,
                    RetryAfterSeconds: 0,
                    Handle: null,
                    IsUnlimitedBypass: true);
            }

            var isAdmin = string.Equals(role, "Admin", StringComparison.OrdinalIgnoreCase);
            var dailyLimit = isAdmin ? _options.AdminDailyLimit : _options.UserDailyLimit;
            if (dailyLimit <= 0)
            {
                return new AiDailyQuotaReserveResult(
                    Allowed: true,
                    CapacitySaturated: false,
                    DailyLimit: 0,
                    UsedToday: 0,
                    RetryAfterSeconds: 0,
                    Handle: null,
                    IsUnlimitedBypass: true);
            }

            var (nowUtc, nowVn) = GetCurrentTimes();
            var dayKey = nowVn.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            var nextMidnightVn = new DateTimeOffset(nowVn.Date.AddDays(1), AppTimeHelper.VietnamOffset);
            var retryAfterSeconds = Math.Max(1, (int)Math.Ceiling((nextMidnightVn - nowVn).TotalSeconds));

            if (!TryAcquireCapacitySlot())
            {
                CleanupExpiredAndOldSettled(forcePruneSettled: true);
                if (!TryAcquireCapacitySlot())
                {
                    var currentSnap = GetDaySnapshotForTesting(userId, dayKey);
                    return new AiDailyQuotaReserveResult(
                        Allowed: false,
                        CapacitySaturated: true,
                        DailyLimit: dailyLimit,
                        UsedToday: currentSnap.UsedCount,
                        RetryAfterSeconds: 5,
                        Handle: null);
                }
            }

            var bucket = _buckets.GetOrAdd((userId, dayKey), _ => new UserDayBucket());
            var reservedInBucket = false;
            var usedAfter = 0;

            for (var pass = 0; pass < 2; pass++)
            {
                lock (bucket.SyncRoot)
                {
                    var used = bucket.CommittedCount + bucket.ActiveReservedCount;
                    if (used < dailyLimit)
                    {
                        bucket.ActiveReservedCount++;
                        usedAfter = used + 1;
                        reservedInBucket = true;
                        break;
                    }

                    usedAfter = used;
                }

                if (pass == 0)
                {
                    // Sweep expired holds outside bucket lock before rejecting
                    var swept = CleanupExpiredAndOldSettled(forcePruneSettled: false);
                    if (swept == 0)
                    {
                        break;
                    }
                }
            }

            if (!reservedInBucket)
            {
                Interlocked.Decrement(ref _reservationCount);
                return new AiDailyQuotaReserveResult(
                    Allowed: false,
                    CapacitySaturated: false,
                    DailyLimit: dailyLimit,
                    UsedToday: usedAfter,
                    RetryAfterSeconds: retryAfterSeconds,
                    Handle: null);
            }

            var ttl = reservationTtl ?? TimeSpan.FromSeconds(_options.StandardReservationTtlSeconds);
            if (ttl <= TimeSpan.Zero)
            {
                ttl = TimeSpan.FromSeconds(_options.StandardReservationTtlSeconds);
            }

            var reservationId = Guid.NewGuid().ToString("N");
            var expiresAtUtc = nowUtc.Add(ttl);
            var record = new ReservationRecord(reservationId, userId, dayKey, expiresAtUtc);
            _reservations[reservationId] = record;

            var handle = new AiDailyQuotaReservationHandle(
                ReservationId: reservationId,
                UserId: userId,
                DayKey: dayKey,
                IsUnlimitedBypass: false,
                ExpiresAtUtc: expiresAtUtc);

            return new AiDailyQuotaReserveResult(
                Allowed: true,
                CapacitySaturated: false,
                DailyLimit: dailyLimit,
                UsedToday: usedAfter,
                RetryAfterSeconds: 0,
                Handle: handle);
        }

        public bool Commit(AiDailyQuotaReservationHandle? handle)
        {
            if (handle == null || handle.IsUnlimitedBypass || string.IsNullOrWhiteSpace(handle.ReservationId))
            {
                return false;
            }

            return Commit(handle.ReservationId);
        }

        public bool Commit(string reservationId)
        {
            if (string.IsNullOrWhiteSpace(reservationId) || !_reservations.TryGetValue(reservationId, out var record))
            {
                return false;
            }

            var (nowUtc, _) = GetCurrentTimes();
            return TryTransition(record, AiDailyQuotaState.Committed, nowUtc);
        }

        public bool Refund(AiDailyQuotaReservationHandle? handle)
        {
            if (handle == null || handle.IsUnlimitedBypass || string.IsNullOrWhiteSpace(handle.ReservationId))
            {
                return false;
            }

            return Refund(handle.ReservationId);
        }

        public bool Refund(string reservationId)
        {
            if (string.IsNullOrWhiteSpace(reservationId) || !_reservations.TryGetValue(reservationId, out var record))
            {
                return false;
            }

            var (nowUtc, _) = GetCurrentTimes();
            return TryTransition(record, AiDailyQuotaState.Refunded, nowUtc);
        }

        public bool SettleByOutcome(AiDailyQuotaReservationHandle? handle, AiExecutionOutcome outcome)
        {
            ArgumentNullException.ThrowIfNull(outcome);

            if (handle == null || handle.IsUnlimitedBypass || string.IsNullOrWhiteSpace(handle.ReservationId))
            {
                return false;
            }

            if (outcome.ProviderOutputObserved || outcome.ExplicitSuccess)
            {
                return Commit(handle);
            }

            if (outcome.IsSafetyBlocked)
            {
                return Refund(handle);
            }

            if (outcome.FinalMilestone == AiExecutionMilestone.ProviderRequestDispatched &&
                outcome.PostDispatchTimeoutOrDrop)
            {
                return _options.RefundOnPostDispatchTimeout ? Refund(handle) : Commit(handle);
            }

            return Refund(handle);
        }

        public int CleanupExpiredAndOldSettled() => CleanupExpiredAndOldSettled(forcePruneSettled: false);

        private int CleanupExpiredAndOldSettled(bool forcePruneSettled)
        {
            var (nowUtc, _) = GetCurrentTimes();
            var affected = 0;

            foreach (var kv in _reservations)
            {
                var record = kv.Value;
                AiDailyQuotaState stateSnapshot;
                DateTimeOffset? settledAtSnapshot;

                lock (record.SyncRoot)
                {
                    stateSnapshot = record.State;
                    settledAtSnapshot = record.SettledAtUtc;
                }

                if (stateSnapshot == AiDailyQuotaState.Reserved)
                {
                    if (nowUtc >= record.ExpiresAtUtc)
                    {
                        if (TryTransition(record, AiDailyQuotaState.Expired, nowUtc))
                        {
                            affected++;
                        }
                    }

                    // Never delete active Reserved entries
                    continue;
                }

                var isOldSettled = settledAtSnapshot.HasValue && (nowUtc - settledAtSnapshot.Value) >= SettledRetention;
                if (forcePruneSettled || isOldSettled)
                {
                    if (_reservations.TryRemove(kv.Key, out _))
                    {
                        Interlocked.Decrement(ref _reservationCount);
                        affected++;
                    }
                }
            }

            return affected;
        }

        public AiDailyQuotaSnapshot GetQuotaSnapshot(int userId, string? role)
        {
            var (_, nowVn) = GetCurrentTimes();
            var nextMidnightVn = new DateTimeOffset(nowVn.Date.AddDays(1), AppTimeHelper.VietnamOffset);
            var retryAfterSeconds = Math.Max(1, (int)Math.Ceiling((nextMidnightVn - nowVn).TotalSeconds));

            if (!_options.DailyQuotaEnabled)
            {
                return new AiDailyQuotaSnapshot(
                    Enabled: false,
                    IsUnlimitedBypass: true,
                    DailyLimit: 0,
                    UsedToday: 0,
                    Remaining: 0,
                    RetryAfterSeconds: retryAfterSeconds,
                    ResetsAtVietnam: nextMidnightVn);
            }

            var isAdmin = string.Equals(role, "Admin", StringComparison.OrdinalIgnoreCase);
            var dailyLimit = isAdmin ? _options.AdminDailyLimit : _options.UserDailyLimit;
            if (dailyLimit <= 0)
            {
                return new AiDailyQuotaSnapshot(
                    Enabled: true,
                    IsUnlimitedBypass: true,
                    DailyLimit: 0,
                    UsedToday: 0,
                    Remaining: 0,
                    RetryAfterSeconds: retryAfterSeconds,
                    ResetsAtVietnam: nextMidnightVn);
            }

            CleanupExpiredAndOldSettled(forcePruneSettled: false);

            var dayKey = nowVn.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            int usedToday = 0;
            if (_buckets.TryGetValue((userId, dayKey), out var bucket))
            {
                lock (bucket.SyncRoot)
                {
                    usedToday = bucket.CommittedCount + bucket.ActiveReservedCount;
                }
            }

            var remaining = Math.Max(0, dailyLimit - usedToday);
            return new AiDailyQuotaSnapshot(
                Enabled: true,
                IsUnlimitedBypass: false,
                DailyLimit: dailyLimit,
                UsedToday: usedToday,
                Remaining: remaining,
                RetryAfterSeconds: retryAfterSeconds,
                ResetsAtVietnam: nextMidnightVn);
        }

        public (int UsedCount, int ActiveReservedCount) GetDaySnapshotForTesting(int userId, string dayKey)
        {
            if (!_buckets.TryGetValue((userId, dayKey), out var bucket))
            {
                return (0, 0);
            }

            lock (bucket.SyncRoot)
            {
                return (bucket.CommittedCount + bucket.ActiveReservedCount, bucket.ActiveReservedCount);
            }
        }

        private bool TryAcquireCapacitySlot()
        {
            var limit = _options.MaxInMemoryReservations;
            while (true)
            {
                var current = Volatile.Read(ref _reservationCount);
                if (current >= limit)
                {
                    return false;
                }

                if (Interlocked.CompareExchange(ref _reservationCount, current + 1, current) == current)
                {
                    return true;
                }
            }
        }

        private bool TryTransition(ReservationRecord record, AiDailyQuotaState targetState, DateTimeOffset nowUtc)
        {
            lock (record.SyncRoot)
            {
                if (record.State != AiDailyQuotaState.Reserved)
                {
                    return false;
                }

                record.State = targetState;
                record.SettledAtUtc = nowUtc;
            }

            // Release record.SyncRoot BEFORE acquiring bucket.SyncRoot (zero nested locks)
            if (_buckets.TryGetValue((record.UserId, record.DayKey), out var bucket))
            {
                lock (bucket.SyncRoot)
                {
                    if (bucket.ActiveReservedCount > 0)
                    {
                        bucket.ActiveReservedCount--;
                    }

                    if (targetState == AiDailyQuotaState.Committed)
                    {
                        bucket.CommittedCount++;
                    }
                }
            }

            return true;
        }
    }
}
