using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using ClosedXML.Excel;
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
    public class ExamImmutabilityAndCloneTests
    {
        private static QuizDbContext CreateContext(SqliteConnection connection)
        {
            var options = new DbContextOptionsBuilder<QuizDbContext>()
                .UseSqlite(connection)
                .Options;
            return new QuizDbContext(options);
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

        private static ExamsController CreateExamsController(QuizDbContext db, User user)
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
            ctrl.ControllerContext = CreateControllerContext(user.UserId, user.Username!, user.Role!);
            return ctrl;
        }

        private static QuestionsController CreateQuestionsController(QuizDbContext db, User admin)
        {
            var ctrl = new QuestionsController(db);
            ctrl.ControllerContext = CreateControllerContext(admin.UserId, admin.Username!, "Admin");
            return ctrl;
        }

        private static ExamResultsController CreateExamResultsController(QuizDbContext db, User user)
        {
            var services = new ServiceCollection().BuildServiceProvider();
            var wrongSvc = new WrongQuestionService(db, NullLogger<WrongQuestionService>.Instance, services);
            var finSvc = new ExamSessionFinalizationService(db, wrongSvc, NullLogger<ExamSessionFinalizationService>.Instance);
            var ctrl = new ExamResultsController(db, wrongSvc, NullLogger<ExamResultsController>.Instance, finSvc);
            ctrl.ControllerContext = CreateControllerContext(user.UserId, user.Username!, user.Role!);
            return ctrl;
        }

        private static JsonElement ToJson(object? value)
        {
            var json = JsonSerializer.Serialize(value, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }

        private static async Task<User> SeedUserAsync(QuizDbContext db, string username, string role = "User")
        {
            var user = new User
            {
                Username = username,
                PasswordHash = "hash",
                FullName = username,
                Email = $"{username}@test.local",
                Role = role,
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            };
            db.Users.Add(user);
            await db.SaveChangesAsync();
            return user;
        }

        private static async Task<(Exam Exam, List<QuestionBank> Questions)> SeedExamWithQuestionsAsync(
            QuizDbContext db,
            string title,
            int questionCount = 10,
            string status = "Published",
            string accessMode = "Public",
            int? approvedBy = null,
            double totalScore = 10.0)
        {
            var exam = new Exam
            {
                Title = title,
                Description = $"Mô tả {title}",
                Category = "Toán",
                Level = "Trung cấp",
                TimeLimit = 30,
                TotalScore = totalScore,
                Status = status,
                AccessMode = accessMode,
                CreatedBy = "admin",
                CreatedAt = new DateTime(2026, 12, 1, 9, 0, 0),
                ApprovedBy = approvedBy,
                ApprovedAt = approvedBy.HasValue ? new DateTime(2026, 12, 1, 10, 0, 0) : null
            };
            db.Exams.Add(exam);
            await db.SaveChangesAsync();

            var questions = new List<QuestionBank>();
            for (int i = 1; i <= questionCount; i++)
            {
                var q = new QuestionBank
                {
                    Category = "Toán",
                    Level = "Trung cấp",
                    Content = $"{title} - Câu hỏi số {i}?",
                    OptionA = $"Đáp án A-{i}",
                    OptionB = $"Đáp án B-{i}",
                    OptionC = $"Đáp án C-{i}",
                    OptionD = $"Đáp án D-{i}",
                    CorrectOption = "A",
                    Explanation = $"Giải thích câu {i}",
                    ScorePerQuestion = 1.0,
                    IsActive = true,
                    CreatedAt = new DateTime(2026, 12, 1, 8, 0, 0)
                };
                db.QuestionBank.Add(q);
                questions.Add(q);
            }
            await db.SaveChangesAsync();

            for (int i = 0; i < questions.Count; i++)
            {
                db.ExamQuestions.Add(new ExamQuestion
                {
                    ExamId = exam.ExamId,
                    QuestionId = questions[i].QuestionId,
                    OrderIndex = i + 1
                });
            }
            await db.SaveChangesAsync();

            return (exam, questions);
        }

        private static IFormFile CreateSingleQuestionExcelFile(string content)
        {
            using var wb = new XLWorkbook();
            var ws = wb.Worksheets.Add("Questions");
            ws.Cell(1, 1).Value = "Nội dung câu hỏi";
            ws.Cell(1, 2).Value = "Đáp án A";
            ws.Cell(1, 3).Value = "Đáp án B";
            ws.Cell(1, 4).Value = "Đáp án C";
            ws.Cell(1, 5).Value = "Đáp án D";
            ws.Cell(1, 6).Value = "Đáp án đúng";
            ws.Cell(1, 7).Value = "Danh mục";
            ws.Cell(1, 8).Value = "Cấp độ";
            ws.Cell(1, 9).Value = "Giải thích";

            ws.Cell(2, 1).Value = content;
            ws.Cell(2, 2).Value = "Lựa chọn A";
            ws.Cell(2, 3).Value = "Lựa chọn B";
            ws.Cell(2, 4).Value = "Lựa chọn C";
            ws.Cell(2, 5).Value = "Lựa chọn D";
            ws.Cell(2, 6).Value = "B";
            ws.Cell(2, 7).Value = "Toán";
            ws.Cell(2, 8).Value = "Trung cấp";
            ws.Cell(2, 9).Value = "Giải thích mới";

            var ms = new MemoryStream();
            wb.SaveAs(ms);
            ms.Position = 0;
            return new FormFile(ms, 0, ms.Length, "file", "import.xlsx");
        }

        [Fact]
        [Trait("Category", "Unit")]
        public async Task ExamQuestionMutations_Return409_WhenExamHasAttemptOrSnapshot()
        {
            await using var conn = TestSqliteSchemaHelper.CreateFullConnection();
            await using var db = CreateContext(conn);

            var admin = await SeedUserAsync(db, "admin_lock", "Admin");
            var student = await SeedUserAsync(db, "student_lock");
            var (exam, questions) = await SeedExamWithQuestionsAsync(db, "Đề Đã Thi", questionCount: 11, status: "Published", approvedBy: admin.UserId);

            var extraQ = new QuestionBank
            {
                Category = "Toán",
                Level = "Trung cấp",
                Content = "Câu hỏi bổ sung mới?",
                OptionA = "Opt A",
                OptionB = "Opt B",
                CorrectOption = "A",
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            };
            db.QuestionBank.Add(extraQ);
            await db.SaveChangesAsync();

            var resCtrl = CreateExamResultsController(db, student);
            Assert.IsType<OkObjectResult>(await resCtrl.StartExam(new StartExamRequest { ExamId = exam.ExamId }));

            var examsCtrl = CreateExamsController(db, admin);

            var addRes = Assert.IsType<ConflictObjectResult>(await examsCtrl.AddQuestion(exam.ExamId, extraQ.QuestionId, null));
            Assert.Equal("EXAM_ATTEMPT_LOCKED", ToJson(addRes.Value).GetProperty("code").GetString());

            var reversedIds = questions.Select(q => q.QuestionId).Reverse().ToList();
            var reorderRes = Assert.IsType<ConflictObjectResult>(await examsCtrl.ReorderQuestions(exam.ExamId, reversedIds));
            Assert.Equal("EXAM_ATTEMPT_LOCKED", ToJson(reorderRes.Value).GetProperty("code").GetString());

            var removeRes = Assert.IsType<ConflictObjectResult>(await examsCtrl.RemoveQuestion(exam.ExamId, questions[0].QuestionId));
            Assert.Equal("EXAM_ATTEMPT_LOCKED", ToJson(removeRes.Value).GetProperty("code").GetString());

            var persistedIds = await db.ExamQuestions
                .AsNoTracking()
                .Where(eq => eq.ExamId == exam.ExamId)
                .OrderBy(eq => eq.OrderIndex)
                .Select(eq => eq.QuestionId)
                .ToListAsync();
            Assert.Equal(questions.Select(q => q.QuestionId).ToList(), persistedIds);
        }

        [Fact]
        [Trait("Category", "Unit")]
        public async Task ImportExcelIntoExam_Returns409_WhenExamHasAttempt()
        {
            await using var conn = TestSqliteSchemaHelper.CreateFullConnection();
            await using var db = CreateContext(conn);

            var admin = await SeedUserAsync(db, "admin_excel", "Admin");
            var student = await SeedUserAsync(db, "student_excel");
            var (exam, _) = await SeedExamWithQuestionsAsync(db, "Đề Import Khóa", questionCount: 10, status: "Published", approvedBy: admin.UserId);

            var resCtrl = CreateExamResultsController(db, student);
            Assert.IsType<OkObjectResult>(await resCtrl.StartExam(new StartExamRequest { ExamId = exam.ExamId }));

            var qCtrl = CreateQuestionsController(db, admin);
            var file = CreateSingleQuestionExcelFile("Câu Excel thêm vào đề đã thi?");

            var previewRes = Assert.IsType<ConflictObjectResult>(await qCtrl.PreviewExcelImport(file, "Toán", "Trung cấp", exam.ExamId));
            Assert.Equal("EXAM_ATTEMPT_LOCKED", ToJson(previewRes.Value).GetProperty("code").GetString());

            var commitRes = Assert.IsType<ConflictObjectResult>(await qCtrl.CommitExcelImport(new CommitExcelImportRequest
            {
                ExamId = exam.ExamId,
                Items = new List<ExcelImportCommitItem>
                {
                    new()
                    {
                        Content = "Câu Excel commit vào đề đã thi?",
                        OptionA = "A",
                        OptionB = "B",
                        CorrectOption = "A",
                        Category = "Toán",
                        Level = "Trung cấp"
                    }
                }
            }));
            Assert.Equal("EXAM_ATTEMPT_LOCKED", ToJson(commitRes.Value).GetProperty("code").GetString());
        }

        [Fact]
        [Trait("Category", "Unit")]
        public async Task UpdateQuestion_BlocksSubstantiveEditEvenWhenAlsoInDraftClone_AllowsMetadataOrUnattempted()
        {
            await using var conn = TestSqliteSchemaHelper.CreateFullConnection();
            await using var db = CreateContext(conn);

            var admin = await SeedUserAsync(db, "admin_q", "Admin");
            var student = await SeedUserAsync(db, "student_q");
            var (examA, questionsA) = await SeedExamWithQuestionsAsync(db, "Đề A Đã Thi", questionCount: 10, status: "Published", approvedBy: admin.UserId);

            var q1 = questionsA[0];

            // Exam B is Draft (0 attempts) sharing Q1 and having an unattempted-only Q2
            var examB = new Exam
            {
                Title = "Đề B Nháp",
                Category = "Toán",
                Level = "Trung cấp",
                TimeLimit = 30,
                TotalScore = 10,
                Status = "Draft",
                AccessMode = "Public",
                CreatedBy = "admin",
                CreatedAt = DateTime.UtcNow
            };
            var q2 = new QuestionBank
            {
                Category = "Toán",
                Level = "Trung cấp",
                Content = "Câu Q2 chỉ thuộc đề B?",
                OptionA = "A",
                OptionB = "B",
                CorrectOption = "A",
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            };
            db.Exams.Add(examB);
            db.QuestionBank.Add(q2);
            await db.SaveChangesAsync();

            db.ExamQuestions.Add(new ExamQuestion { ExamId = examB.ExamId, QuestionId = q1.QuestionId, OrderIndex = 1 });
            db.ExamQuestions.Add(new ExamQuestion { ExamId = examB.ExamId, QuestionId = q2.QuestionId, OrderIndex = 2 });
            await db.SaveChangesAsync();

            var resCtrl = CreateExamResultsController(db, student);
            Assert.IsType<OkObjectResult>(await resCtrl.StartExam(new StartExamRequest { ExamId = examA.ExamId }));

            var qCtrl = CreateQuestionsController(db, admin);

            // Changing CorrectOption on Q1 -> 409 QUESTION_LOCKED_BY_ATTEMPTS
            var badCorrect = Assert.IsType<ConflictObjectResult>(await qCtrl.UpdateQuestion(q1.QuestionId, new QuestionBank
            {
                QuestionId = q1.QuestionId,
                Category = q1.Category,
                Level = q1.Level,
                Content = q1.Content,
                OptionA = q1.OptionA,
                OptionB = q1.OptionB,
                OptionC = q1.OptionC,
                OptionD = q1.OptionD,
                CorrectOption = "B",
                Explanation = q1.Explanation,
                ScorePerQuestion = q1.ScorePerQuestion,
                IsActive = true
            }));
            Assert.Equal("QUESTION_LOCKED_BY_ATTEMPTS", ToJson(badCorrect.Value).GetProperty("code").GetString());

            // Changing Content on Q1 -> 409 QUESTION_LOCKED_BY_ATTEMPTS
            var badContent = Assert.IsType<ConflictObjectResult>(await qCtrl.UpdateQuestion(q1.QuestionId, new QuestionBank
            {
                QuestionId = q1.QuestionId,
                Category = q1.Category,
                Level = q1.Level,
                Content = "Nội dung bị sửa trái phép?",
                OptionA = q1.OptionA,
                OptionB = q1.OptionB,
                OptionC = q1.OptionC,
                OptionD = q1.OptionD,
                CorrectOption = q1.CorrectOption,
                Explanation = q1.Explanation,
                ScorePerQuestion = q1.ScorePerQuestion,
                IsActive = true
            }));
            Assert.Equal("QUESTION_LOCKED_BY_ATTEMPTS", ToJson(badContent.Value).GetProperty("code").GetString());

            // Changing only Explanation on Q1 -> 200 OK
            Assert.IsType<OkObjectResult>(await qCtrl.UpdateQuestion(q1.QuestionId, new QuestionBank
            {
                QuestionId = q1.QuestionId,
                Category = q1.Category,
                Level = q1.Level,
                Content = q1.Content,
                OptionA = q1.OptionA,
                OptionB = q1.OptionB,
                OptionC = q1.OptionC,
                OptionD = q1.OptionD,
                CorrectOption = q1.CorrectOption,
                Explanation = "Giải thích bổ sung rõ hơn",
                ScorePerQuestion = q1.ScorePerQuestion,
                IsActive = true
            }));

            // Changing Content on Q2 (only in unattempted Draft Exam B) -> 200 OK
            Assert.IsType<OkObjectResult>(await qCtrl.UpdateQuestion(q2.QuestionId, new QuestionBank
            {
                QuestionId = q2.QuestionId,
                Category = q2.Category,
                Level = q2.Level,
                Content = "Câu Q2 đã cập nhật hợp lệ?",
                OptionA = q2.OptionA,
                OptionB = q2.OptionB,
                CorrectOption = "B",
                Explanation = "Mới",
                ScorePerQuestion = 1.0,
                IsActive = true
            }));
        }

        [Fact]
        [Trait("Category", "Unit")]
        public async Task TwoTransactionSequentialCoordination_StartExamAndStructureMutation_StayConsistent()
        {
            var dbPath = Path.Combine(Path.GetTempPath(), $"quiz_seq_{Guid.NewGuid():N}.db");
            try
            {
                var cs = $"Data Source={dbPath};Pooling=False";
                await using (var setupConn = new SqliteConnection(cs))
                {
                    setupConn.Open();
                    using var schemaSrc = TestSqliteSchemaHelper.CreateFullConnection();
                    schemaSrc.BackupDatabase(setupConn);
                }

                int adminId, student1Id, student2Id, exam1Id, exam2Id, extraQId;
                await using (var conn = new SqliteConnection(cs))
                {
                    conn.Open();
                    await using var db = CreateContext(conn);
                    var admin = await SeedUserAsync(db, "admin_seq", "Admin");
                    var s1 = await SeedUserAsync(db, "s1_seq");
                    var s2 = await SeedUserAsync(db, "s2_seq");
                    var (e1, _) = await SeedExamWithQuestionsAsync(db, "Đề Seq 1", 10, "Published", "Public", admin.UserId);
                    var (e2, _) = await SeedExamWithQuestionsAsync(db, "Đề Seq 2", 10, "Published", "Public", admin.UserId);
                    var extra = new QuestionBank
                    {
                        Category = "Toán",
                        Level = "Trung cấp",
                        Content = "Câu thêm trước khi thi?",
                        OptionA = "A",
                        OptionB = "B",
                        CorrectOption = "A",
                        IsActive = true,
                        CreatedAt = DateTime.UtcNow
                    };
                    db.QuestionBank.Add(extra);
                    await db.SaveChangesAsync();

                    adminId = admin.UserId;
                    student1Id = s1.UserId;
                    student2Id = s2.UserId;
                    exam1Id = e1.ExamId;
                    exam2Id = e2.ExamId;
                    extraQId = extra.QuestionId;
                }

                // Case A: StartExam commits first on Exam 1 -> subsequent AddQuestion on separate context returns 409
                await using (var conn1 = new SqliteConnection(cs))
                {
                    conn1.Open();
                    await using var db1 = CreateContext(conn1);
                    var s1 = await db1.Users.FindAsync(student1Id);
                    var resCtrl = CreateExamResultsController(db1, s1!);
                    Assert.IsType<OkObjectResult>(await resCtrl.StartExam(new StartExamRequest { ExamId = exam1Id }));
                }
                await using (var conn2 = new SqliteConnection(cs))
                {
                    conn2.Open();
                    await using var db2 = CreateContext(conn2);
                    var admin = await db2.Users.FindAsync(adminId);
                    var examsCtrl = CreateExamsController(db2, admin!);
                    var conflict = Assert.IsType<ConflictObjectResult>(await examsCtrl.AddQuestion(exam1Id, extraQId, null));
                    Assert.Equal("EXAM_ATTEMPT_LOCKED", ToJson(conflict.Value).GetProperty("code").GetString());
                }

                // Case B: AddQuestion commits first on Exam 2 -> subsequent StartExam snapshots all 11 questions
                await using (var conn3 = new SqliteConnection(cs))
                {
                    conn3.Open();
                    await using var db3 = CreateContext(conn3);
                    var admin = await db3.Users.FindAsync(adminId);
                    var examsCtrl = CreateExamsController(db3, admin!);
                    Assert.IsType<OkObjectResult>(await examsCtrl.AddQuestion(exam2Id, extraQId, null));
                }
                await using (var conn4 = new SqliteConnection(cs))
                {
                    conn4.Open();
                    await using var db4 = CreateContext(conn4);
                    var s2 = await db4.Users.FindAsync(student2Id);
                    var resCtrl = CreateExamResultsController(db4, s2!);
                    var startRes = Assert.IsType<OkObjectResult>(await resCtrl.StartExam(new StartExamRequest { ExamId = exam2Id }));
                    int resultId = ToJson(startRes.Value).GetProperty("resultId").GetInt32();
                    var snapCount = await db4.ExamSnapshotQuestions.CountAsync(s => s.ResultId == resultId);
                    Assert.Equal(11, snapCount);
                }
            }
            finally
            {
                if (File.Exists(dbPath))
                {
                    try { File.Delete(dbPath); } catch { }
                }
            }
        }

        [Fact]
        [Trait("Category", "Unit")]
        public async Task CreateExam_LocksAndReverifiesActiveQuestionsBeforeInsertingExamAndLinks()
        {
            await using var conn = TestSqliteSchemaHelper.CreateFullConnection();
            await using var db = CreateContext(conn);

            var admin = await SeedUserAsync(db, "admin_create", "Admin");
            for (int i = 1; i <= 12; i++)
            {
                db.QuestionBank.Add(new QuestionBank
                {
                    Category = "Toán",
                    Level = "Sơ cấp",
                    Content = $"Câu CreateExam #{i}?",
                    OptionA = "A",
                    OptionB = "B",
                    CorrectOption = "A",
                    IsActive = i <= 10,
                    CreatedAt = DateTime.UtcNow
                });
            }
            await db.SaveChangesAsync();

            var examsCtrl = CreateExamsController(db, admin);
            var res = Assert.IsType<CreatedAtActionResult>(await examsCtrl.CreateExam(new CreateExamRequest
            {
                Title = "Đề Tạo Mới Có Khóa",
                Category = "Toán",
                Level = "Sơ cấp",
                TimeLimit = 20,
                QuestionCount = 10,
                AccessMode = "Public"
            }));

            var payload = ToJson(res.Value);
            int examId = payload.GetProperty("examId").GetInt32();
            Assert.Equal(10, payload.GetProperty("questionCount").GetInt32());

            var attachedQuestionIds = await db.ExamQuestions
                .AsNoTracking()
                .Where(eq => eq.ExamId == examId)
                .Select(eq => eq.QuestionId)
                .ToListAsync();
            Assert.Equal(10, attachedQuestionIds.Count);

            var anyInactiveAttached = await db.QuestionBank
                .AsNoTracking()
                .AnyAsync(q => attachedQuestionIds.Contains(q.QuestionId) && !q.IsActive);
            Assert.False(anyInactiveAttached);
        }

        [Fact]
        [Trait("Category", "Unit")]
        public void IsRetryableLockException_ReturnsFalseForNonDeadlockExceptions()
        {
            Assert.False(ExamLockHelper.IsRetryableLockException(new InvalidOperationException("business error")));
            Assert.False(ExamLockHelper.IsRetryableLockException(new Exception("generic", new ArgumentException("bad arg"))));
        }

        [Fact]
        [Trait("Category", "Unit")]
        public async Task CloneExam_VerifiesAllMetadataFieldsAndIsolatesAssignmentsAndResults()
        {
            var cloneTime = new DateTime(2026, 12, 20, 14, 30, 0);
            using var _ = AppTimeHelper.OverrideNow(cloneTime);

            await using var conn = TestSqliteSchemaHelper.CreateFullConnection();
            await using var db = CreateContext(conn);

            var oldAdmin = await SeedUserAsync(db, "oldadmin", "Admin");
            var admin2 = await SeedUserAsync(db, "admin2", "Admin");
            var student = await SeedUserAsync(db, "student_clone");

            var (sourceExam, sourceQuestions) = await SeedExamWithQuestionsAsync(
                db,
                "Đề Gốc Chính Thức",
                questionCount: 10,
                status: "Published",
                accessMode: "Assigned",
                approvedBy: oldAdmin.UserId,
                totalScore: 100.0); // legacy non-10 score
            sourceExam.Description = "Mô tả gốc cần giữ nguyên";
            sourceExam.TimeLimit = 45;
            sourceExam.CreatedBy = "oldadmin";
            await db.SaveChangesAsync();

            var assignment = new ExamAssignment
            {
                ExamId = sourceExam.ExamId,
                Title = "Đợt 1",
                IsActive = true,
                CreatedBy = oldAdmin.UserId,
                CreatedAt = new DateTime(2026, 12, 2, 8, 0, 0)
            };
            db.ExamAssignments.Add(assignment);
            await db.SaveChangesAsync();
            db.ExamAssignmentRecipients.Add(new ExamAssignmentRecipient
            {
                AssignmentId = assignment.AssignmentId,
                UserId = student.UserId,
                SourceType = "Direct",
                IsActive = true,
                GrantedAt = new DateTime(2026, 12, 2, 8, 0, 0)
            });
            await db.SaveChangesAsync();

            var resCtrl = CreateExamResultsController(db, student);
            Assert.IsType<OkObjectResult>(await resCtrl.StartExam(new StartExamRequest { ExamId = sourceExam.ExamId }));

            var examsCtrl = CreateExamsController(db, admin2);
            var cloneRes = Assert.IsType<ObjectResult>(await examsCtrl.CloneExam(sourceExam.ExamId));
            Assert.Equal(StatusCodes.Status201Created, cloneRes.StatusCode);

            var payload = ToJson(cloneRes.Value);
            int clonedId = payload.GetProperty("examId").GetInt32();
            Assert.NotEqual(sourceExam.ExamId, clonedId);
            Assert.Equal(sourceExam.ExamId, payload.GetProperty("sourceExamId").GetInt32());
            Assert.Equal("Đề Gốc Chính Thức (Bản sao)", payload.GetProperty("title").GetString());
            Assert.Equal("Draft", payload.GetProperty("status").GetString());
            Assert.Equal("Public", payload.GetProperty("accessMode").GetString());
            Assert.Equal(10, payload.GetProperty("questionCount").GetInt32());

            var cloned = await db.Exams.AsNoTracking().FirstAsync(e => e.ExamId == clonedId);
            Assert.Equal("Draft", cloned.Status);
            Assert.Equal("Public", cloned.AccessMode);
            Assert.Null(cloned.ApprovedBy);
            Assert.Null(cloned.ApprovedAt);
            Assert.Equal("Mô tả gốc cần giữ nguyên", cloned.Description);
            Assert.Equal("Toán", cloned.Category);
            Assert.Equal("Trung cấp", cloned.Level);
            Assert.Equal(45, cloned.TimeLimit);
            Assert.Equal(10.0, cloned.TotalScore);
            Assert.Equal("admin2", cloned.CreatedBy);
            Assert.Equal(cloneTime, cloned.CreatedAt);

            var clonedLinks = await db.ExamQuestions
                .AsNoTracking()
                .Where(eq => eq.ExamId == clonedId)
                .OrderBy(eq => eq.OrderIndex)
                .ToListAsync();
            Assert.Equal(sourceQuestions.Select(q => q.QuestionId).ToList(), clonedLinks.Select(l => l.QuestionId).ToList());
            Assert.Equal(Enumerable.Range(1, 10).Select(i => (int?)i).ToList(), clonedLinks.Select(l => l.OrderIndex).ToList());

            Assert.Equal(0, await db.ExamAssignments.CountAsync(a => a.ExamId == clonedId));
            Assert.Equal(0, await db.ExamResults.CountAsync(r => r.ExamId == clonedId));
        }

        [Fact]
        [Trait("Category", "Unit")]
        public async Task CloneExam_HandlesTitleCollisionsAnd255CharLimit_AndReturns404ForMissing()
        {
            await using var conn = TestSqliteSchemaHelper.CreateFullConnection();
            await using var db = CreateContext(conn);

            var admin = await SeedUserAsync(db, "admin_title", "Admin");
            var (examA, _) = await SeedExamWithQuestionsAsync(db, "Đề A", questionCount: 3, status: "Draft");
            var longTitle = new string('X', 252);
            var (longExam, _) = await SeedExamWithQuestionsAsync(db, longTitle, questionCount: 3, status: "Archived");

            var examsCtrl = CreateExamsController(db, admin);

            Assert.IsType<NotFoundObjectResult>(await examsCtrl.CloneExam(999999));

            var c1 = Assert.IsType<ObjectResult>(await examsCtrl.CloneExam(examA.ExamId));
            Assert.Equal(StatusCodes.Status201Created, c1.StatusCode);
            Assert.Equal("Đề A (Bản sao)", ToJson(c1.Value).GetProperty("title").GetString());

            var c2 = Assert.IsType<ObjectResult>(await examsCtrl.CloneExam(examA.ExamId));
            Assert.Equal(StatusCodes.Status201Created, c2.StatusCode);
            Assert.Equal("Đề A (Bản sao 2)", ToJson(c2.Value).GetProperty("title").GetString());

            var cLong1 = Assert.IsType<ObjectResult>(await examsCtrl.CloneExam(longExam.ExamId));
            Assert.Equal(StatusCodes.Status201Created, cLong1.StatusCode);
            var longClonedTitle1 = ToJson(cLong1.Value).GetProperty("title").GetString()!;
            Assert.True(longClonedTitle1.Length <= 255);
            Assert.EndsWith(" (Bản sao)", longClonedTitle1);

            var cLong2 = Assert.IsType<ObjectResult>(await examsCtrl.CloneExam(longExam.ExamId));
            Assert.Equal(StatusCodes.Status201Created, cLong2.StatusCode);
            var longClonedTitle2 = ToJson(cLong2.Value).GetProperty("title").GetString()!;
            Assert.True(longClonedTitle2.Length <= 255);
            Assert.EndsWith(" (Bản sao 2)", longClonedTitle2);
        }

        [Fact]
        [Trait("Category", "Unit")]
        public async Task ForkQuestion_RequiresTargetExamDraft_RejectsPublishedZeroAttemptsArchivedAndAttempted()
        {
            await using var conn = TestSqliteSchemaHelper.CreateFullConnection();
            await using var db = CreateContext(conn);

            var admin = await SeedUserAsync(db, "admin_fork_guard", "Admin");
            var student = await SeedUserAsync(db, "student_fork_guard");
            var (pubZero, pubQs) = await SeedExamWithQuestionsAsync(db, "Đề Published 0 Lượt", questionCount: 10, status: "Published", approvedBy: admin.UserId);
            var q1 = pubQs[0];

            var archivedExam = new Exam
            {
                Title = "Đề Archived",
                Category = "Toán",
                Level = "Trung cấp",
                TimeLimit = 30,
                TotalScore = 10,
                Status = "Archived",
                AccessMode = "Public",
                CreatedBy = "admin",
                CreatedAt = DateTime.UtcNow
            };
            var attemptedDraft = new Exam
            {
                Title = "Đề Draft Đã Có Lượt",
                Category = "Toán",
                Level = "Trung cấp",
                TimeLimit = 30,
                TotalScore = 10,
                Status = "Published",
                AccessMode = "Public",
                CreatedBy = "admin",
                CreatedAt = DateTime.UtcNow,
                ApprovedBy = admin.UserId,
                ApprovedAt = DateTime.UtcNow
            };
            db.Exams.AddRange(archivedExam, attemptedDraft);
            await db.SaveChangesAsync();

            db.ExamQuestions.Add(new ExamQuestion { ExamId = archivedExam.ExamId, QuestionId = q1.QuestionId, OrderIndex = 1 });
            for (int i = 0; i < pubQs.Count; i++)
            {
                db.ExamQuestions.Add(new ExamQuestion { ExamId = attemptedDraft.ExamId, QuestionId = pubQs[i].QuestionId, OrderIndex = i + 1 });
            }
            await db.SaveChangesAsync();

            var resCtrl = CreateExamResultsController(db, student);
            Assert.IsType<OkObjectResult>(await resCtrl.StartExam(new StartExamRequest { ExamId = attemptedDraft.ExamId }));
            attemptedDraft.Status = "Draft";
            await db.SaveChangesAsync();

            var qCtrl = CreateQuestionsController(db, admin);
            ForkQuestionRequest BuildReq(int? targetId) => new()
            {
                Content = "Nội dung câu hỏi đã tách mới?",
                OptionA = q1.OptionA,
                OptionB = q1.OptionB,
                OptionC = q1.OptionC,
                OptionD = q1.OptionD,
                CorrectOption = "B",
                Category = q1.Category,
                Level = q1.Level,
                Explanation = "Mới",
                TargetExamId = targetId,
                RetireOriginal = false
            };

            var rPub = Assert.IsType<ConflictObjectResult>(await qCtrl.ForkQuestion(q1.QuestionId, BuildReq(pubZero.ExamId)));
            Assert.Equal(ExamLockHelper.TargetExamNotDraftCode, ToJson(rPub.Value).GetProperty("code").GetString());

            var rArch = Assert.IsType<ConflictObjectResult>(await qCtrl.ForkQuestion(q1.QuestionId, BuildReq(archivedExam.ExamId)));
            Assert.Equal(ExamLockHelper.TargetExamNotDraftCode, ToJson(rArch.Value).GetProperty("code").GetString());

            var rAttempted = Assert.IsType<ConflictObjectResult>(await qCtrl.ForkQuestion(q1.QuestionId, BuildReq(attemptedDraft.ExamId)));
            Assert.Equal(ExamLockHelper.ExamAttemptLockedCode, ToJson(rAttempted.Value).GetProperty("code").GetString());
        }

        [Fact]
        [Trait("Category", "Unit")]
        public async Task ForkQuestion_WithoutTargetExam_AndWithTargetDraftExam_IsolatesAttemptedExam()
        {
            await using var conn = TestSqliteSchemaHelper.CreateFullConnection();
            await using var db = CreateContext(conn);

            var admin = await SeedUserAsync(db, "admin_fork_iso", "Admin");
            var student = await SeedUserAsync(db, "student_fork_iso");
            var (examA, questionsA) = await SeedExamWithQuestionsAsync(db, "Đề A Gốc", questionCount: 10, status: "Published", approvedBy: admin.UserId);
            var q1 = questionsA[0];

            var resCtrl = CreateExamResultsController(db, student);
            Assert.IsType<OkObjectResult>(await resCtrl.StartExam(new StartExamRequest { ExamId = examA.ExamId }));

            var examsCtrl = CreateExamsController(db, admin);
            var cloneRes = Assert.IsType<ObjectResult>(await examsCtrl.CloneExam(examA.ExamId));
            int examBId = ToJson(cloneRes.Value).GetProperty("examId").GetInt32();

            var qCtrl = CreateQuestionsController(db, admin);

            // 1. Bank-only fork (TargetExamId = null) leaves both Exam A and Exam B untouched
            var bankForkRes = Assert.IsType<ObjectResult>(await qCtrl.ForkQuestion(q1.QuestionId, new ForkQuestionRequest
            {
                Content = "Câu mới chỉ lưu ngân hàng?",
                OptionA = q1.OptionA,
                OptionB = q1.OptionB,
                OptionC = q1.OptionC,
                OptionD = q1.OptionD,
                CorrectOption = "B",
                Category = q1.Category,
                Level = q1.Level,
                TargetExamId = null,
                RetireOriginal = false
            }));
            Assert.Equal(StatusCodes.Status201Created, bankForkRes.StatusCode);
            int bankNewQId = ToJson(bankForkRes.Value).GetProperty("questionId").GetInt32();
            Assert.NotEqual(q1.QuestionId, bankNewQId);
            Assert.True(await db.ExamQuestions.AnyAsync(eq => eq.ExamId == examA.ExamId && eq.QuestionId == q1.QuestionId));
            Assert.True(await db.ExamQuestions.AnyAsync(eq => eq.ExamId == examBId && eq.QuestionId == q1.QuestionId));
            Assert.False(await db.ExamQuestions.AnyAsync(eq => eq.QuestionId == bankNewQId));

            // 2. Draft-targeted fork swaps Exam B at OrderIndex = 1 while leaving Exam A & Q1 untouched
            var draftForkRes = Assert.IsType<ObjectResult>(await qCtrl.ForkQuestion(q1.QuestionId, new ForkQuestionRequest
            {
                Content = "Câu mới thay riêng cho Đề B?",
                OptionA = q1.OptionA,
                OptionB = q1.OptionB,
                OptionC = q1.OptionC,
                OptionD = q1.OptionD,
                CorrectOption = "C",
                Category = q1.Category,
                Level = q1.Level,
                TargetExamId = examBId,
                RetireOriginal = false
            }));
            Assert.Equal(StatusCodes.Status201Created, draftForkRes.StatusCode);
            int draftNewQId = ToJson(draftForkRes.Value).GetProperty("questionId").GetInt32();

            var reloadedQ1 = await db.QuestionBank.AsNoTracking().FirstAsync(q => q.QuestionId == q1.QuestionId);
            Assert.Equal(q1.Content, reloadedQ1.Content);
            Assert.Equal("A", reloadedQ1.CorrectOption);
            Assert.True(reloadedQ1.IsActive);

            Assert.True(await db.ExamQuestions.AnyAsync(eq => eq.ExamId == examA.ExamId && eq.QuestionId == q1.QuestionId && eq.OrderIndex == 1));
            Assert.False(await db.ExamQuestions.AnyAsync(eq => eq.ExamId == examBId && eq.QuestionId == q1.QuestionId));
            Assert.True(await db.ExamQuestions.AnyAsync(eq => eq.ExamId == examBId && eq.QuestionId == draftNewQId && eq.OrderIndex == 1));
        }

        [Fact]
        [Trait("Category", "Unit")]
        public async Task ForkQuestion_SameSignatureRetireOriginal_BlocksDraftAndPublishedOtherExams_AllowsArchivedOnly()
        {
            await using var conn = TestSqliteSchemaHelper.CreateFullConnection();
            await using var db = CreateContext(conn);

            var admin = await SeedUserAsync(db, "admin_retire", "Admin");
            var student = await SeedUserAsync(db, "student_retire");
            var (examA, questionsA) = await SeedExamWithQuestionsAsync(db, "Đề A Published 0 Lượt", questionCount: 10, status: "Published", approvedBy: admin.UserId);
            var q1 = questionsA[0];
            string originalContent = q1.Content;
            string originalOptionA = q1.OptionA;

            var examB = new Exam
            {
                Title = "Đề B Draft Đích",
                Category = "Toán",
                Level = "Trung cấp",
                TimeLimit = 30,
                TotalScore = 10,
                Status = "Draft",
                AccessMode = "Public",
                CreatedBy = "admin",
                CreatedAt = DateTime.UtcNow
            };
            var examC = new Exam
            {
                Title = "Đề C Draft Khác",
                Category = "Toán",
                Level = "Trung cấp",
                TimeLimit = 30,
                TotalScore = 10,
                Status = "Draft",
                AccessMode = "Public",
                CreatedBy = "admin",
                CreatedAt = DateTime.UtcNow
            };
            db.Exams.AddRange(examB, examC);
            await db.SaveChangesAsync();

            db.ExamQuestions.Add(new ExamQuestion { ExamId = examB.ExamId, QuestionId = q1.QuestionId, OrderIndex = 1 });
            db.ExamQuestions.Add(new ExamQuestion { ExamId = examC.ExamId, QuestionId = q1.QuestionId, OrderIndex = 1 });
            await db.SaveChangesAsync();

            var qCtrl = CreateQuestionsController(db, admin);
            ForkQuestionRequest SameSigRequest(int? targetId, bool retire) => new()
            {
                Content = q1.Content,
                OptionA = q1.OptionA,
                OptionB = q1.OptionB,
                OptionC = q1.OptionC,
                OptionD = q1.OptionD,
                CorrectOption = "B", // only CorrectOption changed!
                Category = q1.Category,
                Level = q1.Level,
                Explanation = "Đáp án đúng là B",
                TargetExamId = targetId,
                RetireOriginal = retire
            };

            // 1. RetireOriginal = false -> 409 (same signature requires retire)
            var rNoRetire = Assert.IsType<ConflictObjectResult>(await qCtrl.ForkQuestion(q1.QuestionId, SameSigRequest(examB.ExamId, retire: false)));
            Assert.Equal("RETIRE_ORIGINAL_REQUIRED", ToJson(rNoRetire.Value).GetProperty("code").GetString());

            // 2. RetireOriginal = true while Published Exam A (0 attempts) & Draft Exam C exist -> 409
            Assert.IsType<ConflictObjectResult>(await qCtrl.ForkQuestion(q1.QuestionId, SameSigRequest(examB.ExamId, retire: true)));

            // 3. Archive Exam C so ONLY Published Exam A (0 attempts) remains -> STILL 409!
            examC.Status = "Archived";
            await db.SaveChangesAsync();
            Assert.IsType<ConflictObjectResult>(await qCtrl.ForkQuestion(q1.QuestionId, SameSigRequest(examB.ExamId, retire: true)));

            // 4. Student takes Exam A (now Published with 1 attempt) -> STILL 409 while Exam A is Published!
            var resCtrl = CreateExamResultsController(db, student);
            Assert.IsType<OkObjectResult>(await resCtrl.StartExam(new StartExamRequest { ExamId = examA.ExamId }));
            Assert.IsType<ConflictObjectResult>(await qCtrl.ForkQuestion(q1.QuestionId, SameSigRequest(examB.ExamId, retire: true)));

            // 5. TargetExamId = null while Exam B (Draft) still uses Q1 -> 409!
            examA.Status = "Archived";
            await db.SaveChangesAsync();
            Assert.IsType<ConflictObjectResult>(await qCtrl.ForkQuestion(q1.QuestionId, SameSigRequest(null, retire: true)));

            // 6. Now Exam A and Exam C are Archived, TargetExamId = Exam B (Draft) -> 201 Created!
            var okFork = Assert.IsType<ObjectResult>(await qCtrl.ForkQuestion(q1.QuestionId, SameSigRequest(examB.ExamId, retire: true)));
            Assert.Equal(StatusCodes.Status201Created, okFork.StatusCode);
            var forkJson = ToJson(okFork.Value);
            int newQId = forkJson.GetProperty("questionId").GetInt32();
            Assert.True(forkJson.GetProperty("retiredOriginal").GetBoolean());

            // Verify Q1's content/options/CorrectOption are UNCHANGED and ONLY IsActive became false
            var oldQ = await db.QuestionBank.AsNoTracking().FirstAsync(q => q.QuestionId == q1.QuestionId);
            Assert.Equal(originalContent, oldQ.Content);
            Assert.Equal(originalOptionA, oldQ.OptionA);
            Assert.Equal("A", oldQ.CorrectOption);
            Assert.False(oldQ.IsActive);

            // Verify Q1_new is active with CorrectOption = B
            var newQ = await db.QuestionBank.AsNoTracking().FirstAsync(q => q.QuestionId == newQId);
            Assert.True(newQ.IsActive);
            Assert.Equal("B", newQ.CorrectOption);

            // Verify Exam B swapped to Q1_new, Exam A & snapshot untouched
            Assert.True(await db.ExamQuestions.AnyAsync(eq => eq.ExamId == examB.ExamId && eq.QuestionId == newQId && eq.OrderIndex == 1));
            Assert.True(await db.ExamQuestions.AnyAsync(eq => eq.ExamId == examA.ExamId && eq.QuestionId == q1.QuestionId && eq.OrderIndex == 1));
            var snapQ1 = await db.ExamSnapshotQuestions.AsNoTracking().FirstAsync(s => s.ExamId == examA.ExamId && s.QuestionId == q1.QuestionId);
            Assert.Equal("A", snapQ1.CorrectOption);
        }
    }
}
