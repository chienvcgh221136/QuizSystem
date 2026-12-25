using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Configuration;

namespace QuizApi.Services
{
    public sealed class AiResilienceOptions
    {
        public const string DefaultGroqTextModel = "openai/gpt-oss-20b";
        public static readonly string[] DefaultGroqTextFallbackModels = { "openai/gpt-oss-120b" };
        public const string DefaultGroqVisionModel = "qwen/qwen3.8-27b";
        public const string DefaultGroqPromptGuardModel = "meta-llama/llama-prompt-guard-2-22m";

        public const string DefaultGeminiTextModel = "gemini-3.5-flash-lite";
        public static readonly string[] DefaultGeminiTextFallbackModels = { "gemini-3.8-flash" };
        public const string DefaultGeminiVisionModel = "gemini-3.8-flash";
        public static readonly string[] DefaultGeminiVisionFallbackModels = { "gemini-3.5-flash-lite" };

        public string GroqTextModel { get; set; } = DefaultGroqTextModel;
        public string[] GroqTextFallbackModels { get; set; } = DefaultGroqTextFallbackModels.ToArray();
        public string GroqVisionModel { get; set; } = DefaultGroqVisionModel;
        public string[] GroqVisionFallbackModels { get; set; } = Array.Empty<string>();
        public int GroqVisionOtpmLimit { get; set; } = 1000;
        public bool PromptGuardEnabled { get; set; } = true;
        public string GroqPromptGuardModel { get; set; } = DefaultGroqPromptGuardModel;
        public double PromptGuardThreshold { get; set; } = 0.85;
        public int PromptGuardTimeoutMs { get; set; } = 2000;

        public string GeminiApiKey { get; set; } = string.Empty;
        public string GeminiTextModel { get; set; } = DefaultGeminiTextModel;
        public string[] GeminiTextFallbackModels { get; set; } = DefaultGeminiTextFallbackModels.ToArray();
        public string GeminiVisionModel { get; set; } = DefaultGeminiVisionModel;
        public string[] GeminiVisionFallbackModels { get; set; } = DefaultGeminiVisionFallbackModels.ToArray();
        public int GeminiMaxConcurrency { get; set; } = 4;
        public int GeminiVisionMaxConcurrency { get; set; } = 2;
        public int GeminiQueueTimeoutMs { get; set; } = 2000;
        public string GeminiThinkingLevel { get; set; } = "LOW";

        public int ProviderCbFailureThreshold { get; set; } = 3;
        public int ProviderCbCooldownSeconds { get; set; } = 45;
        public int ProviderCbRestrictedCooldownSeconds { get; set; } = 900;
        public int ModelCbFailureThreshold { get; set; } = 2;
        public int ModelCbCooldownSeconds { get; set; } = 30;
        public int HalfOpenProbeTimeoutSeconds { get; set; } = 30;

        public bool DailyQuotaEnabled { get; set; } = true;
        public int UserDailyLimit { get; set; } = 30;
        public int AdminDailyLimit { get; set; } = 0;
        public bool RefundOnPostDispatchTimeout { get; set; } = false;
        public int MaxInMemoryReservations { get; set; } = 50000;

        public int TutorTotalTimeoutSeconds { get; set; } = 120;
        public int AskTotalTimeoutSeconds { get; set; } = 180;
        public int WrongQuestionsTotalTimeoutSeconds { get; set; } = 180;
        public int VisionTotalTimeoutSeconds { get; set; } = 270;
        public int StandardReservationTtlSeconds { get; set; } = 300;
        public int VisionReservationTtlSeconds { get; set; } = 360;

        public int MaxRetryPerProviderAttempt { get; set; } = 1;
        public int MaxModelsPerChunk { get; set; } = 4;
        public int MaxSingleTurnProviderAttempts { get; set; } = 8;
        public int MaxChunkProviderAttempts { get; set; } = 6;
        public int MaxTotalVisionProviderAttempts { get; set; } = 60;

        public int MaxPdfPages { get; set; } = 30;
        public int MaxVisionChunks { get; set; } = 15;
        public int MaxConcurrentVisionChunks { get; set; } = 2;
        public int MaxChunkTimeoutSeconds { get; set; } = 60;
        public int MaxChunkBytes { get; set; } = 10 * 1024 * 1024;
        public int MaxTotalVisionBytes { get; set; } = 20 * 1024 * 1024;
        public int GroqMaxVisionImagesPerRequest { get; set; } = 3;
        public int GeminiMaxVisionImagesPerRequest { get; set; } = 10;

        public int CacheMaxEntries { get; set; } = 1000;
        public int CacheMaxEntryBytes { get; set; } = 32768;
        public int CacheMaxAnswerChars { get; set; } = 16000;
        public int CacheAbsoluteHours { get; set; } = 24;
        public int CacheSlidingHours { get; set; } = 6;

        public string LogHashSecret { get; set; } = string.Empty;

        public static AiResilienceOptions FromConfiguration(IConfiguration configuration)
        {
            ArgumentNullException.ThrowIfNull(configuration);

            var options = new AiResilienceOptions();

            var groqText = FirstNonEmpty(
                Environment.GetEnvironmentVariable("GROQ_MODEL"),
                configuration["GroqSettings:Model"],
                DefaultGroqTextModel);
            options.GroqTextModel = groqText;

            options.GroqTextFallbackModels = NormalizeModelList(
                ReadModelList(configuration, "GROQ_FALLBACK_MODELS", "GroqSettings:FallbackModels", DefaultGroqTextFallbackModels),
                excludePrimary: options.GroqTextModel);

            var groqVision = FirstNonEmpty(
                Environment.GetEnvironmentVariable("GROQ_VISION_MODEL"),
                configuration["GroqSettings:VisionModel"],
                DefaultGroqVisionModel);
            options.GroqVisionModel = groqVision;

            options.GroqVisionFallbackModels = NormalizeModelList(
                ReadModelList(configuration, "GROQ_VISION_FALLBACK_MODELS", "GroqSettings:VisionFallbackModels", Array.Empty<string>()),
                excludePrimary: options.GroqVisionModel);

            options.GroqVisionOtpmLimit = ReadInt(configuration, "GROQ_VISION_OTPM_LIMIT", "GroqSettings:VisionOtpmLimit", 1000);
            options.PromptGuardEnabled = ReadBool(configuration, "GROQ_PROMPT_GUARD_ENABLED", "GroqSettings:PromptGuardEnabled", true);
            options.GroqPromptGuardModel = FirstNonEmpty(
                Environment.GetEnvironmentVariable("GROQ_PROMPT_GUARD_MODEL"),
                configuration["GroqSettings:PromptGuardModel"],
                DefaultGroqPromptGuardModel);
            options.PromptGuardTimeoutMs = ReadInt(configuration, "GROQ_PROMPT_GUARD_TIMEOUT_MS", "GroqSettings:PromptGuardTimeoutMs", 2000);

            options.GeminiApiKey = FirstNonEmpty(
                Environment.GetEnvironmentVariable("GEMINI_API_KEY"),
                configuration["GeminiSettings:ApiKey"],
                string.Empty);

            options.GeminiTextModel = FirstNonEmpty(
                Environment.GetEnvironmentVariable("GEMINI_TEXT_MODEL"),
                configuration["GeminiSettings:TextModel"],
                DefaultGeminiTextModel);

            options.GeminiTextFallbackModels = NormalizeModelList(
                ReadModelList(configuration, "GEMINI_TEXT_FALLBACK_MODELS", "GeminiSettings:TextFallbackModels", DefaultGeminiTextFallbackModels),
                excludePrimary: options.GeminiTextModel);

            options.GeminiVisionModel = FirstNonEmpty(
                Environment.GetEnvironmentVariable("GEMINI_VISION_MODEL"),
                configuration["GeminiSettings:VisionModel"],
                DefaultGeminiVisionModel);

            options.GeminiVisionFallbackModels = NormalizeModelList(
                ReadModelList(configuration, "GEMINI_VISION_FALLBACK_MODELS", "GeminiSettings:VisionFallbackModels", DefaultGeminiVisionFallbackModels),
                excludePrimary: options.GeminiVisionModel);

            options.GeminiMaxConcurrency = ReadInt(configuration, "GEMINI_MAX_CONCURRENCY", "GeminiSettings:MaxConcurrency", 4);
            options.GeminiVisionMaxConcurrency = ReadInt(configuration, "GEMINI_VISION_MAX_CONCURRENCY", "GeminiSettings:VisionMaxConcurrency", 2);
            options.GeminiQueueTimeoutMs = ReadInt(configuration, "GEMINI_QUEUE_TIMEOUT_MS", "GeminiSettings:QueueTimeoutMs", 2000);
            options.GeminiThinkingLevel = FirstNonEmpty(
                Environment.GetEnvironmentVariable("GEMINI_THINKING_LEVEL"),
                configuration["GeminiSettings:ThinkingLevel"],
                "LOW");

            options.DailyQuotaEnabled = ReadBool(configuration, "AI_DAILY_QUOTA_ENABLED", "AiQuotaSettings:DailyQuotaEnabled", true);
            options.UserDailyLimit = ReadInt(configuration, "AI_USER_DAILY_LIMIT", "AiQuotaSettings:UserDailyLimit", 30);
            options.AdminDailyLimit = ReadInt(configuration, "AI_ADMIN_DAILY_LIMIT", "AiQuotaSettings:AdminDailyLimit", 0);
            options.RefundOnPostDispatchTimeout = ReadBool(configuration, "AI_REFUND_ON_POST_DISPATCH_TIMEOUT", "AiQuotaSettings:RefundOnPostDispatchTimeout", false);
            options.MaxInMemoryReservations = ReadInt(configuration, "AI_MAX_IN_MEMORY_RESERVATIONS", "AiQuotaSettings:MaxInMemoryReservations", 50000);

            options.TutorTotalTimeoutSeconds = ReadInt(configuration, null, "AiQuotaSettings:TutorTotalTimeoutSeconds", 120);
            options.AskTotalTimeoutSeconds = ReadInt(configuration, null, "AiQuotaSettings:AskTotalTimeoutSeconds", 180);
            options.WrongQuestionsTotalTimeoutSeconds = ReadInt(configuration, null, "AiQuotaSettings:WrongQuestionsTotalTimeoutSeconds", 180);
            options.VisionTotalTimeoutSeconds = ReadInt(configuration, null, "AiQuotaSettings:VisionTotalTimeoutSeconds", 270);
            options.StandardReservationTtlSeconds = ReadInt(configuration, null, "AiQuotaSettings:StandardReservationTtlSeconds", 300);
            options.VisionReservationTtlSeconds = ReadInt(configuration, null, "AiQuotaSettings:VisionReservationTtlSeconds", 360);

            options.MaxRetryPerProviderAttempt = ReadInt(configuration, null, "AiQuotaSettings:MaxRetryPerProviderAttempt", 1);
            options.MaxModelsPerChunk = ReadInt(configuration, null, "AiQuotaSettings:MaxModelsPerChunk", 4);
            options.MaxSingleTurnProviderAttempts = ReadInt(configuration, null, "AiQuotaSettings:MaxSingleTurnProviderAttempts", 8);
            options.MaxChunkProviderAttempts = ReadInt(configuration, null, "AiQuotaSettings:MaxChunkProviderAttempts", 6);
            options.MaxTotalVisionProviderAttempts = ReadInt(configuration, null, "AiQuotaSettings:MaxTotalVisionProviderAttempts", 60);

            options.MaxPdfPages = ReadInt(configuration, null, "AiVisionLimits:MaxPdfPages", 30);
            options.MaxVisionChunks = ReadInt(configuration, null, "AiVisionLimits:MaxVisionChunks", 15);
            options.MaxConcurrentVisionChunks = ReadInt(configuration, null, "AiVisionLimits:MaxConcurrentVisionChunks", 2);
            options.MaxChunkTimeoutSeconds = ReadInt(configuration, null, "AiVisionLimits:MaxChunkTimeoutSeconds", 60);
            options.MaxChunkBytes = ReadInt(configuration, null, "AiVisionLimits:MaxChunkBytes", 10 * 1024 * 1024);
            options.MaxTotalVisionBytes = ReadInt(configuration, null, "AiVisionLimits:MaxTotalVisionBytes", 20 * 1024 * 1024);
            options.GroqMaxVisionImagesPerRequest = ReadInt(configuration, null, "AiVisionLimits:GroqMaxVisionImagesPerRequest", 3);
            options.GeminiMaxVisionImagesPerRequest = ReadInt(configuration, null, "AiVisionLimits:GeminiMaxVisionImagesPerRequest", 10);

            options.CacheMaxEntries = ReadInt(configuration, null, "AiCacheSettings:MaxEntries", 1000);
            options.CacheMaxEntryBytes = ReadInt(configuration, null, "AiCacheSettings:MaxEntryBytes", 32768);
            options.CacheMaxAnswerChars = ReadInt(configuration, null, "AiCacheSettings:MaxAnswerChars", 16000);
            options.CacheAbsoluteHours = ReadInt(configuration, null, "AiCacheSettings:AbsoluteHours", 24);
            options.CacheSlidingHours = ReadInt(configuration, null, "AiCacheSettings:SlidingHours", 6);

            options.LogHashSecret = FirstNonEmpty(
                Environment.GetEnvironmentVariable("AI_LOG_HASH_SECRET"),
                configuration["AiQuotaSettings:LogHashSecret"],
                string.Empty);

            return options;
        }

        public static string[] NormalizeModelList(IEnumerable<string>? models, string? excludePrimary = null)
        {
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (!string.IsNullOrWhiteSpace(excludePrimary))
            {
                seen.Add(excludePrimary.Trim());
            }

            if (models != null)
            {
                foreach (var raw in models)
                {
                    if (string.IsNullOrWhiteSpace(raw))
                    {
                        continue;
                    }

                    var trimmed = raw.Trim();
                    if (seen.Add(trimmed))
                    {
                        result.Add(trimmed);
                    }
                }
            }

            return result.ToArray();
        }

        private static string FirstNonEmpty(params string?[] candidates)
        {
            foreach (var c in candidates)
            {
                if (!string.IsNullOrWhiteSpace(c))
                {
                    return c.Trim();
                }
            }

            return string.Empty;
        }

        private static string[] ReadModelList(
            IConfiguration configuration,
            string envVarName,
            string configKey,
            string[] defaultValues)
        {
            var envRaw = Environment.GetEnvironmentVariable(envVarName);
            if (envRaw != null)
            {
                return envRaw
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            }

            var section = configuration.GetSection(configKey);
            if (section.Exists())
            {
                var children = section.GetChildren().Select(c => c.Value).Where(v => !string.IsNullOrWhiteSpace(v)).Cast<string>().ToArray();
                if (children.Length > 0)
                {
                    return children;
                }

                if (section.Value != null)
                {
                    return section.Value
                        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                }

                return Array.Empty<string>();
            }

            return defaultValues;
        }

        private static int ReadInt(IConfiguration configuration, string? envVarName, string configKey, int defaultValue)
        {
            if (!string.IsNullOrWhiteSpace(envVarName))
            {
                var envRaw = Environment.GetEnvironmentVariable(envVarName);
                if (int.TryParse(envRaw, out var envParsed))
                {
                    return envParsed;
                }
            }

            if (int.TryParse(configuration[configKey], out var cfgParsed))
            {
                return cfgParsed;
            }

            return defaultValue;
        }

        private static bool ReadBool(IConfiguration configuration, string? envVarName, string configKey, bool defaultValue)
        {
            if (!string.IsNullOrWhiteSpace(envVarName))
            {
                var envRaw = Environment.GetEnvironmentVariable(envVarName);
                if (bool.TryParse(envRaw, out var envParsed))
                {
                    return envParsed;
                }
            }

            if (bool.TryParse(configuration[configKey], out var cfgParsed))
            {
                return cfgParsed;
            }

            return defaultValue;
        }
    }

    public static class AiConfigurationValidator
    {
        private const int MaxModelsPerProviderChain = 4;

        public static void Validate(AiResilienceOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);

            if (string.IsNullOrWhiteSpace(options.GroqTextModel))
            {
                throw new InvalidOperationException("GroqTextModel must not be empty.");
            }

            if (string.IsNullOrWhiteSpace(options.GroqVisionModel))
            {
                throw new InvalidOperationException("GroqVisionModel must not be empty.");
            }

            options.GroqTextFallbackModels = AiResilienceOptions.NormalizeModelList(options.GroqTextFallbackModels, options.GroqTextModel);
            options.GroqVisionFallbackModels = AiResilienceOptions.NormalizeModelList(options.GroqVisionFallbackModels, options.GroqVisionModel);

            ValidateChainLength("Groq Text", 1 + options.GroqTextFallbackModels.Length);
            ValidateChainLength("Groq Vision", 1 + options.GroqVisionFallbackModels.Length);

            ValidateNoTextOnlyModelInVisionList("GroqVisionModel", new[] { options.GroqVisionModel });
            ValidateNoTextOnlyModelInVisionList("GroqVisionFallbackModels", options.GroqVisionFallbackModels);

            if (!string.IsNullOrWhiteSpace(options.GeminiApiKey))
            {
                if (string.IsNullOrWhiteSpace(options.GeminiTextModel))
                {
                    throw new InvalidOperationException("GeminiTextModel must not be empty when GeminiApiKey is configured.");
                }

                if (string.IsNullOrWhiteSpace(options.GeminiVisionModel))
                {
                    throw new InvalidOperationException("GeminiVisionModel must not be empty when GeminiApiKey is configured.");
                }

                options.GeminiTextFallbackModels = AiResilienceOptions.NormalizeModelList(options.GeminiTextFallbackModels, options.GeminiTextModel);
                options.GeminiVisionFallbackModels = AiResilienceOptions.NormalizeModelList(options.GeminiVisionFallbackModels, options.GeminiVisionModel);

                ValidateChainLength("Gemini Text", 1 + options.GeminiTextFallbackModels.Length);
                ValidateChainLength("Gemini Vision", 1 + options.GeminiVisionFallbackModels.Length);
                ValidateNoTextOnlyModelInVisionList("GeminiVisionModel", new[] { options.GeminiVisionModel });
                ValidateNoTextOnlyModelInVisionList("GeminiVisionFallbackModels", options.GeminiVisionFallbackModels);
            }

            if (options.GeminiMaxConcurrency <= 0)
            {
                throw new InvalidOperationException("GeminiMaxConcurrency must be greater than 0.");
            }

            if (options.GeminiVisionMaxConcurrency <= 0)
            {
                throw new InvalidOperationException("GeminiVisionMaxConcurrency must be greater than 0.");
            }

            if (options.GeminiVisionMaxConcurrency > options.GeminiMaxConcurrency)
            {
                throw new InvalidOperationException("GeminiVisionMaxConcurrency must be <= GeminiMaxConcurrency.");
            }

            if (options.GeminiQueueTimeoutMs <= 0)
            {
                throw new InvalidOperationException("GeminiQueueTimeoutMs must be greater than 0.");
            }

            if (options.MaxPdfPages <= 0)
            {
                throw new InvalidOperationException("MaxPdfPages must be greater than 0.");
            }

            if (options.MaxVisionChunks <= 0)
            {
                throw new InvalidOperationException("MaxVisionChunks must be greater than 0.");
            }

            if (options.MaxConcurrentVisionChunks <= 0)
            {
                throw new InvalidOperationException("MaxConcurrentVisionChunks must be greater than 0.");
            }

            if (options.MaxChunkTimeoutSeconds <= 0)
            {
                throw new InvalidOperationException("MaxChunkTimeoutSeconds must be greater than 0.");
            }

            if (options.MaxChunkBytes <= 0 || options.MaxTotalVisionBytes <= 0)
            {
                throw new InvalidOperationException("MaxChunkBytes and MaxTotalVisionBytes must be greater than 0.");
            }

            if (options.MaxModelsPerChunk <= 0 || options.MaxRetryPerProviderAttempt < 0 ||
                options.MaxSingleTurnProviderAttempts <= 0 || options.MaxChunkProviderAttempts <= 0 ||
                options.MaxTotalVisionProviderAttempts <= 0)
            {
                throw new InvalidOperationException("Retry and provider attempt limits must be valid positive values.");
            }

            if (options.UserDailyLimit < 0 || options.AdminDailyLimit < 0 || options.MaxInMemoryReservations <= 0)
            {
                throw new InvalidOperationException("Daily quota limits must be non-negative and MaxInMemoryReservations > 0.");
            }

            if (options.TutorTotalTimeoutSeconds <= 0 || options.AskTotalTimeoutSeconds <= 0 ||
                options.WrongQuestionsTotalTimeoutSeconds <= 0 || options.VisionTotalTimeoutSeconds <= 0)
            {
                throw new InvalidOperationException("Endpoint total timeouts must be greater than 0.");
            }

            ValidateReservationTtl("Tutor", options.StandardReservationTtlSeconds, options.TutorTotalTimeoutSeconds);
            ValidateReservationTtl("Ask", options.StandardReservationTtlSeconds, options.AskTotalTimeoutSeconds);
            ValidateReservationTtl("WrongQuestions", options.StandardReservationTtlSeconds, options.WrongQuestionsTotalTimeoutSeconds);
            ValidateReservationTtl("Vision", options.VisionReservationTtlSeconds, options.VisionTotalTimeoutSeconds);

            if (options.CacheMaxEntries <= 0 || options.CacheMaxEntryBytes <= 0 || options.CacheMaxAnswerChars <= 0)
            {
                throw new InvalidOperationException("Cache limits must be greater than 0.");
            }
        }

        private static void ValidateChainLength(string label, int count)
        {
            if (count > MaxModelsPerProviderChain)
            {
                throw new InvalidOperationException($"{label} model chain cannot exceed {MaxModelsPerProviderChain} models (found {count}).");
            }
        }

        private static void ValidateNoTextOnlyModelInVisionList(string fieldName, IEnumerable<string> models)
        {
            foreach (var model in models)
            {
                if (IsKnownTextOnlyModel(model))
                {
                    throw new InvalidOperationException($"Text-only model '{model}' is not allowed in {fieldName}.");
                }
            }
        }

        private static bool IsKnownTextOnlyModel(string model)
        {
            if (string.IsNullOrWhiteSpace(model))
            {
                return false;
            }

            var lower = model.Trim().ToLowerInvariant();
            return lower.StartsWith("openai/gpt-oss-", StringComparison.Ordinal)
                || lower.StartsWith("llama-", StringComparison.Ordinal)
                || lower.StartsWith("llama3-", StringComparison.Ordinal)
                || lower.Contains("mixtral", StringComparison.Ordinal)
                || lower.Contains("gemma", StringComparison.Ordinal);
        }

        private static void ValidateReservationTtl(string endpointName, int reservationTtlSeconds, int endpointTotalTimeoutSeconds)
        {
            var requiredMinimum = endpointTotalTimeoutSeconds + 60;
            if (reservationTtlSeconds < requiredMinimum)
            {
                throw new InvalidOperationException(
                    $"ReservationTtl ({reservationTtlSeconds}s) for {endpointName} must be >= EndpointTotalTimeout + 60s ({requiredMinimum}s).");
            }
        }
    }
}
