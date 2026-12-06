using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using QuizApi.Models;
using QuizApi.Services;
using Xunit;

namespace QuizApi.Tests
{
    public class WrongQuestionAskAiSqlServerTests
    {
        private const string ConnectionEnvVar = "QUIZ_TEST_SQLSERVER_CONNECTION";
        private const string ExpectedDbEnvVar = "QUIZ_TEST_SQLSERVER_EXPECTED_DATABASE";
        private const string RequiredTestDbPrefix = "QuizApiAskAiTest_";
        private const string ProductionDbName = "QuizSystemDB";

        private static async Task<string> EnsureSafeIsolatedTestSqlServerAsync()
        {
            string? connectionString = Environment.GetEnvironmentVariable(ConnectionEnvVar);
            string? expectedDb = Environment.GetEnvironmentVariable(ExpectedDbEnvVar);

            Skip.If(
                string.IsNullOrWhiteSpace(connectionString) || string.IsNullOrWhiteSpace(expectedDb),
                $"Bỏ qua Nhóm B: Cần thiết lập cả {ConnectionEnvVar} và {ExpectedDbEnvVar} trỏ tới database test riêng (tiền tố {RequiredTestDbPrefix}).");

            var builder = new SqlConnectionStringBuilder(connectionString);
            string catalog = builder.InitialCatalog?.Trim() ?? string.Empty;
            string expected = expectedDb!.Trim();

            Assert.False(string.IsNullOrWhiteSpace(catalog), "InitialCatalog trong connection string test không được rỗng.");
            Assert.False(string.Equals(catalog, ProductionDbName, StringComparison.OrdinalIgnoreCase),
                $"TUYỆT ĐỐI CẤM chạy test trên {ProductionDbName}.");
            Assert.False(string.Equals(expected, ProductionDbName, StringComparison.OrdinalIgnoreCase),
                $"TUYỆT ĐỐI CẤM chạy test trên {ProductionDbName}.");
            Assert.True(string.Equals(catalog, expected, StringComparison.OrdinalIgnoreCase),
                $"InitialCatalog ('{catalog}') phải khớp chính xác với {ExpectedDbEnvVar} ('{expected}').");
            Assert.True(catalog.StartsWith(RequiredTestDbPrefix, StringComparison.OrdinalIgnoreCase),
                $"Database test ('{catalog}') phải tuân theo quy ước tiền tố '{RequiredTestDbPrefix}'.");

            await using var conn = new SqlConnection(connectionString);
            await conn.OpenAsync();

            await using (var dbNameCmd = new SqlCommand("SELECT DB_NAME()", conn))
            {
                var actualDb = Convert.ToString(await dbNameCmd.ExecuteScalarAsync())?.Trim();
                Assert.False(string.Equals(actualDb, ProductionDbName, StringComparison.OrdinalIgnoreCase),
                    $"Kết nối thực tế trỏ vào {ProductionDbName} — dừng ngay lập tức.");
                Assert.True(string.Equals(actualDb, expected, StringComparison.OrdinalIgnoreCase),
                    $"DB_NAME() thực tế ('{actualDb}') không khớp '{expected}'.");
            }

            await using (var rcsiCmd = new SqlCommand(
                "SELECT CAST(is_read_committed_snapshot_on AS INT) FROM sys.databases WHERE database_id = DB_ID()", conn))
            {
                int rcsi = Convert.ToInt32(await rcsiCmd.ExecuteScalarAsync());
                Assert.True(rcsi == 1,
                    $"BLOCKER: Database test '{expected}' chưa bật RCSI (is_read_committed_snapshot_on = {rcsi}). " +
                    "Không tự ý chạy ALTER DATABASE; hãy bật RCSI bằng script khởi tạo môi trường trước khi chạy Nhóm B.");
            }

            return connectionString!;
        }

        private static QuizDbContext CreateSqlServerContext(string connectionString)
        {
            var options = new DbContextOptionsBuilder<QuizDbContext>()
                .UseSqlServer(connectionString)
                .Options;
            return new QuizDbContext(options);
        }

        private static ServiceProvider BuildProvider(IGroqChatClient groq)
        {
            var services = new ServiceCollection();
            services.AddSingleton(groq);
            return services.BuildServiceProvider();
        }

        private static async Task<(int UserId, int Exam1Id, int Exam2Id, int Result1Id, int Result2Id, int QuestionId)> SeedIsolatedSqlServerCaseAsync(
            QuizDbContext db,
            bool initialMastered)
        {
            var now = DateTime.UtcNow;
            var suffix = Guid.NewGuid().ToString("N")[..10];

            var user = new User
            {
                Username = $"askai_test_{suffix}",
                PasswordHash = "hash",
                FullName = "AskAI SqlServer Test",
                Role = "User",
                IsActive = true,
                CreatedAt = now
            };
            db.Users.Add(user);
            await db.SaveChangesAsync();

            var q = new QuestionBank
            {
                Category = "Kiểm thử",
                Level = "Sơ cấp",
                Content = $"Câu hỏi kiểm thử đồng thời {suffix}",
                OptionA = "Phương án A",
                OptionB = "Phương án B",
                OptionC = "Phương án C",
                OptionD = "Phương án D",
                CorrectOption = "B",
                Explanation = $"Giải thích chuẩn {suffix}",
                IsActive = true,
                CreatedAt = now
            };
            db.QuestionBank.Add(q);
            await db.SaveChangesAsync();

            var exam1 = new Exam
            {
                Title = $"Đề 1 {suffix}",
                Category = "Kiểm thử",
                Level = "Sơ cấp",
                TimeLimit = 15,
                TotalScore = 10,
                Status = "Published",
                CreatedBy = "test",
                CreatedAt = now
            };
            var exam2 = new Exam
            {
                Title = $"Đề 2 {suffix}",
                Category = "Kiểm thử",
                Level = "Sơ cấp",
                TimeLimit = 15,
                TotalScore = 10,
                Status = "Published",
                CreatedBy = "test",
                CreatedAt = now
            };
            db.Exams.AddRange(exam1, exam2);
            await db.SaveChangesAsync();

            var result1 = new ExamResult
            {
                ExamId = exam1.ExamId,
                UserId = user.UserId,
                StartTime = now.AddMinutes(-20),
                SubmitTime = now.AddMinutes(-10),
                Score = 0,
                Status = "Submitted",
                SnapshotVersion = 1
            };
            db.ExamResults.Add(result1);
            await db.SaveChangesAsync();

            db.ExamSnapshotQuestions.Add(new ExamSnapshotQuestion
            {
                ResultId = result1.ResultId,
                ExamId = exam1.ExamId,
                QuestionId = q.QuestionId,
                QuestionContent = q.Content,
                OptionA = q.OptionA,
                OptionB = q.OptionB,
                OptionC = q.OptionC,
                OptionD = q.OptionD,
                CorrectOption = q.CorrectOption,
                QuestionOrder = 1,
                Explanation = q.Explanation,
                SnapshotVersion = 1,
                CreatedAt = now
            });
            db.UserAnswers.Add(new UserAnswer
            {
                ResultId = result1.ResultId,
                QuestionId = q.QuestionId,
                SelectedOption = "A",
                IsCorrect = false,
                AnsweredAt = now.AddMinutes(-10)
            });

            var result2 = new ExamResult
            {
                ExamId = exam2.ExamId,
                UserId = user.UserId,
                StartTime = now.AddMinutes(-5),
                SubmitTime = null,
                Score = null,
                Status = "In_Progress",
                SnapshotVersion = 1
            };
            db.ExamResults.Add(result2);
            await db.SaveChangesAsync();

            db.ExamSnapshotQuestions.Add(new ExamSnapshotQuestion
            {
                ResultId = result2.ResultId,
                ExamId = exam2.ExamId,
                QuestionId = q.QuestionId,
                QuestionContent = q.Content + " (lần 2)",
                OptionA = q.OptionA,
                OptionB = q.OptionB,
                OptionC = q.OptionC,
                OptionD = q.OptionD,
                CorrectOption = q.CorrectOption,
                QuestionOrder = 1,
                Explanation = q.Explanation,
                SnapshotVersion = 1,
                CreatedAt = now
            });

            db.WrongQuestionProgress.Add(new WrongQuestionProgress
            {
                UserId = user.UserId,
                QuestionId = q.QuestionId,
                IsMastered = initialMastered,
                IsDismissed = false,
                LastMissedResultId = result1.ResultId,
                LastMissedAt = result1.SubmitTime,
                MasteredAt = initialMastered ? now.AddMinutes(-8) : null,
                AttemptCount = 1
            });

            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            return (user.UserId, exam1.ExamId, exam2.ExamId, result1.ResultId, result2.ResultId, q.QuestionId);
        }

        private static async Task CleanupIsolatedSqlServerCaseAsync(
            string connectionString,
            int userId,
            int exam1Id,
            int exam2Id,
            int result1Id,
            int result2Id,
            int questionId)
        {
            await using var db = CreateSqlServerContext(connectionString);
            await db.WrongQuestionProgress.Where(p => p.UserId == userId && p.QuestionId == questionId).ExecuteDeleteAsync();
            await db.UserAnswers.Where(u => u.ResultId == result1Id || u.ResultId == result2Id).ExecuteDeleteAsync();
            await db.ExamSnapshotQuestions.Where(s => s.ResultId == result1Id || s.ResultId == result2Id).ExecuteDeleteAsync();
            await db.ExamResults.Where(r => r.ResultId == result1Id || r.ResultId == result2Id).ExecuteDeleteAsync();
            await db.Exams.Where(e => e.ExamId == exam1Id || e.ExamId == exam2Id).ExecuteDeleteAsync();
            await db.QuestionBank.Where(q => q.QuestionId == questionId).ExecuteDeleteAsync();
            await db.Users.Where(u => u.UserId == userId).ExecuteDeleteAsync();
        }

        // Test 12
        [SkippableFact]
        [Trait("Category", "SqlServerIntegration")]
        public async Task SqlServer_Preflight_RcsiMustBeEnabled()
        {
            await EnsureSafeIsolatedTestSqlServerAsync();
        }

        // Test 8
        [SkippableFact]
        [Trait("Category", "SqlServerIntegration")]
        public async Task SqlServer_AskAi_WhenResetTrueToFalseByConcurrentSubmitExamDuringGroq_RegeneratesHint()
        {
            string cs = await EnsureSafeIsolatedTestSqlServerAsync();
            await using var setupDb = CreateSqlServerContext(cs);
            var seeded = await SeedIsolatedSqlServerCaseAsync(setupDb, initialMastered: true);

            try
            {
                var fakeGroq = new FakeGroqChatClient
                {
                    OnBeforeReturnAsync = async (callIndex, _) =>
                    {
                        if (callIndex != 1)
                            return;

                        await using var submitDb = CreateSqlServerContext(cs);
                        using var spSubmit = BuildProvider(new FakeGroqChatClient());
                        var wqSubmit = new WrongQuestionService(submitDb, NullLogger<WrongQuestionService>.Instance, spSubmit);

                        await using var tx = await submitDb.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
                        var r2 = await submitDb.ExamResults.SingleAsync(r => r.ResultId == seeded.Result2Id);
                        r2.Status = "Submitted";
                        r2.SubmitTime = DateTime.UtcNow;
                        submitDb.UserAnswers.Add(new UserAnswer
                        {
                            ResultId = seeded.Result2Id,
                            QuestionId = seeded.QuestionId,
                            SelectedOption = "C",
                            IsCorrect = false,
                            AnsweredAt = DateTime.UtcNow
                        });
                        await wqSubmit.SyncMissedQuestionsInTransactionAsync(
                            seeded.UserId,
                            seeded.Result2Id,
                            r2.SubmitTime.Value,
                            new[] { seeded.QuestionId });
                        await submitDb.SaveChangesAsync();
                        await tx.CommitAsync();
                    }
                };

                await using var db = CreateSqlServerContext(cs);
                using var sp = BuildProvider(fakeGroq);
                var service = new WrongQuestionService(db, NullLogger<WrongQuestionService>.Instance, sp);

                var outcome = await service.AskAiWrongQuestionAsync(seeded.UserId, seeded.QuestionId);

                Assert.Equal(200, outcome.StatusCode);
                Assert.NotNull(outcome.Data);
                Assert.Equal("hint", outcome.Data!.Mode);
                Assert.Equal(2, fakeGroq.CapturedCalls.Count);
            }
            finally
            {
                await CleanupIsolatedSqlServerCaseAsync(
                    cs, seeded.UserId, seeded.Exam1Id, seeded.Exam2Id, seeded.Result1Id, seeded.Result2Id, seeded.QuestionId);
            }
        }

        // Test 13 (A-B-A race)
        [SkippableFact]
        [Trait("Category", "SqlServerIntegration")]
        public async Task SqlServer_AskAi_WhenTrueToFalseToTrueDuringGroq_DetectsChangedLastMissedResultIdAndReturnsHint()
        {
            string cs = await EnsureSafeIsolatedTestSqlServerAsync();
            await using var setupDb = CreateSqlServerContext(cs);
            var seeded = await SeedIsolatedSqlServerCaseAsync(setupDb, initialMastered: true);

            try
            {
                var fakeGroq = new FakeGroqChatClient
                {
                    OnBeforeReturnAsync = async (callIndex, _) =>
                    {
                        if (callIndex != 1)
                            return;

                        // Step A->B: SubmitExam resets IsMastered = false and changes LastMissedResultId = Result2Id
                        await using (var submitDb = CreateSqlServerContext(cs))
                        {
                            using var spSubmit = BuildProvider(new FakeGroqChatClient());
                            var wqSubmit = new WrongQuestionService(submitDb, NullLogger<WrongQuestionService>.Instance, spSubmit);

                            await using var tx = await submitDb.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
                            var r2 = await submitDb.ExamResults.SingleAsync(r => r.ResultId == seeded.Result2Id);
                            r2.Status = "Submitted";
                            r2.SubmitTime = DateTime.UtcNow;
                            submitDb.UserAnswers.Add(new UserAnswer
                            {
                                ResultId = seeded.Result2Id,
                                QuestionId = seeded.QuestionId,
                                SelectedOption = "A",
                                IsCorrect = false,
                                AnsweredAt = DateTime.UtcNow
                            });
                            await wqSubmit.SyncMissedQuestionsInTransactionAsync(
                                seeded.UserId,
                                seeded.Result2Id,
                                r2.SubmitTime.Value,
                                new[] { seeded.QuestionId });
                            await submitDb.SaveChangesAsync();
                            await tx.CommitAsync();
                        }

                        // Step B->A: User practices correctly again (IsMastered = true, LastMissedResultId = Result2Id)
                        await using (var practiceDb = CreateSqlServerContext(cs))
                        {
                            using var spPractice = BuildProvider(new FakeGroqChatClient());
                            var wqPractice = new WrongQuestionService(practiceDb, NullLogger<WrongQuestionService>.Instance, spPractice);
                            var practiceOutcome = await wqPractice.PracticeWrongQuestionAsync(seeded.UserId, seeded.QuestionId, "B");
                            Assert.Equal(200, practiceOutcome.StatusCode);
                        }
                    }
                };

                await using var db = CreateSqlServerContext(cs);
                using var sp = BuildProvider(fakeGroq);
                var service = new WrongQuestionService(db, NullLogger<WrongQuestionService>.Instance, sp);

                var outcome = await service.AskAiWrongQuestionAsync(seeded.UserId, seeded.QuestionId);

                Assert.Equal(200, outcome.StatusCode);
                Assert.NotNull(outcome.Data);
                Assert.Equal("hint", outcome.Data!.Mode);
                Assert.Equal(2, fakeGroq.CapturedCalls.Count);
            }
            finally
            {
                await CleanupIsolatedSqlServerCaseAsync(
                    cs, seeded.UserId, seeded.Exam1Id, seeded.Exam2Id, seeded.Result1Id, seeded.Result2Id, seeded.QuestionId);
            }
        }

        // Test 9
        [SkippableFact]
        [Trait("Category", "SqlServerIntegration")]
        public async Task SqlServer_AskAi_WhenDismissedConcurrentlyDuringGroq_Returns404()
        {
            string cs = await EnsureSafeIsolatedTestSqlServerAsync();
            await using var setupDb = CreateSqlServerContext(cs);
            var seeded = await SeedIsolatedSqlServerCaseAsync(setupDb, initialMastered: true);

            try
            {
                var fakeGroq = new FakeGroqChatClient
                {
                    OnBeforeReturnAsync = async (callIndex, _) =>
                    {
                        if (callIndex != 1)
                            return;

                        await using var dismissDb = CreateSqlServerContext(cs);
                        using var spDismiss = BuildProvider(new FakeGroqChatClient());
                        var wqDismiss = new WrongQuestionService(dismissDb, NullLogger<WrongQuestionService>.Instance, spDismiss);
                        var dismissOutcome = await wqDismiss.DismissWrongQuestionAsync(seeded.UserId, seeded.QuestionId);
                        Assert.Equal(200, dismissOutcome.StatusCode);
                    }
                };

                await using var db = CreateSqlServerContext(cs);
                using var sp = BuildProvider(fakeGroq);
                var service = new WrongQuestionService(db, NullLogger<WrongQuestionService>.Instance, sp);

                var outcome = await service.AskAiWrongQuestionAsync(seeded.UserId, seeded.QuestionId);

                Assert.Equal(404, outcome.StatusCode);
                Assert.Equal("WRONG_QUESTION_NOT_FOUND", outcome.Code);
                Assert.Single(fakeGroq.CapturedCalls);
            }
            finally
            {
                await CleanupIsolatedSqlServerCaseAsync(
                    cs, seeded.UserId, seeded.Exam1Id, seeded.Exam2Id, seeded.Result1Id, seeded.Result2Id, seeded.QuestionId);
            }
        }

        // Test 10B
        [SkippableFact]
        [Trait("Category", "SqlServerIntegration")]
        public async Task SqlServer_AskAi_WhenRealSqlDeadlock1205OccursAtPhase3_RecoversAndRetriesOnlyPhase3()
        {
            string cs = await EnsureSafeIsolatedTestSqlServerAsync();
            await using var setupDb = CreateSqlServerContext(cs);
            var seeded = await SeedIsolatedSqlServerCaseAsync(setupDb, initialMastered: false);

            try
            {
                using var rivalHoldLockReady = new ManualResetEventSlim(false);
                using var phase3Attempted = new ManualResetEventSlim(false);
                Task? rivalTask = null;

                var fakeGroq = new FakeGroqChatClient
                {
                    OnBeforeReturnAsync = (_, _) =>
                    {
                        rivalTask = Task.Run(async () =>
                        {
                            await using var rivalConn = new SqlConnection(cs);
                            await rivalConn.OpenAsync();
                            await using var rivalTx = await rivalConn.BeginTransactionAsync(IsolationLevel.ReadCommitted);

                            // Session 2 acquires U/X lock on ExamResults first, then waits to lock WrongQuestionProgress
                            await using (var cmd1 = new SqlCommand(
                                "SELECT ResultId FROM dbo.ExamResults WITH (UPDLOCK, HOLDLOCK) WHERE ResultId = @rid",
                                rivalConn, (SqlTransaction)rivalTx))
                            {
                                cmd1.Parameters.AddWithValue("@rid", seeded.Result1Id);
                                await cmd1.ExecuteScalarAsync();
                            }

                            rivalHoldLockReady.Set();
                            phase3Attempted.Wait(TimeSpan.FromSeconds(5));

                            await using (var cmd2 = new SqlCommand(
                                "SELECT ProgressId FROM dbo.WrongQuestionProgress WITH (UPDLOCK, HOLDLOCK) WHERE UserId = @uid AND QuestionId = @qid",
                                rivalConn, (SqlTransaction)rivalTx))
                            {
                                cmd2.Parameters.AddWithValue("@uid", seeded.UserId);
                                cmd2.Parameters.AddWithValue("@qid", seeded.QuestionId);
                                await cmd2.ExecuteScalarAsync();
                            }

                            await rivalTx.CommitAsync();
                        });

                        rivalHoldLockReady.Wait(TimeSpan.FromSeconds(5));
                        phase3Attempted.Set();
                        return Task.CompletedTask;
                    }
                };

                await using var db = CreateSqlServerContext(cs);
                using var sp = BuildProvider(fakeGroq);
                var service = new WrongQuestionService(db, NullLogger<WrongQuestionService>.Instance, sp);

                var outcome = await service.AskAiWrongQuestionAsync(seeded.UserId, seeded.QuestionId);
                if (rivalTask != null)
                {
                    try { await rivalTask; } catch (SqlException) { }
                }

                Assert.Equal(200, outcome.StatusCode);
                Assert.Single(fakeGroq.CapturedCalls);
            }
            finally
            {
                await CleanupIsolatedSqlServerCaseAsync(
                    cs, seeded.UserId, seeded.Exam1Id, seeded.Exam2Id, seeded.Result1Id, seeded.Result2Id, seeded.QuestionId);
            }
        }
    }
}
