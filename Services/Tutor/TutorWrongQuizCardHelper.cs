using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text.Unicode;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using QuizApi.Controllers;
using QuizApi.Models;

namespace QuizApi.Services.Tutor
{
    public sealed class TutorQuizCardOptionDto
    {
        public string Letter { get; set; } = string.Empty;
        public string Text { get; set; } = string.Empty;
    }

    public sealed class TutorQuizCardPayloadDto
    {
        public int QuestionId { get; set; }
        public int? ResultId { get; set; }
        public string Category { get; set; } = "Chưa phân loại";
        public string? Level { get; set; }
        public string Content { get; set; } = string.Empty;
        public string? ImageUrl { get; set; }
        public List<TutorQuizCardOptionDto> Options { get; set; } = new();
    }

    /// <summary>
    /// Dựng thẻ "Đố lại câu sai" 1-click trực tiếp từ WrongQuestionService / WrongQuestionProgress
    /// (0 gọi LLM, 0 trừ quota ngày, tuyệt đối không rò rỉ đáp án đúng hay giải thích trước khi trả lời).
    /// </summary>
    public static class TutorWrongQuizCardHelper
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
        };

        private static readonly Regex QuizCardQuestionIdRegex =
            new(@"""questionId""\s*:\s*(\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        public static bool CanShortCircuitToZeroLlmCard(
            bool isFlashcardQuizRequest,
            ChatRequest? request)
        {
            if (!isFlashcardQuizRequest) return false;
            if (request?.ResultId is > 0) return false;
            if (request?.QuestionId is > 0) return false;
            if (request?.QuestionOrder is > 0) return false;
            return true;
        }

        public static async Task<(bool HasQuestion, string MarkdownResponse, int? SelectedQuestionId)> BuildNextQuizCardMarkdownAsync(
            QuizDbContext context,
            WrongQuestionService wrongQuestionService,
            int userId,
            string? userMessage,
            IReadOnlyList<ChatMessage>? recentHistory,
            CancellationToken ct = default)
        {
            var authoritativeList = await wrongQuestionService.ResolveAuthoritativeMissedQuestionsAsync(userId);
            if (authoritativeList.Count == 0)
            {
                return (false, BuildEmptyPoolMarkdown(), null);
            }

            var progressMap = await context.WrongQuestionProgress
                .AsNoTracking()
                .Where(p => p.UserId == userId)
                .ToDictionaryAsync(p => p.QuestionId, ct);

            var unmastered = authoritativeList
                .Where(q =>
                {
                    if (!progressMap.TryGetValue(q.QuestionId, out var progress)) return true;
                    return !progress.IsMastered && !progress.IsDismissed;
                })
                .ToList();

            if (unmastered.Count == 0)
            {
                return (false, BuildEmptyPoolMarkdown(), null);
            }

            // Tránh lặp lại ngay câu vừa đố gần nhất trong lịch sử hội thoại
            int? lastShownQuestionId = ExtractLastShownQuizCardQuestionId(recentHistory);
            var normalizedMsg = (userMessage ?? string.Empty).Trim();

            var ordered = unmastered
                .OrderBy(q => lastShownQuestionId.HasValue && q.QuestionId == lastShownQuestionId.Value ? 1 : 0)
                .ThenByDescending(q =>
                    !string.IsNullOrWhiteSpace(q.Category) &&
                    normalizedMsg.Contains(q.Category, StringComparison.OrdinalIgnoreCase))
                .ThenBy(q => progressMap.TryGetValue(q.QuestionId, out var p) ? p.AttemptCount : 0)
                .ThenByDescending(q => q.LatestMissedAt)
                .ToList();

            var picked = ordered[0];
            var options = new List<TutorQuizCardOptionDto>
            {
                new() { Letter = "A", Text = picked.OptionA },
                new() { Letter = "B", Text = picked.OptionB }
            };
            if (!string.IsNullOrWhiteSpace(picked.OptionC))
            {
                options.Add(new() { Letter = "C", Text = picked.OptionC! });
            }
            if (!string.IsNullOrWhiteSpace(picked.OptionD))
            {
                options.Add(new() { Letter = "D", Text = picked.OptionD! });
            }

            var payload = new TutorQuizCardPayloadDto
            {
                QuestionId = picked.QuestionId,
                ResultId = picked.SourceExams.FirstOrDefault()?.ResultId,
                Category = string.IsNullOrWhiteSpace(picked.Category) ? "Chưa phân loại" : picked.Category,
                Level = picked.Level,
                Content = picked.Content,
                ImageUrl = picked.ImageUrl,
                Options = options
            };

            var json = JsonSerializer.Serialize(payload, JsonOptions);
            var markdown =
                $"Mình chọn cho bạn **1 câu sai chưa thuộc** từ kho ôn tập (còn **{unmastered.Count}** câu cần chinh phục, lượt này **0 tốn AI**):\n\n" +
                $"```quiz-card\n{json}\n```";

            return (true, markdown, picked.QuestionId);
        }

        private static int? ExtractLastShownQuizCardQuestionId(IReadOnlyList<ChatMessage>? recentHistory)
        {
            if (recentHistory == null || recentHistory.Count == 0) return null;

            for (int i = recentHistory.Count - 1; i >= 0; i--)
            {
                var aiText = recentHistory[i].AiResponse;
                if (string.IsNullOrWhiteSpace(aiText) || !aiText.Contains("```quiz-card", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var match = QuizCardQuestionIdRegex.Match(aiText);
                if (match.Success && int.TryParse(match.Groups[1].Value, out int qId) && qId > 0)
                {
                    return qId;
                }
            }

            return null;
        }

        private static string BuildEmptyPoolMarkdown()
        {
            return "> [!TIP] Không còn câu sai cần ôn\n> Chúc mừng bạn! Hiện bạn không còn câu sai chưa thuộc nào trong kho ôn tập. Hãy làm thêm đề thi mới ở trang [Đề thi](/user/exams) để thử sức nhé!";
        }
    }
}
