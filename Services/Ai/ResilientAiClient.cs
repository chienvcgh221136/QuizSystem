using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using QuizApi.Models;

namespace QuizApi.Services
{
    public sealed class ResilientAiClient : IGroqChatClient, IGroqVisionClient, IGroqTutorClient, IVisionBatchingPolicy
    {
        private readonly GroqService _groqService;
        private readonly GeminiFallbackService _geminiService;
        private readonly ProviderHealthTracker _healthTracker;
        private readonly AiResilienceOptions _options;
        private readonly Func<int, TimeSpan> _retryDelayProvider;

        public ResilientAiClient(
            GroqService groqService,
            GeminiFallbackService geminiService,
            ProviderHealthTracker healthTracker,
            AiResilienceOptions options,
            IAiUsageLogger? usageLogger = null,
            Func<int, TimeSpan>? retryDelayProvider = null)
        {
            _groqService = groqService ?? throw new ArgumentNullException(nameof(groqService));
            _geminiService = geminiService ?? throw new ArgumentNullException(nameof(geminiService));
            _healthTracker = healthTracker ?? throw new ArgumentNullException(nameof(healthTracker));
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _retryDelayProvider = retryDelayProvider ?? DefaultRetryDelay;

            _healthTracker.RegisterCredentialFingerprint(AiProviderKind.Groq, _groqService.CredentialFingerprint);
            if (_geminiService.IsEnabled)
            {
                _healthTracker.RegisterCredentialFingerprint(AiProviderKind.Gemini, _geminiService.CredentialFingerprint);
            }
        }

        public bool RequiresConservativeVisionBatching =>
            _options.GroqVisionOtpmLimit > 0 &&
            GroqQuotaTracker.IsOtpmTrackedVisionModel(_groqService.ActiveVisionModel) &&
            !_healthTracker.IsCircuitOpen(AiProviderKind.Groq) &&
            !_healthTracker.IsCircuitOpen(AiProviderKind.Groq, _groqService.ActiveVisionModel);

        public int MaxVisionImagesPerRequest
        {
            get
            {
                var groqVisionAvailable =
                    !_healthTracker.IsCircuitOpen(AiProviderKind.Groq) &&
                    !_healthTracker.IsCircuitOpen(AiProviderKind.Groq, _groqService.ActiveVisionModel);

                if (!groqVisionAvailable && _geminiService.IsEnabled)
                {
                    return _options.GeminiMaxVisionImagesPerRequest;
                }

                return _options.GroqMaxVisionImagesPerRequest;
            }
        }

        public async Task<string> ChatAsync(
            string systemPrompt,
            List<ChatMessage> history,
            string userMessage,
            int? maxTokens = null,
            CancellationToken cancellationToken = default)
        {
            var result = await ChatDetailedAsync(
                systemPrompt,
                history,
                userMessage,
                maxTokens.HasValue ? new GroqRequestOptions(MaxTokens: maxTokens.Value) : null,
                cancellationToken);
            return result.Content;
        }

        public Task<GroqCompletionResult> ChatDetailedAsync(
            string systemPrompt,
            List<ChatMessage> history,
            string userMessage,
            GroqRequestOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var routingPreference = options?.RoutingPreference ?? AiRoutingPreference.Default;
            var plan = BuildCandidatePlan(isVision: false, routingPreference);
            return ExecuteNonStreamPlanAsync(
                plan,
                isVision: false,
                routingPreference: routingPreference,
                maxLocalAttempts: _options.MaxSingleTurnProviderAttempts,
                invokeAsync: (provider, model, ct) => provider == AiProviderKind.Groq
                    ? _groqService.ChatWithSpecificModelAsync(model, systemPrompt, history, userMessage, options, ct)
                    : _geminiService.ChatWithModelAsync(model, systemPrompt, history, userMessage, options, ct),
                cancellationToken);
        }

        public async Task<string> ChatWithVisionAsync(
            string systemPrompt,
            List<string> base64JpegImages,
            CancellationToken cancellationToken = default)
        {
            var result = await ChatWithVisionDetailedAsync(systemPrompt, base64JpegImages, options: null, cancellationToken);
            return result.Content;
        }

        public Task<GroqCompletionResult> ChatWithVisionDetailedAsync(
            string systemPrompt,
            List<string> base64JpegImages,
            GroqRequestOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var routingPreference = options?.RoutingPreference ?? AiRoutingPreference.Default;
            var plan = BuildCandidatePlan(isVision: true, routingPreference);
            return ExecuteNonStreamPlanAsync(
                plan,
                isVision: true,
                routingPreference: routingPreference,
                maxLocalAttempts: _options.MaxChunkProviderAttempts,
                invokeAsync: (provider, model, ct) => provider == AiProviderKind.Groq
                    ? _groqService.ChatWithVisionSpecificModelAsync(model, systemPrompt, base64JpegImages, options, ct)
                    : _geminiService.ChatWithVisionModelAsync(model, systemPrompt, base64JpegImages, options, ct),
                cancellationToken);
        }

        public async IAsyncEnumerable<string> StreamChatAsync(
            string systemPrompt,
            List<ChatMessage> history,
            string userMessage,
            int? maxTokens = null,
            string? imageDataUrl = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var options = maxTokens.HasValue ? new GroqRequestOptions(MaxTokens: maxTokens.Value) : null;
            await foreach (var evt in StreamChatEventsAsync(
                systemPrompt,
                history,
                userMessage,
                options,
                imageDataUrl,
                cancellationToken))
            {
                if (evt.Type == GroqStreamEventType.Delta && !string.IsNullOrEmpty(evt.DeltaContent))
                {
                    yield return evt.DeltaContent;
                }
            }
        }

        public async IAsyncEnumerable<GroqStreamEvent> StreamChatEventsAsync(
            string systemPrompt,
            List<ChatMessage> history,
            string userMessage,
            GroqRequestOptions? options = null,
            string? imageDataUrl = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            bool isVision = !string.IsNullOrWhiteSpace(imageDataUrl);
            var routingPreference = options?.RoutingPreference ?? AiRoutingPreference.Default;
            var plan = BuildCandidatePlan(isVision, routingPreference);
            var execContext = AiExecutionScope.Current;

            int localAttempts = 0;
            int maxAttempts = _options.MaxSingleTurnProviderAttempts;
            GroqApiException? lastException = null;
            GroqCompletionResult? lastTruncated = null;
            var skippedProviders = new HashSet<AiProviderKind>();
            bool hasTriedAnyModel = false;

            foreach (var (provider, model) in plan)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (skippedProviders.Contains(provider)) continue;
                if (HasExceededDeadline(execContext)) break;
                if (localAttempts >= maxAttempts) break;

                var maxRetries = Math.Max(0, _options.MaxRetryPerProviderAttempt);
                for (int retry = 0; retry <= maxRetries; retry++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (HasExceededDeadline(execContext)) break;
                    if (localAttempts >= maxAttempts) break;

                    var permit = _healthTracker.TryAcquirePermit(provider, model);
                    if (!permit.Allowed)
                    {
                        if (permit.BlockedAtProviderLevel)
                        {
                            skippedProviders.Add(provider);
                        }
                        lastException ??= new GroqApiException(
                            HttpStatusCode.ServiceUnavailable,
                            GroqFailureKind.RateLimited,
                            "AI_CIRCUIT_OPEN",
                            $"Circuit breaker đang mở cho {provider}/{model}.",
                            retryAfterSeconds: permit.RetryAfterSeconds ?? 15);
                        break;
                    }

                    if (hasTriedAnyModel)
                    {
                        execContext?.IncrementFallback();
                    }
                    hasTriedAnyModel = true;

                    localAttempts++;
                    execContext?.IncrementProviderAttempt();

                    bool emittedAnyDeltaThisAttempt = false;
                    bool permitSettled = false;
                    var streamedSoFar = new StringBuilder();
                    GroqCompletionResult? completedResult = null;
                    GroqApiException? attemptException = null;

                    using var attemptCts = CreateDeadlineLinkedCts(execContext, cancellationToken);
                    var stream = provider == AiProviderKind.Groq
                        ? _groqService.StreamChatWithSpecificModelAsync(model, systemPrompt, history, userMessage, options, imageDataUrl, attemptCts.Token)
                        : _geminiService.StreamChatWithModelAsync(model, systemPrompt, history, userMessage, options, imageDataUrl, attemptCts.Token);

                    var enumerator = stream.GetAsyncEnumerator(attemptCts.Token);
                    try
                    {
                        while (true)
                        {
                            bool moved;
                            try
                            {
                                moved = await enumerator.MoveNextAsync();
                            }
                            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                            {
                                _healthTracker.RecordCancelled(permit);
                                permitSettled = true;
                                throw;
                            }
                            catch (OperationCanceledException ex)
                            {
                                attemptException = new GroqApiException(
                                    HttpStatusCode.GatewayTimeout,
                                    GroqFailureKind.HttpClientTimeout,
                                    "UPSTREAM_TIMEOUT",
                                    $"Stream tới {provider}/{model} vượt quá giới hạn thời gian.",
                                    innerException: ex,
                                    postDispatchUncertain: true);
                                break;
                            }
                            catch (GroqApiException ex)
                            {
                                attemptException = ex;
                                break;
                            }

                            if (!moved) break;

                            var evt = enumerator.Current;
                            if (evt.Type == GroqStreamEventType.Delta && !string.IsNullOrEmpty(evt.DeltaContent))
                            {
                                emittedAnyDeltaThisAttempt = true;
                                streamedSoFar.Append(evt.DeltaContent);
                                yield return evt;
                            }
                            else if (evt.Type == GroqStreamEventType.Completed && evt.Completion != null)
                            {
                                completedResult = evt.Completion;
                            }
                        }

                        // Use authoritative HasEmittedDeltaToClient when AiExecutionContext is active; fall back to local flag only when no scope exists
                        bool clientAlreadySawDelta = execContext != null
                            ? execContext.HasEmittedDeltaToClient
                            : emittedAnyDeltaThisAttempt;

                        if (attemptException != null)
                        {
                            _healthTracker.RecordFailure(permit, attemptException);
                            permitSettled = true;
                            lastException = attemptException;

                            // NEVER fallback or retry once any delta was emitted to client!
                            if (clientAlreadySawDelta)
                            {
                                yield return GroqStreamEvent.Completed(new GroqCompletionResult(
                                    Content: streamedSoFar.ToString(),
                                    Status: GroqCompletionStatus.Interrupted,
                                    FinishReason: null,
                                    ReceivedDone: false,
                                    ModelUsed: model,
                                    Usage: null));
                                yield break;
                            }

                            if (IsNonFallbackTerminal(attemptException))
                            {
                                throw attemptException;
                            }

                            // Discard any buffered pre-emit deltas before retrying or falling back
                            if (emittedAnyDeltaThisAttempt)
                            {
                                yield return GroqStreamEvent.ResetBuffer();
                            }

                            if (ShouldSkipProviderOnError(attemptException))
                            {
                                skippedProviders.Add(provider);
                                break;
                            }

                            if (IsTransientRetryable(attemptException) && retry < maxRetries && localAttempts < maxAttempts && !HasExceededDeadline(execContext))
                            {
                                await DelayWithBudgetAsync(retry, execContext, cancellationToken);
                                continue;
                            }

                            break;
                        }

                        if (completedResult != null)
                        {
                            _healthTracker.RecordSuccess(permit);
                            permitSettled = true;

                            if (completedResult.IsSafetyBlocked ||
                                completedResult.Status == GroqCompletionStatus.Complete ||
                                clientAlreadySawDelta)
                            {
                                yield return GroqStreamEvent.Completed(completedResult);
                                yield break;
                            }

                            // Pre-emit empty/truncated stream -> discard old buffer and allow fallback
                            if (emittedAnyDeltaThisAttempt)
                            {
                                yield return GroqStreamEvent.ResetBuffer();
                            }
                            lastTruncated = completedResult;
                            break;
                        }

                        // Stream ended cleanly with no Completed event
                        _healthTracker.RecordSuccess(permit);
                        permitSettled = true;
                        if (clientAlreadySawDelta)
                        {
                            yield return GroqStreamEvent.Completed(new GroqCompletionResult(
                                Content: streamedSoFar.ToString(),
                                Status: GroqCompletionStatus.Interrupted,
                                FinishReason: null,
                                ReceivedDone: false,
                                ModelUsed: model,
                                Usage: null));
                            yield break;
                        }

                        if (emittedAnyDeltaThisAttempt)
                        {
                            yield return GroqStreamEvent.ResetBuffer();
                        }
                        break;
                    }
                    finally
                    {
                        if (!permitSettled)
                        {
                            _healthTracker.RecordCancelled(permit);
                        }
                        await enumerator.DisposeAsync();
                    }
                }
            }

            if (lastTruncated != null)
            {
                yield return GroqStreamEvent.Completed(lastTruncated);
                yield break;
            }

            throw lastException ?? BuildEmptyPlanOrUnavailableException(routingPreference);
        }

        private async Task<GroqCompletionResult> ExecuteNonStreamPlanAsync(
            List<(AiProviderKind Provider, string Model)> plan,
            bool isVision,
            AiRoutingPreference routingPreference,
            int maxLocalAttempts,
            Func<AiProviderKind, string, CancellationToken, Task<GroqCompletionResult>> invokeAsync,
            CancellationToken cancellationToken)
        {
            var execContext = AiExecutionScope.Current;
            int localAttempts = 0;
            GroqApiException? lastException = null;
            GroqCompletionResult? lastTruncatedOrEmpty = null;
            var skippedProviders = new HashSet<AiProviderKind>();
            bool hasTriedAnyModel = false;

            foreach (var (provider, model) in plan)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (skippedProviders.Contains(provider)) continue;
                if (HasExceededDeadline(execContext)) break;
                if (localAttempts >= maxLocalAttempts) break;

                var maxRetries = Math.Max(0, _options.MaxRetryPerProviderAttempt);
                for (int retry = 0; retry <= maxRetries; retry++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (HasExceededDeadline(execContext)) break;
                    if (localAttempts >= maxLocalAttempts) break;

                    var permit = _healthTracker.TryAcquirePermit(provider, model);
                    if (!permit.Allowed)
                    {
                        if (permit.BlockedAtProviderLevel)
                        {
                            skippedProviders.Add(provider);
                        }
                        lastException ??= new GroqApiException(
                            HttpStatusCode.ServiceUnavailable,
                            GroqFailureKind.RateLimited,
                            "AI_CIRCUIT_OPEN",
                            $"Circuit breaker đang mở cho {provider}/{model}.",
                            retryAfterSeconds: permit.RetryAfterSeconds ?? 15);
                        break;
                    }

                    // Enforce per-logical-request total attempt cap on Vision
                    if (isVision && execContext != null)
                    {
                        if (!execContext.TryConsumeProviderAttempt(_options.MaxTotalVisionProviderAttempts))
                        {
                            _healthTracker.RecordCancelled(permit);
                            lastException ??= new GroqApiException(
                                HttpStatusCode.ServiceUnavailable,
                                GroqFailureKind.RateLimited,
                                "AI_ATTEMPT_BUDGET_EXHAUSTED",
                                "Đã chạm trần tổng số lần thử AI cho yêu cầu Vision này.");
                            goto ExitLoops;
                        }
                    }
                    else
                    {
                        execContext?.IncrementProviderAttempt();
                    }

                    if (hasTriedAnyModel)
                    {
                        execContext?.IncrementFallback();
                    }
                    hasTriedAnyModel = true;
                    localAttempts++;

                    try
                    {
                        using var attemptCts = CreateDeadlineLinkedCts(execContext, cancellationToken);
                        var result = await invokeAsync(provider, model, attemptCts.Token);
                        _healthTracker.RecordSuccess(permit);

                        if (result.IsSafetyBlocked)
                        {
                            return result;
                        }

                        if (result.Status == GroqCompletionStatus.Complete)
                        {
                            return result;
                        }

                        // Pre-emit Truncated/Interrupted: discard old buffer & try next model/provider while ProviderOutputObserved remains preserved
                        if (!(execContext?.HasEmittedDeltaToClient ?? false))
                        {
                            lastTruncatedOrEmpty = result;
                            break;
                        }

                        return result;
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        _healthTracker.RecordCancelled(permit);
                        throw;
                    }
                    catch (OperationCanceledException ex)
                    {
                        var timeoutEx = new GroqApiException(
                            HttpStatusCode.GatewayTimeout,
                            GroqFailureKind.HttpClientTimeout,
                            "UPSTREAM_TIMEOUT",
                            $"Yêu cầu tới {provider}/{model} vượt quá thời gian ngân sách.",
                            innerException: ex,
                            postDispatchUncertain: true);
                        _healthTracker.RecordFailure(permit, timeoutEx);
                        lastException = timeoutEx;
                        if (HasExceededDeadline(execContext))
                        {
                            goto ExitLoops;
                        }
                        break;
                    }
                    catch (GroqApiException ex)
                    {
                        _healthTracker.RecordFailure(permit, ex);
                        lastException = ex;

                        if (IsNonFallbackTerminal(ex))
                        {
                            throw;
                        }

                        if (ShouldSkipProviderOnError(ex))
                        {
                            skippedProviders.Add(provider);
                            break;
                        }

                        if (IsTransientRetryable(ex) && retry < maxRetries && localAttempts < maxLocalAttempts && !HasExceededDeadline(execContext))
                        {
                            await DelayWithBudgetAsync(retry, execContext, cancellationToken);
                            continue;
                        }

                        break;
                    }
                }
            }

        ExitLoops:
            if (lastTruncatedOrEmpty != null)
            {
                return lastTruncatedOrEmpty;
            }

            throw lastException ?? BuildEmptyPlanOrUnavailableException(routingPreference);
        }

        private GroqApiException BuildEmptyPlanOrUnavailableException(AiRoutingPreference routingPreference)
        {
            if (routingPreference == AiRoutingPreference.GeminiOnly && !_geminiService.IsEnabled)
            {
                return new GroqApiException(
                    HttpStatusCode.ServiceUnavailable,
                    GroqFailureKind.AuthError,
                    "GEMINI_DISABLED",
                    "Gemini Vision hiện chưa được cấu hình (thiếu GEMINI_API_KEY).");
            }

            return new GroqApiException(
                HttpStatusCode.ServiceUnavailable,
                GroqFailureKind.UpstreamError,
                "AI_SERVICE_UNAVAILABLE",
                routingPreference == AiRoutingPreference.GeminiOnly
                    ? "Dịch vụ Gemini AI hiện không khả dụng."
                    : "Tất cả nhà cung cấp AI (Groq & Gemini) hiện đều không khả dụng.");
        }

        private List<(AiProviderKind Provider, string Model)> BuildCandidatePlan(
            bool isVision,
            AiRoutingPreference routingPreference = AiRoutingPreference.Default)
        {
            var plan = new List<(AiProviderKind, string)>();
            var groqModels = isVision ? _groqService.VisionCandidateModels : _groqService.TextCandidateModels;
            var geminiModels = isVision ? _geminiService.VisionCandidateModels : _geminiService.TextCandidateModels;

            if (routingPreference == AiRoutingPreference.GeminiOnly)
            {
                if (_geminiService.IsEnabled)
                {
                    foreach (var m in geminiModels)
                    {
                        plan.Add((AiProviderKind.Gemini, m));
                    }
                }
                var geminiCap = Math.Max(1, _options.MaxModelsPerChunk);
                return plan.Count > geminiCap ? plan.Take(geminiCap).ToList() : plan;
            }

            if (routingPreference == AiRoutingPreference.GeminiFirst)
            {
                if (_geminiService.IsEnabled)
                {
                    foreach (var m in geminiModels)
                    {
                        plan.Add((AiProviderKind.Gemini, m));
                    }
                }
                foreach (var m in groqModels)
                {
                    plan.Add((AiProviderKind.Groq, m));
                }
                var firstCap = Math.Max(1, _options.MaxModelsPerChunk);
                return plan.Count > firstCap ? plan.Take(firstCap).ToList() : plan;
            }

            foreach (var m in groqModels)
            {
                plan.Add((AiProviderKind.Groq, m));
            }

            if (_geminiService.IsEnabled)
            {
                foreach (var m in geminiModels)
                {
                    plan.Add((AiProviderKind.Gemini, m));
                }
            }

            var cap = Math.Max(1, _options.MaxModelsPerChunk);
            if (plan.Count > cap)
            {
                // Preserve at least 1 Gemini fallback model when capping
                var trimmed = plan.Take(cap).ToList();
                if (_geminiService.IsEnabled && trimmed.All(p => p.Item1 == AiProviderKind.Groq))
                {
                    var firstGemini = plan.FirstOrDefault(p => p.Item1 == AiProviderKind.Gemini);
                    if (!string.IsNullOrEmpty(firstGemini.Item2))
                    {
                        trimmed[trimmed.Count - 1] = firstGemini;
                    }
                }
                return trimmed;
            }

            return plan;
        }

        private static bool IsNonFallbackTerminal(GroqApiException ex) =>
            ex.FailureKind is GroqFailureKind.BadRequest or GroqFailureKind.ContextTooLong or GroqFailureKind.SafetyBlocked;

        private static bool ShouldSkipProviderOnError(GroqApiException ex)
        {
            if (ex.FailureKind is GroqFailureKind.AuthError or GroqFailureKind.ProviderBusy)
            {
                return true;
            }

            if (ex.FailureKind == GroqFailureKind.RateLimited &&
                ex.RateLimitScope != AiRateLimitScope.ModelRateLimit)
            {
                return true;
            }

            return false;
        }

        private static bool IsTransientRetryable(GroqApiException ex) =>
            ex.FailureKind is GroqFailureKind.UpstreamError or GroqFailureKind.NetworkError or GroqFailureKind.HttpClientTimeout;

        private static bool HasExceededDeadline(AiExecutionContext? ctx) =>
            ctx != null && ctx.GetRemainingBudget() <= TimeSpan.Zero;

        private static CancellationTokenSource CreateDeadlineLinkedCts(AiExecutionContext? ctx, CancellationToken callerCt)
        {
            if (ctx == null)
            {
                return CancellationTokenSource.CreateLinkedTokenSource(callerCt);
            }

            var remaining = ctx.GetRemainingBudget();
            var cts = CancellationTokenSource.CreateLinkedTokenSource(callerCt);
            if (remaining <= TimeSpan.Zero)
            {
                cts.Cancel();
            }
            else
            {
                cts.CancelAfter(remaining);
            }
            return cts;
        }

        private async Task DelayWithBudgetAsync(int retryIndex, AiExecutionContext? ctx, CancellationToken ct)
        {
            var delay = _retryDelayProvider(retryIndex);
            if (delay <= TimeSpan.Zero) return;

            if (ctx != null)
            {
                var remaining = ctx.GetRemainingBudget();
                if (remaining <= TimeSpan.Zero) return;
                if (delay > remaining) delay = remaining;
            }

            await Task.Delay(delay, ct);
        }

        private static TimeSpan DefaultRetryDelay(int retryIndex)
        {
            var jitterMs = Random.Shared.Next(250, 701);
            return TimeSpan.FromMilliseconds(jitterMs);
        }
    }
}
