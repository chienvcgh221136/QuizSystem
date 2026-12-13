using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using QuizApi.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace QuizApi.Services
{
    public sealed record LazyFinalizeOutcome(
        bool Finalized,
        string? FinalStatus,
        int ResultId);

    public class ExamSessionFinalizationService
    {
        private readonly QuizDbContext _context;
        private readonly WrongQuestionService _wrongQuestionService;
        private readonly ILogger<ExamSessionFinalizationService> _logger;

        public ExamSessionFinalizationService(
            QuizDbContext context,
            WrongQuestionService wrongQuestionService,
            ILogger<ExamSessionFinalizationService> logger)
        {
            _context = context;
            _wrongQuestionService = wrongQuestionService;
            _logger = logger;
        }

        public Task<ExamResult?> LockExamResultForUpdateAsync(
            int resultId,
            int? userId,
            bool trackEntity,
            CancellationToken cancellationToken = default)
        {
            IQueryable<ExamResult> query;
            if (_context.Database.IsSqlServer())
            {
                query = userId.HasValue
                    ? _context.ExamResults.FromSqlInterpolated($@"
                        SELECT *
                        FROM dbo.ExamResults WITH (UPDLOCK, HOLDLOCK)
                        WHERE ResultId = {resultId} AND UserId = {userId.Value}")
                    : _context.ExamResults.FromSqlInterpolated($@"
                        SELECT *
                        FROM dbo.ExamResults WITH (UPDLOCK, HOLDLOCK)
                        WHERE ResultId = {resultId}");
            }
            else
            {
                query = userId.HasValue
                    ? _context.ExamResults.Where(r => r.ResultId == resultId && r.UserId == userId.Value)
                    : _context.ExamResults.Where(r => r.ResultId == resultId);
            }

            if (!trackEntity)
            {
                query = query.AsNoTracking();
            }

            return query.FirstOrDefaultAsync(cancellationToken);
        }

        /// <summary>
        /// Tìm tối đa batchSize phiên In_Progress đã vượt quá GraceEndTime theo truy vấn 2 nhánh tối ưu index (Section 4.5.C).
        /// </summary>
        public async Task<List<int>> FindExpiredInProgressResultIdsAsync(
            DateTime now,
            int batchSize = 100,
            CancellationToken cancellationToken = default)
        {
            int safeBatch = Math.Clamp(batchSize, 1, 500);
            int graceSeconds = ExamTimingHelper.SubmitGracePeriodSeconds;

            if (_context.Database.IsSqlServer())
            {
                // 2 nhánh tối ưu cho IX_ExamResults_Status_EffectiveDeadline và IX_ExamResults_Status_StartTime
                var resultIds = await _context.ExamResults
                    .FromSqlInterpolated($@"
                        SELECT TOP ({safeBatch}) r.*
                        FROM dbo.ExamResults r
                        WHERE r.Status = 'In_Progress'
                          AND (
                            (r.EffectiveDeadline IS NOT NULL AND DATEADD(SECOND, {graceSeconds}, r.EffectiveDeadline) < {now})
                            OR
                            (r.EffectiveDeadline IS NULL AND r.TimeLimitMinutes IS NOT NULL AND r.TimeLimitMinutes > 0
                             AND DATEADD(SECOND, {graceSeconds}, DATEADD(MINUTE, r.TimeLimitMinutes, r.StartTime)) < {now})
                          )
                        ORDER BY
                          CASE
                            WHEN r.EffectiveDeadline IS NOT NULL THEN r.EffectiveDeadline
                            ELSE DATEADD(MINUTE, r.TimeLimitMinutes, r.StartTime)
                          END ASC,
                          r.ResultId ASC")
                    .AsNoTracking()
                    .Select(r => r.ResultId)
                    .ToListAsync(cancellationToken);

                return resultIds;
            }

            // Fallback cho SQLite (unit/integration tests) dùng chung công thức ExamTimingHelper
            var candidates = await _context.ExamResults
                .AsNoTracking()
                .Where(r => r.Status == "In_Progress")
                .ToListAsync(cancellationToken);

            var examIds = candidates
                .Where(r => !r.EffectiveDeadline.HasValue && !r.TimeLimitMinutes.HasValue)
                .Select(r => r.ExamId)
                .Distinct()
                .ToList();

            var examsMap = examIds.Count > 0
                ? await _context.Exams
                    .AsNoTracking()
                    .Where(e => examIds.Contains(e.ExamId))
                    .ToDictionaryAsync(e => e.ExamId, cancellationToken)
                : new Dictionary<int, Exam>();

            var expired = new List<(int ResultId, DateTime EffectiveEndTime)>();
            foreach (var r in candidates)
            {
                examsMap.TryGetValue(r.ExamId, out var exam);
                if (ExamTimingHelper.TryGetEffectiveEndAndGraceTime(r, exam, out var endTime, out var graceEndTime)
                    && now > graceEndTime)
                {
                    expired.Add((r.ResultId, endTime));
                }
            }

            return expired
                .OrderBy(x => x.EffectiveEndTime)
                .ThenBy(x => x.ResultId)
                .Take(safeBatch)
                .Select(x => x.ResultId)
                .ToList();
        }

        /// <summary>
        /// Chốt thụ động (hoặc từ Worker) một phiên In_Progress đã quá GraceEndTime sang Expired một cách idempotent.
        /// Khóa dòng ExamResult bằng UPDLOCK, HOLDLOCK và kiểm tra lại Status == "In_Progress" sau khi lấy khóa.
        /// </summary>
        public async Task<LazyFinalizeOutcome> TryFinalizeExpiredSessionAsync(
            int resultId,
            int? expectedUserId = null,
            DateTime? nowOverride = null,
            CancellationToken cancellationToken = default)
        {
            for (int attempt = 1; attempt <= WrongQuestionService.MaxConcurrencyAttempts; attempt++)
            {
                var finalizeNow = nowOverride ?? AppTimeHelper.NowVietnam();
                await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
                try
                {
                    var result = await LockExamResultForUpdateAsync(resultId, expectedUserId, trackEntity: true, cancellationToken);
                    if (result == null)
                    {
                        await transaction.RollbackAsync(cancellationToken);
                        return new LazyFinalizeOutcome(false, null, resultId);
                    }

                    // Kiểm tra lại Status sau khi lấy khóa để bảo đảm idempotent tuyệt đối
                    if (!string.Equals(result.Status, "In_Progress", StringComparison.Ordinal))
                    {
                        await transaction.RollbackAsync(cancellationToken);
                        return new LazyFinalizeOutcome(false, result.Status, result.ResultId);
                    }

                    Exam? exam = null;
                    if (!result.EffectiveDeadline.HasValue && !result.TimeLimitMinutes.HasValue)
                    {
                        exam = await _context.Exams
                            .AsNoTracking()
                            .FirstOrDefaultAsync(e => e.ExamId == result.ExamId, cancellationToken);
                    }

                    if (!ExamTimingHelper.TryGetEffectiveEndAndGraceTime(result, exam, out _, out var graceEndTime)
                        || finalizeNow <= graceEndTime)
                    {
                        await transaction.RollbackAsync(cancellationToken);
                        return new LazyFinalizeOutcome(false, result.Status, result.ResultId);
                    }

                    if (result.SnapshotVersion == 1)
                    {
                        var snapshotQuestions = await _context.ExamSnapshotQuestions
                            .AsNoTracking()
                            .Where(s => s.ResultId == result.ResultId)
                            .OrderBy(s => s.QuestionOrder)
                            .ToListAsync(cancellationToken);

                        if (snapshotQuestions.Count == 0
                            || (result.TotalQuestions.HasValue && snapshotQuestions.Count != result.TotalQuestions.Value))
                        {
                            await transaction.RollbackAsync(cancellationToken);
                            _logger.LogWarning(
                                "Cannot finalize expired ResultId={ResultId}: snapshot incomplete ({Count}/{Expected}).",
                                result.ResultId, snapshotQuestions.Count, result.TotalQuestions);
                            return new LazyFinalizeOutcome(false, result.Status, result.ResultId);
                        }

                        var existingAnswers = await _context.UserAnswers
                            .Where(ua => ua.ResultId == result.ResultId)
                            .ToDictionaryAsync(ua => ua.QuestionId, cancellationToken);

                        var finalUserAnswers = new List<UserAnswer>(snapshotQuestions.Count);
                        foreach (var sq in snapshotQuestions)
                        {
                            if (!existingAnswers.TryGetValue(sq.QuestionId, out var ua))
                            {
                                continue;
                            }

                            var selected = WrongQuestionService.NormalizeSelectedOption(ua.SelectedOption);
                            ua.IsCorrect = !string.IsNullOrEmpty(selected)
                                && string.Equals(sq.CorrectOption.Trim(), selected, StringComparison.OrdinalIgnoreCase);
                            finalUserAnswers.Add(ua);
                        }

                        int totalQuestions = snapshotQuestions.Count;
                        int correctAnswers = finalUserAnswers.Count(a => !string.IsNullOrWhiteSpace(a.SelectedOption) && a.IsCorrect);

                        decimal score = Math.Round(
                            ((decimal)correctAnswers / totalQuestions) * ScoringVersionHelper.Scale10MaxScore,
                            2,
                            MidpointRounding.AwayFromZero);

                        decimal percentage = Math.Round(
                            ((decimal)correctAnswers / totalQuestions) * 100m,
                            2,
                            MidpointRounding.AwayFromZero);

                        result.TotalQuestions = totalQuestions;
                        result.CorrectAnswers = correctAnswers;
                        result.Score = (double)score;
                        result.Percentage = percentage;
                        result.ScoringVersion = ScoringVersionHelper.Scale10V1;
                        result.SubmitTime = finalizeNow;
                        result.Status = "Expired";

                        var finalAnswerMap = finalUserAnswers.ToDictionary(ua => ua.QuestionId);
                        var missedQuestionIds = snapshotQuestions
                            .Select(sq => sq.QuestionId)
                            .Where(qId =>
                            {
                                if (!finalAnswerMap.TryGetValue(qId, out var ua)) return true;
                                var normalized = WrongQuestionService.NormalizeSelectedOption(ua.SelectedOption);
                                if (normalized == null) return true;
                                return !ua.IsCorrect;
                            })
                            .Distinct()
                            .OrderBy(qId => qId)
                            .ToList();

                        await _wrongQuestionService.SyncMissedQuestionsInTransactionAsync(
                            result.UserId,
                            result.ResultId,
                            finalizeNow,
                            missedQuestionIds);
                    }
                    else
                    {
                        // Phiên legacy chưa có snapshot v1: đánh dấu Expired an toàn
                        result.SubmitTime = finalizeNow;
                        result.Status = "Expired";
                    }

                    await _context.SaveChangesAsync(cancellationToken);
                    await transaction.CommitAsync(cancellationToken);

                    return new LazyFinalizeOutcome(true, "Expired", result.ResultId);
                }
                catch (Exception ex) when (attempt < WrongQuestionService.MaxConcurrencyAttempts && WrongQuestionService.IsRetryableConcurrencyException(ex))
                {
                    await transaction.RollbackAsync(cancellationToken);
                    _context.ChangeTracker.Clear();
                    await Task.Delay(Random.Shared.Next(20, 51), cancellationToken);
                }
                catch
                {
                    await transaction.RollbackAsync(cancellationToken);
                    _context.ChangeTracker.Clear();
                    throw;
                }
            }

            return new LazyFinalizeOutcome(false, null, resultId);
        }

        /// <summary>
        /// Xử lý theo lô tối đa batchSize phiên quá hạn (dùng bởi ExpiredExamSessionWorker và test).
        /// </summary>
        public async Task<int> ProcessExpiredSessionsBatchAsync(
            int batchSize = 100,
            CancellationToken cancellationToken = default)
        {
            var now = AppTimeHelper.NowVietnam();
            var expiredIds = await FindExpiredInProgressResultIdsAsync(now, batchSize, cancellationToken);
            if (expiredIds.Count == 0)
            {
                return 0;
            }

            int finalizedCount = 0;
            foreach (var resultId in expiredIds)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                try
                {
                    var outcome = await TryFinalizeExpiredSessionAsync(resultId, expectedUserId: null, nowOverride: now, cancellationToken);
                    if (outcome.Finalized)
                    {
                        finalizedCount++;
                    }
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    _logger.LogError(ex, "ExpiredExamSessionWorker failed finalizing ResultId={ResultId}", resultId);
                }
            }

            return finalizedCount;
        }
    }
}
