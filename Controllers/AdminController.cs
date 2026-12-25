using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using QuizApi.Models;
using QuizApi.Services;
using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

namespace QuizApi.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    [Authorize(Roles = "Admin")]
    public class AdminController : ControllerBase
    {
        private readonly QuizDbContext _context;

        public AdminController(QuizDbContext context)
        {
            _context = context;
        }

        [HttpGet("stats")]
        public async Task<IActionResult> GetStats()
        {
            var totalUsers = await _context.Users.AsNoTracking().CountAsync();
            var totalExams = await _context.Exams.AsNoTracking().Where(e => e.Status == "Published").CountAsync();
            var totalQuestions = await _context.QuestionBank.AsNoTracking().CountAsync(q => q.IsActive);

            var completedAttempts = await _context.ExamResults
                .AsNoTracking()
                .CountAsync(r => r.Status == "Submitted" || r.Status == "Expired");

            // Nhóm SCALE10 (SCALE10_V1, SCALE10_RETROACTIVE, SCALE10_RETROACTIVE_APPROVED):
            // sử dụng trực tiếp ExamResult.Percentage đã lưu, aggregate tại DB
            var scale10Query = _context.ExamResults
                .AsNoTracking()
                .Where(r => (r.Status == "Submitted" || r.Status == "Expired")
                            && r.ScoringVersion != null
                            && ScoringVersionHelper.Scale10Versions.Contains(r.ScoringVersion)
                            && r.Percentage != null);

            int scale10Count = await scale10Query.CountAsync();
            double scale10SumPct = scale10Count > 0
                ? (double)(await scale10Query.SumAsync(r => r.Percentage!.Value))
                : 0.0;
            int scale10PassCount = scale10Count > 0
                ? await scale10Query.CountAsync(r => r.Percentage!.Value >= ScoringVersionHelper.PassPercentageThreshold)
                : 0;

            // Legacy: giữ công thức tương thích theo Exam.TotalScore, aggregate tại DB
            var legacyQuery = from r in _context.ExamResults.AsNoTracking()
                              join e in _context.Exams.AsNoTracking() on r.ExamId equals e.ExamId
                              where (r.Status == "Submitted" || r.Status == "Expired")
                                    && (r.ScoringVersion == null || !ScoringVersionHelper.Scale10Versions.Contains(r.ScoringVersion))
                                    && r.Score != null
                              select new
                              {
                                  Score = r.Score!.Value,
                                  MaxScore = (e.TotalScore ?? 10.0) <= 0 ? 10.0 : (e.TotalScore ?? 10.0)
                              };

            int legacyCount = await legacyQuery.CountAsync();
            double legacySumPct = legacyCount > 0
                ? await legacyQuery.SumAsync(x => (x.Score / x.MaxScore) * 100.0)
                : 0.0;
            int legacyPassCount = legacyCount > 0
                ? await legacyQuery.CountAsync(x => (x.Score / x.MaxScore) * 100.0 >= 50.0)
                : 0;

            int scoredCount = scale10Count + legacyCount;
            double avgScore = scoredCount > 0
                ? (scale10SumPct + legacySumPct) / scoredCount
                : 0.0;
            double passRate = scoredCount > 0
                ? ((double)(scale10PassCount + legacyPassCount) / scoredCount) * 100.0
                : 0.0;

            return Ok(new
            {
                TotalUsers = totalUsers,
                TotalExams = totalExams,
                TotalQuestions = totalQuestions,
                AvgScore = Math.Round(avgScore, 1),
                CompletedAttempts = completedAttempts,
                PassRate = Math.Round(passRate, 1)
            });
        }

        [HttpGet("recent-activity")]
        public async Task<IActionResult> GetRecentActivity(
            [FromQuery] string? range = null,
            [FromQuery] string? fromDate = null,
            [FromQuery] string? toDate = null,
            [FromQuery] int? limit = null)
        {
            if (!TryParseDateFilter(fromDate, out var parsedFrom) ||
                !TryParseDateFilter(toDate, out var parsedTo))
            {
                return BadRequest(new { message = "Định dạng ngày không hợp lệ. Vui lòng sử dụng định dạng yyyy-MM-dd." });
            }

            if (parsedFrom.HasValue && parsedTo.HasValue && parsedFrom.Value > parsedTo.Value)
            {
                return BadRequest(new { message = "Ngày bắt đầu không được lớn hơn ngày kết thúc." });
            }

            var normalizedRange = string.IsNullOrWhiteSpace(range)
                ? null
                : range.Trim().ToLowerInvariant();

            var today = AppTimeHelper.NowVietnam().Date;
            DateTime? startBound = null;
            DateTime? endExclusiveBound = null;
            bool hasTimeFilter = false;

            switch (normalizedRange)
            {
                case null:
                case "all":
                    if (parsedFrom.HasValue || parsedTo.HasValue)
                    {
                        startBound = parsedFrom;
                        endExclusiveBound = parsedTo?.AddDays(1);
                        hasTimeFilter = true;
                    }
                    break;
                case "today":
                    startBound = today;
                    endExclusiveBound = today.AddDays(1);
                    hasTimeFilter = true;
                    break;
                case "7d":
                    startBound = today.AddDays(-6);
                    endExclusiveBound = today.AddDays(1);
                    hasTimeFilter = true;
                    break;
                case "30d":
                    startBound = today.AddDays(-29);
                    endExclusiveBound = today.AddDays(1);
                    hasTimeFilter = true;
                    break;
                case "this_month":
                    startBound = new DateTime(today.Year, today.Month, 1);
                    endExclusiveBound = today.AddDays(1);
                    hasTimeFilter = true;
                    break;
                case "custom":
                    if (!parsedFrom.HasValue && !parsedTo.HasValue)
                    {
                        return BadRequest(new { message = "Vui lòng chọn ít nhất ngày bắt đầu hoặc ngày kết thúc." });
                    }
                    startBound = parsedFrom;
                    endExclusiveBound = parsedTo?.AddDays(1);
                    hasTimeFilter = true;
                    break;
                default:
                    return BadRequest(new { message = "Bộ lọc thời gian không hợp lệ." });
            }

            int defaultLimit = hasTimeFilter ? 50 : 10;
            int effectiveLimit = Math.Clamp(limit ?? defaultLimit, 1, 200);

            var baseQuery = from r in _context.ExamResults.AsNoTracking()
                            join u in _context.Users.AsNoTracking() on r.UserId equals u.UserId
                            join e in _context.Exams.AsNoTracking() on r.ExamId equals e.ExamId
                            select new
                            {
                                r.ResultId,
                                UserName = u.FullName ?? u.Username ?? "Unknown",
                                ExamTitle = e.Title,
                                r.Status,
                                Time = r.SubmitTime ?? r.StartTime,
                                r.Score,
                                r.Percentage,
                                r.ScoringVersion,
                                ExamTotalScore = e.TotalScore
                            };

            if (startBound.HasValue)
            {
                var start = startBound.Value;
                baseQuery = baseQuery.Where(x => x.Time != null && x.Time >= start);
            }

            if (endExclusiveBound.HasValue)
            {
                var endExclusive = endExclusiveBound.Value;
                baseQuery = baseQuery.Where(x => x.Time != null && x.Time < endExclusive);
            }

            var rawActivity = await baseQuery
                .OrderByDescending(x => x.Time)
                .ThenByDescending(x => x.ResultId)
                .Take(effectiveLimit)
                .ToListAsync();

            var activity = rawActivity.Select(r =>
            {
                var metrics = ScoringVersionHelper.ResolveResultMetrics(
                    r.Status,
                    r.ScoringVersion,
                    r.Score,
                    r.Percentage,
                    r.ExamTotalScore,
                    legacyNullPassedWhenMissing: true);

                return new
                {
                    r.UserName,
                    Initials = r.UserName.Length > 0 ? r.UserName.Substring(0, 1).ToUpper() : "U",
                    r.ExamTitle,
                    r.Status,
                    Time = AppTimeHelper.ToVietnamOffset(r.Time),
                    r.Score,
                    MaxScore = metrics.MaxScore,
                    Percentage = metrics.Percentage,
                    Passed = metrics.Passed
                };
            }).ToList();

            return Ok(activity);
        }

        private static bool TryParseDateFilter(string? raw, out DateTime? parsedDate)
        {
            parsedDate = null;
            if (string.IsNullOrWhiteSpace(raw))
            {
                return true;
            }

            var trimmed = raw.Trim();
            if (DateTime.TryParseExact(
                trimmed,
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var exactDate))
            {
                parsedDate = exactDate.Date;
                return true;
            }

            if (DateTimeOffset.TryParse(
                trimmed,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var dto))
            {
                parsedDate = AppTimeHelper.ToVietnamLocal(dto).Date;
                return true;
            }

            return false;
        }
    }
}
