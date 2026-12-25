using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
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
    public sealed class TutorChartDatumDto
    {
        public string Label { get; set; } = string.Empty;
        public double Value { get; set; }
        public string? SubLabel { get; set; }
    }

    public sealed class TutorChartPayloadDto
    {
        public string Type { get; set; } = "cot"; // "cot" | "tron" | "tien-do"
        public string Title { get; set; } = string.Empty;
        public string? Unit { get; set; }
        public List<TutorChartDatumDto> Data { get; set; } = new();
    }

    /// <summary>
    /// Tự dựng số liệu biểu đồ điểm yếu (cot / tron / tien-do) trực tiếp từ SQL
    /// (0 gọi LLM, 0 trừ quota ngày, 0 bịa số liệu).
    /// </summary>
    public static class TutorAnalyticsBuilder
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
        };

        private static readonly Regex AnalyticsIntentRegex = new(
            @"(?:bieu do|thong ke|tong hop|phan tich).*(?:diem yeu|chu de.*sai|hay sai|xu huong diem|tien do|lo hong)|^(?:diem yeu|thong ke diem yeu|tien do hoc tap|xu huong diem so)\s*[?!.]*$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        public static bool CanShortCircuitToAnalyticsCharts(string? message, ChatRequest? request)
        {
            if (string.IsNullOrWhiteSpace(message)) return false;
            if (request?.ResultId is > 0 || request?.QuestionId is > 0 || request?.QuestionOrder is > 0)
            {
                return false;
            }

            var normalized = RemoveDiacriticsLower(message);
            if (string.IsNullOrWhiteSpace(normalized)) return false;

            // Tránh bắt nhầm câu hỏi về 1 bài thi cụ thể ("phân tích bài thi này / gần nhất")
            if (normalized.Contains("bai thi nay") || normalized.Contains("bai vua") || normalized.Contains("gan nhat"))
            {
                return false;
            }

            return AnalyticsIntentRegex.IsMatch(normalized);
        }

        public static async Task<string> BuildAnalyticsMarkdownAsync(
            QuizDbContext context,
            WrongQuestionService wrongQuestionService,
            int userId,
            CancellationToken ct = default)
        {
            var completedExams = await (
                from er in context.ExamResults.AsNoTracking()
                join ex in context.Exams.AsNoTracking() on er.ExamId equals ex.ExamId
                where er.UserId == userId && (er.Status == "Submitted" || er.Status == "Expired")
                orderby er.SubmitTime ascending, er.ResultId ascending
                select new
                {
                    er.ResultId,
                    ex.Title,
                    ex.Category,
                    ex.TotalScore,
                    er.Score,
                    er.Percentage,
                    er.ScoringVersion,
                    er.Status,
                    er.SubmitTime
                }).ToListAsync(ct);

            var authoritativeWrong = await wrongQuestionService.ResolveAuthoritativeMissedQuestionsAsync(userId);
            var progressMap = await context.WrongQuestionProgress
                .AsNoTracking()
                .Where(p => p.UserId == userId)
                .ToDictionaryAsync(p => p.QuestionId, ct);

            var activeWrong = authoritativeWrong
                .Where(q => !progressMap.TryGetValue(q.QuestionId, out var p) || !(p.IsMastered && p.IsDismissed))
                .ToList();

            var unmastered = activeWrong
                .Where(q => !progressMap.TryGetValue(q.QuestionId, out var p) || !p.IsMastered)
                .ToList();
            int masteredPendingDismiss = activeWrong.Count - unmastered.Count;
            int dismissedMastered = progressMap.Values.Count(p => p.IsMastered && p.IsDismissed);
            int totalMastered = masteredPendingDismiss + dismissedMastered;

            if (completedExams.Count == 0 && activeWrong.Count == 0)
            {
                return "> [!NOTE] Chưa đủ dữ liệu thống kê\n> Bạn chưa có bài thi hoàn thành hoặc câu hỏi sai nào để vẽ biểu đồ. Hãy thử làm một đề ở trang [Đề thi](/user/exams) nhé!";
            }

            var sb = new StringBuilder();
            sb.AppendLine($"Mình đã tổng hợp số liệu học tập trực tiếp từ hệ thống (**{completedExams.Count}** bài thi, **{unmastered.Count}** câu sai chưa thuộc — lượt này **0 tốn AI**):");

            // 1. Biểu đồ CỘT: Số câu sai chưa thuộc theo môn (ưu tiên) hoặc điểm TB (%) theo môn
            var wrongByCategory = unmastered
                .GroupBy(q => string.IsNullOrWhiteSpace(q.Category) ? "Chưa phân loại" : q.Category)
                .Select(g => new TutorChartDatumDto
                {
                    Label = TruncateLabel(g.Key, 20),
                    Value = g.Count(),
                    SubLabel = g.Key
                })
                .OrderByDescending(d => d.Value)
                .Take(6)
                .ToList();

            if (wrongByCategory.Count > 0)
            {
                var barChart = new TutorChartPayloadDto
                {
                    Type = "cot",
                    Title = "Số câu sai chưa thuộc theo môn",
                    Unit = "câu",
                    Data = wrongByCategory
                };
                sb.AppendLine();
                sb.AppendLine("```bieu-do");
                sb.AppendLine(JsonSerializer.Serialize(barChart, JsonOptions));
                sb.AppendLine("```");
            }
            else if (completedExams.Count > 0)
            {
                var avgByCategory = completedExams
                    .Select(e => new
                    {
                        Category = string.IsNullOrWhiteSpace(e.Category) ? "Chung" : e.Category!,
                        Metrics = ScoringVersionHelper.ResolveResultMetrics(e.Status, e.ScoringVersion, e.Score, e.Percentage, e.TotalScore, true)
                    })
                    .Where(x => x.Metrics.Percentage.HasValue)
                    .GroupBy(x => x.Category, StringComparer.OrdinalIgnoreCase)
                    .Select(g => new TutorChartDatumDto
                    {
                        Label = TruncateLabel(g.Key, 20),
                        Value = Math.Round((double)g.Average(x => x.Metrics.Percentage!.Value), 1),
                        SubLabel = g.Key
                    })
                    .OrderBy(d => d.Value)
                    .Take(6)
                    .ToList();

                if (avgByCategory.Count > 0)
                {
                    var avgChart = new TutorChartPayloadDto
                    {
                        Type = "cot",
                        Title = "Điểm trung bình theo môn",
                        Unit = "%",
                        Data = avgByCategory
                    };
                    sb.AppendLine();
                    sb.AppendLine("```bieu-do");
                    sb.AppendLine(JsonSerializer.Serialize(avgChart, JsonOptions));
                    sb.AppendLine("```");
                }
            }

            // 2. Biểu đồ TRÒN: Tỷ lệ câu sai đã làm chủ vs chưa thuộc
            if (totalMastered + unmastered.Count > 0)
            {
                var pieData = new List<TutorChartDatumDto>();
                if (unmastered.Count > 0)
                {
                    pieData.Add(new TutorChartDatumDto { Label = "Chưa thuộc", Value = unmastered.Count });
                }
                if (totalMastered > 0)
                {
                    pieData.Add(new TutorChartDatumDto { Label = "Đã làm chủ", Value = totalMastered });
                }

                var pieChart = new TutorChartPayloadDto
                {
                    Type = "tron",
                    Title = "Tình trạng ôn tập kho câu sai",
                    Unit = "câu",
                    Data = pieData
                };
                sb.AppendLine();
                sb.AppendLine("```bieu-do");
                sb.AppendLine(JsonSerializer.Serialize(pieChart, JsonOptions));
                sb.AppendLine("```");
            }

            // 3. Biểu đồ TIẾN ĐỘ: Xu hướng điểm (%) tối đa 8 bài gần nhất
            var progressPoints = completedExams
                .Select(e => new
                {
                    e.Title,
                    e.SubmitTime,
                    Metrics = ScoringVersionHelper.ResolveResultMetrics(e.Status, e.ScoringVersion, e.Score, e.Percentage, e.TotalScore, true)
                })
                .Where(x => x.Metrics.Percentage.HasValue)
                .TakeLast(8)
                .Select((x, idx) => new TutorChartDatumDto
                {
                    Label = x.SubmitTime.HasValue
                        ? x.SubmitTime.Value.ToString("dd/MM", CultureInfo.InvariantCulture)
                        : $"#{idx + 1}",
                    Value = Math.Round((double)x.Metrics.Percentage!.Value, 1),
                    SubLabel = string.IsNullOrWhiteSpace(x.Title) ? $"Bài thi #{idx + 1}" : x.Title
                })
                .ToList();

            if (progressPoints.Count >= 2)
            {
                var lineChart = new TutorChartPayloadDto
                {
                    Type = "tien-do",
                    Title = "Tiến độ điểm số các bài thi gần nhất",
                    Unit = "%",
                    Data = progressPoints
                };
                sb.AppendLine();
                sb.AppendLine("```bieu-do");
                sb.AppendLine(JsonSerializer.Serialize(lineChart, JsonOptions));
                sb.AppendLine("```");
            }

            if (unmastered.Count > 0)
            {
                var topWeak = wrongByCategory[0];
                sb.AppendLine();
                sb.AppendLine($"> [!LUU-Y] Gợi ý ưu tiên\n> Chủ đề nên ôn trước là **{topWeak.SubLabel ?? topWeak.Label}** ({topWeak.Value:0} câu chưa thuộc). Bạn có thể gõ **\"Đố lại mình 1 câu sai\"** hoặc mở [Câu hỏi làm sai](/user/wrong-questions) để luyện ngay (0 tốn lượt AI).");
            }

            return sb.ToString().Trim();
        }

        private static string TruncateLabel(string value, int maxLen)
        {
            var trimmed = value.Trim();
            return trimmed.Length <= maxLen ? trimmed : trimmed.Substring(0, maxLen - 1).TrimEnd() + "…";
        }

        private static string RemoveDiacriticsLower(string input)
        {
            var lowered = input.Trim().ToLowerInvariant().Replace('đ', 'd');
            var formD = lowered.Normalize(NormalizationForm.FormD);
            var sb = new StringBuilder(formD.Length);
            foreach (var ch in formD)
            {
                if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
                {
                    sb.Append(ch);
                }
            }
            return Regex.Replace(sb.ToString().Normalize(NormalizationForm.FormC), @"\s+", " ").Trim();
        }
    }
}
