using System;
using System.Collections.Concurrent;

namespace QuizApi.Services
{
    public readonly record struct CircuitPermit(
        bool Allowed,
        AiProviderKind Provider,
        string Model,
        bool IsProviderHalfOpenProbe,
        bool IsModelHalfOpenProbe,
        int? RetryAfterSeconds,
        bool BlockedAtProviderLevel = false);

    public sealed class ProviderHealthTracker
    {
        private sealed class CircuitState
        {
            public readonly object SyncRoot = new();
            public int ConsecutiveFailures;
            public DateTimeOffset? CooldownUntilUtc;
            public bool ProbeInFlight;
            public DateTimeOffset? ProbeDeadlineUtc;

            public void ResetLocked()
            {
                ConsecutiveFailures = 0;
                CooldownUntilUtc = null;
                ProbeInFlight = false;
                ProbeDeadlineUtc = null;
            }
        }

        private readonly AiResilienceOptions _options;
        private readonly Func<DateTimeOffset> _utcClock;

        private readonly ConcurrentDictionary<AiProviderKind, CircuitState> _providerCircuits = new();
        private readonly ConcurrentDictionary<(AiProviderKind Provider, string Model), CircuitState> _modelCircuits = new(new ProviderModelComparer());
        private readonly ConcurrentDictionary<AiProviderKind, string> _fingerprints = new();
        private readonly object _fingerprintSync = new();

        private sealed class ProviderModelComparer : System.Collections.Generic.IEqualityComparer<(AiProviderKind Provider, string Model)>
        {
            public bool Equals((AiProviderKind Provider, string Model) x, (AiProviderKind Provider, string Model) y) =>
                x.Provider == y.Provider && string.Equals(x.Model, y.Model, StringComparison.OrdinalIgnoreCase);

            public int GetHashCode((AiProviderKind Provider, string Model) obj) =>
                HashCode.Combine(obj.Provider, StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Model ?? string.Empty));
        }

        public ProviderHealthTracker(AiResilienceOptions options, Func<DateTimeOffset>? utcClock = null)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _utcClock = utcClock ?? (() => DateTimeOffset.UtcNow);
        }

        public void RegisterCredentialFingerprint(AiProviderKind provider, string? fingerprint)
        {
            if (string.IsNullOrWhiteSpace(fingerprint))
            {
                return;
            }

            var normalized = fingerprint.Trim();
            bool changed = false;

            lock (_fingerprintSync)
            {
                if (_fingerprints.TryGetValue(provider, out var existing))
                {
                    if (!string.Equals(existing, normalized, StringComparison.Ordinal))
                    {
                        _fingerprints[provider] = normalized;
                        changed = true;
                    }
                }
                else
                {
                    _fingerprints[provider] = normalized;
                }
            }

            if (changed)
            {
                ResetProviderLocked(provider);
            }
        }

        public bool IsCircuitOpen(AiProviderKind provider, string? model = null)
        {
            var now = _utcClock();
            if (_providerCircuits.TryGetValue(provider, out var pState))
            {
                lock (pState.SyncRoot)
                {
                    if (pState.CooldownUntilUtc.HasValue && pState.CooldownUntilUtc.Value > now)
                    {
                        return true;
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(model) &&
                _modelCircuits.TryGetValue((provider, model.Trim()), out var mState))
            {
                lock (mState.SyncRoot)
                {
                    if (mState.CooldownUntilUtc.HasValue && mState.CooldownUntilUtc.Value > now)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        public CircuitPermit TryAcquirePermit(AiProviderKind provider, string model)
        {
            var normalizedModel = (model ?? string.Empty).Trim();
            var now = _utcClock();

            var providerState = _providerCircuits.GetOrAdd(provider, _ => new CircuitState());
            var (pAllowed, pProbe, pRetry) = TryAcquireSingleCircuit(providerState, now);
            if (!pAllowed)
            {
                return new CircuitPermit(
                    Allowed: false,
                    Provider: provider,
                    Model: normalizedModel,
                    IsProviderHalfOpenProbe: false,
                    IsModelHalfOpenProbe: false,
                    RetryAfterSeconds: pRetry,
                    BlockedAtProviderLevel: true);
            }

            var modelState = _modelCircuits.GetOrAdd((provider, normalizedModel), _ => new CircuitState());
            var (mAllowed, mProbe, mRetry) = TryAcquireSingleCircuit(modelState, now);
            if (!mAllowed)
            {
                if (pProbe)
                {
                    ReleaseProbe(providerState);
                }

                return new CircuitPermit(
                    Allowed: false,
                    Provider: provider,
                    Model: normalizedModel,
                    IsProviderHalfOpenProbe: false,
                    IsModelHalfOpenProbe: false,
                    RetryAfterSeconds: mRetry,
                    BlockedAtProviderLevel: false);
            }

            return new CircuitPermit(
                Allowed: true,
                Provider: provider,
                Model: normalizedModel,
                IsProviderHalfOpenProbe: pProbe,
                IsModelHalfOpenProbe: mProbe,
                RetryAfterSeconds: null,
                BlockedAtProviderLevel: false);
        }

        public void RecordSuccess(CircuitPermit permit)
        {
            if (!permit.Allowed) return;

            if (_providerCircuits.TryGetValue(permit.Provider, out var pState))
            {
                lock (pState.SyncRoot)
                {
                    pState.ResetLocked();
                }
            }

            if (_modelCircuits.TryGetValue((permit.Provider, permit.Model), out var mState))
            {
                lock (mState.SyncRoot)
                {
                    mState.ResetLocked();
                }
            }
        }

        public void RecordCancelled(CircuitPermit permit)
        {
            if (!permit.Allowed) return;

            if (permit.IsProviderHalfOpenProbe && _providerCircuits.TryGetValue(permit.Provider, out var pState))
            {
                ReleaseProbe(pState);
            }

            if (permit.IsModelHalfOpenProbe && _modelCircuits.TryGetValue((permit.Provider, permit.Model), out var mState))
            {
                ReleaseProbe(mState);
            }
        }

        public void RecordFailure(CircuitPermit permit, GroqApiException ex, bool isProjectRestricted = false)
        {
            if (!permit.Allowed || ex == null) return;

            var now = _utcClock();

            // Client/policy/local-bulkhead errors do not trip provider/model circuit breakers
            if (ex.FailureKind is GroqFailureKind.BadRequest or GroqFailureKind.ContextTooLong or GroqFailureKind.SafetyBlocked or GroqFailureKind.ProviderBusy)
            {
                RecordCancelled(permit);
                return;
            }

            bool restricted = isProjectRestricted || (ex.Data.Contains("IsProjectRestricted") && ex.Data["IsProjectRestricted"] is true);

            var providerState = _providerCircuits.GetOrAdd(permit.Provider, _ => new CircuitState());
            var modelState = _modelCircuits.GetOrAdd((permit.Provider, permit.Model), _ => new CircuitState());

            // 1. AuthError -> immediately open Provider CB (Restricted Cooldown on 403/billing)
            if (ex.FailureKind == GroqFailureKind.AuthError)
            {
                var cooldown = restricted || ex.StatusCode == System.Net.HttpStatusCode.Forbidden
                    ? _options.ProviderCbRestrictedCooldownSeconds
                    : _options.ProviderCbCooldownSeconds;
                OpenCircuit(providerState, now, cooldown);
                if (permit.IsModelHalfOpenProbe) ReleaseProbe(modelState);
                return;
            }

            // 2. RateLimited: ModelRateLimit opens Model CB; Org/Project/Daily/Unknown opens Provider CB
            if (ex.FailureKind == GroqFailureKind.RateLimited)
            {
                if (ex.RateLimitScope == AiRateLimitScope.ModelRateLimit)
                {
                    var modelCooldown = Math.Max(1, ex.RetryAfterSeconds ?? _options.ModelCbCooldownSeconds);
                    OpenCircuit(modelState, now, modelCooldown);
                    if (permit.IsProviderHalfOpenProbe) ReleaseProbe(providerState);
                }
                else
                {
                    var providerCooldown = Math.Max(1, ex.RetryAfterSeconds ?? _options.ProviderCbCooldownSeconds);
                    OpenCircuit(providerState, now, providerCooldown);
                    if (permit.IsModelHalfOpenProbe) ReleaseProbe(modelState);
                }
                return;
            }

            // 3. ModelUnavailable (404) -> immediately open Model CB
            if (ex.FailureKind == GroqFailureKind.ModelUnavailable)
            {
                OpenCircuit(modelState, now, _options.ModelCbCooldownSeconds);
                if (permit.IsProviderHalfOpenProbe) ReleaseProbe(providerState);
                return;
            }

            // 4. UpstreamError (5xx), NetworkError, HttpClientTimeout -> increment consecutive failures (monotonic cooldown!)
            lock (modelState.SyncRoot)
            {
                modelState.ConsecutiveFailures++;
                if (permit.IsModelHalfOpenProbe || modelState.ConsecutiveFailures >= _options.ModelCbFailureThreshold)
                {
                    var candidate = now.AddSeconds(Math.Max(1, _options.ModelCbCooldownSeconds));
                    if (!modelState.CooldownUntilUtc.HasValue || candidate > modelState.CooldownUntilUtc.Value)
                    {
                        modelState.CooldownUntilUtc = candidate;
                    }
                    modelState.ProbeInFlight = false;
                    modelState.ProbeDeadlineUtc = null;
                }
            }

            lock (providerState.SyncRoot)
            {
                providerState.ConsecutiveFailures++;
                if (permit.IsProviderHalfOpenProbe || providerState.ConsecutiveFailures >= _options.ProviderCbFailureThreshold)
                {
                    var candidate = now.AddSeconds(Math.Max(1, _options.ProviderCbCooldownSeconds));
                    if (!providerState.CooldownUntilUtc.HasValue || candidate > providerState.CooldownUntilUtc.Value)
                    {
                        providerState.CooldownUntilUtc = candidate;
                    }
                    providerState.ProbeInFlight = false;
                    providerState.ProbeDeadlineUtc = null;
                }
            }
        }

        private (bool Allowed, bool IsHalfOpenProbe, int? RetryAfterSeconds) TryAcquireSingleCircuit(
            CircuitState state,
            DateTimeOffset now)
        {
            lock (state.SyncRoot)
            {
                if (!state.CooldownUntilUtc.HasValue)
                {
                    return (true, false, null);
                }

                if (now < state.CooldownUntilUtc.Value)
                {
                    var wait = Math.Max(1, (int)Math.Ceiling((state.CooldownUntilUtc.Value - now).TotalSeconds));
                    return (false, false, wait);
                }

                // Cooldown expired -> HalfOpen single-probe gate
                if (state.ProbeInFlight && state.ProbeDeadlineUtc.HasValue && now < state.ProbeDeadlineUtc.Value)
                {
                    var wait = Math.Max(1, (int)Math.Ceiling((state.ProbeDeadlineUtc.Value - now).TotalSeconds));
                    return (false, false, wait);
                }

                state.ProbeInFlight = true;
                state.ProbeDeadlineUtc = now.AddSeconds(Math.Max(1, _options.HalfOpenProbeTimeoutSeconds));
                return (true, true, null);
            }
        }

        private static void OpenCircuit(CircuitState state, DateTimeOffset now, int cooldownSeconds)
        {
            var target = now.AddSeconds(Math.Max(1, cooldownSeconds));
            lock (state.SyncRoot)
            {
                if (!state.CooldownUntilUtc.HasValue || target > state.CooldownUntilUtc.Value)
                {
                    state.CooldownUntilUtc = target;
                }
                state.ProbeInFlight = false;
                state.ProbeDeadlineUtc = null;
            }
        }

        private static void ReleaseProbe(CircuitState state)
        {
            lock (state.SyncRoot)
            {
                state.ProbeInFlight = false;
                state.ProbeDeadlineUtc = null;
            }
        }

        private void ResetProviderLocked(AiProviderKind provider)
        {
            if (_providerCircuits.TryGetValue(provider, out var pState))
            {
                lock (pState.SyncRoot)
                {
                    pState.ResetLocked();
                }
            }

            foreach (var kv in _modelCircuits)
            {
                if (kv.Key.Provider == provider)
                {
                    lock (kv.Value.SyncRoot)
                    {
                        kv.Value.ResetLocked();
                    }
                }
            }
        }
    }
}
