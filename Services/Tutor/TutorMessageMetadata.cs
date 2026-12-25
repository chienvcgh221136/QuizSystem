using System;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;
using QuizApi.Models;

namespace QuizApi.Services.Tutor
{
    public sealed class TutorMessageMetadata
    {
        public const int CurrentSchemaVersion = 1;
        public const string StatusComplete = "complete";
        public const string StatusIncomplete = "incomplete";

        public const string ReasonLength = "length";
        public const string ReasonStreamInterrupted = "stream_interrupted";
        public const string ReasonClientAborted = "client_aborted";
        public const string ReasonTimeout = "timeout";
        public const string ReasonInternalCanceled = "internal_canceled";
        public const string ReasonError = "error";

        public const int MaxContinueSuccessCount = 3;
        public const int MaxContinueFailureCount = 3;
        public static readonly TimeSpan ClaimTtl = TimeSpan.FromSeconds(150);

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.Never
        };

        [JsonPropertyName("v")]
        public int Version { get; set; } = CurrentSchemaVersion;

        [JsonPropertyName("status")]
        public string Status { get; set; } = StatusComplete;

        [JsonPropertyName("reason")]
        public string? Reason { get; set; }

        [JsonPropertyName("rev")]
        public int Revision { get; set; } = 1;

        [JsonPropertyName("cont")]
        public int SuccessContinueCount { get; set; }

        [JsonPropertyName("errCont")]
        public int FailedContinueCount { get; set; }

        [JsonPropertyName("busy")]
        public bool IsContinuing { get; set; }

        [JsonPropertyName("nonce")]
        public string? ContinueNonce { get; set; }

        [JsonPropertyName("busyAt")]
        public DateTimeOffset? ContinueStartedAtUtc { get; set; }

        [JsonPropertyName("rid")]
        public int? ResolvedResultId { get; set; }

        [JsonPropertyName("qOrd")]
        public int? QuestionOrder { get; set; }

        [JsonPropertyName("qId")]
        public int? QuestionId { get; set; }

        [JsonPropertyName("vis")]
        public bool HadVisionImage { get; set; }

        /// <summary>
        /// URL Cloudinary hoặc đường dẫn local gốc (/uploads/question-images/...) — KHÔNG lưu raw base64.
        /// </summary>
        [JsonPropertyName("imgSrc")]
        public string? ImageSource { get; set; }

        /// <summary>
        /// Cờ tương thích tiến cho các lượt bị bộ lọc nội dung/Prompt Guard chặn.
        /// Khi true: ẩn khỏi GetTutorHistory và loại khỏi history gửi LLM.
        /// </summary>
        [JsonPropertyName("blocked")]
        public bool IsBlocked { get; set; }

        /// <summary>
        /// Cờ đánh dấu câu trả lời được phục vụ từ Cache tầng 1 (0 lượt gọi LLM, 0 trừ quota ngày).
        /// </summary>
        [JsonPropertyName("cache")]
        public bool FromCache { get; set; }

        [JsonIgnore]
        public bool IsComplete => string.Equals(Status, StatusComplete, StringComparison.OrdinalIgnoreCase);

        [JsonIgnore]
        public bool IsIncomplete => string.Equals(Status, StatusIncomplete, StringComparison.OrdinalIgnoreCase);

        public bool IsClaimActive(DateTimeOffset nowUtc)
        {
            return IsContinuing
                && ContinueStartedAtUtc.HasValue
                && (nowUtc - ContinueStartedAtUtc.Value) < ClaimTtl;
        }

        public bool CanContinue()
        {
            return IsIncomplete
                && !IsBlocked
                && SuccessContinueCount < MaxContinueSuccessCount
                && FailedContinueCount < MaxContinueFailureCount;
        }

        /// <summary>
        /// Chuẩn hóa lọc lịch sử dùng chung cho mọi luồng gửi LLM của Gia sư AI:
        /// chỉ giữ các lượt thuộc phiên hiện tại, đã hoàn tất (complete), không bị chặn (blocked=false),
        /// và có đủ nội dung UserMessage + AiResponse.
        /// </summary>
        public static bool IsEligibleForLlmHistory(ChatMessage? message, string sessionMetadata)
        {
            if (message == null || string.IsNullOrEmpty(sessionMetadata))
                return false;

            if (!IsInSession(message.Metadata, sessionMetadata))
                return false;

            if (string.IsNullOrWhiteSpace(message.UserMessage) || string.IsNullOrWhiteSpace(message.AiResponse))
                return false;

            var meta = ParseOrLegacy(message.Metadata, sessionMetadata);
            return meta.IsComplete && !meta.IsBlocked;
        }

        public static bool IsInSession(string? rawMetadata, string sessionMetadata)
        {
            if (string.IsNullOrEmpty(rawMetadata) || string.IsNullOrEmpty(sessionMetadata))
                return false;

            if (string.Equals(rawMetadata, sessionMetadata, StringComparison.Ordinal))
                return true;

            return rawMetadata.Length > sessionMetadata.Length
                && rawMetadata.StartsWith(sessionMetadata, StringComparison.Ordinal)
                && rawMetadata[sessionMetadata.Length] == '|';
        }

        public static TutorMessageMetadata ParseOrLegacy(string? rawMetadata, string sessionMetadata)
        {
            if (string.IsNullOrEmpty(rawMetadata) || string.Equals(rawMetadata, sessionMetadata, StringComparison.Ordinal))
            {
                return CreateLegacyComplete();
            }

            int sepIndex = rawMetadata.IndexOf('|');
            if (sepIndex < 0 || sepIndex + 1 >= rawMetadata.Length)
            {
                return CreateLegacyComplete();
            }

            var jsonPart = rawMetadata.Substring(sepIndex + 1);
            try
            {
                var parsed = JsonSerializer.Deserialize<TutorMessageMetadata>(jsonPart, JsonOptions);
                if (parsed == null)
                    return CreateLegacyComplete();

                if (parsed.Revision <= 0) parsed.Revision = 1;
                if (string.IsNullOrWhiteSpace(parsed.Status)) parsed.Status = StatusComplete;
                return parsed;
            }
            catch (JsonException)
            {
                return CreateLegacyComplete();
            }
        }

        public string Serialize(string sessionMetadata)
        {
            var json = JsonSerializer.Serialize(this, JsonOptions);
            return $"{sessionMetadata}|{json}";
        }

        public static TutorMessageMetadata CreateLegacyComplete() => new()
        {
            Version = CurrentSchemaVersion,
            Status = StatusComplete,
            Reason = null,
            Revision = 1,
            SuccessContinueCount = 0,
            FailedContinueCount = 0,
            IsContinuing = false,
            ContinueNonce = null,
            ContinueStartedAtUtc = null,
            IsBlocked = false
        };
    }
}
