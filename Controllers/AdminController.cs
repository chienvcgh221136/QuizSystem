using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using QuizApi.Models;
using System;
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
            var totalQuestions = await _context.QuestionBank.AsNoTracking().CountAsync();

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
        public async Task<IActionResult> GetRecentActivity()
        {
            var rawActivity = await (from r in _context.ExamResults.AsNoTracking()
                                     join u in _context.Users.AsNoTracking() on r.UserId equals u.UserId
                                     join e in _context.Exams.AsNoTracking() on r.ExamId equals e.ExamId
                                     orderby r.StartTime descending
                                     select new
                                     {
                                         UserName = u.FullName ?? u.Username ?? "Unknown",
                                         ExamTitle = e.Title,
                                         r.Status,
                                         Time = r.SubmitTime ?? r.StartTime,
                                         r.Score,
                                         r.Percentage,
                                         r.ScoringVersion,
                                         ExamTotalScore = e.TotalScore
                                     })
                                     .Take(10)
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
                    r.Time,
                    r.Score,
                    MaxScore = metrics.MaxScore,
                    Percentage = metrics.Percentage,
                    Passed = metrics.Passed
                };
            }).ToList();

            return Ok(activity);
        }
    }
}
