using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using QuizApi.Models;

namespace QuizApi.Services
{
    public interface IGroqChatClient
    {
        Task<string> ChatAsync(
            string systemPrompt,
            List<ChatMessage> history,
            string userMessage,
            int? maxTokens = null,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Gọi chat completion có trả về đầy đủ trạng thái kết thúc (Complete/Truncated/Interrupted), finish_reason và usage.
        /// LƯU Ý: Default interface bridge bên dưới CHỈ là lớp tương thích giả lập cho các test fake cũ,
        /// KHÔNG đại diện cho xác minh thực tế finish_reason từ Groq API. Mọi caller production bắt buộc dùng method này.
        /// </summary>
        async Task<GroqCompletionResult> ChatDetailedAsync(
            string systemPrompt,
            List<ChatMessage> history,
            string userMessage,
            GroqRequestOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var content = await ChatAsync(
                systemPrompt,
                history,
                userMessage,
                options?.MaxTokens,
                cancellationToken);
            return new GroqCompletionResult(
                content ?? string.Empty,
                GroqCompletionStatus.Complete,
                "stop",
                ReceivedDone: true,
                ModelUsed: "legacy-bridge",
                Usage: null);
        }
    }

    public interface IGroqVisionClient
    {
        Task<string> ChatWithVisionAsync(
            string systemPrompt,
            List<string> base64JpegImages,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Gọi Vision completion có kiểm soát OTPM reservation và trả về đầy đủ finish_reason/status/usage.
        /// LƯU Ý: Default interface bridge CHỈ là lớp tương thích giả lập cho các test fake cũ.
        /// </summary>
        async Task<GroqCompletionResult> ChatWithVisionDetailedAsync(
            string systemPrompt,
            List<string> base64JpegImages,
            GroqRequestOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var content = await ChatWithVisionAsync(systemPrompt, base64JpegImages, cancellationToken);
            return new GroqCompletionResult(
                content ?? string.Empty,
                GroqCompletionStatus.Complete,
                "stop",
                ReceivedDone: true,
                ModelUsed: "legacy-bridge",
                Usage: null);
        }
    }

    public interface IGroqTutorClient
    {
        IAsyncEnumerable<string> StreamChatAsync(
            string systemPrompt,
            List<ChatMessage> history,
            string userMessage,
            int? maxTokens = null,
            string? imageDataUrl = null,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Stream sự kiện có cấu trúc (Delta + Completed với Complete/Truncated/Interrupted, finish_reason, [DONE], usage).
        /// LƯU Ý: Default interface bridge CHỈ là lớp tương thích giả lập cho các test fake cũ,
        /// KHÔNG đại diện cho xác minh thực tế finish_reason/[DONE].
        /// </summary>
        async IAsyncEnumerable<GroqStreamEvent> StreamChatEventsAsync(
            string systemPrompt,
            List<ChatMessage> history,
            string userMessage,
            GroqRequestOptions? options = null,
            string? imageDataUrl = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var sb = new StringBuilder();
            await foreach (var delta in StreamChatAsync(
                systemPrompt,
                history,
                userMessage,
                options?.MaxTokens,
                imageDataUrl,
                cancellationToken))
            {
                if (!string.IsNullOrEmpty(delta))
                {
                    sb.Append(delta);
                    yield return GroqStreamEvent.Delta(delta);
                }
            }

            yield return GroqStreamEvent.Completed(new GroqCompletionResult(
                sb.ToString(),
                GroqCompletionStatus.Complete,
                "stop",
                ReceivedDone: true,
                ModelUsed: "legacy-bridge",
                Usage: null));
        }
    }

    public class GroqService : IGroqChatClient, IGroqVisionClient, IGroqTutorClient
    {
        private readonly HttpClient _httpClient;
        private readonly GroqQuotaTracker _quotaTracker;
        private readonly string _apiKey;
        private readonly string _model;
        private readonly string _visionModel;
        private readonly IReadOnlyList<string> _textCandidateModels;
        private readonly IReadOnlyList<string> _visionCandidateModels;

        private const string GroqApiUrl = "https://api.groq.com/openai/v1/chat/completions";

        private static readonly Regex RetryInSecondsRegex = new(
            @"try\s+again\s+in\s+(?:(\d+)m)?([0-9]+(?:\.[0-9]+)?)s",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex ResetDurationRegex = new(
            @"^(?:(\d+)m)?([0-9]+(?:\.[0-9]+)?)s$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex LimitUsedRegex = new(
            @"Limit\s+(\d+)\s*,\s*Used\s+(\d+)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public string ActiveTextModel => _model;
        public string ActiveVisionModel => _visionModel;
        public string CredentialFingerprint { get; }
        public IReadOnlyList<string> TextCandidateModels => _textCandidateModels;
        public IReadOnlyList<string> VisionCandidateModels => _visionCandidateModels;
        public GroqQuotaTracker QuotaTracker => _quotaTracker;

        public GroqService(
            HttpClient httpClient,
            IConfiguration configuration,
            GroqQuotaTracker? quotaTracker = null,
            AiResilienceOptions? resilienceOptions = null)
        {
            _httpClient = httpClient;
            var opts = resilienceOptions ?? AiResilienceOptions.FromConfiguration(configuration);
            _quotaTracker = quotaTracker ?? new GroqQuotaTracker(opts);
            _apiKey = Environment.GetEnvironmentVariable("GROQ_API_KEY") ?? configuration["GroqSettings:ApiKey"] ?? string.Empty;
            _model = opts.GroqTextModel;
            _visionModel = opts.GroqVisionModel;

            var textList = new List<string> { _model };
            textList.AddRange(opts.GroqTextFallbackModels);
            _textCandidateModels = textList;

            var visionList = new List<string> { _visionModel };
            visionList.AddRange(opts.GroqVisionFallbackModels);
            _visionCandidateModels = visionList;

            if (string.IsNullOrEmpty(_apiKey))
            {
                throw new InvalidOperationException("GROQ_API_KEY environment variable hoặc GroqSettings:ApiKey trong appsettings.json chưa được cấu hình!");
            }

            CredentialFingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_apiKey))).ToLowerInvariant();
        }

        /// <summary>
        /// Chỉ truyền reasoning_effort tương thích theo họ model (căn cứ Task 0):
        /// - openai/gpt-oss-*: chỉ hỗ trợ low|medium|high (truyền none sẽ bị 400).
        /// - qwen/*: mặc định đã tắt reasoning; không truyền low/medium/high để tránh kích hoạt reasoning đốt OTPM.
        /// - model khác (llama-*): không gửi trường reasoning_effort.
        /// </summary>
        internal static string? ResolveEffectiveReasoningEffort(string model, string? requestedEffort)
        {
            if (string.IsNullOrWhiteSpace(model) || string.IsNullOrWhiteSpace(requestedEffort))
                return null;

            var normalizedModel = model.Trim();
            var normalizedEffort = requestedEffort.Trim().ToLowerInvariant();

            if (normalizedModel.StartsWith("openai/gpt-oss-", StringComparison.OrdinalIgnoreCase))
            {
                return normalizedEffort is "low" or "medium" or "high" ? normalizedEffort : null;
            }

            if (normalizedModel.StartsWith("qwen/", StringComparison.OrdinalIgnoreCase))
            {
                return normalizedEffort == "none" ? "none" : null;
            }

            return null;
        }

        public async Task<string> ChatAsync(string userMessage)
        {
            var result = await ChatDetailedAsync(
                systemPrompt: string.Empty,
                history: new List<ChatMessage>(),
                userMessage: userMessage,
                options: null,
                cancellationToken: default);
            return result.Content;
        }

        public Task<string> ChatAsync(string systemPrompt, List<ChatMessage> history, string userMessage)
        {
            return ChatAsync(systemPrompt, history, userMessage, maxTokens: null, cancellationToken: default);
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

        public async Task<GroqCompletionResult> ChatDetailedAsync(
            string systemPrompt,
            List<ChatMessage> history,
            string userMessage,
            GroqRequestOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            GroqApiException? lastRecoverable = null;
            foreach (var candidateModel in _textCandidateModels)
            {
                if (_quotaTracker.IsModelInCooldown(candidateModel, out var modelWait))
                {
                    lastRecoverable = new GroqApiException(
                        HttpStatusCode.TooManyRequests,
                        GroqFailureKind.RateLimited,
                        "RATE_LIMITED",
                        $"Groq model '{candidateModel}' đang tạm cooldown ({modelWait}s).",
                        retryAfterSeconds: modelWait,
                        rateLimitScope: AiRateLimitScope.ModelRateLimit);
                    continue;
                }

                try
                {
                    return await ChatWithSpecificModelAsync(candidateModel, systemPrompt, history, userMessage, options, cancellationToken);
                }
                catch (GroqApiException ex) when (CanIntraGroqFallback(ex))
                {
                    lastRecoverable = ex;
                }
            }

            throw lastRecoverable ?? new GroqApiException(
                HttpStatusCode.NotFound,
                GroqFailureKind.ModelUnavailable,
                "MODEL_UNAVAILABLE",
                "Không tìm thấy model Groq Text khả dụng.");
        }

        internal async Task<GroqCompletionResult> ChatWithSpecificModelAsync(
            string targetModel,
            string systemPrompt,
            List<ChatMessage> history,
            string userMessage,
            GroqRequestOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var messagesList = new List<object>();
            if (!string.IsNullOrEmpty(systemPrompt))
            {
                messagesList.Add(new { role = "system", content = systemPrompt });
            }

            if (history != null)
            {
                foreach (var msg in history)
                {
                    if (!string.IsNullOrEmpty(msg.UserMessage))
                        messagesList.Add(new { role = "user", content = msg.UserMessage });
                    if (!string.IsNullOrEmpty(msg.AiResponse))
                        messagesList.Add(new { role = "assistant", content = msg.AiResponse });
                }
            }

            messagesList.Add(new { role = "user", content = userMessage });

            var payload = BuildRequestPayload(
                targetModel,
                messagesList,
                options?.MaxTokens,
                options?.ReasoningEffort,
                options?.IncludeReasoning,
                stream: false);

            return await SendNonStreamRequestAsync(targetModel, payload, reservation: null, cancellationToken);
        }

        private List<string> BuildVisionCandidateModels(bool allowTextOnlyModelFallback = false)
        {
            var candidates = new List<string>(_visionCandidateModels);
            if (allowTextOnlyModelFallback && !string.IsNullOrWhiteSpace(_model)
                && !candidates.Contains(_model, StringComparer.OrdinalIgnoreCase))
            {
                candidates.Add(_model);
            }

            return candidates;
        }

        internal static bool CanIntraGroqFallback(GroqApiException ex)
        {
            if (ex.FailureKind == GroqFailureKind.ModelUnavailable)
            {
                return true;
            }

            return ex.FailureKind == GroqFailureKind.RateLimited &&
                   ex.RateLimitScope == AiRateLimitScope.ModelRateLimit;
        }

        private static bool IsModelNotFoundError(string message)
        {
            if (string.IsNullOrEmpty(message)) return false;
            return message.Contains("model_not_found", StringComparison.OrdinalIgnoreCase)
                || message.Contains("does not exist or you do not have access", StringComparison.OrdinalIgnoreCase)
                || message.Contains("NotFound", StringComparison.OrdinalIgnoreCase);
        }

        public async Task<string> ChatWithVisionAsync(
            string systemPrompt,
            List<string> base64JpegImages,
            CancellationToken cancellationToken = default)
        {
            var result = await ChatWithVisionDetailedAsync(systemPrompt, base64JpegImages, options: null, cancellationToken);
            return result.Content;
        }

        public async Task<GroqCompletionResult> ChatWithVisionDetailedAsync(
            string systemPrompt,
            List<string> base64JpegImages,
            GroqRequestOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var candidates = BuildVisionCandidateModels(allowTextOnlyModelFallback: base64JpegImages.Count == 0);
            GroqApiException? lastRecoverable = null;

            foreach (var candidateModel in candidates)
            {
                try
                {
                    return await ChatWithVisionSpecificModelAsync(candidateModel, systemPrompt, base64JpegImages, options, cancellationToken);
                }
                catch (GroqApiException ex) when (CanIntraGroqFallback(ex))
                {
                    lastRecoverable = ex;
                }
            }

            throw lastRecoverable ?? new GroqApiException(
                HttpStatusCode.NotFound,
                GroqFailureKind.ModelUnavailable,
                "MODEL_UNAVAILABLE",
                "Không tìm thấy model Groq Vision khả dụng.");
        }

        internal async Task<GroqCompletionResult> ChatWithVisionSpecificModelAsync(
            string candidateModel,
            string systemPrompt,
            List<string> base64JpegImages,
            GroqRequestOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var contentItems = new List<object>
            {
                new { type = "text", text = systemPrompt }
            };

            foreach (var base64 in base64JpegImages)
            {
                var imageUrl = base64.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
                    ? base64
                    : $"data:image/jpeg;base64,{base64}";
                contentItems.Add(new
                {
                    type = "image_url",
                    image_url = new { url = imageUrl }
                });
            }

            var messagesList = new List<object>
            {
                new { role = "user", content = contentItems.ToArray() }
            };

            GroqQuotaReservationHandle? reservation = null;
            int? effectiveMaxTokens = options?.MaxTokens;
            CancellationTokenSource? visionTimeoutCts = null;
            CancellationTokenSource? linkedCts = null;

            try
            {
                CancellationToken effectiveCt = cancellationToken;

                if (GroqQuotaTracker.IsOtpmTrackedVisionModel(candidateModel))
                {
                    int requestedCeiling = options?.MaxTokens is > 0
                        ? Math.Min(options.MaxTokens.Value, GroqQuotaTracker.DefaultConservativeVisionCeiling)
                        : GroqQuotaTracker.DefaultConservativeVisionCeiling;

                    var reserveResult = _quotaTracker.TryReserveVisionBudget(candidateModel, requestedCeiling);
                    if (!reserveResult.Allowed)
                    {
                        throw new GroqApiException(
                            HttpStatusCode.TooManyRequests,
                            GroqFailureKind.RateLimited,
                            "RATE_LIMITED",
                            $"Groq Vision OTPM đang tạm hết ngân sách cho model '{candidateModel}'. Vui lòng thử lại sau {reserveResult.RetryAfterSeconds ?? 5} giây.",
                            retryAfterSeconds: reserveResult.RetryAfterSeconds ?? 5,
                            rateLimitScope: AiRateLimitScope.OrganizationRateLimit);
                    }

                    reservation = reserveResult.Handle;
                    effectiveMaxTokens = reserveResult.GrantedMaxTokens;

                    visionTimeoutCts = new CancellationTokenSource(GroqQuotaTracker.VisionRequestTimeout);
                    linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, visionTimeoutCts.Token);
                    effectiveCt = linkedCts.Token;
                }
                else
                {
                    effectiveMaxTokens ??= 4000;
                }

                var payload = BuildRequestPayload(
                    candidateModel,
                    messagesList,
                    effectiveMaxTokens,
                    options?.ReasoningEffort,
                    options?.IncludeReasoning,
                    stream: false);

                return await SendNonStreamRequestAsync(
                    candidateModel,
                    payload,
                    reservation,
                    effectiveCt,
                    callerCt: cancellationToken,
                    internalVisionTimeoutCt: visionTimeoutCts?.Token ?? CancellationToken.None);
            }
            finally
            {
                linkedCts?.Dispose();
                visionTimeoutCts?.Dispose();
            }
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
            bool hasImage = !string.IsNullOrWhiteSpace(imageDataUrl);
            var candidateModels = hasImage
                ? BuildVisionCandidateModels()
                : new List<string>(_textCandidateModels);

            await foreach (var evt in StreamChatWithCandidateModelsAsync(
                candidateModels,
                systemPrompt,
                history,
                userMessage,
                options,
                imageDataUrl,
                cancellationToken))
            {
                yield return evt;
            }
        }

        internal IAsyncEnumerable<GroqStreamEvent> StreamChatWithSpecificModelAsync(
            string targetModel,
            string systemPrompt,
            List<ChatMessage> history,
            string userMessage,
            GroqRequestOptions? options = null,
            string? imageDataUrl = null,
            CancellationToken cancellationToken = default)
        {
            return StreamChatWithCandidateModelsAsync(
                new List<string> { targetModel },
                systemPrompt,
                history,
                userMessage,
                options,
                imageDataUrl,
                cancellationToken);
        }

        private async IAsyncEnumerable<GroqStreamEvent> StreamChatWithCandidateModelsAsync(
            List<string> candidateModels,
            string systemPrompt,
            List<ChatMessage> history,
            string userMessage,
            GroqRequestOptions? options,
            string? imageDataUrl,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var messagesList = new List<object>();
            if (!string.IsNullOrEmpty(systemPrompt))
            {
                messagesList.Add(new { role = "system", content = systemPrompt });
            }

            if (history != null)
            {
                foreach (var msg in history)
                {
                    if (!string.IsNullOrEmpty(msg.UserMessage))
                        messagesList.Add(new { role = "user", content = msg.UserMessage });
                    if (!string.IsNullOrEmpty(msg.AiResponse))
                        messagesList.Add(new { role = "assistant", content = msg.AiResponse });
                }
            }

            bool hasImage = !string.IsNullOrWhiteSpace(imageDataUrl);
            if (hasImage)
            {
                messagesList.Add(new
                {
                    role = "user",
                    content = new object[]
                    {
                        new { type = "text", text = userMessage },
                        new { type = "image_url", image_url = new { url = imageDataUrl } }
                    }
                });
            }
            else
            {
                messagesList.Add(new { role = "user", content = userMessage });
            }

            HttpResponseMessage? response = null;
            string activeModel = candidateModels[0];
            GroqApiException? lastRecoverable = null;
            GroqQuotaReservationHandle? activeReservation = null;
            CancellationTokenSource? visionTimeoutCts = null;
            CancellationTokenSource? linkedCts = null;
            bool requestSent = false;
            int emittedChars = 0;
            GroqUsageInfo? lastUsage = null;
            var execContext = AiExecutionScope.Current;

            try
            {
                foreach (var targetModel in candidateModels)
                {
                    GroqQuotaReservationHandle? candidateReservation = null;
                    CancellationTokenSource? candidateVisionTimeout = null;
                    CancellationTokenSource? candidateLinked = null;
                    int? effectiveMaxTokens = options?.MaxTokens;
                    CancellationToken effectiveCt = cancellationToken;
                    bool candidateSent = false;

                    try
                    {
                        if (hasImage && GroqQuotaTracker.IsOtpmTrackedVisionModel(targetModel))
                        {
                            int requestedCeiling = options?.MaxTokens is > 0
                                ? Math.Min(options.MaxTokens.Value, GroqQuotaTracker.DefaultConservativeVisionCeiling)
                                : GroqQuotaTracker.DefaultConservativeVisionCeiling;

                            var reserveResult = _quotaTracker.TryReserveVisionBudget(targetModel, requestedCeiling);
                            if (!reserveResult.Allowed)
                            {
                                throw new GroqApiException(
                                    HttpStatusCode.TooManyRequests,
                                    GroqFailureKind.RateLimited,
                                    "RATE_LIMITED",
                                    $"Groq Vision OTPM đang tạm hết ngân sách cho model '{targetModel}'. Vui lòng thử lại sau {reserveResult.RetryAfterSeconds ?? 5} giây.",
                                    retryAfterSeconds: reserveResult.RetryAfterSeconds ?? 5,
                                    rateLimitScope: AiRateLimitScope.OrganizationRateLimit);
                            }

                            candidateReservation = reserveResult.Handle;
                            effectiveMaxTokens = reserveResult.GrantedMaxTokens;

                            candidateVisionTimeout = new CancellationTokenSource(GroqQuotaTracker.VisionRequestTimeout);
                            candidateLinked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, candidateVisionTimeout.Token);
                            effectiveCt = candidateLinked.Token;
                        }

                        var payload = BuildRequestPayload(
                            targetModel,
                            messagesList,
                            effectiveMaxTokens,
                            options?.ReasoningEffort,
                            options?.IncludeReasoning,
                            stream: true);

                        var jsonRequest = JsonSerializer.Serialize(payload);
                        using var request = new HttpRequestMessage(HttpMethod.Post, GroqApiUrl)
                        {
                            Content = new StringContent(jsonRequest, Encoding.UTF8, "application/json")
                        };
                        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
                        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

                        HttpResponseMessage candidateResponse;
                        try
                        {
                            candidateSent = true;
                            candidateReservation?.MarkDispatched();
                            execContext?.RecordDispatched();
                            execContext?.SetProviderModel(AiProviderKind.Groq, targetModel);
                            candidateResponse = await _httpClient.SendAsync(
                                request,
                                HttpCompletionOption.ResponseHeadersRead,
                                effectiveCt);
                        }
                        catch (OperationCanceledException ex)
                        {
                            if (candidateSent) execContext?.MarkPostDispatchTimeoutOrDrop();
                            if (cancellationToken.IsCancellationRequested)
                            {
                                _quotaTracker.SettleReservation(
                                    candidateReservation,
                                    candidateSent
                                        ? GroqQuotaSettlementOutcome.CanceledOrTimedOutAfterSend
                                        : GroqQuotaSettlementOutcome.RejectedBeforeGeneration);
                                throw;
                            }

                            _quotaTracker.SettleReservation(
                                candidateReservation,
                                candidateSent
                                    ? GroqQuotaSettlementOutcome.CanceledOrTimedOutAfterSend
                                    : GroqQuotaSettlementOutcome.RejectedBeforeGeneration);

                            throw new GroqApiException(
                                HttpStatusCode.GatewayTimeout,
                                GroqFailureKind.HttpClientTimeout,
                                "UPSTREAM_TIMEOUT",
                                "Yêu cầu tới Groq API vượt quá thời gian chờ.",
                                innerException: ex,
                                postDispatchUncertain: candidateSent);
                        }
                        catch (Exception ex) when (ex is HttpRequestException or IOException)
                        {
                            if (candidateSent) execContext?.MarkPostDispatchTimeoutOrDrop();
                            _quotaTracker.SettleReservation(
                                candidateReservation,
                                candidateSent
                                    ? GroqQuotaSettlementOutcome.CanceledOrTimedOutAfterSend
                                    : GroqQuotaSettlementOutcome.RejectedBeforeGeneration);

                            throw new GroqApiException(
                                HttpStatusCode.ServiceUnavailable,
                                GroqFailureKind.NetworkError,
                                "AI_SERVICE_UNAVAILABLE",
                                $"Lỗi kết nối tới Groq API: {ex.Message}",
                                innerException: ex,
                                postDispatchUncertain: candidateSent);
                        }

                        if (candidateResponse.IsSuccessStatusCode)
                        {
                            response = candidateResponse;
                            activeModel = targetModel;
                            activeReservation = candidateReservation;
                            visionTimeoutCts = candidateVisionTimeout;
                            linkedCts = candidateLinked;
                            requestSent = true;
                            break;
                        }

                        using (candidateResponse)
                        {
                            var apiEx = await ParseGroqErrorAsync(candidateResponse, targetModel, effectiveCt);
                            SettleReservationOnApiError(candidateReservation, targetModel, apiEx);

                            if (CanIntraGroqFallback(apiEx) && !(execContext?.HasEmittedDeltaToClient ?? false))
                            {
                                lastRecoverable = apiEx;
                                candidateLinked?.Dispose();
                                candidateVisionTimeout?.Dispose();
                                continue;
                            }

                            throw apiEx;
                        }
                    }
                    catch
                    {
                        if (response == null)
                        {
                            candidateLinked?.Dispose();
                            candidateVisionTimeout?.Dispose();
                        }
                        throw;
                    }
                }

                if (response == null)
                {
                    throw lastRecoverable ?? new GroqApiException(
                        HttpStatusCode.NotFound,
                        GroqFailureKind.ModelUnavailable,
                        "MODEL_UNAVAILABLE",
                        "Không tìm thấy model Groq khả dụng.");
                }

                var streamCt = linkedCts?.Token ?? cancellationToken;
                var fullContent = new StringBuilder();
                string? lastFinishReason = null;
                bool receivedDone = false;

                using var activeResponse = response;
                Stream stream;
                try
                {
                    stream = await activeResponse.Content.ReadAsStreamAsync(streamCt);
                }
                catch (OperationCanceledException ex)
                {
                    execContext?.MarkPostDispatchTimeoutOrDrop();
                    _quotaTracker.SettleReservation(
                        activeReservation,
                        GroqQuotaSettlementOutcome.CanceledOrTimedOutAfterSend,
                        actualCompletionTokens: lastUsage?.CompletionTokens,
                        emittedChars: emittedChars);
                    if (cancellationToken.IsCancellationRequested) throw;
                    throw new GroqApiException(
                        HttpStatusCode.GatewayTimeout,
                        GroqFailureKind.HttpClientTimeout,
                        "UPSTREAM_TIMEOUT",
                        "Luồng phản hồi từ Groq API vượt quá thời gian chờ.",
                        innerException: ex,
                        postDispatchUncertain: true);
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException)
                {
                    execContext?.MarkPostDispatchTimeoutOrDrop();
                    _quotaTracker.SettleReservation(
                        activeReservation,
                        GroqQuotaSettlementOutcome.CanceledOrTimedOutAfterSend,
                        actualCompletionTokens: lastUsage?.CompletionTokens,
                        emittedChars: emittedChars);
                    throw new GroqApiException(
                        HttpStatusCode.ServiceUnavailable,
                        GroqFailureKind.NetworkError,
                        "AI_SERVICE_UNAVAILABLE",
                        $"Luồng kết nối từ Groq API bị ngắt: {ex.Message}",
                        innerException: ex,
                        postDispatchUncertain: true);
                }

                await using var ownedStream = stream;
                using var reader = new StreamReader(ownedStream, Encoding.UTF8);

                while (true)
                {
                    string? line;
                    try
                    {
                        streamCt.ThrowIfCancellationRequested();
                        line = await reader.ReadLineAsync(streamCt);
                    }
                    catch (OperationCanceledException ex)
                    {
                        execContext?.MarkPostDispatchTimeoutOrDrop();
                        if (cancellationToken.IsCancellationRequested)
                        {
                            _quotaTracker.SettleReservation(
                                activeReservation,
                                GroqQuotaSettlementOutcome.CanceledOrTimedOutAfterSend,
                                actualCompletionTokens: lastUsage?.CompletionTokens,
                                emittedChars: emittedChars);
                            throw;
                        }

                        _quotaTracker.SettleReservation(
                            activeReservation,
                            GroqQuotaSettlementOutcome.CanceledOrTimedOutAfterSend,
                            actualCompletionTokens: lastUsage?.CompletionTokens,
                            emittedChars: emittedChars);

                        throw new GroqApiException(
                            HttpStatusCode.GatewayTimeout,
                            GroqFailureKind.HttpClientTimeout,
                            "UPSTREAM_TIMEOUT",
                            "Luồng phản hồi từ Groq API vượt quá thời gian chờ.",
                            innerException: ex,
                            postDispatchUncertain: true);
                    }
                    catch (Exception ex) when (ex is HttpRequestException or IOException)
                    {
                        execContext?.MarkPostDispatchTimeoutOrDrop();
                        _quotaTracker.SettleReservation(
                            activeReservation,
                            GroqQuotaSettlementOutcome.CanceledOrTimedOutAfterSend,
                            actualCompletionTokens: lastUsage?.CompletionTokens,
                            emittedChars: emittedChars);

                        throw new GroqApiException(
                            HttpStatusCode.ServiceUnavailable,
                            GroqFailureKind.NetworkError,
                            "AI_SERVICE_UNAVAILABLE",
                            $"Luồng kết nối từ Groq API bị ngắt: {ex.Message}",
                            innerException: ex,
                            postDispatchUncertain: true);
                    }

                    if (line == null)
                    {
                        // EOF trên stream HTTP (có thể đóng sớm trước [DONE])
                        break;
                    }

                    if (string.IsNullOrWhiteSpace(line)) continue;
                    if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;

                    var payloadStr = line.Substring(5).Trim();
                    if (string.Equals(payloadStr, "[DONE]", StringComparison.Ordinal))
                    {
                        receivedDone = true;
                        break;
                    }

                    string? deltaText = null;
                    try
                    {
                        using var doc = JsonDocument.Parse(payloadStr);
                        var root = doc.RootElement;

                        var parsedUsage = TryParseUsageFromRoot(root);
                        if (parsedUsage != null)
                        {
                            lastUsage = parsedUsage;
                        }

                        if (root.TryGetProperty("choices", out var choices) &&
                            choices.ValueKind == JsonValueKind.Array &&
                            choices.GetArrayLength() > 0)
                        {
                            var firstChoice = choices[0];
                            if (firstChoice.TryGetProperty("finish_reason", out var finishProp) &&
                                finishProp.ValueKind == JsonValueKind.String)
                            {
                                var fr = finishProp.GetString();
                                if (!string.IsNullOrWhiteSpace(fr))
                                {
                                    lastFinishReason = fr;
                                }
                            }

                            if (firstChoice.TryGetProperty("delta", out var delta) &&
                                delta.TryGetProperty("content", out var contentProp) &&
                                contentProp.ValueKind == JsonValueKind.String)
                            {
                                deltaText = contentProp.GetString();
                            }
                        }
                    }
                    catch (JsonException)
                    {
                        // Bỏ qua chunk JSON không hoàn chỉnh
                    }

                    if (!string.IsNullOrEmpty(deltaText))
                    {
                        fullContent.Append(deltaText);
                        emittedChars += deltaText.Length;
                        execContext?.RecordOutputObserved();
                        yield return GroqStreamEvent.Delta(deltaText);
                    }
                }

                // Đối soát reservation khi kết thúc đọc stream
                if (activeReservation != null)
                {
                    if (lastUsage != null)
                    {
                        _quotaTracker.SettleReservation(
                            activeReservation,
                            GroqQuotaSettlementOutcome.CompletedWithUsage,
                            actualCompletionTokens: lastUsage.CompletionTokens);
                    }
                    else
                    {
                        _quotaTracker.SettleReservation(
                            activeReservation,
                            GroqQuotaSettlementOutcome.CompletedWithoutUsage,
                            emittedChars: emittedChars);
                    }
                }

                execContext?.SetUsage(lastUsage, lastUsage != null ? AiUsageStatus.Exact : AiUsageStatus.Unknown);

                var isSafetyBlocked = string.Equals(lastFinishReason, "content_filter", StringComparison.OrdinalIgnoreCase);
                if (isSafetyBlocked)
                {
                    execContext?.MarkSafetyBlocked();
                }

                var status = ResolveStreamCompletionStatus(lastFinishReason, receivedDone);
                yield return GroqStreamEvent.Completed(new GroqCompletionResult(
                    fullContent.ToString(),
                    status,
                    lastFinishReason,
                    receivedDone,
                    activeModel,
                    lastUsage,
                    IsSafetyBlocked: isSafetyBlocked));
            }
            finally
            {
                // Đảm bảo reservation luôn được giải phóng/đối soát ngay cả khi enumerator bị dừng sớm
                if (activeReservation != null)
                {
                    _quotaTracker.SettleReservation(
                        activeReservation,
                        requestSent
                            ? GroqQuotaSettlementOutcome.CanceledOrTimedOutAfterSend
                            : GroqQuotaSettlementOutcome.RejectedBeforeGeneration,
                        actualCompletionTokens: lastUsage?.CompletionTokens,
                        emittedChars: emittedChars);
                }

                linkedCts?.Dispose();
                visionTimeoutCts?.Dispose();
            }
        }

        private async Task<GroqCompletionResult> SendNonStreamRequestAsync(
            string model,
            Dictionary<string, object> payload,
            GroqQuotaReservationHandle? reservation,
            CancellationToken effectiveCt,
            CancellationToken callerCt = default,
            CancellationToken internalVisionTimeoutCt = default)
        {
            if (callerCt == default) callerCt = effectiveCt;

            var jsonRequest = JsonSerializer.Serialize(payload);
            using var request = new HttpRequestMessage(HttpMethod.Post, GroqApiUrl)
            {
                Content = new StringContent(jsonRequest, Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);

            bool requestSent = false;
            var execContext = AiExecutionScope.Current;
            try
            {
                requestSent = true;
                reservation?.MarkDispatched();
                execContext?.RecordDispatched();
                execContext?.SetProviderModel(AiProviderKind.Groq, model);
                using var response = await _httpClient.SendAsync(request, effectiveCt);

                if (!response.IsSuccessStatusCode)
                {
                    var apiEx = await ParseGroqErrorAsync(response, model, effectiveCt);
                    SettleReservationOnApiError(reservation, model, apiEx);
                    throw apiEx;
                }

                var jsonResponse = await response.Content.ReadAsStringAsync(effectiveCt);
                using var doc = JsonDocument.Parse(jsonResponse);
                var root = doc.RootElement;

                var usage = TryParseUsageFromRoot(root);
                string content = string.Empty;
                string? finishReason = null;

                if (root.TryGetProperty("choices", out var choices) &&
                    choices.ValueKind == JsonValueKind.Array &&
                    choices.GetArrayLength() > 0)
                {
                    var firstChoice = choices[0];
                    if (firstChoice.TryGetProperty("finish_reason", out var frProp) &&
                        frProp.ValueKind == JsonValueKind.String)
                    {
                        finishReason = frProp.GetString();
                    }

                    if (firstChoice.TryGetProperty("message", out var msgProp) &&
                        msgProp.TryGetProperty("content", out var contentProp) &&
                        contentProp.ValueKind == JsonValueKind.String)
                    {
                        content = contentProp.GetString() ?? string.Empty;
                    }
                }

                if (!string.IsNullOrEmpty(content))
                {
                    execContext?.RecordOutputObserved();
                }

                execContext?.SetUsage(usage, usage != null ? AiUsageStatus.Exact : AiUsageStatus.Unknown);

                var isSafetyBlocked = string.Equals(finishReason, "content_filter", StringComparison.OrdinalIgnoreCase);
                if (isSafetyBlocked)
                {
                    execContext?.MarkSafetyBlocked();
                }

                if (reservation != null)
                {
                    if (usage != null)
                    {
                        _quotaTracker.SettleReservation(
                            reservation,
                            GroqQuotaSettlementOutcome.CompletedWithUsage,
                            actualCompletionTokens: usage.CompletionTokens);
                    }
                    else
                    {
                        _quotaTracker.SettleReservation(
                            reservation,
                            GroqQuotaSettlementOutcome.CompletedWithoutUsage,
                            emittedChars: content.Length);
                    }
                }

                var status = ResolveNonStreamCompletionStatus(finishReason);
                return new GroqCompletionResult(
                    content,
                    status,
                    finishReason,
                    ReceivedDone: true,
                    ModelUsed: model,
                    Usage: usage,
                    IsSafetyBlocked: isSafetyBlocked);
            }
            catch (GroqApiException)
            {
                throw;
            }
            catch (OperationCanceledException ex)
            {
                if (requestSent) execContext?.MarkPostDispatchTimeoutOrDrop();
                _quotaTracker.SettleReservation(
                    reservation,
                    requestSent
                        ? GroqQuotaSettlementOutcome.CanceledOrTimedOutAfterSend
                        : GroqQuotaSettlementOutcome.RejectedBeforeGeneration);

                if (callerCt.IsCancellationRequested)
                {
                    // Giữ nguyên OperationCanceledException khi callerCt bị hủy để Controller phân biệt clientCt vs backendTimeoutCts
                    throw;
                }

                // HttpClient.Timeout hoặc Vision internal timeout (120s) hết hạn khi callerCt chưa hủy
                throw new GroqApiException(
                    HttpStatusCode.GatewayTimeout,
                    GroqFailureKind.HttpClientTimeout,
                    "UPSTREAM_TIMEOUT",
                    internalVisionTimeoutCt.IsCancellationRequested
                        ? "Yêu cầu Vision tới Groq API vượt quá giới hạn thời gian (120 giây)."
                        : "Yêu cầu tới Groq API vượt quá thời gian chờ của HttpClient.",
                    innerException: ex,
                    postDispatchUncertain: requestSent);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException)
            {
                if (requestSent) execContext?.MarkPostDispatchTimeoutOrDrop();
                _quotaTracker.SettleReservation(
                    reservation,
                    requestSent
                        ? GroqQuotaSettlementOutcome.CanceledOrTimedOutAfterSend
                        : GroqQuotaSettlementOutcome.RejectedBeforeGeneration);

                throw new GroqApiException(
                    HttpStatusCode.ServiceUnavailable,
                    GroqFailureKind.NetworkError,
                    "AI_SERVICE_UNAVAILABLE",
                    $"Lỗi kết nối tới Groq API: {ex.Message}",
                    innerException: ex,
                    postDispatchUncertain: requestSent);
            }
            finally
            {
                // Bảo vệ bổ sung nếu thoát bất thường
                if (reservation != null)
                {
                    _quotaTracker.SettleReservation(
                        reservation,
                        requestSent
                            ? GroqQuotaSettlementOutcome.CanceledOrTimedOutAfterSend
                            : GroqQuotaSettlementOutcome.RejectedBeforeGeneration);
                }
            }
        }

        private static bool IsOtpmRateLimitBody(string? body)
        {
            if (string.IsNullOrWhiteSpace(body)) return false;
            var lower = body.ToLowerInvariant();
            if (lower.Contains("requests per minute", StringComparison.Ordinal) ||
                lower.Contains("(rpm)", StringComparison.Ordinal) ||
                lower.Contains("per day", StringComparison.Ordinal) ||
                lower.Contains("(tpd)", StringComparison.Ordinal) ||
                lower.Contains("(rpd)", StringComparison.Ordinal))
            {
                return false;
            }

            return lower.Contains("output tokens per minute", StringComparison.Ordinal) ||
                   lower.Contains("(otpm)", StringComparison.Ordinal) ||
                   lower.Contains(" otpm", StringComparison.Ordinal);
        }

        private void SettleReservationOnApiError(
            GroqQuotaReservationHandle? reservation,
            string model,
            GroqApiException apiEx)
        {
            if (apiEx.FailureKind == GroqFailureKind.RateLimited)
            {
                if (apiEx.RateLimitScope == AiRateLimitScope.ModelRateLimit)
                {
                    _quotaTracker.RecordModelRateLimit(model, apiEx.RetryAfterSeconds ?? 10);
                    if (reservation != null)
                    {
                        _quotaTracker.SettleReservation(
                            reservation,
                            GroqQuotaSettlementOutcome.RejectedBeforeGeneration);
                    }
                    return;
                }

                bool isOtpmMetric = IsOtpmRateLimitBody(apiEx.RawBody);

                if (reservation != null)
                {
                    if (isOtpmMetric)
                    {
                        _quotaTracker.SettleReservation(
                            reservation,
                            GroqQuotaSettlementOutcome.RateLimited429,
                            retryAfterSeconds: apiEx.RetryAfterSeconds,
                            reportedLimit: apiEx.ReportedLimit,
                            reportedUsed: apiEx.ReportedUsed);
                    }
                    else
                    {
                        // Non-OTPM 429 (RPM/TPD/RPD): release active hold & set cooldown WITHOUT corrupting KnownOtpmLimit/ExternalOffset!
                        _quotaTracker.SettleReservation(
                            reservation,
                            GroqQuotaSettlementOutcome.RejectedBeforeGeneration);
                        _quotaTracker.RecordOrgRateLimit(apiEx.RetryAfterSeconds ?? 10);
                    }
                }
                else if (GroqQuotaTracker.IsOtpmTrackedVisionModel(model) && isOtpmMetric)
                {
                    _quotaTracker.RecordRateLimit(
                        model,
                        apiEx.RetryAfterSeconds,
                        apiEx.ReportedLimit,
                        apiEx.ReportedUsed);
                }
                else
                {
                    _quotaTracker.RecordOrgRateLimit(apiEx.RetryAfterSeconds ?? 10);
                }
            }
            else if (reservation != null)
            {
                _quotaTracker.SettleReservation(
                    reservation,
                    GroqQuotaSettlementOutcome.RejectedBeforeGeneration);
            }
        }

        private static Dictionary<string, object> BuildRequestPayload(
            string model,
            List<object> messages,
            int? maxTokens,
            string? requestedReasoningEffort,
            bool? includeReasoning,
            bool stream)
        {
            var payload = new Dictionary<string, object>
            {
                ["model"] = model,
                ["messages"] = messages.ToArray()
            };

            if (maxTokens.HasValue && maxTokens.Value > 0)
            {
                payload["max_tokens"] = maxTokens.Value;
            }

            var effectiveEffort = ResolveEffectiveReasoningEffort(model, requestedReasoningEffort);
            if (!string.IsNullOrEmpty(effectiveEffort))
            {
                payload["reasoning_effort"] = effectiveEffort;
            }

            if (includeReasoning.HasValue)
            {
                payload["include_reasoning"] = includeReasoning.Value;
            }

            if (stream)
            {
                payload["stream"] = true;
            }

            return payload;
        }

        internal static GroqCompletionStatus ResolveStreamCompletionStatus(string? finishReason, bool receivedDone)
        {
            if (string.Equals(finishReason, "length", StringComparison.OrdinalIgnoreCase))
                return GroqCompletionStatus.Truncated;

            if (receivedDone && string.Equals(finishReason, "stop", StringComparison.OrdinalIgnoreCase))
                return GroqCompletionStatus.Complete;

            return GroqCompletionStatus.Interrupted;
        }

        internal static GroqCompletionStatus ResolveNonStreamCompletionStatus(string? finishReason)
        {
            if (string.Equals(finishReason, "length", StringComparison.OrdinalIgnoreCase))
                return GroqCompletionStatus.Truncated;

            if (string.Equals(finishReason, "stop", StringComparison.OrdinalIgnoreCase))
                return GroqCompletionStatus.Complete;

            return GroqCompletionStatus.Interrupted;
        }

        private static GroqUsageInfo? TryParseUsageFromRoot(JsonElement root)
        {
            if (TryExtractUsageElement(root, out var usageEl))
            {
                return ParseUsageElement(usageEl);
            }

            if (root.TryGetProperty("x_groq", out var xGroq) &&
                xGroq.ValueKind == JsonValueKind.Object &&
                TryExtractUsageElement(xGroq, out var xUsageEl))
            {
                return ParseUsageElement(xUsageEl);
            }

            return null;
        }

        private static bool TryExtractUsageElement(JsonElement parent, out JsonElement usageEl)
        {
            if (parent.TryGetProperty("usage", out usageEl) && usageEl.ValueKind == JsonValueKind.Object)
                return true;
            usageEl = default;
            return false;
        }

        private static GroqUsageInfo ParseUsageElement(JsonElement usageEl)
        {
            int prompt = usageEl.TryGetProperty("prompt_tokens", out var p) && p.TryGetInt32(out var pv) ? pv : 0;
            int completion = usageEl.TryGetProperty("completion_tokens", out var c) && c.TryGetInt32(out var cv) ? cv : 0;
            int total = usageEl.TryGetProperty("total_tokens", out var t) && t.TryGetInt32(out var tv) ? tv : (prompt + completion);
            int? reasoning = null;

            if (usageEl.TryGetProperty("completion_tokens_details", out var details) &&
                details.ValueKind == JsonValueKind.Object &&
                details.TryGetProperty("reasoning_tokens", out var r) &&
                r.TryGetInt32(out var rv))
            {
                reasoning = rv;
            }

            return new GroqUsageInfo(prompt, completion, total, reasoning);
        }

        internal static async Task<GroqApiException> ParseGroqErrorAsync(
            HttpResponseMessage response,
            string model,
            CancellationToken ct)
        {
            string body = string.Empty;
            try
            {
                body = await response.Content.ReadAsStringAsync(ct);
            }
            catch
            {
                // Bỏ qua nếu không đọc được body lỗi
            }

            int? retryAfterSeconds = TryParseRetryAfterSeconds(response, body);
            (int? reportedLimit, int? reportedUsed) = TryParseLimitUsed(body);

            var status = response.StatusCode;
            if (status == HttpStatusCode.Unauthorized || status == HttpStatusCode.Forbidden)
            {
                return new GroqApiException(
                    status,
                    GroqFailureKind.AuthError,
                    "AI_AUTH_ERROR",
                    $"Groq API Auth Error ({status}) cho model '{model}': {body}",
                    rawBody: body);
            }

            bool isRateLimit = status == HttpStatusCode.TooManyRequests
                || body.Contains("rate_limit", StringComparison.OrdinalIgnoreCase)
                || body.Contains("tokens per minute", StringComparison.OrdinalIgnoreCase)
                || body.Contains("OTPM", StringComparison.OrdinalIgnoreCase);

            if (isRateLimit)
            {
                var scope = GroqRateLimitClassifier.Classify(response, body);
                return new GroqApiException(
                    HttpStatusCode.TooManyRequests,
                    GroqFailureKind.RateLimited,
                    "RATE_LIMITED",
                    $"Groq API Rate Limit ({status}) cho model '{model}': {body}",
                    retryAfterSeconds: retryAfterSeconds ?? 10,
                    rawBody: body,
                    reportedLimit: reportedLimit,
                    reportedUsed: reportedUsed,
                    rateLimitScope: scope);
            }

            bool isModelNotFound = status == HttpStatusCode.NotFound || IsModelNotFoundError(body);
            if (isModelNotFound)
            {
                return new GroqApiException(
                    HttpStatusCode.NotFound,
                    GroqFailureKind.ModelUnavailable,
                    "MODEL_UNAVAILABLE",
                    $"Groq API Model Not Found ({status}) cho model '{model}': {body}",
                    rawBody: body);
            }

            bool isContextTooLong = status == HttpStatusCode.RequestEntityTooLarge
                || body.Contains("context_length_exceeded", StringComparison.OrdinalIgnoreCase)
                || body.Contains("maximum context length", StringComparison.OrdinalIgnoreCase)
                || body.Contains("RequestEntityTooLarge", StringComparison.OrdinalIgnoreCase);

            if (isContextTooLong)
            {
                return new GroqApiException(
                    HttpStatusCode.RequestEntityTooLarge,
                    GroqFailureKind.ContextTooLong,
                    "CONTEXT_TOO_LONG",
                    $"Groq API Context Too Long ({status}) cho model '{model}': {body}",
                    rawBody: body);
            }

            if (status == HttpStatusCode.BadRequest)
            {
                return new GroqApiException(
                    status,
                    GroqFailureKind.BadRequest,
                    "AI_BAD_REQUEST",
                    $"Groq API Bad Request ({status}) cho model '{model}': {body}",
                    rawBody: body);
            }

            return new GroqApiException(
                status,
                GroqFailureKind.UpstreamError,
                "AI_SERVICE_UNAVAILABLE",
                $"Groq API Error: {status} - {body}",
                retryAfterSeconds: retryAfterSeconds,
                rawBody: body);
        }

        internal static int? TryParseRetryAfterSeconds(HttpResponseMessage response, string body)
        {
            if (response.Headers.RetryAfter != null)
            {
                if (response.Headers.RetryAfter.Delta.HasValue)
                {
                    return Math.Max(1, (int)Math.Ceiling(response.Headers.RetryAfter.Delta.Value.TotalSeconds));
                }
                if (response.Headers.RetryAfter.Date.HasValue)
                {
                    var diff = response.Headers.RetryAfter.Date.Value - DateTimeOffset.UtcNow;
                    if (diff.TotalSeconds > 0)
                        return Math.Max(1, (int)Math.Ceiling(diff.TotalSeconds));
                }
            }

            if (!string.IsNullOrWhiteSpace(body))
            {
                var m = RetryInSecondsRegex.Match(body);
                if (m.Success)
                {
                    double minutes = m.Groups[1].Success && double.TryParse(m.Groups[1].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out var mins) ? mins : 0;
                    double secs = double.TryParse(m.Groups[2].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out var s) ? s : 0;
                    double total = minutes * 60.0 + secs;
                    if (total > 0)
                        return Math.Max(1, (int)Math.Ceiling(total));
                }
            }

            if (response.Headers.TryGetValues("x-ratelimit-reset-tokens", out var resetValues))
            {
                var raw = resetValues.FirstOrDefault()?.Trim();
                if (!string.IsNullOrEmpty(raw))
                {
                    var m = ResetDurationRegex.Match(raw);
                    if (m.Success)
                    {
                        double minutes = m.Groups[1].Success && double.TryParse(m.Groups[1].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out var mins) ? mins : 0;
                        double secs = double.TryParse(m.Groups[2].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out var s) ? s : 0;
                        double total = minutes * 60.0 + secs;
                        if (total > 0)
                            return Math.Max(1, (int)Math.Ceiling(total));
                    }
                }
            }

            return null;
        }

        internal static (int? Limit, int? Used) TryParseLimitUsed(string body)
        {
            if (string.IsNullOrWhiteSpace(body))
                return (null, null);

            var m = LimitUsedRegex.Match(body);
            if (m.Success &&
                int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int limit) &&
                int.TryParse(m.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int used))
            {
                return (limit, used);
            }

            return (null, null);
        }
    }
}
