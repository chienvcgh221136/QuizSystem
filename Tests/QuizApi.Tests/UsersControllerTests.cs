using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using QuizApi.Controllers;
using QuizApi.Models;
using Xunit;

namespace QuizApi.Tests
{
    public class UsersControllerTests
    {
        private static SqliteConnection CreateForeignKeyEnforcedConnection()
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

        [Fact]
        public async Task DeleteUser_RemovesDependentRecordsAndClearsApprovedBy_PreservingOtherUsersData()
        {
            await using var connection = CreateForeignKeyEnforcedConnection();
            await using var db = CreateContext(connection);

            var now = DateTime.UtcNow;

            var targetUser = new User
            {
                Username = "delete_me",
                PasswordHash = "hash",
                FullName = "Delete Target",
                Role = "Admin",
                IsActive = true,
                CreatedAt = now
            };
            var otherUser = new User
            {
                Username = "keep_me",
                PasswordHash = "hash",
                FullName = "Keep User",
                Role = "User",
                IsActive = true,
                CreatedAt = now
            };
            db.Users.AddRange(targetUser, otherUser);
            await db.SaveChangesAsync();

            var question = new QuestionBank
            {
                Category = "General",
                Level = "Sơ cấp",
                Content = "Sample question?",
                OptionA = "A",
                OptionB = "B",
                CorrectOption = "A",
                IsActive = true,
                CreatedAt = now
            };
            db.QuestionBank.Add(question);
            await db.SaveChangesAsync();

            var exam = new Exam
            {
                Title = "Approved Exam",
                TimeLimit = 15,
                TotalScore = 10,
                Status = "Published",
                CreatedBy = targetUser.Username!,
                CreatedAt = now,
                ApprovedBy = targetUser.UserId,
                ApprovedAt = now
            };
            db.Exams.Add(exam);
            await db.SaveChangesAsync();

            var targetResult = new ExamResult
            {
                ExamId = exam.ExamId,
                UserId = targetUser.UserId,
                StartTime = now.AddMinutes(-10),
                SubmitTime = now,
                Score = 0,
                Status = "Submitted",
                SnapshotVersion = 1
            };
            var otherResult = new ExamResult
            {
                ExamId = exam.ExamId,
                UserId = otherUser.UserId,
                StartTime = now.AddMinutes(-10),
                SubmitTime = now,
                Score = 10,
                Status = "Submitted",
                SnapshotVersion = 1
            };
            db.ExamResults.AddRange(targetResult, otherResult);
            await db.SaveChangesAsync();

            db.UserAnswers.AddRange(
                new UserAnswer
                {
                    ResultId = targetResult.ResultId,
                    QuestionId = question.QuestionId,
                    SelectedOption = "B",
                    IsCorrect = false,
                    AnsweredAt = now
                },
                new UserAnswer
                {
                    ResultId = otherResult.ResultId,
                    QuestionId = question.QuestionId,
                    SelectedOption = "A",
                    IsCorrect = true,
                    AnsweredAt = now
                });

            db.ExamSnapshotQuestions.AddRange(
                new ExamSnapshotQuestion
                {
                    ResultId = targetResult.ResultId,
                    ExamId = exam.ExamId,
                    QuestionId = question.QuestionId,
                    QuestionContent = question.Content!,
                    OptionA = question.OptionA!,
                    OptionB = question.OptionB!,
                    CorrectOption = question.CorrectOption!,
                    QuestionOrder = 1,
                    SnapshotVersion = 1,
                    CreatedAt = now
                },
                new ExamSnapshotQuestion
                {
                    ResultId = otherResult.ResultId,
                    ExamId = exam.ExamId,
                    QuestionId = question.QuestionId,
                    QuestionContent = question.Content!,
                    OptionA = question.OptionA!,
                    OptionB = question.OptionB!,
                    CorrectOption = question.CorrectOption!,
                    QuestionOrder = 1,
                    SnapshotVersion = 1,
                    CreatedAt = now
                });

            db.WrongQuestionProgress.AddRange(
                new WrongQuestionProgress
                {
                    UserId = targetUser.UserId,
                    QuestionId = question.QuestionId,
                    IsMastered = false,
                    IsDismissed = false,
                    LastMissedResultId = targetResult.ResultId,
                    LastMissedAt = now,
                    AttemptCount = 1
                },
                new WrongQuestionProgress
                {
                    UserId = otherUser.UserId,
                    QuestionId = question.QuestionId,
                    IsMastered = false,
                    IsDismissed = false,
                    LastMissedResultId = otherResult.ResultId,
                    LastMissedAt = now,
                    AttemptCount = 1
                });

            db.Notifications.AddRange(
                new Notification { Title = "User Noti", Message = "For target", UserId = targetUser.UserId, CreatedAt = now },
                new Notification { Title = "Global Noti", Message = "For everyone", UserId = null, CreatedAt = now },
                new Notification { Title = "Other Noti", Message = "For other", UserId = otherUser.UserId, CreatedAt = now });

            db.ChatMessages.AddRange(
                new ChatMessage { Username = targetUser.Username!, UserMessage = "hi", AiResponse = "hello", SentAt = now },
                new ChatMessage { Username = otherUser.Username!, UserMessage = "yo", AiResponse = "hey", SentAt = now });

            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            var controller = new UsersController(db);
            var response = await controller.DeleteUser(targetUser.UserId);

            Assert.IsType<NoContentResult>(response);

            db.ChangeTracker.Clear();
            Assert.Null(await db.Users.FindAsync(targetUser.UserId));
            Assert.NotNull(await db.Users.FindAsync(otherUser.UserId));

            Assert.Empty(await db.WrongQuestionProgress.Where(p => p.UserId == targetUser.UserId).ToListAsync());
            Assert.Single(await db.WrongQuestionProgress.Where(p => p.UserId == otherUser.UserId).ToListAsync());

            Assert.Empty(await db.ExamResults.Where(r => r.UserId == targetUser.UserId).ToListAsync());
            Assert.Single(await db.ExamResults.Where(r => r.UserId == otherUser.UserId).ToListAsync());

            Assert.Empty(await db.UserAnswers.Where(a => a.ResultId == targetResult.ResultId).ToListAsync());
            Assert.Single(await db.UserAnswers.Where(a => a.ResultId == otherResult.ResultId).ToListAsync());

            Assert.Empty(await db.ExamSnapshotQuestions.Where(s => s.ResultId == targetResult.ResultId).ToListAsync());
            Assert.Single(await db.ExamSnapshotQuestions.Where(s => s.ResultId == otherResult.ResultId).ToListAsync());

            var updatedExam = await db.Exams.FindAsync(exam.ExamId);
            Assert.NotNull(updatedExam);
            Assert.Null(updatedExam!.ApprovedBy);

            Assert.Empty(await db.Notifications.Where(n => n.UserId == targetUser.UserId).ToListAsync());
            Assert.Equal(2, await db.Notifications.CountAsync());

            Assert.Empty(await db.ChatMessages.Where(m => m.Username == targetUser.Username).ToListAsync());
            Assert.Single(await db.ChatMessages.Where(m => m.Username == otherUser.Username).ToListAsync());
        }

        [Fact]
        public async Task DeleteUser_ReturnsNotFound_WhenUserDoesNotExist()
        {
            await using var connection = CreateForeignKeyEnforcedConnection();
            await using var db = CreateContext(connection);

            var controller = new UsersController(db);
            var response = await controller.DeleteUser(99999);

            Assert.IsType<NotFoundResult>(response);
        }

        [Fact]
        public async Task GetAdminCreatedExams_ReturnsManualAndAiLinkedExamsForAdmin()
        {
            await using var connection = CreateForeignKeyEnforcedConnection();
            await using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = @"
                    CREATE TABLE IF NOT EXISTS ExamQuestions (
                        ExamId INTEGER NOT NULL,
                        QuestionId INTEGER NOT NULL,
                        OrderIndex INTEGER NOT NULL DEFAULT 0,
                        PRIMARY KEY (ExamId, QuestionId)
                    );";
                await cmd.ExecuteNonQueryAsync();
            }
            await using var db = CreateContext(connection);

            var now = DateTime.UtcNow;
            var admin1 = new User
            {
                Username = "admin_one",
                PasswordHash = "hash",
                FullName = "Admin One",
                Role = "Admin",
                IsActive = true,
                CreatedAt = now
            };
            var admin2 = new User
            {
                Username = "admin_two",
                PasswordHash = "hash",
                FullName = "Admin Two",
                Role = "Admin",
                IsActive = true,
                CreatedAt = now
            };
            db.Users.AddRange(admin1, admin2);
            await db.SaveChangesAsync();

            var manualExam = new Exam
            {
                Title = "Đề thủ công Admin 1",
                Category = "C#",
                Level = "Trung cấp",
                TimeLimit = 30,
                TotalScore = 10,
                Status = "Published",
                AccessMode = "Public",
                CreatedBy = admin1.Username,
                CreatedAt = now.AddMinutes(-30),
                ApprovedBy = admin1.UserId,
                ApprovedAt = now.AddMinutes(-25)
            };
            var aiLinkedExam = new Exam
            {
                Title = "Đề AI nháp Admin 1",
                Category = "SQL",
                Level = "Sơ cấp",
                TimeLimit = 20,
                TotalScore = 10,
                Status = "Draft",
                AccessMode = "Assigned",
                CreatedBy = "AI",
                CreatedAt = now.AddMinutes(-10)
            };
            var otherAdminExam = new Exam
            {
                Title = "Đề của Admin 2",
                Category = "Java",
                Level = "Cao cấp",
                TimeLimit = 45,
                TotalScore = 10,
                Status = "Published",
                AccessMode = "Public",
                CreatedBy = admin2.Username,
                CreatedAt = now.AddMinutes(-5),
                ApprovedBy = admin2.UserId,
                ApprovedAt = now
            };
            db.Exams.AddRange(manualExam, aiLinkedExam, otherAdminExam);
            await db.SaveChangesAsync();

            db.ChatMessages.Add(new ChatMessage
            {
                Username = admin1.Username!,
                UserMessage = "Tạo đề SQL",
                AiResponse = "Đã tạo bản thảo",
                SentAt = now.AddMinutes(-10),
                Metadata = System.Text.Json.JsonSerializer.Serialize(new
                {
                    schemaVersion = 2,
                    draftId = "draft-admin1",
                    revision = 1,
                    linkedExamId = aiLinkedExam.ExamId,
                    intent = "create_exam",
                    title = aiLinkedExam.Title,
                    questions = Array.Empty<object>()
                })
            });
            await db.SaveChangesAsync();

            var controller = new UsersController(db);
            var actionRes = await controller.GetAdminCreatedExams(admin1.UserId);
            var ok = Assert.IsType<OkObjectResult>(actionRes.Result);

            using var doc = System.Text.Json.JsonDocument.Parse(
                System.Text.Json.JsonSerializer.Serialize(
                    ok.Value,
                    new System.Text.Json.JsonSerializerOptions
                    {
                        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase
                    }));
            var items = doc.RootElement.EnumerateArray().ToList();
            Assert.Equal(2, items.Count);
            Assert.Contains(items, i => i.GetProperty("examId").GetInt32() == aiLinkedExam.ExamId && i.GetProperty("createdByAI").GetBoolean());
            Assert.Contains(items, i => i.GetProperty("examId").GetInt32() == manualExam.ExamId && !i.GetProperty("createdByAI").GetBoolean());
            Assert.DoesNotContain(items, i => i.GetProperty("examId").GetInt32() == otherAdminExam.ExamId);
        }
    }
}
