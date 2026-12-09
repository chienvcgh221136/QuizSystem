using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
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
    }

    public interface IGroqVisionClient
    {
        Task<string> ChatWithVisionAsync(
            string systemPrompt,
            List<string> base64JpegImages,
            CancellationToken cancellationToken = default);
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
    }

    public class GroqService : IGroqChatClient, IGroqVisionClient, IGroqTutorClient
    {
        private readonly HttpClient _httpClient;
        private readonly string _apiKey;
        private readonly string _model;
        private readonly string _visionModel;
        private const string DefaultVisionModel = "qwen/qwen3.8-27b";
        private static readonly string[] VisionFallbackModels =
        {
            "qwen/qwen3.8-27b",
            "qwen/qwen3.6-27b",
            "meta-models/muse-spark-open"
        };

        private const string GroqApiUrl = "https://api.groq.com/openai/v1/chat/completions";

        public GroqService(HttpClient httpClient, IConfiguration configuration)
        {
            _httpClient = httpClient;
            _apiKey = Environment.GetEnvironmentVariable("GROQ_API_KEY") ?? configuration["GroqSettings:ApiKey"]!;
            _model = Environment.GetEnvironmentVariable("GROQ_MODEL") ?? configuration["GroqSettings:Model"] ?? "llama-3.3-70b-versatile";
            _visionModel = Environment.GetEnvironmentVariable("GROQ_VISION_MODEL") ?? configuration["GroqSettings:VisionModel"] ?? DefaultVisionModel;
            
            if (string.IsNullOrEmpty(_apiKey))
            {
                throw new InvalidOperationException("GROQ_API_KEY environment variable hoặc GroqSettings:ApiKey trong appsettings.json chưa được cấu hình!");
            }
        }

        public async Task<string> ChatAsync(string userMessage)
        {
            var requestBody = new
            {
                model = _model,
                messages = new[]
                {
                    new { role = "user", content = userMessage }
                }
            };

            return await SendRequestAsync(requestBody);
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
            var messagesList = new List<object>
            {
                new { role = "system", content = systemPrompt }
            };

            if (history != null)
            {
                foreach (var msg in history)
                {
                    messagesList.Add(new { role = "user", content = msg.UserMessage });
                    messagesList.Add(new { role = "assistant", content = msg.AiResponse });
                }
            }

            messagesList.Add(new { role = "user", content = userMessage });

            object requestBody = maxTokens.HasValue
                ? new
                {
                    model = _model,
                    messages = messagesList.ToArray(),
                    max_tokens = maxTokens.Value
                }
                : new
                {
                    model = _model,
                    messages = messagesList.ToArray()
                };

            return await SendRequestAsync(requestBody, cancellationToken);
        }

        /// <summary>
        /// Gửi yêu cầu Vision (đa phương tiện) tới Groq API.
        /// Nhận vào danh sách ảnh Base64 JPEG và System Prompt, trả về text từ AI.
        /// </summary>
        /// <param name="systemPrompt">Hướng dẫn AI về cách xử lý dữ liệu.</param>
        /// <param name="base64JpegImages">Danh sách chuỗi Base64 thuần (không có data URI prefix) của từng ảnh trang.</param>
        private List<string> BuildVisionCandidateModels(bool allowTextOnlyModelFallback = false)
        {
            var candidates = new List<string>();
            if (!string.IsNullOrWhiteSpace(_visionModel))
                candidates.Add(_visionModel);

            foreach (var fallback in VisionFallbackModels)
            {
                if (!candidates.Contains(fallback, StringComparer.OrdinalIgnoreCase))
                    candidates.Add(fallback);
            }

            if (allowTextOnlyModelFallback && !string.IsNullOrWhiteSpace(_model)
                && !candidates.Contains(_model, StringComparer.OrdinalIgnoreCase))
            {
                candidates.Add(_model);
            }

            return candidates;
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
            // Xây dựng mảng content theo chuẩn OpenAI multimodal
            var contentItems = new List<object>();

            // Item đầu tiên luôn là text prompt
            contentItems.Add(new
            {
                type = "text",
                text = systemPrompt
            });

            // Tiếp theo là từng ảnh
            foreach (var base64 in base64JpegImages)
            {
                contentItems.Add(new
                {
                    type = "image_url",
                    image_url = new
                    {
                        url = $"data:image/jpeg;base64,{base64}"
                    }
                });
            }

            var candidates = BuildVisionCandidateModels(allowTextOnlyModelFallback: base64JpegImages.Count == 0);
            Exception? lastModelNotFound = null;

            foreach (var candidateModel in candidates)
            {
                var requestBody = new
                {
                    model = candidateModel,
                    messages = new[]
                    {
                        new
                        {
                            role = "user",
                            content = contentItems.ToArray()
                        }
                    },
                    // Tăng max_tokens vì đề thi có thể dài, cần output JSON đầy đủ
                    max_tokens = 8000
                };

                try
                {
                    return await SendRequestAsync(requestBody, cancellationToken);
                }
                catch (Exception ex) when (IsModelNotFoundError(ex.Message))
                {
                    lastModelNotFound = ex;
                }
            }

            throw lastModelNotFound ?? new InvalidOperationException("Không tìm thấy model Groq Vision khả dụng.");
        }

        public async IAsyncEnumerable<string> StreamChatAsync(
            string systemPrompt,
            List<ChatMessage> history,
            string userMessage,
            int? maxTokens = null,
            string? imageDataUrl = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var messagesList = new List<object>
            {
                new { role = "system", content = systemPrompt }
            };

            if (history != null)
            {
                foreach (var msg in history)
                {
                    messagesList.Add(new { role = "user", content = msg.UserMessage });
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

            var candidateModels = hasImage
                ? BuildVisionCandidateModels()
                : new List<string> { _model };

            HttpResponseMessage? response = null;
            string? lastErrorContent = null;
            System.Net.HttpStatusCode lastStatusCode = System.Net.HttpStatusCode.InternalServerError;

            foreach (var targetModel in candidateModels)
            {
                object requestBody = maxTokens.HasValue
                    ? new
                    {
                        model = targetModel,
                        messages = messagesList.ToArray(),
                        max_tokens = maxTokens.Value,
                        stream = true
                    }
                    : new
                    {
                        model = targetModel,
                        messages = messagesList.ToArray(),
                        stream = true
                    };

                var jsonRequest = JsonSerializer.Serialize(requestBody);
                using var request = new HttpRequestMessage(HttpMethod.Post, GroqApiUrl)
                {
                    Content = new StringContent(jsonRequest, Encoding.UTF8, "application/json")
                };
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);

                var candidateResponse = await _httpClient.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken);

                if (candidateResponse.IsSuccessStatusCode)
                {
                    response = candidateResponse;
                    break;
                }

                lastStatusCode = candidateResponse.StatusCode;
                lastErrorContent = await candidateResponse.Content.ReadAsStringAsync(cancellationToken);
                candidateResponse.Dispose();

                if (!hasImage || !IsModelNotFoundError($"{lastStatusCode} - {lastErrorContent}"))
                    throw new Exception($"Groq API Error: {lastStatusCode} - {lastErrorContent}");
            }

            if (response == null)
                throw new Exception($"Groq API Error: {lastStatusCode} - {lastErrorContent}");

            using var activeResponse = response;
            await using var stream = await activeResponse.Content.ReadAsStreamAsync(cancellationToken);
            using var reader = new StreamReader(stream, Encoding.UTF8);

            while (!reader.EndOfStream)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var line = await reader.ReadLineAsync(cancellationToken);
                if (string.IsNullOrWhiteSpace(line)) continue;
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;

                var payload = line.Substring(5).Trim();
                if (string.Equals(payload, "[DONE]", StringComparison.Ordinal))
                    break;

                string? deltaText = null;
                try
                {
                    using var doc = JsonDocument.Parse(payload);
                    if (doc.RootElement.TryGetProperty("choices", out var choices) &&
                        choices.ValueKind == JsonValueKind.Array &&
                        choices.GetArrayLength() > 0)
                    {
                        var firstChoice = choices[0];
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
                    // Bỏ qua chunk SSE không hoàn chỉnh
                }

                if (!string.IsNullOrEmpty(deltaText))
                {
                    yield return deltaText;
                }
            }
        }

        /// <summary>
        /// Gửi HTTP request tới Groq API và trả về nội dung phản hồi.
        /// </summary>
        private async Task<string> SendRequestAsync(object requestBody, CancellationToken cancellationToken = default)
        {
            var jsonRequest = JsonSerializer.Serialize(requestBody);
            using var request = new HttpRequestMessage(HttpMethod.Post, GroqApiUrl)
            {
                Content = new StringContent(jsonRequest, Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);

            var response = await _httpClient.SendAsync(request, cancellationToken);
            
            if (!response.IsSuccessStatusCode)
            {
                var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                throw new Exception($"Groq API Error: {response.StatusCode} - {errorContent}");
            }

            var jsonResponse = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(jsonResponse);
            
            return doc.RootElement
                .GetProperty("choices")[0]
                .GetProperty("message")
                .GetProperty("content").GetString() ?? "No response from Groq.";
        }
    }
}
