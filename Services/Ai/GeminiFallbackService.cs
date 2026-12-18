using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using QuizApi.Models;

namespace QuizApi.Services
{
    public sealed class GeminiFallbackService
    {
        private const string BaseV1BetaUrl = "https://generativelanguage.googleapis.com/v1beta/models";

        private static readonly HashSet<string> AllowedVisionMimeTypes = new(StringComparer.OrdinalIgnoreCase)
        {
            "image/jpeg",
            "image/png",
            "image/webp",
            "application/pdf"
        };

        private static readonly HashSet<string> SafetyFinishReasons = new(StringComparer.OrdinalIgnoreCase)
        {
            "SAFETY",
            "RECITATION",
            "BLOCKLIST",
            "PROHIBITED_CONTENT",
            "SPII"
        };

        private readonly HttpClient _httpClient;
        private readonly AiResilienceOptions _options;
        private readonly GeminiBulkhead _bulkhead;
        private readonly string _apiKey;

        public bool IsEnabled => !string.IsNullOrWhiteSpace(_apiKey);
        public string CredentialFingerprint { get; }
        public IReadOnlyList<string> TextCandidateModels { get; }
        public IReadOnlyList<string> VisionCandidateModels { get; }

        public GeminiFallbackService(
            HttpClient httpClient,
            AiResilienceOptions options,
            GeminiBulkhead bulkhead)
        {
            _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _bulkhead = bulkhead ?? throw new ArgumentNullException(nameof(bulkhead));
            _apiKey = options.GeminiApiKey?.Trim() ?? string.Empty;

            CredentialFingerprint = IsEnabled
                ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_apiKey))).ToLowerInvariant()
                : string.Empty;

            var textModels = new List<string>();
            if (!string.IsNullOrWhiteSpace(options.GeminiTextModel))
            {
                textModels.Add(options.GeminiTextModel.Trim());
            }
            textModels.AddRange(AiResilienceOptions.NormalizeModelList(options.GeminiTextFallbackModels, options.GeminiTextModel));
            TextCandidateModels = textModels;

            var visionModels = new List<string>();
            if (!string.IsNullOrWhiteSpace(options.GeminiVisionModel))
            {
                visionModels.Add(options.GeminiVisionModel.Trim());
            }
            visionModels.AddRange(AiResilienceOptions.NormalizeModelList(options.GeminiVisionFallbackModels, options.GeminiVisionModel));
            VisionCandidateModels = visionModels;
        }

        public async Task<GroqCompletionResult> ChatWithModelAsync(
            string model,
            string systemPrompt,
            List<ChatMessage> history,
            string userMessage,
            GroqRequestOptions? options,
            CancellationToken cancellationToken)
        {
            EnsureEnabled();

            var contents = BuildConversationContents(history, userMessage, imageDataUrl: null);
            var payload = BuildGenerateContentPayload(systemPrompt, contents, options?.MaxTokens);

            using var lease = await _bulkhead.AcquireAsync(isVision: false, cancellationToken);
            return await SendNonStreamAsync(model, payload, cancellationToken);
        }

        public async Task<GroqCompletionResult> ChatWithVisionModelAsync(
            string model,
            string systemPrompt,
            List<string> mediaItems,
            GroqRequestOptions? options,
            CancellationToken cancellationToken)
        {
            EnsureEnabled();

            var parts = new List<object>
            {
                new { text = systemPrompt ?? string.Empty }
            };

            long totalDecodedBytes = 0;
            if (mediaItems != null)
            {
                foreach (var item in mediaItems)
                {
                    var (mimeType, cleanBase64, decodedLength) = ValidateAndParseMediaItem(item);
                    totalDecodedBytes += decodedLength;
                    if (totalDecodedBytes > _options.MaxTotalVisionBytes)
                    {
                        throw new GroqApiException(
                            HttpStatusCode.BadRequest,
                            GroqFailureKind.BadRequest,
                            "AI_BAD_REQUEST",
                            $"Tổng kích thước media Vision ({totalDecodedBytes} bytes) vượt giới hạn cho phép ({_options.MaxTotalVisionBytes} bytes).");
                    }

                    parts.Add(new
                    {
                        inlineData = new
                        {
                            mimeType,
                            data = cleanBase64
                        }
                    });
                }
            }

            var contents = new List<object>
            {
                new
                {
                    role = "user",
                    parts = parts.ToArray()
                }
            };

            var payload = BuildGenerateContentPayload(systemPrompt: null, contents, options?.MaxTokens);

            using var lease = await _bulkhead.AcquireAsync(isVision: true, cancellationToken);
            return await SendNonStreamAsync(model, payload, cancellationToken);
        }

        public async IAsyncEnumerable<GroqStreamEvent> StreamChatWithModelAsync(
            string model,
            string systemPrompt,
            List<ChatMessage> history,
            string userMessage,
            GroqRequestOptions? options,
            string? imageDataUrl,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            EnsureEnabled();

            bool isVision = !string.IsNullOrWhiteSpace(imageDataUrl);
            var contents = BuildConversationContents(history, userMessage, imageDataUrl);
            var payload = BuildGenerateContentPayload(systemPrompt, contents, options?.MaxTokens);

            using var lease = await _bulkhead.AcquireAsync(isVision, cancellationToken);

            var url = $"{BaseV1BetaUrl}/{Uri.EscapeDataString(model)}:streamGenerateContent?alt=sse";
            var json = JsonSerializer.Serialize(payload);
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            request.Headers.Add("x-goog-api-key", _apiKey);

            var execContext = AiExecutionScope.Current;
            bool requestSent = false;
            HttpResponseMessage response;
            try
            {
                requestSent = true;
                execContext?.RecordDispatched();
                execContext?.SetProviderModel(AiProviderKind.Gemini, model);
                response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            }
            catch (OperationCanceledException ex)
            {
                if (requestSent) execContext?.MarkPostDispatchTimeoutOrDrop();
                if (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }

                throw new GroqApiException(
                    HttpStatusCode.GatewayTimeout,
                    GroqFailureKind.HttpClientTimeout,
                    "UPSTREAM_TIMEOUT",
                    "Yêu cầu stream tới Gemini API vượt quá thời gian chờ.",
                    innerException: ex,
                    postDispatchUncertain: requestSent);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException)
            {
                if (requestSent) execContext?.MarkPostDispatchTimeoutOrDrop();
                throw new GroqApiException(
                    HttpStatusCode.ServiceUnavailable,
                    GroqFailureKind.NetworkError,
                    "AI_SERVICE_UNAVAILABLE",
                    $"Lỗi kết nối tới Gemini API: {ex.Message}",
                    innerException: ex,
                    postDispatchUncertain: requestSent);
            }

            using (response)
            {
                if (!response.IsSuccessStatusCode)
                {
                    var apiEx = await ParseGeminiErrorAsync(response, model, cancellationToken);
                    throw apiEx;
                }

                var fullContent = new StringBuilder();
                string? lastFinishReason = null;
                bool isSafetyBlocked = false;
                GroqUsageInfo? lastUsage = null;
                bool hadIncompleteTrailingEvent = false;

                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                using var reader = new StreamReader(stream, Encoding.UTF8);

                var dataLines = new List<string>();

                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string? line;
                    try
                    {
                        line = await reader.ReadLineAsync(cancellationToken);
                    }
                    catch (OperationCanceledException ex)
                    {
                        execContext?.MarkPostDispatchTimeoutOrDrop();
                        if (cancellationToken.IsCancellationRequested) throw;
                        throw new GroqApiException(
                            HttpStatusCode.GatewayTimeout,
                            GroqFailureKind.HttpClientTimeout,
                            "UPSTREAM_TIMEOUT",
                            "Luồng stream từ Gemini API vượt quá thời gian chờ.",
                            innerException: ex,
                            postDispatchUncertain: true);
                    }
                    catch (Exception ex) when (ex is HttpRequestException or IOException)
                    {
                        execContext?.MarkPostDispatchTimeoutOrDrop();
                        throw new GroqApiException(
                            HttpStatusCode.ServiceUnavailable,
                            GroqFailureKind.NetworkError,
                            "AI_SERVICE_UNAVAILABLE",
                            $"Luồng kết nối từ Gemini API bị ngắt: {ex.Message}",
                            innerException: ex,
                            postDispatchUncertain: true);
                    }

                    if (line == null)
                    {
                        if (dataLines.Count > 0)
                        {
                            // EOF before terminating blank line -> treat truncated JSON as Interrupted
                            var trailingPayload = string.Join("\n", dataLines).Trim();
                            if (!TryParseGeminiChunk(trailingPayload, out var trailingDeltas, out var trailingFinish, out var trailingSafety, out var trailingUsage))
                            {
                                hadIncompleteTrailingEvent = true;
                            }
                            else
                            {
                                if (trailingUsage != null) lastUsage = trailingUsage;
                                if (trailingSafety)
                                {
                                    isSafetyBlocked = true;
                                    execContext?.MarkSafetyBlocked();
                                }
                                if (!string.IsNullOrWhiteSpace(trailingFinish)) lastFinishReason = trailingFinish;
                                foreach (var delta in trailingDeltas)
                                {
                                    if (!string.IsNullOrEmpty(delta))
                                    {
                                        fullContent.Append(delta);
                                        execContext?.RecordOutputObserved();
                                        yield return GroqStreamEvent.Delta(delta);
                                    }
                                }
                            }
                            dataLines.Clear();
                        }
                        break;
                    }

                    if (line.Length == 0)
                    {
                        if (dataLines.Count > 0)
                        {
                            var eventPayload = string.Join("\n", dataLines).Trim();
                            dataLines.Clear();

                            if (!string.IsNullOrEmpty(eventPayload) &&
                                !string.Equals(eventPayload, "[DONE]", StringComparison.Ordinal) &&
                                TryParseGeminiChunk(eventPayload, out var eventDeltas, out var eventFinish, out var eventSafety, out var eventUsage))
                            {
                                if (eventUsage != null) lastUsage = eventUsage;
                                if (eventSafety)
                                {
                                    isSafetyBlocked = true;
                                    execContext?.MarkSafetyBlocked();
                                }
                                if (!string.IsNullOrWhiteSpace(eventFinish)) lastFinishReason = eventFinish;
                                foreach (var delta in eventDeltas)
                                {
                                    if (!string.IsNullOrEmpty(delta))
                                    {
                                        fullContent.Append(delta);
                                        execContext?.RecordOutputObserved();
                                        yield return GroqStreamEvent.Delta(delta);
                                    }
                                }
                            }
                        }
                        continue;
                    }

                    if (line.StartsWith("data:", StringComparison.Ordinal))
                    {
                        var contentPart = line.Length > 5 && line[5] == ' '
                            ? line.Substring(6)
                            : line.Substring(5);
                        dataLines.Add(contentPart);
                    }
                }

                execContext?.SetUsage(lastUsage, lastUsage != null ? AiUsageStatus.Exact : AiUsageStatus.Unknown);

                var status = hadIncompleteTrailingEvent
                    ? GroqCompletionStatus.Interrupted
                    : ResolveGeminiStatus(lastFinishReason, isSafetyBlocked);

                yield return GroqStreamEvent.Completed(new GroqCompletionResult(
                    Content: fullContent.ToString(),
                    Status: status,
                    FinishReason: lastFinishReason,
                    ReceivedDone: !hadIncompleteTrailingEvent && status != GroqCompletionStatus.Interrupted,
                    ModelUsed: model,
                    Usage: lastUsage,
                    IsSafetyBlocked: isSafetyBlocked));
            }
        }

        private async Task<GroqCompletionResult> SendNonStreamAsync(
            string model,
            Dictionary<string, object> payload,
            CancellationToken cancellationToken)
        {
            var url = $"{BaseV1BetaUrl}/{Uri.EscapeDataString(model)}:generateContent";
            var json = JsonSerializer.Serialize(payload);
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            request.Headers.Add("x-goog-api-key", _apiKey);

            var execContext = AiExecutionScope.Current;
            bool requestSent = false;
            try
            {
                requestSent = true;
                execContext?.RecordDispatched();
                execContext?.SetProviderModel(AiProviderKind.Gemini, model);
                using var response = await _httpClient.SendAsync(request, cancellationToken);

                if (!response.IsSuccessStatusCode)
                {
                    var apiEx = await ParseGeminiErrorAsync(response, model, cancellationToken);
                    throw apiEx;
                }

                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                if (!TryParseGeminiChunk(body, out var textParts, out var finishReason, out var isSafetyBlocked, out var usage))
                {
                    return new GroqCompletionResult(
                        Content: string.Empty,
                        Status: GroqCompletionStatus.Interrupted,
                        FinishReason: null,
                        ReceivedDone: false,
                        ModelUsed: model,
                        Usage: null,
                        IsSafetyBlocked: false);
                }

                var combined = string.Concat(textParts);
                if (!string.IsNullOrEmpty(combined))
                {
                    execContext?.RecordOutputObserved();
                }

                if (isSafetyBlocked)
                {
                    execContext?.MarkSafetyBlocked();
                }

                execContext?.SetUsage(usage, usage != null ? AiUsageStatus.Exact : AiUsageStatus.Unknown);

                var status = ResolveGeminiStatus(finishReason, isSafetyBlocked);
                return new GroqCompletionResult(
                    Content: combined,
                    Status: status,
                    FinishReason: finishReason,
                    ReceivedDone: status != GroqCompletionStatus.Interrupted,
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
                if (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }

                throw new GroqApiException(
                    HttpStatusCode.GatewayTimeout,
                    GroqFailureKind.HttpClientTimeout,
                    "UPSTREAM_TIMEOUT",
                    "Yêu cầu tới Gemini API vượt quá thời gian chờ của HttpClient.",
                    innerException: ex,
                    postDispatchUncertain: requestSent);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException)
            {
                if (requestSent) execContext?.MarkPostDispatchTimeoutOrDrop();
                throw new GroqApiException(
                    HttpStatusCode.ServiceUnavailable,
                    GroqFailureKind.NetworkError,
                    "AI_SERVICE_UNAVAILABLE",
                    $"Lỗi kết nối tới Gemini API: {ex.Message}",
                    innerException: ex,
                    postDispatchUncertain: requestSent);
            }
        }

        private void EnsureEnabled()
        {
            if (!IsEnabled)
            {
                throw new GroqApiException(
                    HttpStatusCode.Unauthorized,
                    GroqFailureKind.AuthError,
                    "GEMINI_DISABLED",
                    "Gemini fallback đang ở trạng thái Disabled vì chưa cấu hình GEMINI_API_KEY.");
            }
        }

        private List<object> BuildConversationContents(List<ChatMessage>? history, string userMessage, string? imageDataUrl)
        {
            var contents = new List<object>();

            if (history != null)
            {
                foreach (var msg in history)
                {
                    if (!string.IsNullOrEmpty(msg.UserMessage))
                    {
                        contents.Add(new
                        {
                            role = "user",
                            parts = new object[] { new { text = msg.UserMessage } }
                        });
                    }
                    if (!string.IsNullOrEmpty(msg.AiResponse))
                    {
                        contents.Add(new
                        {
                            role = "model",
                            parts = new object[] { new { text = msg.AiResponse } }
                        });
                    }
                }
            }

            var userParts = new List<object>
            {
                new { text = userMessage ?? string.Empty }
            };

            if (!string.IsNullOrWhiteSpace(imageDataUrl))
            {
                var (mimeType, cleanBase64, _) = ValidateAndParseMediaItem(imageDataUrl);
                userParts.Add(new
                {
                    inlineData = new
                    {
                        mimeType,
                        data = cleanBase64
                    }
                });
            }

            contents.Add(new
            {
                role = "user",
                parts = userParts.ToArray()
            });

            return contents;
        }

        private Dictionary<string, object> BuildGenerateContentPayload(
            string? systemPrompt,
            List<object> contents,
            int? maxTokens)
        {
            var payload = new Dictionary<string, object>
            {
                ["contents"] = contents
            };

            if (!string.IsNullOrWhiteSpace(systemPrompt))
            {
                payload["systemInstruction"] = new
                {
                    parts = new object[] { new { text = systemPrompt } }
                };
            }

            // Omit deprecated sampling params (temperature, topP, topK) on Gemini 3.x
            var generationConfig = new Dictionary<string, object>
            {
                ["thinkingConfig"] = new Dictionary<string, object>
                {
                    ["thinkingLevel"] = string.IsNullOrWhiteSpace(_options.GeminiThinkingLevel)
                        ? "LOW"
                        : _options.GeminiThinkingLevel.Trim().ToUpperInvariant()
                }
            };

            if (maxTokens.HasValue && maxTokens.Value > 0)
            {
                generationConfig["maxOutputTokens"] = maxTokens.Value;
            }

            payload["generationConfig"] = generationConfig;
            return payload;
        }

        private (string MimeType, string CleanBase64, int DecodedLength) ValidateAndParseMediaItem(string rawItem)
        {
            if (string.IsNullOrWhiteSpace(rawItem))
            {
                throw new GroqApiException(
                    HttpStatusCode.BadRequest,
                    GroqFailureKind.BadRequest,
                    "AI_BAD_REQUEST",
                    "Dữ liệu media Vision không được để trống.");
            }

            string mimeType = "image/jpeg";
            string base64Part = rawItem.Trim();

            if (base64Part.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                var commaIdx = base64Part.IndexOf(',');
                if (commaIdx <= 5)
                {
                    throw new GroqApiException(
                        HttpStatusCode.BadRequest,
                        GroqFailureKind.BadRequest,
                        "AI_BAD_REQUEST",
                        "Data URL media Vision không đúng định dạng.");
                }

                var header = base64Part.Substring(5, commaIdx - 5);
                var semiIdx = header.IndexOf(';');
                mimeType = (semiIdx >= 0 ? header.Substring(0, semiIdx) : header).Trim().ToLowerInvariant();
                if (!header.Contains("base64", StringComparison.OrdinalIgnoreCase))
                {
                    throw new GroqApiException(
                        HttpStatusCode.BadRequest,
                        GroqFailureKind.BadRequest,
                        "AI_BAD_REQUEST",
                        "Data URL media Vision bắt buộc phải mã hóa Base64.");
                }

                base64Part = base64Part.Substring(commaIdx + 1).Trim();
            }

            if (!AllowedVisionMimeTypes.Contains(mimeType))
            {
                throw new GroqApiException(
                    HttpStatusCode.BadRequest,
                    GroqFailureKind.BadRequest,
                    "AI_BAD_REQUEST",
                    $"MIME type '{mimeType}' không được hỗ trợ cho Gemini Vision (chỉ hỗ trợ JPEG, PNG, WebP, PDF).");
            }

            byte[] decoded;
            try
            {
                decoded = Convert.FromBase64String(base64Part);
            }
            catch (FormatException)
            {
                throw new GroqApiException(
                    HttpStatusCode.BadRequest,
                    GroqFailureKind.BadRequest,
                    "AI_BAD_REQUEST",
                    "Dữ liệu Base64 của media Vision không hợp lệ.");
            }

            if (decoded.Length == 0 || decoded.Length > _options.MaxChunkBytes)
            {
                throw new GroqApiException(
                    HttpStatusCode.BadRequest,
                    GroqFailureKind.BadRequest,
                    "AI_BAD_REQUEST",
                    $"Kích thước file/chunk Vision ({decoded.Length} bytes) vượt quá giới hạn tối đa ({_options.MaxChunkBytes} bytes).");
            }

            return (mimeType, base64Part, decoded.Length);
        }

        private static bool TryParseGeminiChunk(
            string json,
            out List<string> textParts,
            out string? finishReason,
            out bool isSafetyBlocked,
            out GroqUsageInfo? usage)
        {
            textParts = new List<string>();
            finishReason = null;
            isSafetyBlocked = false;
            usage = null;

            if (string.IsNullOrWhiteSpace(json))
            {
                return false;
            }

            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                if (root.TryGetProperty("promptFeedback", out var feedback) &&
                    feedback.ValueKind == JsonValueKind.Object &&
                    feedback.TryGetProperty("blockReason", out var blockReasonProp) &&
                    blockReasonProp.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(blockReasonProp.GetString()))
                {
                    isSafetyBlocked = true;
                    finishReason = blockReasonProp.GetString();
                }

                if (root.TryGetProperty("usageMetadata", out var usageEl) &&
                    usageEl.ValueKind == JsonValueKind.Object)
                {
                    int prompt = usageEl.TryGetProperty("promptTokenCount", out var p) && p.TryGetInt32(out var pv) ? pv : 0;
                    int completion = usageEl.TryGetProperty("candidatesTokenCount", out var c) && c.TryGetInt32(out var cv) ? cv : 0;
                    int total = usageEl.TryGetProperty("totalTokenCount", out var t) && t.TryGetInt32(out var tv) ? tv : (prompt + completion);
                    int? thoughts = usageEl.TryGetProperty("thoughtsTokenCount", out var th) && th.TryGetInt32(out var thv) ? thv : null;
                    usage = new GroqUsageInfo(prompt, completion, total, thoughts);
                }

                if (root.TryGetProperty("candidates", out var candidates) &&
                    candidates.ValueKind == JsonValueKind.Array &&
                    candidates.GetArrayLength() > 0)
                {
                    var first = candidates[0];
                    if (first.TryGetProperty("finishReason", out var fr) && fr.ValueKind == JsonValueKind.String)
                    {
                        var frStr = fr.GetString();
                        if (!string.IsNullOrWhiteSpace(frStr))
                        {
                            finishReason = frStr;
                            if (SafetyFinishReasons.Contains(frStr))
                            {
                                isSafetyBlocked = true;
                            }
                        }
                    }

                    if (first.TryGetProperty("content", out var content) &&
                        content.ValueKind == JsonValueKind.Object &&
                        content.TryGetProperty("parts", out var parts) &&
                        parts.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var part in parts.EnumerateArray())
                        {
                            if (part.ValueKind != JsonValueKind.Object) continue;

                            // Strictly skip Gemini internal reasoning ("thought": true)
                            if (part.TryGetProperty("thought", out var thoughtProp) &&
                                thoughtProp.ValueKind == JsonValueKind.True)
                            {
                                continue;
                            }

                            if (part.TryGetProperty("text", out var textProp) &&
                                textProp.ValueKind == JsonValueKind.String)
                            {
                                var text = textProp.GetString();
                                if (!string.IsNullOrEmpty(text))
                                {
                                    textParts.Add(text);
                                }
                            }
                        }
                    }
                }

                return true;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        private static GroqCompletionStatus ResolveGeminiStatus(string? finishReason, bool isSafetyBlocked)
        {
            if (isSafetyBlocked)
            {
                return GroqCompletionStatus.Interrupted;
            }

            if (string.Equals(finishReason, "STOP", StringComparison.OrdinalIgnoreCase))
            {
                return GroqCompletionStatus.Complete;
            }

            if (string.Equals(finishReason, "MAX_TOKENS", StringComparison.OrdinalIgnoreCase))
            {
                return GroqCompletionStatus.Truncated;
            }

            return GroqCompletionStatus.Interrupted;
        }

        internal static async Task<GroqApiException> ParseGeminiErrorAsync(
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
            }

            var classified = GeminiErrorClassifier.Classify(response, body);
            var ex = new GroqApiException(
                response.StatusCode,
                classified.FailureKind,
                classified.ErrorCode,
                $"Gemini API Error ({response.StatusCode}) cho model '{model}': {body}",
                retryAfterSeconds: classified.RetryAfterSeconds,
                rawBody: body,
                rateLimitScope: classified.RateLimitScope);

            if (classified.IsProjectRestricted)
            {
                ex.Data["IsProjectRestricted"] = true;
            }

            return ex;
        }
    }
}
