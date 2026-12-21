using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using QuizApi.Controllers;
using QuizApi.Models;
using QuizApi.Services;
using Xunit;

namespace QuizApi.Tests
{
    public class ExamLifecycleTests
    {
        private static SqliteConnection CreateConnection()
        {
            var connection = new SqliteConnection("DataSource=:memory:");
            connection.Open();

            using var cmd = connection.CreateCommand();
            cmd.CommandText = @"
                PRAGMA foreign_keys = ON;

                CREATE TABLE Users (
                    UserId INTEGER PRIMARY KEY AUTOINCREMENT,
                    Username TEXT NOT NULL UNIQUE,
                    PasswordHash TEXT NOT NULL,
                    FullName TEXT NOT NULL,
                    Email TEXT NULL,
                    Role TEXT NOT NULL,
                    IsActive INTEGER NOT NULL DEFAULT 1,
                    CreatedAt TEXT NOT NULL
                );

                CREATE TABLE QuestionBank (
                    QuestionId INTEGER PRIMARY KEY AUTOINCREMENT,
                    Category TEXT NOT NULL,
                    Level TEXT NOT NULL,
                    Content TEXT NOT NULL,
                    OptionA TEXT NOT NULL,
                    OptionB TEXT NOT NULL,
                    OptionC TEXT NULL,
                    OptionD TEXT NULL,
                    CorrectOption TEXT NOT NULL,
                    Explanation TEXT NULL,
                    ImageUrl TEXT NULL,
                    ScorePerQuestion REAL NOT NULL DEFAULT 1.0,
                    IsActive INTEGER NOT NULL DEFAULT 1,
                    CreatedAt TEXT NOT NULL
                );

                CREATE TABLE Exams (
                    ExamId INTEGER PRIMARY KEY AUTOINCREMENT,
                    Title TEXT NOT NULL,
                    Description TEXT NULL,
                    Category TEXT NULL,
                    Level TEXT NULL,
                    TimeLimit INTEGER NOT NULL,
                    TotalScore REAL NOT NULL,
                    Status TEXT NOT NULL,
                    CreatedBy TEXT NOT NULL,
                    CreatedAt TEXT NOT NULL,
                    ApprovedBy INTEGER NULL,
                    ApprovedAt TEXT NULL,
                    FOREIGN KEY (ApprovedBy) REFERENCES Users(UserId) ON DELETE NO ACTION
                );

                CREATE TABLE ExamQuestions (
                    ExamId INTEGER NOT NULL,
                    QuestionId INTEGER NOT NULL,
                    OrderIndex INTEGER NOT NULL DEFAULT 0,
                    PRIMARY KEY (ExamId, QuestionId),
                    FOREIGN KEY (ExamId) REFERENCES Exams(ExamId) ON DELETE CASCADE,
                    FOREIGN KEY (QuestionId) REFERENCES QuestionBank(QuestionId) ON DELETE NO ACTION
                );

                CREATE TABLE ExamResults (
                    ResultId INTEGER PRIMARY KEY AUTOINCREMENT,
                    ExamId INTEGER NOT NULL,
                    UserId INTEGER NOT NULL,
                    StartTime TEXT NOT NULL,
                    SubmitTime TEXT NULL,
                    Score REAL NULL,
                    Status TEXT NOT NULL,
                    SnapshotVersion INTEGER NOT NULL DEFAULT 0,
                    ScoringVersion TEXT NULL,
                    TotalQuestions INTEGER NULL,
                    CorrectAnswers INTEGER NULL,
                    Percentage TEXT NULL,
                    TimeLimitMinutes INTEGER NULL,
                    ExitCount INTEGER NOT NULL DEFAULT 0,
                    UNIQUE (UserId, ExamId),
                    FOREIGN KEY (ExamId) REFERENCES Exams(ExamId) ON DELETE NO ACTION,
                    FOREIGN KEY (UserId) REFERENCES Users(UserId) ON DELETE NO ACTION
                );

                CREATE TABLE UserAnswers (
                    AnswerId INTEGER NOT NULL DEFAULT 0,
                    ResultId INTEGER NOT NULL,
                    QuestionId INTEGER NOT NULL,
                    SelectedOption TEXT NULL,
                    IsCorrect INTEGER NOT NULL DEFAULT 0,
                    AnsweredAt TEXT NULL,
                    PRIMARY KEY (ResultId, QuestionId),
                    FOREIGN KEY (ResultId) REFERENCES ExamResults(ResultId) ON DELETE CASCADE
                );

                CREATE TABLE ExamSnapshotQuestions (
                    SnapshotQuestionId INTEGER PRIMARY KEY AUTOINCREMENT,
                    ResultId INTEGER NOT NULL,
                    ExamId INTEGER NOT NULL,
                    QuestionId INTEGER NOT NULL,
                    QuestionContent TEXT NOT NULL,
                    OptionA TEXT NOT NULL,
                    OptionB TEXT NOT NULL,
                    OptionC TEXT NULL,
                    OptionD TEXT NULL,
                    CorrectOption TEXT NOT NULL,
                    QuestionOrder INTEGER NOT NULL,
                    ImageUrl TEXT NULL,
                    Explanation TEXT NULL,
                    SnapshotVersion INTEGER NOT NULL DEFAULT 1,
                    CreatedAt TEXT NOT NULL,
                    FOREIGN KEY (ResultId) REFERENCES ExamResults(ResultId) ON DELETE CASCADE
                );

                CREATE TABLE ChatMessages (
                    MessageId INTEGER PRIMARY KEY AUTOINCREMENT,
                    Username TEXT NOT NULL,
                    UserMessage TEXT NOT NULL,
                    AiResponse TEXT NOT NULL,
                    SentAt TEXT NOT NULL,
                    Metadata TEXT NULL
                );

                CREATE TABLE Notifications (
                    NotificationId INTEGER PRIMARY KEY AUTOINCREMENT,
                    Title TEXT NOT NULL,
                    Message TEXT NOT NULL,
                    Type TEXT NOT NULL DEFAULT 'Exam',
                    TargetId INTEGER NULL,
                    IsRead INTEGER NOT NULL DEFAULT 0,
                    CreatedAt TEXT NOT NULL,
                    UserId INTEGER NULL
                );

                CREATE TABLE WrongQuestionProgress (
                    ProgressId INTEGER PRIMARY KEY AUTOINCREMENT,
                    UserId INTEGER NOT NULL,
                    QuestionId INTEGER NOT NULL,
                    IsMastered INTEGER NOT NULL DEFAULT 0,
                    IsDismissed INTEGER NOT NULL DEFAULT 0,
                    LastMissedResultId INTEGER NULL,
                    LastMissedAt TEXT NULL,
                    MasteredAt TEXT NULL,
                    DismissedAt TEXT NULL,
                    LastAttemptAt TEXT NULL,
                    AttemptCount INTEGER NOT NULL DEFAULT 0,
                    UNIQUE (UserId, QuestionId),
                    FOREIGN KEY (UserId) REFERENCES Users(UserId) ON DELETE NO ACTION
                );
            ";
            cmd.ExecuteNonQuery();
            TestSqliteSchemaHelper.EnsureAssignmentSchema(connection);
            return connection;
        }

        private static QuizDbContext CreateContext(SqliteConnection connection)
        {
            var options = new DbContextOptionsBuilder<QuizDbContext>()
                .UseSqlite(connection)
                .Options;
            return new QuizDbContext(options);
        }

        private static ExamsController CreateExamsController(QuizDbContext db, int userId, string username, string role)
        {
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["GroqSettings:ApiKey"] = "test-groq-key",
                    ["Cloudinary:CloudName"] = "test-cloud",
                    ["Cloudinary:ApiKey"] = "test-key",
                    ["Cloudinary:ApiSecret"] = "test-secret"
                })
                .Build();

            var controller = new ExamsController(
                db,
                new FileParserService(),
                new GroqService(new HttpClient(), config),
                new CloudinaryService(config));

            controller.ControllerContext = new ControllerContext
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

            return controller;
        }

        private static ExamResultsController CreateExamResultsController(QuizDbContext db, int userId, string username, string role = "User")
        {
            var services = new ServiceCollection().BuildServiceProvider();
            var wrongService = new WrongQuestionService(db, NullLogger<WrongQuestionService>.Instance, services);
            var controller = new ExamResultsController(db, wrongService, NullLogger<ExamResultsController>.Instance);

            controller.ControllerContext = new ControllerContext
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

            return controller;
        }

        private static async Task<User> SeedUserAsync(QuizDbContext db, string username, string role)
        {
            var user = new User
            {
                Username = username,
                PasswordHash = "hash",
                FullName = username,
                Role = role,
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            };
            db.Users.Add(user);
            await db.SaveChangesAsync();
            return user;
        }

        private static async Task<Exam> SeedExamWith10QuestionsAsync(
            QuizDbContext db,
            string title,
            string category,
            string level,
            string status,
            int timeLimit = 20,
            string createdBy = "admin",
            DateTime? createdAt = null)
        {
            var now = createdAt ?? DateTime.Now;
            var exam = new Exam
            {
                Title = title,
                Category = category,
                Level = level,
                TimeLimit = timeLimit,
                TotalScore = 10,
                Status = status,
                CreatedBy = createdBy,
                CreatedAt = now
            };
            db.Exams.Add(exam);
            await db.SaveChangesAsync();

            var qs = new List<QuestionBank>();
            for (int i = 1; i <= 10; i++)
            {
                qs.Add(new QuestionBank
                {
                    Category = category,
                    Level = level,
                    Content = $"{title} Q{i}",
                    OptionA = "Opt A",
                    OptionB = "Opt B",
                    OptionC = "Opt C",
                    OptionD = "Opt D",
                    CorrectOption = "A",
                    IsActive = true,
                    CreatedAt = now
                });
            }
            db.QuestionBank.AddRange(qs);
            await db.SaveChangesAsync();

            for (int i = 0; i < qs.Count; i++)
            {
                db.ExamQuestions.Add(new ExamQuestion
                {
                    ExamId = exam.ExamId,
                    QuestionId = qs[i].QuestionId,
                    OrderIndex = i + 1
                });
            }
            await db.SaveChangesAsync();
            return exam;
        }

        private static JsonElement ToJson(object? value) =>
            JsonSerializer.SerializeToElement(value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        [Fact]
        public async Task GetAdminExams_SupportsScopePaginationFiltersAndUserAccessRemainsPublishedOnly()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            var admin = await SeedUserAsync(db, "admin1", "Admin");
            var student = await SeedUserAsync(db, "user1", "User");

            var baseTime = new DateTime(2026, 1, 1, 10, 0, 0);
            var draftExam = await SeedExamWith10QuestionsAsync(db, "Đề Nháp C#", "C#", "Sơ cấp", "Draft", createdAt: baseTime.AddMinutes(1));
            var pubExam = await SeedExamWith10QuestionsAsync(db, "Đề Đăng Toán", "Math", "Trung cấp", "Published", createdAt: baseTime.AddMinutes(2));
            var aiExam = await SeedExamWith10QuestionsAsync(db, "Đề AI (Tạo bởi AI)", "C#", "Cao cấp", "Published", createdBy: "AI", createdAt: baseTime.AddMinutes(3));
            var archNoAttempt = await SeedExamWith10QuestionsAsync(db, "Đề Lưu Trữ 0 Lượt", "C#", "Sơ cấp", "Archived", createdAt: baseTime.AddMinutes(4));
            var archWithAttempt = await SeedExamWith10QuestionsAsync(db, "Đề Lưu Trữ Có Lượt", "SQL", "Trung cấp", "Archived", createdAt: baseTime.AddMinutes(5));

            db.ExamResults.Add(new ExamResult
            {
                ExamId = archWithAttempt.ExamId,
                UserId = student.UserId,
                StartTime = baseTime.AddMinutes(10),
                SubmitTime = baseTime.AddMinutes(15),
                Score = 8,
                Status = "Submitted",
                SnapshotVersion = 1,
                ScoringVersion = "SCALE10_V1",
                TotalQuestions = 10,
                CorrectAnswers = 8,
                Percentage = 80m,
                TimeLimitMinutes = 20
            });
            await db.SaveChangesAsync();

            var adminController = CreateExamsController(db, admin.UserId, admin.Username!, "Admin");

            // Validate page & pageSize boundaries
            Assert.IsType<BadRequestObjectResult>(await adminController.GetAdminExams(page: 0, pageSize: 20));
            Assert.IsType<BadRequestObjectResult>(await adminController.GetAdminExams(page: 1, pageSize: 101));

            // Active scope excludes Archived
            var activeRes = Assert.IsType<OkObjectResult>(await adminController.GetAdminExams(
                page: 1, pageSize: 2, scope: "active", source: "admin"));
            var activeJson = ToJson(activeRes.Value);
            Assert.Equal(2, activeJson.GetProperty("totalCount").GetInt32());
            Assert.Equal(1, activeJson.GetProperty("totalPages").GetInt32());
            Assert.Equal(2, activeJson.GetProperty("counts").GetProperty("activeAdmin").GetInt32());
            Assert.Equal(1, activeJson.GetProperty("counts").GetProperty("activeAi").GetInt32());
            Assert.Equal(2, activeJson.GetProperty("counts").GetProperty("archived").GetInt32());

            var activeIds = activeJson.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("examId").GetInt32()).ToList();
            Assert.Contains(draftExam.ExamId, activeIds);
            Assert.Contains(pubExam.ExamId, activeIds);
            Assert.DoesNotContain(archNoAttempt.ExamId, activeIds);
            Assert.DoesNotContain(archWithAttempt.ExamId, activeIds);
            Assert.DoesNotContain(aiExam.ExamId, activeIds);

            // Category filter "Toán" matches "Math" in DB
            var mathRes = Assert.IsType<OkObjectResult>(await adminController.GetAdminExams(
                scope: "active", category: "Toán"));
            var mathJson = ToJson(mathRes.Value);
            Assert.Equal(1, mathJson.GetProperty("totalCount").GetInt32());
            Assert.Equal(pubExam.ExamId, mathJson.GetProperty("items")[0].GetProperty("examId").GetInt32());

            // Archived scope with attemptFilter=none & has_attempts & search
            var archNoneRes = Assert.IsType<OkObjectResult>(await adminController.GetAdminExams(
                scope: "archived", attemptFilter: "none"));
            var archNoneJson = ToJson(archNoneRes.Value);
            Assert.Equal(1, archNoneJson.GetProperty("totalCount").GetInt32());
            Assert.Equal(archNoAttempt.ExamId, archNoneJson.GetProperty("items")[0].GetProperty("examId").GetInt32());

            var archHasRes = Assert.IsType<OkObjectResult>(await adminController.GetAdminExams(
                scope: "archived", attemptFilter: "has_attempts", search: "Có Lượt"));
            var archHasJson = ToJson(archHasRes.Value);
            Assert.Equal(1, archHasJson.GetProperty("totalCount").GetInt32());
            Assert.Equal(archWithAttempt.ExamId, archHasJson.GetProperty("items")[0].GetProperty("examId").GetInt32());

            // User GetAllExams returns only Published
            var userController = CreateExamsController(db, student.UserId, student.Username!, "User");
            var userAllRes = Assert.IsType<OkObjectResult>(await userController.GetAllExams());
            var userAllJson = ToJson(userAllRes.Value);
            var userExamIds = userAllJson.EnumerateArray().Select(x => x.GetProperty("examId").GetInt32()).ToList();
            Assert.Equal(2, userExamIds.Count);
            Assert.Contains(pubExam.ExamId, userExamIds);
            Assert.Contains(aiExam.ExamId, userExamIds);
            Assert.DoesNotContain(draftExam.ExamId, userExamIds);
            Assert.DoesNotContain(archNoAttempt.ExamId, userExamIds);
            Assert.DoesNotContain(archWithAttempt.ExamId, userExamIds);
        }

        [Fact]
        public async Task RestoreAndDuplicateTitleAndDeleteProtection_WorkAsSpecified()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            var admin = await SeedUserAsync(db, "admin1", "Admin");
            var student = await SeedUserAsync(db, "student1", "User");

            var archZero = await SeedExamWith10QuestionsAsync(db, "Kiểm tra C# Cơ bản", "C#", "Sơ cấp", "Archived");
            var archWithResult = await SeedExamWith10QuestionsAsync(db, "Đề Đã Thi", "C#", "Sơ cấp", "Archived");
            archWithResult.ApprovedBy = admin.UserId;
            archWithResult.ApprovedAt = DateTime.Now.AddDays(-1);
            await db.SaveChangesAsync();

            var submittedResult = new ExamResult
            {
                ExamId = archWithResult.ExamId,
                UserId = student.UserId,
                StartTime = DateTime.Now.AddMinutes(-10),
                SubmitTime = DateTime.Now,
                Score = 9,
                Status = "Submitted",
                SnapshotVersion = 1,
                ScoringVersion = "SCALE10_V1",
                TotalQuestions = 10,
                CorrectAnswers = 9,
                Percentage = 90m,
                TimeLimitMinutes = 20
            };
            db.ExamResults.Add(submittedResult);
            await db.SaveChangesAsync();

            var adminController = CreateExamsController(db, admin.UserId, admin.Username!, "Admin");

            // Task E: Duplicate title against Archived exam still returns 409 Conflict
            var dupCreate = await adminController.CreateExam(new CreateExamRequest
            {
                Title = "  kiểm tra c# cơ bản ",
                Category = "C#",
                Level = "Sơ cấp",
                TimeLimit = 15,
                QuestionCount = 0
            });
            Assert.IsType<ConflictObjectResult>(dupCreate);

            // Task C & F1: Delete exam with Submitted attempt -> 409 Conflict, history preserved
            var blockedDelete = await adminController.DeleteExam(archWithResult.ExamId);
            Assert.IsType<ConflictObjectResult>(blockedDelete);
            Assert.NotNull(await db.Exams.AsNoTracking().FirstOrDefaultAsync(e => e.ExamId == archWithResult.ExamId));
            Assert.NotNull(await db.ExamResults.AsNoTracking().FirstOrDefaultAsync(r => r.ResultId == submittedResult.ResultId));

            // Task D: Restore Archived -> Draft (same ExamId, resets ApprovedBy/ApprovedAt, preserves history)
            var restoreOk = await adminController.RestoreExam(archWithResult.ExamId);
            Assert.IsType<OkObjectResult>(restoreOk);
            var restoredExam = await db.Exams.AsNoTracking().SingleAsync(e => e.ExamId == archWithResult.ExamId);
            Assert.Equal("Draft", restoredExam.Status);
            Assert.Null(restoredExam.ApprovedBy);
            Assert.Null(restoredExam.ApprovedAt);
            Assert.NotNull(await db.ExamResults.AsNoTracking().FirstOrDefaultAsync(r => r.ResultId == submittedResult.ResultId));

            // Restore non-Archived fails
            Assert.IsType<BadRequestObjectResult>(await adminController.RestoreExam(archWithResult.ExamId));

            // Task C: Archived exam with 0 attempts can be hard-deleted safely
            db.Notifications.Add(new Notification
            {
                Title = "Notif",
                Message = "Notif",
                Type = "Exam",
                TargetId = archZero.ExamId,
                CreatedAt = DateTime.Now
            });
            await db.SaveChangesAsync();

            var okDelete = await adminController.DeleteExam(archZero.ExamId);
            Assert.IsType<OkObjectResult>(okDelete);
            Assert.Null(await db.Exams.AsNoTracking().FirstOrDefaultAsync(e => e.ExamId == archZero.ExamId));
            Assert.Empty(await db.ExamQuestions.Where(eq => eq.ExamId == archZero.ExamId).ToListAsync());
            Assert.Empty(await db.Notifications.Where(n => n.TargetId == archZero.ExamId).ToListAsync());
        }

        [Theory]
        [InlineData("Archived")]
        [InlineData("Draft")]
        public async Task LifecycleMatrix_InProgressSessionSurvivesArchiveOrDraft_WhileNewUsersBlocked(string nextStatus)
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            var admin = await SeedUserAsync(db, "admin1", "Admin");
            var activeUser = await SeedUserAsync(db, "student_active", "User");
            var newUser = await SeedUserAsync(db, "student_new", "User");

            var exam = await SeedExamWith10QuestionsAsync(db, $"Đề Lifecycle {nextStatus}", "C#", "Trung cấp", "Published", timeLimit: 25);

            var adminExamsCtrl = CreateExamsController(db, admin.UserId, admin.Username!, "Admin");
            var activeResultsCtrl = CreateExamResultsController(db, activeUser.UserId, activeUser.Username!);
            var newResultsCtrl = CreateExamResultsController(db, newUser.UserId, newUser.Username!);

            // 1. Active user starts exam while Published
            var startRes = Assert.IsType<OkObjectResult>(
                await activeResultsCtrl.StartExam(new StartExamRequest { ExamId = exam.ExamId }));
            var startJson = ToJson(startRes.Value);
            int resultId = startJson.GetProperty("resultId").GetInt32();
            var originalStart = (await db.ExamResults.AsNoTracking().SingleAsync(r => r.ResultId == resultId)).StartTime;

            // 2. Admin changes Published -> Archived (or Draft)
            if (nextStatus == "Archived")
            {
                Assert.IsType<OkObjectResult>(await adminExamsCtrl.ArchiveExam(exam.ExamId));
            }
            else
            {
                Assert.IsType<OkObjectResult>(await adminExamsCtrl.UpdateExam(exam.ExamId, new Exam
                {
                    ExamId = exam.ExamId,
                    Title = exam.Title,
                    Category = exam.Category,
                    Level = exam.Level,
                    TimeLimit = 45, // changed on Exam, must NOT reset snapshot/TimeLimitMinutes on active attempt
                    TotalScore = 10,
                    Status = "Draft"
                }));
            }

            // Task F1: Admin CANNOT delete exam while In_Progress exists
            var deleteInProgress = await adminExamsCtrl.DeleteExam(exam.ExamId);
            Assert.IsType<ConflictObjectResult>(deleteInProgress);
            Assert.NotNull(await db.ExamResults.AsNoTracking().FirstOrDefaultAsync(r => r.ResultId == resultId));

            // Task F3: Reload (F5) via GetExamSession still succeeds & preserves snapshot/TimeLimitMinutes
            var sessionRes = Assert.IsType<OkObjectResult>(await activeResultsCtrl.GetExamSession(resultId));
            var sessionJson = ToJson(sessionRes.Value);
            Assert.Equal(10, sessionJson.GetProperty("questions").GetArrayLength());
            Assert.Equal(25, sessionJson.GetProperty("examInfo").GetProperty("timeLimit").GetInt32());

            // Task F3: Autosave continues working
            int firstQId = sessionJson.GetProperty("questions")[0].GetProperty("questionId").GetInt32();
            var saveRes = Assert.IsType<OkObjectResult>(await activeResultsCtrl.SaveAnswers(resultId, new SaveAnswersRequest
            {
                Answers = new List<SaveAnswerItemDto>
                {
                    new() { QuestionId = firstQId, SelectedOption = "A" }
                }
            }));
            Assert.Equal(1, ToJson(saveRes.Value).GetProperty("totalAnswered").GetInt32());

            // Task F2 & G: Resume via StartExam works for In_Progress regardless of Draft/Archived, creates NO new ExamResult
            var resumeRes = Assert.IsType<OkObjectResult>(
                await activeResultsCtrl.StartExam(new StartExamRequest { ExamId = exam.ExamId }));
            var resumeJson = ToJson(resumeRes.Value);
            Assert.True(resumeJson.GetProperty("resumed").GetBoolean());
            Assert.Equal(resultId, resumeJson.GetProperty("resultId").GetInt32());
            Assert.Equal(1, await db.ExamResults.CountAsync(r => r.ExamId == exam.ExamId && r.UserId == activeUser.UserId));

            var unchangedResult = await db.ExamResults.AsNoTracking().SingleAsync(r => r.ResultId == resultId);
            Assert.Equal(originalStart, unchangedResult.StartTime);
            Assert.Equal(25, unchangedResult.TimeLimitMinutes);
            Assert.Equal(10, await db.ExamSnapshotQuestions.CountAsync(s => s.ResultId == resultId));

            // Task F4: New user who never started CANNOT start Archived/Draft exam
            var newAttemptBlocked = await newResultsCtrl.StartExam(new StartExamRequest { ExamId = exam.ExamId });
            Assert.IsType<BadRequestObjectResult>(newAttemptBlocked);
            Assert.Equal(0, await db.ExamResults.CountAsync(r => r.ExamId == exam.ExamId && r.UserId == newUser.UserId));

            // Task H: Cross-user access to active user's ResultId is rejected
            Assert.IsType<NotFoundObjectResult>(await newResultsCtrl.GetExamSession(resultId));
            Assert.IsType<NotFoundObjectResult>(await newResultsCtrl.SaveAnswers(resultId, new SaveAnswersRequest
            {
                Answers = new List<SaveAnswerItemDto> { new() { QuestionId = firstQId, SelectedOption = "B" } }
            }));
            Assert.IsType<NotFoundObjectResult>(await newResultsCtrl.SubmitExam(resultId, new SubmitExamRequest()));

            // Task F3: Active user submits successfully and score is preserved on SCALE10_V1
            var submitRes = Assert.IsType<OkObjectResult>(await activeResultsCtrl.SubmitExam(resultId, new SubmitExamRequest
            {
                Answers = new List<AnswerItem>
                {
                    new() { QuestionId = firstQId, SelectedOption = "A" }
                }
            }));
            Assert.Equal("Submitted", ToJson(submitRes.Value).GetProperty("status").GetString());
            var finalResult = await db.ExamResults.AsNoTracking().SingleAsync(r => r.ResultId == resultId);
            Assert.Equal("Submitted", finalResult.Status);
            Assert.Equal("SCALE10_V1", finalResult.ScoringVersion);
            Assert.Equal(1.0, finalResult.Score);
            Assert.Single(await db.UserAnswers.Where(ua => ua.ResultId == resultId && ua.SelectedOption == "A").ToListAsync());
        }

        [Fact]
        public async Task LifecycleSecurity_ExpiredSessionCannotExtendDeadlineOnResume()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            var admin = await SeedUserAsync(db, "admin1", "Admin");
            var student = await SeedUserAsync(db, "student_expired", "User");

            var exam = await SeedExamWith10QuestionsAsync(db, "Đề Hết Hạn", "C#", "Sơ cấp", "Published", timeLimit: 15);

            var resultsCtrl = CreateExamResultsController(db, student.UserId, student.Username!);
            var adminExamsCtrl = CreateExamsController(db, admin.UserId, admin.Username!, "Admin");

            var startRes = Assert.IsType<OkObjectResult>(
                await resultsCtrl.StartExam(new StartExamRequest { ExamId = exam.ExamId }));
            int resultId = ToJson(startRes.Value).GetProperty("resultId").GetInt32();

            // Simulate elapsed time past 15-min limit + grace period, and Admin archives exam
            var trackedResult = await db.ExamResults.SingleAsync(r => r.ResultId == resultId);
            trackedResult.StartTime = AppTimeHelper.NowVietnam().AddMinutes(-30);
            trackedResult.EffectiveDeadline = trackedResult.StartTime.Value.AddMinutes(15);
            await db.SaveChangesAsync();

            await adminExamsCtrl.ArchiveExam(exam.ExamId);

            // Resume returns remainingSeconds == 0 (no time extension!)
            var resumeRes = Assert.IsType<OkObjectResult>(
                await resultsCtrl.StartExam(new StartExamRequest { ExamId = exam.ExamId }));
            var resumeJson = ToJson(resumeRes.Value);
            Assert.Equal(0, resumeJson.GetProperty("remainingSeconds").GetInt32());

            // Autosave rejects with 409 EXAM_TIME_EXPIRED
            int qId = resumeJson.GetProperty("questions")[0].GetProperty("questionId").GetInt32();
            var saveExpired = await resultsCtrl.SaveAnswers(resultId, new SaveAnswersRequest
            {
                Answers = new List<SaveAnswerItemDto>
                {
                    new() { QuestionId = qId, SelectedOption = "A" }
                }
            });
            Assert.IsType<ConflictObjectResult>(saveExpired);

            // Submit classifies as Expired
            var submitExpired = Assert.IsType<OkObjectResult>(
                await resultsCtrl.SubmitExam(resultId, new SubmitExamRequest()));
            Assert.Equal("Expired", ToJson(submitExpired.Value).GetProperty("status").GetString());
        }

        [Fact]
        public async Task ExitPolicy_AllowsOneExitWithDraftSaveAndForcesSubmitOnSecondExit()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            var student = await SeedUserAsync(db, "student_exit", "User");
            var exam = await SeedExamWith10QuestionsAsync(db, "Đề Kiểm Tra Exit", "C#", "Sơ cấp", "Published", timeLimit: 20);

            var resultsCtrl = CreateExamResultsController(db, student.UserId, student.Username!);

            var startRes = Assert.IsType<OkObjectResult>(
                await resultsCtrl.StartExam(new StartExamRequest { ExamId = exam.ExamId }));
            var startJson = ToJson(startRes.Value);
            int resultId = startJson.GetProperty("resultId").GetInt32();
            int firstQId = startJson.GetProperty("questions")[0].GetProperty("questionId").GetInt32();
            int secondQId = startJson.GetProperty("questions")[1].GetProperty("questionId").GetInt32();

            // Lần thoát 1: giữ In_Progress, ExitCount = 1, lưu nháp đáp án
            var exit1Res = Assert.IsType<OkObjectResult>(
                await resultsCtrl.RecordExamExit(resultId, new SubmitExamRequest
                {
                    Answers = new List<AnswerItem>
                    {
                        new() { QuestionId = firstQId, SelectedOption = "A" }
                    }
                }));
            var exit1Json = ToJson(exit1Res.Value);
            Assert.False(exit1Json.GetProperty("forcedSubmit").GetBoolean());
            Assert.Equal(1, exit1Json.GetProperty("exitCount").GetInt32());

            // Kiểm tra active-session trả về đang làm dở với exitCount = 1
            var activeRes = Assert.IsType<OkObjectResult>(await resultsCtrl.GetActiveSession());
            var activeJson = ToJson(activeRes.Value);
            Assert.True(activeJson.GetProperty("hasActiveSession").GetBoolean());
            Assert.Equal(resultId, activeJson.GetProperty("resultId").GetInt32());
            Assert.Equal(1, activeJson.GetProperty("exitCount").GetInt32());

            // GetSession trả về exitCount = 1 và đáp án nháp vẫn còn
            var sessionRes = Assert.IsType<OkObjectResult>(await resultsCtrl.GetExamSession(resultId));
            var sessionJson = ToJson(sessionRes.Value);
            Assert.Equal(1, sessionJson.GetProperty("exitCount").GetInt32());
            Assert.Single(sessionJson.GetProperty("savedAnswers").EnumerateArray());

            // Lần thoát 2: cưỡng chế nộp bài (Status = Submitted)
            var exit2Res = Assert.IsType<OkObjectResult>(
                await resultsCtrl.RecordExamExit(resultId, new SubmitExamRequest
                {
                    Answers = new List<AnswerItem>
                    {
                        new() { QuestionId = firstQId, SelectedOption = "A" },
                        new() { QuestionId = secondQId, SelectedOption = "A" }
                    }
                }));
            var exit2Json = ToJson(exit2Res.Value);
            Assert.True(exit2Json.GetProperty("forcedSubmit").GetBoolean());
            Assert.Equal(2, exit2Json.GetProperty("exitCount").GetInt32());
            Assert.Equal("Submitted", exit2Json.GetProperty("status").GetString());
            Assert.Equal(2.0, exit2Json.GetProperty("score").GetDouble());

            var persisted = await db.ExamResults.AsNoTracking().SingleAsync(r => r.ResultId == resultId);
            Assert.Equal("Submitted", persisted.Status);
            Assert.Equal(2, persisted.ExitCount);

            // Không còn active session sau khi cưỡng chế nộp
            var afterActiveRes = Assert.IsType<OkObjectResult>(await resultsCtrl.GetActiveSession());
            Assert.False(ToJson(afterActiveRes.Value).GetProperty("hasActiveSession").GetBoolean());
        }

        [Fact]
        public async Task ForceDeleteArchivedExam_BlocksWhileInProgressOrNotArchived_AndCascadesCleanlyWhenNoActiveAttempts()
        {
            await using var conn = TestSqliteSchemaHelper.CreateFullConnection();
            await using var db = CreateContext(conn);

            var admin = await SeedUserAsync(db, "admin_force_del", "Admin");
            var student = await SeedUserAsync(db, "student_force_del", "User");

            var exam = await SeedExamWith10QuestionsAsync(db, "Đề Test Xóa Cứng Sau Lưu Trữ", "C#", "Trung cấp", "Published", timeLimit: 25);
            exam.AccessMode = "Assigned";
            exam.ApprovedBy = admin.UserId;
            exam.ApprovedAt = DateTime.Now;
            await db.SaveChangesAsync();

            var adminExamsCtrl = CreateExamsController(db, admin.UserId, admin.Username!, "Admin");
            var studentResultsCtrl = CreateExamResultsController(db, student.UserId, student.Username!);
            var assignmentsCtrl = new ExamAssignmentsController(db, new ExamAssignmentSyncService(db))
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                        {
                            new Claim(ClaimTypes.NameIdentifier, admin.UserId.ToString()),
                            new Claim(ClaimTypes.Name, admin.Username!),
                            new Claim(ClaimTypes.Role, "Admin")
                        }, "TestAuth"))
                    }
                }
            };

            // Tạo đợt giao đề (tạo Assignment, Target, Recipient, RecipientHistory, Notification cá nhân)
            var assignRes = Assert.IsType<CreatedAtActionResult>(await assignmentsCtrl.CreateAssignment(exam.ExamId, new UpsertExamAssignmentRequest
            {
                Title = "Đợt test giao đề",
                UserIds = new List<int> { student.UserId }
            }));
            int assignmentId = ToJson(assignRes.Value).GetProperty("assignmentId").GetInt32();

            // Học viên bắt đầu làm bài (In_Progress)
            var startRes = Assert.IsType<OkObjectResult>(await studentResultsCtrl.StartExam(new StartExamRequest { ExamId = exam.ExamId }));
            var startJson = ToJson(startRes.Value);
            int resultId = startJson.GetProperty("resultId").GetInt32();
            int firstQId = startJson.GetProperty("questions")[0].GetProperty("questionId").GetInt32();

            // 1. GetAdminExams trả về đúng inProgressAttemptCount = 1 và totalAssignmentCount = 1
            var listBeforeRes = Assert.IsType<OkObjectResult>(await adminExamsCtrl.GetAdminExams(scope: "active", search: "Xóa Cứng Sau Lưu Trữ"));
            var firstItemBefore = ToJson(listBeforeRes.Value).GetProperty("items")[0];
            Assert.Equal(1, firstItemBefore.GetProperty("attemptCount").GetInt32());
            Assert.Equal(1, firstItemBefore.GetProperty("inProgressAttemptCount").GetInt32());
            Assert.Equal(1, firstItemBefore.GetProperty("totalAssignmentCount").GetInt32());

            // 2. Archive khi đang có người làm bài -> thành công và báo inProgressAttemptCount = 1
            var archiveRes = Assert.IsType<OkObjectResult>(await adminExamsCtrl.ArchiveExam(exam.ExamId));
            Assert.Equal(1, ToJson(archiveRes.Value).GetProperty("inProgressAttemptCount").GetInt32());

            // 3. Đang có In_Progress -> kể cả force=true ở trạng thái Archived vẫn bị chặn (409 EXAM_HAS_IN_PROGRESS_ATTEMPTS)
            var blockedInProgress = Assert.IsType<ConflictObjectResult>(await adminExamsCtrl.DeleteExam(exam.ExamId, force: true));
            Assert.Equal("EXAM_HAS_IN_PROGRESS_ATTEMPTS", ToJson(blockedInProgress.Value).GetProperty("code").GetString());
            Assert.NotNull(await db.Exams.AsNoTracking().FirstOrDefaultAsync(e => e.ExamId == exam.ExamId));

            // 4. Học viên nộp bài (chọn sai 1 câu để tạo WrongQuestionProgress) -> không còn ai In_Progress
            var submitRes = Assert.IsType<OkObjectResult>(await studentResultsCtrl.SubmitExam(resultId, new SubmitExamRequest
            {
                Answers = new List<AnswerItem>
                {
                    new() { QuestionId = firstQId, SelectedOption = "B" }
                }
            }));
            Assert.Equal("Submitted", ToJson(submitRes.Value).GetProperty("status").GetString());

            // 5. Khôi phục tạm về Draft (không phải Archived) -> force=true vẫn bị chặn (EXAM_MUST_BE_ARCHIVED_BEFORE_DELETE)
            Assert.IsType<OkObjectResult>(await adminExamsCtrl.RestoreExam(exam.ExamId));
            var blockedNotArchived = Assert.IsType<ConflictObjectResult>(await adminExamsCtrl.DeleteExam(exam.ExamId, force: true));
            Assert.Equal("EXAM_MUST_BE_ARCHIVED_BEFORE_DELETE", ToJson(blockedNotArchived.Value).GetProperty("code").GetString());

            // 6. Chuyển lại vào Kho lưu trữ -> inProgressAttemptCount = 0
            var archiveAgainRes = Assert.IsType<OkObjectResult>(await adminExamsCtrl.ArchiveExam(exam.ExamId));
            Assert.Equal(0, ToJson(archiveAgainRes.Value).GetProperty("inProgressAttemptCount").GetInt32());

            // 7. Ở Archived nhưng force=false -> vẫn chặn 409 để giữ nguyên hành vi an toàn mặc định
            var blockedNoForce = Assert.IsType<ConflictObjectResult>(await adminExamsCtrl.DeleteExam(exam.ExamId, force: false));
            Assert.Equal("EXAM_HAS_ASSIGNMENTS", ToJson(blockedNoForce.Value).GetProperty("code").GetString());

            int questionBankCountBefore = await db.QuestionBank.CountAsync();
            int wrongProgressCountBefore = await db.WrongQuestionProgress.CountAsync();
            Assert.Equal(10, wrongProgressCountBefore);

            // 8. Ở Archived, In_Progress == 0, force=true -> Xóa cứng sạch dây chuyền & dọn WrongQuestionProgress mồ côi, giữ nguyên QuestionBank
            var forceDeleteOk = Assert.IsType<OkObjectResult>(await adminExamsCtrl.DeleteExam(exam.ExamId, force: true));
            var forceDeleteJson = ToJson(forceDeleteOk.Value);
            Assert.Equal(1, forceDeleteJson.GetProperty("deletedAttempts").GetInt32());
            Assert.Equal(1, forceDeleteJson.GetProperty("deletedAssignments").GetInt32());
            Assert.Equal(10, forceDeleteJson.GetProperty("deletedWrongQuestionProgress").GetInt32());

            Assert.Null(await db.Exams.AsNoTracking().FirstOrDefaultAsync(e => e.ExamId == exam.ExamId));
            Assert.Empty(await db.ExamQuestions.AsNoTracking().Where(eq => eq.ExamId == exam.ExamId).ToListAsync());
            Assert.Empty(await db.ExamResults.AsNoTracking().Where(r => r.ExamId == exam.ExamId).ToListAsync());
            Assert.Empty(await db.UserAnswers.AsNoTracking().Where(ua => ua.ResultId == resultId).ToListAsync());
            Assert.Empty(await db.ExamSnapshotQuestions.AsNoTracking().Where(s => s.ExamId == exam.ExamId || s.ResultId == resultId).ToListAsync());
            Assert.Empty(await db.ExamResultAssignmentLinks.AsNoTracking().Where(l => l.ResultId == resultId || l.AssignmentId == assignmentId).ToListAsync());
            Assert.Empty(await db.ExamAssignments.AsNoTracking().Where(a => a.ExamId == exam.ExamId).ToListAsync());
            Assert.Empty(await db.ExamAssignmentTargets.AsNoTracking().Where(t => t.AssignmentId == assignmentId).ToListAsync());
            Assert.Empty(await db.ExamAssignmentRecipients.AsNoTracking().Where(r => r.AssignmentId == assignmentId).ToListAsync());
            Assert.Empty(await db.ExamAssignmentRecipientHistory.AsNoTracking().ToListAsync());
            Assert.Empty(await db.Notifications.AsNoTracking().Where(n => n.TargetId == exam.ExamId || n.AssignmentId == assignmentId).ToListAsync());
            Assert.Empty(await db.WrongQuestionProgress.AsNoTracking().ToListAsync());

            // QuestionBank vẫn được bảo toàn
            Assert.Equal(questionBankCountBefore, await db.QuestionBank.CountAsync());
        }

        [Fact]
        public async Task ForceDeleteArchivedExam_ReconcilesWrongQuestionProgressAcrossSurvivingExams()
        {
            await using var conn = TestSqliteSchemaHelper.CreateFullConnection();
            await using var db = CreateContext(conn);

            var admin = await SeedUserAsync(db, "admin_reconcile", "Admin");
            var student = await SeedUserAsync(db, "student_reconcile", "User");

            // Tạo 12 câu hỏi: Q1..Q10 vào Exam B (giữ lại), Q1 + Q2..Q9 + Q11 vào Exam A (sẽ xóa)
            var questions = new List<QuestionBank>();
            for (int i = 1; i <= 11; i++)
            {
                var q = new QuestionBank
                {
                    Category = "C#",
                    Level = "Trung cấp",
                    Content = $"Câu hỏi reconcile {i}",
                    OptionA = "Đúng",
                    OptionB = "Sai",
                    CorrectOption = "A",
                    ScorePerQuestion = 1.0,
                    IsActive = true,
                    CreatedAt = DateTime.Now
                };
                db.QuestionBank.Add(q);
                questions.Add(q);
            }
            await db.SaveChangesAsync();

            var examB = new Exam
            {
                Title = "Đề B Giữ Lại",
                Category = "C#",
                Level = "Trung cấp",
                TimeLimit = 20,
                TotalScore = 10,
                Status = "Published",
                AccessMode = "Public",
                CreatedBy = admin.Username,
                CreatedAt = DateTime.Now,
                ApprovedBy = admin.UserId,
                ApprovedAt = DateTime.Now
            };
            var examA = new Exam
            {
                Title = "Đề A Sẽ Xóa",
                Category = "C#",
                Level = "Trung cấp",
                TimeLimit = 20,
                TotalScore = 10,
                Status = "Published",
                AccessMode = "Public",
                CreatedBy = admin.Username,
                CreatedAt = DateTime.Now,
                ApprovedBy = admin.UserId,
                ApprovedAt = DateTime.Now
            };
            db.Exams.AddRange(examB, examA);
            await db.SaveChangesAsync();

            // Exam B dùng Q1..Q10; Exam A dùng Q1..Q9 và Q11 (chỉ Exam A có Q11)
            for (int i = 0; i < 10; i++)
            {
                db.ExamQuestions.Add(new ExamQuestion { ExamId = examB.ExamId, QuestionId = questions[i].QuestionId, OrderIndex = i + 1 });
            }
            for (int i = 0; i < 9; i++)
            {
                db.ExamQuestions.Add(new ExamQuestion { ExamId = examA.ExamId, QuestionId = questions[i].QuestionId, OrderIndex = i + 1 });
            }
            db.ExamQuestions.Add(new ExamQuestion { ExamId = examA.ExamId, QuestionId = questions[10].QuestionId, OrderIndex = 10 });
            await db.SaveChangesAsync();

            var adminExamsCtrl = CreateExamsController(db, admin.UserId, admin.Username!, "Admin");
            var studentResultsCtrl = CreateExamResultsController(db, student.UserId, student.Username!);

            int sharedWrongQId = questions[0].QuestionId;     // Q1: sai ở cả B và A
            int onlyExamAWrongQId = questions[10].QuestionId; // Q11: chỉ sai ở A

            // 1. Học viên làm Exam B trước: chỉ làm sai Q1, còn Q2..Q10 làm đúng hết
            var startB = Assert.IsType<OkObjectResult>(await studentResultsCtrl.StartExam(new StartExamRequest { ExamId = examB.ExamId }));
            int resultIdB = ToJson(startB.Value).GetProperty("resultId").GetInt32();
            var answersB = questions.Take(10).Select(q => new AnswerItem
            {
                QuestionId = q.QuestionId,
                SelectedOption = q.QuestionId == sharedWrongQId ? "B" : "A"
            }).ToList();
            Assert.IsType<OkObjectResult>(await studentResultsCtrl.SubmitExam(resultIdB, new SubmitExamRequest { Answers = answersB }));

            // 2. Học viên làm Exam A sau: làm sai Q1 và Q11, các câu còn lại đúng
            var startA = Assert.IsType<OkObjectResult>(await studentResultsCtrl.StartExam(new StartExamRequest { ExamId = examA.ExamId }));
            int resultIdA = ToJson(startA.Value).GetProperty("resultId").GetInt32();
            var examAQuestionIds = questions.Take(9).Select(q => q.QuestionId).Append(onlyExamAWrongQId);
            var answersA = examAQuestionIds.Select(qId => new AnswerItem
            {
                QuestionId = qId,
                SelectedOption = (qId == sharedWrongQId || qId == onlyExamAWrongQId) ? "B" : "A"
            }).ToList();
            Assert.IsType<OkObjectResult>(await studentResultsCtrl.SubmitExam(resultIdA, new SubmitExamRequest { Answers = answersA }));

            // Trước khi xóa Exam A: cả Q1 và Q11 đều trỏ LastMissedResultId = resultIdA
            var progressQ1Before = await db.WrongQuestionProgress.AsNoTracking().SingleAsync(p => p.UserId == student.UserId && p.QuestionId == sharedWrongQId);
            var progressQ11Before = await db.WrongQuestionProgress.AsNoTracking().SingleAsync(p => p.UserId == student.UserId && p.QuestionId == onlyExamAWrongQId);
            Assert.Equal(resultIdA, progressQ1Before.LastMissedResultId);
            Assert.Equal(resultIdA, progressQ11Before.LastMissedResultId);

            // 3. Lưu trữ rồi xóa cứng Exam A
            Assert.IsType<OkObjectResult>(await adminExamsCtrl.ArchiveExam(examA.ExamId));
            var delRes = Assert.IsType<OkObjectResult>(await adminExamsCtrl.DeleteExam(examA.ExamId, force: true));
            Assert.Equal(1, ToJson(delRes.Value).GetProperty("deletedWrongQuestionProgress").GetInt32());

            // Q11 (chỉ sai ở Exam A) đã bị xóa khỏi WrongQuestionProgress
            Assert.Null(await db.WrongQuestionProgress.AsNoTracking().FirstOrDefaultAsync(p => p.UserId == student.UserId && p.QuestionId == onlyExamAWrongQId));

            // Q1 (vẫn sai ở Exam B) được giữ lại và LastMissedResultId trỏ lại về resultIdB
            var progressQ1After = await db.WrongQuestionProgress.AsNoTracking().SingleAsync(p => p.UserId == student.UserId && p.QuestionId == sharedWrongQId);
            Assert.Equal(resultIdB, progressQ1After.LastMissedResultId);
        }
    }
}
