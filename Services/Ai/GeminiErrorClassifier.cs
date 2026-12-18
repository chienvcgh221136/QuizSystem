using System;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace QuizApi.Services
{
    public readonly record struct GeminiClassifiedError(
        GroqFailureKind FailureKind,
        AiRateLimitScope RateLimitScope,
        string ErrorCode,
        int? RetryAfterSeconds,
        bool IsProjectRestricted);

    public static class GeminiErrorClassifier
    {
        private static readonly Regex DurationRegex = new(
            @"^(?:(\d+)m)?([0-9]+(?:\.[0-9]+)?)s$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static GeminiClassifiedError Classify(HttpResponseMessage response, string? body)
        {
            var status = response.StatusCode;
            int? retryAfterSeconds = TryParseRetryAfterHeader(response);

            string? errorStatus = null;
            string? errorMessage = null;
            string? detailReasons = null;
            string? quotaViolationsText = null;

            if (!string.IsNullOrWhiteSpace(body))
            {
                try
                {
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object)
                    {
                        if (err.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.String)
                            errorStatus = st.GetString();
                        if (err.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.String)
                            errorMessage = msg.GetString();

                        if (err.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var detail in details.EnumerateArray())
                            {
                                if (detail.ValueKind != JsonValueKind.Object) continue;

                                if (detail.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String)
                                {
                                    detailReasons = string.Concat(detailReasons, " ", r.GetString());
                                }

                                if (detail.TryGetProperty("retryDelay", out var rd) && rd.ValueKind == JsonValueKind.String)
                                {
                                    var parsedDelay = TryParseGoogleDuration(rd.GetString());
                                    if (parsedDelay.HasValue)
                                    {
                                        retryAfterSeconds = parsedDelay.Value;
                                    }
                                }

                                if (detail.TryGetProperty("violations", out var violations) && violations.ValueKind == JsonValueKind.Array)
                                {
                                    foreach (var v in violations.EnumerateArray())
                                    {
                                        if (v.ValueKind != JsonValueKind.Object) continue;
                                        if (v.TryGetProperty("quotaId", out var qid) && qid.ValueKind == JsonValueKind.String)
                                            quotaViolationsText = string.Concat(quotaViolationsText, " ", qid.GetString());
                                        if (v.TryGetProperty("quotaMetric", out var qm) && qm.ValueKind == JsonValueKind.String)
                                            quotaViolationsText = string.Concat(quotaViolationsText, " ", qm.GetString());
                                        if (v.TryGetProperty("description", out var desc) && desc.ValueKind == JsonValueKind.String)
                                            quotaViolationsText = string.Concat(quotaViolationsText, " ", desc.GetString());
                                        if (v.TryGetProperty("subject", out var subj) && subj.ValueKind == JsonValueKind.String)
                                            quotaViolationsText = string.Concat(quotaViolationsText, " ", subj.GetString());
                                    }
                                }
                            }
                        }
                    }
                }
                catch (JsonException)
                {
                    // Fallback to raw status & body text classification
                }
            }

            var combinedLower = string.Concat(errorStatus, " ", errorMessage, " ", detailReasons, " ", quotaViolationsText, " ", body)
                .ToLowerInvariant();

            if (status == HttpStatusCode.BadRequest || string.Equals(errorStatus, "INVALID_ARGUMENT", StringComparison.OrdinalIgnoreCase))
            {
                return new GeminiClassifiedError(GroqFailureKind.BadRequest, AiRateLimitScope.None, "AI_BAD_REQUEST", null, false);
            }

            if (status == HttpStatusCode.Unauthorized || string.Equals(errorStatus, "UNAUTHENTICATED", StringComparison.OrdinalIgnoreCase))
            {
                return new GeminiClassifiedError(GroqFailureKind.AuthError, AiRateLimitScope.None, "AI_AUTH_ERROR", null, false);
            }

            if (status == HttpStatusCode.Forbidden || string.Equals(errorStatus, "PERMISSION_DENIED", StringComparison.OrdinalIgnoreCase))
            {
                return new GeminiClassifiedError(GroqFailureKind.AuthError, AiRateLimitScope.None, "AI_AUTH_ERROR", null, IsProjectRestricted: true);
            }

            if (status == HttpStatusCode.NotFound || string.Equals(errorStatus, "NOT_FOUND", StringComparison.OrdinalIgnoreCase))
            {
                return new GeminiClassifiedError(GroqFailureKind.ModelUnavailable, AiRateLimitScope.None, "MODEL_UNAVAILABLE", null, false);
            }

            if (status == HttpStatusCode.TooManyRequests || string.Equals(errorStatus, "RESOURCE_EXHAUSTED", StringComparison.OrdinalIgnoreCase))
            {
                var scope = ClassifyRateLimitScope(quotaViolationsText, errorMessage, detailReasons);
                return new GeminiClassifiedError(
                    GroqFailureKind.RateLimited,
                    scope,
                    "RATE_LIMITED",
                    retryAfterSeconds ?? 15,
                    IsProjectRestricted: false);
            }

            if (status == HttpStatusCode.RequestEntityTooLarge || combinedLower.Contains("context_length", StringComparison.Ordinal))
            {
                return new GeminiClassifiedError(GroqFailureKind.ContextTooLong, AiRateLimitScope.None, "CONTEXT_TOO_LONG", null, false);
            }

            return new GeminiClassifiedError(
                GroqFailureKind.UpstreamError,
                AiRateLimitScope.None,
                "AI_SERVICE_UNAVAILABLE",
                retryAfterSeconds,
                IsProjectRestricted: false);
        }

        private static AiRateLimitScope ClassifyRateLimitScope(string? quotaViolations, string? errorMessage, string? detailReasons)
        {
            var text = string.Concat(quotaViolations, " ", errorMessage, " ", detailReasons).ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(text))
            {
                return AiRateLimitScope.Unknown;
            }

            if (text.Contains("perday", StringComparison.Ordinal) ||
                text.Contains("per_day", StringComparison.Ordinal) ||
                text.Contains("daily", StringComparison.Ordinal) ||
                text.Contains("requests per day", StringComparison.Ordinal) ||
                text.Contains("tokens per day", StringComparison.Ordinal))
            {
                return AiRateLimitScope.DailyLimit;
            }

            if (text.Contains("perproject", StringComparison.Ordinal) ||
                text.Contains("per_project", StringComparison.Ordinal) ||
                text.Contains("project", StringComparison.Ordinal) ||
                text.Contains("spend", StringComparison.Ordinal) ||
                text.Contains("billing", StringComparison.Ordinal))
            {
                return AiRateLimitScope.ProjectRateLimit;
            }

            if (text.Contains("permodel", StringComparison.Ordinal) ||
                text.Contains("per_model", StringComparison.Ordinal) ||
                text.Contains("model", StringComparison.Ordinal))
            {
                return AiRateLimitScope.ModelRateLimit;
            }

            return AiRateLimitScope.Unknown;
        }

        private static int? TryParseRetryAfterHeader(HttpResponseMessage response)
        {
            if (response.Headers.RetryAfter == null) return null;
            if (response.Headers.RetryAfter.Delta.HasValue)
            {
                return Math.Max(1, (int)Math.Ceiling(response.Headers.RetryAfter.Delta.Value.TotalSeconds));
            }
            if (response.Headers.RetryAfter.Date.HasValue)
            {
                var diff = response.Headers.RetryAfter.Date.Value - DateTimeOffset.UtcNow;
                if (diff.TotalSeconds > 0)
                {
                    return Math.Max(1, (int)Math.Ceiling(diff.TotalSeconds));
                }
            }
            return null;
        }

        private static int? TryParseGoogleDuration(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            var match = DurationRegex.Match(raw.Trim());
            if (!match.Success) return null;

            double mins = match.Groups[1].Success && double.TryParse(match.Groups[1].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out var m) ? m : 0;
            double secs = double.TryParse(match.Groups[2].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out var s) ? s : 0;
            var total = mins * 60.0 + secs;
            return total > 0 ? Math.Max(1, (int)Math.Ceiling(total)) : null;
        }
    }
}
