using System;
using System.Linq;
using System.Net.Http;

namespace QuizApi.Services
{
    public static class GroqRateLimitClassifier
    {
        public static AiRateLimitScope Classify(HttpResponseMessage response, string? body)
        {
            if (response != null &&
                response.Headers.TryGetValues("x-ratelimit-scope", out var scopeValues))
            {
                var scopeHeader = scopeValues.FirstOrDefault()?.Trim().ToLowerInvariant();
                switch (scopeHeader)
                {
                    case "model":
                        return AiRateLimitScope.ModelRateLimit;
                    case "organization":
                    case "org":
                        return AiRateLimitScope.OrganizationRateLimit;
                    case "project":
                    case "workspace":
                        return AiRateLimitScope.ProjectRateLimit;
                    case "daily":
                        return AiRateLimitScope.DailyLimit;
                }
            }

            if (string.IsNullOrWhiteSpace(body))
            {
                return AiRateLimitScope.Unknown;
            }

            var lower = body.ToLowerInvariant();

            if (lower.Contains("tokens per day", StringComparison.Ordinal) ||
                lower.Contains("requests per day", StringComparison.Ordinal) ||
                lower.Contains("(tpd)", StringComparison.Ordinal) ||
                lower.Contains("(rpd)", StringComparison.Ordinal) ||
                lower.Contains("daily limit", StringComparison.Ordinal) ||
                lower.Contains("daily quota", StringComparison.Ordinal))
            {
                return AiRateLimitScope.DailyLimit;
            }

            if (lower.Contains("output tokens per minute", StringComparison.Ordinal) ||
                lower.Contains("(otpm)", StringComparison.Ordinal) ||
                lower.Contains(" otpm", StringComparison.Ordinal) ||
                lower.Contains("organization limit", StringComparison.Ordinal) ||
                lower.Contains("organization rate limit", StringComparison.Ordinal) ||
                lower.Contains("org rate limit", StringComparison.Ordinal) ||
                lower.Contains("org-wide", StringComparison.Ordinal))
            {
                return AiRateLimitScope.OrganizationRateLimit;
            }

            if (lower.Contains("project rate limit", StringComparison.Ordinal) ||
                lower.Contains("project limit", StringComparison.Ordinal) ||
                lower.Contains("workspace", StringComparison.Ordinal) ||
                lower.Contains("account limit", StringComparison.Ordinal))
            {
                return AiRateLimitScope.ProjectRateLimit;
            }

            if (lower.Contains("for model", StringComparison.Ordinal) ||
                lower.Contains("on model", StringComparison.Ordinal) ||
                lower.Contains("model_rate_limit", StringComparison.Ordinal))
            {
                return AiRateLimitScope.ModelRateLimit;
            }

            if (lower.Contains("organization", StringComparison.Ordinal) ||
                lower.Contains("org_", StringComparison.Ordinal))
            {
                return AiRateLimitScope.OrganizationRateLimit;
            }

            return AiRateLimitScope.Unknown;
        }
    }
}
