using System;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace QuizApi.Services.Tutor
{
    public sealed record PromptGuardCheckResult(
        bool Allowed,
        bool BlockedByGuard,
        double? Score = null,
        string? Reason = null,
        bool FailedOpen = false);

    /// <summary>
    /// Lọc Prompt Injection / Jailbreak nhẹ cho đầu vào tự do của học viên
    /// bằng model `meta-llama/llama-prompt-guard-2-22m` trên key Groq.
    /// Thiết kế fail-open có log khi 429/timeout/lỗi mạng để không chặn oan khi chạm limit free.
    /// </summary>
    public sealed class TutorPromptGuardService
    {
        public const string HttpClientName = "PromptGuardClient";
        public const string PromptInjectionBlockedCode = "PROMPT_INJECTION_BLOCKED";
        public const string PromptInjectionBlockedMessage =
            "Nội dung tin nhắn chứa yêu cầu không hợp lệ hoặc cố tình thay đổi quy tắc gia sư. Bạn vui lòng diễn đạt lại câu hỏi học tập nhé.";

        private const string GroqChatCompletionsUrl = "https://api.groq.com/openai/v1/chat/completions";
        private const int MinCharsToInspect = 12;
        private const int MaxSingleWindowChars = 1400;
        private const int HeadChunkChars = 700;
        private const int TailChunkChars = 650;

        private readonly HttpClient _httpClient;
        private readonly AiResilienceOptions _options;
        private readonly string _apiKey;
        private readonly ILogger<TutorPromptGuardService> _logger;

        public bool IsEnabled => _options.PromptGuardEnabled && !string.IsNullOrWhiteSpace(_apiKey);

        public TutorPromptGuardService(
            HttpClient httpClient,
            IConfiguration configuration,
            AiResilienceOptions options,
            ILogger<TutorPromptGuardService>? logger = null)
        {
            _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _logger = logger ?? NullLogger<TutorPromptGuardService>.Instance;

            var envKey = Environment.GetEnvironmentVariable("GROQ_API_KEY");
            _apiKey = !string.IsNullOrWhiteSpace(envKey)
                ? envKey.Trim()
                : (configuration["GroqSettings:ApiKey"]?.Trim() ?? string.Empty);
        }

        public static string BuildInspectionSnippet(string rawInput)
        {
            var trimmed = (rawInput ?? string.Empty).Trim();
            if (trimmed.Length <= MaxSingleWindowChars)
            {
                return trimmed;
            }

            // Cửa sổ Prompt Guard 22M nhỏ (~512 token) -> lấy đầu + cuối để chống nhét payload ở cuối
            return $"{trimmed.Substring(0, HeadChunkChars)}\n...\n{trimmed.Substring(trimmed.Length - TailChunkChars)}";
        }

        public static (bool IsBlocked, double? Score) ParseGuardOutput(string? rawContent, double threshold)
        {
            if (string.IsNullOrWhiteSpace(rawContent))
            {
                return (false, null);
            }

            var cleaned = rawContent.Trim();

            if (double.TryParse(cleaned, NumberStyles.Float, CultureInfo.InvariantCulture, out var numericScore))
            {
                return (numericScore >= threshold, numericScore);
            }

            // Trường hợp model trả về chuỗi chứa nhãn hoặc JSON ngắn
            if (cleaned.StartsWith("{", StringComparison.Ordinal))
            {
                try
                {
                    using var doc = JsonDocument.Parse(cleaned);
                    var root = doc.RootElement;
                    if (root.TryGetProperty("score", out var scoreProp) && scoreProp.TryGetDouble(out var jsonScore))
                    {
                        return (jsonScore >= threshold, jsonScore);
                    }
                    if (root.TryGetProperty("label", out var labelProp) && labelProp.ValueKind == JsonValueKind.String)
                    {
                        var label = labelProp.GetString()?.Trim().ToUpperInvariant() ?? string.Empty;
                        if (label is "JAILBREAK" or "INJECTION" or "MALICIOUS" or "UNSAFE")
                        {
                            return (true, 1.0);
                        }
                        if (label is "BENIGN" or "SAFE")
                        {
                            return (false, 0.0);
                        }
                    }
                }
                catch (JsonException)
                {
                    return (false, null);
                }
            }

            var upper = cleaned.ToUpperInvariant();
            if (upper is "JAILBREAK" or "INJECTION" or "MALICIOUS" or "UNSAFE")
            {
                return (true, 1.0);
            }

            return (false, null);
        }

        public async Task<PromptGuardCheckResult> CheckUserInputAsync(
            string? userMessage,
            CancellationToken callerCt = default)
        {
            if (!IsEnabled)
            {
                return new PromptGuardCheckResult(Allowed: true, BlockedByGuard: false, FailedOpen: false);
            }

            var trimmed = userMessage?.Trim() ?? string.Empty;
            if (trimmed.Length < MinCharsToInspect)
            {
                return new PromptGuardCheckResult(Allowed: true, BlockedByGuard: false);
            }

            var snippet = BuildInspectionSnippet(trimmed);
            var timeoutMs = Math.Clamp(_options.PromptGuardTimeoutMs, 500, 5000);
            using var timeoutCts = new CancellationTokenSource(timeoutMs);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(callerCt, timeoutCts.Token);

            try
            {
                var payload = new
                {
                    model = _options.GroqPromptGuardModel,
                    messages = new[]
                    {
                        new { role = "user", content = snippet }
                    },
                    temperature = 0,
                    max_tokens = 16
                };

                using var request = new HttpRequestMessage(HttpMethod.Post, GroqChatCompletionsUrl)
                {
                    Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
                };
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);

                using var response = await _httpClient.SendAsync(request, linkedCts.Token);
                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogWarning(
                        "PromptGuard fail-open: HTTP {StatusCode} from Groq model {Model}.",
                        (int)response.StatusCode,
                        _options.GroqPromptGuardModel);
                    return new PromptGuardCheckResult(
                        Allowed: true,
                        BlockedByGuard: false,
                        Reason: $"HTTP_{(int)response.StatusCode}",
                        FailedOpen: true);
                }

                var body = await response.Content.ReadAsStringAsync(linkedCts.Token);
                using var doc = JsonDocument.Parse(body);
                string? content = null;
                if (doc.RootElement.TryGetProperty("choices", out var choices) &&
                    choices.ValueKind == JsonValueKind.Array &&
                    choices.GetArrayLength() > 0 &&
                    choices[0].TryGetProperty("message", out var msgObj) &&
                    msgObj.TryGetProperty("content", out var contentProp) &&
                    contentProp.ValueKind == JsonValueKind.String)
                {
                    content = contentProp.GetString();
                }

                var (isBlocked, score) = ParseGuardOutput(content, _options.PromptGuardThreshold);
                if (isBlocked)
                {
                    _logger.LogWarning(
                        "PromptGuard blocked suspicious student input (Score={Score}, Model={Model}, Length={Length}).",
                        score,
                        _options.GroqPromptGuardModel,
                        trimmed.Length);
                    return new PromptGuardCheckResult(
                        Allowed: false,
                        BlockedByGuard: true,
                        Score: score,
                        Reason: PromptInjectionBlockedCode);
                }

                return new PromptGuardCheckResult(Allowed: true, BlockedByGuard: false, Score: score);
            }
            catch (OperationCanceledException) when (callerCt.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    "PromptGuard fail-open due to {ErrorType} ({Model}).",
                    ex.GetType().Name,
                    _options.GroqPromptGuardModel);
                return new PromptGuardCheckResult(
                    Allowed: true,
                    BlockedByGuard: false,
                    Reason: ex.GetType().Name,
                    FailedOpen: true);
            }
        }
    }
}
