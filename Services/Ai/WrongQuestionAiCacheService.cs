using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;

namespace QuizApi.Services
{
    public enum SingleFlightState
    {
        Open,
        Completing,
        Completed
    }

    public sealed record WrongQuestionAiCacheEntry(
        string Answer,
        string? FinishReason,
        string ModelUsed,
        int Utf8ByteCount,
        bool IsTruncated = false);

    public sealed record SingleFlightExecutionOutcome(
        bool Success,
        GroqCompletionResult? Completion,
        AskAiOutcome? ErrorOutcome,
        AiExecutionOutcome QuotaOutcome,
        bool Cacheable);

    public sealed record SingleFlightTelemetry(
        AiProviderKind? Provider,
        string? Model,
        GroqUsageInfo? Usage,
        AiUsageStatus UsageStatus,
        int ProviderAttemptCount,
        int FallbackCount);

    public sealed record SingleFlightCallResult(
        bool Success,
        GroqCompletionResult? Completion,
        AskAiOutcome? ErrorOutcome,
        bool WasCacheHit,
        bool WasSharedWaiter,
        SingleFlightTelemetry? Telemetry = null);

    public sealed class WrongQuestionAiCacheService : IDisposable
    {
        private readonly AiResilienceOptions _options;
        private readonly UserAiDailyQuotaService? _dailyQuota;
        private readonly MemoryCache _cache;
        private readonly ConcurrentDictionary<string, FlightEntry> _activeFlights = new(StringComparer.Ordinal);

        private int _cachedEntryCount;
        private long _estimatedCachedBytes;
        private int _disposed;

        private sealed class FlightEntry
        {
            public readonly object SyncRoot = new();
            public string CacheKey { get; }
            public CancellationTokenSource FlightCts { get; }
            public TaskCompletionSource<SingleFlightCallResult> CompletionSource { get; }
            public SingleFlightState State = SingleFlightState.Open;
            public int ActiveParticipants;
            public readonly List<AiDailyQuotaReservationHandle> PendingReservations = new();

            public FlightEntry(string cacheKey, TimeSpan flightTimeout, AiDailyQuotaReservationHandle? initialReservation)
            {
                CacheKey = cacheKey;
                FlightCts = new CancellationTokenSource(flightTimeout);
                CompletionSource = new TaskCompletionSource<SingleFlightCallResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                ActiveParticipants = 1;
                if (initialReservation != null && !initialReservation.IsUnlimitedBypass)
                {
                    PendingReservations.Add(initialReservation);
                }
            }
        }

        public WrongQuestionAiCacheService(
            AiResilienceOptions options,
            UserAiDailyQuotaService? dailyQuota = null)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _dailyQuota = dailyQuota;
            _cache = new MemoryCache(new MemoryCacheOptions
            {
                SizeLimit = Math.Max(1, options.CacheMaxEntries)
            });
        }

        public int CachedEntryCount => Math.Max(0, Volatile.Read(ref _cachedEntryCount));
        public long EstimatedCachedBytes => Math.Max(0, Volatile.Read(ref _estimatedCachedBytes));

        public string BuildCacheKey(
            int questionId,
            string mode,
            int promptVersion,
            string canonicalPayloadJson,
            string? normalizedImageUrl,
            int maxTokens,
            string? reasoningEffort,
            IReadOnlyList<(string MimeType, byte[] DecodedBytes)>? images = null)
        {
            var imageDigests = new List<object>();
            if (images != null)
            {
                foreach (var (mime, bytes) in images)
                {
                    var digest = Convert.ToHexString(SHA256.HashData(bytes ?? Array.Empty<byte>())).ToLowerInvariant();
                    imageDigests.Add(new { mime = (mime ?? string.Empty).Trim().ToLowerInvariant(), sha256 = digest });
                }
            }

            var keyMaterial = JsonSerializer.Serialize(new
            {
                questionId,
                mode = (mode ?? string.Empty).Trim().ToLowerInvariant(),
                promptVersion,
                canonicalPayloadJson = canonicalPayloadJson ?? string.Empty,
                imageUrl = string.IsNullOrWhiteSpace(normalizedImageUrl) ? null : normalizedImageUrl.Trim(),
                maxTokens,
                reasoningEffort = string.IsNullOrWhiteSpace(reasoningEffort) ? null : reasoningEffort.Trim().ToLowerInvariant(),
                images = imageDigests
            });

            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(keyMaterial))).ToLowerInvariant();
        }

        public bool TryGet(string cacheKey, out WrongQuestionAiCacheEntry? entry)
        {
            entry = null;
            if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(cacheKey))
            {
                return false;
            }

            if (_cache.TryGetValue(cacheKey, out WrongQuestionAiCacheEntry? cached) && cached != null)
            {
                entry = cached;
                return true;
            }

            return false;
        }

        public bool TrySet(string cacheKey, WrongQuestionAiCacheEntry entry)
        {
            if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(cacheKey) || entry == null)
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(entry.Answer) || entry.Answer.Length > _options.CacheMaxAnswerChars)
            {
                return false;
            }

            try
            {
                var serialized = JsonSerializer.Serialize(entry);
                var utf8Bytes = Encoding.UTF8.GetByteCount(serialized);
                if (utf8Bytes > _options.CacheMaxEntryBytes)
                {
                    return false;
                }

                var stored = entry with { Utf8ByteCount = utf8Bytes };
                var entryOptions = new MemoryCacheEntryOptions
                {
                    Size = 1,
                    AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(Math.Max(1, _options.CacheAbsoluteHours)),
                    SlidingExpiration = TimeSpan.FromHours(Math.Max(1, _options.CacheSlidingHours))
                };

                entryOptions.RegisterPostEvictionCallback((_, value, _, _) =>
                {
                    if (value is WrongQuestionAiCacheEntry evicted)
                    {
                        Interlocked.Decrement(ref _cachedEntryCount);
                        Interlocked.Add(ref _estimatedCachedBytes, -evicted.Utf8ByteCount);
                    }
                });

                _cache.Set(cacheKey, stored, entryOptions);
                Interlocked.Increment(ref _cachedEntryCount);
                Interlocked.Add(ref _estimatedCachedBytes, utf8Bytes);
                return true;
            }
            catch
            {
                // Cache write errors must never fail the request or re-invoke AI
                return false;
            }
        }

        public async Task<SingleFlightCallResult> ExecuteSingleFlightAsync(
            string cacheKey,
            AiDailyQuotaReservationHandle? reservation,
            TimeSpan flightTimeout,
            Func<AiExecutionContext, CancellationToken, Task<SingleFlightExecutionOutcome>> leaderExecuteAsync,
            CancellationToken callerCt)
        {
            ArgumentNullException.ThrowIfNull(leaderExecuteAsync);

            bool attachedOrSettled = false;
            try
            {
                while (true)
                {
                    callerCt.ThrowIfCancellationRequested();

                    if (TryGet(cacheKey, out var cached) && cached != null)
                    {
                        _dailyQuota?.SettleByOutcome(reservation, AiExecutionOutcome.CacheHitSuccess());
                        attachedOrSettled = true;
                        return new SingleFlightCallResult(
                            Success: true,
                            Completion: new GroqCompletionResult(
                                Content: cached.Answer,
                                Status: cached.IsTruncated ? GroqCompletionStatus.Truncated : GroqCompletionStatus.Complete,
                                FinishReason: cached.FinishReason,
                                ReceivedDone: !cached.IsTruncated,
                                ModelUsed: cached.ModelUsed,
                                Usage: null),
                            ErrorOutcome: null,
                            WasCacheHit: true,
                            WasSharedWaiter: false);
                    }

                    if (_activeFlights.TryGetValue(cacheKey, out var existingEntry))
                    {
                        bool joined = false;
                        lock (existingEntry.SyncRoot)
                        {
                            if (existingEntry.State == SingleFlightState.Open)
                            {
                                existingEntry.ActiveParticipants++;
                                if (reservation != null && !reservation.IsUnlimitedBypass)
                                {
                                    existingEntry.PendingReservations.Add(reservation);
                                }
                                joined = true;
                                attachedOrSettled = true;
                            }
                        }

                        if (joined)
                        {
                            return await WaitForFlightAsync(existingEntry, isLeader: false, callerCt);
                        }

                        // Entry is Completing or Completed -> loop back to check cache or create fresh Open flight
                        await Task.Yield();
                        continue;
                    }

                    var newEntry = new FlightEntry(cacheKey, flightTimeout, reservation);
                    if (_activeFlights.TryAdd(cacheKey, newEntry))
                    {
                        attachedOrSettled = true;
                        _ = RunLeaderAsync(newEntry, flightTimeout, leaderExecuteAsync);
                        return await WaitForFlightAsync(newEntry, isLeader: true, callerCt);
                    }

                    newEntry.FlightCts.Dispose();
                }
            }
            finally
            {
                // If cancelled or failed BEFORE attaching to a FlightEntry or settling on cache hit, refund immediately (zero leak)
                if (!attachedOrSettled && reservation != null)
                {
                    _dailyQuota?.Refund(reservation);
                }
            }
        }

        private async Task<SingleFlightCallResult> WaitForFlightAsync(
            FlightEntry entry,
            bool isLeader,
            CancellationToken callerCt)
        {
            try
            {
                var result = await entry.CompletionSource.Task.WaitAsync(callerCt);
                if (!isLeader && !result.WasCacheHit)
                {
                    return result with { WasSharedWaiter = true };
                }
                return result;
            }
            catch (OperationCanceledException) when (callerCt.IsCancellationRequested)
            {
                OnParticipantCancelled(entry);
                throw;
            }
        }

        private void OnParticipantCancelled(FlightEntry entry)
        {
            bool shouldCancelFlight = false;
            lock (entry.SyncRoot)
            {
                if (entry.State != SingleFlightState.Open)
                {
                    return;
                }

                entry.ActiveParticipants--;
                // DO NOT settle caller's reservation here — it stays Reserved in PendingReservations until FinalizeAndSettle
                if (entry.ActiveParticipants <= 0)
                {
                    _activeFlights.TryRemove(new KeyValuePair<string, FlightEntry>(entry.CacheKey, entry));
                    shouldCancelFlight = true;
                }
            }

            if (shouldCancelFlight)
            {
                try
                {
                    entry.FlightCts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        private async Task RunLeaderAsync(
            FlightEntry entry,
            TimeSpan flightTimeout,
            Func<AiExecutionContext, CancellationToken, Task<SingleFlightExecutionOutcome>> leaderExecuteAsync)
        {
            var nowUtc = DateTimeOffset.UtcNow;
            var flightContext = new AiExecutionContext(
                correlationId: Guid.NewGuid().ToString("N"),
                logicalRequestId: Guid.NewGuid().ToString("N"),
                reservationId: null,
                feature: "WrongQuestionsSingleFlight",
                deadlineUtc: nowUtc.Add(flightTimeout),
                startedAtUtc: nowUtc);

            try
            {
                // Double-check cache before invoking AI
                if (TryGet(entry.CacheKey, out var cached) && cached != null)
                {
                    var cacheResult = new SingleFlightCallResult(
                        Success: true,
                        Completion: new GroqCompletionResult(
                            Content: cached.Answer,
                            Status: cached.IsTruncated ? GroqCompletionStatus.Truncated : GroqCompletionStatus.Complete,
                            FinishReason: cached.FinishReason,
                            ReceivedDone: !cached.IsTruncated,
                            ModelUsed: cached.ModelUsed,
                            Usage: null),
                        ErrorOutcome: null,
                        WasCacheHit: true,
                        WasSharedWaiter: false);
                    FinalizeAndSettle(entry, cacheResult, AiExecutionOutcome.CacheHitSuccess());
                    return;
                }

                SingleFlightExecutionOutcome executionOutcome;
                using (AiExecutionScope.Begin(flightContext))
                {
                    executionOutcome = await leaderExecuteAsync(flightContext, entry.FlightCts.Token);
                }

                if (executionOutcome.Success &&
                    executionOutcome.Completion != null &&
                    executionOutcome.Cacheable &&
                    !string.IsNullOrWhiteSpace(executionOutcome.Completion.Content) &&
                    !executionOutcome.Completion.IsSafetyBlocked &&
                    executionOutcome.Completion.Status == GroqCompletionStatus.Complete)
                {
                    var trimmed = executionOutcome.Completion.Content.Trim();
                    TrySet(entry.CacheKey, new WrongQuestionAiCacheEntry(
                        Answer: trimmed,
                        FinishReason: executionOutcome.Completion.FinishReason,
                        ModelUsed: executionOutcome.Completion.ModelUsed,
                        Utf8ByteCount: Encoding.UTF8.GetByteCount(trimmed),
                        IsTruncated: false));
                }

                var callResult = new SingleFlightCallResult(
                    Success: executionOutcome.Success,
                    Completion: executionOutcome.Completion,
                    ErrorOutcome: executionOutcome.ErrorOutcome,
                    WasCacheHit: false,
                    WasSharedWaiter: false,
                    Telemetry: new SingleFlightTelemetry(
                        flightContext.LastProvider,
                        flightContext.LastModel,
                        flightContext.LastUsage,
                        flightContext.UsageStatus,
                        flightContext.ProviderAttemptCount,
                        flightContext.FallbackCount));

                FinalizeAndSettle(entry, callResult, executionOutcome.QuotaOutcome);
            }
            catch (OperationCanceledException)
            {
                var outcome = flightContext.ToOutcome(explicitSuccess: false);
                var cancelResult = new SingleFlightCallResult(
                    Success: false,
                    Completion: null,
                    ErrorOutcome: AskAiOutcome.Error(504, "UPSTREAM_TIMEOUT", "Dịch vụ gia sư AI phản hồi quá thời gian cho phép. Vui lòng thử lại sau."),
                    WasCacheHit: false,
                    WasSharedWaiter: false);
                FinalizeAndSettle(entry, cancelResult, outcome);
            }
            catch (Exception)
            {
                var outcome = flightContext.ToOutcome(explicitSuccess: false);
                var errorResult = new SingleFlightCallResult(
                    Success: false,
                    Completion: null,
                    ErrorOutcome: AskAiOutcome.Error(503, "AI_SERVICE_UNAVAILABLE", "Dịch vụ gia sư AI đang tạm thời gián đoạn. Vui lòng thử lại sau."),
                    WasCacheHit: false,
                    WasSharedWaiter: false);
                FinalizeAndSettle(entry, errorResult, outcome);
            }
        }

        private void FinalizeAndSettle(
            FlightEntry entry,
            SingleFlightCallResult result,
            AiExecutionOutcome finalOutcome)
        {
            List<AiDailyQuotaReservationHandle> reservationsToSettle;
            lock (entry.SyncRoot)
            {
                if (entry.State != SingleFlightState.Open)
                {
                    return;
                }

                entry.State = SingleFlightState.Completing;
                _activeFlights.TryRemove(new KeyValuePair<string, FlightEntry>(entry.CacheKey, entry));
                reservationsToSettle = entry.PendingReservations.ToList();
            }

            if (_dailyQuota != null)
            {
                foreach (var handle in reservationsToSettle)
                {
                    _dailyQuota.SettleByOutcome(handle, finalOutcome);
                }
            }

            lock (entry.SyncRoot)
            {
                entry.State = SingleFlightState.Completed;
            }

            entry.CompletionSource.TrySetResult(result);

            try
            {
                entry.FlightCts.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            foreach (var kv in _activeFlights)
            {
                try
                {
                    kv.Value.FlightCts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }

            _cache.Dispose();
        }
    }
}
