using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using QuizApi.Controllers;
using QuizApi.Models;
using QuizApi.Services;
using Xunit;

namespace QuizApi.Tests
{
    public class ExamImmutabilitySqlServerTests
    {
        private const string ConnectionEnvVar = "QUIZ_TEST_SQLSERVER_CONNECTION";
        private const string ExpectedDbEnvVar = "QUIZ_TEST_SQLSERVER_EXPECTED_DATABASE";
        private const string ProductionDbName = "QuizSystemDB";

        private static async Task<string> EnsureSafeIsolatedTestSqlServerAsync()
        {
            string? connectionString = Environment.GetEnvironmentVariable(ConnectionEnvVar);
            string? expectedDb = Environment.GetEnvironmentVariable(ExpectedDbEnvVar);

            Skip.If(
                string.IsNullOrWhiteSpace(connectionString) || string.IsNullOrWhiteSpace(expectedDb),
                $"Bỏ qua SQL Server integration test: Cần thiết lập {ConnectionEnvVar} và {ExpectedDbEnvVar} trỏ tới database test riêng.");

            var builder = new SqlConnectionStringBuilder(connectionString);
            string catalog = builder.InitialCatalog?.Trim() ?? string.Empty;
            string expected = expectedDb!.Trim();

            Assert.False(string.IsNullOrWhiteSpace(catalog));
            Assert.False(string.Equals(catalog, ProductionDbName, StringComparison.OrdinalIgnoreCase),
                $"TUYỆT ĐỐI CẤM chạy test trên {ProductionDbName}.");
            Assert.Equal(expected, catalog, ignoreCase: true);
            Assert.True(
                catalog.StartsWith("QuizApiAskAiTest_", StringComparison.OrdinalIgnoreCase) ||
                catalog.StartsWith("QuizApiTest_", StringComparison.OrdinalIgnoreCase),
                "Database test phải dùng tiền tố QuizApiAskAiTest_ hoặc QuizApiTest_.");

            await using var conn = new SqlConnection(connectionString);
            await conn.OpenAsync();
            await using var dbNameCmd = new SqlCommand("SELECT DB_NAME()", conn);
            var actualDb = Convert.ToString(await dbNameCmd.ExecuteScalarAsync())?.Trim();
            Assert.False(string.Equals(actualDb, ProductionDbName, StringComparison.OrdinalIgnoreCase));
            Assert.Equal(expected, actualDb, ignoreCase: true);

            return connectionString!;
        }

        private static QuizDbContext CreateSqlServerContext(string connectionString, params IInterceptor[] interceptors)
        {
            var builder = new DbContextOptionsBuilder<QuizDbContext>()
                .UseSqlServer(connectionString);
            if (interceptors.Length > 0)
            {
                builder.AddInterceptors(interceptors);
            }
            return new QuizDbContext(builder.Options);
        }

        private static ControllerContext CreateControllerContext(int userId, string username, string role)
        {
            return new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                    {
                        new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
                        new Claim(ClaimTypes.Name, username),
                        new Claim(ClaimTypes.Role, role)
                    }, "TestAuth"))
                }
            };
        }

        private static ExamsController CreateExamsController(QuizDbContext db, User admin)
        {
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["GroqSettings:ApiKey"] = "test-key",
                    ["Cloudinary:CloudName"] = "test",
                    ["Cloudinary:ApiKey"] = "test",
                    ["Cloudinary:ApiSecret"] = "test"
                })
                .Build();
            var ctrl = new ExamsController(db, new FileParserService(), new GroqService(new HttpClient(), config), new CloudinaryService(config));
            ctrl.ControllerContext = CreateControllerContext(admin.UserId, admin.Username!, "Admin");
            return ctrl;
        }

        private static ExamResultsController CreateExamResultsController(QuizDbContext db, User user)
        {
            var services = new ServiceCollection().BuildServiceProvider();
            var wrongSvc = new WrongQuestionService(db, NullLogger<WrongQuestionService>.Instance, services);
            var finSvc = new ExamSessionFinalizationService(db, wrongSvc, NullLogger<ExamSessionFinalizationService>.Instance);
            var ctrl = new ExamResultsController(db, wrongSvc, NullLogger<ExamResultsController>.Instance, finSvc);
            ctrl.ControllerContext = CreateControllerContext(user.UserId, user.Username!, "User");
            return ctrl;
        }

        private static JsonElement ToJson(object? value)
        {
            var json = JsonSerializer.Serialize(value, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }

        private sealed class PauseOnExamResultInsertInterceptor : SaveChangesInterceptor
        {
            private readonly TaskCompletionSource<bool> _holdingLockTcs;
            private readonly TaskCompletionSource<bool> _releaseTxATcs;
            private int _triggered;

            public PauseOnExamResultInsertInterceptor(
                TaskCompletionSource<bool> holdingLockTcs,
                TaskCompletionSource<bool> releaseTxATcs)
            {
                _holdingLockTcs = holdingLockTcs;
                _releaseTxATcs = releaseTxATcs;
            }

            public override async ValueTask<int> SavedChangesAsync(
                SaveChangesCompletedEventData eventData,
                int result,
                CancellationToken cancellationToken = default)
            {
                if (eventData.Context != null
                    && eventData.Context.ChangeTracker.Entries<ExamResult>().Any()
                    && Interlocked.CompareExchange(ref _triggered, 1, 0) == 0)
                {
                    _holdingLockTcs.TrySetResult(true);
                    await _releaseTxATcs.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
                }

                return result;
            }
        }

        [SkippableFact]
        [Trait("Category", "SqlServerIntegration")]
        public async Task SqlServer_StartExamAndAddQuestion_BlockViaUpdlockAndRejectMutationAfterSnapshot()
        {
            string cs = await EnsureSafeIsolatedTestSqlServerAsync();
            var suffix = Guid.NewGuid().ToString("N")[..8];

            int examId = 0;
            int adminId = 0;
            int studentId = 0;
            var createdQuestionIds = new List<int>();
            var txAHoldingLock = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseTxA = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            try
            {
                User admin;
                User student;
                int extraQuestionId;

                await using (var setupDb = CreateSqlServerContext(cs))
                {
                    admin = new User
                    {
                        Username = $"sql_admin_{suffix}",
                        PasswordHash = "hash",
                        FullName = "SQL Admin",
                        Email = $"sql_admin_{suffix}@test.local",
                        Role = "Admin",
                        IsActive = true,
                        CreatedAt = DateTime.UtcNow
                    };
                    student = new User
                    {
                        Username = $"sql_stu_{suffix}",
                        PasswordHash = "hash",
                        FullName = "SQL Student",
                        Email = $"sql_stu_{suffix}@test.local",
                        Role = "User",
                        IsActive = true,
                        CreatedAt = DateTime.UtcNow
                    };
                    setupDb.Users.AddRange(admin, student);
                    await setupDb.SaveChangesAsync();
                    adminId = admin.UserId;
                    studentId = student.UserId;

                    var exam = new Exam
                    {
                        Title = $"SQL Lock Exam {suffix}",
                        Category = "Toán",
                        Level = "Sơ cấp",
                        TimeLimit = 20,
                        TotalScore = 10,
                        Status = "Published",
                        AccessMode = "Public",
                        CreatedBy = admin.Username,
                        CreatedAt = DateTime.UtcNow,
                        ApprovedBy = admin.UserId,
                        ApprovedAt = DateTime.UtcNow
                    };
                    setupDb.Exams.Add(exam);
                    await setupDb.SaveChangesAsync();
                    examId = exam.ExamId;

                    for (int i = 1; i <= 11; i++)
                    {
                        var q = new QuestionBank
                        {
                            Category = "Toán",
                            Level = "Sơ cấp",
                            Content = $"SQL Lock Q{i} {suffix}?",
                            OptionA = "A",
                            OptionB = "B",
                            CorrectOption = "A",
                            IsActive = true,
                            CreatedAt = DateTime.UtcNow
                        };
                        setupDb.QuestionBank.Add(q);
                        await setupDb.SaveChangesAsync();
                        createdQuestionIds.Add(q.QuestionId);

                        if (i <= 10)
                        {
                            setupDb.ExamQuestions.Add(new ExamQuestion
                            {
                                ExamId = examId,
                                QuestionId = q.QuestionId,
                                OrderIndex = i
                            });
                        }
                    }

                    await setupDb.SaveChangesAsync();
                    extraQuestionId = createdQuestionIds[10];
                }

                var txATask = Task.Run(async () =>
                {
                    await using var dbA = CreateSqlServerContext(cs, new PauseOnExamResultInsertInterceptor(txAHoldingLock, releaseTxA));
                    var resCtrl = CreateExamResultsController(dbA, student);
                    return await resCtrl.StartExam(new StartExamRequest { ExamId = examId });
                });

                // Wait until Transaction A holds UPDLOCK, HOLDLOCK on Exams inside its open transaction
                await txAHoldingLock.Task.WaitAsync(TimeSpan.FromSeconds(10));

                var txBTask = Task.Run(async () =>
                {
                    await using var dbB = CreateSqlServerContext(cs);
                    var examsCtrl = CreateExamsController(dbB, admin);
                    return await examsCtrl.AddQuestion(examId, extraQuestionId, null);
                });

                // Prove Transaction B is physically blocked waiting on Transaction A's UPDLOCK, HOLDLOCK
                var winner = await Task.WhenAny(txBTask, Task.Delay(350));
                Assert.NotSame(txBTask, winner);
                Assert.False(txBTask.IsCompleted);

                // Release Transaction A to finish snapshot and commit
                releaseTxA.SetResult(true);

                var txAResult = await txATask;
                var txBResult = await txBTask;

                Assert.IsType<OkObjectResult>(txAResult);
                var conflict = Assert.IsType<ConflictObjectResult>(txBResult);
                Assert.Equal(ExamLockHelper.ExamAttemptLockedCode, ToJson(conflict.Value).GetProperty("code").GetString());

                await using var verifyDb = CreateSqlServerContext(cs);
                int eqCount = await verifyDb.ExamQuestions.CountAsync(eq => eq.ExamId == examId);
                Assert.Equal(10, eqCount);
            }
            finally
            {
                releaseTxA.TrySetResult(true);
                await using var cleanupDb = CreateSqlServerContext(cs);
                if (examId > 0)
                {
                    var resultIds = await cleanupDb.ExamResults
                        .Where(r => r.ExamId == examId)
                        .Select(r => r.ResultId)
                        .ToListAsync();
                    if (resultIds.Count > 0)
                    {
                        var snaps = await cleanupDb.ExamSnapshotQuestions.Where(s => resultIds.Contains(s.ResultId)).ToListAsync();
                        cleanupDb.ExamSnapshotQuestions.RemoveRange(snaps);
                        var results = await cleanupDb.ExamResults.Where(r => resultIds.Contains(r.ResultId)).ToListAsync();
                        cleanupDb.ExamResults.RemoveRange(results);
                    }
                    var links = await cleanupDb.ExamQuestions.Where(eq => eq.ExamId == examId).ToListAsync();
                    cleanupDb.ExamQuestions.RemoveRange(links);
                    var examEntity = await cleanupDb.Exams.FindAsync(examId);
                    if (examEntity != null) cleanupDb.Exams.Remove(examEntity);
                }

                if (createdQuestionIds.Count > 0)
                {
                    var qs = await cleanupDb.QuestionBank.Where(q => createdQuestionIds.Contains(q.QuestionId)).ToListAsync();
                    cleanupDb.QuestionBank.RemoveRange(qs);
                }

                var userIds = new[] { adminId, studentId }.Where(id => id > 0).ToList();
                if (userIds.Count > 0)
                {
                    var users = await cleanupDb.Users.Where(u => userIds.Contains(u.UserId)).ToListAsync();
                    cleanupDb.Users.RemoveRange(users);
                }

                await cleanupDb.SaveChangesAsync();
            }
        }

        [SkippableFact]
        [Trait("Category", "SqlServerIntegration")]
        public async Task SqlServer_ForkQuestionAndConcurrentAddQuestion_BlockedAndRetriedCleanly()
        {
            string cs = await EnsureSafeIsolatedTestSqlServerAsync();
            var suffix = Guid.NewGuid().ToString("N")[..8];

            int adminId = 0;
            int examBId = 0;
            int examCId = 0;
            int q1Id = 0;
            var extraQuestionIds = new List<int>();

            try
            {
                User admin;
                QuestionBank q1;

                await using (var setupDb = CreateSqlServerContext(cs))
                {
                    admin = new User
                    {
                        Username = $"sql_fadmin_{suffix}",
                        PasswordHash = "hash",
                        FullName = "SQL Fork Admin",
                        Email = $"sql_fadmin_{suffix}@test.local",
                        Role = "Admin",
                        IsActive = true,
                        CreatedAt = DateTime.UtcNow
                    };
                    setupDb.Users.Add(admin);
                    await setupDb.SaveChangesAsync();
                    adminId = admin.UserId;

                    q1 = new QuestionBank
                    {
                        Category = "Toán",
                        Level = "Sơ cấp",
                        Content = $"SQL Fork Q1 {suffix}?",
                        OptionA = "A",
                        OptionB = "B",
                        CorrectOption = "A",
                        IsActive = true,
                        CreatedAt = DateTime.UtcNow
                    };
                    setupDb.QuestionBank.Add(q1);
                    await setupDb.SaveChangesAsync();
                    q1Id = q1.QuestionId;

                    var examB = new Exam
                    {
                        Title = $"SQL Fork Exam B {suffix}",
                        Category = "Toán",
                        Level = "Sơ cấp",
                        TimeLimit = 20,
                        TotalScore = 10,
                        Status = "Draft",
                        AccessMode = "Public",
                        CreatedBy = admin.Username,
                        CreatedAt = DateTime.UtcNow
                    };
                    var examC = new Exam
                    {
                        Title = $"SQL Fork Exam C {suffix}",
                        Category = "Toán",
                        Level = "Sơ cấp",
                        TimeLimit = 20,
                        TotalScore = 10,
                        Status = "Draft",
                        AccessMode = "Public",
                        CreatedBy = admin.Username,
                        CreatedAt = DateTime.UtcNow
                    };
                    setupDb.Exams.AddRange(examB, examC);
                    await setupDb.SaveChangesAsync();
                    examBId = examB.ExamId;
                    examCId = examC.ExamId;

                    setupDb.ExamQuestions.Add(new ExamQuestion { ExamId = examBId, QuestionId = q1Id, OrderIndex = 1 });
                    await setupDb.SaveChangesAsync();
                }

                // Add Q1 to Exam C while ForkQuestion(Q1, TargetExamId=ExamB, RetireOriginal=true) runs concurrently
                var addTask = Task.Run(async () =>
                {
                    await using var dbAdd = CreateSqlServerContext(cs);
                    var examsCtrl = CreateExamsController(dbAdd, admin);
                    return await examsCtrl.AddQuestion(examCId, q1Id, null);
                });

                var forkTask = Task.Run(async () =>
                {
                    await using var dbFork = CreateSqlServerContext(cs);
                    var qCtrl = new QuestionsController(dbFork)
                    {
                        ControllerContext = CreateControllerContext(admin.UserId, admin.Username!, "Admin")
                    };
                    return await qCtrl.ForkQuestion(q1Id, new ForkQuestionRequest
                    {
                        Content = q1.Content,
                        OptionA = q1.OptionA,
                        OptionB = q1.OptionB,
                        CorrectOption = "B",
                        Category = q1.Category,
                        Level = q1.Level,
                        TargetExamId = examBId,
                        RetireOriginal = true
                    });
                });

                var addRes = await addTask;
                var forkRes = await forkTask;

                // Exactly one invariant must hold: never both Exam C linked to Q1 AND Q1 retired (IsActive == false)!
                await using var verifyDb = CreateSqlServerContext(cs);
                var q1After = await verifyDb.QuestionBank.AsNoTracking().FirstAsync(q => q.QuestionId == q1Id);
                bool examCHasQ1 = await verifyDb.ExamQuestions.AsNoTracking().AnyAsync(eq => eq.ExamId == examCId && eq.QuestionId == q1Id);

                Assert.False(examCHasQ1 && !q1After.IsActive);

                if (forkRes is ObjectResult obj && obj.StatusCode == StatusCodes.Status201Created)
                {
                    extraQuestionIds.Add(ToJson(obj.Value).GetProperty("questionId").GetInt32());
                    Assert.IsType<BadRequestObjectResult>(addRes);
                }
                else
                {
                    Assert.IsType<OkObjectResult>(addRes);
                    Assert.IsType<ConflictObjectResult>(forkRes);
                }
            }
            finally
            {
                await using var cleanupDb = CreateSqlServerContext(cs);
                var examIds = new[] { examBId, examCId }.Where(id => id > 0).ToList();
                if (examIds.Count > 0)
                {
                    var links = await cleanupDb.ExamQuestions.Where(eq => examIds.Contains(eq.ExamId)).ToListAsync();
                    cleanupDb.ExamQuestions.RemoveRange(links);
                    var exams = await cleanupDb.Exams.Where(e => examIds.Contains(e.ExamId)).ToListAsync();
                    cleanupDb.Exams.RemoveRange(exams);
                }

                var qIds = extraQuestionIds.Append(q1Id).Where(id => id > 0).Distinct().ToList();
                if (qIds.Count > 0)
                {
                    var qs = await cleanupDb.QuestionBank.Where(q => qIds.Contains(q.QuestionId)).ToListAsync();
                    cleanupDb.QuestionBank.RemoveRange(qs);
                }

                if (adminId > 0)
                {
                    var adminEntity = await cleanupDb.Users.FindAsync(adminId);
                    if (adminEntity != null) cleanupDb.Users.Remove(adminEntity);
                }

                await cleanupDb.SaveChangesAsync();
            }
        }
    }
}
