using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using ClosedXML.Excel;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using QuizApi.Controllers;
using QuizApi.Models;
using QuizApi.Services;
using Xunit;

namespace QuizApi.Tests
{
    public class QuestionsExcelImportTests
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

        private static QuestionsController CreateController(QuizDbContext db)
        {
            var controller = new QuestionsController(db);
            controller.ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                    {
                        new Claim(ClaimTypes.NameIdentifier, "1"),
                        new Claim(ClaimTypes.Name, "admin"),
                        new Claim(ClaimTypes.Role, "Admin")
                    }, "TestAuth"))
                }
            };
            return controller;
        }

        private static IFormFile CreateExcelFormFile(string fileName, Action<IXLWorksheet> populate)
        {
            using var wb = new XLWorkbook();
            var ws = wb.Worksheets.Add("MauNhapCauHoi");
            populate(ws);
            var ms = new MemoryStream();
            wb.SaveAs(ms);
            ms.Position = 0;
            return new FormFile(ms, 0, ms.Length, "file", fileName);
        }

        private static readonly JsonSerializerOptions WebJsonOptions = new(JsonSerializerDefaults.Web);

        private static JsonElement ToJsonElement(object? value)
        {
            var json = JsonSerializer.Serialize(value, WebJsonOptions);
            return JsonDocument.Parse(json).RootElement;
        }

        [Fact]
        public async Task CreateQuestion_BlocksExactDuplicate_IgnoresCaseAndWhitespace()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            var controller = CreateController(db);

            var first = new QuestionBank
            {
                Category = "Toán",
                Level = "Sơ cấp",
                Content = "1 + 1 bằng mấy?",
                OptionA = "1",
                OptionB = "2",
                OptionC = "3",
                OptionD = "4",
                CorrectOption = "B"
            };
            Assert.IsType<OkObjectResult>(await controller.CreateQuestion(first));

            // Trùng hoàn toàn (dư khoảng trắng, khác hoa/thường) -> 409 Conflict
            var dup = new QuestionBank
            {
                Category = "Toán học",
                Level = "Trung cấp",
                Content = "  1   + 1   BẰNG MẤY? ",
                OptionA = " 1 ",
                OptionB = "2",
                OptionC = "3",
                OptionD = "4",
                CorrectOption = "B"
            };
            var dupRes = await controller.CreateQuestion(dup);
            Assert.IsType<ConflictObjectResult>(dupRes);

            // Cùng nội dung chữ nhưng khác ảnh -> cho phép
            var diffImage = new QuestionBank
            {
                Category = "Toán",
                Level = "Sơ cấp",
                Content = "1 + 1 bằng mấy?",
                OptionA = "1",
                OptionB = "2",
                OptionC = "3",
                OptionD = "4",
                CorrectOption = "B",
                ImageUrl = "/uploads/question-images/sample.png"
            };
            Assert.IsType<OkObjectResult>(await controller.CreateQuestion(diffImage));
            Assert.Equal(2, await db.QuestionBank.CountAsync());
        }

        [Fact]
        public async Task UpdateQuestion_AllowsSelfUpdate_AndBlocksConflictWithAnotherQuestion()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            var controller = CreateController(db);

            var q1 = new QuestionBank
            {
                Category = "Tin học",
                Level = "Sơ cấp",
                Content = "RAM là viết tắt của gì?",
                OptionA = "Random Access Memory",
                OptionB = "Read Access Memory",
                CorrectOption = "A"
            };
            var q2 = new QuestionBank
            {
                Category = "Tin học",
                Level = "Sơ cấp",
                Content = "CPU là viết tắt của gì?",
                OptionA = "Central Processing Unit",
                OptionB = "Control Power Unit",
                CorrectOption = "A"
            };
            await db.QuestionBank.AddRangeAsync(q1, q2);
            await db.SaveChangesAsync();

            // Sửa giải thích của chính q1 -> OK
            var selfUpdate = new QuestionBank
            {
                QuestionId = q1.QuestionId,
                Category = "Tin học",
                Level = "Trung cấp",
                Content = "RAM là viết tắt của gì?",
                OptionA = "Random Access Memory",
                OptionB = "Read Access Memory",
                CorrectOption = "A",
                Explanation = "Bộ nhớ truy cập ngẫu nhiên",
                IsActive = true
            };
            Assert.IsType<OkObjectResult>(await controller.UpdateQuestion(q1.QuestionId, selfUpdate));

            // Sửa q2 thành giống hệt q1 -> 409 Conflict
            var conflictUpdate = new QuestionBank
            {
                QuestionId = q2.QuestionId,
                Category = "Tin học",
                Level = "Sơ cấp",
                Content = "ram là viết tắt của gì?",
                OptionA = "random access memory",
                OptionB = "read access memory",
                CorrectOption = "A",
                IsActive = true
            };
            Assert.IsType<ConflictObjectResult>(await controller.UpdateQuestion(q2.QuestionId, conflictUpdate));
        }

        [Fact]
        public async Task DownloadImportTemplate_ProducesValidTemplateReadableByPreview()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            var controller = CreateController(db);

            var fileRes = Assert.IsType<FileContentResult>(controller.DownloadImportTemplate());
            Assert.Equal("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", fileRes.ContentType);
            Assert.NotEmpty(fileRes.FileContents);

            using var ms = new MemoryStream(fileRes.FileContents);
            var formFile = new FormFile(ms, 0, ms.Length, "file", "MauNhapCauHoi.xlsx");

            var previewRes = Assert.IsType<OkObjectResult>(
                await controller.PreviewExcelImport(formFile, defaultCategory: "Toán", defaultLevel: "Sơ cấp"));
            var json = ToJsonElement(previewRes.Value);
            Assert.Equal(2, json.GetProperty("totalRows").GetInt32());
            Assert.Equal(2, json.GetProperty("validCount").GetInt32());
            Assert.Equal(0, json.GetProperty("invalidCount").GetInt32());
        }

        [Fact]
        public async Task PreviewExcelImport_FlagsInvalidAndDuplicatesInFileAndDb()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            await db.QuestionBank.AddAsync(new QuestionBank
            {
                Category = "Lịch sử",
                Level = "Sơ cấp",
                Content = "Chiến thắng Điện Biên Phủ diễn ra năm nào?",
                OptionA = "1954",
                OptionB = "1975",
                CorrectOption = "A",
                IsActive = true
            });
            await db.SaveChangesAsync();

            var controller = CreateController(db);
            var formFile = CreateExcelFormFile("questions.xlsx", ws =>
            {
                ws.Cell(1, 1).Value = "Nội dung câu hỏi (*)";
                ws.Cell(1, 2).Value = "Đáp án A (*)";
                ws.Cell(1, 3).Value = "Đáp án B (*)";
                ws.Cell(1, 4).Value = "Đáp án C";
                ws.Cell(1, 5).Value = "Đáp án D";
                ws.Cell(1, 6).Value = "Đáp án đúng (*)";
                ws.Cell(1, 7).Value = "Danh mục";
                ws.Cell(1, 8).Value = "Độ khó";

                // Row 2: valid (uses defaultCategory & defaultLevel)
                ws.Cell(2, 1).Value = "Nước Việt Nam Dân chủ Cộng hòa ra đời năm nào?";
                ws.Cell(2, 2).Value = "1945";
                ws.Cell(2, 3).Value = "1954";
                ws.Cell(2, 6).Value = "A";

                // Row 3: duplicate_in_file (same as Row 2)
                ws.Cell(3, 1).Value = "  Nước Việt Nam   Dân chủ Cộng hòa ra đời năm nào? ";
                ws.Cell(3, 2).Value = "1945";
                ws.Cell(3, 3).Value = "1954";
                ws.Cell(3, 6).Value = "A";

                // Row 4: duplicate_in_db
                ws.Cell(4, 1).Value = "Chiến thắng Điện Biên Phủ diễn ra năm nào?";
                ws.Cell(4, 2).Value = "1954";
                ws.Cell(4, 3).Value = "1975";
                ws.Cell(4, 6).Value = "A";

                // Row 5: invalid (CorrectOption = C nhưng OptionC trống)
                ws.Cell(5, 1).Value = "Câu lỗi đáp án đúng";
                ws.Cell(5, 2).Value = "Đúng";
                ws.Cell(5, 3).Value = "Sai";
                ws.Cell(5, 6).Value = "C";
            });

            var res = Assert.IsType<OkObjectResult>(
                await controller.PreviewExcelImport(formFile, defaultCategory: "Lịch sử", defaultLevel: "Trung cấp"));
            var json = ToJsonElement(res.Value);

            Assert.Equal(4, json.GetProperty("totalRows").GetInt32());
            Assert.Equal(1, json.GetProperty("validCount").GetInt32());
            Assert.Equal(2, json.GetProperty("duplicateCount").GetInt32());
            Assert.Equal(1, json.GetProperty("invalidCount").GetInt32());

            var rows = json.GetProperty("rows");
            Assert.Equal("valid", rows[0].GetProperty("status").GetString());
            Assert.Equal("Lịch sử", rows[0].GetProperty("category").GetString());
            Assert.Equal("Trung cấp", rows[0].GetProperty("level").GetString());
            Assert.Equal("duplicate_in_file", rows[1].GetProperty("status").GetString());
            Assert.Equal("duplicate_in_db", rows[2].GetProperty("status").GetString());
            Assert.Equal("invalid", rows[3].GetProperty("status").GetString());
        }

        [Fact]
        public async Task PreviewExcelImport_RejectsNonXlsxAndMissingHeaders()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            var controller = CreateController(db);

            using var csvStream = new MemoryStream(new byte[] { 1, 2, 3 });
            var csvFile = new FormFile(csvStream, 0, csvStream.Length, "file", "questions.csv");
            Assert.IsType<BadRequestObjectResult>(await controller.PreviewExcelImport(csvFile));

            var badHeaderFile = CreateExcelFormFile("bad.xlsx", ws =>
            {
                ws.Cell(1, 1).Value = "Cột lạ";
                ws.Cell(2, 1).Value = "Dữ liệu";
            });
            Assert.IsType<BadRequestObjectResult>(await controller.PreviewExcelImport(badHeaderFile));
        }

        [Fact]
        public async Task CommitExcelImport_SkipsDuplicatesAndAttachesToExamAtomically()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);

            var existingQ = new QuestionBank
            {
                Category = "Toán",
                Level = "Sơ cấp",
                Content = "Câu đã có sẵn",
                OptionA = "1",
                OptionB = "2",
                CorrectOption = "A",
                IsActive = true
            };
            var exam = new Exam
            {
                Title = "Đề Import Excel",
                Category = "Toán",
                Level = "Sơ cấp",
                TimeLimit = 30,
                TotalScore = 10,
                Status = "Draft",
                CreatedBy = "admin",
                CreatedAt = DateTime.Now
            };
            await db.QuestionBank.AddAsync(existingQ);
            await db.Exams.AddAsync(exam);
            await db.SaveChangesAsync();

            await db.ExamQuestions.AddAsync(new ExamQuestion
            {
                ExamId = exam.ExamId,
                QuestionId = existingQ.QuestionId,
                OrderIndex = 1
            });
            await db.SaveChangesAsync();

            var controller = CreateController(db);
            var request = new CommitExcelImportRequest
            {
                ExamId = exam.ExamId,
                Items = new List<ExcelImportCommitItem>
                {
                    new()
                    {
                        Content = "Câu đã có sẵn",
                        OptionA = "1",
                        OptionB = "2",
                        CorrectOption = "A",
                        Category = "Toán",
                        Level = "Sơ cấp"
                    },
                    new()
                    {
                        Content = "Câu mới số 1",
                        OptionA = "Đúng",
                        OptionB = "Sai",
                        CorrectOption = "A",
                        Category = "Toán",
                        Level = "Sơ cấp"
                    },
                    new()
                    {
                        Content = "Câu mới số 1",
                        OptionA = "Đúng",
                        OptionB = "Sai",
                        CorrectOption = "A",
                        Category = "Toán",
                        Level = "Sơ cấp"
                    },
                    new()
                    {
                        Content = "Câu mới số 2",
                        OptionA = "10",
                        OptionB = "20",
                        OptionC = "30",
                        CorrectOption = "C",
                        Category = "Toán",
                        Level = "Trung cấp"
                    }
                }
            };

            var res = Assert.IsType<OkObjectResult>(await controller.CommitExcelImport(request));
            var json = ToJsonElement(res.Value);

            Assert.Equal(2, json.GetProperty("insertedCount").GetInt32());
            Assert.Equal(2, json.GetProperty("skippedDuplicateCount").GetInt32());
            Assert.Equal(0, json.GetProperty("skippedInvalidCount").GetInt32());
            Assert.Equal(2, json.GetProperty("attachedToExamCount").GetInt32());

            var examLinks = await db.ExamQuestions
                .AsNoTracking()
                .Where(eq => eq.ExamId == exam.ExamId)
                .OrderBy(eq => eq.OrderIndex)
                .ToListAsync();

            Assert.Equal(3, examLinks.Count);
            Assert.Equal(new int?[] { 1, 2, 3 }, examLinks.Select(l => l.OrderIndex).ToArray());
        }

        [Fact]
        public async Task UpdateQuestion_CanReplaceAndClearImage_AndDeleteQuestionWithImageWorks()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            var controller = CreateController(db);

            var q = new QuestionBank
            {
                Category = "Toán",
                Level = "Sơ cấp",
                Content = "Quan sát hình vẽ sau",
                OptionA = "Hình A",
                OptionB = "Hình B",
                CorrectOption = "A",
                ImageUrl = "/uploads/question-images/nonexistent-test-old.png",
                IsActive = true
            };
            await db.QuestionBank.AddAsync(q);
            await db.SaveChangesAsync();

            // 1. Thay ảnh mới
            var replacePayload = new QuestionBank
            {
                QuestionId = q.QuestionId,
                Category = "Toán",
                Level = "Sơ cấp",
                Content = "Quan sát hình vẽ sau",
                OptionA = "Hình A",
                OptionB = "Hình B",
                CorrectOption = "A",
                ImageUrl = "/uploads/question-images/nonexistent-test-new.png",
                IsActive = true
            };
            Assert.IsType<OkObjectResult>(await controller.UpdateQuestion(q.QuestionId, replacePayload));
            var afterReplace = await db.QuestionBank.AsNoTracking().SingleAsync(x => x.QuestionId == q.QuestionId);
            Assert.Equal("/uploads/question-images/nonexistent-test-new.png", afterReplace.ImageUrl);

            // 2. Xóa ảnh bằng chuỗi rỗng "" -> ImageUrl phải trở thành null
            var clearPayload = new QuestionBank
            {
                QuestionId = q.QuestionId,
                Category = "Toán",
                Level = "Sơ cấp",
                Content = "Quan sát hình vẽ sau",
                OptionA = "Hình A",
                OptionB = "Hình B",
                CorrectOption = "A",
                ImageUrl = "",
                IsActive = true
            };
            Assert.IsType<OkObjectResult>(await controller.UpdateQuestion(q.QuestionId, clearPayload));
            var afterClear = await db.QuestionBank.AsNoTracking().SingleAsync(x => x.QuestionId == q.QuestionId);
            Assert.Null(afterClear.ImageUrl);

            // 3. Xóa câu hỏi có ảnh (không gắn trong đề) -> thành công
            var qWithImg = new QuestionBank
            {
                Category = "Toán",
                Level = "Sơ cấp",
                Content = "Câu hỏi có ảnh cần xóa",
                OptionA = "Đúng",
                OptionB = "Sai",
                CorrectOption = "A",
                ImageUrl = "/uploads/question-images/nonexistent-delete.png",
                IsActive = true
            };
            await db.QuestionBank.AddAsync(qWithImg);
            await db.SaveChangesAsync();

            Assert.IsType<OkObjectResult>(await controller.DeleteQuestion(qWithImg.QuestionId));
            Assert.Null(await db.QuestionBank.AsNoTracking().FirstOrDefaultAsync(x => x.QuestionId == qWithImg.QuestionId));
        }

        [Fact]
        public async Task ExportQuestions_MatchesImportFormat_AndCanRoundTripThroughPreview()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            await db.QuestionBank.AddRangeAsync(
                new QuestionBank
                {
                    Category = "Math",
                    Level = "Sơ cấp",
                    Content = "2 + 3 bằng mấy?",
                    OptionA = "4",
                    OptionB = "5",
                    OptionC = "6",
                    OptionD = "7",
                    CorrectOption = "B",
                    Explanation = "2 + 3 = 5",
                    IsActive = true
                },
                new QuestionBank
                {
                    Category = "Tin học",
                    Level = "Trung cấp",
                    Content = "HTTP là giao thức truyền tải siêu văn bản, đúng hay sai?",
                    OptionA = "Đúng",
                    OptionB = "Sai",
                    CorrectOption = "A",
                    IsActive = true
                });
            await db.SaveChangesAsync();

            var controller = CreateController(db);
            var exportRes = Assert.IsType<FileContentResult>(
                await controller.ExportQuestions(category: "All", level: "All", search: null));

            using (var ms = new MemoryStream(exportRes.FileContents))
            using (var wb = new XLWorkbook(ms))
            {
                var ws = wb.Worksheet("MauNhapCauHoi");
                Assert.Equal("Nội dung câu hỏi (*)", ws.Cell(1, 1).GetString());
                Assert.Equal("Đáp án A (*)", ws.Cell(1, 2).GetString());
                Assert.Equal("Đáp án B (*)", ws.Cell(1, 3).GetString());
                Assert.Equal("Đáp án C", ws.Cell(1, 4).GetString());
                Assert.Equal("Đáp án D", ws.Cell(1, 5).GetString());
                Assert.Equal("Đáp án đúng (*)", ws.Cell(1, 6).GetString());
                Assert.Equal("Danh mục (*)", ws.Cell(1, 7).GetString());
                Assert.Equal("Độ khó", ws.Cell(1, 8).GetString());
                Assert.Equal("Giải thích", ws.Cell(1, 9).GetString());
                Assert.Equal("Ảnh", ws.Cell(1, 10).GetString());
                Assert.True(string.IsNullOrEmpty(ws.Cell(1, 11).GetString()));
            }

            // Upload chính file vừa export vào PreviewExcelImport -> đọc được đủ 2 dòng và nhận diện trùng DB
            using var previewStream = new MemoryStream(exportRes.FileContents);
            var formFile = new FormFile(previewStream, 0, previewStream.Length, "file", "QuestionBank.xlsx");
            var previewRes = Assert.IsType<OkObjectResult>(await controller.PreviewExcelImport(formFile));
            var json = ToJsonElement(previewRes.Value);

            Assert.Equal(2, json.GetProperty("totalRows").GetInt32());
            Assert.Equal(2, json.GetProperty("duplicateCount").GetInt32());
            Assert.Equal(0, json.GetProperty("invalidCount").GetInt32());
            Assert.Equal("duplicate_in_db", json.GetProperty("rows")[0].GetProperty("status").GetString());
        }

        private sealed class FakeWebHostEnvironment : IWebHostEnvironment
        {
            public string WebRootPath { get; set; } = string.Empty;
            public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
            public string ApplicationName { get; set; } = "QuizApi.Tests";
            public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
            public string ContentRootPath { get; set; } = string.Empty;
            public string EnvironmentName { get; set; } = "Development";
        }

        [Fact]
        public async Task ExcelImportAndExport_PreservesAndExtractsEmbeddedImages()
        {
            var tempRoot = Path.Combine(Path.GetTempPath(), $"quiz_excel_img_test_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempRoot);

            try
            {
                // 1x1 valid PNG bytes
                var pngBytes = Convert.FromBase64String(
                    "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");

                await using var conn = CreateConnection();
                await using var db = CreateContext(conn);

                var services = new ServiceCollection();
                services.AddSingleton<IWebHostEnvironment>(new FakeWebHostEnvironment
                {
                    WebRootPath = tempRoot,
                    ContentRootPath = tempRoot
                });
                var serviceProvider = services.BuildServiceProvider();

                var controller = CreateController(db);
                controller.ControllerContext.HttpContext.RequestServices = serviceProvider;

                // 1. Tạo file Excel 10 cột có ảnh nhúng ở cột 10 ("Ảnh")
                var excelFile = CreateExcelFormFile("with_images.xlsx", ws =>
                {
                    ws.Cell(1, 1).Value = "Nội dung câu hỏi (*)";
                    ws.Cell(1, 2).Value = "Đáp án A (*)";
                    ws.Cell(1, 3).Value = "Đáp án B (*)";
                    ws.Cell(1, 6).Value = "Đáp án đúng (*)";
                    ws.Cell(1, 7).Value = "Danh mục";
                    ws.Cell(1, 8).Value = "Độ khó";
                    ws.Cell(1, 10).Value = "Ảnh";

                    ws.Cell(2, 1).Value = "Hình bên dưới là màu gì?";
                    ws.Cell(2, 2).Value = "Đỏ";
                    ws.Cell(2, 3).Value = "Xanh";
                    ws.Cell(2, 6).Value = "A";
                    ws.Cell(2, 7).Value = "Mỹ thuật";
                    ws.Cell(2, 8).Value = "Sơ cấp";

                    using var picMs = new MemoryStream(pngBytes);
                    ws.AddPicture(picMs).MoveTo(ws.Cell(2, 10)).WithSize(40, 40);
                });

                // Preview phải trích xuất được ảnh base64
                var previewRes = Assert.IsType<OkObjectResult>(await controller.PreviewExcelImport(excelFile));
                var previewJson = ToJsonElement(previewRes.Value);
                Assert.Equal(1, previewJson.GetProperty("validCount").GetInt32());

                var row0 = previewJson.GetProperty("rows")[0];
                var base64 = row0.GetProperty("imageBase64").GetString();
                Assert.False(string.IsNullOrWhiteSpace(base64));
                Assert.Equal(".png", row0.GetProperty("imageExtension").GetString());

                // 2. Commit lưu câu hỏi kèm ảnh nhúng vào wwwroot/uploads/question-images/
                var commitRes = Assert.IsType<OkObjectResult>(await controller.CommitExcelImport(new CommitExcelImportRequest
                {
                    Items = new List<ExcelImportCommitItem>
                    {
                        new()
                        {
                            Content = row0.GetProperty("content").GetString(),
                            OptionA = row0.GetProperty("optionA").GetString(),
                            OptionB = row0.GetProperty("optionB").GetString(),
                            CorrectOption = row0.GetProperty("correctOption").GetString(),
                            Category = row0.GetProperty("category").GetString(),
                            Level = row0.GetProperty("level").GetString(),
                            ImageBase64 = base64,
                            ImageExtension = ".png"
                        }
                    }
                }));

                var savedQuestion = await db.QuestionBank.AsNoTracking().SingleAsync();
                Assert.NotNull(savedQuestion.ImageUrl);
                Assert.StartsWith("/uploads/question-images/", savedQuestion.ImageUrl);

                var savedDiskFile = Path.Combine(tempRoot, savedQuestion.ImageUrl.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));
                Assert.True(File.Exists(savedDiskFile));

                // 3. Export ra Excel phải nhúng lại ảnh ở cột 10 (không có cột 11)
                var exportRes = Assert.IsType<FileContentResult>(
                    await controller.ExportQuestions(category: "All", level: "All", search: null));
                using (var ms = new MemoryStream(exportRes.FileContents))
                using (var wb = new XLWorkbook(ms))
                {
                    var ws = wb.Worksheet("MauNhapCauHoi");
                    Assert.Single(ws.Pictures);
                    Assert.True(string.IsNullOrEmpty(ws.Cell(1, 11).GetString()));
                }

                // 4. Import ngược lại chính file Export -> nhận diện đúng duplicate_in_db (không nhân bản ảnh)
                using var roundTripMs = new MemoryStream(exportRes.FileContents);
                var roundTripFile = new FormFile(roundTripMs, 0, roundTripMs.Length, "file", "QuestionBank.xlsx");
                var rtPreviewRes = Assert.IsType<OkObjectResult>(await controller.PreviewExcelImport(roundTripFile));
                var rtJson = ToJsonElement(rtPreviewRes.Value);
                Assert.Equal(1, rtJson.GetProperty("duplicateCount").GetInt32());
                Assert.Equal("duplicate_in_db", rtJson.GetProperty("rows")[0].GetProperty("status").GetString());

                // 5. Câu mới nhưng dùng lại chính ảnh PNG cũ -> Commit tái sử dụng file ảnh trên đĩa, không tạo file thừa
                var reuseFile = CreateExcelFormFile("reuse_hash.xlsx", ws =>
                {
                    ws.Cell(1, 1).Value = "Nội dung câu hỏi (*)";
                    ws.Cell(1, 2).Value = "Đáp án A (*)";
                    ws.Cell(1, 3).Value = "Đáp án B (*)";
                    ws.Cell(1, 6).Value = "Đáp án đúng (*)";
                    ws.Cell(1, 7).Value = "Danh mục";
                    ws.Cell(1, 8).Value = "Độ khó";
                    ws.Cell(1, 10).Value = "Ảnh";

                    ws.Cell(2, 1).Value = "Câu hỏi mới nhưng dùng ảnh giống câu trước?";
                    ws.Cell(2, 2).Value = "Đúng";
                    ws.Cell(2, 3).Value = "Sai";
                    ws.Cell(2, 6).Value = "A";
                    ws.Cell(2, 7).Value = "Mỹ thuật";
                    ws.Cell(2, 8).Value = "Sơ cấp";

                    using var picMs = new MemoryStream(pngBytes);
                    ws.AddPicture(picMs).MoveTo(ws.Cell(2, 10)).WithSize(40, 40);
                });
                var reusePreviewRes = Assert.IsType<OkObjectResult>(await controller.PreviewExcelImport(reuseFile));
                var reusePreviewJson = ToJsonElement(reusePreviewRes.Value);
                Assert.Equal(1, reusePreviewJson.GetProperty("validCount").GetInt32());
                var reuseBase64 = reusePreviewJson.GetProperty("rows")[0].GetProperty("imageBase64").GetString();

                await controller.CommitExcelImport(new CommitExcelImportRequest
                {
                    Items = new List<ExcelImportCommitItem>
                    {
                        new()
                        {
                            Content = "Câu hỏi mới nhưng dùng ảnh giống câu trước?",
                            OptionA = "Đúng",
                            OptionB = "Sai",
                            CorrectOption = "A",
                            Category = "Mỹ thuật",
                            Level = "Sơ cấp",
                            ImageBase64 = reuseBase64,
                            ImageExtension = ".png"
                        }
                    }
                });

                var allQuestions = await db.QuestionBank.AsNoTracking().OrderBy(q => q.QuestionId).ToListAsync();
                Assert.Equal(2, allQuestions.Count);
                Assert.Equal(savedQuestion.ImageUrl, allQuestions[1].ImageUrl);
                var filesOnDisk = Directory.GetFiles(Path.Combine(tempRoot, "uploads", "question-images"));
                Assert.Single(filesOnDisk);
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
        public async Task ExcelImport_ExtractsPlaceInCellImages_ViaRichDataXml()
        {
            var pngBytes = Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");

            // Tạo file Excel cơ bản bằng ClosedXML rồi chèn cấu trúc Place in Cell (vm + metadata.xml + richData/*)
            byte[] xlsxBytes;
            using (var wb = new XLWorkbook())
            {
                var ws = wb.Worksheets.Add("MauNhapCauHoi");
                ws.Cell(1, 1).Value = "Nội dung câu hỏi (*)";
                ws.Cell(1, 2).Value = "Đáp án A (*)";
                ws.Cell(1, 3).Value = "Đáp án B (*)";
                ws.Cell(1, 6).Value = "Đáp án đúng (*)";
                ws.Cell(1, 7).Value = "Danh mục";
                ws.Cell(1, 8).Value = "Độ khó";
                ws.Cell(1, 10).Value = "Ảnh";

                ws.Cell(2, 1).Value = "Câu hỏi dùng Place in Cell?";
                ws.Cell(2, 2).Value = "Đúng";
                ws.Cell(2, 3).Value = "Sai";
                ws.Cell(2, 6).Value = "A";
                ws.Cell(2, 7).Value = "Tin học";
                ws.Cell(2, 8).Value = "Sơ cấp";
                ws.Cell(2, 10).Value = "#VALUE!";

                using var ms = new MemoryStream();
                wb.SaveAs(ms);
                xlsxBytes = ms.ToArray();
            }

            using var zipMs = new MemoryStream();
            zipMs.Write(xlsxBytes, 0, xlsxBytes.Length);
            using (var zip = new ZipArchive(zipMs, ZipArchiveMode.Update, leaveOpen: true))
            {
                // Gắn vm="1" vào ô J2 trên sheet1.xml
                var sheetEntry = zip.GetEntry("xl/worksheets/sheet1.xml")!;
                XDocument sheetDoc;
                using (var s = sheetEntry.Open()) sheetDoc = XDocument.Load(s);
                var j2 = sheetDoc.Descendants().First(e => e.Name.LocalName == "c" && e.Attribute("r")?.Value == "J2");
                j2.SetAttributeValue("vm", "1");
                j2.SetAttributeValue("t", "e");
                sheetEntry.Delete();
                var newSheetEntry = zip.CreateEntry("xl/worksheets/sheet1.xml");
                using (var s = newSheetEntry.Open()) sheetDoc.Save(s);

                void WriteEntry(string name, string xml)
                {
                    var e = zip.CreateEntry(name);
                    using var w = new StreamWriter(e.Open(), Encoding.UTF8);
                    w.Write(xml);
                }

                WriteEntry("xl/metadata.xml", @"<?xml version=""1.0"" encoding=""UTF-8"" standalone=""yes""?>
<metadata xmlns=""http://schemas.openxmlformats.org/spreadsheetml/2006/main"" xmlns:xlrd=""http://schemas.microsoft.com/office/spreadsheetml/2017/richdata"">
  <metadataTypes count=""1""><metadataType name=""XLRICHVALUE"" minSupportedVersion=""120000""/></metadataTypes>
  <futureMetadata name=""XLRICHVALUE"" count=""1""><bk><extLst><ext uri=""{3E2802C4-A4D2-4D8B-9148-E3BE6C30E623}""><xlrd:rvb i=""0""/></ext></extLst></bk></futureMetadata>
  <valueMetadata count=""1""><bk><rc t=""1"" v=""0""/></bk></valueMetadata>
</metadata>");

                WriteEntry("xl/richData/rdrichvaluestructure.xml", @"<?xml version=""1.0"" encoding=""UTF-8"" standalone=""yes""?>
<rvStructures xmlns=""http://schemas.microsoft.com/office/spreadsheetml/2017/richdata"" count=""1"">
  <s t=""_localImage""><k n=""_rvRel:LocalImageIdentifier"" t=""i""/><k n=""CalcOrigin"" t=""i""/></s>
</rvStructures>");

                WriteEntry("xl/richData/rdrichvalue.xml", @"<?xml version=""1.0"" encoding=""UTF-8"" standalone=""yes""?>
<rvData xmlns=""http://schemas.openxmlformats.org/office/spreadsheetml/2017/richdata"" count=""1"">
  <rv s=""0""><v>0</v><v>5</v></rv>
</rvData>");

                WriteEntry("xl/richData/richValueRel.xml", @"<?xml version=""1.0"" encoding=""UTF-8"" standalone=""yes""?>
<richValueRels xmlns=""http://schemas.microsoft.com/office/spreadsheetml/2022/richvaluerel"" xmlns:r=""http://schemas.openxmlformats.org/officeDocument/2006/relationships"">
  <rel r:id=""rId1""/>
</richValueRels>");

                WriteEntry("xl/richData/_rels/richValueRel.xml.rels", @"<?xml version=""1.0"" encoding=""UTF-8"" standalone=""yes""?>
<Relationships xmlns=""http://schemas.openxmlformats.org/package/2006/relationships"">
  <Relationship Id=""rId1"" Type=""http://schemas.openxmlformats.org/officeDocument/2006/relationships/image"" Target=""../media/image1.png""/>
</Relationships>");

                var mediaEntry = zip.CreateEntry("xl/media/image1.png");
                using var msMedia = mediaEntry.Open();
                msMedia.Write(pngBytes, 0, pngBytes.Length);
            }

            zipMs.Position = 0;
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            var controller = CreateController(db);

            var formFile = new FormFile(zipMs, 0, zipMs.Length, "file", "place_in_cell.xlsx");
            var res = Assert.IsType<OkObjectResult>(await controller.PreviewExcelImport(formFile));
            var json = ToJsonElement(res.Value);

            Assert.Equal(1, json.GetProperty("validCount").GetInt32());
            var row0 = json.GetProperty("rows")[0];
            Assert.Equal(Convert.ToBase64String(pngBytes), row0.GetProperty("imageBase64").GetString());
            Assert.Equal(".png", row0.GetProperty("imageExtension").GetString());
        }

        [Fact]
        public async Task ExcelImport_FlagsConflictWhenImageCellHasBothPictureAndUrlText()
        {
            var pngBytes = Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");

            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            var controller = CreateController(db);

            var conflictFile = CreateExcelFormFile("conflict_image.xlsx", ws =>
            {
                ws.Cell(1, 1).Value = "Nội dung câu hỏi (*)";
                ws.Cell(1, 2).Value = "Đáp án A (*)";
                ws.Cell(1, 3).Value = "Đáp án B (*)";
                ws.Cell(1, 6).Value = "Đáp án đúng (*)";
                ws.Cell(1, 7).Value = "Danh mục";
                ws.Cell(1, 8).Value = "Độ khó";
                ws.Cell(1, 10).Value = "Ảnh";

                ws.Cell(2, 1).Value = "Câu xung đột ảnh?";
                ws.Cell(2, 2).Value = "A";
                ws.Cell(2, 3).Value = "B";
                ws.Cell(2, 6).Value = "A";
                ws.Cell(2, 7).Value = "Tin học";
                ws.Cell(2, 8).Value = "Sơ cấp";
                ws.Cell(2, 10).Value = "https://example.com/other.png";

                using var picMs = new MemoryStream(pngBytes);
                ws.AddPicture(picMs).MoveTo(ws.Cell(2, 10)).WithSize(40, 40);
            });

            var res = Assert.IsType<OkObjectResult>(await controller.PreviewExcelImport(conflictFile));
            var json = ToJsonElement(res.Value);
            Assert.Equal(1, json.GetProperty("invalidCount").GetInt32());
            Assert.Equal("invalid", json.GetProperty("rows")[0].GetProperty("status").GetString());
        }

        private sealed class StubHttpMessageHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
            public List<Uri> RequestedUris { get; } = new();

            public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
            {
                _responder = responder;
            }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (request.RequestUri != null)
                {
                    RequestedUris.Add(request.RequestUri);
                }
                return Task.FromResult(_responder(request));
            }
        }

        private static Task<IPAddress[]> PublicDnsStub(string host, CancellationToken _)
            => Task.FromResult(new[] { IPAddress.Parse("104.18.0.1") });

        [Theory]
        [InlineData("http://localhost/secret.png")]
        [InlineData("http://127.0.0.1:8080/secret.png")]
        [InlineData("http://169.254.169.254/latest/meta-data/")]
        [InlineData("http://10.0.0.5/internal.png")]
        [InlineData("http://172.16.0.10/internal.png")]
        [InlineData("http://192.168.1.1/internal.png")]
        [InlineData("http://[::1]/loopback.png")]
        [InlineData("http://internal.local/secret.png")]
        public async Task ExportQuestions_BlocksLocalhostAndPrivateIpUrls_WithoutMakingHttpRequest(string blockedUrl)
        {
            var handler = new StubHttpMessageHandler(_ => throw new InvalidOperationException("HTTP request should not be sent for blocked host."));
            using var httpClient = new HttpClient(handler);

            var questions = new List<QuestionBank>
            {
                new()
                {
                    Content = "Câu hỏi SSRF?",
                    OptionA = "A",
                    OptionB = "B",
                    CorrectOption = "A",
                    Category = "IT",
                    Level = "Sơ cấp",
                    ImageUrl = blockedUrl
                }
            };

            var bytes = await QuestionExcelHelper.GenerateQuestionsExportWorkbookCoreAsync(
                questions,
                webRootPath: Path.GetTempPath(),
                customHttpClient: httpClient,
                dnsResolver: PublicDnsStub);

            Assert.Empty(handler.RequestedUris);

            using var wb = new XLWorkbook(new MemoryStream(bytes));
            var ws = wb.Worksheet("MauNhapCauHoi");
            Assert.Empty(ws.Pictures);
            Assert.Equal(blockedUrl, ws.Cell(2, 10).GetFormattedString());
        }

        [Fact]
        public async Task ExportQuestions_BlocksDnsResolutionToPrivateIp()
        {
            var handler = new StubHttpMessageHandler(_ => throw new InvalidOperationException("Should not connect when DNS resolves to private IP."));
            using var httpClient = new HttpClient(handler);

            var questions = new List<QuestionBank>
            {
                new()
                {
                    Content = "Câu hỏi DNS SSRF?",
                    OptionA = "A",
                    OptionB = "B",
                    CorrectOption = "A",
                    Category = "IT",
                    Level = "Sơ cấp",
                    ImageUrl = "https://evil-rebind.example.com/img.png"
                }
            };

            var bytes = await QuestionExcelHelper.GenerateQuestionsExportWorkbookCoreAsync(
                questions,
                webRootPath: Path.GetTempPath(),
                customHttpClient: httpClient,
                dnsResolver: (_, _) => Task.FromResult(new[] { IPAddress.Parse("10.10.10.10") }));

            Assert.Empty(handler.RequestedUris);
            using var wb = new XLWorkbook(new MemoryStream(bytes));
            Assert.Empty(wb.Worksheet("MauNhapCauHoi").Pictures);
        }

        [Theory]
        [InlineData("http://127.0.0.1/admin.png")]
        [InlineData("http://169.254.169.254/latest/meta-data/")]
        [InlineData("http://192.168.0.1/router.png")]
        public async Task ExportQuestions_BlocksRedirectToInternalAddress(string redirectTarget)
        {
            var handler = new StubHttpMessageHandler(req =>
            {
                var res = new HttpResponseMessage(HttpStatusCode.Found);
                res.Headers.Location = new Uri(redirectTarget);
                return res;
            });
            using var httpClient = new HttpClient(handler);

            var questions = new List<QuestionBank>
            {
                new()
                {
                    Content = "Câu hỏi redirect SSRF?",
                    OptionA = "A",
                    OptionB = "B",
                    CorrectOption = "A",
                    Category = "IT",
                    Level = "Sơ cấp",
                    ImageUrl = "https://cdn.example.com/start.png"
                }
            };

            var bytes = await QuestionExcelHelper.GenerateQuestionsExportWorkbookCoreAsync(
                questions,
                webRootPath: Path.GetTempPath(),
                customHttpClient: httpClient,
                dnsResolver: PublicDnsStub);

            Assert.Single(handler.RequestedUris);
            Assert.Equal("https://cdn.example.com/start.png", handler.RequestedUris[0].ToString());

            using var wb = new XLWorkbook(new MemoryStream(bytes));
            var ws = wb.Worksheet("MauNhapCauHoi");
            Assert.Empty(ws.Pictures);
            Assert.Equal("https://cdn.example.com/start.png", ws.Cell(2, 10).GetFormattedString());
        }

        [Fact]
        public async Task ExportQuestions_RejectsExternalImageExceedingMaxSize()
        {
            var oversizedPayload = new byte[QuestionExcelHelper.MaxImageBytes + 1024];
            // Add PNG header so only size limit rejects it
            oversizedPayload[0] = 0x89;
            oversizedPayload[1] = 0x50;
            oversizedPayload[2] = 0x4E;
            oversizedPayload[3] = 0x47;

            var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(oversizedPayload)
            });
            using var httpClient = new HttpClient(handler);

            var questions = new List<QuestionBank>
            {
                new()
                {
                    Content = "Câu hỏi ảnh quá lớn?",
                    OptionA = "A",
                    OptionB = "B",
                    CorrectOption = "A",
                    Category = "IT",
                    Level = "Sơ cấp",
                    ImageUrl = "https://res.cloudinary.com/demo/image/upload/huge.png"
                }
            };

            var bytes = await QuestionExcelHelper.GenerateQuestionsExportWorkbookCoreAsync(
                questions,
                webRootPath: Path.GetTempPath(),
                customHttpClient: httpClient,
                dnsResolver: PublicDnsStub);

            using var wb = new XLWorkbook(new MemoryStream(bytes));
            var ws = wb.Worksheet("MauNhapCauHoi");
            Assert.Empty(ws.Pictures);
            Assert.Equal("https://res.cloudinary.com/demo/image/upload/huge.png", ws.Cell(2, 10).GetFormattedString());
        }

        [Fact]
        public async Task ExportQuestions_EmbedsValidExternalCloudinaryImage()
        {
            var pngBytes = Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");

            var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(pngBytes)
            });
            using var httpClient = new HttpClient(handler);

            var questions = new List<QuestionBank>
            {
                new()
                {
                    Content = "Câu hỏi Cloudinary hợp lệ?",
                    OptionA = "A",
                    OptionB = "B",
                    CorrectOption = "A",
                    Category = "IT",
                    Level = "Sơ cấp",
                    ImageUrl = "https://res.cloudinary.com/demo/image/upload/sample.png"
                }
            };

            var bytes = await QuestionExcelHelper.GenerateQuestionsExportWorkbookCoreAsync(
                questions,
                webRootPath: Path.GetTempPath(),
                customHttpClient: httpClient,
                dnsResolver: PublicDnsStub);

            Assert.Single(handler.RequestedUris);
            using var wb = new XLWorkbook(new MemoryStream(bytes));
            var ws = wb.Worksheet("MauNhapCauHoi");
            Assert.Single(ws.Pictures);
        }

        [Fact]
        public async Task PreviewExcelImport_RejectsZipBombSingleEntryExceedingLimit()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            var controller = CreateController(db);

            // Tạo file ZIP nhỏ (~30KB nén) nhưng giải nén ra > 25MB (26MB zeros)
            var zipMs = new MemoryStream();
            using (var archive = new ZipArchive(zipMs, ZipArchiveMode.Create, leaveOpen: true))
            {
                var entry = archive.CreateEntry("xl/sharedStrings.xml", CompressionLevel.Optimal);
                using var es = entry.Open();
                var chunk = new byte[1024 * 1024];
                for (int i = 0; i < 26; i++)
                {
                    es.Write(chunk, 0, chunk.Length);
                }
            }
            zipMs.Position = 0;
            Assert.True(zipMs.Length < QuestionExcelHelper.MaxImportFileBytes);

            var formFile = new FormFile(zipMs, 0, zipMs.Length, "file", "zipbomb.xlsx");
            var badReq = Assert.IsType<BadRequestObjectResult>(await controller.PreviewExcelImport(formFile));
            var msg = ToJsonElement(badReq.Value).GetProperty("message").GetString();
            Assert.Contains("25MB", msg);
        }

        [Fact]
        public async Task PreviewExcelImport_RejectsZipWithExcessiveEntryCount()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            var controller = CreateController(db);

            var zipMs = new MemoryStream();
            using (var archive = new ZipArchive(zipMs, ZipArchiveMode.Create, leaveOpen: true))
            {
                for (int i = 0; i <= QuestionExcelHelper.MaxZipEntryCount; i++)
                {
                    var entry = archive.CreateEntry($"xl/media/empty_{i}.txt", CompressionLevel.Optimal);
                    using var es = entry.Open();
                    es.WriteByte((byte)'x');
                }
            }
            zipMs.Position = 0;

            var formFile = new FormFile(zipMs, 0, zipMs.Length, "file", "many_entries.xlsx");
            var badReq = Assert.IsType<BadRequestObjectResult>(await controller.PreviewExcelImport(formFile));
            var msg = ToJsonElement(badReq.Value).GetProperty("message").GetString();
            Assert.Contains("quá nhiều thành phần nén", msg);
        }

        [Fact]
        public async Task CommitExcelImport_ConcurrentRequests_DoNotInsertDuplicates()
        {
            await using var conn = CreateConnection();
            await using var db1 = CreateContext(conn);
            await using var db2 = CreateContext(conn);
            var controller1 = CreateController(db1);
            var controller2 = CreateController(db2);

            var req = new CommitExcelImportRequest
            {
                Items = new List<ExcelImportCommitItem>
                {
                    new()
                    {
                        Content = "Câu hỏi đồng thời 1?",
                        OptionA = "A",
                        OptionB = "B",
                        CorrectOption = "A",
                        Category = "IT",
                        Level = "Sơ cấp"
                    }
                }
            };

            var results = await Task.WhenAll(
                controller1.CommitExcelImport(req),
                controller2.CommitExcelImport(req));

            var insertedCounts = results
                .Select(r => ToJsonElement(Assert.IsType<OkObjectResult>(r).Value).GetProperty("insertedCount").GetInt32())
                .ToList();

            Assert.Equal(1, insertedCounts.Sum());
            Assert.Equal(1, await db1.QuestionBank.CountAsync());
        }

        private sealed class StreamingChunkedContent : HttpContent
        {
            private readonly int _chunkSize;
            private readonly int _totalChunks;
            public long BytesRead { get; private set; }

            public StreamingChunkedContent(int chunkSize, int totalChunks)
            {
                _chunkSize = chunkSize;
                _totalChunks = totalChunks;
            }

            protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
                => throw new NotSupportedException();

            protected override Task<Stream> CreateContentReadStreamAsync()
                => Task.FromResult<Stream>(new ChunkedStream(this));

            protected override bool TryComputeLength(out long length)
            {
                length = 0;
                return false; // Simulate missing/chunked Content-Length
            }

            private sealed class ChunkedStream : Stream
            {
                private readonly StreamingChunkedContent _owner;
                private int _chunkIndex;

                public ChunkedStream(StreamingChunkedContent owner) => _owner = owner;

                public override bool CanRead => true;
                public override bool CanSeek => false;
                public override bool CanWrite => false;
                public override long Length => throw new NotSupportedException();
                public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
                public override void Flush() { }
                public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
                public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
                public override void SetLength(long value) => throw new NotSupportedException();
                public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

                public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
                {
                    if (_chunkIndex >= _owner._totalChunks) return ValueTask.FromResult(0);
                    int toWrite = Math.Min(buffer.Length, _owner._chunkSize);
                    buffer.Span[..toWrite].Fill(0x41);
                    if (_chunkIndex == 0 && toWrite >= 4)
                    {
                        buffer.Span[0] = 0x89;
                        buffer.Span[1] = 0x50;
                        buffer.Span[2] = 0x4E;
                        buffer.Span[3] = 0x47;
                    }
                    _chunkIndex++;
                    _owner.BytesRead += toWrite;
                    return ValueTask.FromResult(toWrite);
                }
            }
        }

        [Fact]
        public async Task ExportQuestions_AbortsStreamingResponseExceedingMaxSize_WhenContentLengthMissing()
        {
            // 100MB stream, must abort right after > 5MB without reading the full 100MB
            var chunkedContent = new StreamingChunkedContent(chunkSize: 1024 * 1024, totalChunks: 1280);
            var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = chunkedContent
            });
            using var httpClient = new HttpClient(handler);

            var result = await QuestionExcelHelper.DownloadSafeExternalImageAsync(
                new Uri("https://cdn.example.com/stream.png"),
                httpClient,
                PublicDnsStub);

            Assert.Null(result);
            Assert.True(
                chunkedContent.BytesRead <= QuestionExcelHelper.MaxImageBytes + 81920,
                $"Stream should have aborted near 5MB, but read {chunkedContent.BytesRead} bytes.");
        }

        [Fact]
        public async Task CreateSafeExternalImageHttpClient_ConnectCallback_BlocksDnsRebindingToPrivateIp()
        {
            int dnsCalls = 0;
            Task<IPAddress[]> RebindingDns(string host, CancellationToken _)
            {
                int call = Interlocked.Increment(ref dnsCalls);
                // 1st call (pre-flight) returns public IP; 2nd call (ConnectCallback) rebinds to loopback
                return Task.FromResult(new[]
                {
                    call == 1 ? IPAddress.Parse("93.184.216.34") : IPAddress.Loopback
                });
            }

            using var safeClient = QuestionExcelHelper.CreateSafeExternalImageHttpClient(RebindingDns);
            var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
                QuestionExcelHelper.DownloadSafeExternalImageAsync(
                    new Uri("http://rebind-test.example.com/img.png"),
                    safeClient,
                    RebindingDns));

            var inner = Assert.IsType<InvalidOperationException>(ex.InnerException);
            Assert.Contains("chống SSRF", inner.Message);
            Assert.Equal(2, dnsCalls);
        }

        [Fact]
        public async Task PreviewExcelImport_RejectsZipBombTotalUncompressedExceeding100MB()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            var controller = CreateController(db);

            // 5 entries x 22MB = 110MB uncompressed (> 100MB limit), each < 25MB single entry limit
            var zipMs = new MemoryStream();
            using (var archive = new ZipArchive(zipMs, ZipArchiveMode.Create, leaveOpen: true))
            {
                var chunk = new byte[1024 * 1024];
                for (int e = 0; e < 5; e++)
                {
                    var entry = archive.CreateEntry($"xl/media/pad_{e}.bin", CompressionLevel.Optimal);
                    using var es = entry.Open();
                    for (int i = 0; i < 22; i++)
                    {
                        es.Write(chunk, 0, chunk.Length);
                    }
                }
            }
            zipMs.Position = 0;
            Assert.True(zipMs.Length < QuestionExcelHelper.MaxImportFileBytes);

            var formFile = new FormFile(zipMs, 0, zipMs.Length, "file", "total_bomb.xlsx");
            var badReq = Assert.IsType<BadRequestObjectResult>(await controller.PreviewExcelImport(formFile));
            var msg = ToJsonElement(badReq.Value).GetProperty("message").GetString();
            Assert.Contains("100MB", msg);
        }

        [Fact]
        public async Task ExportQuestions_ValidLocalImage_WorksWithAndWithoutTrailingWebRootSeparator()
        {
            var pngBytes = Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");

            var tempRoot = Path.Combine(Path.GetTempPath(), $"quiz_export_valid_{Guid.NewGuid():N}");
            var uploadsDir = Path.Combine(tempRoot, "uploads", "question-images");
            Directory.CreateDirectory(uploadsDir);
            var imgFile = Path.Combine(uploadsDir, "sample.png");
            await File.WriteAllBytesAsync(imgFile, pngBytes);

            try
            {
                var questions = new List<QuestionBank>
                {
                    new()
                    {
                        Content = "Câu hỏi ảnh local?",
                        OptionA = "A",
                        OptionB = "B",
                        CorrectOption = "A",
                        Category = "IT",
                        Level = "Sơ cấp",
                        ImageUrl = "/uploads/question-images/sample.png"
                    }
                };

                // 1) webRoot WITHOUT trailing separator
                var bytesNoSep = await QuestionExcelHelper.GenerateQuestionsExportWorkbookAsync(
                    questions,
                    webRootPath: tempRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                using (var wb1 = new XLWorkbook(new MemoryStream(bytesNoSep)))
                {
                    Assert.Single(wb1.Worksheet("MauNhapCauHoi").Pictures);
                }

                // 2) webRoot WITH trailing separator
                var bytesWithSep = await QuestionExcelHelper.GenerateQuestionsExportWorkbookAsync(
                    questions,
                    webRootPath: tempRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar);
                using (var wb2 = new XLWorkbook(new MemoryStream(bytesWithSep)))
                {
                    Assert.Single(wb2.Worksheet("MauNhapCauHoi").Pictures);
                }
            }
            finally
            {
                if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
            }
        }

        [Theory]
        [InlineData("/uploads/../../outside.png")]
        [InlineData("../outside.png")]
        [InlineData(@"\uploads\..\..\outside.png")]
        [InlineData(@"..\outside.png")]
        [InlineData("/uploads/../../{SIBLING_DIR}/outside.png")]
        public async Task ExportQuestions_BlocksLocalPathTraversalAndSiblingPrefixEscape(string traversalTemplate)
        {
            var pngBytes = Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");

            var parentDir = Path.Combine(Path.GetTempPath(), $"quiz_trav_{Guid.NewGuid():N}");
            var webRoot = Path.Combine(parentDir, "wwwroot");
            var siblingDirName = "wwwroot_secret";
            var siblingDir = Path.Combine(parentDir, siblingDirName);
            Directory.CreateDirectory(Path.Combine(webRoot, "uploads"));
            Directory.CreateDirectory(siblingDir);

            // Place real PNGs outside webRoot (in parentDir and in siblingDir sharing "wwwroot" prefix)
            await File.WriteAllBytesAsync(Path.Combine(parentDir, "outside.png"), pngBytes);
            await File.WriteAllBytesAsync(Path.Combine(siblingDir, "outside.png"), pngBytes);

            try
            {
                var imageUrl = traversalTemplate.Replace("{SIBLING_DIR}", siblingDirName);
                var questions = new List<QuestionBank>
                {
                    new()
                    {
                        Content = "Câu hỏi path traversal?",
                        OptionA = "A",
                        OptionB = "B",
                        CorrectOption = "A",
                        Category = "IT",
                        Level = "Sơ cấp",
                        ImageUrl = imageUrl
                    }
                };

                var bytes = await QuestionExcelHelper.GenerateQuestionsExportWorkbookAsync(questions, webRootPath: webRoot);
                using var wb = new XLWorkbook(new MemoryStream(bytes));
                var ws = wb.Worksheet("MauNhapCauHoi");
                Assert.Empty(ws.Pictures);
                Assert.Equal("Ảnh không tồn tại", ws.Cell(2, 10).GetFormattedString());
            }
            finally
            {
                if (Directory.Exists(parentDir)) Directory.Delete(parentDir, recursive: true);
            }
        }

        [Fact]
        public async Task ExportQuestions_BlocksRootedLocalImagePathOutsideWebRoot()
        {
            var pngBytes = Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");

            var parentDir = Path.Combine(Path.GetTempPath(), $"quiz_rooted_{Guid.NewGuid():N}");
            var webRoot = Path.Combine(parentDir, "wwwroot");
            var outsideFile = Path.Combine(parentDir, "rooted_outside.png");
            Directory.CreateDirectory(webRoot);
            await File.WriteAllBytesAsync(outsideFile, pngBytes);

            try
            {
                var questions = new List<QuestionBank>
                {
                    new()
                    {
                        Content = "Câu hỏi rooted path?",
                        OptionA = "A",
                        OptionB = "B",
                        CorrectOption = "A",
                        Category = "IT",
                        Level = "Sơ cấp",
                        ImageUrl = outsideFile
                    }
                };

                var bytes = await QuestionExcelHelper.GenerateQuestionsExportWorkbookAsync(questions, webRootPath: webRoot);
                using var wb = new XLWorkbook(new MemoryStream(bytes));
                var ws = wb.Worksheet("MauNhapCauHoi");
                Assert.Empty(ws.Pictures);
                Assert.Equal("Ảnh không tồn tại", ws.Cell(2, 10).GetFormattedString());
            }
            finally
            {
                if (Directory.Exists(parentDir)) Directory.Delete(parentDir, recursive: true);
            }
        }

        [Fact]
        public void ParseImportExcel_PreservesNewlinesIndentationAndLatex_WhileKeepingDuplicateDetection()
        {
            const string multilineCodeQuestion =
                "Đoạn mã sau in ra gì?\r\n```python\r\ndef add(a, b):\r\n    return a + b\r\nprint(add(2, 3))\r\n```";
            const string multilineExplanation =
                "Bước 1: Gọi `add(2, 3)`.\r\nBước 2: Kết quả là $2 + 3 = 5$.";

            var file = CreateExcelFormFile("multiline_questions.xlsx", ws =>
            {
                ws.Cell(1, 1).Value = "Nội dung câu hỏi (*)";
                ws.Cell(1, 2).Value = "Đáp án A (*)";
                ws.Cell(1, 3).Value = "Đáp án B (*)";
                ws.Cell(1, 4).Value = "Đáp án C";
                ws.Cell(1, 5).Value = "Đáp án D";
                ws.Cell(1, 6).Value = "Đáp án đúng (*)";
                ws.Cell(1, 7).Value = "Danh mục (*)";
                ws.Cell(1, 8).Value = "Độ khó";
                ws.Cell(1, 9).Value = "Giải thích";

                ws.Cell(2, 1).Value = multilineCodeQuestion;
                ws.Cell(2, 2).Value = "$5$";
                ws.Cell(2, 3).Value = "$6$";
                ws.Cell(2, 4).Value = "H<sub>2</sub>O";
                ws.Cell(2, 5).Value = "Dòng 1\r\nDòng 2";
                ws.Cell(2, 6).Value = "A";
                ws.Cell(2, 7).Value = "Lập trình";
                ws.Cell(2, 8).Value = "Trung cấp";
                ws.Cell(2, 9).Value = multilineExplanation;

                // Row 3: same logical content flattened to spaces -> must still be detected as duplicate
                ws.Cell(3, 1).Value = "Đoạn mã sau in ra gì? ```python def add(a, b): return a + b print(add(2, 3)) ```";
                ws.Cell(3, 2).Value = "$5$";
                ws.Cell(3, 3).Value = "$6$";
                ws.Cell(3, 4).Value = "H<sub>2</sub>O";
                ws.Cell(3, 5).Value = "Dòng 1 Dòng 2";
                ws.Cell(3, 6).Value = "A";
                ws.Cell(3, 7).Value = "Lập trình";
                ws.Cell(3, 8).Value = "Trung cấp";
            });

            using var stream = file.OpenReadStream();
            var parsed = QuestionExcelHelper.ParseExcelWorkbook(stream, null, null);

            Assert.Null(parsed.HeaderError);
            Assert.Equal(2, parsed.Rows.Count);

            var row1 = parsed.Rows[0];
            Assert.Equal("valid", row1.Status);
            Assert.Equal(
                "Đoạn mã sau in ra gì?\n```python\ndef add(a, b):\n    return a + b\nprint(add(2, 3))\n```",
                row1.Content);
            Assert.Equal("Dòng 1\nDòng 2", row1.OptionD);
            Assert.Equal("Bước 1: Gọi `add(2, 3)`.\nBước 2: Kết quả là $2 + 3 = 5$.", row1.Explanation);

            var row2 = parsed.Rows[1];
            Assert.Equal("duplicate_in_file", row2.Status);
            Assert.Equal(2, row2.DuplicateRowNumber);
        }

        [Fact]
        public async Task CreateQuestion_PreservesNewlinesAndCodeIndentation()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            var controller = CreateController(db);

            var q = new QuestionBank
            {
                Category = "Lập trình",
                Level = "Sơ cấp",
                Content = "Cho đoạn code:\r\n```csharp\r\nvar x = 10;\r\n    Console.WriteLine(x);\r\n```",
                OptionA = "`10`",
                OptionB = "`0`",
                CorrectOption = "A",
                Explanation = "Dòng 1\r\nDòng 2"
            };

            var result = await controller.CreateQuestion(q);
            Assert.IsType<OkObjectResult>(result);

            var saved = await db.QuestionBank.SingleAsync();
            Assert.Equal("Cho đoạn code:\n```csharp\nvar x = 10;\n    Console.WriteLine(x);\n```", saved.Content);
            Assert.Equal("Dòng 1\nDòng 2", saved.Explanation);
        }

        [Fact]
        public async Task GetAllQuestions_FlagsDuplicatesConsistentWithAiInventory_AndCreateBlocksShuffledNearDuplicate()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);

            var original = new QuestionBank
            {
                Category = "ASP.NET Core",
                Level = "Trung cấp",
                Content = "Vai trò mặc định của Kestrel trong một ứng dụng ASP.NET Core là gì?",
                OptionA = "ORM ánh xạ bảng SQL Server",
                OptionB = "Web server đa nền tảng lắng nghe HTTP",
                OptionC = "Trình quản lý gói NuGet",
                OptionD = "Bộ biên dịch Razor View",
                CorrectOption = "B",
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            };
            var duplicateRow = new QuestionBank
            {
                Category = "ASP.NET Core",
                Level = "Trung cấp",
                Content = "Vai trò mặc định của Kestrel trong một ứng dụng ASP.NET Core là gì?",
                OptionA = "ORM ánh xạ bảng SQL Server",
                OptionB = "Web server đa nền tảng lắng nghe HTTP",
                OptionC = "Trình quản lý gói NuGet",
                OptionD = "Bộ biên dịch Razor View",
                CorrectOption = "B",
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            };
            db.QuestionBank.AddRange(original, duplicateRow);
            await db.SaveChangesAsync();

            var controller = CreateController(db);

            // 1. GET /api/Questions phải đánh dấu duplicateRow trùng với original
            var listOk = Assert.IsType<OkObjectResult>(await controller.GetAllQuestions());
            var listJson = JsonDocument.Parse(JsonSerializer.Serialize(listOk.Value)).RootElement;
            Assert.Equal(2, listJson.GetArrayLength());
            var first = listJson.EnumerateArray().First(x => x.GetProperty("questionId").GetInt32() == original.QuestionId);
            var second = listJson.EnumerateArray().First(x => x.GetProperty("questionId").GetInt32() == duplicateRow.QuestionId);
            Assert.False(first.GetProperty("isDuplicate").GetBoolean());
            Assert.Equal(JsonValueKind.Null, first.GetProperty("duplicateOfQuestionId").ValueKind);
            Assert.True(second.GetProperty("isDuplicate").GetBoolean());
            Assert.Equal(original.QuestionId, second.GetProperty("duplicateOfQuestionId").GetInt32());

            // 2. POST /api/Questions chặn cả trường hợp thêm tiền tố "Câu 1:" và đảo thứ tự đáp án
            var shuffledDup = new QuestionBank
            {
                Category = "ASP.NET Core",
                Level = "Trung cấp",
                Content = "Câu 1: Vai trò mặc định của Kestrel trong một ứng dụng ASP.NET Core là gì?",
                OptionA = "Bộ biên dịch Razor View",
                OptionB = "Trình quản lý gói NuGet",
                OptionC = "Web server đa nền tảng lắng nghe HTTP",
                OptionD = "ORM ánh xạ bảng SQL Server",
                CorrectOption = "C",
                IsActive = true
            };
            var conflictRes = await controller.CreateQuestion(shuffledDup);
            Assert.IsType<ConflictObjectResult>(conflictRes);
        }
    }
}
