using System;
using System.Net;

namespace QuizApi.Services
{
    public enum GroqCompletionStatus
    {
        Complete,     // finish_reason == "stop" && (non-stream || receivedDone == true)
        Truncated,    // finish_reason == "length"
        Interrupted   // stream đóng trước [DONE], thiếu finish_reason hợp lệ, hoặc content_filter/unknown
    }

    public enum GroqFailureKind
    {
        RateLimited,       // HTTP 429 / OTPM / TPM / cooldown từ GroqQuotaTracker
        ContextTooLong,    // HTTP 413 / context_length_exceeded
        ModelUnavailable,  // HTTP 404 / model_not_found
        HttpClientTimeout, // HttpClient.Timeout nội bộ hoặc Vision timeout hết hạn (callerCt chưa hủy)
        NetworkError,      // HttpRequestException / lỗi IO tầng kết nối
        UpstreamError,     // HTTP 5xx hoặc lỗi API khác từ Groq
        AuthError,         // HTTP 401 / 403 từ AI provider
        BadRequest,        // HTTP 400 payload/MIME không hợp lệ
        ProviderBusy,      // HTTP 503 bulkhead / capacity saturation
        SafetyBlocked      // SAFETY / RECITATION / BLOCKLIST / PROHIBITED_CONTENT / SPII
    }

    public sealed record GroqUsageInfo(
        int PromptTokens,
        int CompletionTokens,
        int TotalTokens,
        int? ReasoningTokens);

    public enum AiRoutingPreference
    {
        Default = 0,     // Groq -> Gemini fallback (Admin & mặc định hiện tại)
        GeminiFirst = 1, // Gemini -> Groq fallback
        GeminiOnly = 2   // Chỉ dùng Gemini (bảo toàn 100% 1.000 OTPM Groq Vision cho Admin)
    }

    public sealed record GroqRequestOptions(
        int? MaxTokens = null,
        string? ReasoningEffort = null,
        bool? IncludeReasoning = null,
        AiRoutingPreference RoutingPreference = AiRoutingPreference.Default);

    public sealed record GroqCompletionResult(
        string Content,
        GroqCompletionStatus Status,
        string? FinishReason,
        bool ReceivedDone,
        string ModelUsed,
        GroqUsageInfo? Usage,
        bool IsSafetyBlocked = false);

    public enum GroqStreamEventType
    {
        Delta,
        Completed,
        ResetBuffer
    }

    public sealed record GroqStreamEvent(
        GroqStreamEventType Type,
        string? DeltaContent = null,
        GroqCompletionResult? Completion = null)
    {
        public static GroqStreamEvent Delta(string content) =>
            new(GroqStreamEventType.Delta, DeltaContent: content);

        public static GroqStreamEvent Completed(GroqCompletionResult completion) =>
            new(GroqStreamEventType.Completed, Completion: completion);

        public static GroqStreamEvent ResetBuffer() =>
            new(GroqStreamEventType.ResetBuffer);
    }

    public sealed class GroqApiException : Exception
    {
        public HttpStatusCode StatusCode { get; }
        public GroqFailureKind FailureKind { get; }
        public string ErrorCode { get; }
        public int? RetryAfterSeconds { get; }
        public string? RawBody { get; }
        public int? ReportedLimit { get; }
        public int? ReportedUsed { get; }
        public AiRateLimitScope RateLimitScope { get; }
        public bool PostDispatchUncertain { get; }

        public GroqApiException(
            HttpStatusCode statusCode,
            GroqFailureKind failureKind,
            string errorCode,
            string message,
            int? retryAfterSeconds = null,
            string? rawBody = null,
            int? reportedLimit = null,
            int? reportedUsed = null,
            Exception? innerException = null,
            AiRateLimitScope rateLimitScope = AiRateLimitScope.None,
            bool postDispatchUncertain = false)
            : base(message, innerException)
        {
            StatusCode = statusCode;
            FailureKind = failureKind;
            ErrorCode = errorCode;
            RetryAfterSeconds = retryAfterSeconds;
            RawBody = rawBody;
            ReportedLimit = reportedLimit;
            ReportedUsed = reportedUsed;
            RateLimitScope = rateLimitScope;
            PostDispatchUncertain = postDispatchUncertain;
        }
    }
}
