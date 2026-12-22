using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using QuizApi.Controllers;
using QuizApi.Models;
using QuizApi.Services;
using SkiaSharp;
using Xunit;
using A = DocumentFormat.OpenXml.Drawing;
using DW = DocumentFormat.OpenXml.Drawing.Wordprocessing;
using PIC = DocumentFormat.OpenXml.Drawing.Pictures;

namespace QuizApi.Tests
{
    public class AiExamGenerationTests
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

        private static async Task<User> SeedAdminAsync(QuizDbContext db, string username = "admin")
        {
            var admin = new User
            {
                Username = username,
                PasswordHash = "hash",
                FullName = "Admin User",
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
                    Content = $"{category} ({level}) Câu {i}",
                    OptionA = "Lựa chọn A",
                    OptionB = "Lựa chọn B",
                    OptionC = "Lựa chọn C",
                    OptionD = "Lựa chọn D",
                    CorrectOption = "A",
                    ScorePerQuestion = 1.0,
                    IsActive = true,
                    CreatedAt = DateTime.UtcNow
                });
            }
            db.QuestionBank.AddRange(list);
            await db.SaveChangesAsync();
            return list;
        }

        private static ChatbotController CreateChatbotController(
            QuizDbContext db,
            IGroqChatClient groqClient,
            string username = "admin",
            Microsoft.AspNetCore.Hosting.IWebHostEnvironment? webHostEnvironment = null)
        {
            var controller = new ChatbotController(groqClient, db, new FileParserService(), webHostEnvironment: webHostEnvironment);
            controller.ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                    {
                        new Claim(ClaimTypes.NameIdentifier, "1"),
                        new Claim(ClaimTypes.Name, username),
                        new Claim(ClaimTypes.Role, "Admin")
                    }, "TestAuth"))
                }
            };
            return controller;
        }

        private sealed class QueuedFakeGroqChatClient : IGroqChatClient
        {
            private readonly Queue<string> _responses = new();
            public List<(string SystemPrompt, List<ChatMessage> History, string UserPrompt)> CapturedCalls { get; } = new();

            public QueuedFakeGroqChatClient(IEnumerable<string> responses)
            {
                foreach (var r in responses)
                    _responses.Enqueue(r);
            }

            public Task<string> ChatAsync(
                string systemPrompt,
                List<ChatMessage> history,
                string userPrompt,
                int? maxTokens = null,
                System.Threading.CancellationToken cancellationToken = default)
            {
                CapturedCalls.Add((systemPrompt, history ?? new List<ChatMessage>(), userPrompt));
                return Task.FromResult(_responses.Count > 0 ? _responses.Dequeue() : "{}");
            }
        }

        private sealed class FakeWebHostEnvironment : Microsoft.AspNetCore.Hosting.IWebHostEnvironment
        {
            public string ApplicationName { get; set; } = "QuizApi.Tests";
            public Microsoft.Extensions.FileProviders.IFileProvider WebRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
            public string WebRootPath { get; set; } = string.Empty;
            public string EnvironmentName { get; set; } = "Development";
            public string ContentRootPath { get; set; } = string.Empty;
            public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
        }

        private sealed class QueuedFakeGroqVisionClient : IGroqVisionClient
        {
            private readonly object _sync = new();
            private readonly Queue<string> _responses = new();
            public List<(string SystemPrompt, int ImageCount)> CapturedCalls { get; } = new();

            public QueuedFakeGroqVisionClient(IEnumerable<string> responses)
            {
                foreach (var r in responses)
                    _responses.Enqueue(r);
            }

            public Task<string> ChatWithVisionAsync(
                string systemPrompt,
                List<string> base64Images,
                System.Threading.CancellationToken cancellationToken = default)
            {
                lock (_sync)
                {
                    CapturedCalls.Add((systemPrompt, base64Images?.Count ?? 0));
                    return Task.FromResult(_responses.Count > 0 ? _responses.Dequeue() : "[]");
                }
            }
        }

        private sealed class DualFakeGroqClient : IGroqVisionClient, IGroqChatClient
        {
            private readonly object _sync = new();
            private readonly Queue<string> _chatResponses = new();
            public List<(string SystemPrompt, string UserMessage)> ChatCalls { get; } = new();
            public List<(string SystemPrompt, int ImageCount)> VisionCalls { get; } = new();

            public DualFakeGroqClient(IEnumerable<string> chatResponses)
            {
                foreach (var r in chatResponses)
                    _chatResponses.Enqueue(r);
            }

            public Task<string> ChatAsync(
                string systemPrompt,
                List<ChatMessage> history,
                string userMessage,
                int? maxTokens = null,
                System.Threading.CancellationToken cancellationToken = default)
            {
                lock (_sync)
                {
                    ChatCalls.Add((systemPrompt, userMessage));
                    return Task.FromResult(_chatResponses.Count > 0 ? _chatResponses.Dequeue() : "[]");
                }
            }

            public Task<string> ChatWithVisionAsync(
                string systemPrompt,
                List<string> base64Images,
                System.Threading.CancellationToken cancellationToken = default)
            {
                lock (_sync)
                {
                    VisionCalls.Add((systemPrompt, base64Images?.Count ?? 0));
                    return Task.FromResult("[]");
                }
            }
        }

        private sealed class SplitFallbackVisionClient : IGroqVisionClient
        {
            private readonly object _sync = new();
            private readonly Queue<string> _singleResponses = new();
            public List<int> BatchSizesAttempted { get; } = new();

            public SplitFallbackVisionClient(IEnumerable<string> singleImageResponses)
            {
                foreach (var r in singleImageResponses)
                    _singleResponses.Enqueue(r);
            }

            public Task<string> ChatWithVisionAsync(
                string systemPrompt,
                List<string> base64Images,
                System.Threading.CancellationToken cancellationToken = default)
            {
                int count = base64Images?.Count ?? 0;
                lock (_sync)
                {
                    BatchSizesAttempted.Add(count);
                    if (count > 1)
                        throw new Exception("Groq API Error: RequestEntityTooLarge - 413 payload too large");
                    return Task.FromResult(_singleResponses.Count > 0 ? _singleResponses.Dequeue() : "[]");
                }
            }
        }

        private static ExamsController CreateExamsController(
            QuizDbContext db,
            int adminUserId = 1,
            string adminUsername = "admin",
            IGroqVisionClient? visionClient = null)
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
                visionClient ?? new GroqService(new HttpClient(), config),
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

        private static JsonElement ToJsonElement(object? value)
        {
            var json = JsonSerializer.Serialize(value);
            return JsonDocument.Parse(json).RootElement;
        }

        [Fact]
        public void ParseRequestedQuestionIndexes_IgnoresQuestionCountPhrases_AndParsesMultiIndexes()
        {
            Assert.Empty(ChatbotController.ParseRequestedQuestionIndexes("thêm 5 câu nữa"));
            Assert.Empty(ChatbotController.ParseRequestedQuestionIndexes("tăng lên 20 câu hỏi"));
            Assert.Empty(ChatbotController.ParseRequestedQuestionIndexes("Tạo đề SQL 15 câu trung cấp"));

            var indexes = ChatbotController.ParseRequestedQuestionIndexes("Sửa câu 1, 3 và 5 trong đề thi");
            Assert.Equal(new[] { 1, 3, 5 }, indexes);

            var single = ChatbotController.ParseRequestedQuestionIndexes("Đổi câu số 2 cho khó hơn");
            Assert.Equal(new[] { 2 }, single);
        }

        [Fact]
        public async Task Ask_DbMatchedPrompt_ReturnsDraftWithoutAutoPublishingToDatabase()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            await SeedAdminAsync(db);
            await SeedQuestionsAsync(db, "SQL", "Trung cấp", 12);
            var fakeGroq = new FakeGroqChatClient();
            var controller = CreateChatbotController(db, fakeGroq);

            var res = await controller.Ask(new ChatRequest { Message = "Tạo đề SQL 10 câu trung cấp" });

            var ok = Assert.IsType<OkObjectResult>(res);
            var payload = ToJsonElement(ok.Value);
            Assert.Equal("create_exam", payload.GetProperty("intent").GetString());
            Assert.True(payload.GetProperty("hasDraft").GetBoolean());
            Assert.True(payload.GetProperty("createdByAI").GetBoolean());
            Assert.Equal("Draft", payload.GetProperty("status").GetString());
            Assert.Equal(10.0, payload.GetProperty("totalScore").GetDouble());
            Assert.Equal(10, payload.GetProperty("questions").GetArrayLength());

            // Không được tự ý ghi Exams hay bắn Notification khi chưa bấm Lưu nháp / Xuất bản
            Assert.Empty(await db.Exams.ToListAsync());
            Assert.Empty(await db.Notifications.ToListAsync());
            Assert.Empty(fakeGroq.CapturedCalls);
        }

        [Fact]
        public async Task Ask_UnknownTopicPrompt_CallsGroqOnlyToResolveCategory_AndRefusesToInventQuestions()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            await SeedAdminAsync(db);
            await SeedQuestionsAsync(db, "C#", "Trung cấp", 15);

            var fakeGroq = new FakeGroqChatClient
            {
                ResponseToReturn = JsonSerializer.Serialize(new
                {
                    intent = "resolve_exam_request",
                    category = "Quantum Computing",
                    level = "Sơ cấp",
                    questionCount = 10,
                    message = "Chủ đề Quantum Computing"
                })
            };
            var controller = CreateChatbotController(db, fakeGroq);

            // 1. Tên chủ đề không có trong CategoryAliases -> gọi Groq chỉ để nhận diện chủ đề, sau đó từ chối bịa câu vì kho không có
            var res = await controller.Ask(new ChatRequest { Message = "Tạo đề Lập trình lượng tử Qubit 10 câu sơ cấp" });

            var ok = Assert.IsType<OkObjectResult>(res);
            var payload = ToJsonElement(ok.Value);
            Assert.Single(fakeGroq.CapturedCalls);
            Assert.False(payload.GetProperty("hasDraft").GetBoolean());
            Assert.Contains("Ngân hàng câu hỏi", payload.GetProperty("message").GetString());
            Assert.Contains("Quantum Computing", payload.GetProperty("message").GetString());
            Assert.Empty(await db.Exams.ToListAsync());

            // 2. Tên chủ đề khớp alias (Toán) nhưng chưa có trong kho -> từ chối ngay không cần gọi Groq
            var mathRes = await controller.Ask(new ChatRequest { Message = "Tạo đề Toán 10 câu sơ cấp" });
            var mathPayload = ToJsonElement(Assert.IsType<OkObjectResult>(mathRes).Value);
            Assert.False(mathPayload.GetProperty("hasDraft").GetBoolean());
            Assert.Contains("Toán", mathPayload.GetProperty("message").GetString());
            Assert.Single(fakeGroq.CapturedCalls);
        }

        [Fact]
        public async Task Ask_ModifyQuestionWithExamKeyword_ReplacesFromQuestionBankAndPreservesImages()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            await SeedAdminAsync(db);

            var mathQs = await SeedQuestionsAsync(db, "Toán", "Trung cấp", 4);

            // Seed previous exam draft in ChatMessages with imageUrl on Q1 and Q3 (using Q1..Q3 from QuestionBank)
            var previousMetadata = JsonSerializer.Serialize(new
            {
                intent = "create_exam",
                title = "Đề thi hình học",
                category = "Toán",
                level = "Trung cấp",
                timeLimit = 30,
                totalScore = 10.0,
                questions = new object[]
                {
                    new { id = mathQs[0].QuestionId, text = mathQs[0].Content, type = "Multiple Choice", level = "Trung cấp", options = new[] { "A1", "B1", "C1", "D1" }, answer = "A", imageUrl = "https://cdn.example/img1.jpg" },
                    new { id = mathQs[1].QuestionId, text = mathQs[1].Content, type = "Multiple Choice", level = "Trung cấp", options = new[] { "A2", "B2", "C2", "D2" }, answer = "B" },
                    new { id = mathQs[2].QuestionId, text = mathQs[2].Content, type = "Multiple Choice", level = "Trung cấp", options = new[] { "A3", "B3", "C3", "D3" }, answer = "C", imageUrl = "https://cdn.example/img3.jpg" }
                }
            });
            db.ChatMessages.Add(new ChatMessage
            {
                Username = "admin",
                UserMessage = "Tạo đề toán",
                AiResponse = "Đã tạo đề",
                Metadata = previousMetadata,
                SentAt = DateTime.UtcNow.AddMinutes(-1)
            });
            await db.SaveChangesAsync();

            var fakeGroq = new FakeGroqChatClient();
            var controller = CreateChatbotController(db, fakeGroq);

            var res = await controller.Ask(new ChatRequest { Message = "Đổi câu 2 trong đề thi vừa tạo" });

            var ok = Assert.IsType<OkObjectResult>(res);
            var payload = ToJsonElement(ok.Value);
            Assert.Empty(fakeGroq.CapturedCalls);
            Assert.True(payload.GetProperty("hasDraft").GetBoolean());
            var qs = payload.GetProperty("questions");
            Assert.Equal(3, qs.GetArrayLength());
            Assert.Equal(mathQs[0].Content, qs[0].GetProperty("text").GetString());
            Assert.Equal("https://cdn.example/img1.jpg", qs[0].GetProperty("imageUrl").GetString());
            // Q2 bắt buộc phải được đổi sang câu thứ 4 có thật trong QuestionBank
            Assert.Equal(mathQs[3].QuestionId, qs[1].GetProperty("id").GetInt32());
            Assert.Equal(mathQs[3].Content, qs[1].GetProperty("text").GetString());
            Assert.Equal(mathQs[2].Content, qs[2].GetProperty("text").GetString());
            Assert.Equal("https://cdn.example/img3.jpg", qs[2].GetProperty("imageUrl").GetString());
            Assert.Empty(await db.Exams.ToListAsync());
        }

        [Fact]
        public async Task UploadFile_ValidDocx_ExtractsTextAndImages_AndRejectsInvalidExtensions()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            await SeedAdminAsync(db);

            var tempRoot = Path.Combine(Path.GetTempPath(), $"quiz-upload-test-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempRoot);
            var fakeEnv = new FakeWebHostEnvironment { WebRootPath = tempRoot, ContentRootPath = tempRoot };
            var controller = CreateChatbotController(db, new FakeGroqChatClient(), webHostEnvironment: fakeEnv);

            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Cloudinary:CloudName"] = "test",
                    ["Cloudinary:ApiKey"] = "key",
                    ["Cloudinary:ApiSecret"] = "secret"
                })
                .Build();
            var cloudinary = new CloudinaryService(config);

            try
            {
                // 1. Từ chối định dạng không hỗ trợ (.txt)
                using var txtStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("hello"));
                IFormFile txtFile = new FormFile(txtStream, 0, txtStream.Length, "file", "notes.txt");
                Assert.IsType<BadRequestObjectResult>(await controller.UploadFile(txtFile, cloudinary));

                // 2. Chấp nhận .docx có văn bản và ảnh -> trích xuất text + imageMap (fallback local)
                byte[] pngBytes;
                using (var bmp = new SKBitmap(100, 100))
                {
                    using var canvas = new SKCanvas(bmp);
                    canvas.Clear(SKColors.White);
                    using var paint = new SKPaint { Color = SKColors.Blue, StrokeWidth = 2 };
                    canvas.DrawRect(10, 10, 80, 80, paint);
                    using var img = SKImage.FromBitmap(bmp);
                    using var data = img.Encode(SKEncodedImageFormat.Png, 100);
                    pngBytes = data.ToArray();
                }

                using var docxMs = new MemoryStream();
                using (var doc = WordprocessingDocument.Create(docxMs, WordprocessingDocumentType.Document, true))
                {
                    var mainPart = doc.AddMainDocumentPart();
                    mainPart.Document = new Document(new Body());
                    var body = mainPart.Document.Body!;
                    var imgPart = mainPart.AddImagePart(ImagePartType.Png);
                    using (var imgStream = new MemoryStream(pngBytes))
                        imgPart.FeedData(imgStream);
                    var relId = mainPart.GetIdOfPart(imgPart);

                    var drawing = new Drawing(
                        new DW.Inline(
                            new DW.Extent { Cx = 100000L, Cy = 100000L },
                            new DW.DocProperties { Id = 1U, Name = "Img1" },
                            new A.Graphic(
                                new A.GraphicData(
                                    new PIC.Picture(
                                        new PIC.NonVisualPictureProperties(
                                            new PIC.NonVisualDrawingProperties { Id = 0U, Name = "Img1.png" },
                                            new PIC.NonVisualPictureDrawingProperties()),
                                        new PIC.BlipFill(
                                            new A.Blip { Embed = relId },
                                            new A.Stretch(new A.FillRectangle())),
                                        new PIC.ShapeProperties(
                                            new A.Transform2D(
                                                new A.Offset { X = 0L, Y = 0L },
                                                new A.Extents { Cx = 100000L, Cy = 100000L }),
                                            new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle })))
                                { Uri = "http://schemas.openxmlformats.org/drawingml/2006/picture" })));

                    body.AppendChild(new Paragraph(new Run(new Text("Câu 1: Quan sát hình sau và chọn đáp án đúng."), drawing)));
                    body.AppendChild(new Paragraph(new Run(new Text("Đây là nội dung tài liệu kiểm thử C# có đủ ký tự để không bị đánh dấu scan. Lập trình hướng đối tượng gồm đóng gói, kế thừa, đa hình và trừu tượng."))));
                    mainPart.Document.Save();
                }

                docxMs.Position = 0;
                IFormFile docxFile = new FormFile(docxMs, 0, docxMs.Length, "file", "sample-exam.docx");
                var uploadRes = await controller.UploadFile(docxFile, cloudinary);
                var payload = ToJsonElement(Assert.IsType<OkObjectResult>(uploadRes).Value);

                Assert.Equal("sample-exam.docx", payload.GetProperty("fileName").GetString());
                Assert.Contains("Quan sát hình sau", payload.GetProperty("text").GetString());
                Assert.False(payload.GetProperty("isLikelyScanned").GetBoolean());
                Assert.Equal(1, payload.GetProperty("imageUrls").GetArrayLength());
                Assert.True(payload.GetProperty("imageMap").TryGetProperty("IMG_1", out _));
            }
            finally
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, recursive: true);
            }
        }

        [Fact]
        public async Task Ask_WithFileContent_PreviewsWithoutBankWritesUntilSave_AndDedupesOnCommit()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            var admin = await SeedAdminAsync(db);

            // Seed sẵn 1 câu trùng để kiểm tra preview khớp sẵn ID và không tạo bản sao khi lưu
            var existingDuplicate = new QuestionBank
            {
                Category = "C#",
                Level = "Trung cấp",
                Content = "Câu hỏi trùng sẵn trong kho?",
                OptionA = "Đáp án A",
                OptionB = "Đáp án B",
                OptionC = "Đáp án C",
                OptionD = "Đáp án D",
                CorrectOption = "A",
                ScorePerQuestion = 1.0,
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            };
            db.QuestionBank.Add(existingDuplicate);
            await db.SaveChangesAsync();

            var aiQuestions = new List<object>
            {
                new
                {
                    text = "Câu hỏi trùng sẵn trong kho?",
                    type = "Multiple Choice",
                    level = "Trung cấp",
                    options = new[] { "Đáp án A", "Đáp án B", "Đáp án C", "Đáp án D" },
                    answer = "A",
                    imageKey = (string?)null
                },
                // Câu trùng ngay trong tệp -> phải bị đếm vào duplicateSkippedCount
                new
                {
                    text = "Câu hỏi trùng sẵn trong kho?",
                    type = "Multiple Choice",
                    level = "Trung cấp",
                    options = new[] { "Đáp án A", "Đáp án B", "Đáp án C", "Đáp án D" },
                    answer = "A",
                    imageKey = (string?)null
                },
                // Câu lỗi chỉ có 1 đáp án -> phải bị đếm vào invalidSkippedCount
                new
                {
                    text = "Câu lỗi thiếu đáp án?",
                    type = "Multiple Choice",
                    level = "Trung cấp",
                    options = new[] { "Chỉ 1 đáp án" },
                    answer = "A",
                    imageKey = (string?)null
                },
                new
                {
                    text = "Hình vẽ [IMG_1] minh họa cấu trúc nào?",
                    type = "Multiple Choice",
                    level = "Sơ cấp",
                    options = new[] { "Stack", "Queue", "Tree", "Graph" },
                    answer = "B",
                    imageKey = (string?)"IMG_1"
                }
            };
            for (int i = 3; i <= 10; i++)
            {
                aiQuestions.Add(new
                {
                    text = $"Câu hỏi từ file số {i}?",
                    type = "Multiple Choice",
                    level = "Trung cấp",
                    options = new[] { "Opt A", "Opt B", "Opt C", "Opt D" },
                    answer = "C",
                    imageKey = (string?)null
                });
            }

            var groq = new QueuedFakeGroqChatClient(new[]
            {
                JsonSerializer.Serialize(new
                {
                    intent = "create_exam",
                    title = "Đề C# từ tài liệu",
                    category = "Chung",
                    level = "Trung cấp",
                    timeLimit = 30,
                    questions = aiQuestions,
                    message = "Đã trích xuất 10 câu."
                })
            });

            var controller = CreateChatbotController(db, groq);
            var askRes = await controller.Ask(new ChatRequest
            {
                Message = "Tạo đề từ tệp đính kèm",
                FileName = "csharp-doc.docx",
                FileContent = "Nội dung tài liệu C# dài đầy đủ...",
                ImageMap = new Dictionary<string, string> { ["IMG_1"] = "/uploads/question-images/sample.jpg" },
                Category = "C#",
                Level = "Sơ cấp"
            });

            var payload = ToJsonElement(Assert.IsType<OkObjectResult>(askRes).Value);
            Assert.True(payload.GetProperty("hasDraft").GetBoolean());
            Assert.True(payload.GetProperty("fromFileImport").GetBoolean());
            Assert.Single(groq.CapturedCalls);
            Assert.Equal("C#", payload.GetProperty("category").GetString());
            Assert.Equal(30, payload.GetProperty("timeLimit").GetInt32());

            var summary = payload.GetProperty("importSummary");
            Assert.Equal(10, summary.GetProperty("validCount").GetInt32());
            Assert.Equal(9, summary.GetProperty("newForBankCount").GetInt32());
            Assert.Equal(1, summary.GetProperty("existingInBankCount").GetInt32());
            Assert.Equal(1, summary.GetProperty("duplicateSkippedCount").GetInt32());
            Assert.Equal(1, summary.GetProperty("invalidSkippedCount").GetInt32());

            var draftQuestions = payload.GetProperty("questions").EnumerateArray().ToList();
            Assert.Equal(10, draftQuestions.Count);
            Assert.Equal(existingDuplicate.QuestionId, draftQuestions[0].GetProperty("id").GetInt32());
            Assert.Equal("existing", draftQuestions[0].GetProperty("bankStatus").GetString());
            Assert.False(draftQuestions[1].TryGetProperty("id", out _));
            Assert.Equal("new", draftQuestions[1].GetProperty("bankStatus").GetString());
            Assert.Equal("/uploads/question-images/sample.jpg", draftQuestions[1].GetProperty("imageUrl").GetString());

            // Quan trọng: Lúc xem trước bản thảo CHƯA ghi thêm câu mới vào QuestionBank (vẫn chỉ có 1 câu ban đầu)
            Assert.Equal(1, await db.QuestionBank.CountAsync());

            // Có thể chỉnh thời gian trên bản thảo vừa import từ file và vẫn giữ nguyên trạng thái fromFileImport
            var timeEditRes = await controller.Ask(new ChatRequest { Message = "Đổi thời gian làm bài thành 45 phút" });
            var timeEditPayload = ToJsonElement(Assert.IsType<OkObjectResult>(timeEditRes).Value);
            Assert.True(timeEditPayload.GetProperty("hasDraft").GetBoolean());
            Assert.True(timeEditPayload.GetProperty("fromFileImport").GetBoolean());
            Assert.Equal(45, timeEditPayload.GetProperty("timeLimit").GetInt32());
            Assert.Equal(1, await db.QuestionBank.CountAsync());

            // Khi Admin bấm Lưu nháp (CreateFullExam với FromFileImport = true), 9 câu mới mới được ghi vào QuestionBank
            var examsController = CreateExamsController(db, admin.UserId, admin.Username!);
            var saveRes = await examsController.CreateFullExam(new CreateFullExamRequest
            {
                Title = timeEditPayload.GetProperty("title").GetString()!,
                Category = timeEditPayload.GetProperty("category").GetString()!,
                Level = timeEditPayload.GetProperty("level").GetString()!,
                TimeLimit = timeEditPayload.GetProperty("timeLimit").GetInt32(),
                CreatedByAI = true,
                FromFileImport = true,
                Questions = timeEditPayload.GetProperty("questions").EnumerateArray().Select(q => new FullQuestionRequest
                {
                    QuestionId = q.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.Number ? idProp.GetInt32() : null,
                    Text = q.GetProperty("text").GetString()!,
                    Level = q.GetProperty("level").GetString(),
                    Options = q.GetProperty("options").EnumerateArray().Select(o => o.GetString()!).ToList(),
                    Answer = q.GetProperty("answer").GetString()!,
                    ImageUrl = q.TryGetProperty("imageUrl", out var imgProp) ? imgProp.GetString() : null
                }).ToList()
            });
            var savePayload = ToJsonElement(Assert.IsType<OkObjectResult>(saveRes).Value);
            Assert.Equal(10, savePayload.GetProperty("questionIds").GetArrayLength());
            Assert.Equal(10, await db.QuestionBank.CountAsync());
        }

        [Fact]
        public async Task ImportFileDraft_VisionExtractedQuestions_PreviewsThenCommitsOnSave()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            var admin = await SeedAdminAsync(db);

            var controller = CreateChatbotController(db, new FakeGroqChatClient());
            var visionItems = Enumerable.Range(1, 10).Select(i => new ImportFileQuestionItem
            {
                Text = $"Câu Vision OCR số {i}?",
                Options = new List<string> { "Phương án A", "Phương án B", "Phương án C", "Phương án D" },
                Answer = "B"
            }).ToList();

            var importRes = await controller.ImportFileDraft(new ImportFileDraftRequest
            {
                FileName = "scan-exam.pdf",
                Title = "Đề Vision OCR",
                Category = "Toán",
                Level = "Trung cấp",
                TimeLimit = 40,
                Questions = visionItems
            });

            var payload = ToJsonElement(Assert.IsType<OkObjectResult>(importRes).Value);
            Assert.True(payload.GetProperty("hasDraft").GetBoolean());
            Assert.True(payload.GetProperty("fromFileImport").GetBoolean());
            Assert.Equal(40, payload.GetProperty("timeLimit").GetInt32());
            var questions = payload.GetProperty("questions").EnumerateArray().ToList();
            Assert.Equal(10, questions.Count);
            Assert.All(questions, q => Assert.Equal("new", q.GetProperty("bankStatus").GetString()));
            // Chưa lưu bản thảo -> QuestionBank vẫn trống (0 câu rác)
            Assert.Equal(0, await db.QuestionBank.CountAsync());

            // Lưu nháp lên ExamsController với FromFileImport = true -> ghi 10 câu vào kho và trả questionIds
            var examsController = CreateExamsController(db, admin.UserId, admin.Username!);
            var createFullRes = await examsController.CreateFullExam(new CreateFullExamRequest
            {
                Title = payload.GetProperty("title").GetString()!,
                Category = payload.GetProperty("category").GetString()!,
                Level = payload.GetProperty("level").GetString()!,
                TimeLimit = payload.GetProperty("timeLimit").GetInt32(),
                CreatedByAI = true,
                FromFileImport = true,
                Questions = questions.Select(q => new FullQuestionRequest
                {
                    QuestionId = null,
                    Text = q.GetProperty("text").GetString()!,
                    Level = q.GetProperty("level").GetString(),
                    Options = q.GetProperty("options").EnumerateArray().Select(o => o.GetString()!).ToList(),
                    Answer = q.GetProperty("answer").GetString()!
                }).ToList()
            });
            var createPayload = ToJsonElement(Assert.IsType<OkObjectResult>(createFullRes).Value);
            int examId = createPayload.GetProperty("examId").GetInt32();
            var savedIds = createPayload.GetProperty("questionIds").EnumerateArray().Select(x => x.GetInt32()).ToList();
            Assert.Equal(10, savedIds.Count);
            Assert.Equal(10, await db.QuestionBank.CountAsync());

            // Cập nhật lại bản thảo -> không tạo trùng thêm câu trong QuestionBank
            var updateFullRes = await examsController.UpdateFullExam(examId, new CreateFullExamRequest
            {
                Title = "Đề Vision OCR V2",
                Category = "Toán",
                Level = "Trung cấp",
                TimeLimit = 45,
                CreatedByAI = true,
                FromFileImport = true,
                Questions = questions.Select((q, idx) => new FullQuestionRequest
                {
                    QuestionId = savedIds[idx],
                    Text = q.GetProperty("text").GetString()!,
                    Level = q.GetProperty("level").GetString(),
                    Options = q.GetProperty("options").EnumerateArray().Select(o => o.GetString()!).ToList(),
                    Answer = q.GetProperty("answer").GetString()!
                }).ToList()
            });
            Assert.IsType<OkObjectResult>(updateFullRes);
            Assert.Equal(10, await db.QuestionBank.CountAsync());
        }

        [Fact]
        public async Task CreateFullExam_And_UpdateFullExam_RequireExistingQuestionBankIdsForAiExams_AndEnforceApproveFlow()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            var admin = await SeedAdminAsync(db);
            var existingQs = await SeedQuestionsAsync(db, "C#", "Trung cấp", 11);
            var controller = CreateExamsController(db, admin.UserId, admin.Username!);

            // 1. Reject empty questions (prevents division by zero)
            var emptyRes = await controller.CreateFullExam(new CreateFullExamRequest
            {
                Title = "Đề Rỗng",
                Category = "C#",
                Level = "Trung cấp",
                TimeLimit = 30,
                Questions = new List<FullQuestionRequest>()
            });
            Assert.IsType<BadRequestObjectResult>(emptyRes);

            // 2. Reject invalid TimeLimit (< 15)
            var badTimeRes = await controller.CreateFullExam(new CreateFullExamRequest
            {
                Title = "Đề Quá Ngắn",
                Category = "C#",
                Level = "Trung cấp",
                TimeLimit = 5,
                Questions = new List<FullQuestionRequest>
                {
                    new() { Text = "Q1?", Options = new() { "A1", "B1" }, Answer = "A" }
                }
            });
            Assert.IsType<BadRequestObjectResult>(badTimeRes);

            // 3. Reject AI exam containing any question NOT in QuestionBank (no QuestionId)
            var invalidAiMixed = existingQs.Take(9).Select(q => new FullQuestionRequest
            {
                QuestionId = q.QuestionId,
                Text = q.Content,
                Options = new List<string> { q.OptionA, q.OptionB, q.OptionC!, q.OptionD! },
                Answer = q.CorrectOption
            }).ToList();
            invalidAiMixed.Add(new FullQuestionRequest
            {
                QuestionId = null,
                Text = "AI Tự Bịa Câu 10?",
                Options = new List<string> { "Opt1", "Opt2", "Opt3", "Opt4" },
                Answer = "B"
            });
            var rejectedAiRes = await controller.CreateFullExam(new CreateFullExamRequest
            {
                Title = "Đề AI Bịa Câu",
                Category = "C#",
                Level = "Trung cấp",
                TimeLimit = 25,
                CreatedByAI = true,
                Questions = invalidAiMixed
            });
            Assert.IsType<BadRequestObjectResult>(rejectedAiRes);

            // 4. CreateFullExam with 10 valid existing QuestionBank IDs forces Draft, TotalScore=10, CreatedBy="AI", creates 0 new QuestionBank rows
            var validAiQuestions = existingQs.Take(10).Select(q => new FullQuestionRequest
            {
                QuestionId = q.QuestionId,
                Text = q.Content,
                Options = new List<string> { q.OptionA, q.OptionB, q.OptionC!, q.OptionD! },
                Answer = q.CorrectOption
            }).ToList();

            var createRes = await controller.CreateFullExam(new CreateFullExamRequest
            {
                Title = "Đề AI C#",
                Category = "C#",
                Level = "Intermediate",
                TimeLimit = 25,
                TotalScore = 100, // phải bị ép về 10
                Status = "Published", // phải bị ép về Draft
                CreatedByAI = true,
                Questions = validAiQuestions
            });

            var okCreate = Assert.IsType<OkObjectResult>(createRes);
            var createPayload = ToJsonElement(okCreate.Value);
            int examId = createPayload.GetProperty("examId").GetInt32();

            var savedExam = await db.Exams.SingleAsync(e => e.ExamId == examId);
            Assert.Equal("Draft", savedExam.Status);
            Assert.Equal(10.0, savedExam.TotalScore);
            Assert.Equal("AI", savedExam.CreatedBy);
            Assert.Equal("Trung cấp", savedExam.Level);
            // Vẫn đúng 11 câu ban đầu trong QuestionBank (tuyệt đối không thêm câu tự bịa)
            Assert.Equal(11, await db.QuestionBank.CountAsync());
            Assert.Equal(10, await db.ExamQuestions.CountAsync(eq => eq.ExamId == examId));

            // 5. UpdateFullExam updates Draft swapping Q10 -> Q11 (existing QuestionBank row)
            validAiQuestions[9] = new FullQuestionRequest
            {
                QuestionId = existingQs[10].QuestionId,
                Text = existingQs[10].Content,
                Options = new List<string> { existingQs[10].OptionA, existingQs[10].OptionB, existingQs[10].OptionC!, existingQs[10].OptionD! },
                Answer = existingQs[10].CorrectOption
            };
            var updateRes = await controller.UpdateFullExam(examId, new CreateFullExamRequest
            {
                Title = "Đề AI C# V2",
                Category = "C#",
                Level = "Trung cấp",
                TimeLimit = 30,
                CreatedByAI = true,
                Questions = validAiQuestions
            });
            Assert.IsType<OkObjectResult>(updateRes);
            Assert.Equal("Đề AI C# V2", (await db.Exams.AsNoTracking().SingleAsync(e => e.ExamId == examId)).Title);

            // 6. ApproveExam publishes and sets ApprovedBy + Notification
            var approveRes = await controller.ApproveExam(examId);
            Assert.IsType<OkObjectResult>(approveRes);
            var publishedExam = await db.Exams.AsNoTracking().SingleAsync(e => e.ExamId == examId);
            Assert.Equal("Published", publishedExam.Status);
            Assert.Equal(admin.UserId, publishedExam.ApprovedBy);
            Assert.Single(await db.Notifications.ToListAsync());

            // 7. UpdateFullExam is blocked once Published
            var blockedUpdate = await controller.UpdateFullExam(examId, new CreateFullExamRequest
            {
                Title = "Đề AI C# V3",
                Category = "C#",
                Level = "Trung cấp",
                TimeLimit = 30,
                Questions = validAiQuestions
            });
            Assert.IsType<BadRequestObjectResult>(blockedUpdate);
        }

        [Fact]
        public async Task FileParserService_DocxParagraphWithTextAndImage_PreservesBothTextAndPlaceholder()
        {
            using var ms = new MemoryStream();
            using (var doc = WordprocessingDocument.Create(ms, WordprocessingDocumentType.Document, true))
            {
                var mainPart = doc.AddMainDocumentPart();
                mainPart.Document = new Document(new Body());

                // Tạo ảnh PNG 100x100 (> MinImageDimension 80) bằng SkiaSharp
                using var bitmap = new SKBitmap(100, 100);
                using var canvas = new SKCanvas(bitmap);
                canvas.Clear(SKColors.Blue);
                using var skImage = SKImage.FromBitmap(bitmap);
                using var pngData = skImage.Encode(SKEncodedImageFormat.Png, 100);

                var imagePart = mainPart.AddImagePart(ImagePartType.Png);
                using (var imgStream = new MemoryStream(pngData.ToArray()))
                {
                    imagePart.FeedData(imgStream);
                }
                string relId = mainPart.GetIdOfPart(imagePart);

                var drawing = new Drawing(
                    new DW.Inline(
                        new DW.Extent { Cx = 952500L, Cy = 952500L },
                        new DW.DocProperties { Id = 1U, Name = "Pic1" },
                        new A.Graphic(
                            new A.GraphicData(
                                new PIC.Picture(
                                    new PIC.NonVisualPictureProperties(
                                        new PIC.NonVisualDrawingProperties { Id = 0U, Name = "img.png" },
                                        new PIC.NonVisualPictureDrawingProperties()),
                                    new PIC.BlipFill(
                                        new A.Blip { Embed = relId },
                                        new A.Stretch(new A.FillRectangle())),
                                    new PIC.ShapeProperties(
                                        new A.Transform2D(
                                            new A.Offset { X = 0L, Y = 0L },
                                            new A.Extents { Cx = 952500L, Cy = 952500L }),
                                        new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle }))
                            ) { Uri = "http://schemas.openxmlformats.org/drawingml/2006/picture" })
                    ));

                var para = new Paragraph(
                    new Run(new Text("Câu 1: Hình dưới đây là màu gì?")),
                    new Run(drawing));

                mainPart.Document.Body!.Append(para);
                mainPart.Document.Save();
            }

            ms.Position = 0;
            var parser = new FileParserService();
            var parsed = await parser.ExtractTextAndImagesFromDocxAsync(ms);

            Assert.Contains("Câu 1: Hình dưới đây là màu gì?", parsed.Text);
            Assert.Contains("[IMG_1]", parsed.Text);
            Assert.True(parsed.Images.ContainsKey("IMG_1"));
        }

        [Fact]
        public void ParseLevelDistribution_ParsesMixedVietnameseAndExplicitTotal()
        {
            var (dist1, total1) = ChatbotController.ParseLevelDistribution(
                "Tạo đề C# gồm 5 câu sơ cấp, 3 câu trung cấp, 2 câu cao cấp");
            Assert.Equal(5, dist1["Sơ cấp"]);
            Assert.Equal(3, dist1["Trung cấp"]);
            Assert.Equal(2, dist1["Cao cấp"]);
            Assert.Null(total1);

            var (dist2, total2) = ChatbotController.ParseLevelDistribution(
                "Soạn đề SQL 20 câu: 10 dễ, 6 trung bình, 4 khó");
            Assert.Equal(10, dist2["Sơ cấp"]);
            Assert.Equal(6, dist2["Trung cấp"]);
            Assert.Equal(4, dist2["Cao cấp"]);
            Assert.Equal(20, total2);

            var (dist3, total3) = ChatbotController.ParseLevelDistribution(
                "Tạo đề Toán 15 câu gồm sơ cấp: 5, trung cấp: 5, cao cấp: 5");
            Assert.Equal(5, dist3["Sơ cấp"]);
            Assert.Equal(5, dist3["Trung cấp"]);
            Assert.Equal(5, dist3["Cao cấp"]);
            Assert.Equal(15, total3);
        }

        [Fact]
        public async Task Ask_MixedLevelDistribution_DbFastPath_ReturnsExactPerLevelCountsAndUniqueTitle()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            await SeedAdminAsync(db);
            await SeedQuestionsAsync(db, "SQL", "Sơ cấp", 6);
            await SeedQuestionsAsync(db, "SQL", "Trung cấp", 6);
            await SeedQuestionsAsync(db, "SQL", "Cao cấp", 6);

            // Seed đề trùng tên để kiểm tra tự động đặt tên không trùng
            db.Exams.Add(new Exam
            {
                Title = "Đề thi SQL (Hỗn hợp)",
                Category = "SQL",
                Level = "Trung cấp",
                TimeLimit = 30,
                TotalScore = 10,
                Status = "Draft",
                CreatedBy = "AI",
                CreatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();

            var fakeGroq = new FakeGroqChatClient();
            var controller = CreateChatbotController(db, fakeGroq);

            var res = await controller.Ask(new ChatRequest
            {
                Message = "Tạo đề SQL gồm 4 câu sơ cấp, 3 câu trung cấp, 3 câu cao cấp"
            });

            var ok = Assert.IsType<OkObjectResult>(res);
            var payload = ToJsonElement(ok.Value);
            Assert.Empty(fakeGroq.CapturedCalls);
            Assert.True(payload.GetProperty("hasDraft").GetBoolean());
            Assert.Equal("Đề thi SQL (Hỗn hợp) (2)", payload.GetProperty("title").GetString());
            Assert.Equal("Sơ cấp", payload.GetProperty("level").GetString());
            Assert.Equal(10.0, payload.GetProperty("totalScore").GetDouble());

            var qs = payload.GetProperty("questions");
            Assert.Equal(10, qs.GetArrayLength());
            Assert.Equal(4, qs.EnumerateArray().Count(q => q.GetProperty("level").GetString() == "Sơ cấp"));
            Assert.Equal(3, qs.EnumerateArray().Count(q => q.GetProperty("level").GetString() == "Trung cấp"));
            Assert.Equal(3, qs.EnumerateArray().Count(q => q.GetProperty("level").GetString() == "Cao cấp"));
        }

        [Theory]
        [InlineData("Tạo đề SQL 5 câu")]
        [InlineData("Tạo đề SQL 120 câu")]
        [InlineData("Tạo đề SQL gồm 3 câu sơ cấp, 2 câu trung cấp")]
        [InlineData("Tạo đề SQL 10 câu gồm 6 câu sơ cấp, 6 câu trung cấp")]
        public async Task Ask_ViolatingManualCountRules_ReturnsFriendlyMessageWithoutDraft(string prompt)
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            await SeedAdminAsync(db);
            await SeedQuestionsAsync(db, "SQL", "Sơ cấp", 10);
            await SeedQuestionsAsync(db, "SQL", "Trung cấp", 10);

            var fakeGroq = new FakeGroqChatClient();
            var controller = CreateChatbotController(db, fakeGroq);

            var res = await controller.Ask(new ChatRequest { Message = prompt });

            var ok = Assert.IsType<OkObjectResult>(res);
            var payload = ToJsonElement(ok.Value);
            Assert.False(payload.GetProperty("hasDraft").GetBoolean());
            Assert.Empty(fakeGroq.CapturedCalls);
            Assert.Empty(await db.Exams.ToListAsync());
        }

        [Fact]
        public async Task Ask_MixedLevelAiResolvedTopic_SelectsFromQuestionBankWithIdsAndPersistsWithoutCreatingBankRows()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            var admin = await SeedAdminAsync(db);
            await SeedQuestionsAsync(db, "Python", "Sơ cấp", 5);
            await SeedQuestionsAsync(db, "Python", "Trung cấp", 5);
            await SeedQuestionsAsync(db, "Python", "Cao cấp", 5);

            var fakeGroq = new FakeGroqChatClient();
            var chatController = CreateChatbotController(db, fakeGroq);
            var askRes = await chatController.Ask(new ChatRequest
            {
                Message = "Tạo đề Python gồm 4 câu sơ cấp, 4 câu trung cấp, 2 câu cao cấp"
            });

            var okAsk = Assert.IsType<OkObjectResult>(askRes);
            var askPayload = ToJsonElement(okAsk.Value);
            Assert.Empty(fakeGroq.CapturedCalls);
            Assert.True(askPayload.GetProperty("hasDraft").GetBoolean());

            var fullQuestions = askPayload.GetProperty("questions").EnumerateArray().Select(q => new FullQuestionRequest
            {
                QuestionId = q.GetProperty("id").GetInt32(),
                Text = q.GetProperty("text").GetString()!,
                Level = q.GetProperty("level").GetString(),
                Options = q.GetProperty("options").EnumerateArray().Select(o => o.GetString()!).ToList(),
                Answer = q.GetProperty("answer").GetString()!
            }).ToList();

            Assert.All(fullQuestions, fq => Assert.True(fq.QuestionId > 0));

            var examsController = CreateExamsController(db, admin.UserId, admin.Username!);
            var saveRes = await examsController.CreateFullExam(new CreateFullExamRequest
            {
                Title = askPayload.GetProperty("title").GetString()!,
                Description = askPayload.GetProperty("description").GetString(),
                Category = askPayload.GetProperty("category").GetString()!,
                Level = askPayload.GetProperty("level").GetString()!,
                TimeLimit = askPayload.GetProperty("timeLimit").GetInt32(),
                CreatedByAI = true,
                Questions = fullQuestions
            });

            Assert.IsType<OkObjectResult>(saveRes);
            // Không sinh thêm câu mới nào ngoài 15 câu ban đầu trong QuestionBank
            Assert.Equal(15, await db.QuestionBank.CountAsync());
            Assert.Equal(10, await db.ExamQuestions.CountAsync());
        }

        [Fact]
        public async Task CreateFullExam_EnforcesMin10Questions_ValidPerQuestionLevel_AndNoDuplicatesInExam()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            var admin = await SeedAdminAsync(db);
            var controller = CreateExamsController(db, admin.UserId, admin.Username!);

            List<FullQuestionRequest> BuildQuestions(int count) => Enumerable.Range(1, count).Select(i => new FullQuestionRequest
            {
                Text = $"Unique Question {i}?",
                Options = new List<string> { "A", "B", "C", "D" },
                Answer = "A",
                Level = "Trung cấp"
            }).ToList();

            // 1. Reject < 10 questions (9 questions)
            var tooFew = await controller.CreateFullExam(new CreateFullExamRequest
            {
                Title = "Đề 9 câu",
                Category = "C#",
                Level = "Trung cấp",
                TimeLimit = 20,
                Questions = BuildQuestions(9)
            });
            Assert.IsType<BadRequestObjectResult>(tooFew);

            // 2. Reject invalid per-question level
            var badLevelQs = BuildQuestions(10);
            badLevelQs[3].Level = "Siêu khó";
            var badLevel = await controller.CreateFullExam(new CreateFullExamRequest
            {
                Title = "Đề sai level câu",
                Category = "C#",
                Level = "Trung cấp",
                TimeLimit = 20,
                Questions = badLevelQs
            });
            Assert.IsType<BadRequestObjectResult>(badLevel);

            // 3. Reject duplicate question inside same exam
            var dupQs = BuildQuestions(10);
            dupQs[5].Text = dupQs[0].Text;
            var dupRes = await controller.CreateFullExam(new CreateFullExamRequest
            {
                Title = "Đề trùng câu nội bộ",
                Category = "C#",
                Level = "Trung cấp",
                TimeLimit = 20,
                Questions = dupQs
            });
            Assert.IsType<BadRequestObjectResult>(dupRes);
        }

        [Fact]
        public void NormalizeQuestionFingerprint_AndNearDuplicateDetection_HandlesPrefixesOptionsAndNumbersCorrectly()
        {
            var fp1 = ChatbotController.NormalizeQuestionFingerprint("Câu 1: Thủ đô của Việt Nam là thành phố nào?");
            var fp2 = ChatbotController.NormalizeQuestionFingerprint("2. Thu do cua Viet Nam la thanh pho nao");
            var fp3 = ChatbotController.NormalizeQuestionFingerprint("Q10) Thủ đô của Việt Nam là thành phố nào?");

            Assert.Equal(fp1, fp2);
            Assert.Equal(fp1, fp3);
            Assert.True(ChatbotController.AreQuestionsNearDuplicate(fp1, fp2));

            // Câu hỏi dài gần như y hệt chỉ thêm/bớt từ đệm (không khác số) -> phát hiện trùng
            var longA = ChatbotController.NormalizeQuestionFingerprint("Ngôn ngữ lập trình nào sau đây hỗ trợ lập trình hướng đối tượng mạnh mẽ?");
            var longB = ChatbotController.NormalizeQuestionFingerprint("Ngôn ngữ lập trình nào hỗ trợ lập trình hướng đối tượng mạnh mẽ?");
            Assert.True(ChatbotController.AreQuestionsNearDuplicate(longA, longB));

            // Câu hỏi khác tham số số ("Câu 1" vs "Câu 2", "2x+1" vs "2x+3") -> KHÔNG bị đánh nhầm là trùng
            var numA = ChatbotController.NormalizeQuestionFingerprint("SQL (Sơ cấp) Câu 1");
            var numB = ChatbotController.NormalizeQuestionFingerprint("SQL (Sơ cấp) Câu 2");
            var sameOptSig = ChatbotController.BuildQuestionOptionSignature(new[] { "A", "B", "C", "D" });
            Assert.False(ChatbotController.AreQuestionsNearDuplicate(numA, numB, sameOptSig, sameOptSig));

            // Đảo thứ tự đáp án vẫn ra chữ ký đáp án giống hệt nhau
            var optSig1 = ChatbotController.BuildQuestionOptionSignature(new[] { "A. Hà Nội", "B. Đà Nẵng", "C. Huế", "D. Cần Thơ" });
            var optSig2 = ChatbotController.BuildQuestionOptionSignature(new[] { "D. Cần Thơ", "C. Huế", "A. Hà Nội", "B. Đà Nẵng" });
            Assert.Equal(optSig1, optSig2);
        }

        [Fact]
        public async Task Ask_InsufficientDbQuestions_NeverUsesAiInventedQuestions_AndReportsExactShortage()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            await SeedAdminAsync(db);

            // Chỉ seed 1 câu cho Docker trong QuestionBank (yêu cầu tạo 10 câu)
            await SeedQuestionsAsync(db, "Docker", "Trung cấp", 1);

            // Ngay cả khi AI cố tình trả về 10 câu tự nghĩ, hệ thống phải BỎ QUA hoàn toàn và báo thiếu 9 câu trong kho
            var fakeQuestions = Enumerable.Range(1, 10).Select(i => new
            {
                text = $"AI bịa Docker {i}?",
                type = "Multiple Choice",
                level = "Trung cấp",
                options = new[] { "A", "B", "C", "D" },
                answer = "A"
            }).ToList();

            var fakeGroq = new QueuedFakeGroqChatClient(new[]
            {
                JsonSerializer.Serialize(new
                {
                    intent = "create_exam",
                    title = "Đề Docker",
                    category = "Docker",
                    level = "Trung cấp",
                    questions = fakeQuestions,
                    message = "Đã bịa đề."
                })
            });
            var controller = CreateChatbotController(db, fakeGroq);

            var result = await controller.Ask(new ChatRequest { Message = "Tạo đề thi Docker 10 câu trung cấp" });
            var payload = ToJsonElement(Assert.IsType<OkObjectResult>(result).Value);

            Assert.False(payload.GetProperty("hasDraft").GetBoolean());
            var msg = payload.GetProperty("message").GetString()!;
            Assert.Contains("thiếu 9 câu", msg);
            Assert.Contains("100% câu hỏi phải nằm trong Ngân hàng câu hỏi", msg);
            Assert.Empty(fakeGroq.CapturedCalls);
        }

        [Fact]
        public async Task Ask_ConsecutiveExamsOnSameDbTopic_BlocksWhenUnusedDbQuestionsExhaustedInsteadOfInventing()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            await SeedAdminAsync(db);
            await SeedQuestionsAsync(db, "Vật lý", "Sơ cấp", 12);

            var queuedGroq = new QueuedFakeGroqChatClient(Array.Empty<string>());
            var controller = CreateChatbotController(db, queuedGroq);

            // Lần 1: DB có 12 câu chưa dùng -> lấy 10 câu hợp lệ có ID trong kho
            var res1 = await controller.Ask(new ChatRequest { Message = "Tạo đề Vật lý 10 câu sơ cấp" });
            var payload1 = ToJsonElement(Assert.IsType<OkObjectResult>(res1).Value);
            Assert.True(payload1.GetProperty("hasDraft").GetBoolean());
            Assert.Empty(queuedGroq.CapturedCalls);

            var exam1Ids = payload1.GetProperty("questions").EnumerateArray()
                .Select(q => q.GetProperty("id").GetInt32())
                .ToHashSet();
            Assert.Equal(10, exam1Ids.Count);

            // Lần 2: Kho tổng có 12 câu (>= 10), chỉ còn 2 câu chưa dùng -> ưu tiên lấy hết 2 câu chưa dùng trước + bù 8 câu khác từ kho (không trùng trong đề 2, 100% QuestionBank)
            var res2 = await controller.Ask(new ChatRequest { Message = "Tạo đề Vật lý 10 câu sơ cấp" });
            var payload2 = ToJsonElement(Assert.IsType<OkObjectResult>(res2).Value);

            Assert.True(payload2.GetProperty("hasDraft").GetBoolean());
            var exam2Ids = payload2.GetProperty("questions").EnumerateArray()
                .Select(q => q.GetProperty("id").GetInt32())
                .ToList();
            Assert.Equal(10, exam2Ids.Count);
            Assert.Equal(10, exam2Ids.Distinct().Count());
            // Cả 2 câu chưa dùng ở lần 1 bắt buộc phải được ưu tiên chọn vào đề 2
            var unusedFromRun1 = exam2Ids.Where(id => !exam1Ids.Contains(id)).ToList();
            Assert.Equal(2, unusedFromRun1.Count);
            Assert.Contains("8 câu lấy lại", payload2.GetProperty("warning").GetString());
            Assert.Empty(queuedGroq.CapturedCalls);
        }

        [Fact]
        public async Task Ask_MixedLevelWithPriorExamUsage_ReusesFromBankInsteadOfBlockingWhenBankHasEnoughTotal()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            await SeedAdminAsync(db);

            // Mô phỏng đúng case trong thực tế: C# có 8 câu Sơ cấp, 8 câu Trung cấp, 8 câu Cao cấp
            var easyQs = await SeedQuestionsAsync(db, "C#", "Sơ cấp", 8);
            var midQs = await SeedQuestionsAsync(db, "C#", "Trung cấp", 8);
            var hardQs = await SeedQuestionsAsync(db, "C#", "Cao cấp", 8);

            // 5 câu Sơ cấp đã nằm trong 1 đề cũ (chỉ còn 3 câu Sơ cấp chưa dùng)
            var oldExam = new Exam
            {
                Title = "Đề C# Cũ",
                Category = "C#",
                Level = "Sơ cấp",
                TimeLimit = 20,
                TotalScore = 10,
                Status = "Published",
                CreatedBy = "admin",
                CreatedAt = DateTime.UtcNow.AddDays(-1)
            };
            db.Exams.Add(oldExam);
            await db.SaveChangesAsync();

            for (int i = 0; i < 5; i++)
            {
                db.ExamQuestions.Add(new ExamQuestion
                {
                    ExamId = oldExam.ExamId,
                    QuestionId = easyQs[i].QuestionId,
                    OrderIndex = i + 1
                });
            }
            await db.SaveChangesAsync();

            var groq = new QueuedFakeGroqChatClient(Array.Empty<string>());
            var controller = CreateChatbotController(db, groq);

            var res = await controller.Ask(new ChatRequest
            {
                Message = "Tạo đề C# gồm 4 câu sơ cấp, 4 câu trung cấp, 2 câu cao cấp"
            });
            var payload = ToJsonElement(Assert.IsType<OkObjectResult>(res).Value);

            Assert.True(payload.GetProperty("hasDraft").GetBoolean());
            var questions = payload.GetProperty("questions").EnumerateArray().ToList();
            Assert.Equal(10, questions.Count);
            Assert.Equal(4, questions.Count(q => q.GetProperty("level").GetString() == "Sơ cấp"));
            Assert.Equal(4, questions.Count(q => q.GetProperty("level").GetString() == "Trung cấp"));
            Assert.Equal(2, questions.Count(q => q.GetProperty("level").GetString() == "Cao cấp"));

            // Toàn bộ 3 câu Sơ cấp chưa dùng phải được ưu tiên lấy hết trước khi dùng lại 1 câu từ đề cũ
            var pickedEasyIds = questions
                .Where(q => q.GetProperty("level").GetString() == "Sơ cấp")
                .Select(q => q.GetProperty("id").GetInt32())
                .ToHashSet();
            Assert.Contains(easyQs[5].QuestionId, pickedEasyIds);
            Assert.Contains(easyQs[6].QuestionId, pickedEasyIds);
            Assert.Contains(easyQs[7].QuestionId, pickedEasyIds);
            Assert.Equal(4, pickedEasyIds.Count);
            Assert.Contains("1 câu lấy lại", payload.GetProperty("warning").GetString());
        }

        [Fact]
        public async Task Ask_OmittedDifficultyWithMixedPool_SucceedsAcrossLevelsInsteadOfDefaultingToSingleShortLevel()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            await SeedAdminAsync(db);

            // Mô phỏng đúng kho ASP.NET Core 35 câu nhưng không cấp độ nào đủ 10 riêng lẻ (5 Sơ cấp + 7 Trung cấp + 23? Không, 8+7+20 or 5+7+23 -> thực tế nếu mỗi level <10 hay Trung cấp <10, vd 4 Sơ cấp + 7 Trung cấp + 9 Cao cấp? Hoặc 4+4+2=10; dùng 4 Sơ cấp + 6 Trung cấp? Hoặc 4+5+6=15: không mức nào đạt 10!)
            await SeedQuestionsAsync(db, "ASP.NET Core", "Sơ cấp", 4);
            await SeedQuestionsAsync(db, "ASP.NET Core", "Trung cấp", 5);
            await SeedQuestionsAsync(db, "ASP.NET Core", "Cao cấp", 6);

            // Kiểm tra từ "đề" trong tiếng Việt không bị hiểu nhầm thành "dễ" (Sơ cấp) và "kho" không bị hiểu nhầm thành "khó" (Cao cấp)
            Assert.False(ChatbotController.TryResolveExplicitLevel("Tạo đề ASP.NET CORE 10 câu từ kho", out _));
            Assert.True(ChatbotController.TryResolveExplicitLevel("Tạo đề C# 10 câu dễ", out var easyLvl));
            Assert.Equal("Sơ cấp", easyLvl);

            var groq = new QueuedFakeGroqChatClient(Array.Empty<string>());
            var controller = CreateChatbotController(db, groq);

            var res = await controller.Ask(new ChatRequest { Message = "Tạo đề ASP.NET CORE 10 câu" });
            var payload = ToJsonElement(Assert.IsType<OkObjectResult>(res).Value);

            Assert.True(payload.GetProperty("hasDraft").GetBoolean());
            Assert.Equal("ASP.NET Core", payload.GetProperty("category").GetString());
            Assert.Equal(10, payload.GetProperty("questions").GetArrayLength());
            Assert.Empty(groq.CapturedCalls);
        }

        [Fact]
        public async Task Ask_ModifyAddQuestions_TakesUnusedUniqueQuestionsFromBankOnly()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            await SeedAdminAsync(db);
            var historyQs = await SeedQuestionsAsync(db, "Lịch sử", "Trung cấp", 13);

            var initialQuestions = historyQs.Take(10).Select(q => new
            {
                id = q.QuestionId,
                text = q.Content,
                type = "Multiple Choice",
                level = q.Level,
                options = new[] { q.OptionA, q.OptionB, q.OptionC!, q.OptionD! },
                answer = q.CorrectOption
            }).ToList();

            db.ChatMessages.Add(new ChatMessage
            {
                Username = "admin",
                UserMessage = "Tạo đề Lịch sử 10 câu",
                AiResponse = "Đã tạo đề.",
                SentAt = DateTime.UtcNow.AddMinutes(-2),
                Metadata = JsonSerializer.Serialize(new
                {
                    intent = "create_exam",
                    title = "Đề Lịch sử",
                    category = "Lịch sử",
                    level = "Trung cấp",
                    timeLimit = 20,
                    totalScore = 10,
                    createdByAI = true,
                    questions = initialQuestions
                })
            });
            await db.SaveChangesAsync();

            var groq = new QueuedFakeGroqChatClient(Array.Empty<string>());
            var controller = CreateChatbotController(db, groq);

            var res = await controller.Ask(new ChatRequest { Message = "Thêm 2 câu hỏi nữa vào đề" });
            var payload = ToJsonElement(Assert.IsType<OkObjectResult>(res).Value);

            Assert.True(payload.GetProperty("hasDraft").GetBoolean());
            Assert.Empty(groq.CapturedCalls);

            var finalQuestions = payload.GetProperty("questions").EnumerateArray().ToList();
            Assert.Equal(12, finalQuestions.Count);

            var finalIds = finalQuestions.Select(q => q.GetProperty("id").GetInt32()).ToList();
            var allowedPoolIds = historyQs.Select(q => q.QuestionId).ToHashSet();
            Assert.Equal(12, finalIds.Distinct().Count());
            Assert.All(finalIds, id => Assert.Contains(id, allowedPoolIds));
        }

        [Fact]
        public async Task Ask_ModifyExceedingRemainingBankQuestions_ReportsShortageInsteadOfInventing()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            await SeedAdminAsync(db);
            var geoQs = await SeedQuestionsAsync(db, "Địa lý", "Trung cấp", 11);

            var initialQuestions = geoQs.Take(10).Select(q => new
            {
                id = q.QuestionId,
                text = q.Content,
                type = "Multiple Choice",
                level = q.Level,
                options = new[] { q.OptionA, q.OptionB, q.OptionC!, q.OptionD! },
                answer = q.CorrectOption
            }).ToList();

            db.ChatMessages.Add(new ChatMessage
            {
                Username = "admin",
                UserMessage = "Tạo đề Địa lý 10 câu",
                AiResponse = "Đã tạo đề.",
                SentAt = DateTime.UtcNow.AddMinutes(-2),
                Metadata = JsonSerializer.Serialize(new
                {
                    intent = "create_exam",
                    title = "Đề Địa lý",
                    category = "Địa lý",
                    level = "Trung cấp",
                    timeLimit = 20,
                    totalScore = 10,
                    createdByAI = true,
                    questions = initialQuestions
                })
            });
            await db.SaveChangesAsync();

            var groq = new QueuedFakeGroqChatClient(Array.Empty<string>());
            var controller = CreateChatbotController(db, groq);

            // Kho chỉ còn 1 câu chưa dùng nhưng yêu cầu thêm 3 câu -> phải báo thiếu 2 câu
            var res = await controller.Ask(new ChatRequest { Message = "Thêm 3 câu hỏi nữa vào đề" });
            var payload = ToJsonElement(Assert.IsType<OkObjectResult>(res).Value);

            Assert.False(payload.GetProperty("hasDraft").GetBoolean());
            Assert.Contains("thiếu 2 câu", payload.GetProperty("message").GetString());
            Assert.Empty(groq.CapturedCalls);
        }

        [Theory]
        [InlineData("Xóa 1 câu")]
        [InlineData("Xoá 1 câu")]
        [InlineData("Xóa câu 11")]
        [InlineData("Bỏ câu cuối")]
        [InlineData("Giảm xuống 10 câu")]
        [InlineData("Xóa 1 câu mới thêm")]
        public async Task Ask_CreateAddEditThenDeleteQuestion_SucceedsAndKeepsValidDraft(string deletePrompt)
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            await SeedAdminAsync(db);
            await SeedQuestionsAsync(db, "C#", "Trung cấp", 15);

            var groq = new QueuedFakeGroqChatClient(Array.Empty<string>());
            var controller = CreateChatbotController(db, groq);

            // 1. Tạo đề 10 câu chuẩn chỉnh
            var createRes = await controller.Ask(new ChatRequest { Message = "Tạo đề C# 10 câu trung cấp" });
            var createPayload = ToJsonElement(Assert.IsType<OkObjectResult>(createRes).Value);
            Assert.True(createPayload.GetProperty("hasDraft").GetBoolean());
            Assert.Equal(10, createPayload.GetProperty("questions").GetArrayLength());

            // 2. Thêm 1 câu -> 11 câu
            var addRes = await controller.Ask(new ChatRequest { Message = "Thêm 1 câu" });
            var addPayload = ToJsonElement(Assert.IsType<OkObjectResult>(addRes).Value);
            Assert.True(addPayload.GetProperty("hasDraft").GetBoolean());
            Assert.Equal(11, addPayload.GetProperty("questions").GetArrayLength());

            // 3. Sửa câu 1 -> vẫn 11 câu
            var editRes = await controller.Ask(new ChatRequest { Message = "Sửa câu 1" });
            var editPayload = ToJsonElement(Assert.IsType<OkObjectResult>(editRes).Value);
            Assert.True(editPayload.GetProperty("hasDraft").GetBoolean());
            Assert.Equal(11, editPayload.GetProperty("questions").GetArrayLength());

            var expectedRemainingIds = editPayload.GetProperty("questions").EnumerateArray()
                .Take(10)
                .Select(q => q.GetProperty("id").GetInt32())
                .ToList();

            // 4. Xóa 1 câu -> còn lại đúng 10 câu
            var delRes = await controller.Ask(new ChatRequest { Message = deletePrompt });
            var delPayload = ToJsonElement(Assert.IsType<OkObjectResult>(delRes).Value);
            Assert.True(delPayload.GetProperty("hasDraft").GetBoolean());
            Assert.Empty(groq.CapturedCalls);

            var remainingQuestions = delPayload.GetProperty("questions").EnumerateArray().ToList();
            Assert.Equal(10, remainingQuestions.Count);
            var actualRemainingIds = remainingQuestions.Select(q => q.GetProperty("id").GetInt32()).ToList();
            Assert.Equal(expectedRemainingIds, actualRemainingIds);
        }

        [Fact]
        public async Task Ask_DeleteSpecificIndexesAndByLevel_RemovesExactQuestions()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            await SeedAdminAsync(db);
            var easyQs = await SeedQuestionsAsync(db, "Python", "Sơ cấp", 5);
            var midQs = await SeedQuestionsAsync(db, "Python", "Trung cấp", 4);
            var hardQs = await SeedQuestionsAsync(db, "Python", "Cao cấp", 3);

            var initialQuestions = easyQs.Concat(midQs).Concat(hardQs).Select(q => new
            {
                id = q.QuestionId,
                text = q.Content,
                type = "Multiple Choice",
                level = q.Level,
                options = new[] { q.OptionA, q.OptionB, q.OptionC!, q.OptionD! },
                answer = q.CorrectOption
            }).ToList();

            db.ChatMessages.Add(new ChatMessage
            {
                Username = "admin",
                UserMessage = "Tạo đề Python 12 câu",
                AiResponse = "Đã tạo đề.",
                SentAt = DateTime.UtcNow.AddMinutes(-2),
                Metadata = JsonSerializer.Serialize(new
                {
                    intent = "create_exam",
                    title = "Đề Python",
                    category = "Python",
                    level = "Sơ cấp",
                    timeLimit = 24,
                    totalScore = 10,
                    createdByAI = true,
                    questions = initialQuestions
                })
            });
            await db.SaveChangesAsync();

            var groq = new QueuedFakeGroqChatClient(Array.Empty<string>());
            var controller = CreateChatbotController(db, groq);

            // Xóa 1 câu Sơ cấp (giảm từ 12 xuống 11, số câu Sơ cấp còn 4)
            var delLevelRes = await controller.Ask(new ChatRequest { Message = "Xóa 1 câu Sơ cấp" });
            var delLevelPayload = ToJsonElement(Assert.IsType<OkObjectResult>(delLevelRes).Value);
            Assert.True(delLevelPayload.GetProperty("hasDraft").GetBoolean());
            var afterLevelQs = delLevelPayload.GetProperty("questions").EnumerateArray().ToList();
            Assert.Equal(11, afterLevelQs.Count);
            Assert.Equal(4, afterLevelQs.Count(q => q.GetProperty("level").GetString() == "Sơ cấp"));
            Assert.Equal(4, afterLevelQs.Count(q => q.GetProperty("level").GetString() == "Trung cấp"));
            Assert.Equal(3, afterLevelQs.Count(q => q.GetProperty("level").GetString() == "Cao cấp"));

            // Xóa câu 2 (giảm từ 11 xuống 10)
            var expectedAfterIdx2 = afterLevelQs
                .Where((_, idx) => idx != 1)
                .Select(q => q.GetProperty("id").GetInt32())
                .ToList();
            var delIdxRes = await controller.Ask(new ChatRequest { Message = "Xóa câu 2 trong đề thi" });
            var delIdxPayload = ToJsonElement(Assert.IsType<OkObjectResult>(delIdxRes).Value);
            Assert.True(delIdxPayload.GetProperty("hasDraft").GetBoolean());
            var finalIds = delIdxPayload.GetProperty("questions").EnumerateArray()
                .Select(q => q.GetProperty("id").GetInt32())
                .ToList();
            Assert.Equal(expectedAfterIdx2, finalIds);
            Assert.Empty(groq.CapturedCalls);
        }

        [Theory]
        [InlineData("Xóa câu 1")]
        [InlineData("Xóa 1 câu")]
        [InlineData("Xóa tất cả câu hỏi")]
        [InlineData("Xóa câu 99")]
        public async Task Ask_DeleteViolationOrInvalidTarget_RejectsWithoutCorruptingDraft(string prompt)
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            await SeedAdminAsync(db);
            await SeedQuestionsAsync(db, "SQL", "Trung cấp", 12);

            var groq = new QueuedFakeGroqChatClient(Array.Empty<string>());
            var controller = CreateChatbotController(db, groq);

            var createRes = await controller.Ask(new ChatRequest { Message = "Tạo đề SQL 10 câu trung cấp" });
            var createPayload = ToJsonElement(Assert.IsType<OkObjectResult>(createRes).Value);
            Assert.True(createPayload.GetProperty("hasDraft").GetBoolean());

            var delRes = await controller.Ask(new ChatRequest { Message = prompt });
            var delPayload = ToJsonElement(Assert.IsType<OkObjectResult>(delRes).Value);
            Assert.False(delPayload.GetProperty("hasDraft").GetBoolean());
            Assert.Empty(groq.CapturedCalls);
        }

        [Fact]
        public async Task Ask_ReduceDifficultyPhrase_StillReplacesQuestionsInsteadOfDeleting()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            await SeedAdminAsync(db);
            var hardQs = await SeedQuestionsAsync(db, "Java", "Cao cấp", 10);
            await SeedQuestionsAsync(db, "Java", "Sơ cấp", 10);

            var initialQuestions = hardQs.Select(q => new
            {
                id = q.QuestionId,
                text = q.Content,
                type = "Multiple Choice",
                level = q.Level,
                options = new[] { q.OptionA, q.OptionB, q.OptionC!, q.OptionD! },
                answer = q.CorrectOption
            }).ToList();

            db.ChatMessages.Add(new ChatMessage
            {
                Username = "admin",
                UserMessage = "Tạo đề Java 10 câu cao cấp",
                AiResponse = "Đã tạo đề.",
                SentAt = DateTime.UtcNow.AddMinutes(-2),
                Metadata = JsonSerializer.Serialize(new
                {
                    intent = "create_exam",
                    title = "Đề Java",
                    category = "Java",
                    level = "Cao cấp",
                    timeLimit = 20,
                    totalScore = 10,
                    createdByAI = true,
                    questions = initialQuestions
                })
            });
            await db.SaveChangesAsync();

            var groq = new QueuedFakeGroqChatClient(Array.Empty<string>());
            var controller = CreateChatbotController(db, groq);

            var res = await controller.Ask(new ChatRequest { Message = "Giảm độ khó xuống sơ cấp" });
            var payload = ToJsonElement(Assert.IsType<OkObjectResult>(res).Value);
            Assert.True(payload.GetProperty("hasDraft").GetBoolean());
            var questions = payload.GetProperty("questions").EnumerateArray().ToList();
            Assert.Equal(10, questions.Count);
            Assert.All(questions, q => Assert.Equal("Sơ cấp", q.GetProperty("level").GetString()));
        }

        [Fact]
        public async Task ParseDocumentWithVisionSmart_MultiChunkDocx_DeduplicatesRepeatedQuestionsAcrossChunks()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            await SeedAdminAsync(db);

            // Tạo PNG >= MinImageDimension (80px) để ExtractTextAndImagesFromDocxAsync nhận đủ 5 ảnh -> tách 2 chunk Vision
            byte[] pngBytes;
            using (var bmp = new SKBitmap(100, 100))
            {
                using (var canvas = new SKCanvas(bmp))
                {
                    canvas.Clear(SKColors.White);
                    using var paint = new SKPaint { Color = SKColors.Navy, StrokeWidth = 3 };
                    canvas.DrawLine(0, 0, 99, 99, paint);
                    canvas.DrawCircle(50, 50, 25, paint);
                }
                using var img = SKImage.FromBitmap(bmp);
                using var data = img.Encode(SKEncodedImageFormat.Png, 100);
                pngBytes = data.ToArray();
            }

            using var docxMs = new MemoryStream();
            using (var doc = WordprocessingDocument.Create(docxMs, WordprocessingDocumentType.Document, true))
            {
                var mainPart = doc.AddMainDocumentPart();
                mainPart.Document = new Document(new Body());
                var body = mainPart.Document.Body!;

                for (int i = 1; i <= 5; i++)
                {
                    var imgPart = mainPart.AddImagePart(ImagePartType.Png);
                    using (var imgStream = new MemoryStream(pngBytes))
                        imgPart.FeedData(imgStream);
                    var relId = mainPart.GetIdOfPart(imgPart);

                    var drawing = new Drawing(
                        new DW.Inline(
                            new DW.Extent { Cx = 100000L, Cy = 100000L },
                            new DW.DocProperties { Id = (uint)i, Name = $"Img{i}" },
                            new A.Graphic(
                                new A.GraphicData(
                                    new PIC.Picture(
                                        new PIC.NonVisualPictureProperties(
                                            new PIC.NonVisualDrawingProperties { Id = 0U, Name = $"Img{i}.png" },
                                            new PIC.NonVisualPictureDrawingProperties()),
                                        new PIC.BlipFill(
                                            new A.Blip { Embed = relId },
                                            new A.Stretch(new A.FillRectangle())),
                                        new PIC.ShapeProperties(
                                            new A.Transform2D(
                                                new A.Offset { X = 0L, Y = 0L },
                                                new A.Extents { Cx = 100000L, Cy = 100000L }),
                                            new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle })))
                                { Uri = "http://schemas.openxmlformats.org/drawingml/2006/picture" })));

                    body.AppendChild(new Paragraph(new Run(new Text($"Câu hỏi hình ảnh số {i}: "), drawing)));
                }
                mainPart.Document.Save();
            }

            docxMs.Position = 0;
            IFormFile formFile = new FormFile(docxMs, 0, docxMs.Length, "file", "multi-chunk.docx");

            var chunk1Json = JsonSerializer.Serialize(new[]
            {
                new { Text = "Hàm f(x) đạt cực đại tại điểm nào?", Options = new[] { "x = 1", "x = 2", "x = 3", "x = 4" }, Answer = "A", ImageKey = (string?)"IMG_1" },
                new { Text = "Giá trị nhỏ nhất của đồ thị trên [0; 2] là bao nhiêu?", Options = new[] { "-1", "0", "1", "2" }, Answer = "B", ImageKey = (string?)"IMG_2" }
            });
            var chunk2Json = JsonSerializer.Serialize(new[]
            {
                // Chunk 2 lặp lại câu 2 với tiền tố đánh số khác + bổ sung câu 3
                new { Text = "Câu 2: Giá trị nhỏ nhất của đồ thị trên [0; 2] là bao nhiêu?", Options = new[] { "-1", "0", "1", "2" }, Answer = "B", ImageKey = (string?)"IMG_2" },
                new { Text = "Tiệm cận đứng của đồ thị hàm phân thức là đường thẳng nào?", Options = new[] { "x = -1", "x = 0", "x = 1", "y = 1" }, Answer = "A", ImageKey = (string?)"IMG_5" }
            });

            var visionClient = new QueuedFakeGroqVisionClient(new[] { chunk1Json, chunk2Json });
            var controller = CreateExamsController(db, visionClient: visionClient);
            var tempRoot = Path.Combine(Path.GetTempPath(), $"quiz-vision-test-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempRoot);
            var fakeEnv = new FakeWebHostEnvironment { WebRootPath = tempRoot, ContentRootPath = tempRoot };

            try
            {
                var res = await controller.ParseDocumentWithVisionSmart(formFile, fakeEnv);
                var payload = ToJsonElement(Assert.IsType<OkObjectResult>(res).Value);

                Assert.Equal(2, visionClient.CapturedCalls.Count);
                Assert.Equal(3, payload.GetProperty("totalQuestions").GetInt32());
                Assert.Equal(3, payload.GetProperty("questions").GetArrayLength());
            }
            finally
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, recursive: true);
            }
        }

        [Theory]
        [InlineData("{\"intent\":\"chat\",\"message\":\"Hôm nay trời nắng đẹp!\"}")]
        [InlineData("Paris là thủ đô của nước Pháp.")]
        public async Task Ask_UnrelatedQuestion_ReturnsExamOnlyNotice(string groqRawResponse)
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            await SeedAdminAsync(db);
            await SeedQuestionsAsync(db, "C#", "Trung cấp", 10);

            var groq = new QueuedFakeGroqChatClient(new[] { groqRawResponse });
            var controller = CreateChatbotController(db, groq);

            var res = await controller.Ask(new ChatRequest { Message = "Hôm nay thời tiết thế nào?" });
            var payload = ToJsonElement(Assert.IsType<OkObjectResult>(res).Value);

            Assert.False(payload.GetProperty("hasDraft").GetBoolean());
            Assert.Equal(ChatbotController.ExamOnlyAssistantNotice, payload.GetProperty("message").GetString());
            Assert.Single(groq.CapturedCalls);
            Assert.Contains("ONLY task is creating/editing exams", groq.CapturedCalls[0].SystemPrompt);

            var saved = await db.ChatMessages.SingleAsync();
            Assert.Equal(ChatbotController.ExamOnlyAssistantNotice, saved.AiResponse);
        }

        [Theory]
        [InlineData("Đổi thời gian làm bài thành 45 phút", 45)]
        [InlineData("Sửa thời gian thành 60 phút", 60)]
        [InlineData("Chỉnh thời gian đề thi là 90p", 90)]
        [InlineData("Tăng thời gian lên 45 phút", 45)]
        [InlineData("Giảm thời gian xuống 15 phút", 15)]
        [InlineData("Đặt thời gian làm bài 1 tiếng 30 phút", 90)]
        [InlineData("Sửa thời gian thành 50", 50)]
        [InlineData("Tăng thêm 15 phút", 35)]
        [InlineData("Thêm 10 phút", 30)]
        [InlineData("Giảm 5 phút", 15)]
        [InlineData("Bớt 5 phút", 15)]
        public async Task Ask_ModifyTimeLimit_UpdatesDurationAndPreservesQuestions(string prompt, int expectedTimeLimit)
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            await SeedAdminAsync(db);
            await SeedQuestionsAsync(db, "C#", "Trung cấp", 12);

            var groq = new QueuedFakeGroqChatClient(Array.Empty<string>());
            var controller = CreateChatbotController(db, groq);

            // Tạo đề 10 câu -> mặc định 20 phút
            var createRes = await controller.Ask(new ChatRequest { Message = "Tạo đề C# 10 câu trung cấp" });
            var createPayload = ToJsonElement(Assert.IsType<OkObjectResult>(createRes).Value);
            Assert.True(createPayload.GetProperty("hasDraft").GetBoolean());
            Assert.Equal(20, createPayload.GetProperty("timeLimit").GetInt32());
            var originalIds = createPayload.GetProperty("questions").EnumerateArray()
                .Select(q => q.GetProperty("id").GetInt32())
                .ToList();

            // Chỉnh sửa thời gian làm bài -> phải giữ nguyên danh sách câu hỏi và cập nhật timeLimit
            var modRes = await controller.Ask(new ChatRequest { Message = prompt });
            var modPayload = ToJsonElement(Assert.IsType<OkObjectResult>(modRes).Value);
            Assert.True(modPayload.GetProperty("hasDraft").GetBoolean());
            Assert.True(modPayload.GetProperty("isModification").GetBoolean());
            Assert.Equal(expectedTimeLimit, modPayload.GetProperty("timeLimit").GetInt32());
            var modIds = modPayload.GetProperty("questions").EnumerateArray()
                .Select(q => q.GetProperty("id").GetInt32())
                .ToList();
            Assert.Equal(originalIds, modIds);
            Assert.Empty(groq.CapturedCalls);
        }

        [Fact]
        public async Task Ask_CreateWithExplicitTime_CompoundAddWithTime_AndRejectInvalidTime()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            await SeedAdminAsync(db);
            await SeedQuestionsAsync(db, "SQL", "Trung cấp", 15);

            var groq = new QueuedFakeGroqChatClient(Array.Empty<string>());
            var controller = CreateChatbotController(db, groq);

            // 1. Tạo đề với thời gian chỉ định 45 phút (kể cả khi level đứng trước số phút)
            var createRes = await controller.Ask(new ChatRequest { Message = "Tạo đề SQL trung cấp 45 phút 10 câu" });
            var createPayload = ToJsonElement(Assert.IsType<OkObjectResult>(createRes).Value);
            Assert.True(createPayload.GetProperty("hasDraft").GetBoolean());
            Assert.Equal(10, createPayload.GetProperty("questions").GetArrayLength());
            Assert.Equal(45, createPayload.GetProperty("timeLimit").GetInt32());

            // 2. Kết hợp thêm 1 câu và đổi thời gian thành 60 phút
            var comboRes = await controller.Ask(new ChatRequest { Message = "Thêm 1 câu và đổi thời gian thành 60 phút" });
            var comboPayload = ToJsonElement(Assert.IsType<OkObjectResult>(comboRes).Value);
            Assert.True(comboPayload.GetProperty("hasDraft").GetBoolean());
            Assert.Equal(11, comboPayload.GetProperty("questions").GetArrayLength());
            Assert.Equal(60, comboPayload.GetProperty("timeLimit").GetInt32());

            // 3. Từ chối thời gian ngoài khoảng 15–120 phút
            var tooShortRes = await controller.Ask(new ChatRequest { Message = "Đổi thời gian thành 10 phút" });
            var tooShortPayload = ToJsonElement(Assert.IsType<OkObjectResult>(tooShortRes).Value);
            Assert.False(tooShortPayload.GetProperty("hasDraft").GetBoolean());
            Assert.Contains("15", tooShortPayload.GetProperty("message").GetString());

            var tooLongRes = await controller.Ask(new ChatRequest { Message = "Đổi thời gian làm bài thành 150 phút" });
            var tooLongPayload = ToJsonElement(Assert.IsType<OkObjectResult>(tooLongRes).Value);
            Assert.False(tooLongPayload.GetProperty("hasDraft").GetBoolean());
            Assert.Contains("120", tooLongPayload.GetProperty("message").GetString());

            // 4. Tạo đề mới có kèm thời gian không bị nhầm thành sửa bản thảo cũ
            var secondCreateRes = await controller.Ask(new ChatRequest { Message = "Tạo đề SQL 10 câu 30 phút" });
            var secondCreatePayload = ToJsonElement(Assert.IsType<OkObjectResult>(secondCreateRes).Value);
            Assert.True(secondCreatePayload.GetProperty("hasDraft").GetBoolean());
            Assert.Equal(30, secondCreatePayload.GetProperty("timeLimit").GetInt32());
            Assert.Empty(groq.CapturedCalls);
        }

        [Fact]
        public async Task ParseDocumentWithVisionSmart_TextOnlyDocx_UsesDirectTextModeWithoutPageRendering()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            await SeedAdminAsync(db);

            using var docxMs = new MemoryStream();
            using (var doc = WordprocessingDocument.Create(docxMs, WordprocessingDocumentType.Document, true))
            {
                var mainPart = doc.AddMainDocumentPart();
                mainPart.Document = new Document(new Body());
                var body = mainPart.Document.Body!;

                for (int i = 1; i <= 4; i++)
                {
                    body.AppendChild(new Paragraph(new Run(new Text($"Câu {i}: Kiểu dữ liệu int trong C# có kích thước bao nhiêu bit?"))));
                    body.AppendChild(new Paragraph(new Run(new Text("A. 8 bit   B. 16 bit   C. 32 bit   D. 64 bit"))));
                    body.AppendChild(new Paragraph(new Run(new Text("Đáp án: C"))));
                }
                mainPart.Document.Save();
            }

            docxMs.Position = 0;
            IFormFile formFile = new FormFile(docxMs, 0, docxMs.Length, "file", "text-only.docx");

            var jsonResp = JsonSerializer.Serialize(new[]
            {
                new { Text = "Kiểu dữ liệu int trong C# có kích thước bao nhiêu bit?", Options = new[] { "8 bit", "16 bit", "32 bit", "64 bit" }, Answer = "C", ImageKey = (string?)null },
                new { Text = "Câu 2: Từ khóa nào dùng để khai báo hằng số trong C#?", Options = new[] { "var", "const", "let", "static" }, Answer = "B", ImageKey = (string?)null }
            });

            var dualClient = new DualFakeGroqClient(new[] { jsonResp });
            var controller = CreateExamsController(db, visionClient: dualClient);
            var tempRoot = Path.Combine(Path.GetTempPath(), $"quiz-vision-text-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempRoot);
            var fakeEnv = new FakeWebHostEnvironment { WebRootPath = tempRoot, ContentRootPath = tempRoot };

            try
            {
                var res = await controller.ParseDocumentWithVisionSmart(formFile, fakeEnv);
                var payload = ToJsonElement(Assert.IsType<OkObjectResult>(res).Value);

                Assert.Single(dualClient.ChatCalls);
                Assert.Empty(dualClient.VisionCalls);
                Assert.Contains("text-direct", payload.GetProperty("message").GetString());
                Assert.Equal(0, payload.GetProperty("totalImages").GetInt32());
                Assert.Equal(2, payload.GetProperty("totalQuestions").GetInt32());
            }
            finally
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, recursive: true);
            }
        }

        [Fact]
        public async Task ParseDocumentWithVisionSmart_RecoversTruncatedWrapperLowercaseKeysAndBracketedImageKey()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            await SeedAdminAsync(db);

            byte[] pngBytes;
            using (var bmp = new SKBitmap(100, 100))
            {
                using (var canvas = new SKCanvas(bmp))
                {
                    canvas.Clear(SKColors.White);
                    using var paint = new SKPaint { Color = SKColors.Black, StrokeWidth = 3 };
                    canvas.DrawLine(0, 0, 99, 99, paint);
                }
                using var img = SKImage.FromBitmap(bmp);
                using var data = img.Encode(SKEncodedImageFormat.Png, 100);
                pngBytes = data.ToArray();
            }

            using var docxMs = new MemoryStream();
            using (var doc = WordprocessingDocument.Create(docxMs, WordprocessingDocumentType.Document, true))
            {
                var mainPart = doc.AddMainDocumentPart();
                mainPart.Document = new Document(new Body());
                var body = mainPart.Document.Body!;

                var imgPart = mainPart.AddImagePart(ImagePartType.Png);
                using (var imgStream = new MemoryStream(pngBytes))
                    imgPart.FeedData(imgStream);
                var relId = mainPart.GetIdOfPart(imgPart);

                var drawing = new Drawing(
                    new DW.Inline(
                        new DW.Extent { Cx = 100000L, Cy = 100000L },
                        new DW.DocProperties { Id = 1U, Name = "Img1" },
                        new A.Graphic(
                            new A.GraphicData(
                                new PIC.Picture(
                                    new PIC.NonVisualPictureProperties(
                                        new PIC.NonVisualDrawingProperties { Id = 0U, Name = "Img1.png" },
                                        new PIC.NonVisualPictureDrawingProperties()),
                                    new PIC.BlipFill(
                                        new A.Blip { Embed = relId },
                                        new A.Stretch(new A.FillRectangle())),
                                    new PIC.ShapeProperties(
                                        new A.Transform2D(
                                            new A.Offset { X = 0L, Y = 0L },
                                            new A.Extents { Cx = 100000L, Cy = 100000L }),
                                        new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle })))
                            { Uri = "http://schemas.openxmlformats.org/drawingml/2006/picture" })));

                body.AppendChild(new Paragraph(new Run(new Text("Câu 1: Quan sát hình ảnh sau đây:"), drawing)));
                mainPart.Document.Save();
            }

            docxMs.Position = 0;
            IFormFile formFile = new FormFile(docxMs, 0, docxMs.Length, "file", "truncated-wrapper.docx");

            // Mô phỏng Groq trả về markdown fence + wrapper { "questions": [...] } + lowercase keys + ImageKey có dấu ngoặc + bị cắt ngang giữa câu 2
            var rawTruncated = "```json\n{\"questions\":[{\"text\":\"Đồ thị trên biểu diễn hàm số nào?\",\"options\":[\"y = x^2\",\"y = -x^2\",\"y = x^3\",\"y = 2x\"],\"answer\":\"B)\",\"imageKey\":\"[IMG_1]\"},{\"text\":\"Câu bị cắt dở\",\"options\":[\"X\",\"Y\"";

            var visionClient = new QueuedFakeGroqVisionClient(new[] { rawTruncated });
            var controller = CreateExamsController(db, visionClient: visionClient);
            var tempRoot = Path.Combine(Path.GetTempPath(), $"quiz-vision-trunc-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempRoot);
            var fakeEnv = new FakeWebHostEnvironment { WebRootPath = tempRoot, ContentRootPath = tempRoot };

            try
            {
                var res = await controller.ParseDocumentWithVisionSmart(formFile, fakeEnv);
                var payload = ToJsonElement(Assert.IsType<OkObjectResult>(res).Value);

                Assert.Equal(1, payload.GetProperty("totalQuestions").GetInt32());
                var q = payload.GetProperty("questions")[0];
                Assert.Equal("Đồ thị trên biểu diễn hàm số nào?", q.GetProperty("Text").GetString());
                Assert.Equal("B", q.GetProperty("Answer").GetString());
                Assert.Equal(4, q.GetProperty("Options").GetArrayLength());
                Assert.False(string.IsNullOrWhiteSpace(q.GetProperty("ImageUrl").GetString()));
            }
            finally
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, recursive: true);
            }
        }

        [Fact]
        public async Task ParseDocumentWithVisionSmart_ChunkError413_SplitsIntoSingleImageCallsAndSucceeds()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            await SeedAdminAsync(db);

            byte[] pngBytes;
            using (var bmp = new SKBitmap(100, 100))
            {
                using (var canvas = new SKCanvas(bmp))
                {
                    canvas.Clear(SKColors.White);
                    using var paint = new SKPaint { Color = SKColors.DarkGreen, StrokeWidth = 3 };
                    canvas.DrawRect(10, 10, 80, 80, paint);
                }
                using var img = SKImage.FromBitmap(bmp);
                using var data = img.Encode(SKEncodedImageFormat.Png, 100);
                pngBytes = data.ToArray();
            }

            using var docxMs = new MemoryStream();
            using (var doc = WordprocessingDocument.Create(docxMs, WordprocessingDocumentType.Document, true))
            {
                var mainPart = doc.AddMainDocumentPart();
                mainPart.Document = new Document(new Body());
                var body = mainPart.Document.Body!;

                for (int i = 1; i <= 2; i++)
                {
                    var imgPart = mainPart.AddImagePart(ImagePartType.Png);
                    using (var imgStream = new MemoryStream(pngBytes))
                        imgPart.FeedData(imgStream);
                    var relId = mainPart.GetIdOfPart(imgPart);

                    var drawing = new Drawing(
                        new DW.Inline(
                            new DW.Extent { Cx = 100000L, Cy = 100000L },
                            new DW.DocProperties { Id = (uint)i, Name = $"Img{i}" },
                            new A.Graphic(
                                new A.GraphicData(
                                    new PIC.Picture(
                                        new PIC.NonVisualPictureProperties(
                                            new PIC.NonVisualDrawingProperties { Id = 0U, Name = $"Img{i}.png" },
                                            new PIC.NonVisualPictureDrawingProperties()),
                                        new PIC.BlipFill(
                                            new A.Blip { Embed = relId },
                                            new A.Stretch(new A.FillRectangle())),
                                        new PIC.ShapeProperties(
                                            new A.Transform2D(
                                                new A.Offset { X = 0L, Y = 0L },
                                                new A.Extents { Cx = 100000L, Cy = 100000L }),
                                            new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle })))
                                { Uri = "http://schemas.openxmlformats.org/drawingml/2006/picture" })));

                    body.AppendChild(new Paragraph(new Run(new Text($"Câu hỏi ảnh {i}: "), drawing)));
                }
                mainPart.Document.Save();
            }

            docxMs.Position = 0;
            IFormFile formFile = new FormFile(docxMs, 0, docxMs.Length, "file", "split-fallback.docx");

            var q1 = JsonSerializer.Serialize(new[]
            {
                new { Text = "Mạch điện hình 1 có điện trở tương đương là bao nhiêu?", Options = new[] { "2 Ôm", "4 Ôm", "6 Ôm", "8 Ôm" }, Answer = "A", ImageKey = "IMG_1" }
            });
            var q2 = JsonSerializer.Serialize(new[]
            {
                new { Text = "Mạch điện hình 2 mắc nối tiếp hay song song?", Options = new[] { "Nối tiếp", "Song song", "Hỗn hợp", "Hở mạch" }, Answer = "B", ImageKey = "IMG_2" }
            });

            var fallbackClient = new SplitFallbackVisionClient(new[] { q1, q2 });
            var controller = CreateExamsController(db, visionClient: fallbackClient);
            var tempRoot = Path.Combine(Path.GetTempPath(), $"quiz-vision-split-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempRoot);
            var fakeEnv = new FakeWebHostEnvironment { WebRootPath = tempRoot, ContentRootPath = tempRoot };

            try
            {
                var res = await controller.ParseDocumentWithVisionSmart(formFile, fakeEnv);
                var payload = ToJsonElement(Assert.IsType<OkObjectResult>(res).Value);

                Assert.Equal(new[] { 2, 1, 1 }, fallbackClient.BatchSizesAttempted);
                Assert.Equal(2, payload.GetProperty("totalQuestions").GetInt32());
            }
            finally
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, recursive: true);
            }
        }

        private sealed class FakeGroqHttpHandler : HttpMessageHandler
        {
            private readonly Func<string, (System.Net.HttpStatusCode Status, string Body)> _responder;
            public List<string> RequestedModels { get; } = new();

            public FakeGroqHttpHandler(Func<string, (System.Net.HttpStatusCode Status, string Body)> responder)
            {
                _responder = responder;
            }

            protected override async Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request,
                System.Threading.CancellationToken cancellationToken)
            {
                var body = request.Content != null
                    ? await request.Content.ReadAsStringAsync(cancellationToken)
                    : string.Empty;
                using var doc = JsonDocument.Parse(body);
                var model = doc.RootElement.GetProperty("model").GetString() ?? string.Empty;
                RequestedModels.Add(model);

                var (status, responseBody) = _responder(model);
                return new HttpResponseMessage(status)
                {
                    Content = new StringContent(responseBody, System.Text.Encoding.UTF8, "application/json")
                };
            }
        }

        [Fact]
        public async Task GroqService_ChatWithVisionAsync_DefaultsToQwenAndFallsBackOnModelNotFound()
        {
            var handler = new FakeGroqHttpHandler(model =>
            {
                if (model == "qwen/qwen3.8-27b")
                {
                    return (
                        System.Net.HttpStatusCode.NotFound,
                        "{\"error\":{\"message\":\"model not found\",\"code\":\"model_not_found\"}}");
                }

                var okPayload = JsonSerializer.Serialize(new
                {
                    choices = new[]
                    {
                        new { message = new { content = "[]" } }
                    }
                });
                return (System.Net.HttpStatusCode.OK, okPayload);
            });

            var httpClient = new HttpClient(handler);
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["GroqSettings:ApiKey"] = "test-groq-key",
                    ["GroqSettings:VisionFallbackModels:0"] = "qwen/qwen3.6-27b"
                })
                .Build();

            var defaultConfig = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["GroqSettings:ApiKey"] = "test-groq-key"
                })
                .Build();

            var prevVisionEnv = Environment.GetEnvironmentVariable("GROQ_VISION_MODEL");
            var prevVisionFallbackEnv = Environment.GetEnvironmentVariable("GROQ_VISION_FALLBACK_MODELS");
            Environment.SetEnvironmentVariable("GROQ_VISION_MODEL", null);
            Environment.SetEnvironmentVariable("GROQ_VISION_FALLBACK_MODELS", null);
            try
            {
                var defaultGroq = new GroqService(new HttpClient(handler), defaultConfig);
                Assert.Equal(new[] { "qwen/qwen3.8-27b" }, defaultGroq.VisionCandidateModels);

                var groq = new GroqService(httpClient, config);
                var result = await groq.ChatWithVisionAsync("prompt", new List<string> { "AAAA" });

                Assert.Equal("[]", result);
                Assert.Equal(new[] { "qwen/qwen3.8-27b", "qwen/qwen3.6-27b" }, handler.RequestedModels);
            }
            finally
            {
                Environment.SetEnvironmentVariable("GROQ_VISION_MODEL", prevVisionEnv);
                Environment.SetEnvironmentVariable("GROQ_VISION_FALLBACK_MODELS", prevVisionFallbackEnv);
            }
        }

        [Fact]
        public async Task ParseDocumentWithVisionSmart_StripsThinkTagBeforeExtractingJsonArray()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            await SeedAdminAsync(db);

            using var docxMs = new MemoryStream();
            using (var doc = WordprocessingDocument.Create(docxMs, WordprocessingDocumentType.Document, true))
            {
                var mainPart = doc.AddMainDocumentPart();
                mainPart.Document = new Document(new Body());
                var body = mainPart.Document.Body!;
                for (int i = 1; i <= 3; i++)
                {
                    body.AppendChild(new Paragraph(new Run(new Text($"Câu {i}: Giao thức HTTP mặc định dùng cổng nào?"))));
                    body.AppendChild(new Paragraph(new Run(new Text("A. 21  B. 22  C. 80  D. 443"))));
                }
                mainPart.Document.Save();
            }

            docxMs.Position = 0;
            IFormFile formFile = new FormFile(docxMs, 0, docxMs.Length, "file", "think-tag.docx");

            var rawWithThink = "<think>Đang phân tích đề [1] và cân nhắc {a:1}...</think>\n" +
                               "[{\"Text\":\"Giao thức HTTP mặc định dùng cổng nào?\",\"Options\":[\"21\",\"22\",\"80\",\"443\"],\"Answer\":\"C\"}]";

            var visionClient = new QueuedFakeGroqVisionClient(new[] { rawWithThink });
            var controller = CreateExamsController(db, visionClient: visionClient);
            var tempRoot = Path.Combine(Path.GetTempPath(), $"quiz-vision-think-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempRoot);
            var fakeEnv = new FakeWebHostEnvironment { WebRootPath = tempRoot, ContentRootPath = tempRoot };

            try
            {
                var res = await controller.ParseDocumentWithVisionSmart(formFile, fakeEnv);
                var payload = ToJsonElement(Assert.IsType<OkObjectResult>(res).Value);

                Assert.Equal(1, payload.GetProperty("totalQuestions").GetInt32());
                var q = payload.GetProperty("questions")[0];
                Assert.Equal("Giao thức HTTP mặc định dùng cổng nào?", q.GetProperty("Text").GetString());
                Assert.Equal("C", q.GetProperty("Answer").GetString());
            }
            finally
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, recursive: true);
            }
        }

        [Fact]
        public void QuestionFormattingRules_StripsOuterFenceWithoutDamagingInnerCodeBlocks_AndSanitizesLatexEscapes()
        {
            var raw = "```json\n" +
                      "[{\"Text\":\"Đoạn mã sau in ra gì?\\n```python\\nfor i in range(2):\\n    print(i)\\n```\\nBiết $\\sqrt{4} = 2$ và $\\alpha > 0$.\",\"Options\":[\"$0, 1$\",\"$1, 2$\"],\"Answer\":\"A\"}]\n" +
                      "```";

            var stripped = QuestionFormattingRules.StripOuterJsonCodeFence(raw);
            Assert.Contains("```python\\nfor i in range(2):\\n    print(i)\\n```", stripped);
            Assert.StartsWith("[{", stripped);
            Assert.EndsWith("}]", stripped);

            // Simulate AI forgetting to double-escape \sqrt and \alpha inside JSON string
            var unescapedLatexJson = "{\"Text\":\"Tính $\\sqrt{x} + \\alpha$ và xuống dòng\\nDòng 2\",\"Answer\":\"A\"}"
                .Replace("\\\\sqrt", "\\sqrt")
                .Replace("\\\\alpha", "\\alpha");

            var sanitized = QuestionFormattingRules.SanitizeInvalidJsonEscapes(unescapedLatexJson);
            using var doc = JsonDocument.Parse(sanitized);
            Assert.Equal("Tính $\\sqrt{x} + \\alpha$ và xuống dòng\nDòng 2", doc.RootElement.GetProperty("Text").GetString());
        }

        [Fact]
        public async Task ParseDocumentWithVisionSmart_PreservesFencedCodeBlockAndUnescapedLatexInJson()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            await SeedAdminAsync(db);

            using var docxMs = new MemoryStream();
            using (var doc = WordprocessingDocument.Create(docxMs, WordprocessingDocumentType.Document, true))
            {
                var mainPart = doc.AddMainDocumentPart();
                mainPart.Document = new Document(new Body());
                var body = mainPart.Document.Body!;
                for (int i = 1; i <= 3; i++)
                {
                    body.AppendChild(new Paragraph(new Run(new Text($"Câu {i}: Cho hàm Python và biểu thức toán học, hãy chọn đáp án đúng trong các phương án sau."))));
                    body.AppendChild(new Paragraph(new Run(new Text("A. 2  B. 4  C. 6  D. 8"))));
                }
                mainPart.Document.Save();
            }

            docxMs.Position = 0;
            IFormFile formFile = new FormFile(docxMs, 0, docxMs.Length, "file", "code-math.docx");

            // Outer ```json fence wrapping a question containing an inner ```python block and single-escaped \sqrt
            var rawResponse = "```json\n" +
                              "[{\"Text\":\"Đoạn mã sau in ra gì?\\n```python\\nprint(2 + 2)\\n```\\nVà tính $\\sqrt{16}$:\",\"Options\":[\"$4$\",\"$2$\",\"$6$\",\"$8$\"],\"Answer\":\"A\"}]\n" +
                              "```";
            rawResponse = rawResponse.Replace("\\\\sqrt", "\\sqrt");

            var visionClient = new QueuedFakeGroqVisionClient(new[] { rawResponse });
            var controller = CreateExamsController(db, visionClient: visionClient);
            var tempRoot = Path.Combine(Path.GetTempPath(), $"quiz-vision-code-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempRoot);
            var fakeEnv = new FakeWebHostEnvironment { WebRootPath = tempRoot, ContentRootPath = tempRoot };

            try
            {
                var res = await controller.ParseDocumentWithVisionSmart(formFile, fakeEnv);
                var payload = ToJsonElement(Assert.IsType<OkObjectResult>(res).Value);

                Assert.NotEmpty(visionClient.CapturedCalls);
                Assert.Contains("ĐỊNH DẠNG CÔNG THỨC, MÃ NGUỒN VÀ VĂN BẢN", visionClient.CapturedCalls[0].SystemPrompt);
                Assert.Equal(1, payload.GetProperty("totalQuestions").GetInt32());

                var text = payload.GetProperty("questions")[0].GetProperty("Text").GetString();
                Assert.Contains("```python\nprint(2 + 2)\n```", text);
                Assert.Contains("$\\sqrt{16}$", text);
            }
            finally
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, recursive: true);
            }
        }

        [Fact]
        public async Task FileImport_ReuploadingSameQuestionsWithFormatVariationsAndDeterministicImage_ReusesExistingBankQuestions()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            var admin = await SeedAdminAsync(db);

            var fakePngBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4, 5, 6, 7, 8 };
            var deterministicImgKey = QuestionExcelHelper.BuildDeterministicDocumentImageKey(fakePngBytes);
            var localImageUrl = $"/uploads/question-images/{deterministicImgKey}.png";
            var cdnImageUrl = $"https://res.cloudinary.com/demo/image/upload/v1739999999/question-images/{deterministicImgKey}.webp";

            var chatbot = CreateChatbotController(db, new FakeGroqChatClient());
            var examsController = CreateExamsController(db, admin.UserId, admin.Username!);

            // Lần 1: trích xuất & lưu 10 câu (gồm câu thường, câu công thức, câu có ảnh, câu dài)
            var run1Questions = new List<ImportFileQuestionItem>
            {
                new()
                {
                    Text = "Thủ đô của Việt Nam là thành phố nào?",
                    Options = new List<string> { "Hà Nội", "TP. Hồ Chí Minh", "Đà Nẵng", "Cần Thơ" },
                    Answer = "A"
                },
                new()
                {
                    Text = "Giải phương trình $2x + 1 = 5$ tìm nghiệm x.",
                    Options = new List<string> { "$x = 2$", "$x = -2$", "$x = 3$", "$x = -3$" },
                    Answer = "A"
                },
                new()
                {
                    Text = "Quan sát sơ đồ bên dưới và cho biết đây là cấu trúc dữ liệu nào?",
                    Options = new List<string> { "Stack", "Queue", "Tree", "Graph" },
                    Answer = "B",
                    ImageUrl = localImageUrl
                },
                new()
                {
                    Text = "Trong ngôn ngữ lập trình C#, từ khóa nào sau đây được dùng để khai báo một lớp không thể kế thừa?",
                    Options = new List<string> { "sealed", "static", "abstract", "virtual" },
                    Answer = "A"
                }
            };
            for (int i = 5; i <= 10; i++)
            {
                run1Questions.Add(new ImportFileQuestionItem
                {
                    Text = $"Nội dung câu hỏi kiến thức chuẩn số {i} trong đề thi?",
                    Options = new List<string> { $"Phương án A{i}", $"Phương án B{i}", $"Phương án C{i}", $"Phương án D{i}" },
                    Answer = "B"
                });
            }

            var import1Res = await chatbot.ImportFileDraft(new ImportFileDraftRequest
            {
                FileName = "de-thi-mau.pdf",
                Title = "Đề thi mẫu lần 1",
                Category = "C#",
                Level = "Trung cấp",
                TimeLimit = 30,
                Questions = run1Questions
            });
            var import1Payload = ToJsonElement(Assert.IsType<OkObjectResult>(import1Res).Value);
            Assert.Equal(10, import1Payload.GetProperty("importSummary").GetProperty("newForBankCount").GetInt32());
            Assert.Equal(0, import1Payload.GetProperty("importSummary").GetProperty("existingInBankCount").GetInt32());

            var save1Res = await examsController.CreateFullExam(new CreateFullExamRequest
            {
                Title = "Đề thi mẫu lần 1",
                Category = "C#",
                Level = "Trung cấp",
                TimeLimit = 30,
                CreatedByAI = true,
                FromFileImport = true,
                Questions = import1Payload.GetProperty("questions").EnumerateArray().Select(q => new FullQuestionRequest
                {
                    QuestionId = null,
                    Text = q.GetProperty("text").GetString()!,
                    Level = q.GetProperty("level").GetString(),
                    Options = q.GetProperty("options").EnumerateArray().Select(o => o.GetString()!).ToList(),
                    Answer = q.GetProperty("answer").GetString()!,
                    ImageUrl = q.TryGetProperty("imageUrl", out var img) ? img.GetString() : null
                }).ToList()
            });
            var save1Payload = ToJsonElement(Assert.IsType<OkObjectResult>(save1Res).Value);
            var run1Ids = save1Payload.GetProperty("questionIds").EnumerateArray().Select(x => x.GetInt32()).ToList();
            Assert.Equal(10, run1Ids.Count);
            Assert.Equal(10, await db.QuestionBank.CountAsync());

            // Lần 2: cùng 1 file nhưng AI xuất lệch format (tiền tố Câu 1:, A., Markdown, dấu câu, URL Cloudinary cùng hash ảnh, diễn đạt gần trùng)
            var run2Questions = new List<ImportFileQuestionItem>
            {
                new()
                {
                    Text = "**Câu 1:** Thủ đô của Việt Nam là thành phố nào.",
                    Options = new List<string> { "A. Hà Nội", "B. TP Hồ Chí Minh", "C. Đà Nẵng", "D. Cần Thơ" },
                    Answer = "A"
                },
                new()
                {
                    Text = "2. Giải phương trình 2x+1=5 tìm nghiệm x:",
                    Options = new List<string> { "A) x=2", "B) x=-2", "C) x=3", "D) x=-3" },
                    Answer = "A"
                },
                new()
                {
                    Text = "Câu 3: Quan sát sơ đồ bên dưới và cho biết đây là cấu trúc dữ liệu nào:",
                    Options = new List<string> { "A. Stack", "B. Queue", "C. Tree", "D. Graph" },
                    Answer = "B",
                    ImageUrl = cdnImageUrl
                },
                new()
                {
                    Text = "Trong ngôn ngữ lập trình C#, từ khóa nào được dùng để khai báo lớp không thể kế thừa?",
                    Options = new List<string> { "sealed", "static", "abstract", "virtual" },
                    Answer = "A"
                }
            };
            for (int i = 5; i <= 10; i++)
            {
                run2Questions.Add(new ImportFileQuestionItem
                {
                    Text = $"Câu {i}. Nội dung câu hỏi kiến thức chuẩn số {i} trong đề thi",
                    Options = new List<string> { $"A. Phương án A{i}", $"B. Phương án B{i}", $"C. Phương án C{i}", $"D. Phương án D{i}" },
                    Answer = "B"
                });
            }

            // 2a. Bước preview (ImportFileDraft) phải nhận diện 10/10 câu đã có trong kho
            var import2Res = await chatbot.ImportFileDraft(new ImportFileDraftRequest
            {
                FileName = "de-thi-mau.pdf",
                Title = "Đề thi mẫu lần 2",
                Category = "C#",
                Level = "Trung cấp",
                TimeLimit = 30,
                Questions = run2Questions
            });
            var import2Payload = ToJsonElement(Assert.IsType<OkObjectResult>(import2Res).Value);
            Assert.Equal(0, import2Payload.GetProperty("importSummary").GetProperty("newForBankCount").GetInt32());
            Assert.Equal(10, import2Payload.GetProperty("importSummary").GetProperty("existingInBankCount").GetInt32());
            Assert.False(import2Payload.GetProperty("fromFileImport").GetBoolean());
            Assert.All(import2Payload.GetProperty("questions").EnumerateArray(), q =>
            {
                Assert.Equal("existing", q.GetProperty("bankStatus").GetString());
                Assert.True(q.GetProperty("id").GetInt32() > 0);
            });

            // 2b. Kể cả khi gọi trực tiếp CreateFullExam(FromFileImport = true, QuestionId = null) với bản lệch format -> vẫn tái sử dụng đúng 10 ID cũ, KHÔNG tạo câu trùng trong QuestionBank
            var save2Res = await examsController.CreateFullExam(new CreateFullExamRequest
            {
                Title = "Đề thi mẫu lần 2",
                Category = "C#",
                Level = "Trung cấp",
                TimeLimit = 30,
                CreatedByAI = true,
                FromFileImport = true,
                Questions = run2Questions.Select(q => new FullQuestionRequest
                {
                    QuestionId = null,
                    Text = q.Text!,
                    Level = "Trung cấp",
                    Options = q.Options!,
                    Answer = q.Answer!,
                    ImageUrl = q.ImageUrl
                }).ToList()
            });
            var save2Payload = ToJsonElement(Assert.IsType<OkObjectResult>(save2Res).Value);
            var run2Ids = save2Payload.GetProperty("questionIds").EnumerateArray().Select(x => x.GetInt32()).ToList();

            Assert.Equal(10, await db.QuestionBank.CountAsync());
            Assert.Equal(run1Ids, run2Ids);
        }

        [Fact]
        public void QuestionDuplicateMatcher_DoesNotFalselyMergeDifferentMathSignsNumbersOrImages()
        {
            var mathPlus = QuestionDuplicateMatcher.BuildKey(
                "Giải phương trình 2x + 1 = 5", "2", "3", "4", "5", null);
            var mathMinus = QuestionDuplicateMatcher.BuildKey(
                "Giải phương trình 2x - 1 = 5", "2", "3", "4", "5", null);
            var mathDiffNum = QuestionDuplicateMatcher.BuildKey(
                "Giải phương trình 2x + 3 = 7", "2", "3", "4", "5", null);

            Assert.False(QuestionDuplicateMatcher.IsEquivalent(mathPlus, mathMinus));
            Assert.False(QuestionDuplicateMatcher.IsEquivalent(mathPlus, mathDiffNum));

            var imgKeyA = QuestionExcelHelper.BuildDeterministicDocumentImageKey(new byte[] { 1, 2, 3, 4 });
            var imgKeyB = QuestionExcelHelper.BuildDeterministicDocumentImageKey(new byte[] { 5, 6, 7, 8 });
            Assert.NotEqual(imgKeyA, imgKeyB);

            var sameTextImgA = QuestionDuplicateMatcher.BuildKey(
                "Quan sát hình sau và chọn đáp án đúng?", "10", "20", "30", "40",
                $"/uploads/question-images/{imgKeyA}.jpg");
            var sameTextImgB = QuestionDuplicateMatcher.BuildKey(
                "Quan sát hình sau và chọn đáp án đúng?", "10", "20", "30", "40",
                $"/uploads/question-images/{imgKeyB}.jpg");
            var sameTextImgACdn = QuestionDuplicateMatcher.BuildKey(
                "Câu 1: Quan sát hình sau và chọn đáp án đúng.", "A. 10", "B. 20", "C. 30", "D. 40",
                $"https://res.cloudinary.com/demo/image/upload/v1700000123/question-images/{imgKeyA}.png");

            Assert.False(QuestionDuplicateMatcher.IsEquivalent(sameTextImgA, sameTextImgB));
            Assert.True(QuestionDuplicateMatcher.IsEquivalent(sameTextImgA, sameTextImgACdn));

            var samePromptDiffOptsA = QuestionDuplicateMatcher.BuildKey(
                "Chọn phát biểu đúng:", "Ý 1", "Ý 2", "Ý 3", "Ý 4", null);
            var samePromptDiffOptsB = QuestionDuplicateMatcher.BuildKey(
                "Chọn phát biểu đúng:", "Ý 5", "Ý 6", "Ý 7", "Ý 8", null);
            Assert.False(QuestionDuplicateMatcher.IsEquivalent(samePromptDiffOptsA, samePromptDiffOptsB));
        }

        [Fact]
        public async Task ImportFileDraft_WithoutExplicitCategory_DetectsTopicViaAiLocalAndBankMatch()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            await SeedAdminAsync(db);

            // Seed 1 câu C# để tạo danh mục sẵn trong QuestionBank
            db.QuestionBank.Add(new QuestionBank
            {
                Category = "C#",
                Level = "Trung cấp",
                Content = "Câu hỏi mẫu sẵn có về C# trong ngân hàng?",
                OptionA = "A",
                OptionB = "B",
                OptionC = "C",
                OptionD = "D",
                CorrectOption = "A",
                IsActive = true
            });
            await db.SaveChangesAsync();

            // 1. Chủ đề hoàn toàn mới chưa có trong DB/từ điển -> AI phân loại từ nội dung câu hỏi
            var aiNewTopicGroq = new QueuedFakeGroqChatClient(new[] { "{\"category\": \"An toàn lao động\"}" });
            var controllerAi = CreateChatbotController(db, aiNewTopicGroq);
            var newTopicRes = await controllerAi.ImportFileDraft(new ImportFileDraftRequest
            {
                FileName = "tai-lieu-noi-bo.pdf",
                Title = "Bài kiểm tra định kỳ",
                Category = null,
                Questions = Enumerable.Range(1, 3).Select(i => new ImportFileQuestionItem
                {
                    Text = $"Khi làm việc trên cao trong công trường xây dựng, quy định bảo hộ số {i} là gì?",
                    Options = new List<string> { "Đeo dây đai an toàn", "Không cần mũ", "Đi dép lê", "Làm một mình" },
                    Answer = "A"
                }).ToList()
            });
            var newTopicPayload = ToJsonElement(Assert.IsType<OkObjectResult>(newTopicRes).Value);
            Assert.Equal("An toàn lao động", newTopicPayload.GetProperty("category").GetString());
            Assert.Single(aiNewTopicGroq.CapturedCalls);

            // 2. AI trả tên mở rộng ("Lập trình C#") nhưng kho đã có "C#" -> gom chuẩn về "C#"
            var aiReconcileGroq = new QueuedFakeGroqChatClient(new[] { "{\"category\": \"Lập trình C#\"}" });
            var controllerReconcile = CreateChatbotController(db, aiReconcileGroq);
            var reconcileRes = await controllerReconcile.ImportFileDraft(new ImportFileDraftRequest
            {
                FileName = "de-kiem-tra.docx",
                Category = null,
                Questions = new List<ImportFileQuestionItem>
                {
                    new()
                    {
                        Text = "Từ khóa nào dùng để khai báo lớp không kế thừa trong C#?",
                        Options = new List<string> { "sealed", "static", "abstract", "virtual" },
                        Answer = "A"
                    }
                }
            });
            var reconcilePayload = ToJsonElement(Assert.IsType<OkObjectResult>(reconcileRes).Value);
            Assert.Equal("C#", reconcilePayload.GetProperty("category").GetString());

            // 3. Khi AI trả lỗi/rỗng (FakeGroqChatClient) -> fallback nội bộ vẫn nhận diện đúng "Vật lý"
            var controllerFallback = CreateChatbotController(db, new FakeGroqChatClient());
            var physicsRes = await controllerFallback.ImportFileDraft(new ImportFileDraftRequest
            {
                FileName = "de-thi-vat-ly-12.pdf",
                Category = null,
                Questions = new List<ImportFileQuestionItem>
                {
                    new()
                    {
                        Text = "Trong dao động điều hòa, gia tốc và vận tốc biến thiên theo quy luật nào?",
                        Options = new List<string> { "Điều hòa cùng tần số", "Bậc nhất", "Không đổi", "Ngẫu nhiên" },
                        Answer = "A"
                    }
                }
            });
            var physicsPayload = ToJsonElement(Assert.IsType<OkObjectResult>(physicsRes).Value);
            Assert.Equal("Vật lý", physicsPayload.GetProperty("category").GetString());
        }

        [Fact]
        public async Task HandleFileExamRequest_WhenAiReturnsGenericCategory_FallsBackToDetectedTopicAndAvoidsEnglishItFalsePositive()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            await SeedAdminAsync(db);

            // Seed danh mục IT để chắc chắn tiếng Anh có từ "it" không bị nhận nhầm thành "IT"
            db.QuestionBank.Add(new QuestionBank
            {
                Category = "IT",
                Level = "Sơ cấp",
                Content = "Câu hỏi IT mẫu?",
                OptionA = "A",
                OptionB = "B",
                CorrectOption = "A",
                IsActive = true
            });
            await db.SaveChangesAsync();

            var groq = new QueuedFakeGroqChatClient(new[]
            {
                JsonSerializer.Serialize(new
                {
                    intent = "create_exam",
                    title = "English Practice Test",
                    category = "Chung",
                    level = "Trung cấp",
                    timeLimit = 30,
                    questions = new[]
                    {
                        new
                        {
                            text = "Choose the best answer: What does it mean when it rains heavily?",
                            type = "Multiple Choice",
                            level = "Trung cấp",
                            options = new[] { "It is pouring", "It is sunny", "It is dry", "It is cold" },
                            answer = "A",
                            imageKey = (string?)null
                        }
                    },
                    message = "Đã tạo bản thảo."
                })
            });

            var controller = CreateChatbotController(db, groq);
            var askRes = await controller.Ask(new ChatRequest
            {
                Message = "Tạo đề thi từ tài liệu đính kèm.",
                FileName = "english-grammar-test.docx",
                FileContent = "Choose the best answer. Mark the letter A, B, C, or D. It is a grammar and vocabulary test."
            });

            var payload = ToJsonElement(Assert.IsType<OkObjectResult>(askRes).Value);
            Assert.True(payload.GetProperty("hasDraft").GetBoolean());
            Assert.Equal("Tiếng Anh", payload.GetProperty("category").GetString());
        }

        [Fact]
        public async Task FileImport_HistoryDocument_OverridesHallucinatedOrMislabeledItCategory()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            await SeedAdminAsync(db);

            // Kho hiện chỉ có danh mục "IT" (thậm chí chứa sẵn 1 câu lịch sử từng bị gán nhầm "IT")
            db.QuestionBank.Add(new QuestionBank
            {
                Category = "IT",
                Level = "Trung cấp",
                Content = "Chiến dịch Điện Biên Phủ kết thúc thắng lợi vào ngày tháng năm nào?",
                OptionA = "7/5/1954",
                OptionB = "19/8/1945",
                OptionC = "30/4/1975",
                OptionD = "2/9/1945",
                CorrectOption = "A",
                IsActive = true
            });
            await db.SaveChangesAsync();

            // 1. Luồng Chat với file: Groq bị bias bởi KNOWN CATEGORIES nên trả "category": "IT" dù title & nội dung là Lịch sử
            var chatGroq = new QueuedFakeGroqChatClient(new[]
            {
                JsonSerializer.Serialize(new
                {
                    intent = "create_exam",
                    title = "Đề thi Lịch sử Việt Nam",
                    category = "IT",
                    level = "Trung cấp",
                    timeLimit = 30,
                    questions = new[]
                    {
                        new
                        {
                            text = "Chiến dịch Điện Biên Phủ kết thúc thắng lợi vào ngày tháng năm nào?",
                            type = "Multiple Choice",
                            level = "Trung cấp",
                            options = new[] { "7/5/1954", "19/8/1945", "30/4/1975", "2/9/1945" },
                            answer = "A",
                            imageKey = (string?)null
                        },
                        new
                        {
                            text = "Cách mạng tháng Tám năm 1945 diễn ra trong bối cảnh kháng chiến chống thực dân Pháp và phát xít Nhật như thế nào?",
                            type = "Multiple Choice",
                            level = "Trung cấp",
                            options = new[] { "Tổng khởi nghĩa giành chính quyền", "Hiệp định Giơ-ne-vơ", "Chiến tranh lạnh", "Triều đại nhà Nguyễn" },
                            answer = "A",
                            imageKey = (string?)null
                        }
                    },
                    message = "Đã soạn xong đề thi Lịch sử."
                })
            });
            var chatController = CreateChatbotController(db, chatGroq);
            var chatRes = await chatController.Ask(new ChatRequest
            {
                Message = "Tạo đề thi từ tài liệu đính kèm.",
                FileName = "de-on-tap-lich-su.pdf",
                FileContent = "Đề ôn tập Lịch sử Việt Nam: Cách mạng tháng Tám, Chiến dịch Điện Biên Phủ, kháng chiến chống thực dân Pháp."
            });
            var chatPayload = ToJsonElement(Assert.IsType<OkObjectResult>(chatRes).Value);
            Assert.Equal("Lịch sử", chatPayload.GetProperty("category").GetString());

            // 2. Luồng Vision AI (ImportFileDraft): AI phân loại bị ép trả "IT" + câu cũ trong kho bị gán nhầm "IT" -> vẫn phải nhận đúng "Lịch sử"
            var visionGroq = new QueuedFakeGroqChatClient(new[] { "{\"category\": \"IT\"}" });
            var visionController = CreateChatbotController(db, visionGroq);
            var visionRes = await visionController.ImportFileDraft(new ImportFileDraftRequest
            {
                FileName = "de-on-tap-lich-su.pdf",
                Title = "Đề ôn tập Lịch sử",
                Category = null,
                Questions = new List<ImportFileQuestionItem>
                {
                    new()
                    {
                        Text = "Chiến dịch Điện Biên Phủ kết thúc thắng lợi vào ngày tháng năm nào?",
                        Options = new List<string> { "7/5/1954", "19/8/1945", "30/4/1975", "2/9/1945" },
                        Answer = "A"
                    },
                    new()
                    {
                        Text = "Hiệp định Giơ-ne-vơ năm 1954 chấm dứt cuộc kháng chiến chống thực dân Pháp ở Đông Dương đúng không?",
                        Options = new List<string> { "Đúng", "Sai" },
                        Answer = "A"
                    }
                }
            });
            var visionPayload = ToJsonElement(Assert.IsType<OkObjectResult>(visionRes).Value);
            Assert.Equal("Lịch sử", visionPayload.GetProperty("category").GetString());
        }
    }
}
