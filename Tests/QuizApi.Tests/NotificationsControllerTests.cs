using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using QuizApi.Controllers;
using QuizApi.Models;
using QuizApi.Services;
using Xunit;

namespace QuizApi.Tests
{
    public class NotificationsControllerTests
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

        private static NotificationsController CreateNotificationsController(QuizDbContext db, int userId, string username, string role = "User")
        {
            var controller = new NotificationsController(db);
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

        private static ExamsController CreateExamsController(QuizDbContext db, int adminId, string username)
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
                        new Claim(ClaimTypes.NameIdentifier, adminId.ToString()),
                        new Claim(ClaimTypes.Name, username),
                        new Claim(ClaimTypes.Role, "Admin")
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

        private static async Task SeedQuestionsAsync(QuizDbContext db, string category, string level, int count)
        {
            for (int i = 1; i <= count; i++)
            {
                db.QuestionBank.Add(new QuestionBank
                {
                    Category = category,
                    Level = level,
                    Content = $"Câu hỏi {category} #{i}?",
                    OptionA = "Đáp án A",
                    OptionB = "Đáp án B",
                    OptionC = "Đáp án C",
                    OptionD = "Đáp án D",
                    CorrectOption = "A",
                    IsActive = true,
                    CreatedAt = DateTime.UtcNow
                });
            }
            await db.SaveChangesAsync();
        }

        [Fact]
        public async Task GetNotifications_ReturnsExamNotification_OnlyWhenApprovedAndPublished()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            var admin = await SeedUserAsync(db, "admin1", "Admin");
            var student = await SeedUserAsync(db, "student1", "User");
            await SeedQuestionsAsync(db, "C#", "Trung cấp", 10);

            var examsCtrl = CreateExamsController(db, admin.UserId, admin.Username!);
            var notiCtrl = CreateNotificationsController(db, student.UserId, student.Username!);

            // 1. Admin creates exam (Draft) -> user sees NO notifications
            await examsCtrl.CreateExam(new CreateExamRequest
            {
                Title = "Đề Chờ Duyệt",
                Category = "C#",
                Level = "Trung cấp",
                TimeLimit = 20,
                QuestionCount = 10
            });
            var exam = await db.Exams.SingleAsync();

            var beforeApproveRes = Assert.IsType<OkObjectResult>(await notiCtrl.GetNotifications());
            var beforeApproveList = Assert.IsType<List<Notification>>(beforeApproveRes.Value);
            Assert.Empty(beforeApproveList);

            // 2. Even if stray/unapproved exam notifications exist in DB, user does NOT see them
            var unapprovedPublishedExam = new Exam
            {
                Title = "Đề Chưa Duyệt Legacy",
                Category = "C#",
                Level = "Sơ cấp",
                TimeLimit = 20,
                TotalScore = 10,
                Status = "Published",
                CreatedBy = "admin",
                CreatedAt = DateTime.UtcNow,
                ApprovedBy = null,
                ApprovedAt = null
            };
            var archivedExam = new Exam
            {
                Title = "Đề Đã Lưu Trữ",
                Category = "C#",
                Level = "Sơ cấp",
                TimeLimit = 20,
                TotalScore = 10,
                Status = "Archived",
                CreatedBy = "admin",
                CreatedAt = DateTime.UtcNow,
                ApprovedBy = admin.UserId,
                ApprovedAt = DateTime.UtcNow
            };
            db.Exams.AddRange(unapprovedPublishedExam, archivedExam);
            await db.SaveChangesAsync();

            db.Notifications.AddRange(
                new Notification { Title = "Draft Noti", Message = "M1", Type = "Exam", TargetId = exam.ExamId, CreatedAt = DateTime.UtcNow },
                new Notification { Title = "Legacy Unapproved Noti", Message = "M2", Type = "Exam", TargetId = unapprovedPublishedExam.ExamId, CreatedAt = DateTime.UtcNow },
                new Notification { Title = "Archived Noti", Message = "M3", Type = "Exam", TargetId = archivedExam.ExamId, CreatedAt = DateTime.UtcNow },
                new Notification { Title = "Orphan Noti", Message = "M4", Type = "Exam", TargetId = 99999, CreatedAt = DateTime.UtcNow }
            );
            await db.SaveChangesAsync();

            var filteredRes = Assert.IsType<OkObjectResult>(await notiCtrl.GetNotifications());
            var filteredList = Assert.IsType<List<Notification>>(filteredRes.Value);
            Assert.Empty(filteredList);

            // 3. Admin approves exam -> user receives exactly 1 notification for that exam
            Assert.IsType<OkObjectResult>(await examsCtrl.ApproveExam(exam.ExamId));

            var afterApproveRes = Assert.IsType<OkObjectResult>(await notiCtrl.GetNotifications());
            var afterApproveList = Assert.IsType<List<Notification>>(afterApproveRes.Value);
            var noti = Assert.Single(afterApproveList);
            Assert.Equal(exam.ExamId, noti.TargetId);
            Assert.Equal("Exam", noti.Type);
        }

        [Fact]
        public async Task DemoteOrArchiveExam_RemovesExamNotification_AndReapproveCreatesFreshOne()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            var admin = await SeedUserAsync(db, "admin1", "Admin");
            var student = await SeedUserAsync(db, "student1", "User");
            await SeedQuestionsAsync(db, "C#", "Trung cấp", 10);

            var examsCtrl = CreateExamsController(db, admin.UserId, admin.Username!);
            var notiCtrl = CreateNotificationsController(db, student.UserId, student.Username!);

            await examsCtrl.CreateExam(new CreateExamRequest
            {
                Title = "Đề Lifecycle Notification",
                Category = "C#",
                Level = "Trung cấp",
                TimeLimit = 20,
                QuestionCount = 10
            });
            var exam = await db.Exams.SingleAsync();

            // Approve -> visible to user
            Assert.IsType<OkObjectResult>(await examsCtrl.ApproveExam(exam.ExamId));
            var list1 = Assert.IsType<List<Notification>>(Assert.IsType<OkObjectResult>(await notiCtrl.GetNotifications()).Value);
            Assert.Single(list1);

            // Demote Published -> Draft -> notification removed & hidden
            Assert.IsType<OkObjectResult>(await examsCtrl.UpdateExam(exam.ExamId, new Exam
            {
                ExamId = exam.ExamId,
                Title = exam.Title,
                Category = exam.Category,
                Level = exam.Level,
                TimeLimit = 25,
                TotalScore = 10,
                Status = "Draft"
            }));
            var listAfterDemote = Assert.IsType<List<Notification>>(Assert.IsType<OkObjectResult>(await notiCtrl.GetNotifications()).Value);
            Assert.Empty(listAfterDemote);
            Assert.Empty(await db.Notifications.Where(n => n.TargetId == exam.ExamId).ToListAsync());

            // Re-approve -> single fresh notification
            Assert.IsType<OkObjectResult>(await examsCtrl.ApproveExam(exam.ExamId));
            var listAfterReapprove = Assert.IsType<List<Notification>>(Assert.IsType<OkObjectResult>(await notiCtrl.GetNotifications()).Value);
            Assert.Single(listAfterReapprove);

            // Archive -> notification removed & hidden
            Assert.IsType<OkObjectResult>(await examsCtrl.ArchiveExam(exam.ExamId));
            var listAfterArchive = Assert.IsType<List<Notification>>(Assert.IsType<OkObjectResult>(await notiCtrl.GetNotifications()).Value);
            Assert.Empty(listAfterArchive);
            Assert.Empty(await db.Notifications.Where(n => n.TargetId == exam.ExamId).ToListAsync());
        }

        [Fact]
        public async Task MarkAllRead_OnlyMarksVisibleNotifications()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            var admin = await SeedUserAsync(db, "admin1", "Admin");
            var student = await SeedUserAsync(db, "student1", "User");

            var draftExam = new Exam
            {
                Title = "Đề Nháp",
                Category = "C#",
                Level = "Sơ cấp",
                TimeLimit = 15,
                TotalScore = 10,
                Status = "Draft",
                CreatedBy = "admin",
                CreatedAt = DateTime.UtcNow
            };
            var publishedExam = new Exam
            {
                Title = "Đề Đã Duyệt",
                Category = "C#",
                Level = "Sơ cấp",
                TimeLimit = 15,
                TotalScore = 10,
                Status = "Published",
                CreatedBy = "admin",
                CreatedAt = DateTime.UtcNow,
                ApprovedBy = admin.UserId,
                ApprovedAt = DateTime.UtcNow
            };
            db.Exams.AddRange(draftExam, publishedExam);
            await db.SaveChangesAsync();

            var hiddenNoti = new Notification
            {
                Title = "Draft Noti",
                Message = "Hidden",
                Type = "Exam",
                TargetId = draftExam.ExamId,
                IsRead = false,
                CreatedAt = DateTime.UtcNow
            };
            var visibleNoti = new Notification
            {
                Title = "Published Noti",
                Message = "Visible",
                Type = "Exam",
                TargetId = publishedExam.ExamId,
                IsRead = false,
                CreatedAt = DateTime.UtcNow
            };
            db.Notifications.AddRange(hiddenNoti, visibleNoti);
            await db.SaveChangesAsync();

            var notiCtrl = CreateNotificationsController(db, student.UserId, student.Username!);
            Assert.IsType<OkObjectResult>(await notiCtrl.MarkAllRead());

            var reloadedHidden = await db.Notifications.AsNoTracking().SingleAsync(n => n.NotificationId == hiddenNoti.NotificationId);
            var reloadedVisible = await db.Notifications.AsNoTracking().SingleAsync(n => n.NotificationId == visibleNoti.NotificationId);
            Assert.False(reloadedHidden.IsRead);
            Assert.True(reloadedVisible.IsRead);
        }
    }
}
