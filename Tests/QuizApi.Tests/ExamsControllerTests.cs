using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Claims;
using System.Threading.Tasks;
using ClosedXML.Excel;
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
    public class ExamsControllerTests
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

        private static ExamsController CreateController(QuizDbContext db, int adminUserId = 1, string adminUsername = "admin")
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
                        new Claim(ClaimTypes.Name, adminUsername),
                        new Claim(ClaimTypes.Role, "Admin")
                    }, "TestAuth"))
                }
            };

            return controller;
        }

        private static async Task<User> SeedAdminAsync(QuizDbContext db, string username = "admin")
        {
            var admin = new User
            {
                Username = username,
                PasswordHash = "hash",
                FullName = "System Admin",
                Role = "Admin",
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            };
            db.Users.Add(admin);
            await db.SaveChangesAsync();
            return admin;
        }

        private static async Task<List<QuestionBank>> SeedQuestionsAsync(
            QuizDbContext db,
            string category,
            string level,
            int count)
        {
            var list = new List<QuestionBank>();
            for (int i = 1; i <= count; i++)
            {
                list.Add(new QuestionBank
                {
                    Category = category,
                    Level = level,
                    Content = $"{category} ({level}) Question {i}",
                    OptionA = "Opt A",
                    OptionB = "Opt B",
                    OptionC = "Opt C",
                    OptionD = "Opt D",
                    CorrectOption = "A",
                    IsActive = true,
                    CreatedAt = DateTime.UtcNow
                });
            }
            db.QuestionBank.AddRange(list);
            await db.SaveChangesAsync();
            return list;
        }

        [Fact]
        public async Task CreateExam_ForcesTotalScore10AndDraftStatus_IgnoresClientPublishedAndScore100()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            var admin = await SeedAdminAsync(db);
            var controller = CreateController(db, admin.UserId, admin.Username!);

            var res = await controller.CreateExam(new CreateExamRequest
            {
                Title = "  Đề kiểm tra C#  ",
                Category = "C#",
                Level = "Trung cấp",
                TimeLimit = 20,
                TotalScore = 100,
                Status = "Published",
                QuestionCount = 0
            });

            var created = Assert.IsType<CreatedAtActionResult>(res);
            Assert.Equal(201, created.StatusCode);

            var exam = await db.Exams.SingleAsync();
            Assert.Equal("Đề kiểm tra C#", exam.Title);
            Assert.Equal(10.0, exam.TotalScore);
            Assert.Equal("Draft", exam.Status);
            Assert.Null(exam.ApprovedBy);
            Assert.Null(exam.ApprovedAt);
            Assert.Empty(await db.Notifications.ToListAsync());
        }

        [Fact]
        public async Task CreateExam_RejectsTimeLimitBelow15_DuplicateTitle_AndAutoCountBetween1And9()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            var admin = await SeedAdminAsync(db);
            var controller = CreateController(db, admin.UserId, admin.Username!);

            var badTime = await controller.CreateExam(new CreateExamRequest
            {
                Title = "Đề 1",
                Category = "C#",
                Level = "Sơ cấp",
                TimeLimit = 14,
                QuestionCount = 0
            });
            Assert.IsType<BadRequestObjectResult>(badTime);

            var overTime = await controller.CreateExam(new CreateExamRequest
            {
                Title = "Đề Quá Giờ",
                Category = "C#",
                Level = "Sơ cấp",
                TimeLimit = 121,
                QuestionCount = 0
            });
            Assert.IsType<BadRequestObjectResult>(overTime);

            var badCount = await controller.CreateExam(new CreateExamRequest
            {
                Title = "Đề 1",
                Category = "C#",
                Level = "Sơ cấp",
                TimeLimit = 15,
                QuestionCount = 5
            });
            Assert.IsType<BadRequestObjectResult>(badCount);

            var ok = await controller.CreateExam(new CreateExamRequest
            {
                Title = "Đề Chuẩn 1",
                Category = "C#",
                Level = "Sơ cấp",
                TimeLimit = 15,
                QuestionCount = 0
            });
            Assert.IsType<CreatedAtActionResult>(ok);

            var dup = await controller.CreateExam(new CreateExamRequest
            {
                Title = "  đề chuẩn 1 ",
                Category = "C#",
                Level = "Sơ cấp",
                TimeLimit = 20,
                QuestionCount = 0
            });
            Assert.IsType<ConflictObjectResult>(dup);
        }

        [Fact]
        public async Task CreateExam_MatchesMathQuestionsWhenCategoryIsToan()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            var admin = await SeedAdminAsync(db);
            await SeedQuestionsAsync(db, "Math", "Sơ cấp", 10);
            var controller = CreateController(db, admin.UserId, admin.Username!);

            var res = await controller.CreateExam(new CreateExamRequest
            {
                Title = "Đề Toán Cơ Bản",
                Category = "Toán",
                Level = "Sơ cấp",
                TimeLimit = 15,
                QuestionCount = 10
            });

            Assert.IsType<CreatedAtActionResult>(res);
            var exam = await db.Exams.SingleAsync();
            var count = await db.ExamQuestions.CountAsync(eq => eq.ExamId == exam.ExamId);
            Assert.Equal(10, count);
        }

        [Fact]
        public async Task ApproveExam_RequiresAtLeast10Questions_ThenPublishesAndSetsApprover()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            var admin = await SeedAdminAsync(db, "approver_admin");
            var questions = await SeedQuestionsAsync(db, "C#", "Trung cấp", 10);
            var controller = CreateController(db, admin.UserId, admin.Username!);

            await controller.CreateExam(new CreateExamRequest
            {
                Title = "Đề Chờ Duyệt",
                Category = "C#",
                Level = "Trung cấp",
                TimeLimit = 20,
                QuestionCount = 0
            });
            var exam = await db.Exams.SingleAsync();

            for (int i = 0; i < 9; i++)
            {
                await controller.AddQuestion(exam.ExamId, questions[i].QuestionId, null);
            }

            // 9 câu -> không cho duyệt
            var failApprove = await controller.ApproveExam(exam.ExamId);
            Assert.IsType<BadRequestObjectResult>(failApprove);

            // Thêm câu thứ 10 -> duyệt thành công
            await controller.AddQuestion(exam.ExamId, questions[9].QuestionId, null);
            var okApprove = await controller.ApproveExam(exam.ExamId);
            Assert.IsType<OkObjectResult>(okApprove);

            var updated = await db.Exams.AsNoTracking().SingleAsync(e => e.ExamId == exam.ExamId);
            Assert.Equal("Published", updated.Status);
            Assert.Equal(10.0, updated.TotalScore);
            Assert.Equal(admin.UserId, updated.ApprovedBy);
            Assert.NotNull(updated.ApprovedAt);
            Assert.Single(await db.Notifications.Where(n => n.TargetId == exam.ExamId).ToListAsync());
        }

        [Fact]
        public async Task UpdateExam_BlocksDirectPublishFromDraft_AndPreservesApprovedFieldsWhenPublished()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            var admin = await SeedAdminAsync(db);
            var questions = await SeedQuestionsAsync(db, "C#", "Trung cấp", 11);
            var controller = CreateController(db, admin.UserId, admin.Username!);

            await controller.CreateExam(new CreateExamRequest
            {
                Title = "Đề Sửa Thông Tin",
                Category = "C#",
                Level = "Trung cấp",
                TimeLimit = 20,
                QuestionCount = 10
            });
            var exam = await db.Exams.SingleAsync();

            // Không được phép đổi thẳng Draft -> Published qua PUT
            var blocked = await controller.UpdateExam(exam.ExamId, new Exam
            {
                ExamId = exam.ExamId,
                Title = "Đề Sửa Thông Tin",
                Category = "C#",
                Level = "Trung cấp",
                TimeLimit = 25,
                TotalScore = 100,
                Status = "Published"
            });
            Assert.IsType<BadRequestObjectResult>(blocked);

            await controller.ApproveExam(exam.ExamId);

            // Sửa thông tin khi đã Published: TotalScore vẫn là 10, ApprovedBy không bị xóa về null
            var okUpdate = await controller.UpdateExam(exam.ExamId, new Exam
            {
                ExamId = exam.ExamId,
                Title = "Đề Sửa Thông Tin Mới",
                Category = "C#",
                Level = "Trung cấp",
                TimeLimit = 30,
                TotalScore = 50,
                Status = "Published",
                ApprovedBy = null,
                ApprovedAt = null
            });
            Assert.IsType<OkObjectResult>(okUpdate);

            var reloaded = await db.Exams.AsNoTracking().SingleAsync(e => e.ExamId == exam.ExamId);
            Assert.Equal(10.0, reloaded.TotalScore);
            Assert.Equal(admin.UserId, reloaded.ApprovedBy);
            Assert.NotNull(reloaded.ApprovedAt);

            // Khi đã Published có 10 câu, không cho gỡ xuống < 10 câu
            var firstLink = await db.ExamQuestions.OrderBy(eq => eq.OrderIndex).FirstAsync(eq => eq.ExamId == exam.ExamId);
            var blockedRemove = await controller.RemoveQuestion(exam.ExamId, firstLink.QuestionId);
            Assert.IsType<BadRequestObjectResult>(blockedRemove);

            // Thêm thành 11 câu rồi gỡ 1 câu -> được phép và OrderIndex chuẩn hóa 1..10
            var extraQ = questions.First(q => !db.ExamQuestions.Any(eq => eq.ExamId == exam.ExamId && eq.QuestionId == q.QuestionId));
            await controller.AddQuestion(exam.ExamId, extraQ.QuestionId, 1);
            var okRemove = await controller.RemoveQuestion(exam.ExamId, extraQ.QuestionId);
            Assert.IsType<OkObjectResult>(okRemove);

            var orders = await db.ExamQuestions
                .Where(eq => eq.ExamId == exam.ExamId)
                .OrderBy(eq => eq.OrderIndex)
                .Select(eq => eq.OrderIndex)
                .ToListAsync();
            Assert.Equal(Enumerable.Range(1, 10).Select(i => (int?)i).ToList(), orders);
        }

        [Fact]
        public async Task GetAvailableQuestions_DoesNotFalseMatchShortCategories_AndDeleteQuestionBlocksIfUsedInExam()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            var admin = await SeedAdminAsync(db);
            var cQuestions = await SeedQuestionsAsync(db, "C", "Sơ cấp", 2);
            await SeedQuestionsAsync(db, "React", "Sơ cấp", 2);
            await SeedQuestionsAsync(db, "C#", "Sơ cấp", 2);
            var controller = CreateController(db, admin.UserId, admin.Username!);

            await controller.CreateExam(new CreateExamRequest
            {
                Title = "Đề Ngôn Ngữ C",
                Category = "C",
                Level = "Sơ cấp",
                TimeLimit = 15,
                QuestionCount = 0
            });
            var exam = await db.Exams.SingleAsync();

            var availRes = Assert.IsType<OkObjectResult>(await controller.GetAvailableQuestions(exam.ExamId));
            var avail = Assert.IsType<List<QuestionBank>>(availRes.Value);
            Assert.Equal(2, avail.Count);
            Assert.All(avail, q => Assert.Equal("C", q.Category));

            // Gắn 1 câu vào đề -> QuestionsController.DeleteQuestion phải chặn xóa
            await controller.AddQuestion(exam.ExamId, cQuestions[0].QuestionId, null);
            var qController = new QuestionsController(db);
            var delRes = await qController.DeleteQuestion(cQuestions[0].QuestionId);
            Assert.IsType<BadRequestObjectResult>(delRes);

            // Xóa đề -> dọn cả Notification
            db.Notifications.Add(new Notification
            {
                Title = "Test",
                Message = "Test",
                Type = "Exam",
                TargetId = exam.ExamId,
                CreatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();

            var delExamRes = await controller.DeleteExam(exam.ExamId);
            Assert.IsType<OkObjectResult>(delExamRes);
            Assert.Empty(await db.Notifications.Where(n => n.Type == "Exam" && n.TargetId == exam.ExamId).ToListAsync());
        }

        [Fact]
        public async Task MaxQuestionLimit100_EnforcedInCreateAddQuestionAndApprove()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            var admin = await SeedAdminAsync(db);
            var questions = await SeedQuestionsAsync(db, "C#", "Trung cấp", 101);
            var controller = CreateController(db, admin.UserId, admin.Username!);

            // Tạo đề với QuestionCount = 101 -> bị chặn
            var overCreate = await controller.CreateExam(new CreateExamRequest
            {
                Title = "Đề Quá 100 Câu",
                Category = "C#",
                Level = "Trung cấp",
                TimeLimit = 30,
                QuestionCount = 101
            });
            Assert.IsType<BadRequestObjectResult>(overCreate);

            // Tạo đề 100 câu -> hợp lệ
            var okCreate = await controller.CreateExam(new CreateExamRequest
            {
                Title = "Đề Chuẩn 100 Câu",
                Category = "C#",
                Level = "Trung cấp",
                TimeLimit = 60,
                QuestionCount = 100
            });
            Assert.IsType<CreatedAtActionResult>(okCreate);

            var exam = await db.Exams.SingleAsync();
            Assert.Equal(100, await db.ExamQuestions.CountAsync(eq => eq.ExamId == exam.ExamId));

            // Thêm câu thứ 101 qua AddQuestion -> bị chặn
            var assignedIds = await db.ExamQuestions
                .Where(eq => eq.ExamId == exam.ExamId)
                .Select(eq => eq.QuestionId)
                .ToListAsync();
            var extraQ = questions.First(q => !assignedIds.Contains(q.QuestionId));

            var add101 = await controller.AddQuestion(exam.ExamId, extraQ.QuestionId, null);
            Assert.IsType<BadRequestObjectResult>(add101);

            // Nếu DB có sẵn > 100 câu trong đề (dữ liệu cũ) -> ApproveExam cũng chặn
            db.ExamQuestions.Add(new ExamQuestion
            {
                ExamId = exam.ExamId,
                QuestionId = extraQ.QuestionId,
                OrderIndex = 101
            });
            await db.SaveChangesAsync();

            var overApprove = await controller.ApproveExam(exam.ExamId);
            Assert.IsType<BadRequestObjectResult>(overApprove);
        }

        [Fact]
        public async Task ArchivedExam_BlocksUpdateAddAndRemoveQuestions_WhileAllowingExportAndRestoreResettingApproval()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            var admin = await SeedAdminAsync(db, "lifecycle_admin");
            var questions = await SeedQuestionsAsync(db, "C#", "Trung cấp", 11);
            var controller = CreateController(db, admin.UserId, admin.Username!);

            await controller.CreateExam(new CreateExamRequest
            {
                Title = "Đề Lưu Trữ Bảo Vệ",
                Category = "C#",
                Level = "Trung cấp",
                TimeLimit = 25,
                QuestionCount = 0
            });
            var exam = await db.Exams.SingleAsync();
            for (int i = 0; i < 10; i++)
            {
                await controller.AddQuestion(exam.ExamId, questions[i].QuestionId, null);
            }

            Assert.IsType<OkObjectResult>(await controller.ApproveExam(exam.ExamId));
            var approvedSnapshot = await db.Exams.AsNoTracking().SingleAsync(e => e.ExamId == exam.ExamId);
            Assert.Equal(admin.UserId, approvedSnapshot.ApprovedBy);
            Assert.NotNull(approvedSnapshot.ApprovedAt);

            Assert.IsType<OkObjectResult>(await controller.ArchiveExam(exam.ExamId));

            // 1. UpdateExam bị chặn khi Archived
            var updateBlocked = await controller.UpdateExam(exam.ExamId, new Exam
            {
                ExamId = exam.ExamId,
                Title = "Đề Đã Bị Đổi Tên",
                Category = "C#",
                Level = "Trung cấp",
                TimeLimit = 45,
                TotalScore = 10,
                Status = "Draft"
            });
            Assert.IsType<ConflictObjectResult>(updateBlocked);

            var afterBlockedUpdate = await db.Exams.AsNoTracking().SingleAsync(e => e.ExamId == exam.ExamId);
            Assert.Equal("Đề Lưu Trữ Bảo Vệ", afterBlockedUpdate.Title);
            Assert.Equal("Archived", afterBlockedUpdate.Status);
            Assert.Equal(25, afterBlockedUpdate.TimeLimit);

            // 2. AddQuestion bị chặn khi Archived
            var addBlocked = await controller.AddQuestion(exam.ExamId, questions[10].QuestionId, null);
            Assert.IsType<ConflictObjectResult>(addBlocked);
            Assert.Equal(10, await db.ExamQuestions.CountAsync(eq => eq.ExamId == exam.ExamId));

            // 3. RemoveQuestion bị chặn khi Archived
            var removeBlocked = await controller.RemoveQuestion(exam.ExamId, questions[0].QuestionId);
            Assert.IsType<ConflictObjectResult>(removeBlocked);
            Assert.Equal(10, await db.ExamQuestions.CountAsync(eq => eq.ExamId == exam.ExamId));

            // 4. ExportExam vẫn hoạt động bình thường trên đề Archived
            var exportRes = Assert.IsType<FileContentResult>(await controller.ExportExam(exam.ExamId));
            Assert.Equal("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", exportRes.ContentType);
            Assert.NotEmpty(exportRes.FileContents);
            using (var ms = new MemoryStream(exportRes.FileContents))
            using (var wb = new XLWorkbook(ms))
            {
                var ws = wb.Worksheet("Đề thi");
                Assert.Equal("Câu hỏi", ws.Cell(1, 1).GetString());
                Assert.Equal(questions[0].Content, ws.Cell(2, 1).GetString());
                Assert.Equal(questions[9].Content, ws.Cell(11, 1).GetString());
            }

            // 5. RestoreExam chuyển về Draft và reset ApprovedBy / ApprovedAt
            var restoreRes = Assert.IsType<OkObjectResult>(await controller.RestoreExam(exam.ExamId));
            var restored = await db.Exams.AsNoTracking().SingleAsync(e => e.ExamId == exam.ExamId);
            Assert.Equal(exam.ExamId, restored.ExamId);
            Assert.Equal("Draft", restored.Status);
            Assert.Null(restored.ApprovedBy);
            Assert.Null(restored.ApprovedAt);
        }

        [Fact]
        public async Task AddQuestion_InsertsAtRequestedIndex_AndShiftsSubsequentOrders()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            var admin = await SeedAdminAsync(db);
            var questions = await SeedQuestionsAsync(db, "C#", "Sơ cấp", 4);
            var controller = CreateController(db, admin.UserId, admin.Username!);

            await controller.CreateExam(new CreateExamRequest
            {
                Title = "Đề Chèn Theo Vị Trí",
                Category = "C#",
                Level = "Sơ cấp",
                TimeLimit = 15,
                QuestionCount = 0
            });
            var exam = await db.Exams.SingleAsync();

            // Thêm Q0 -> [Q0], Q1 -> [Q0, Q1]
            Assert.IsType<OkObjectResult>(await controller.AddQuestion(exam.ExamId, questions[0].QuestionId, null));
            Assert.IsType<OkObjectResult>(await controller.AddQuestion(exam.ExamId, questions[1].QuestionId, null));

            // Chèn Q2 vào vị trí 1 -> [Q2, Q0, Q1]
            Assert.IsType<OkObjectResult>(await controller.AddQuestion(exam.ExamId, questions[2].QuestionId, 1));

            // Chèn Q3 vào vị trí 2 -> [Q2, Q3, Q0, Q1]
            Assert.IsType<OkObjectResult>(await controller.AddQuestion(exam.ExamId, questions[3].QuestionId, 2));

            var orderedQuestionIds = await db.ExamQuestions
                .AsNoTracking()
                .Where(eq => eq.ExamId == exam.ExamId)
                .OrderBy(eq => eq.OrderIndex)
                .Select(eq => new { eq.QuestionId, eq.OrderIndex })
                .ToListAsync();

            Assert.Equal(new[]
            {
                new { QuestionId = questions[2].QuestionId, OrderIndex = (int?)1 },
                new { QuestionId = questions[3].QuestionId, OrderIndex = (int?)2 },
                new { QuestionId = questions[0].QuestionId, OrderIndex = (int?)3 },
                new { QuestionId = questions[1].QuestionId, OrderIndex = (int?)4 }
            }, orderedQuestionIds);
        }

        [Fact]
        public async Task DeleteQuestion_BlockedWhenUsedInExam_AndRemoveQuestionProtectsPublishedMin10()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            var admin = await SeedAdminAsync(db);
            var questions = await SeedQuestionsAsync(db, "SQL", "Trung cấp", 10);
            var unusedQ = (await SeedQuestionsAsync(db, "SQL", "Sơ cấp", 1))[0];
            var controller = CreateController(db, admin.UserId, admin.Username!);

            await controller.CreateExam(new CreateExamRequest
            {
                Title = "Đề Bảo Vệ Câu Hỏi",
                Category = "SQL",
                Level = "Trung cấp",
                TimeLimit = 20,
                QuestionCount = 0
            });
            var exam = await db.Exams.SingleAsync();

            foreach (var q in questions)
            {
                Assert.IsType<OkObjectResult>(await controller.AddQuestion(exam.ExamId, q.QuestionId, null));
            }

            Assert.IsType<OkObjectResult>(await controller.ApproveExam(exam.ExamId));

            // Published có đúng 10 câu -> không cho gỡ xuống < 10
            var removeBlocked = await controller.RemoveQuestion(exam.ExamId, questions[0].QuestionId);
            Assert.IsType<BadRequestObjectResult>(removeBlocked);
            Assert.Equal(10, await db.ExamQuestions.CountAsync(eq => eq.ExamId == exam.ExamId));

            // QuestionsController.DeleteQuestion chặn xóa câu đang gắn trong đề
            var qController = new QuestionsController(db);
            var deleteUsedBlocked = await qController.DeleteQuestion(questions[0].QuestionId);
            Assert.IsType<BadRequestObjectResult>(deleteUsedBlocked);
            Assert.NotNull(await db.QuestionBank.AsNoTracking().FirstOrDefaultAsync(q => q.QuestionId == questions[0].QuestionId));

            // Câu chưa gắn trong đề vẫn xóa được bình thường
            var deleteUnusedOk = await qController.DeleteQuestion(unusedQ.QuestionId);
            Assert.IsType<OkObjectResult>(deleteUnusedOk);
            Assert.Null(await db.QuestionBank.AsNoTracking().FirstOrDefaultAsync(q => q.QuestionId == unusedQ.QuestionId));
        }
    }
}
