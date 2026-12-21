using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using QuizApi.Models;

namespace QuizApi.Services
{
    /// <summary>
    /// Shared locking & attempt-immutability helper enforcing strict lock order:
    /// Exams (ascending ExamId) -> QuestionBank (ascending QuestionId).
    /// </summary>
    public static class ExamLockHelper
    {
        public const int MaxConcurrencyAttempts = 3;

        public const string ExamAttemptLockedCode = "EXAM_ATTEMPT_LOCKED";
        public const string QuestionLockedByAttemptsCode = "QUESTION_LOCKED_BY_ATTEMPTS";
        public const string TargetExamNotDraftCode = "TARGET_EXAM_NOT_DRAFT";
        public const string ConcurrentModificationCode = "CONCURRENT_MODIFICATION";

        public static async Task<Exam?> LockExamAsync(
            QuizDbContext context,
            int examId,
            CancellationToken ct = default)
        {
            if (examId <= 0)
            {
                return null;
            }

            if (context.Database.IsSqlServer())
            {
                return await context.Exams
                    .FromSqlInterpolated($@"
                        SELECT *
                        FROM dbo.Exams WITH (UPDLOCK, HOLDLOCK)
                        WHERE ExamId = {examId}")
                    .FirstOrDefaultAsync(ct);
            }

            return await context.Exams
                .FirstOrDefaultAsync(e => e.ExamId == examId, ct);
        }

        public static async Task<List<Exam>> LockExamsOrderedAsync(
            QuizDbContext context,
            IEnumerable<int> examIds,
            CancellationToken ct = default)
        {
            var orderedIds = examIds
                .Where(id => id > 0)
                .Distinct()
                .OrderBy(id => id)
                .ToList();

            var locked = new List<Exam>(orderedIds.Count);
            foreach (var examId in orderedIds)
            {
                var exam = await LockExamAsync(context, examId, ct);
                if (exam != null)
                {
                    locked.Add(exam);
                }
            }

            return locked;
        }

        public static async Task<QuestionBank?> LockQuestionAsync(
            QuizDbContext context,
            int questionId,
            CancellationToken ct = default)
        {
            if (questionId <= 0)
            {
                return null;
            }

            if (context.Database.IsSqlServer())
            {
                return await context.QuestionBank
                    .FromSqlInterpolated($@"
                        SELECT *
                        FROM dbo.QuestionBank WITH (UPDLOCK, HOLDLOCK)
                        WHERE QuestionId = {questionId}")
                    .FirstOrDefaultAsync(ct);
            }

            return await context.QuestionBank
                .FirstOrDefaultAsync(q => q.QuestionId == questionId, ct);
        }

        public static async Task<List<QuestionBank>> LockQuestionsOrderedAsync(
            QuizDbContext context,
            IEnumerable<int> questionIds,
            CancellationToken ct = default)
        {
            var orderedIds = questionIds
                .Where(id => id > 0)
                .Distinct()
                .OrderBy(id => id)
                .ToList();

            var locked = new List<QuestionBank>(orderedIds.Count);
            foreach (var questionId in orderedIds)
            {
                var question = await LockQuestionAsync(context, questionId, ct);
                if (question != null)
                {
                    locked.Add(question);
                }
            }

            return locked;
        }

        private static bool IsMissingTableInMinimalSqliteSchema(QuizDbContext context, Exception ex)
        {
            if (context.Database.IsSqlServer())
            {
                return false;
            }

            Exception? current = ex;
            while (current != null)
            {
                if (current.Message.Contains("no such table:", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
                current = current.InnerException;
            }
            return false;
        }

        public static async Task<bool> HasAttemptsOrSnapshotsAsync(
            QuizDbContext context,
            int examId,
            CancellationToken ct = default)
        {
            if (examId <= 0)
            {
                return false;
            }

            try
            {
                bool hasResult = await context.ExamResults
                    .AsNoTracking()
                    .AnyAsync(r => r.ExamId == examId, ct);
                if (hasResult)
                {
                    return true;
                }
            }
            catch (Exception ex) when (IsMissingTableInMinimalSqliteSchema(context, ex))
            {
                // Bỏ qua nếu schema SQLite test tối giản không tạo bảng ExamResults
            }

            try
            {
                return await context.ExamSnapshotQuestions
                    .AsNoTracking()
                    .AnyAsync(s => s.ExamId == examId, ct);
            }
            catch (Exception ex) when (IsMissingTableInMinimalSqliteSchema(context, ex))
            {
                return false;
            }
        }

        public static async Task<bool> IsQuestionUsedInAttemptedExamAsync(
            QuizDbContext context,
            int questionId,
            CancellationToken ct = default)
        {
            if (questionId <= 0)
            {
                return false;
            }

            var linkedExamIds = await context.ExamQuestions
                .AsNoTracking()
                .Where(eq => eq.QuestionId == questionId)
                .Select(eq => eq.ExamId)
                .Distinct()
                .ToListAsync(ct);

            if (linkedExamIds.Count == 0)
            {
                return false;
            }

            try
            {
                bool anyResult = await context.ExamResults
                    .AsNoTracking()
                    .AnyAsync(r => linkedExamIds.Contains(r.ExamId), ct);
                if (anyResult)
                {
                    return true;
                }
            }
            catch (Exception ex) when (IsMissingTableInMinimalSqliteSchema(context, ex))
            {
                // Bỏ qua nếu schema SQLite test tối giản không tạo bảng ExamResults
            }

            try
            {
                return await context.ExamSnapshotQuestions
                    .AsNoTracking()
                    .AnyAsync(s => linkedExamIds.Contains(s.ExamId), ct);
            }
            catch (Exception ex) when (IsMissingTableInMinimalSqliteSchema(context, ex))
            {
                return false;
            }
        }

        public static bool IsRetryableLockException(Exception ex)
        {
            Exception? current = ex;
            while (current != null)
            {
                if (current is SqlException sqlEx && sqlEx.Number == 1205)
                {
                    return true;
                }

                current = current.InnerException;
            }

            return false;
        }

        /// <summary>
        /// Safely rolls back and disposes a transaction even if SQL Server already aborted it (e.g. deadlock 1205).
        /// </summary>
        public static async Task SafeRollbackAndDisposeAsync(IDbContextTransaction transaction)
        {
            try
            {
                await transaction.RollbackAsync();
            }
            catch
            {
                // Transaction may already be rolled back/aborted server-side on deadlock victim (1205)
            }

            try
            {
                await transaction.DisposeAsync();
            }
            catch
            {
                // Ignore dispose error on aborted transaction
            }
        }
    }
}
