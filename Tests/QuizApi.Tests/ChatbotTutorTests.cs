using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using QuizApi.Controllers;
using QuizApi.Models;
using QuizApi.Services;
using QuizApi.Services.Tutor;
using Xunit;

namespace QuizApi.Tests
{
    internal sealed class FakeGroqTutorClient : IGroqTutorClient
    {
        public sealed record CapturedStreamCall(
            string SystemPrompt,
            List<ChatMessage> History,
            string UserMessage,
            int? MaxTokens,
            string? ImageDataUrl);

        public List<CapturedStreamCall> Calls { get; } = new();
        public List<string> ChunksToYield { get; set; } = new() { "Xin ", "chào!" };

        public async IAsyncEnumerable<string> StreamChatAsync(
            string systemPrompt,
            List<ChatMessage> history,
            string userMessage,
            int? maxTokens = null,
            string? imageDataUrl = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Calls.Add(new CapturedStreamCall(
                systemPrompt,
                history ?? new List<ChatMessage>(),
                userMessage,
                maxTokens,
                imageDataUrl));

            foreach (var chunk in ChunksToYield)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Yield();
                yield return chunk;
            }
        }
    }

    internal sealed class FakeWebHostEnvironment : IWebHostEnvironment
    {
        public string WebRootPath { get; set; } = string.Empty;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string ApplicationName { get; set; } = "QuizApi.Tests";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = string.Empty;
        public string EnvironmentName { get; set; } = "Development";
    }

    public class ChatbotTutorTests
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
                    ApprovedAt TEXT NULL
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
                    ExitCount INTEGER NOT NULL DEFAULT 0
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
                    CreatedAt TEXT NOT NULL
                );

                CREATE TABLE UserAnswers (
                    AnswerId INTEGER PRIMARY KEY AUTOINCREMENT,
                    ResultId INTEGER NOT NULL,
                    QuestionId INTEGER NOT NULL,
                    SelectedOption TEXT NULL,
                    IsCorrect INTEGER NOT NULL DEFAULT 0,
                    AnsweredAt TEXT NULL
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
                    AttemptCount INTEGER NOT NULL DEFAULT 0
                );

                CREATE TABLE ChatMessages (
                    MessageId INTEGER PRIMARY KEY AUTOINCREMENT,
                    Username TEXT NOT NULL,
                    UserMessage TEXT NOT NULL,
                    AiResponse TEXT NOT NULL,
                    SentAt TEXT NOT NULL,
                    Metadata TEXT NULL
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

        private static ChatbotController CreateController(
            QuizDbContext db,
            IGroqChatClient groqClient,
            int? userId,
            string? username,
            string role = "User",
            IGroqTutorClient? tutorClient = null,
            IWebHostEnvironment? webHostEnv = null,
            Stream? responseBody = null,
            string? jti = null)
        {
            var controller = new ChatbotController(
                groqClient,
                db,
                new FileParserService(),
                tutorClient,
                webHostEnv);

            var claims = new List<Claim>();
            if (userId.HasValue)
            {
                claims.Add(new Claim(ClaimTypes.NameIdentifier, userId.Value.ToString()));
            }
            if (!string.IsNullOrWhiteSpace(username))
            {
                claims.Add(new Claim(ClaimTypes.Name, username));
            }
            if (!string.IsNullOrWhiteSpace(jti))
            {
                claims.Add(new Claim(JwtRegisteredClaimNames.Jti, jti));
            }
            claims.Add(new Claim(ClaimTypes.Role, role));

            var identity = string.IsNullOrWhiteSpace(username) && !userId.HasValue
                ? new ClaimsIdentity()
                : new ClaimsIdentity(claims, "TestAuth");

            var httpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(identity)
            };
            if (responseBody != null)
            {
                httpContext.Response.Body = responseBody;
            }

            controller.ControllerContext = new ControllerContext
            {
                HttpContext = httpContext
            };
            return controller;
        }

        [Fact]
        public async Task Tutor_EmptyOrTooLongMessage_ReturnsBadRequest()
        {
            using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            var student = new User
            {
                Username = "student1",
                PasswordHash = "hash",
                FullName = "Student 1",
                Role = "User",
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            };
            db.Users.Add(student);
            await db.SaveChangesAsync();

            var groq = new FakeGroqChatClient();
            var controller = CreateController(db, groq, student.UserId, student.Username);

            var emptyResult = await controller.Tutor(new ChatRequest { Message = "   " });
            Assert.IsType<BadRequestObjectResult>(emptyResult);

            var tooLongResult = await controller.Tutor(new ChatRequest { Message = new string('a', 2001) });
            Assert.IsType<BadRequestObjectResult>(tooLongResult);
            Assert.Empty(groq.CapturedCalls);
        }

        [Fact]
        public async Task Tutor_MissingIdentity_ReturnsUnauthorized()
        {
            using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            var groq = new FakeGroqChatClient();
            var controller = CreateController(db, groq, null, null);

            var result = await controller.Tutor(new ChatRequest { Message = "Xin chào" });
            Assert.IsType<UnauthorizedObjectResult>(result);
            Assert.Empty(groq.CapturedCalls);
        }

        [Fact]
        public async Task Tutor_LegacySnapshotVersionZero_DoesNotReturn409AndAnalyzesLegacyWrongAnswers()
        {
            using var conn = CreateConnection();
            await using var db = CreateContext(conn);

            var student = new User
            {
                Username = "student_legacy",
                PasswordHash = "hash",
                FullName = "Student Legacy",
                Role = "User",
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            };
            db.Users.Add(student);
            await db.SaveChangesAsync();

            var exam = new Exam
            {
                Title = "Đề C# Legacy",
                Category = "C#",
                Level = "Sơ cấp",
                TimeLimit = 30,
                TotalScore = 10,
                Status = "Published",
                CreatedBy = "admin",
                CreatedAt = DateTime.UtcNow
            };
            db.Exams.Add(exam);

            var q1 = new QuestionBank
            {
                Category = "C#",
                Level = "Sơ cấp",
                Content = "Từ khóa khai báo hằng số trong C# là gì?",
                OptionA = "const",
                OptionB = "let",
                OptionC = "var",
                OptionD = "final",
                CorrectOption = "A",
                Explanation = "Dùng const cho hằng số biên dịch.",
                ScorePerQuestion = 1,
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            };
            db.QuestionBank.Add(q1);
            await db.SaveChangesAsync();

            var er = new ExamResult
            {
                ExamId = exam.ExamId,
                UserId = student.UserId,
                StartTime = DateTime.UtcNow.AddMinutes(-10),
                SubmitTime = DateTime.UtcNow,
                Score = 0,
                Status = "Submitted",
                SnapshotVersion = 0,
                ScoringVersion = "LEGACY"
            };
            db.ExamResults.Add(er);
            await db.SaveChangesAsync();

            db.UserAnswers.Add(new UserAnswer
            {
                ResultId = er.ResultId,
                QuestionId = q1.QuestionId,
                SelectedOption = "B",
                IsCorrect = false,
                AnsweredAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();

            var groq = new FakeGroqChatClient { ResponseToReturn = "Câu số 1 dùng `const` nhé!" };
            var controller = CreateController(db, groq, student.UserId, student.Username);

            var actionResult = await controller.Tutor(new ChatRequest { Message = "Giải thích giúp mình câu sai" });
            Assert.IsType<OkObjectResult>(actionResult);

            Assert.Single(groq.CapturedCalls);
            var sysPrompt = groq.CapturedCalls[0].SystemPrompt;
            Assert.Contains("Từ khóa khai báo hằng số trong C# là gì?", sysPrompt);
            Assert.Contains("Dùng const cho hằng số biên dịch.", sysPrompt);
        }

        [Fact]
        public async Task Tutor_SnapshotQuestions_IncludesBlankAndMissingUserAnswersAndNotesTruncation()
        {
            using var conn = CreateConnection();
            await using var db = CreateContext(conn);

            var student = new User
            {
                Username = "student_blank",
                PasswordHash = "hash",
                FullName = "Student Blank",
                Role = "User",
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            };
            db.Users.Add(student);
            await db.SaveChangesAsync();

            var exam = new Exam
            {
                Title = "Đề Toán Tổng Hợp",
                Category = "Toán",
                Level = "Trung cấp",
                TimeLimit = 30,
                TotalScore = 10,
                Status = "Published",
                CreatedBy = "admin",
                CreatedAt = DateTime.UtcNow
            };
            db.Exams.Add(exam);
            await db.SaveChangesAsync();

            var er = new ExamResult
            {
                ExamId = exam.ExamId,
                UserId = student.UserId,
                StartTime = DateTime.UtcNow.AddMinutes(-30),
                SubmitTime = DateTime.UtcNow,
                Score = 0,
                Status = "Expired",
                SnapshotVersion = 1,
                ScoringVersion = ScoringVersionHelper.Scale10V1,
                TotalQuestions = 10,
                CorrectAnswers = 0,
                Percentage = 0m
            };
            db.ExamResults.Add(er);
            await db.SaveChangesAsync();

            for (int i = 1; i <= 10; i++)
            {
                db.ExamSnapshotQuestions.Add(new ExamSnapshotQuestion
                {
                    ResultId = er.ResultId,
                    ExamId = exam.ExamId,
                    QuestionId = 100 + i,
                    QuestionContent = $"Câu hỏi Toán số {i}",
                    OptionA = "1",
                    OptionB = "2",
                    OptionC = "3",
                    OptionD = "4",
                    CorrectOption = "A",
                    QuestionOrder = i,
                    SnapshotVersion = 1,
                    CreatedAt = DateTime.UtcNow
                });
            }
            db.UserAnswers.Add(new UserAnswer
            {
                ResultId = er.ResultId,
                QuestionId = 101,
                SelectedOption = "B",
                IsCorrect = false,
                AnsweredAt = DateTime.UtcNow
            });
            db.UserAnswers.Add(new UserAnswer
            {
                ResultId = er.ResultId,
                QuestionId = 102,
                SelectedOption = "",
                IsCorrect = false,
                AnsweredAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();

            var groq = new FakeGroqChatClient { ResponseToReturn = "Mình sẽ hỗ trợ bạn từng câu nhé." };
            var controller = CreateController(db, groq, student.UserId, student.Username);

            var result = await controller.Tutor(new ChatRequest { Message = "Mình sai những câu nào?" });
            Assert.IsType<OkObjectResult>(result);

            var sysPrompt = groq.CapturedCalls[0].SystemPrompt;
            Assert.Contains("CÂU SỐ 1 [Làm SAI]:", sysPrompt);
            Assert.Contains("CÂU SỐ 2 [BỎ TRỐNG]:", sysPrompt);
            Assert.Contains("Bỏ trống (Chưa chọn)", sysPrompt);
            Assert.Contains("CÂU SỐ 8 [BỎ TRỐNG]:", sysPrompt);
            Assert.DoesNotContain("CÂU SỐ 9 [", sysPrompt);
            Assert.Contains("tổng cộng 10 câu làm sai/bỏ trống; còn 2 câu khác chưa liệt kê hết", sysPrompt);
        }

        [Fact]
        public async Task Tutor_TargetedResultIdAndQuestionOrderBeyondTop8_IncludesExactQuestion()
        {
            using var conn = CreateConnection();
            await using var db = CreateContext(conn);

            var student = new User
            {
                Username = "student_targeted",
                PasswordHash = "hash",
                FullName = "Student Targeted",
                Role = "User",
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            };
            db.Users.Add(student);

            var oldExam = new Exam
            {
                Title = "Đề C# Cũ",
                Category = "C#",
                Level = "Trung cấp",
                TimeLimit = 30,
                TotalScore = 10,
                Status = "Published",
                CreatedBy = "admin",
                CreatedAt = DateTime.UtcNow.AddDays(-2)
            };
            var newExam = new Exam
            {
                Title = "Đề SQL Mới",
                Category = "SQL",
                Level = "Sơ cấp",
                TimeLimit = 30,
                TotalScore = 10,
                Status = "Published",
                CreatedBy = "admin",
                CreatedAt = DateTime.UtcNow
            };
            db.Exams.AddRange(oldExam, newExam);
            await db.SaveChangesAsync();

            var oldResult = new ExamResult
            {
                ExamId = oldExam.ExamId,
                UserId = student.UserId,
                StartTime = DateTime.UtcNow.AddDays(-2),
                SubmitTime = DateTime.UtcNow.AddDays(-2).AddMinutes(10),
                Score = 2,
                Status = "Submitted",
                SnapshotVersion = 1,
                ScoringVersion = ScoringVersionHelper.Scale10V1,
                TotalQuestions = 12,
                CorrectAnswers = 2,
                Percentage = 16.67m
            };
            var newResult = new ExamResult
            {
                ExamId = newExam.ExamId,
                UserId = student.UserId,
                StartTime = DateTime.UtcNow.AddMinutes(-20),
                SubmitTime = DateTime.UtcNow.AddMinutes(-5),
                Score = 10,
                Status = "Submitted",
                SnapshotVersion = 1,
                ScoringVersion = ScoringVersionHelper.Scale10V1,
                TotalQuestions = 1,
                CorrectAnswers = 1,
                Percentage = 100m
            };
            db.ExamResults.AddRange(oldResult, newResult);
            await db.SaveChangesAsync();

            for (int i = 1; i <= 12; i++)
            {
                db.ExamSnapshotQuestions.Add(new ExamSnapshotQuestion
                {
                    ResultId = oldResult.ResultId,
                    ExamId = oldExam.ExamId,
                    QuestionId = 500 + i,
                    QuestionContent = $"Câu C# số {i}",
                    OptionA = "Đúng",
                    OptionB = "Sai",
                    CorrectOption = "A",
                    QuestionOrder = i,
                    SnapshotVersion = 1,
                    CreatedAt = DateTime.UtcNow
                });
                db.UserAnswers.Add(new UserAnswer
                {
                    ResultId = oldResult.ResultId,
                    QuestionId = 500 + i,
                    SelectedOption = i == 12 ? "A" : "B",
                    IsCorrect = i == 12,
                    AnsweredAt = DateTime.UtcNow
                });
            }
            db.ExamSnapshotQuestions.Add(new ExamSnapshotQuestion
            {
                ResultId = newResult.ResultId,
                ExamId = newExam.ExamId,
                QuestionId = 901,
                QuestionContent = "Câu SQL số 1",
                OptionA = "SELECT",
                OptionB = "UPDATE",
                CorrectOption = "A",
                QuestionOrder = 1,
                SnapshotVersion = 1,
                CreatedAt = DateTime.UtcNow
            });
            db.UserAnswers.Add(new UserAnswer
            {
                ResultId = newResult.ResultId,
                QuestionId = 901,
                SelectedOption = "A",
                IsCorrect = true,
                AnsweredAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();

            var groq = new FakeGroqChatClient { ResponseToReturn = "Câu số 12 giải thích như sau..." };
            var controller = CreateController(db, groq, student.UserId, student.Username);

            var res = await controller.Tutor(new ChatRequest
            {
                Message = "Giải thích giúp mình câu số 12",
                ResultId = oldResult.ResultId
            });
            Assert.IsType<OkObjectResult>(res);

            var sysPrompt = groq.CapturedCalls.Single().SystemPrompt;
            Assert.Contains($"[ĐỀ THI ĐANG XEM (ResultId={oldResult.ResultId}): ĐỀ C# CŨ | Tổng số câu: 12]", sysPrompt);
            Assert.Contains("CÂU SỐ 12 [Làm ĐÚNG]: \"Câu C# số 12\"", sysPrompt);
        }

        [Fact]
        public async Task Tutor_WeaknessProfileAndPracticePool_PopulatedFromWrongQuestionProgress()
        {
            using var conn = CreateConnection();
            await using var db = CreateContext(conn);

            var student = new User
            {
                Username = "student_weakness",
                PasswordHash = "hash",
                FullName = "Student Weakness",
                Role = "User",
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            };
            db.Users.Add(student);

            var sqlQuestion = new QuestionBank
            {
                Category = "SQL",
                Level = "Trung cấp",
                Content = "Lệnh nào xóa toàn bộ dòng trong bảng nhanh nhất?",
                OptionA = "DELETE",
                OptionB = "TRUNCATE",
                OptionC = "DROP",
                OptionD = "REMOVE",
                CorrectOption = "B",
                Explanation = "TRUNCATE giải phóng page dữ liệu nhanh hơn DELETE.",
                ScorePerQuestion = 1,
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            };
            db.QuestionBank.Add(sqlQuestion);
            await db.SaveChangesAsync();

            db.WrongQuestionProgress.Add(new WrongQuestionProgress
            {
                UserId = student.UserId,
                QuestionId = sqlQuestion.QuestionId,
                IsMastered = false,
                IsDismissed = false,
                LastMissedAt = DateTime.UtcNow,
                AttemptCount = 1
            });
            await db.SaveChangesAsync();

            var groq = new FakeGroqChatClient { ResponseToReturn = "Bạn hãy thử trả lời câu SQL này nhé!" };
            var controller = CreateController(db, groq, student.UserId, student.Username);

            var res = await controller.Tutor(new ChatRequest { Message = "Đố lại 1 câu SQL từng sai" });
            Assert.IsType<OkObjectResult>(res);

            var sysPrompt = groq.CapturedCalls.Single().SystemPrompt;
            Assert.Contains("SQL: 1 câu sai chưa thuộc", sysPrompt);
            Assert.Contains("Câu ôn tập 1 (Môn: SQL | Mức: Trung cấp):", sysPrompt);
            Assert.DoesNotContain($"PRACTICE_Q#{sqlQuestion.QuestionId}", sysPrompt);
            Assert.Contains("[ĐÃ ẨN ĐÁP ÁN & GIẢI THÍCH Ở LƯỢT ĐỐ LẠI]", sysPrompt);
            Assert.DoesNotContain("Đáp án đúng (GIẤU cho tới khi học viên trả lời): B", sysPrompt);
            Assert.DoesNotContain(sqlQuestion.Explanation!, sysPrompt);
            Assert.Contains("<current_turn_mode>", sysPrompt);

            // Lượt 2: khi học viên gửi câu trả lời, đáp án & giải thích được nạp lại để đối chiếu
            var answerRes = await controller.Tutor(new ChatRequest { Message = "Mình chọn B" });
            Assert.IsType<OkObjectResult>(answerRes);

            var answerSysPrompt = groq.CapturedCalls[1].SystemPrompt;
            Assert.Contains("Đáp án đúng (GIẤU cho tới khi học viên trả lời): B", answerSysPrompt);
            Assert.Contains(sqlQuestion.Explanation!, answerSysPrompt);
            Assert.DoesNotContain("<current_turn_mode>", answerSysPrompt);
        }

        [Fact]
        public async Task Tutor_TargetedQuestionWithLocalImage_SafelyResolvesDataUrlAndRejectsTraversal()
        {
            using var conn = CreateConnection();
            await using var db = CreateContext(conn);

            var tempRoot = Path.Combine(Path.GetTempPath(), $"quizchat_test_{Guid.NewGuid():N}");
            var imgDir = Path.Combine(tempRoot, "uploads", "question-images");
            Directory.CreateDirectory(imgDir);
            var imgPath = Path.Combine(imgDir, "diagram.png");
            await File.WriteAllBytesAsync(imgPath, new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });

            try
            {
                var student = new User
                {
                    Username = "student_vision",
                    PasswordHash = "hash",
                    FullName = "Student Vision",
                    Role = "User",
                    IsActive = true,
                    CreatedAt = DateTime.UtcNow
                };
                db.Users.Add(student);

                var exam = new Exam
                {
                    Title = "Đề Hình Học",
                    Category = "Toán",
                    Level = "Sơ cấp",
                    TimeLimit = 30,
                    TotalScore = 10,
                    Status = "Published",
                    CreatedBy = "admin",
                    CreatedAt = DateTime.UtcNow
                };
                db.Exams.Add(exam);
                await db.SaveChangesAsync();

                var er = new ExamResult
                {
                    ExamId = exam.ExamId,
                    UserId = student.UserId,
                    StartTime = DateTime.UtcNow.AddMinutes(-10),
                    SubmitTime = DateTime.UtcNow,
                    Score = 5,
                    Status = "Submitted",
                    SnapshotVersion = 1,
                    ScoringVersion = ScoringVersionHelper.Scale10V1,
                    TotalQuestions = 2,
                    CorrectAnswers = 1,
                    Percentage = 50m
                };
                db.ExamResults.Add(er);
                await db.SaveChangesAsync();

                db.ExamSnapshotQuestions.AddRange(
                    new ExamSnapshotQuestion
                    {
                        ResultId = er.ResultId,
                        ExamId = exam.ExamId,
                        QuestionId = 1,
                        QuestionContent = "Tính diện tích hình trong ảnh",
                        OptionA = "10",
                        OptionB = "20",
                        CorrectOption = "B",
                        QuestionOrder = 1,
                        ImageUrl = "/uploads/question-images/diagram.png",
                        SnapshotVersion = 1,
                        CreatedAt = DateTime.UtcNow
                    },
                    new ExamSnapshotQuestion
                    {
                        ResultId = er.ResultId,
                        ExamId = exam.ExamId,
                        QuestionId = 2,
                        QuestionContent = "Câu ảnh path traversal",
                        OptionA = "A",
                        OptionB = "B",
                        CorrectOption = "A",
                        QuestionOrder = 2,
                        ImageUrl = "../../etc/passwd.png",
                        SnapshotVersion = 1,
                        CreatedAt = DateTime.UtcNow
                    });
                await db.SaveChangesAsync();

                var fakeTutor = new FakeGroqTutorClient { ChunksToYield = new() { "Quan sát hình..." } };
                var env = new FakeWebHostEnvironment { WebRootPath = tempRoot };
                var controller = CreateController(
                    db,
                    new FakeGroqChatClient(),
                    student.UserId,
                    student.Username,
                    tutorClient: fakeTutor,
                    webHostEnv: env);

                var okRes = await controller.Tutor(new ChatRequest
                {
                    Message = "Giải thích câu số 1",
                    ResultId = er.ResultId,
                    QuestionOrder = 1
                });
                Assert.IsType<OkObjectResult>(okRes);
                Assert.Single(fakeTutor.Calls);
                Assert.StartsWith("data:image/png;base64,", fakeTutor.Calls[0].ImageDataUrl);

                // Path traversal / ảnh lỗi phải bị từ chối rõ ràng với 422 QUESTION_IMAGE_UNAVAILABLE (0 gọi LLM)
                var groqFallback = new FakeGroqChatClient { ResponseToReturn = "Không thấy ảnh." };
                var controllerTraversal = CreateController(
                    db,
                    groqFallback,
                    student.UserId,
                    student.Username,
                    tutorClient: fakeTutor,
                    webHostEnv: env);

                var res2 = await controllerTraversal.Tutor(new ChatRequest
                {
                    Message = "Giải thích câu số 2",
                    ResultId = er.ResultId,
                    QuestionOrder = 2
                });
                var objRes2 = Assert.IsType<ObjectResult>(res2);
                Assert.Equal(StatusCodes.Status422UnprocessableEntity, objRes2.StatusCode);
                var payloadJson = JsonSerializer.Serialize(objRes2.Value);
                Assert.Contains(WrongQuestionService.QuestionImageUnavailableCode, payloadJson);
                Assert.Single(fakeTutor.Calls); // không gọi Vision thêm lần nữa
                Assert.Empty(groqFallback.CapturedCalls); // không gọi LLM text fallback khi ảnh lỗi
            }
            finally
            {
                if (Directory.Exists(tempRoot))
                {
                    Directory.Delete(tempRoot, recursive: true);
                }
            }
        }

        [Fact]
        public async Task Tutor_SeparatesHistoryFromAdminAskAndUsesConsistentCardRules()
        {
            using var conn = CreateConnection();
            await using var db = CreateContext(conn);

            var adminUser = new User
            {
                Username = "admin_dual",
                PasswordHash = "hash",
                FullName = "Admin Dual",
                Role = "Admin",
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            };
            db.Users.Add(adminUser);

            var completedExam = new Exam
            {
                Title = "Đề C# | Phần 1",
                Category = "C#",
                Level = "Sơ cấp",
                TimeLimit = 30,
                TotalScore = 10,
                Status = "Published",
                CreatedBy = "admin",
                CreatedAt = DateTime.UtcNow
            };
            var inProgressExam = new Exam
            {
                Title = "Đề SQL Đang Thi",
                Category = "SQL",
                Level = "Trung cấp",
                TimeLimit = 30,
                TotalScore = 10,
                Status = "Published",
                CreatedBy = "admin",
                CreatedAt = DateTime.UtcNow
            };
            var unattemptedExam = new Exam
            {
                Title = "Đề Toán Mới",
                Category = "Toán",
                Level = "Sơ cấp",
                TimeLimit = 30,
                TotalScore = 10,
                Status = "Published",
                CreatedBy = "admin",
                CreatedAt = DateTime.UtcNow
            };
            db.Exams.AddRange(completedExam, inProgressExam, unattemptedExam);
            await db.SaveChangesAsync();

            db.ExamResults.Add(new ExamResult
            {
                ExamId = completedExam.ExamId,
                UserId = adminUser.UserId,
                StartTime = DateTime.UtcNow.AddHours(-1),
                SubmitTime = DateTime.UtcNow.AddMinutes(-30),
                Score = 8,
                Status = "Submitted",
                SnapshotVersion = 1,
                ScoringVersion = ScoringVersionHelper.Scale10V1,
                TotalQuestions = 10,
                CorrectAnswers = 8,
                Percentage = 80m
            });
            db.ExamResults.Add(new ExamResult
            {
                ExamId = inProgressExam.ExamId,
                UserId = adminUser.UserId,
                StartTime = DateTime.UtcNow.AddMinutes(-5),
                Status = "In_Progress",
                SnapshotVersion = 1,
                ScoringVersion = ScoringVersionHelper.Scale10V1
            });

            db.ChatMessages.Add(new ChatMessage
            {
                Username = adminUser.Username,
                UserMessage = "Tạo đề C# 10 câu",
                AiResponse = "{\"intent\":\"create_exam\"}",
                SentAt = DateTime.UtcNow.AddMinutes(-10),
                Metadata = "{\"intent\":\"create_exam\"}"
            });
            db.ChatMessages.Add(new ChatMessage
            {
                Username = adminUser.Username,
                UserMessage = "Chào gia sư",
                AiResponse = "Chào bạn!",
                SentAt = DateTime.UtcNow.AddMinutes(-5),
                Metadata = ChatbotController.TutorChatMetadata
            });
            await db.SaveChangesAsync();

            var groq = new FakeGroqChatClient { ResponseToReturn = $"[CARD_EXAM|{unattemptedExam.ExamId}|Đề Toán Mới|Toán]" };
            var controller = CreateController(db, groq, adminUser.UserId, adminUser.Username, "Admin");

            var result = await controller.Tutor(new ChatRequest { Message = "Gợi ý đề thi cho mình" });
            Assert.IsType<OkObjectResult>(result);

            var call = groq.CapturedCalls.Single();
            Assert.Single(call.History);
            Assert.Equal("Chào gia sư", call.History[0].UserMessage);

            Assert.Contains($"[CARD_EXAM|{unattemptedExam.ExamId}|Đề Toán Mới|Toán]", call.SystemPrompt);
            Assert.DoesNotContain("[ĐỀ THI ĐANG LÀM DỞ]", call.SystemPrompt);
            Assert.DoesNotContain($"[CARD_EXAM|{inProgressExam.ExamId}|Đề SQL Đang Thi|SQL]", call.SystemPrompt);
            Assert.Contains("Đề C# / Phần 1", call.SystemPrompt);
            Assert.DoesNotContain("Ví dụ: [Tên đề thi](/user/exams?examId=1)", call.SystemPrompt);

            var savedTutorMsg = await db.ChatMessages
                .OrderByDescending(m => m.MessageId)
                .FirstAsync();
            Assert.NotNull(savedTutorMsg.ConversationId);
            var expectedPrefix = QuizApi.Services.Tutor.TutorConversationService.BuildSessionPrefix(savedTutorMsg.ConversationId!.Value);
            Assert.True(QuizApi.Services.Tutor.TutorMessageMetadata.IsInSession(savedTutorMsg.Metadata, expectedPrefix));
            Assert.True(QuizApi.Services.Tutor.TutorMessageMetadata.ParseOrLegacy(savedTutorMsg.Metadata, expectedPrefix).IsComplete);
        }

        [Fact]
        public async Task GetTutorHistory_ReturnsOrderedTutorMessagesOnly()
        {
            using var conn = CreateConnection();
            await using var db = CreateContext(conn);

            var student = new User
            {
                Username = "student_hist",
                PasswordHash = "hash",
                FullName = "Student Hist",
                Role = "User",
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            };
            db.Users.Add(student);
            await db.SaveChangesAsync();

            db.ChatMessages.AddRange(
                new ChatMessage
                {
                    Username = "student_hist",
                    UserMessage = "Tạo đề C#",
                    AiResponse = "Admin draft",
                    SentAt = DateTime.UtcNow.AddMinutes(-10),
                    Metadata = "{\"intent\":\"create_exam\"}"
                },
                new ChatMessage
                {
                    Username = "student_hist",
                    UserMessage = "Câu hỏi 1",
                    AiResponse = "Trả lời 1",
                    SentAt = DateTime.UtcNow.AddMinutes(-5),
                    Metadata = ChatbotController.TutorChatMetadata
                },
                new ChatMessage
                {
                    Username = "student_hist",
                    UserMessage = "Câu hỏi 2",
                    AiResponse = "Trả lời 2",
                    SentAt = DateTime.UtcNow.AddMinutes(-1),
                    Metadata = ChatbotController.TutorChatMetadata
                });
            await db.SaveChangesAsync();

            var controller = CreateController(db, new FakeGroqChatClient(), student.UserId, student.Username);
            var actionResult = await controller.GetTutorHistory();
            var ok = Assert.IsType<OkObjectResult>(actionResult);

            var json = JsonSerializer.Serialize(ok.Value);
            using var doc = JsonDocument.Parse(json);
            var msgs = doc.RootElement.GetProperty("messages");
            Assert.Equal(4, msgs.GetArrayLength());
            Assert.Equal("user", msgs[0].GetProperty("role").GetString());
            Assert.Equal("Câu hỏi 1", msgs[0].GetProperty("text").GetString());
            Assert.Equal("ai", msgs[1].GetProperty("role").GetString());
            Assert.Equal("Trả lời 1", msgs[1].GetProperty("text").GetString());
            Assert.Equal("Câu hỏi 2", msgs[2].GetProperty("text").GetString());
            Assert.Equal("Trả lời 2", msgs[3].GetProperty("text").GetString());
        }

        [Fact]
        public async Task TutorStream_StreamsSseDeltasAndSavesHistory()
        {
            using var conn = CreateConnection();
            await using var db = CreateContext(conn);

            var student = new User
            {
                Username = "student_stream",
                PasswordHash = "hash",
                FullName = "Student Stream",
                Role = "User",
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            };
            db.Users.Add(student);
            await db.SaveChangesAsync();

            using var bodyStream = new MemoryStream();
            var fakeTutor = new FakeGroqTutorClient
            {
                ChunksToYield = new List<string> { "Xin ", "chào ", "bạn!" }
            };
            var controller = CreateController(
                db,
                new FakeGroqChatClient(),
                student.UserId,
                student.Username,
                tutorClient: fakeTutor,
                responseBody: bodyStream);

            await controller.TutorStream(new ChatRequest { Message = "Chào AI" });

            Assert.Equal(StatusCodes.Status200OK, controller.Response.StatusCode);
            Assert.StartsWith("text/event-stream", controller.Response.ContentType);

            bodyStream.Position = 0;
            var rawSse = new StreamReader(bodyStream, Encoding.UTF8).ReadToEnd();
            Assert.Contains("\"type\":\"delta\",\"content\":\"Xin \"", rawSse);
            Assert.Contains("\"type\":\"delta\",\"content\":\"chào \"", rawSse);
            Assert.Contains("\"type\":\"delta\",\"content\":\"bạn!\"", rawSse);
            Assert.Contains("\"type\":\"done\",\"message\":\"Xin chào bạn!\"", rawSse);

            var saved = await db.ChatMessages.SingleAsync();
            Assert.Equal("Chào AI", saved.UserMessage);
            Assert.Equal("Xin chào bạn!", saved.AiResponse);
            Assert.NotNull(saved.ConversationId);
            var expectedPrefix = QuizApi.Services.Tutor.TutorConversationService.BuildSessionPrefix(saved.ConversationId!.Value);
            Assert.True(QuizApi.Services.Tutor.TutorMessageMetadata.IsInSession(saved.Metadata, expectedPrefix));
            Assert.True(QuizApi.Services.Tutor.TutorMessageMetadata.ParseOrLegacy(saved.Metadata, expectedPrefix).IsComplete);
        }

        [Fact]
        public async Task ClearHistory_WithTutorScope_DeletesOnlyTutorMessages()
        {
            using var conn = CreateConnection();
            await using var db = CreateContext(conn);

            var adminUser = new User
            {
                Username = "admin_user",
                PasswordHash = "hash",
                FullName = "Admin User",
                Role = "Admin",
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            };
            db.Users.Add(adminUser);
            await db.SaveChangesAsync();

            db.ChatMessages.AddRange(
                new ChatMessage
                {
                    Username = "admin_user",
                    UserMessage = "Tạo đề SQL",
                    AiResponse = "OK",
                    SentAt = DateTime.UtcNow.AddMinutes(-5),
                    Metadata = "{\"intent\":\"create_exam\"}"
                },
                new ChatMessage
                {
                    Username = "admin_user",
                    UserMessage = "Hỏi gia sư",
                    AiResponse = "Chào bạn",
                    SentAt = DateTime.UtcNow,
                    Metadata = ChatbotController.TutorChatMetadata
                });
            await db.SaveChangesAsync();

            var controller = CreateController(db, new FakeGroqChatClient(), adminUser.UserId, adminUser.Username, "Admin");
            var res = await controller.ClearHistory("tutor");
            Assert.IsType<OkObjectResult>(res);

            var remaining = await db.ChatMessages.ToListAsync();
            Assert.Single(remaining);
            Assert.Equal("Tạo đề SQL", remaining[0].UserMessage);
        }

        [Fact]
        public async Task TutorSession_PersistsAcrossNewLoginJti_ByUserId()
        {
            using var conn = CreateConnection();
            await using var db = CreateContext(conn);

            var student = new User
            {
                Username = "student_relogin",
                PasswordHash = "hash",
                FullName = "Student Relogin",
                Role = "User",
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            };
            db.Users.Add(student);
            await db.SaveChangesAsync();

            // Login session 1 (jti-1): học viên chat với Gia sư AI
            var groq1 = new FakeGroqChatClient { ResponseToReturn = "Trả lời phiên 1" };
            var ctrlSession1 = CreateController(db, groq1, student.UserId, student.Username, jti: "login-jti-1");
            Assert.IsType<OkObjectResult>(await ctrlSession1.Tutor(new ChatRequest { Message = "Câu hỏi phiên 1" }));

            var hist1Res = Assert.IsType<OkObjectResult>(await ctrlSession1.GetTutorHistory());
            using (var doc1 = JsonDocument.Parse(JsonSerializer.Serialize(hist1Res.Value)))
            {
                Assert.Equal(2, doc1.RootElement.GetProperty("messages").GetArrayLength());
            }

            // Login session 2 (cùng UserId đăng nhập lại với JWT jti mới): VẪN GIỮ NGUYÊN lịch sử & ngữ cảnh LLM
            var groq2 = new FakeGroqChatClient { ResponseToReturn = "Trả lời phiên 2" };
            var ctrlSession2 = CreateController(db, groq2, student.UserId, student.Username, jti: "login-jti-2");

            var hist2BeforeRes = Assert.IsType<OkObjectResult>(await ctrlSession2.GetTutorHistory());
            using (var doc2Before = JsonDocument.Parse(JsonSerializer.Serialize(hist2BeforeRes.Value)))
            {
                Assert.Equal(2, doc2Before.RootElement.GetProperty("messages").GetArrayLength());
            }

            Assert.IsType<OkObjectResult>(await ctrlSession2.Tutor(new ChatRequest { Message = "Câu hỏi phiên 2" }));
            Assert.Single(groq2.CapturedCalls.Single().History);
            Assert.Equal("Câu hỏi phiên 1", groq2.CapturedCalls.Single().History[0].UserMessage);

            // ClearHistory("tutor") xóa hội thoại hiện hành của UserId
            Assert.IsType<OkObjectResult>(await ctrlSession2.ClearHistory("tutor"));
            var hist2AfterClearRes = Assert.IsType<OkObjectResult>(await ctrlSession2.GetTutorHistory());
            using (var doc2After = JsonDocument.Parse(JsonSerializer.Serialize(hist2AfterClearRes.Value)))
            {
                Assert.Equal(0, doc2After.RootElement.GetProperty("messages").GetArrayLength());
            }
            Assert.Empty(await db.ChatMessages.ToListAsync());
        }

        [Fact]
        public async Task Tutor_AndStream_AndHistory_SanitizeInternalTagsWithoutBreakingCards()
        {
            using var conn = CreateConnection();
            await using var db = CreateContext(conn);

            var student = new User
            {
                Username = "student_sanitize",
                PasswordHash = "hash",
                FullName = "Student Sanitize",
                Role = "User",
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            };
            db.Users.Add(student);
            await db.SaveChangesAsync();

            // 1. Kiểm tra SanitizeTutorOutput trực tiếp với nhiều thẻ nội bộ & giữ nguyên thẻ CARD_EXAM / CARD_RESULT
            var rawMixed = "Bạn có thể luyện lại câu này trong kho flashcard [PRACTICE_Q#131].\n" +
                           "Theo [NGUỒN_GIẢNG_BÀI]: đáp án là A [ResultId=99] ([PRACTICE_Q#131 | Môn: C# | Mức: Cao cấp]).\n" +
                           "<student_memory>Nhớ ôn kỹ nhé!</student_memory>\n" +
                           "[CARD_EXAM|5|Đề C# Trung cấp|C#]\n" +
                           "[CARD_RESULT|12|Đề SQL|SQL]";
            var cleaned = ChatbotController.SanitizeTutorOutput(rawMixed);
            Assert.DoesNotContain("PRACTICE_Q", cleaned);
            Assert.DoesNotContain("NGUỒN_GIẢNG_BÀI", cleaned);
            Assert.DoesNotContain("ResultId=", cleaned);
            Assert.DoesNotContain("student_memory", cleaned);
            Assert.Contains("Bạn có thể luyện lại câu này trong kho flashcard.", cleaned);
            Assert.Contains("Theo đáp án là A.", cleaned);
            Assert.Contains("Nhớ ôn kỹ nhé!", cleaned);
            Assert.Contains("[CARD_EXAM|5|Đề C# Trung cấp|C#]", cleaned);
            Assert.Contains("[CARD_RESULT|12|Đề SQL|SQL]", cleaned);

            // 2. TutorStream: thẻ [PRACTICE_Q#131] bị tách ngang nhiều chunk SSE -> không lọt ra delta, done hay DB
            using var bodyStream = new MemoryStream();
            var fakeTutor = new FakeGroqTutorClient
            {
                ChunksToYield = new List<string>
                {
                    "Bạn có thể luyện lại câu này trong kho flashcard ",
                    "[PRAC",
                    "TICE_Q#",
                    "131]",
                    " nhé!\n",
                    "[CARD_EXAM|7|Đề C#|C#]"
                }
            };
            var streamCtrl = CreateController(
                db,
                new FakeGroqChatClient(),
                student.UserId,
                student.Username,
                tutorClient: fakeTutor,
                responseBody: bodyStream);

            await streamCtrl.TutorStream(new ChatRequest { Message = "Ôn lại câu sai" });
            bodyStream.Position = 0;
            var rawSse = new StreamReader(bodyStream, Encoding.UTF8).ReadToEnd();
            Assert.DoesNotContain("PRACTICE_Q", rawSse);
            Assert.DoesNotContain("#131", rawSse);
            Assert.Contains("[CARD_EXAM|7|Đề C#|C#]", rawSse);

            var savedStream = await db.ChatMessages.SingleAsync();
            Assert.DoesNotContain("PRACTICE_Q", savedStream.AiResponse);
            Assert.Equal("Bạn có thể luyện lại câu này trong kho flashcard nhé!\n[CARD_EXAM|7|Đề C#|C#]", savedStream.AiResponse);

            // 3. GetTutorHistory: tự làm sạch cả bản ghi cũ từng lỡ lưu thẻ nội bộ trong DB
            db.ChatMessages.Add(new ChatMessage
            {
                Username = student.Username,
                UserMessage = "Câu cũ",
                AiResponse = "Luyện lại trong flashcard [PRACTICE_Q#131] nhé!",
                SentAt = DateTime.UtcNow.AddSeconds(1),
                Metadata = ChatbotController.TutorChatMetadata
            });
            await db.SaveChangesAsync();

            var histCtrl = CreateController(db, new FakeGroqChatClient(), student.UserId, student.Username);
            var histRes = Assert.IsType<OkObjectResult>(await histCtrl.GetTutorHistory());
            using var histDoc = JsonDocument.Parse(JsonSerializer.Serialize(histRes.Value));
            var lastAiText = histDoc.RootElement.GetProperty("messages").EnumerateArray().Last().GetProperty("text").GetString();
            Assert.Equal("Luyện lại trong flashcard nhé!", lastAiText);
        }

        [Fact]
        public void IsFlashcardQuizRequest_DistinguishesQuizRequestsFromAnswersAndExplanations()
        {
            Assert.True(ChatbotController.IsFlashcardQuizRequest("Đố lại 1 câu từng sai"));
            Assert.True(ChatbotController.IsFlashcardQuizRequest("Đố lại 1 câu C# từng sai"));
            Assert.True(ChatbotController.IsFlashcardQuizRequest("Đố lại câu số 3"));
            Assert.True(ChatbotController.IsFlashcardQuizRequest("Luyện tập 1 câu flashcard đi"));

            Assert.False(ChatbotController.IsFlashcardQuizRequest("B"));
            Assert.False(ChatbotController.IsFlashcardQuizRequest("Mình chọn B"));
            Assert.False(ChatbotController.IsFlashcardQuizRequest("Đáp án đúng là B phải không?"));
            Assert.False(ChatbotController.IsFlashcardQuizRequest("Giải thích các câu sai ở bài này"));
            Assert.False(ChatbotController.IsFlashcardQuizRequest("Giải thích câu số 3 giúp mình"));
            Assert.False(ChatbotController.IsFlashcardQuizRequest("Phân tích bài thi này giúp mình"));
        }

        [Fact]
        public async Task Tutor_FlashcardQuizTurn_StripsLeakedAnswerAndExplanationInBothNonStreamAndStream()
        {
            using var conn = CreateConnection();
            await using var db = CreateContext(conn);

            var student = new User
            {
                Username = "student_quiz_guard",
                PasswordHash = "hash",
                FullName = "Student Guard",
                Role = "User",
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            };
            db.Users.Add(student);

            var sqlQuestion = new QuestionBank
            {
                Category = "SQL",
                Level = "Trung cấp",
                Content = "Khi bạn viết COUNT(*) và COUNT(column) trong một truy vấn, sự khác biệt chính là gì?",
                OptionA = "COUNT(*) và COUNT(column) đều đếm tất cả dòng, kể cả NULL.",
                OptionB = "COUNT(column) bỏ qua các giá trị NULL trong cột, còn COUNT(*) đếm tất cả.",
                OptionC = "COUNT(*) chỉ đếm các dòng có NULL, còn COUNT(column) đếm tất cả.",
                OptionD = "COUNT(*) và COUNT(column) đều bỏ qua NULL.",
                CorrectOption = "B",
                Explanation = "COUNT(*) đếm tất cả dòng; COUNT(column) bỏ qua NULL.",
                ScorePerQuestion = 1,
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            };
            db.QuestionBank.Add(sqlQuestion);
            await db.SaveChangesAsync();

            db.WrongQuestionProgress.Add(new WrongQuestionProgress
            {
                UserId = student.UserId,
                QuestionId = sqlQuestion.QuestionId,
                IsMastered = false,
                IsDismissed = false,
                LastMissedAt = DateTime.UtcNow,
                AttemptCount = 1
            });
            await db.SaveChangesAsync();

            var leakedModelOutput =
                "Đố lại câu số 3 – Flashcard\n\n" +
                "> **Nội dung**\n" +
                "> Khi bạn viết `COUNT(*)` và `COUNT(column)` trong một truy vấn, sự khác biệt chính là gì?\n\n" +
                "- **A.** `COUNT(*)` và `COUNT(column)` đều đếm tất cả dòng, kể cả `NULL`.\n" +
                "- **B.** `COUNT(column)` bỏ qua các giá trị `NULL` trong cột, còn `COUNT(*)` đếm tất cả.\n" +
                "- **C.** `COUNT(*)` chỉ đếm các dòng có `NULL`, còn `COUNT(column)` đếm tất cả.\n" +
                "- **D.** `COUNT(*)` và `COUNT(column)` đều bỏ qua `NULL`.\n\n" +
                "> **Đáp án đúng: B**\n\n" +
                "> **Giải thích ngắn gọn**\n" +
                "> - `COUNT(*)` đếm **tất cả** dòng trong nhóm.\n" +
                "> - `COUNT(column)` bỏ qua `NULL`.\n\n" +
                "Bạn thử trả lời rồi mình sẽ xem!";

            // 1. Non-streaming Tutor endpoint
            var groq = new FakeGroqChatClient { ResponseToReturn = leakedModelOutput };
            var controller = CreateController(db, groq, student.UserId, student.Username);
            var res = Assert.IsType<OkObjectResult>(
                await controller.Tutor(new ChatRequest { Message = "Đố lại 1 câu từng sai" }));

            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(res.Value));
            var nonStreamMsg = doc.RootElement.GetProperty("message").GetString() ?? string.Empty;
            Assert.Contains("COUNT(*)", nonStreamMsg);
            Assert.Contains("- **B.**", nonStreamMsg);
            Assert.DoesNotContain("Đáp án đúng", nonStreamMsg);
            Assert.DoesNotContain("Giải thích ngắn gọn", nonStreamMsg);
            Assert.Contains("Bạn thử trả lời rồi mình sẽ xem!", nonStreamMsg);

            // 2. Streaming TutorStream endpoint (chunks split mid-line)
            using var bodyStream = new MemoryStream();
            var fakeTutor = new FakeGroqTutorClient
            {
                ChunksToYield = new List<string>
                {
                    "Đố lại câu số 3 – Flashcard\n\n",
                    "Khi bạn viết `COUNT(*)` và `COUNT(column)` trong một truy vấn, sự khác biệt chính là gì?\n\n",
                    "- **A.** A text\n- **B.** B text\n- **C.** C text\n- **D.** D text\n\n",
                    "> [!NOTE]\n> **Đáp án",
                    " đúng: B**\n\n",
                    "<details><summary>Giải thích</summary>\nChi tiết ở đây\n</details>\n\n",
                    "Bạn thử trả lời rồi mình sẽ xem!"
                }
            };
            var streamCtrl = CreateController(
                db,
                new FakeGroqChatClient(),
                student.UserId,
                student.Username,
                tutorClient: fakeTutor,
                responseBody: bodyStream);

            await streamCtrl.TutorStream(new ChatRequest { Message = "Đố lại 1 câu SQL từng sai" });
            bodyStream.Position = 0;
            var rawSse = new StreamReader(bodyStream, Encoding.UTF8).ReadToEnd();
            Assert.DoesNotContain("Đáp án đúng", rawSse);
            Assert.DoesNotContain("Chi tiết ở đây", rawSse);
            Assert.Contains("- **B.** B text", rawSse);
            Assert.Contains("Bạn thử trả lời rồi mình sẽ xem!", rawSse);

            // 3. Normal explain turn must NOT strip answer or explanation
            var explainOut = ChatbotController.SanitizeTutorOutput(leakedModelOutput, hideQuizAnswers: false);
            Assert.Contains("Đáp án đúng: B", explainOut);
            Assert.Contains("Giải thích ngắn gọn", explainOut);
        }

        [Fact]
        public async Task Tutor_ExamAnalysisWithPartiallyOmittedQuestions_IncludesExactCorrectAndBlankCountsAndCleansDanglingTags()
        {
            using var conn = CreateConnection();
            await using var db = CreateContext(conn);

            var student = new User
            {
                Username = "user01",
                PasswordHash = "hash",
                FullName = "User 01",
                Role = "User",
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            };
            db.Users.Add(student);

            var exam = new Exam
            {
                Title = "Đề thi tổng hợp SQL",
                Category = "SQL",
                Level = "Trung cấp",
                TimeLimit = 30,
                TotalScore = 10,
                Status = "Published",
                CreatedBy = "admin",
                CreatedAt = DateTime.UtcNow
            };
            db.Exams.Add(exam);
            await db.SaveChangesAsync();

            var result = new ExamResult
            {
                ExamId = exam.ExamId,
                UserId = student.UserId,
                StartTime = DateTime.UtcNow.AddMinutes(-10),
                SubmitTime = DateTime.UtcNow,
                Score = 0.67,
                Status = "Submitted",
                SnapshotVersion = 1,
                ScoringVersion = ScoringVersionHelper.Scale10V1,
                TotalQuestions = 15,
                CorrectAnswers = 1,
                Percentage = 6.67m
            };
            db.ExamResults.Add(result);
            await db.SaveChangesAsync();

            var questions = Enumerable.Range(1, 15).Select(i => new QuestionBank
            {
                Category = "SQL",
                Level = "Trung cấp",
                Content = $"Câu hỏi SQL số {i}",
                OptionA = "A",
                OptionB = "B",
                OptionC = "C",
                OptionD = "D",
                CorrectOption = "A",
                ScorePerQuestion = 1,
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            }).ToList();
            db.QuestionBank.AddRange(questions);
            await db.SaveChangesAsync();

            for (int i = 0; i < 15; i++)
            {
                db.ExamSnapshotQuestions.Add(new ExamSnapshotQuestion
                {
                    ResultId = result.ResultId,
                    ExamId = exam.ExamId,
                    QuestionId = questions[i].QuestionId,
                    QuestionContent = questions[i].Content,
                    OptionA = "A",
                    OptionB = "B",
                    OptionC = "C",
                    OptionD = "D",
                    CorrectOption = "A",
                    QuestionOrder = i + 1,
                    SnapshotVersion = 1,
                    CreatedAt = DateTime.UtcNow
                });
            }

            // Chỉ câu 1 làm đúng; 14 câu còn lại bỏ trống
            db.UserAnswers.Add(new UserAnswer
            {
                ResultId = result.ResultId,
                QuestionId = questions[0].QuestionId,
                SelectedOption = "A",
                IsCorrect = true,
                AnsweredAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();

            var groq = new FakeGroqChatClient
            {
                ResponseToReturn =
                    "**Câu sai / bỏ trống** (các câu đã được liệt kê trong <student_memory>)\n" +
                    "Kiểm tra lại (ngữ cảnh trong <student_memory>)"
            };
            var controller = CreateController(db, groq, student.UserId, student.Username);

            var res = Assert.IsType<OkObjectResult>(await controller.Tutor(new ChatRequest
            {
                Message = "Phân tích bài thi này giúp mình",
                ResultId = result.ResultId
            }));

            var sysPrompt = groq.CapturedCalls.Single().SystemPrompt;
            Assert.Contains("Đúng: 1/15 câu", sysPrompt);
            Assert.Contains("Tổng số câu: 15 | Làm ĐÚNG: 1/15 (Câu 1) | Làm SAI: 0 (Không có) | BỎ TRỐNG: 14 (Câu 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15)", sysPrompt);
            Assert.Contains("cụ thể các câu chưa in chi tiết là: Câu 10, 11, 12, 13, 14, 15", sysPrompt);

            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(res.Value));
            var aiMsg = doc.RootElement.GetProperty("message").GetString() ?? string.Empty;
            Assert.DoesNotContain("student_memory", aiMsg);
            Assert.DoesNotContain("trong)", aiMsg);
            Assert.Contains("(các câu đã được liệt kê)", aiMsg);
            Assert.Contains("(ngữ cảnh)", aiMsg);
        }

        [Fact]
        public async Task Tutor_AttachedQuestionIdAfterDifferentQuestionInHistory_AnchorsPromptAndLlmUserMessageWithoutPollutingStoredMessage()
        {
            using var conn = CreateConnection();
            await using var db = CreateContext(conn);

            var student = new User
            {
                Username = "student_attached_ctx",
                PasswordHash = "hash",
                FullName = "Student Attached Context",
                Role = "User",
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            };
            db.Users.Add(student);

            var exam = new Exam
            {
                Title = "Đề SQL Tổng Hợp",
                Category = "SQL",
                Level = "Trung cấp",
                TimeLimit = 30,
                TotalScore = 10,
                Status = "Published",
                CreatedBy = "admin",
                CreatedAt = DateTime.UtcNow
            };
            db.Exams.Add(exam);
            await db.SaveChangesAsync();

            var result = new ExamResult
            {
                ExamId = exam.ExamId,
                UserId = student.UserId,
                StartTime = DateTime.UtcNow.AddMinutes(-20),
                SubmitTime = DateTime.UtcNow.AddMinutes(-5),
                Score = 0,
                Status = "Submitted",
                SnapshotVersion = 1,
                ScoringVersion = ScoringVersionHelper.Scale10V1,
                TotalQuestions = 2,
                CorrectAnswers = 0,
                Percentage = 0m
            };
            db.ExamResults.Add(result);
            await db.SaveChangesAsync();

            const string whereQuestionContent = "Trong câu lệnh SELECT, mệnh đề nào dùng để lọc các dòng thỏa mãn điều kiện trước khi sắp xếp hoặc gom nhóm?";
            const string fkQuestionContent = "Tác dụng chính của ràng buộc khóa ngoại (Foreign Key) giữa ExamQuestions(QuestionId) và QuestionBank(QuestionId) là gì?";

            db.ExamSnapshotQuestions.AddRange(
                new ExamSnapshotQuestion
                {
                    ResultId = result.ResultId,
                    ExamId = exam.ExamId,
                    QuestionId = 20,
                    QuestionContent = whereQuestionContent,
                    OptionA = "ORDER BY",
                    OptionB = "WHERE",
                    OptionC = "HAVING",
                    OptionD = "GROUP BY",
                    CorrectOption = "B",
                    Explanation = "WHERE lọc dòng trước khi gom nhóm và sắp xếp.",
                    QuestionOrder = 2,
                    SnapshotVersion = 1,
                    CreatedAt = DateTime.UtcNow
                },
                new ExamSnapshotQuestion
                {
                    ResultId = result.ResultId,
                    ExamId = exam.ExamId,
                    QuestionId = 56,
                    QuestionContent = fkQuestionContent,
                    OptionA = "Đảm bảo toàn vẹn tham chiếu giữa hai bảng",
                    OptionB = "Tự động mã hóa dữ liệu",
                    OptionC = "Tăng tốc mọi câu truy vấn SELECT",
                    OptionD = "Cho phép chèn QuestionId không tồn tại",
                    CorrectOption = "A",
                    Explanation = "Khóa ngoại đảm bảo mỗi QuestionId trong ExamQuestions phải tồn tại trong QuestionBank.",
                    QuestionOrder = 5,
                    SnapshotVersion = 1,
                    CreatedAt = DateTime.UtcNow
                });
            db.UserAnswers.AddRange(
                new UserAnswer
                {
                    ResultId = result.ResultId,
                    QuestionId = 20,
                    SelectedOption = "C",
                    IsCorrect = false,
                    AnsweredAt = DateTime.UtcNow
                },
                new UserAnswer
                {
                    ResultId = result.ResultId,
                    QuestionId = 56,
                    SelectedOption = "B",
                    IsCorrect = false,
                    AnsweredAt = DateTime.UtcNow
                });
            await db.SaveChangesAsync();

            var groq = new FakeGroqChatClient
            {
                ResponseToReturn = "Đáp án đúng là WHERE vì WHERE lọc dòng trước GROUP BY và ORDER BY."
            };
            var controller = CreateController(db, groq, student.UserId, student.Username);

            // Lượt 1: Giải thích câu số 2 (SELECT / WHERE)
            var turn1Res = Assert.IsType<OkObjectResult>(await controller.Tutor(new ChatRequest
            {
                Message = "Giải thích chi tiết giúp mình câu số 2 trong bài thi này.",
                ResultId = result.ResultId,
                QuestionOrder = 2,
                QuestionId = 20
            }));
            using var turn1Doc = JsonDocument.Parse(JsonSerializer.Serialize(turn1Res.Value));
            var convId = turn1Doc.RootElement.GetProperty("conversationId").GetInt32();

            // Lượt 2 (cùng hội thoại): Đính kèm câu #56 (Foreign Key) từ tab Ôn tập câu sai và xin ví dụ tương tự
            groq.ResponseToReturn = "Ví dụ tương tự về khóa ngoại (Foreign Key)...";
            const string turn2RawPrompt = "Cho mình 1 ví dụ tương tự câu hỏi này (môn SQL) để luyện thêm.";
            var turn2Res = Assert.IsType<OkObjectResult>(await controller.Tutor(new ChatRequest
            {
                Message = turn2RawPrompt,
                ConversationId = convId,
                ResultId = result.ResultId,
                QuestionId = 56
            }));
            Assert.NotNull(turn2Res);

            Assert.Equal(2, groq.CapturedCalls.Count);
            var turn2Call = groq.CapturedCalls[1];

            // SystemPrompt phải neo rõ câu #56 trong <current_turn_mode> và ưu tiên hơn lịch sử lượt trước
            Assert.Contains("<current_turn_mode>", turn2Call.SystemPrompt);
            Assert.Contains("ĐÍNH KÈM TRỰC TIẾP", turn2Call.SystemPrompt);
            Assert.Contains(fkQuestionContent, turn2Call.SystemPrompt);

            // Tin nhắn gửi tới LLM phải neo nội dung câu #56 ngay cạnh "câu hỏi này"
            Assert.Contains(fkQuestionContent, turn2Call.UserPrompt);
            Assert.EndsWith(turn2RawPrompt, turn2Call.UserPrompt);

            // Tin nhắn lưu trong DB vẫn phải sạch nguyên bản của người dùng và lưu đủ QuestionId + QuestionOrder
            var savedTurn2 = await db.ChatMessages
                .OrderByDescending(m => m.MessageId)
                .FirstAsync();
            Assert.Equal(turn2RawPrompt, savedTurn2.UserMessage);
            var parsedMeta = TutorMessageMetadata.ParseOrLegacy(
                savedTurn2.Metadata,
                TutorConversationService.BuildSessionPrefix(convId));
            Assert.Equal(56, parsedMeta.QuestionId);
            Assert.Equal(5, parsedMeta.QuestionOrder);
        }

        [Fact]
        public async Task Tutor_AttachedQuestionIdWithoutResultId_FallsBackToAuthorizedWrongQuestionProgress()
        {
            using var conn = CreateConnection();
            await using var db = CreateContext(conn);

            var student = new User
            {
                Username = "student_wp_fallback",
                PasswordHash = "hash",
                FullName = "Student WP Fallback",
                Role = "User",
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            };
            db.Users.Add(student);

            var fkQuestion = new QuestionBank
            {
                Category = "SQL",
                Level = "Trung cấp",
                Content = "Tác dụng chính của ràng buộc khóa ngoại (Foreign Key) giữa ExamQuestions(QuestionId) và QuestionBank(QuestionId) là gì?",
                OptionA = "Đảm bảo toàn vẹn tham chiếu giữa hai bảng",
                OptionB = "Tự động mã hóa dữ liệu",
                CorrectOption = "A",
                Explanation = "Ngăn chèn bản ghi trỏ tới QuestionId không tồn tại.",
                ScorePerQuestion = 1,
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            };
            var unrelatedQuestion = new QuestionBank
            {
                Category = "SQL",
                Level = "Sơ cấp",
                Content = "Câu bí mật chưa từng thi của học viên khác",
                OptionA = "Secret A",
                OptionB = "Secret B",
                CorrectOption = "A",
                ScorePerQuestion = 1,
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            };
            db.QuestionBank.AddRange(fkQuestion, unrelatedQuestion);
            await db.SaveChangesAsync();

            db.WrongQuestionProgress.Add(new WrongQuestionProgress
            {
                UserId = student.UserId,
                QuestionId = fkQuestion.QuestionId,
                IsMastered = true,
                IsDismissed = false,
                LastMissedAt = DateTime.UtcNow.AddDays(-1)
            });
            await db.SaveChangesAsync();

            var groq = new FakeGroqChatClient { ResponseToReturn = "Ví dụ tương tự về Foreign Key..." };
            var controller = CreateController(db, groq, student.UserId, student.Username);

            // Gửi QuestionId thuộc WrongQuestionProgress của chính học viên mà không truyền ResultId
            var okRes = Assert.IsType<OkObjectResult>(await controller.Tutor(new ChatRequest
            {
                Message = "Cho mình 1 ví dụ tương tự câu hỏi này (môn SQL) để luyện thêm.",
                QuestionId = fkQuestion.QuestionId
            }));
            Assert.NotNull(okRes);

            var call1 = groq.CapturedCalls[0];
            Assert.Contains("<current_turn_mode>", call1.SystemPrompt);
            Assert.Contains(fkQuestion.Content, call1.SystemPrompt);
            Assert.Contains(fkQuestion.Content, call1.UserPrompt);

            // Chống IDOR: QuestionId không thuộc đề đã thi hay WrongQuestionProgress của học viên -> không được rò rỉ
            var okRes2 = Assert.IsType<OkObjectResult>(await controller.Tutor(new ChatRequest
            {
                Message = "Giải thích câu hỏi này giúp mình",
                QuestionId = unrelatedQuestion.QuestionId
            }));
            Assert.NotNull(okRes2);

            var call2 = groq.CapturedCalls[1];
            Assert.DoesNotContain(unrelatedQuestion.Content, call2.SystemPrompt);
            Assert.DoesNotContain(unrelatedQuestion.Content, call2.UserPrompt);
        }
    }
}
