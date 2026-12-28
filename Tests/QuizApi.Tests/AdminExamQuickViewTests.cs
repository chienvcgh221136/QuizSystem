using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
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
    public class AdminExamQuickViewTests
    {
        private static SqliteConnection CreateConnectionWithoutUniqueAttempt()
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
                    FOREIGN KEY (ExamId) REFERENCES Exams(ExamId) ON DELETE NO ACTION,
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

        private static ExamsController CreateController(QuizDbContext db, int adminUserId = 1)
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
                        new Claim(ClaimTypes.NameIdentifier, adminUserId.ToString()),
                        new Claim(ClaimTypes.Name, "admin"),
                        new Claim(ClaimTypes.Role, "Admin")
                    }, "TestAuth"))
                }
            };

            return controller;
        }

        private static JsonElement SerializeOkResult(IActionResult actionResult)
        {
            var ok = Assert.IsType<OkObjectResult>(actionResult);
            var json = JsonSerializer.Serialize(ok.Value, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase
            });
            return JsonDocument.Parse(json).RootElement;
        }

        [Fact]
        public async Task GetAdminExamOverview_DistinguishesAttemptsAndParticipants_ExcludesUnscoredAndInProgressFromAverages_AndClampsDuration()
        {
            var fixedNow = new DateTime(2026, 12, 20, 14, 30, 0);
            using var timeScope = AppTimeHelper.OverrideNow(fixedNow);
            await using var conn = CreateConnectionWithoutUniqueAttempt();
            await using var db = CreateContext(conn);

            var admin = new User
            {
                Username = "admin",
                PasswordHash = "hash",
                FullName = "Quản trị viên",
                Email = "admin@example.com",
                Role = "Admin",
                IsActive = true,
                CreatedAt = fixedNow.AddDays(-10)
            };
            var studentA = new User
            {
                Username = "nguyena",
                PasswordHash = "hash",
                FullName = "Nguyễn A",
                Email = "nguyena@example.com",
                Role = "User",
                IsActive = true,
                CreatedAt = fixedNow.AddDays(-5)
            };
            var studentB = new User
            {
                Username = "tranb",
                PasswordHash = "hash",
                FullName = "Trần B",
                Email = "tranb@example.com",
                Role = "User",
                IsActive = true,
                CreatedAt = fixedNow.AddDays(-4)
            };
            var studentC = new User
            {
                Username = "lec",
                PasswordHash = "hash",
                FullName = "Lê C",
                Email = "lec@example.com",
                Role = "User",
                IsActive = true,
                CreatedAt = fixedNow.AddDays(-3)
            };
            db.Users.AddRange(admin, studentA, studentB, studentC);
            await db.SaveChangesAsync();

            var exam = new Exam
            {
                Title = "Đề kiểm tra Giải tích",
                Description = "Mô tả ngắn",
                Category = "Toán",
                Level = "Trung bình",
                TimeLimit = 30,
                TotalScore = 10,
                Status = "Published",
                AccessMode = "Public",
                CreatedBy = "admin",
                CreatedAt = fixedNow.AddDays(-2),
                ApprovedBy = admin.UserId,
                ApprovedAt = fixedNow.AddDays(-1)
            };
            db.Exams.Add(exam);
            await db.SaveChangesAsync();

            db.ExamResults.AddRange(
                // Student A: 3 attempts (Submitted 8.0, Expired 6.0, In_Progress)
                new ExamResult
                {
                    ExamId = exam.ExamId,
                    UserId = studentA.UserId,
                    StartTime = new DateTime(2026, 12, 20, 10, 0, 0),
                    SubmitTime = new DateTime(2026, 12, 20, 10, 15, 30),
                    Score = 8.0,
                    Status = "Submitted",
                    ScoringVersion = ScoringVersionHelper.Scale10V1,
                    TotalQuestions = 10,
                    CorrectAnswers = 8,
                    Percentage = 80m,
                    ExitCount = 0
                },
                new ExamResult
                {
                    ExamId = exam.ExamId,
                    UserId = studentA.UserId,
                    StartTime = new DateTime(2026, 12, 20, 11, 0, 0),
                    SubmitTime = new DateTime(2026, 12, 20, 11, 20, 0),
                    Score = 6.0,
                    Status = "Expired",
                    ScoringVersion = ScoringVersionHelper.Scale10V1,
                    TotalQuestions = 10,
                    CorrectAnswers = 6,
                    Percentage = 60m,
                    ExitCount = 2
                },
                new ExamResult
                {
                    ExamId = exam.ExamId,
                    UserId = studentA.UserId,
                    StartTime = new DateTime(2026, 12, 20, 14, 20, 0),
                    SubmitTime = null,
                    Score = null,
                    Status = "In_Progress",
                    ScoringVersion = ScoringVersionHelper.Scale10V1,
                    TotalQuestions = 10,
                    ExitCount = 1
                },
                // Student B: 1 attempt (Expired with null score - must be excluded from average/highest)
                new ExamResult
                {
                    ExamId = exam.ExamId,
                    UserId = studentB.UserId,
                    StartTime = new DateTime(2026, 12, 20, 12, 0, 0),
                    SubmitTime = new DateTime(2026, 12, 20, 12, 10, 0),
                    Score = null,
                    Status = "Expired",
                    ScoringVersion = ScoringVersionHelper.Legacy,
                    TotalQuestions = 10,
                    ExitCount = 0
                },
                // Student C: 2 attempts (Submitted 10.0, and In_Progress with future/skewed StartTime -> duration clamps to 0)
                new ExamResult
                {
                    ExamId = exam.ExamId,
                    UserId = studentC.UserId,
                    StartTime = new DateTime(2026, 12, 20, 13, 0, 0),
                    SubmitTime = new DateTime(2026, 12, 20, 13, 5, 0),
                    Score = 10.0,
                    Status = "Submitted",
                    ScoringVersion = ScoringVersionHelper.Scale10V1,
                    TotalQuestions = 10,
                    CorrectAnswers = 10,
                    Percentage = 100m,
                    ExitCount = 0
                },
                new ExamResult
                {
                    ExamId = exam.ExamId,
                    UserId = studentC.UserId,
                    StartTime = new DateTime(2026, 12, 20, 14, 35, 0),
                    SubmitTime = null,
                    Score = null,
                    Status = "In_Progress",
                    ScoringVersion = ScoringVersionHelper.Scale10V1,
                    TotalQuestions = 10,
                    ExitCount = 0
                }
            );
            await db.SaveChangesAsync();

            var controller = CreateController(db, admin.UserId);
            var root = SerializeOkResult(await controller.GetAdminExamOverview(exam.ExamId));

            Assert.Equal("2026-12-20T14:30:00+07:00", root.GetProperty("serverTime").GetString());

            var examObj = root.GetProperty("exam");
            Assert.Equal("Quản trị viên", examObj.GetProperty("approvedByName").GetString());

            var stats = root.GetProperty("stats");
            Assert.Equal(6, stats.GetProperty("totalAttempts").GetInt32());
            Assert.Equal(3, stats.GetProperty("uniqueParticipants").GetInt32());
            Assert.Equal(2, stats.GetProperty("submittedCount").GetInt32());
            Assert.Equal(2, stats.GetProperty("expiredCount").GetInt32());
            Assert.Equal(2, stats.GetProperty("inProgressCount").GetInt32());
            Assert.Equal(3, stats.GetProperty("scoredAttemptCount").GetInt32());
            Assert.Equal(8.0, stats.GetProperty("averageScore").GetDouble(), 2);
            Assert.Equal(10.0, stats.GetProperty("highestScore").GetDouble(), 2);

            var attempts = root.GetProperty("attempts").EnumerateArray().ToList();
            Assert.Equal(6, attempts.Count);

            // Ordered by StartTime DESC: first is Lê C's skewed In_Progress (14:35:00)
            var skewedInProgress = attempts[0];
            Assert.Equal("In_Progress", skewedInProgress.GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null, skewedInProgress.GetProperty("endedAt").ValueKind);
            Assert.Equal(JsonValueKind.Null, skewedInProgress.GetProperty("endedReason").ValueKind);
            Assert.Equal(0, skewedInProgress.GetProperty("durationSeconds").GetInt32());

            // Second is Nguyễn A's In_Progress (14:20:00 -> 600s until serverTime 14:30:00)
            var normalInProgress = attempts[1];
            Assert.Equal("In_Progress", normalInProgress.GetProperty("status").GetString());
            Assert.Equal(600, normalInProgress.GetProperty("durationSeconds").GetInt32());

            // Expired attempt with score (Nguyễn A, 11:00 -> 11:20 = 1200s)
            var scoredExpired = attempts.Single(a =>
                a.GetProperty("username").GetString() == "nguyena" &&
                a.GetProperty("status").GetString() == "Expired");
            Assert.Equal("Expired", scoredExpired.GetProperty("endedReason").GetString());
            Assert.Equal("2026-12-20T11:20:00+07:00", scoredExpired.GetProperty("endedAt").GetString());
            Assert.Equal(1200, scoredExpired.GetProperty("durationSeconds").GetInt32());
            Assert.Equal(2, scoredExpired.GetProperty("exitCount").GetInt32());

            // Submitted attempt (Nguyễn A, 10:00 -> 10:15:30 = 930s)
            var submitted = attempts.Single(a =>
                a.GetProperty("username").GetString() == "nguyena" &&
                a.GetProperty("status").GetString() == "Submitted");
            Assert.Equal("Submitted", submitted.GetProperty("endedReason").GetString());
            Assert.Equal("2026-12-20T10:15:30+07:00", submitted.GetProperty("endedAt").GetString());
            Assert.Equal(930, submitted.GetProperty("durationSeconds").GetInt32());
        }

        [Fact]
        public async Task GetAdminExamOverview_LinksAssignmentsStrictlyFromLinksAndResultAssignmentId_NeverInfersFromRecipients()
        {
            var fixedNow = new DateTime(2026, 12, 20, 14, 30, 0);
            using var timeScope = AppTimeHelper.OverrideNow(fixedNow);
            await using var conn = CreateConnectionWithoutUniqueAttempt();
            await using var db = CreateContext(conn);

            var admin = new User
            {
                Username = "admin",
                PasswordHash = "hash",
                FullName = "Admin",
                Role = "Admin",
                IsActive = true,
                CreatedAt = fixedNow.AddDays(-10)
            };
            var studentUnlinked = new User
            {
                Username = "unlinked",
                PasswordHash = "hash",
                FullName = "Học viên không link",
                Role = "User",
                IsActive = true,
                CreatedAt = fixedNow.AddDays(-5)
            };
            var studentMultiLinked = new User
            {
                Username = "multilink",
                PasswordHash = "hash",
                FullName = "Học viên 2 đợt",
                Role = "User",
                IsActive = true,
                CreatedAt = fixedNow.AddDays(-5)
            };
            var studentLegacyFk = new User
            {
                Username = "legacyfk",
                PasswordHash = "hash",
                FullName = "Học viên cũ",
                Role = "User",
                IsActive = true,
                CreatedAt = fixedNow.AddDays(-5)
            };
            db.Users.AddRange(admin, studentUnlinked, studentMultiLinked, studentLegacyFk);
            await db.SaveChangesAsync();

            var exam = new Exam
            {
                Title = "Đề giao theo đợt",
                Category = "Tin học",
                Level = "Khó",
                TimeLimit = 45,
                TotalScore = 10,
                Status = "Published",
                AccessMode = "Assigned",
                CreatedBy = "admin",
                CreatedAt = fixedNow.AddDays(-2)
            };
            db.Exams.Add(exam);
            await db.SaveChangesAsync();

            var open1 = new ExamAssignment
            {
                ExamId = exam.ExamId,
                Title = "Đợt mở 1",
                OpenAt = new DateTime(2026, 12, 20, 9, 0, 0),
                DueAt = new DateTime(2026, 12, 20, 18, 0, 0),
                IsActive = true,
                CreatedBy = admin.UserId,
                CreatedAt = fixedNow.AddDays(-1)
            };
            var open2 = new ExamAssignment
            {
                ExamId = exam.ExamId,
                Title = "Đợt mở 2",
                OpenAt = new DateTime(2026, 12, 20, 10, 0, 0),
                DueAt = new DateTime(2026, 12, 20, 19, 0, 0),
                IsActive = true,
                CreatedBy = admin.UserId,
                CreatedAt = fixedNow.AddDays(-1)
            };
            var upcoming = new ExamAssignment
            {
                ExamId = exam.ExamId,
                Title = "Đợt sắp mở",
                OpenAt = new DateTime(2026, 12, 20, 16, 0, 0),
                DueAt = new DateTime(2026, 12, 20, 20, 0, 0),
                IsActive = true,
                CreatedBy = admin.UserId,
                CreatedAt = fixedNow.AddDays(-1)
            };
            var ended = new ExamAssignment
            {
                ExamId = exam.ExamId,
                Title = "Đợt đã đóng",
                OpenAt = new DateTime(2026, 12, 20, 7, 0, 0),
                DueAt = new DateTime(2026, 12, 20, 12, 0, 0),
                IsActive = true,
                CreatedBy = admin.UserId,
                CreatedAt = fixedNow.AddDays(-2)
            };
            var cancelled = new ExamAssignment
            {
                ExamId = exam.ExamId,
                Title = "Đợt đã hủy",
                OpenAt = new DateTime(2026, 12, 20, 8, 0, 0),
                DueAt = new DateTime(2026, 12, 20, 17, 0, 0),
                IsActive = false,
                CreatedBy = admin.UserId,
                CreatedAt = fixedNow.AddDays(-2),
                CancelledBy = admin.UserId,
                CancelledAt = fixedNow.AddHours(-2)
            };
            db.ExamAssignments.AddRange(open1, open2, upcoming, ended, cancelled);
            await db.SaveChangesAsync();

            // StudentUnlinked IS in ExamAssignmentRecipients, but their ExamResult has NO link/AssignmentId
            db.ExamAssignmentRecipients.Add(new ExamAssignmentRecipient
            {
                AssignmentId = open1.AssignmentId,
                UserId = studentUnlinked.UserId,
                SourceType = "Direct",
                IsActive = true,
                GrantedAt = fixedNow.AddHours(-5)
            });

            var resUnlinked = new ExamResult
            {
                ExamId = exam.ExamId,
                UserId = studentUnlinked.UserId,
                StartTime = new DateTime(2026, 12, 20, 11, 0, 0),
                SubmitTime = new DateTime(2026, 12, 20, 11, 15, 0),
                Score = 7.5,
                Status = "Submitted",
                ScoringVersion = ScoringVersionHelper.Scale10V1,
                Percentage = 75m,
                AssignmentId = null
            };
            var resMultiLinked = new ExamResult
            {
                ExamId = exam.ExamId,
                UserId = studentMultiLinked.UserId,
                StartTime = new DateTime(2026, 12, 20, 12, 0, 0),
                SubmitTime = new DateTime(2026, 12, 20, 12, 25, 0),
                Score = 9.0,
                Status = "Submitted",
                ScoringVersion = ScoringVersionHelper.Scale10V1,
                Percentage = 90m,
                AssignmentId = open1.AssignmentId
            };
            var resLegacyFk = new ExamResult
            {
                ExamId = exam.ExamId,
                UserId = studentLegacyFk.UserId,
                StartTime = new DateTime(2026, 12, 20, 10, 0, 0),
                SubmitTime = new DateTime(2026, 12, 20, 10, 20, 0),
                Score = 8.0,
                Status = "Submitted",
                ScoringVersion = ScoringVersionHelper.Scale10V1,
                Percentage = 80m,
                AssignmentId = ended.AssignmentId
            };
            db.ExamResults.AddRange(resUnlinked, resMultiLinked, resLegacyFk);
            await db.SaveChangesAsync();

            db.ExamResultAssignmentLinks.AddRange(
                new ExamResultAssignmentLink
                {
                    ResultId = resMultiLinked.ResultId,
                    AssignmentId = open1.AssignmentId,
                    CreatedAt = resMultiLinked.StartTime!.Value
                },
                new ExamResultAssignmentLink
                {
                    ResultId = resMultiLinked.ResultId,
                    AssignmentId = open2.AssignmentId,
                    CreatedAt = resMultiLinked.StartTime!.Value
                }
            );
            await db.SaveChangesAsync();

            var controller = CreateController(db, admin.UserId);
            var root = SerializeOkResult(await controller.GetAdminExamOverview(exam.ExamId));

            var summary = root.GetProperty("assignmentsSummary");
            Assert.Equal(4, summary.GetProperty("totalActive").GetInt32());
            Assert.Equal(2, summary.GetProperty("openCount").GetInt32());
            Assert.Equal(1, summary.GetProperty("upcomingCount").GetInt32());
            Assert.Equal(1, summary.GetProperty("endedCount").GetInt32());
            Assert.Equal(1, summary.GetProperty("cancelledCount").GetInt32());

            var attempts = root.GetProperty("attempts").EnumerateArray().ToList();

            var unlinkedAttempt = attempts.Single(a => a.GetProperty("username").GetString() == "unlinked");
            Assert.Empty(unlinkedAttempt.GetProperty("assignments").EnumerateArray());

            var multiAttempt = attempts.Single(a => a.GetProperty("username").GetString() == "multilink");
            var multiTitles = multiAttempt.GetProperty("assignments")
                .EnumerateArray()
                .Select(x => x.GetProperty("title").GetString())
                .ToList();
            Assert.Equal(2, multiTitles.Count);
            Assert.Contains("Đợt mở 1", multiTitles);
            Assert.Contains("Đợt mở 2", multiTitles);

            var legacyAttempt = attempts.Single(a => a.GetProperty("username").GetString() == "legacyfk");
            var legacyTitles = legacyAttempt.GetProperty("assignments")
                .EnumerateArray()
                .Select(x => x.GetProperty("title").GetString())
                .ToList();
            Assert.Single(legacyTitles);
            Assert.Equal("Đợt đã đóng", legacyTitles[0]);
        }

        [Fact]
        public async Task GetAdminExamOverview_SupportsBackendSearchStatusFilterAndPagination_WhileKeepingStatsInvariant()
        {
            var fixedNow = new DateTime(2026, 12, 20, 15, 0, 0);
            using var timeScope = AppTimeHelper.OverrideNow(fixedNow);
            await using var conn = CreateConnectionWithoutUniqueAttempt();
            await using var db = CreateContext(conn);

            var admin = new User { Username = "admin", PasswordHash = "h", FullName = "Admin", Role = "Admin", IsActive = true, CreatedAt = fixedNow.AddDays(-5) };
            var u1 = new User { Username = "sv01", PasswordHash = "h", FullName = "An Nguyễn", Email = "an@school.edu", Role = "User", IsActive = true, CreatedAt = fixedNow.AddDays(-3) };
            var u2 = new User { Username = "sv02", PasswordHash = "h", FullName = "Bình Trần", Email = "binh@school.edu", Role = "User", IsActive = true, CreatedAt = fixedNow.AddDays(-3) };
            var u3 = new User { Username = "sv03", PasswordHash = "h", FullName = "Cường Phạm", Email = "cuong@school.edu", Role = "User", IsActive = true, CreatedAt = fixedNow.AddDays(-3) };
            db.Users.AddRange(admin, u1, u2, u3);
            await db.SaveChangesAsync();

            var exam = new Exam
            {
                Title = "Đề kiểm tra tổng hợp",
                Category = "Lý",
                Level = "Dễ",
                TimeLimit = 20,
                TotalScore = 10,
                Status = "Published",
                AccessMode = "Public",
                CreatedBy = "admin",
                CreatedAt = fixedNow.AddDays(-1)
            };
            db.Exams.Add(exam);
            await db.SaveChangesAsync();

            db.ExamResults.AddRange(
                new ExamResult { ExamId = exam.ExamId, UserId = u1.UserId, StartTime = fixedNow.AddMinutes(-50), SubmitTime = fixedNow.AddMinutes(-40), Score = 7.0, Status = "Submitted", ScoringVersion = ScoringVersionHelper.Scale10V1, Percentage = 70m },
                new ExamResult { ExamId = exam.ExamId, UserId = u2.UserId, StartTime = fixedNow.AddMinutes(-40), SubmitTime = fixedNow.AddMinutes(-25), Score = 9.0, Status = "Submitted", ScoringVersion = ScoringVersionHelper.Scale10V1, Percentage = 90m },
                new ExamResult { ExamId = exam.ExamId, UserId = u3.UserId, StartTime = fixedNow.AddMinutes(-30), SubmitTime = fixedNow.AddMinutes(-10), Score = 5.0, Status = "Expired", ScoringVersion = ScoringVersionHelper.Scale10V1, Percentage = 50m },
                new ExamResult { ExamId = exam.ExamId, UserId = u1.UserId, StartTime = fixedNow.AddMinutes(-15), SubmitTime = null, Score = null, Status = "In_Progress", ScoringVersion = ScoringVersionHelper.Scale10V1 }
            );
            await db.SaveChangesAsync();

            var controller = CreateController(db, admin.UserId);

            // Page 1, size 2 -> newest 2 by StartTime DESC (u1 In_Progress, then u3 Expired)
            var page1 = SerializeOkResult(await controller.GetAdminExamOverview(exam.ExamId, page: 1, pageSize: 2));
            var page1Attempts = page1.GetProperty("attempts").EnumerateArray().ToList();
            Assert.Equal(2, page1Attempts.Count);
            Assert.Equal("sv01", page1Attempts[0].GetProperty("username").GetString());
            Assert.Equal("In_Progress", page1Attempts[0].GetProperty("status").GetString());
            Assert.Equal("sv03", page1Attempts[1].GetProperty("username").GetString());
            Assert.Equal(4, page1.GetProperty("pagination").GetProperty("totalCount").GetInt32());
            Assert.Equal(2, page1.GetProperty("pagination").GetProperty("totalPages").GetInt32());

            // Filtered by search="binh@school.edu" & status="Submitted" -> 1 row, but stats remain exam-wide (4 attempts, 3 unique)
            var filtered = SerializeOkResult(await controller.GetAdminExamOverview(
                exam.ExamId,
                page: 1,
                pageSize: 20,
                search: "binh@school.edu",
                status: "Submitted"));
            var filteredAttempts = filtered.GetProperty("attempts").EnumerateArray().ToList();
            Assert.Single(filteredAttempts);
            Assert.Equal("Bình Trần", filteredAttempts[0].GetProperty("fullName").GetString());
            Assert.Equal(1, filtered.GetProperty("pagination").GetProperty("totalCount").GetInt32());

            var stats = filtered.GetProperty("stats");
            Assert.Equal(4, stats.GetProperty("totalAttempts").GetInt32());
            Assert.Equal(3, stats.GetProperty("uniqueParticipants").GetInt32());
            Assert.Equal(3, stats.GetProperty("scoredAttemptCount").GetInt32());
        }

        [Fact]
        public async Task GetAdminExamOverview_ValidatesQueryParamsReturnsNotFoundAndHasAdminAuthorizeAttribute()
        {
            var method = typeof(ExamsController).GetMethod(nameof(ExamsController.GetAdminExamOverview));
            Assert.NotNull(method);
            var authAttr = method!.GetCustomAttributes<AuthorizeAttribute>().FirstOrDefault();
            Assert.NotNull(authAttr);
            Assert.Equal("Admin", authAttr!.Roles);

            await using var conn = CreateConnectionWithoutUniqueAttempt();
            await using var db = CreateContext(conn);
            var controller = CreateController(db);

            Assert.IsType<BadRequestObjectResult>(await controller.GetAdminExamOverview(0));
            Assert.IsType<BadRequestObjectResult>(await controller.GetAdminExamOverview(1, page: 0));
            Assert.IsType<BadRequestObjectResult>(await controller.GetAdminExamOverview(1, pageSize: 0));
            Assert.IsType<BadRequestObjectResult>(await controller.GetAdminExamOverview(1, pageSize: 101));
            Assert.IsType<BadRequestObjectResult>(await controller.GetAdminExamOverview(1, status: "InvalidStatus"));
            Assert.IsType<BadRequestObjectResult>(await controller.GetAdminExamOverview(1, sortBy: "invalidField"));
            Assert.IsType<BadRequestObjectResult>(await controller.GetAdminExamOverview(1, sortDir: "sideways"));
            Assert.IsType<NotFoundObjectResult>(await controller.GetAdminExamOverview(999));
        }

        [Fact]
        public async Task GetAdminExamOverview_ComputesPassRateAndScoreDistribution_AndSortsByScoreDurationAndExitCount()
        {
            var fixedNow = new DateTime(2026, 12, 20, 16, 0, 0);
            using var timeScope = AppTimeHelper.OverrideNow(fixedNow);
            await using var conn = CreateConnectionWithoutUniqueAttempt();
            await using var db = CreateContext(conn);

            var admin = new User { Username = "admin", PasswordHash = "h", FullName = "Admin", Role = "Admin", IsActive = true, CreatedAt = fixedNow.AddDays(-5) };
            var uLow = new User { Username = "low", PasswordHash = "h", FullName = "Low Score", Role = "User", IsActive = true, CreatedAt = fixedNow.AddDays(-3) };
            var uMid = new User { Username = "mid", PasswordHash = "h", FullName = "Mid Score", Role = "User", IsActive = true, CreatedAt = fixedNow.AddDays(-3) };
            var uHigh = new User { Username = "high", PasswordHash = "h", FullName = "High Score", Role = "User", IsActive = true, CreatedAt = fixedNow.AddDays(-3) };
            var uLive = new User { Username = "live", PasswordHash = "h", FullName = "In Progress", Role = "User", IsActive = true, CreatedAt = fixedNow.AddDays(-3) };
            db.Users.AddRange(admin, uLow, uMid, uHigh, uLive);
            await db.SaveChangesAsync();

            var exam = new Exam
            {
                Title = "Đề kiểm tra sort & distribution",
                Category = "Toán",
                Level = "Trung bình",
                TimeLimit = 20,
                TotalScore = 10,
                Status = "Published",
                AccessMode = "Public",
                CreatedBy = "admin",
                CreatedAt = fixedNow.AddDays(-1)
            };
            db.Exams.Add(exam);
            await db.SaveChangesAsync();

            db.ExamResults.AddRange(
                // Low: 3.0 (30%), duration 30s, 3 exits
                new ExamResult { ExamId = exam.ExamId, UserId = uLow.UserId, StartTime = fixedNow.AddMinutes(-30), SubmitTime = fixedNow.AddMinutes(-30).AddSeconds(30), Score = 3.0, Status = "Submitted", ScoringVersion = ScoringVersionHelper.Scale10V1, Percentage = 30m, ExitCount = 3 },
                // Mid: 6.0 (60%), duration 600s, 1 exit
                new ExamResult { ExamId = exam.ExamId, UserId = uMid.UserId, StartTime = fixedNow.AddMinutes(-20), SubmitTime = fixedNow.AddMinutes(-10), Score = 6.0, Status = "Submitted", ScoringVersion = ScoringVersionHelper.Scale10V1, Percentage = 60m, ExitCount = 1 },
                // High: 9.0 (90%), duration 300s, 0 exits
                new ExamResult { ExamId = exam.ExamId, UserId = uHigh.UserId, StartTime = fixedNow.AddMinutes(-15), SubmitTime = fixedNow.AddMinutes(-10), Score = 9.0, Status = "Submitted", ScoringVersion = ScoringVersionHelper.Scale10V1, Percentage = 90m, ExitCount = 0 },
                // In_Progress: null score, duration 120s, 0 exits
                new ExamResult { ExamId = exam.ExamId, UserId = uLive.UserId, StartTime = fixedNow.AddMinutes(-2), SubmitTime = null, Score = null, Status = "In_Progress", ScoringVersion = ScoringVersionHelper.Scale10V1, ExitCount = 0 }
            );
            await db.SaveChangesAsync();

            var controller = CreateController(db, admin.UserId);

            // Sort by score DESC -> high (9), mid (6), low (3), live (null last)
            var byScoreDesc = SerializeOkResult(await controller.GetAdminExamOverview(exam.ExamId, sortBy: "score", sortDir: "desc"));
            var stats = byScoreDesc.GetProperty("stats");
            Assert.Equal(2, stats.GetProperty("passedCount").GetInt32());
            Assert.Equal(66.7, stats.GetProperty("passRate").GetDouble(), 1);
            var dist = stats.GetProperty("scoreDistribution");
            Assert.Equal(1, dist.GetProperty("lowCount").GetInt32());
            Assert.Equal(1, dist.GetProperty("mediumCount").GetInt32());
            Assert.Equal(1, dist.GetProperty("highCount").GetInt32());

            var scoreDescUsers = byScoreDesc.GetProperty("attempts").EnumerateArray().Select(a => a.GetProperty("username").GetString()).ToList();
            Assert.Equal(new[] { "high", "mid", "low", "live" }, scoreDescUsers);

            // Sort by score ASC -> low (3), mid (6), high (9), live (still null last!)
            var byScoreAsc = SerializeOkResult(await controller.GetAdminExamOverview(exam.ExamId, sortBy: "score", sortDir: "asc"));
            var scoreAscUsers = byScoreAsc.GetProperty("attempts").EnumerateArray().Select(a => a.GetProperty("username").GetString()).ToList();
            Assert.Equal(new[] { "low", "mid", "high", "live" }, scoreAscUsers);

            // Sort by duration ASC -> low (30s), live (120s), high (300s), mid (600s)
            var byDurAsc = SerializeOkResult(await controller.GetAdminExamOverview(exam.ExamId, sortBy: "duration", sortDir: "asc"));
            var durAscUsers = byDurAsc.GetProperty("attempts").EnumerateArray().Select(a => a.GetProperty("username").GetString()).ToList();
            Assert.Equal(new[] { "low", "live", "high", "mid" }, durAscUsers);

            // Sort by exitCount DESC -> low (3), mid (1), ...
            var byExitDesc = SerializeOkResult(await controller.GetAdminExamOverview(exam.ExamId, sortBy: "exitCount", sortDir: "desc"));
            var exitDescUsers = byExitDesc.GetProperty("attempts").EnumerateArray().Select(a => a.GetProperty("username").GetString()).ToList();
            Assert.Equal("low", exitDescUsers[0]);
            Assert.Equal("mid", exitDescUsers[1]);

            // Export Excel respects status filter and sortBy/sortDir and produces a valid .xlsx workbook
            var exportResult = Assert.IsType<FileContentResult>(
                await controller.ExportAdminExamAttempts(exam.ExamId, status: "Submitted", sortBy: "score", sortDir: "desc"));
            Assert.Equal("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", exportResult.ContentType);
            Assert.EndsWith(".xlsx", exportResult.FileDownloadName);
            using var ms = new System.IO.MemoryStream(exportResult.FileContents);
            using var wb = new ClosedXML.Excel.XLWorkbook(ms);
            var ws = wb.Worksheet("Bảng điểm");
            Assert.Equal("High Score", ws.Cell(5, 2).GetString());
            Assert.Equal(9.0, ws.Cell(5, 6).GetDouble(), 2);
            Assert.Equal("Mid Score", ws.Cell(6, 2).GetString());
            Assert.Equal("Low Score", ws.Cell(7, 2).GetString());
            Assert.True(ws.Cell(8, 2).IsEmpty());
        }
    }
}
