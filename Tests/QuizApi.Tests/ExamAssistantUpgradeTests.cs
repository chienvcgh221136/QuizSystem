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
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using QuizApi.Controllers;
using QuizApi.Models;
using QuizApi.Services;
using QuizApi.Services.ExamAssistant;
using Xunit;

namespace QuizApi.Tests
{
    public class ExamAssistantUpgradeTests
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
            int count,
            bool withImage = false,
            string? contentPrefix = null)
        {
            var list = new List<QuestionBank>();
            for (int i = 1; i <= count; i++)
            {
                list.Add(new QuestionBank
                {
                    Category = category,
                    Level = level,
                    Content = $"{contentPrefix ?? $"{category} ({level})"} Câu hỏi số {i} ({Guid.NewGuid():N})",
                    OptionA = "Lựa chọn A",
                    OptionB = "Lựa chọn B",
                    OptionC = "Lựa chọn C",
                    OptionD = "Lựa chọn D",
                    CorrectOption = "A",
                    ImageUrl = withImage ? $"/uploads/question-images/{category.ToLowerInvariant().Replace("#", "sharp")}_{i}.png" : null,
                    ScorePerQuestion = 1.0,
                    IsActive = true,
                    CreatedAt = DateTime.UtcNow
                });
            }
            db.QuestionBank.AddRange(list);
            await db.SaveChangesAsync();
            return list;
        }

        private sealed class ScriptedGroqClient : IGroqChatClient
        {
            private readonly Queue<Func<string>> _handlers = new();
            public List<(string SystemPrompt, string UserMessage)> Calls { get; } = new();

            public ScriptedGroqClient() { }

            public ScriptedGroqClient(params string[] responses)
            {
                foreach (var r in responses)
                    _handlers.Enqueue(() => r);
            }

            public ScriptedGroqClient(params Func<string>[] handlers)
            {
                foreach (var h in handlers)
                    _handlers.Enqueue(h);
            }

            public Task<string> ChatAsync(
                string systemPrompt,
                List<ChatMessage> history,
                string userMessage,
                int? maxTokens = null,
                CancellationToken cancellationToken = default)
            {
                Calls.Add((systemPrompt, userMessage));
                if (_handlers.Count == 0)
                    return Task.FromResult("{\"intent\":\"OutOfScope\"}");
                var handler = _handlers.Dequeue();
                return Task.FromResult(handler());
            }
        }

        private static ChatbotController CreateChatbotController(
            QuizDbContext db,
            IGroqChatClient groqClient,
            string username = "admin",
            string? jti = null)
        {
            var claims = new List<Claim>
            {
                new Claim(ClaimTypes.NameIdentifier, "1"),
                new Claim(ClaimTypes.Name, username),
                new Claim(ClaimTypes.Role, "Admin")
            };
            if (!string.IsNullOrWhiteSpace(jti))
            {
                claims.Add(new Claim(System.IdentityModel.Tokens.Jwt.JwtRegisteredClaimNames.Jti, jti));
            }

            var controller = new ChatbotController(groqClient, db, new FileParserService());
            controller.ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"))
                }
            };
            return controller;
        }

        private static ExamsController CreateExamsController(
            QuizDbContext db,
            int adminUserId = 1,
            string adminUsername = "admin")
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

        private static JsonElement ToJson(object? val)
            => JsonDocument.Parse(JsonSerializer.Serialize(val)).RootElement;

        // =========================================================================
        // 1. BankInventoryServiceTests
        // =========================================================================

        [Fact]
        public async Task BankInventoryService_FiltersInvalidQuestionsStrictlyAndCountsImagesAccurately()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);

            // 3 câu hợp lệ (2 có ảnh hợp lệ, 1 không ảnh)
            await SeedQuestionsAsync(db, "C#", "Sơ cấp", 1, withImage: true);
            await SeedQuestionsAsync(db, "C#", "Cao cấp", 1, withImage: true);
            await SeedQuestionsAsync(db, "C#", "Trung cấp", 1, withImage: false);

            // Các câu KHÔNG hợp lệ phải bị loại hoàn toàn:
            db.QuestionBank.AddRange(
                // 1. IsActive = false
                new QuestionBank { Category = "C#", Level = "Sơ cấp", Content = "Inactive Q", OptionA = "A", OptionB = "B", CorrectOption = "A", IsActive = false, CreatedAt = DateTime.UtcNow },
                // 2. CorrectOption = "D" nhưng OptionD rỗng
                new QuestionBank { Category = "C#", Level = "Sơ cấp", Content = "Missing OptionD", OptionA = "A", OptionB = "B", OptionC = "C", OptionD = "   ", CorrectOption = "D", IsActive = true, CreatedAt = DateTime.UtcNow },
                // 3. Level rác ngoài 3 mức chuẩn
                new QuestionBank { Category = "C#", Level = "Siêu khó XYZ", Content = "Garbage level", OptionA = "A", OptionB = "B", CorrectOption = "A", IsActive = true, CreatedAt = DateTime.UtcNow },
                // 4. Level rỗng
                new QuestionBank { Category = "C#", Level = "", Content = "Empty level", OptionA = "A", OptionB = "B", CorrectOption = "A", IsActive = true, CreatedAt = DateTime.UtcNow },
                // 5. ImageUrl không hợp lệ
                new QuestionBank { Category = "C#", Level = "Sơ cấp", Content = "Bad image url", OptionA = "A", OptionB = "B", CorrectOption = "A", ImageUrl = "javascript:alert(1)", IsActive = true, CreatedAt = DateTime.UtcNow },
                // 6. Category dài > 50 ký tự
                new QuestionBank { Category = new string('X', 51), Level = "Sơ cấp", Content = "Too long category", OptionA = "A", OptionB = "B", CorrectOption = "A", IsActive = true, CreatedAt = DateTime.UtcNow }
            );
            await db.SaveChangesAsync();

            var invService = new BankInventoryService(db);
            var inv = await invService.GetInventoryAsync("C#");

            Assert.Equal(3, inv.TotalValidQuestions);
            Assert.Equal(2, inv.TotalWithImages);
            var cat = Assert.Single(inv.Categories);
            Assert.Equal("C#", cat.Category);
            Assert.Equal(1, cat.ByLevel["Sơ cấp"]);
            Assert.Equal(1, cat.ByLevel["Trung cấp"]);
            Assert.Equal(1, cat.ByLevel["Cao cấp"]);
            Assert.Equal(1, cat.ByLevelWithImages["Sơ cấp"]);
            Assert.Equal(0, cat.ByLevelWithImages["Trung cấp"]);
            Assert.Equal(1, cat.ByLevelWithImages["Cao cấp"]);
        }

        // =========================================================================
        // 2. ExamPlanValidatorTests (4 Layers + Keyword Matching + Legacy Adapter)
        // =========================================================================

        [Fact]
        public void ExamPlanValidator_Layer1_RejectsStringNumbersExtraFieldsQuestionsAndBadEnums()
        {
            var cats = new[] { "C#", "SQL" };

            // 1. Từ chối số truyền thành chuỗi ("20")
            var stringNumJson = "{\"intent\":\"CreateExam\",\"totalCount\":\"20\",\"categorySlices\":[{\"category\":\"C#\",\"targetCount\":20}]}";
            Assert.False(ExamPlanValidator.ParseAndValidateGroqJson(stringNumJson, cats).Success);

            // 2. Từ chối mảng cấm "questions"
            var withQuestionsJson = "{\"intent\":\"CreateExam\",\"totalCount\":10,\"categorySlices\":[{\"category\":\"C#\",\"targetCount\":10}],\"questions\":[{\"text\":\"Fake?\"}]}";
            Assert.False(ExamPlanValidator.ParseAndValidateGroqJson(withQuestionsJson, cats).Success);

            // 3. Từ chối trường lạ "questionIds"
            var withQuestionIdsJson = "{\"intent\":\"CreateExam\",\"totalCount\":10,\"categorySlices\":[{\"category\":\"C#\",\"targetCount\":10}],\"questionIds\":[1,2]}";
            Assert.False(ExamPlanValidator.ParseAndValidateGroqJson(withQuestionIdsJson, cats).Success);

            // 4. Từ chối enum sai
            var badEnumJson = "{\"intent\":\"CreateExam\",\"totalCount\":10,\"categorySlices\":[{\"category\":\"C#\",\"targetCount\":10,\"imagePreference\":\"SuperImages\"}]}";
            Assert.False(ExamPlanValidator.ParseAndValidateGroqJson(badEnumJson, cats).Success);

            // 5. Legacy Adapter v1 hoạt động cho resolve_exam_request & chat, nhưng vẫn cấm questions
            var legacyOk = "{\"intent\":\"resolve_exam_request\",\"category\":\"C#\",\"level\":\"Trung cấp\",\"questionCount\":10}";
            var resLegacy = ExamPlanValidator.ParseAndValidateGroqJson(legacyOk, cats);
            Assert.True(resLegacy.Success);
            Assert.True(resLegacy.UsedLegacyAdapter);
            Assert.Equal(AssistantIntent.CreateExam, resLegacy.Intent);

            var legacyWithQs = "{\"intent\":\"resolve_exam_request\",\"category\":\"C#\",\"questionCount\":10,\"questions\":[]}";
            Assert.False(ExamPlanValidator.ParseAndValidateGroqJson(legacyWithQs, cats).Success);
        }

        [Fact]
        public void ExamPlanValidator_Layer2_DetectsBusinessRuleAndGlobalSliceConflicts()
        {
            var cats = new[] { "C#", "SQL" };

            // GlobalConstraints đòi Cao cấp nhưng tất cả slices khóa cứng 100% Sơ cấp
            var conflictPlan = new ExamCreationPlan
            {
                TotalCount = 20,
                CategorySlices = new List<CategorySlicePlan>
                {
                    new() { Category = "C#", TargetCount = 10, FillPolicy = FillPolicy.Strict, ExactDistribution = new() { ["Sơ cấp"] = 10 } },
                    new() { Category = "SQL", TargetCount = 10, FillPolicy = FillPolicy.Strict, ExactDistribution = new() { ["Sơ cấp"] = 10 } }
                },
                GlobalConstraints = new GlobalConstraintsPlan
                {
                    GlobalExactDistribution = new() { ["Cao cấp"] = 5 },
                    GlobalFillPolicy = FillPolicy.Strict
                }
            };

            var val = ExamPlanValidator.ValidateCreationBusinessRules(conflictPlan, cats);
            Assert.False(val.IsValid);
            Assert.Equal(2, val.FailedLayer);

            // Xung đột ExcludeImage + MinImageCount > 0
            var imgConflictPlan = new ExamCreationPlan
            {
                TotalCount = 10,
                CategorySlices = new List<CategorySlicePlan>
                {
                    new() { Category = "C#", TargetCount = 10, ImagePreference = ImagePreference.ExcludeImage, MinImageCount = 3 }
                }
            };
            Assert.False(ExamPlanValidator.ValidateCreationBusinessRules(imgConflictPlan, cats).IsValid);

            // Xung đột Delete + Replace cùng index trong ModificationPlan
            var modConflict = new ExamModificationPlan
            {
                DeleteIndexes = new() { 2 },
                ReplaceTargets = new() { new ReplaceTargetPlan { QuestionIndexes = new() { 2, 5 } } }
            };
            Assert.False(ExamPlanValidator.ValidateModificationBusinessRules(modConflict).IsValid);
        }

        [Fact]
        public void KeywordMatcher_PreservesProgrammingSymbolsAndSupportsAndOrOperators()
        {
            var candBoth = QuestionBankCandidateLoader.TryBuildCandidate(new QuestionBank
            {
                QuestionId = 1,
                Category = "C#",
                Level = "Cao cấp",
                Content = "Trong C#, làm thế nào kết hợp LINQ với Async/Await mà không bị deadlock?",
                OptionA = "A",
                OptionB = "B",
                CorrectOption = "A",
                IsActive = true
            })!;
            var candOnlyCpp = QuestionBankCandidateLoader.TryBuildCandidate(new QuestionBank
            {
                QuestionId = 2,
                Category = "C++",
                Level = "Trung cấp",
                Content = "Con trỏ thông minh trong C++ hoạt động thế nào?",
                OptionA = "A",
                OptionB = "B",
                CorrectOption = "A",
                IsActive = true
            })!;

            var evalBoth = KeywordMatcher.Evaluate(candBoth, new[] { "C#", "LINQ", "Async/Await" });
            Assert.True(evalBoth.MatchesAll);
            Assert.True(KeywordMatcher.PassesStrictFilter(evalBoth, KeywordOperator.And));

            var evalCppAsCSharp = KeywordMatcher.Evaluate(candOnlyCpp, new[] { "C#" });
            Assert.False(evalCppAsCSharp.MatchesAny);

            var evalCppMatch = KeywordMatcher.Evaluate(candOnlyCpp, new[] { "C++" });
            Assert.True(evalCppMatch.MatchesAny);
        }

        // =========================================================================
        // 3. ExamIntentRouterTests (Layer 3 consistency & Safe Fallback)
        // =========================================================================

        [Fact]
        public async Task ExamIntentRouter_DropsConstraintFromGroq_BlockedByLayer3AndHandledSafely()
        {
            var inventory = new BankInventoryDto
            {
                TotalValidQuestions = 30,
                TotalWithImages = 10,
                Categories = new List<CategoryInventoryDto>
                {
                    new()
                    {
                        Category = "C#",
                        Total = 30,
                        WithImages = 10,
                        ByLevel = new() { ["Sơ cấp"] = 10, ["Trung cấp"] = 10, ["Cao cấp"] = 10 },
                        ByLevelWithImages = new() { ["Sơ cấp"] = 3, ["Trung cấp"] = 4, ["Cao cấp"] = 3 }
                    }
                }
            };

            // Groq cố tình bỏ mất OnlyImage và KeywordMatchMode=Strict
            var badGroqJson = JsonSerializer.Serialize(new
            {
                intent = "CreateExam",
                totalCount = 20,
                categorySlices = new[]
                {
                    new
                    {
                        category = "C#",
                        targetCount = 20,
                        maximizeLevel = "Cao cấp",
                        fillPolicy = "Flexible",
                        imagePreference = "Any",
                        keywords = new[] { "LINQ" },
                        keywordMatchMode = "Prefer"
                    }
                }
            });

            var groq = new ScriptedGroqClient(badGroqJson);
            var router = new ExamIntentRouter(groq);

            var routed = await router.RouteAsync(
                "Tạo đề C# 20 câu, ưu tiên cao cấp, chỉ lấy câu có hình ảnh và chỉ lấy câu về LINQ",
                inventory,
                null,
                false,
                new List<ChatMessage>());

            // Bị Layer 3 chặn bản sai của Groq, LocalFallbackParser phục hồi ĐẦY ĐỦ cả OnlyImage & Strict LINQ!
            Assert.Single(groq.Calls);
            Assert.True(routed.UsedLocalFallback);
            Assert.Equal(AssistantIntent.CreateExam, routed.Intent);
            Assert.NotNull(routed.CreationPlan);
            var slice = Assert.Single(routed.CreationPlan!.CategorySlices);
            Assert.Equal(ImagePreference.OnlyImage, slice.ImagePreference);
            Assert.Equal(KeywordMatchMode.Strict, slice.KeywordMatchMode);
            Assert.Contains("LINQ", slice.Keywords, StringComparer.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task ExamIntentRouter_UnsupportedComplexConstraint_NeverGuessesEvenWhenGroqFails()
        {
            var inventory = new BankInventoryDto
            {
                TotalValidQuestions = 30,
                Categories = new List<CategoryInventoryDto>
                {
                    new() { Category = "C#", Total = 30, ByLevel = new() { ["Sơ cấp"] = 10, ["Trung cấp"] = 10, ["Cao cấp"] = 10 } }
                }
            };

            var groq = new ScriptedGroqClient(() => throw new Exception("Groq API Error: 503 Service Unavailable"));
            var router = new ExamIntentRouter(groq);

            var routed = await router.RouteAsync(
                "Tạo đề C# 20 câu không quá 30% câu sơ cấp và tránh những câu quá dễ",
                inventory,
                null,
                false,
                new List<ChatMessage>());

            Assert.Equal(AssistantIntent.OutOfScope, routed.Intent);
            Assert.Null(routed.CreationPlan);
            Assert.False(string.IsNullOrWhiteSpace(routed.RefusalMessage));
        }

        // =========================================================================
        // 4. BankQuestionSelectorTests (All 7 Table Scenarios + Seeded Determinism + Tier 1 Strict + 25 Drafts)
        // =========================================================================

        [Fact]
        public async Task BankQuestionSelector_Scenario1_MaximizeHardWithPreferImage_DoesNotDowngradeLevel()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            await SeedQuestionsAsync(db, "C#", "Cao cấp", 4, withImage: true);
            await SeedQuestionsAsync(db, "C#", "Cao cấp", 20, withImage: false);
            await SeedQuestionsAsync(db, "C#", "Trung cấp", 6, withImage: true);

            var selector = new BankQuestionSelector(db);
            var plan = new ExamCreationPlan
            {
                TotalCount = 10,
                SelectionSeed = 42,
                CategorySlices = new()
                {
                    new() { Category = "C#", TargetCount = 10, MaximizeLevel = "Cao cấp", FillPolicy = FillPolicy.Flexible, ImagePreference = ImagePreference.PreferImage }
                }
            };

            var res = await selector.SelectQuestionsAsync(plan, "admin");
            Assert.True(res.Success);
            Assert.Equal(10, res.Selected.Count);
            Assert.Equal(10, res.Selected.Count(c => c.CanonicalLevel == "Cao cấp"));
            Assert.Equal(4, res.Selected.Count(c => c.HasImage));
        }

        [Fact]
        public async Task BankQuestionSelector_Scenario2_MaximizeHardWithMinImage6_BorrowsAdjacentImagesThenMaximizesHard()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            await SeedQuestionsAsync(db, "C#", "Cao cấp", 4, withImage: true);
            await SeedQuestionsAsync(db, "C#", "Cao cấp", 20, withImage: false);
            await SeedQuestionsAsync(db, "C#", "Trung cấp", 6, withImage: true);

            var selector = new BankQuestionSelector(db);
            var plan = new ExamCreationPlan
            {
                TotalCount = 10,
                SelectionSeed = 42,
                CategorySlices = new()
                {
                    new()
                    {
                        Category = "C#",
                        TargetCount = 10,
                        MaximizeLevel = "Cao cấp",
                        FillPolicy = FillPolicy.Flexible,
                        MinImageCount = 6,
                        MinImageFillPolicy = FillPolicy.Flexible
                    }
                }
            };

            var res = await selector.SelectQuestionsAsync(plan, "admin");
            Assert.True(res.Success);
            Assert.Equal(6, res.Selected.Count(c => c.HasImage));
            Assert.Equal(8, res.Selected.Count(c => c.CanonicalLevel == "Cao cấp")); // 4 img + 4 text
            Assert.Equal(2, res.Selected.Count(c => c.CanonicalLevel == "Trung cấp" && c.HasImage));
        }

        [Fact]
        public async Task BankQuestionSelector_Scenario3_ExactLevelsWithMinImage_NeverSpillsToUnlistedLevel_AndRespectsStrictVsFlexible()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            await SeedQuestionsAsync(db, "C#", "Sơ cấp", 2, withImage: true);
            await SeedQuestionsAsync(db, "C#", "Sơ cấp", 10, withImage: false);
            await SeedQuestionsAsync(db, "C#", "Trung cấp", 12, withImage: false);
            await SeedQuestionsAsync(db, "C#", "Cao cấp", 4, withImage: true);

            var selector = new BankQuestionSelector(db);

            // Flexible MinImage -> 2 Sơ img + 8 Sơ text + 10 Trung text (0 Cao cấp!) + warning
            var flexPlan = new ExamCreationPlan
            {
                TotalCount = 20,
                SelectionSeed = 7,
                CategorySlices = new()
                {
                    new()
                    {
                        Category = "C#",
                        TargetCount = 20,
                        ExactDistribution = new() { ["Sơ cấp"] = 10, ["Trung cấp"] = 10 },
                        FillPolicy = FillPolicy.Strict,
                        MinImageCount = 5,
                        MinImageFillPolicy = FillPolicy.Flexible
                    }
                }
            };
            var flexRes = await selector.SelectQuestionsAsync(flexPlan, "admin");
            Assert.True(flexRes.Success);
            Assert.Equal(0, flexRes.Selected.Count(c => c.CanonicalLevel == "Cao cấp"));
            Assert.Equal(2, flexRes.Selected.Count(c => c.HasImage));
            Assert.NotNull(flexRes.Warning);

            // Strict MinImage -> từ chối + gợi ý 1 chạm
            var strictPlan = new ExamCreationPlan
            {
                TotalCount = 20,
                SelectionSeed = 7,
                CategorySlices = new()
                {
                    new()
                    {
                        Category = "C#",
                        TargetCount = 20,
                        ExactDistribution = new() { ["Sơ cấp"] = 10, ["Trung cấp"] = 10 },
                        FillPolicy = FillPolicy.Strict,
                        MinImageCount = 5,
                        MinImageFillPolicy = FillPolicy.Strict
                    }
                }
            };
            var strictRes = await selector.SelectQuestionsAsync(strictPlan, "admin");
            Assert.False(strictRes.Success);
            Assert.NotEmpty(strictRes.SuggestedActions);
        }

        [Fact]
        public async Task BankQuestionSelector_Scenario4_HardOnlyImageAndStrictKeywordShortfall_RejectsWithRelaxChip()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            await SeedQuestionsAsync(db, "C#", "Cao cấp", 5, withImage: true, contentPrefix: "LINQ nâng cao");
            await SeedQuestionsAsync(db, "C#", "Trung cấp", 3, withImage: true, contentPrefix: "LINQ trung cấp");
            await SeedQuestionsAsync(db, "C#", "Cao cấp", 20, withImage: false, contentPrefix: "LINQ text");

            var selector = new BankQuestionSelector(db);
            var plan = new ExamCreationPlan
            {
                TotalCount = 20,
                CategorySlices = new()
                {
                    new()
                    {
                        Category = "C#",
                        TargetCount = 20,
                        MaximizeLevel = "Cao cấp",
                        FillPolicy = FillPolicy.Flexible,
                        ImagePreference = ImagePreference.OnlyImage,
                        Keywords = new() { "LINQ" },
                        KeywordMatchMode = KeywordMatchMode.Strict
                    }
                }
            };

            var res = await selector.SelectQuestionsAsync(plan, "admin");
            Assert.False(res.Success);
            Assert.Contains(res.SuggestedActions, a => a.ActionType == "send_prompt" && a.Prompt != null && a.Prompt.Contains("ưu tiên câu có hình ảnh"));
        }

        [Fact]
        public async Task BankQuestionSelector_Scenario5And6_MultiCategoryStrictVsFlexibleCrossFill()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            await SeedQuestionsAsync(db, "C#", "Trung cấp", 8);
            await SeedQuestionsAsync(db, "SQL", "Trung cấp", 30);

            var selector = new BankQuestionSelector(db);

            // Scenario 5: Strict 10 C# + 10 SQL -> từ chối + gợi ý [8 C# + 12 SQL] & [16 câu đều]
            var strictMulti = new ExamCreationPlan
            {
                TotalCount = 20,
                CrossCategoryFillPolicy = FillPolicy.Strict,
                CategorySlices = new()
                {
                    new() { Category = "C#", TargetCount = 10, IsExplicitCategoryCount = true },
                    new() { Category = "SQL", TargetCount = 10, IsExplicitCategoryCount = true }
                }
            };
            var res5 = await selector.SelectQuestionsAsync(strictMulti, "admin");
            Assert.False(res5.Success);
            Assert.Contains(res5.SuggestedActions, a => a.Label.Contains("8 C#") && a.Label.Contains("12 SQL"));
            Assert.Contains(res5.SuggestedActions, a => a.Label.Contains("16 câu đều"));

            // Scenario 6: Flexible 15 câu kết hợp C# & SQL (C# chỉ có 8 -> 8 C# + 7 SQL; thử với 20 câu -> 8 C# + 12 SQL + warning)
            var flexMulti = new ExamCreationPlan
            {
                TotalCount = 20,
                CrossCategoryFillPolicy = FillPolicy.Flexible,
                CategorySlices = new()
                {
                    new() { Category = "C#", TargetCount = 10 },
                    new() { Category = "SQL", TargetCount = 10 }
                }
            };
            var res6 = await selector.SelectQuestionsAsync(flexMulti, "admin");
            Assert.True(res6.Success);
            Assert.Equal(8, res6.Selected.Count(c => c.CanonicalCategory == "C#"));
            Assert.Equal(12, res6.Selected.Count(c => c.CanonicalCategory == "SQL"));
            Assert.NotNull(res6.Warning);
        }

        [Fact]
        public async Task BankQuestionSelector_Scenario7_MultiCategorySliceConstraintsPlusGlobalMinImages()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            await SeedQuestionsAsync(db, "C#", "Sơ cấp", 5, withImage: false);
            await SeedQuestionsAsync(db, "C#", "Trung cấp", 2, withImage: true);
            await SeedQuestionsAsync(db, "C#", "Trung cấp", 8, withImage: false);
            await SeedQuestionsAsync(db, "SQL", "Cao cấp", 1, withImage: true);
            await SeedQuestionsAsync(db, "SQL", "Cao cấp", 4, withImage: false);
            await SeedQuestionsAsync(db, "SQL", "Trung cấp", 3, withImage: true);
            await SeedQuestionsAsync(db, "SQL", "Trung cấp", 7, withImage: false);

            var selector = new BankQuestionSelector(db);
            var plan = new ExamCreationPlan
            {
                TotalCount = 20,
                SelectionSeed = 123,
                CrossCategoryFillPolicy = FillPolicy.Strict,
                CategorySlices = new()
                {
                    new() { Category = "C#", TargetCount = 10, FillPolicy = FillPolicy.Strict, ExactDistribution = new() { ["Sơ cấp"] = 5 } },
                    new() { Category = "SQL", TargetCount = 10, FillPolicy = FillPolicy.Strict, ExactDistribution = new() { ["Cao cấp"] = 5 } }
                },
                GlobalConstraints = new GlobalConstraintsPlan
                {
                    GlobalMinImageCount = 5,
                    GlobalMinImageFillPolicy = FillPolicy.Strict
                }
            };

            var res = await selector.SelectQuestionsAsync(plan, "admin");
            Assert.True(res.Success);
            Assert.Equal(20, res.Selected.Count);
            Assert.Equal(5, res.Selected.Count(c => c.CanonicalCategory == "C#" && c.CanonicalLevel == "Sơ cấp"));
            Assert.Equal(5, res.Selected.Count(c => c.CanonicalCategory == "SQL" && c.CanonicalLevel == "Cao cấp"));
            Assert.True(res.Selected.Count(c => c.HasImage) >= 5);
        }

        [Fact]
        public async Task BankQuestionSelector_Tier1StrictlyBeforeTier2_EvenWhenTier2HasImages_AndArchivedExamsIgnored_AndDeterministicSeed()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);

            // 10 câu Tier 1 (không ảnh) + 10 câu đã dùng trong Published exam (có ảnh!) + 5 câu chỉ dùng trong Archived exam (phải là Tier 1!)
            var unusedText = await SeedQuestionsAsync(db, "C#", "Trung cấp", 10, withImage: false);
            var publishedImages = await SeedQuestionsAsync(db, "C#", "Trung cấp", 10, withImage: true);
            var archivedQs = await SeedQuestionsAsync(db, "C#", "Sơ cấp", 5, withImage: true);

            var pubExam = new Exam { Title = "Pub", Category = "C#", Level = "Trung cấp", TimeLimit = 20, TotalScore = 10, Status = "Published", CreatedBy = "admin", CreatedAt = DateTime.UtcNow };
            var archExam = new Exam { Title = "Arch", Category = "C#", Level = "Sơ cấp", TimeLimit = 20, TotalScore = 10, Status = "Archived", CreatedBy = "admin", CreatedAt = DateTime.UtcNow };
            db.Exams.AddRange(pubExam, archExam);
            await db.SaveChangesAsync();

            foreach (var q in publishedImages)
                db.ExamQuestions.Add(new ExamQuestion { ExamId = pubExam.ExamId, QuestionId = q.QuestionId });
            foreach (var q in archivedQs)
                db.ExamQuestions.Add(new ExamQuestion { ExamId = archExam.ExamId, QuestionId = q.QuestionId });
            await db.SaveChangesAsync();

            var selector = new BankQuestionSelector(db);
            var plan = new ExamCreationPlan
            {
                TotalCount = 10,
                SelectionSeed = 9999,
                CategorySlices = new()
                {
                    new() { Category = "C#", TargetCount = 10, ExactDistribution = new() { ["Trung cấp"] = 10 }, FillPolicy = FillPolicy.Strict, ImagePreference = ImagePreference.PreferImage }
                }
            };

            // Dù publishedImages có ảnh (Tier 2), Tier 1 (unusedText) phải được chọn 100% trước!
            var run1 = await selector.SelectQuestionsAsync(plan, "admin");
            var run2 = await selector.SelectQuestionsAsync(plan, "admin");
            Assert.True(run1.Success);
            Assert.Equal(0, run1.FillSummary.ReusedFromPriorCount);
            Assert.True(run1.Selected.Select(c => c.QuestionId).ToHashSet().SetEquals(unusedText.Select(q => q.QuestionId)));
            // Seeded determinism: cùng seed cho đúng thứ tự y hệt
            Assert.Equal(run1.Selected.Select(c => c.QuestionId), run2.Selected.Select(c => c.QuestionId));

            // Câu chỉ nằm trong đề Archived không bị coi là đã dùng
            var prior = await selector.LoadPriorUsageAsync("admin");
            Assert.All(archivedQs, q => Assert.DoesNotContain(q.QuestionId, prior.UsedQuestionIds));
        }

        [Fact]
        public async Task BankQuestionSelector_DraftHistory25DistinctDraftIds_OnlyCountsMaxRevisionAndExcludesCurrentDraft()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);

            var qs = await SeedQuestionsAsync(db, "C#", "Trung cấp", 12);

            // Draft A có revision 1 chứa Q1, revision 2 thay Q1 thành Q2 -> chỉ Q2 mới được tính đã dùng, Q1 không còn ở Max(revision)
            var rev1Meta = new DraftMetadataV2
            {
                SchemaVersion = 2, DraftId = "draft-A", Revision = 1, Title = "A", Category = "C#", Categories = new() { "C#" },
                Questions = new() { new DraftQuestionItem { Id = qs[0].QuestionId, Text = qs[0].Content, Options = new() { "Lựa chọn A", "Lựa chọn B", "Lựa chọn C", "Lựa chọn D" } } }
            };
            var rev2Meta = new DraftMetadataV2
            {
                SchemaVersion = 2, DraftId = "draft-A", Revision = 2, Title = "A", Category = "C#", Categories = new() { "C#" },
                Questions = new() { new DraftQuestionItem { Id = qs[1].QuestionId, Text = qs[1].Content, Options = new() { "Lựa chọn A", "Lựa chọn B", "Lựa chọn C", "Lựa chọn D" } } }
            };
            // Draft B (đang chỉnh sửa) chứa Q3 -> khi excludeDraftId = "draft-B", Q3 không nằm trong priorUsage
            var draftBMeta = new DraftMetadataV2
            {
                SchemaVersion = 2, DraftId = "draft-B", Revision = 1, Title = "B", Category = "C#", Categories = new() { "C#" },
                Questions = new() { new DraftQuestionItem { Id = qs[2].QuestionId, Text = qs[2].Content, Options = new() { "Lựa chọn A", "Lựa chọn B", "Lựa chọn C", "Lựa chọn D" } } }
            };

            db.ChatMessages.AddRange(
                new ChatMessage { Username = "admin", UserMessage = "u1", AiResponse = "a1", SentAt = DateTime.UtcNow.AddMinutes(-3), Metadata = JsonSerializer.Serialize(rev1Meta) },
                new ChatMessage { Username = "admin", UserMessage = "u2", AiResponse = "a2", SentAt = DateTime.UtcNow.AddMinutes(-2), Metadata = JsonSerializer.Serialize(rev2Meta) },
                new ChatMessage { Username = "admin", UserMessage = "u3", AiResponse = "a3", SentAt = DateTime.UtcNow.AddMinutes(-1), Metadata = JsonSerializer.Serialize(draftBMeta) }
            );
            await db.SaveChangesAsync();

            var selector = new BankQuestionSelector(db);
            var prior = await selector.LoadPriorUsageAsync("admin", excludeDraftId: "draft-B");

            Assert.DoesNotContain(qs[0].QuestionId, prior.UsedQuestionIds); // revision 1 đã bị thay
            Assert.Contains(qs[1].QuestionId, prior.UsedQuestionIds);      // Max(revision) của draft-A
            Assert.DoesNotContain(qs[2].QuestionId, prior.UsedQuestionIds); // draft-B đang mở bị loại trừ
        }

        // =========================================================================
        // 5. Integration Tests: 2 Real-World Prompts + Strict Shortage + Images + Composite > TotalCount
        // =========================================================================

        [Fact]
        public async Task Ask_RealWorldPrompts_MaximizeHardAndPartialDistribution_SucceedWithTransparentFillSummary()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            await SeedAdminAsync(db);
            await SeedQuestionsAsync(db, "C#", "Cao cấp", 9);
            await SeedQuestionsAsync(db, "C#", "Trung cấp", 15);
            await SeedQuestionsAsync(db, "C#", "Sơ cấp", 10);

            var groq = new ScriptedGroqClient(
                // Lượt 1: nhiều câu cao cấp nhất có thể (20 câu)
                JsonSerializer.Serialize(new
                {
                    intent = "CreateExam",
                    totalCount = 20,
                    categorySlices = new[]
                    {
                        new { category = "C#", targetCount = 20, maximizeLevel = "Cao cấp", fillPolicy = "Flexible" }
                    }
                }),
                // Lượt 2: 10 câu trong đó có 9 câu cao cấp
                JsonSerializer.Serialize(new
                {
                    intent = "CreateExam",
                    totalCount = 10,
                    categorySlices = new[]
                    {
                        new
                        {
                            category = "C#",
                            targetCount = 10,
                            exactDistribution = new Dictionary<string, int> { ["Cao cấp"] = 9 },
                            fillPolicy = "Strict"
                        }
                    }
                }));

            var controller = CreateChatbotController(db, groq);

            // Case 1: "tạo đề C# gồm 20 câu có nhiều câu cao cấp nhất có thể"
            var res1 = await controller.Ask(new ChatRequest { Message = "tạo đề C# gồm 20 câu có nhiều câu cao cấp nhất có thể" });
            var p1 = ToJson(Assert.IsType<OkObjectResult>(res1).Value);
            Assert.True(p1.GetProperty("hasDraft").GetBoolean());
            Assert.True(p1.GetProperty("operationSucceeded").GetBoolean());
            Assert.Equal(20, p1.GetProperty("questions").GetArrayLength());
            Assert.Equal(9, p1.GetProperty("levelDistribution").GetProperty("Cao cấp").GetInt32());
            Assert.Equal(11, p1.GetProperty("levelDistribution").GetProperty("Trung cấp").GetInt32());
            Assert.False(string.IsNullOrWhiteSpace(p1.GetProperty("warning").GetString()));
            Assert.Equal(11, p1.GetProperty("fillSummary").GetProperty("autoFilledCount").GetInt32());

            // Case 2: "tạo đề C# gồm 10 câu trong đó có 9 câu cao cấp"
            var res2 = await controller.Ask(new ChatRequest { Message = "tạo đề C# gồm 10 câu trong đó có 9 câu cao cấp" });
            var p2 = ToJson(Assert.IsType<OkObjectResult>(res2).Value);
            Assert.True(p2.GetProperty("hasDraft").GetBoolean());
            Assert.Equal(10, p2.GetProperty("questions").GetArrayLength());
            Assert.Equal(9, p2.GetProperty("levelDistribution").GetProperty("Cao cấp").GetInt32());
            Assert.Equal(1, p2.GetProperty("levelDistribution").GetProperty("Trung cấp").GetInt32());
            Assert.False(string.IsNullOrWhiteSpace(p2.GetProperty("warning").GetString()));

            // Case 3: "tạo đề C# 20 câu cao cấp" (Strict -> thiếu Cao cấp -> hasDraft=false + inventory + suggestedActions)
            var res3 = await controller.Ask(new ChatRequest { Message = "tạo đề C# 20 câu cao cấp" });
            var p3 = ToJson(Assert.IsType<OkObjectResult>(res3).Value);
            Assert.False(p3.GetProperty("hasDraft").GetBoolean());
            Assert.False(p3.GetProperty("operationSucceeded").GetBoolean());
            Assert.Equal(34, p3.GetProperty("inventory").GetProperty("totalValidQuestions").GetInt32());
            var chips = p3.GetProperty("suggestedActions").EnumerateArray().ToList();
            Assert.Contains(chips, c => c.GetProperty("actionType").GetString() == "send_prompt");
            Assert.Contains(chips, c => c.GetProperty("actionType").GetString() == "open_inventory");
        }

        [Fact]
        public async Task Ask_PreferImageAndCompositeMoreCategoriesThanTotalCount_AndInventoryEndpoint()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            await SeedAdminAsync(db);

            // Seed C# có 4 câu ảnh + 10 câu chữ
            await SeedQuestionsAsync(db, "C#", "Trung cấp", 4, withImage: true);
            await SeedQuestionsAsync(db, "C#", "Trung cấp", 10, withImage: false);

            var groq = new ScriptedGroqClient(
                JsonSerializer.Serialize(new
                {
                    intent = "CreateExam",
                    totalCount = 10,
                    categorySlices = new[]
                    {
                        new { category = "C#", targetCount = 10, imagePreference = "PreferImage" }
                    }
                }));

            var controller = CreateChatbotController(db, groq);

            // 1. Ưu tiên ảnh lấy hết 4 câu ảnh trước
            var imgRes = await controller.Ask(new ChatRequest { Message = "Tạo đề C# 10 câu ưu tiên câu có hình ảnh" });
            var imgPayload = ToJson(Assert.IsType<OkObjectResult>(imgRes).Value);
            Assert.True(imgPayload.GetProperty("hasDraft").GetBoolean());
            Assert.Equal(4, imgPayload.GetProperty("imageQuestionCount").GetInt32());

            // 2. Endpoint GET /api/Chatbot/inventory
            var invRes = await controller.GetInventory("C#");
            var invPayload = ToJson(Assert.IsType<OkObjectResult>(invRes).Value);
            Assert.Equal(14, invPayload.GetProperty("totalValidQuestions").GetInt32());
            Assert.Equal(4, invPayload.GetProperty("totalWithImages").GetInt32());

            // 3. Seed thêm 24 môn nữa (tổng 25 môn) -> "Tạo đề tổng hợp 20 câu" phải từ chối minh bạch thay vì cắt bỏ môn
            for (int m = 1; m <= 24; m++)
            {
                await SeedQuestionsAsync(db, $"MonHoc{m}", "Trung cấp", 1);
            }

            var groqComp = new ScriptedGroqClient(JsonSerializer.Serialize(new
            {
                intent = "CreateExam",
                totalCount = 20,
                isAllCategoriesComposite = true,
                categorySlices = Array.Empty<object>()
            }));
            var compCtrl = CreateChatbotController(db, groqComp);
            var compRes = await compCtrl.Ask(new ChatRequest { Message = "Tạo đề tổng hợp 20 câu" });
            var compPayload = ToJson(Assert.IsType<OkObjectResult>(compRes).Value);
            Assert.False(compPayload.GetProperty("hasDraft").GetBoolean());
            Assert.Contains("25 chủ đề", compPayload.GetProperty("message").GetString());
            Assert.Equal(25, compPayload.GetProperty("inventory").GetProperty("categories").GetArrayLength());
        }

        [Fact]
        public async Task Ask_PreferImageWithoutLevelConstraint_PicksImageFromOtherLevel_AndBlocksHallucinatedLevelFromGroq()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            await SeedAdminAsync(db);

            // Mô phỏng đúng kho C# thực tế: 18 Trung cấp chữ, 8 Sơ cấp chữ, 8 Cao cấp chữ, 1 Cao cấp có ảnh
            await SeedQuestionsAsync(db, "C#", "Trung cấp", 18, withImage: false);
            await SeedQuestionsAsync(db, "C#", "Sơ cấp", 8, withImage: false);
            await SeedQuestionsAsync(db, "C#", "Cao cấp", 8, withImage: false);
            await SeedQuestionsAsync(db, "C#", "Cao cấp", 1, withImage: true);

            // Case 1: Groq trả kế hoạch chuẩn (không ép độ khó) -> phải lấy được 1 câu ảnh ở Cao cấp!
            var cleanGroq = new ScriptedGroqClient(
                JsonSerializer.Serialize(new
                {
                    intent = "CreateExam",
                    totalCount = 10,
                    categorySlices = new[]
                    {
                        new { category = "C#", targetCount = 10, imagePreference = "PreferImage" }
                    }
                }));

            var ctrl1 = CreateChatbotController(db, cleanGroq);
            var res1 = await ctrl1.Ask(new ChatRequest { Message = "Tạo đề C# 10 câu ưu tiên câu có hình ảnh" });
            var p1 = ToJson(Assert.IsType<OkObjectResult>(res1).Value);
            Assert.True(p1.GetProperty("hasDraft").GetBoolean());
            Assert.Equal(1, p1.GetProperty("imageQuestionCount").GetInt32());
            Assert.Equal(1, p1.GetProperty("levelDistribution").GetProperty("Cao cấp").GetInt32());
            Assert.Equal(9, p1.GetProperty("levelDistribution").GetProperty("Trung cấp").GetInt32());

            // Case 2: Groq tự bịa exactDistribution = {"Trung cấp": 10} dù user không nêu độ khó
            // -> Layer 3 phải chặn và LocalFallbackParser vẫn lấy được 1 câu ảnh ở Cao cấp!
            var hallucinatingGroq = new ScriptedGroqClient(
                JsonSerializer.Serialize(new
                {
                    intent = "CreateExam",
                    totalCount = 10,
                    categorySlices = new[]
                    {
                        new
                        {
                            category = "C#",
                            targetCount = 10,
                            exactDistribution = new Dictionary<string, int> { ["Trung cấp"] = 10 },
                            fillPolicy = "Strict",
                            imagePreference = "PreferImage"
                        }
                    }
                }));

            var ctrl2 = CreateChatbotController(db, hallucinatingGroq, username: "admin2");
            var res2 = await ctrl2.Ask(new ChatRequest { Message = "Tạo đề C# 10 câu ưu tiên câu có hình ảnh" });
            var p2 = ToJson(Assert.IsType<OkObjectResult>(res2).Value);
            Assert.True(p2.GetProperty("hasDraft").GetBoolean());
            Assert.Equal(1, p2.GetProperty("imageQuestionCount").GetInt32());
            Assert.Equal(1, p2.GetProperty("levelDistribution").GetProperty("Cao cấp").GetInt32());
        }

        // =========================================================================
        // 6. ExamDraftModifierTests + Atomic Rollback + Concurrency + LinkedExamId Authority
        // =========================================================================

        [Fact]
        public async Task ExamDraftModifier_CompoundEdit_AtomicRollbackOnAddFailure_AndReplaceExcludesTargetIds()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            await SeedAdminAsync(db);

            var easyQs = await SeedQuestionsAsync(db, "C#", "Sơ cấp", 5);
            var midQs = await SeedQuestionsAsync(db, "C#", "Trung cấp", 5);
            var hardQs = await SeedQuestionsAsync(db, "C#", "Cao cấp", 4);
            var linqQs = await SeedQuestionsAsync(db, "C#", "Trung cấp", 3, contentPrefix: "LINQ query");

            var groq = new ScriptedGroqClient();
            var controller = CreateChatbotController(db, groq);

            // Tạo đề 10 câu (5 Sơ + 5 Trung)
            var createRes = await controller.Ask(new ChatRequest { Message = "Tạo đề C# gồm 5 câu sơ cấp, 5 câu trung cấp" });
            var created = ToJson(Assert.IsType<OkObjectResult>(createRes).Value);
            Assert.True(created.GetProperty("hasDraft").GetBoolean());
            string draftId = created.GetProperty("draftId").GetString()!;
            int rev1 = created.GetProperty("revision").GetInt32();
            var initialIds = created.GetProperty("questions").EnumerateArray().Select(q => q.GetProperty("id").GetInt32()).ToList();

            var modifier = new ExamDraftModifier(db, new BankQuestionSelector(db));

            // 1. Thao tác tổ hợp: xóa câu 10 + thay 2 câu Sơ cấp đầu (1..N) thành Cao cấp + thêm 2 câu LINQ + đổi 45 phút
            var compoundPlan = new ExamModificationPlan
            {
                DeleteIndexes = new() { 10 },
                ReplaceTargets = new()
                {
                    new ReplaceTargetPlan { FromLevel = "Sơ cấp", Count = 2, ToLevel = "Cao cấp", SelectFromEnd = false }
                },
                AddSlices = new()
                {
                    new AddSlicePlan { AddCount = 2, Keywords = new() { "LINQ" }, KeywordMatchMode = KeywordMatchMode.Strict }
                },
                NewTimeLimitMinutes = 45,
                SelectionSeed = 101
            };

            var mod1 = await modifier.ModifyAsync("admin", "compound edit", compoundPlan, draftId, rev1, null, null);
            Assert.True(mod1.OperationSucceeded);
            Assert.True(mod1.HasDraft);
            Assert.False(mod1.DraftUnchanged);
            Assert.Equal(rev1 + 1, mod1.UpdatedDraft!.Revision);
            Assert.Equal(45, mod1.UpdatedDraft.TimeLimit);
            Assert.Equal(11, mod1.UpdatedDraft.Questions.Count); // 10 - 1 + 2 = 11
            Assert.Equal(2, mod1.UpdatedDraft.Questions.Count(q => q.Level == "Cao cấp"));
            // 2 câu Sơ cấp vị trí đầu (0, 1) bị thay -> không bao giờ được bốc lại vào chính đề
            Assert.DoesNotContain(initialIds[0], mod1.UpdatedDraft.Questions.Select(q => q.Id!.Value));
            Assert.DoesNotContain(initialIds[1], mod1.UpdatedDraft.Questions.Select(q => q.Id!.Value));

            int msgCountBeforeFail = await db.ChatMessages.CountAsync();

            // 2. Lỗi ở bước Add sau khi Delete & Replace đã chạy tạm -> Rollback 100%, không ghi ChatMessage mới!
            var failingCompoundPlan = new ExamModificationPlan
            {
                DeleteIndexes = new() { 1 },
                ReplaceTargets = new()
                {
                    new ReplaceTargetPlan { QuestionIndexes = new() { 2 }, ToLevel = "Cao cấp" }
                },
                AddSlices = new()
                {
                    new AddSlicePlan { AddCount = 50 } // Kho không đủ 50 câu thêm
                }
            };
            var modFail = await modifier.ModifyAsync("admin", "failing compound", failingCompoundPlan, draftId, rev1 + 1, null, null);
            Assert.False(modFail.OperationSucceeded);
            Assert.False(modFail.HasDraft);
            Assert.True(modFail.DraftUnchanged);
            Assert.Equal(msgCountBeforeFail, await db.ChatMessages.CountAsync());
        }

        [Fact]
        public async Task ExamDraftModifier_ConcurrentEditOnSameRevision_OneSucceedsAndOneReturns409Conflict()
        {
            await using var conn = CreateConnection();
            await using var dbSeed = CreateContext(conn);
            await SeedAdminAsync(dbSeed);
            await SeedQuestionsAsync(dbSeed, "C#", "Trung cấp", 15);

            var controller = CreateChatbotController(dbSeed, new ScriptedGroqClient());
            var created = ToJson(Assert.IsType<OkObjectResult>(
                await controller.Ask(new ChatRequest { Message = "Tạo đề C# 10 câu trung cấp" })).Value);
            string draftId = created.GetProperty("draftId").GetString()!;

            // Hai request đồng thời cùng sửa trên revision = 1 (dùng 2 DbContext cùng connection in-memory)
            await using var db1 = CreateContext(conn);
            await using var db2 = CreateContext(conn);
            var mod1 = new ExamDraftModifier(db1, new BankQuestionSelector(db1));
            var mod2 = new ExamDraftModifier(db2, new BankQuestionSelector(db2));

            var t1 = mod1.ModifyAsync("admin", "edit 1", new ExamModificationPlan { NewTimeLimitMinutes = 40 }, draftId, expectedRevision: 1, null, null);
            var t2 = mod2.ModifyAsync("admin", "edit 2", new ExamModificationPlan { NewTimeLimitMinutes = 50 }, draftId, expectedRevision: 1, null, null);
            var results = await Task.WhenAll(t1, t2);

            Assert.Equal(1, results.Count(r => r.OperationSucceeded && !r.IsConflict));
            Assert.Equal(1, results.Count(r => r.IsConflict && !r.OperationSucceeded && r.DraftUnchanged && r.LatestDraftOnConflict != null));
        }

        [Fact]
        public async Task Lifecycle_SaveDraftLinksBackendMetadata_ApproveBlocksFurtherModifyEvenWithoutDbExamId_AndTwoTabsIsolated()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            var admin = await SeedAdminAsync(db);
            await SeedQuestionsAsync(db, "C#", "Trung cấp", 12);
            await SeedQuestionsAsync(db, "SQL", "Trung cấp", 12);

            var chatCtrl = CreateChatbotController(db, new ScriptedGroqClient());
            var examsCtrl = CreateExamsController(db, admin.UserId, admin.Username!);

            // Tab 1 tạo đề C#, Tab 2 tạo đề SQL -> 2 draftId độc lập
            var tab1 = ToJson(Assert.IsType<OkObjectResult>(await chatCtrl.Ask(new ChatRequest { Message = "Tạo đề C# 10 câu trung cấp" })).Value);
            var tab2 = ToJson(Assert.IsType<OkObjectResult>(await chatCtrl.Ask(new ChatRequest { Message = "Tạo đề SQL 10 câu trung cấp" })).Value);
            string draft1Id = tab1.GetProperty("draftId").GetString()!;
            string draft2Id = tab2.GetProperty("draftId").GetString()!;
            Assert.NotEqual(draft1Id, draft2Id);

            // Tab 1 sửa thời gian -> chỉ ảnh hưởng draft1, draft2 vẫn nguyên
            var tab1Mod = ToJson(Assert.IsType<OkObjectResult>(await chatCtrl.Ask(new ChatRequest
            {
                Message = "Đổi thời gian thành 45 phút",
                HasOpenDraft = true,
                ExpectedDraftId = draft1Id,
                ExpectedRevision = 1
            })).Value);
            Assert.True(tab1Mod.GetProperty("hasDraft").GetBoolean());
            Assert.Equal(2, tab1Mod.GetProperty("revision").GetInt32());
            Assert.Equal("C#", tab1Mod.GetProperty("category").GetString());

            // Lưu nháp đề Tab 1 kèm DraftId -> Backend tự cập nhật linkedExamId trong ChatMessages.Metadata
            var saveRes = await examsCtrl.CreateFullExam(new CreateFullExamRequest
            {
                Title = tab1Mod.GetProperty("title").GetString()!,
                Category = "C#",
                Level = "Trung cấp",
                TimeLimit = 45,
                CreatedByAI = true,
                DraftId = draft1Id,
                ExpectedRevision = 2,
                Questions = tab1Mod.GetProperty("questions").EnumerateArray().Select(q => new FullQuestionRequest
                {
                    QuestionId = q.GetProperty("id").GetInt32(),
                    Text = q.GetProperty("text").GetString()!,
                    Level = q.GetProperty("level").GetString(),
                    Options = q.GetProperty("options").EnumerateArray().Select(o => o.GetString()!).ToList(),
                    Answer = q.GetProperty("answer").GetString()!
                }).ToList()
            });
            int examId = ToJson(Assert.IsType<OkObjectResult>(saveRes).Value).GetProperty("examId").GetInt32();

            // Gửi lệch DbExamId -> bị từ chối [DraftExamLinkMismatch]
            var mismatchRes = ToJson(Assert.IsType<OkObjectResult>(await chatCtrl.Ask(new ChatRequest
            {
                Message = "Đổi thời gian thành 50 phút",
                HasOpenDraft = true,
                ExpectedDraftId = draft1Id,
                ExpectedRevision = 2,
                DbExamId = examId + 999
            })).Value);
            Assert.False(mismatchRes.GetProperty("operationSucceeded").GetBoolean());
            Assert.True(mismatchRes.GetProperty("draftUnchanged").GetBoolean());

            // Duyệt & xuất bản đề Tab 1 (kể cả khi không truyền body từ AdminExams)
            Assert.IsType<OkObjectResult>(await examsCtrl.ApproveExam(examId));

            // Sau khi Published, dù client cố tình bỏ qua dbExamId -> Backend vẫn tra snapshot.LinkedExamId và CHẶN sửa!
            var blockedRes = ToJson(Assert.IsType<OkObjectResult>(await chatCtrl.Ask(new ChatRequest
            {
                Message = "Đổi thời gian thành 60 phút",
                HasOpenDraft = true,
                ExpectedDraftId = draft1Id,
                ExpectedRevision = 2,
                DbExamId = null
            })).Value);
            Assert.False(blockedRes.GetProperty("hasDraft").GetBoolean());
            Assert.False(blockedRes.GetProperty("operationSucceeded").GetBoolean());
            Assert.Contains(blockedRes.GetProperty("suggestedActions").EnumerateArray(),
                a => a.GetProperty("actionType").GetString() == "start_new_draft");

            // GET /api/Chatbot/draft/latest bỏ qua draft1 (Published) và trả về draft2 (còn mở)!
            var latestRes = ToJson(Assert.IsType<OkObjectResult>(await chatCtrl.GetLatestEditableDraft()).Value);
            Assert.True(latestRes.GetProperty("hasDraft").GetBoolean());
            Assert.Equal(draft2Id, latestRes.GetProperty("draftId").GetString());

            // HasOpenDraft = false -> không âm thầm sửa bản thảo ẩn trong DB, trả nút restore_latest_draft
            var noOpenRes = ToJson(Assert.IsType<OkObjectResult>(await chatCtrl.Ask(new ChatRequest
            {
                Message = "Đổi thời gian thành 50 phút",
                HasOpenDraft = false
            })).Value);
            Assert.False(noOpenRes.GetProperty("hasDraft").GetBoolean());
            Assert.Contains(noOpenRes.GetProperty("suggestedActions").EnumerateArray(),
                a => a.GetProperty("actionType").GetString() == "restore_latest_draft");
        }

        [Fact]
        public async Task AdminChatSession_IsolatedPerLoginJti_StartsFreshOnNewLogin()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            await SeedAdminAsync(db);
            await SeedQuestionsAsync(db, "C#", "Trung cấp", 12);
            await SeedQuestionsAsync(db, "SQL", "Trung cấp", 12);

            // Phiên đăng nhập 1: Admin tạo bản thảo C#
            var groq1 = new ScriptedGroqClient();
            var ctrl1 = CreateChatbotController(db, groq1, "admin", jti: "admin-login-jti-1");
            var res1 = ToJson(Assert.IsType<OkObjectResult>(await ctrl1.Ask(new ChatRequest
            {
                Message = "Tạo đề C# 10 câu trung cấp"
            })).Value);
            Assert.True(res1.GetProperty("hasDraft").GetBoolean());

            var latest1 = ToJson(Assert.IsType<OkObjectResult>(await ctrl1.GetLatestEditableDraft()).Value);
            Assert.True(latest1.GetProperty("hasDraft").GetBoolean());

            // Phiên đăng nhập 2 (cùng tài khoản Admin đăng nhập lại với jti mới):
            // 1) Không còn bản thảo mở từ phiên đăng nhập trước
            var groq2 = new ScriptedGroqClient("{\"intent\":\"out_of_scope\"}");
            var ctrl2 = CreateChatbotController(db, groq2, "admin", jti: "admin-login-jti-2");

            var latest2 = ToJson(Assert.IsType<OkObjectResult>(await ctrl2.GetLatestEditableDraft()).Value);
            Assert.False(latest2.GetProperty("hasDraft").GetBoolean());

            // 2) Yêu cầu sửa khi chưa có draft không gợi ý khôi phục bản thảo của phiên đăng nhập 1
            var noOpen2 = ToJson(Assert.IsType<OkObjectResult>(await ctrl2.Ask(new ChatRequest
            {
                Message = "Đổi thời gian thành 50 phút",
                HasOpenDraft = false
            })).Value);
            Assert.False(noOpen2.GetProperty("hasDraft").GetBoolean());
            Assert.DoesNotContain(noOpen2.GetProperty("suggestedActions").EnumerateArray(),
                a => a.GetProperty("actionType").GetString() == "restore_latest_draft");

            // 3) Chat mới ở phiên 2 không nhận history từ phiên 1
            var ask2 = ToJson(Assert.IsType<OkObjectResult>(await ctrl2.Ask(new ChatRequest
            {
                Message = "Xin chào",
                HasOpenDraft = false
            })).Value);
            Assert.False(ask2.GetProperty("hasDraft").GetBoolean());
            Assert.Single(groq2.Calls);
            Assert.DoesNotContain("Tạo đề C#", groq2.Calls[0].UserMessage);

            // 4) ClearHistory("admin") ở phiên 2 chỉ xóa bản ghi của phiên 2, giữ nguyên phiên 1
            Assert.IsType<OkObjectResult>(await ctrl2.ClearHistory("admin"));
            var remaining = await db.ChatMessages.ToListAsync();
            Assert.Single(remaining);
            Assert.Equal("Tạo đề C# 10 câu trung cấp", remaining[0].UserMessage);
        }

        [Fact]
        public async Task Ask_CreateExamWithoutSubjectOrTopic_RefusesCreationAndPromptsUserToSpecifySubject()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            await SeedAdminAsync(db);
            await SeedQuestionsAsync(db, "C#", "Trung cấp", 15);
            await SeedQuestionsAsync(db, "SQL", "Trung cấp", 12);

            // Ngay cả khi Groq cố tình trả về C# nếu được gọi, hệ thống phải yêu cầu nêu rõ môn học/chủ đề
            var hallucinatingGroq = new ScriptedGroqClient(
                JsonSerializer.Serialize(new
                {
                    intent = "CreateExam",
                    totalCount = 10,
                    categorySlices = new[]
                    {
                        new { category = "C#", targetCount = 10 }
                    }
                }));

            var controller = CreateChatbotController(db, hallucinatingGroq);

            var res = ToJson(Assert.IsType<OkObjectResult>(await controller.Ask(new ChatRequest
            {
                Message = "tạo đề thi 10 câu"
            })).Value);

            Assert.False(res.GetProperty("hasDraft").GetBoolean());
            Assert.False(res.GetProperty("operationSucceeded").GetBoolean());
            Assert.Contains("chưa chỉ định môn học hoặc chủ đề", res.GetProperty("message").GetString()!, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(hallucinatingGroq.Calls);
            Assert.True(res.GetProperty("suggestedActions").GetArrayLength() > 0);
            Assert.Equal(2, res.GetProperty("inventory").GetProperty("categories").GetArrayLength());

            // Prompt dài hơn có số phút/độ khó nhưng vẫn không nói rõ môn học/chủ đề cũng phải yêu cầu chọn môn
            var res2 = ToJson(Assert.IsType<OkObjectResult>(await controller.Ask(new ChatRequest
            {
                Message = "soạn đề 15 câu trung cấp 30 phút giúp mình nhé"
            })).Value);

            Assert.False(res2.GetProperty("hasDraft").GetBoolean());
            Assert.False(res2.GetProperty("operationSucceeded").GetBoolean());
            Assert.Contains("chưa chỉ định môn học hoặc chủ đề", res2.GetProperty("message").GetString()!, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void ExamPlanValidator_Layer3_BlocksHallucinatedCategoryWhenSourceOmitsSubject()
        {
            var signals = ConstraintSignalExtractor.Extract("tạo đề thi 10 câu", new[] { "C#", "SQL" });
            var hallucinatedCategoryPlan = new ExamCreationPlan
            {
                TotalCount = 10,
                CategorySlices = new List<CategorySlicePlan>
                {
                    new() { Category = "C#", TargetCount = 10 }
                }
            };

            var res1 = ExamPlanValidator.ValidateSourceToPlanConsistency(signals, hallucinatedCategoryPlan);
            Assert.False(res1.IsValid);
            Assert.Equal(3, res1.FailedLayer);

            var hallucinatedCompositePlan = new ExamCreationPlan
            {
                TotalCount = 10,
                IsAllCategoriesComposite = true
            };

            var res2 = ExamPlanValidator.ValidateSourceToPlanConsistency(signals, hallucinatedCompositePlan);
            Assert.False(res2.IsValid);
            Assert.Equal(3, res2.FailedLayer);
        }

        [Theory]
        [InlineData("tạo đề thi -20 câu", -20)]
        [InlineData("tạo đề thi C# -20 câu", -20)]
        [InlineData("tạo đề thi C# -15 câu trung cấp", -15)]
        [InlineData("tạo đề thi C# 0 câu", 0)]
        [InlineData("tạo đề thi âm 20 câu", -20)]
        public async Task Ask_NegativeOrZeroQuestionCount_ReturnsRange10To100ErrorWithoutDraft(string prompt, int expectedCount)
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            await SeedAdminAsync(db);
            await SeedQuestionsAsync(db, "C#", "Trung cấp", 15);

            var fakeGroq = new ScriptedGroqClient();
            var controller = CreateChatbotController(db, fakeGroq);

            var res = ToJson(Assert.IsType<OkObjectResult>(await controller.Ask(new ChatRequest
            {
                Message = prompt
            })).Value);

            Assert.False(res.GetProperty("hasDraft").GetBoolean());
            Assert.False(res.GetProperty("operationSucceeded").GetBoolean());
            var msg = res.GetProperty("message").GetString()!;
            Assert.Contains("10-100 câu", msg);
            Assert.Contains(expectedCount.ToString(), msg);
            Assert.Empty(fakeGroq.Calls);
        }

        [Fact]
        public async Task Ask_SeparatorDashBeforePositiveCount_StillCreatesExamNormally()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            await SeedAdminAsync(db);
            await SeedQuestionsAsync(db, "C#", "Trung cấp", 15);

            var fakeGroq = new ScriptedGroqClient();
            var controller = CreateChatbotController(db, fakeGroq);

            var res = ToJson(Assert.IsType<OkObjectResult>(await controller.Ask(new ChatRequest
            {
                Message = "Tạo đề thi C# - 10 câu"
            })).Value);

            Assert.True(res.GetProperty("hasDraft").GetBoolean());
            Assert.Equal(10, res.GetProperty("questions").GetArrayLength());
            Assert.Empty(fakeGroq.Calls);
        }

        [Fact]
        public async Task Ask_TopicNotInQuestionBank_RespondsTopicNotYetInQuestionBankEvenIfGroqMisbehaves()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            await SeedAdminAsync(db);
            await SeedQuestionsAsync(db, "C#", "Trung cấp", 15);

            // Case 1: Chủ đề khớp alias nhưng chưa có trong kho (Toán) -> báo ngay 0 gọi Groq
            var groq1 = new ScriptedGroqClient();
            var ctrl1 = CreateChatbotController(db, groq1, "admin1");
            var res1 = ToJson(Assert.IsType<OkObjectResult>(await ctrl1.Ask(new ChatRequest
            {
                Message = "tạo đề thi Toán 10 câu"
            })).Value);
            Assert.False(res1.GetProperty("hasDraft").GetBoolean());
            Assert.Contains("Hiện tại chủ đề \"Toán\" chưa có trong Ngân hàng câu hỏi", res1.GetProperty("message").GetString()!);
            Assert.Empty(groq1.Calls);

            // Case 2: Chủ đề ngoài CategoryAliases (Văn học) và Groq trả đúng tên chủ đề
            var groq2 = new ScriptedGroqClient(JsonSerializer.Serialize(new
            {
                intent = "CreateExam",
                totalCount = 10,
                categorySlices = new[] { new { category = "Văn học", targetCount = 10 } }
            }));
            var ctrl2 = CreateChatbotController(db, groq2, "admin2");
            var res2 = ToJson(Assert.IsType<OkObjectResult>(await ctrl2.Ask(new ChatRequest
            {
                Message = "tạo đề thi Văn học 10 câu"
            })).Value);
            Assert.False(res2.GetProperty("hasDraft").GetBoolean());
            Assert.Contains("Hiện tại chủ đề \"Văn học\" chưa có trong Ngân hàng câu hỏi", res2.GetProperty("message").GetString()!);

            // Case 3: Chủ đề ngoài kho (Tiếng Anh) nhưng Groq lại trả categorySlices rỗng
            var groq3 = new ScriptedGroqClient(JsonSerializer.Serialize(new
            {
                intent = "CreateExam",
                totalCount = 10,
                categorySlices = Array.Empty<object>()
            }));
            var ctrl3 = CreateChatbotController(db, groq3, "admin3");
            var res3 = ToJson(Assert.IsType<OkObjectResult>(await ctrl3.Ask(new ChatRequest
            {
                Message = "tạo đề thi môn Tiếng Anh 10 câu"
            })).Value);
            Assert.False(res3.GetProperty("hasDraft").GetBoolean());
            Assert.Contains("Hiện tại chủ đề \"Tiếng Anh\" chưa có trong Ngân hàng câu hỏi", res3.GetProperty("message").GetString()!);

            // Case 4: Chủ đề ngoài kho (Triết học) nhưng Groq tự bịa C# -> Layer 3 chặn và fallback vẫn báo chủ đề chưa có trong kho
            var groq4 = new ScriptedGroqClient(JsonSerializer.Serialize(new
            {
                intent = "CreateExam",
                totalCount = 10,
                categorySlices = new[] { new { category = "C#", targetCount = 10 } }
            }));
            var ctrl4 = CreateChatbotController(db, groq4, "admin4");
            var res4 = ToJson(Assert.IsType<OkObjectResult>(await ctrl4.Ask(new ChatRequest
            {
                Message = "tạo đề thi Triết học 10 câu"
            })).Value);
            Assert.False(res4.GetProperty("hasDraft").GetBoolean());
            Assert.Contains("Hiện tại chủ đề \"Triết học\" chưa có trong Ngân hàng câu hỏi", res4.GetProperty("message").GetString()!);
        }

        [Fact]
        public async Task Ask_DuplicateQuestionsInBank_InventoryMatchesSelectableCountAndSuggestsMaxCreatable()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            await SeedAdminAsync(db);

            // Seed ASP.NET Core giống dữ liệu thực tế bị trùng: 7 Sơ cấp + 7 Cao cấp + 7 Trung cấp gốc + 14 Trung cấp trùng lặp (= 35 dòng DB, 21 câu không trùng)
            await SeedQuestionsAsync(db, "ASP.NET Core", "Sơ cấp", 7);
            await SeedQuestionsAsync(db, "ASP.NET Core", "Cao cấp", 7);
            var midOriginals = await SeedQuestionsAsync(db, "ASP.NET Core", "Trung cấp", 7);

            for (int copy = 0; copy < 2; copy++)
            {
                foreach (var orig in midOriginals)
                {
                    db.QuestionBank.Add(new QuestionBank
                    {
                        Category = orig.Category,
                        Level = orig.Level,
                        Content = orig.Content,
                        OptionA = orig.OptionA,
                        OptionB = orig.OptionB,
                        OptionC = orig.OptionC,
                        OptionD = orig.OptionD,
                        CorrectOption = orig.CorrectOption,
                        ScorePerQuestion = 1.0,
                        IsActive = true,
                        CreatedAt = DateTime.UtcNow
                    });
                }
            }
            await db.SaveChangesAsync();

            var invService = new BankInventoryService(db);
            var inv = await invService.GetInventoryAsync("ASP.NET Core");
            Assert.Equal(21, inv.TotalValidQuestions);
            Assert.Equal(14, inv.TotalDuplicateQuestions);
            var invCat = Assert.Single(inv.Categories);
            Assert.Equal(7, invCat.ByLevel["Sơ cấp"]);
            Assert.Equal(7, invCat.ByLevel["Trung cấp"]);
            Assert.Equal(7, invCat.ByLevel["Cao cấp"]);
            Assert.Equal(14, invCat.DuplicateCount);

            var groq = new ScriptedGroqClient();
            var controller = CreateChatbotController(db, groq);

            // 1. Yêu cầu 35 câu -> báo thiếu 14 câu, tồn kho khớp 21 (không báo mâu thuẫn 35), và gợi ý nút tạo tối đa 21 câu
            var res35 = ToJson(Assert.IsType<OkObjectResult>(await controller.Ask(new ChatRequest
            {
                Message = "Tạo đề ASP.NET CORE 35 câu"
            })).Value);

            Assert.False(res35.GetProperty("hasDraft").GetBoolean());
            Assert.False(res35.GetProperty("operationSucceeded").GetBoolean());
            var msg = res35.GetProperty("message").GetString()!;
            Assert.Contains("21 câu hợp lệ", msg);
            Assert.Contains("thiếu 14 câu", msg);

            var respInv = res35.GetProperty("inventory");
            Assert.Equal(21, respInv.GetProperty("totalValidQuestions").GetInt32());
            Assert.Equal(14, respInv.GetProperty("totalDuplicateQuestions").GetInt32());
            var respCat = respInv.GetProperty("categories")[0];
            Assert.Equal(21, respCat.GetProperty("total").GetInt32());
            Assert.Equal(7, respCat.GetProperty("byLevel").GetProperty("Trung cấp").GetInt32());
            Assert.Equal(14, respCat.GetProperty("duplicateCount").GetInt32());

            var actions = res35.GetProperty("suggestedActions").EnumerateArray().ToList();
            var maxBtn = Assert.Single(actions, a => a.GetProperty("actionType").GetString() == "send_prompt");
            Assert.Equal("primary", maxBtn.GetProperty("variant").GetString());
            Assert.Equal("Tạo đề ASP.NET Core 21 câu", maxBtn.GetProperty("prompt").GetString());
            Assert.Contains(actions, a => a.GetProperty("actionType").GetString() == "open_inventory");

            // 2. Bấm gợi ý tạo tối đa 21 câu -> thành công 21 câu không trùng
            var res21 = ToJson(Assert.IsType<OkObjectResult>(await controller.Ask(new ChatRequest
            {
                Message = maxBtn.GetProperty("prompt").GetString()!
            })).Value);
            Assert.True(res21.GetProperty("hasDraft").GetBoolean());
            Assert.Equal(21, res21.GetProperty("questions").GetArrayLength());
            Assert.Empty(groq.Calls);
        }

        [Fact]
        public async Task BankInventoryService_AndSelector_TreatSameTextWithDifferentImagesAsDistinct()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            await SeedAdminAsync(db);

            // Seed 8 câu chữ khác nhau + 2 câu cùng lời dẫn nhưng khác hình minh họa (= 10 câu hợp lệ)
            await SeedQuestionsAsync(db, "Toán", "Sơ cấp", 8);
            db.QuestionBank.AddRange(
                new QuestionBank
                {
                    Category = "Toán",
                    Level = "Trung cấp",
                    Content = "Quan sát hình bên dưới và chọn đáp án đúng?",
                    OptionA = "A",
                    OptionB = "B",
                    OptionC = "C",
                    OptionD = "D",
                    CorrectOption = "A",
                    ImageUrl = "/uploads/question-images/diagram_1.png",
                    ScorePerQuestion = 1.0,
                    IsActive = true,
                    CreatedAt = DateTime.UtcNow
                },
                new QuestionBank
                {
                    Category = "Toán",
                    Level = "Trung cấp",
                    Content = "Quan sát hình bên dưới và chọn đáp án đúng?",
                    OptionA = "A",
                    OptionB = "B",
                    OptionC = "C",
                    OptionD = "D",
                    CorrectOption = "B",
                    ImageUrl = "/uploads/question-images/diagram_2.png",
                    ScorePerQuestion = 1.0,
                    IsActive = true,
                    CreatedAt = DateTime.UtcNow
                });
            await db.SaveChangesAsync();

            var inv = await new BankInventoryService(db).GetInventoryAsync("Toán");
            Assert.Equal(10, inv.TotalValidQuestions);
            Assert.Equal(2, inv.TotalWithImages);
            Assert.Equal(0, inv.TotalDuplicateQuestions);

            var groq = new ScriptedGroqClient();
            var controller = CreateChatbotController(db, groq);
            var res = ToJson(Assert.IsType<OkObjectResult>(await controller.Ask(new ChatRequest
            {
                Message = "Tạo đề Toán 10 câu"
            })).Value);

            Assert.True(res.GetProperty("hasDraft").GetBoolean());
            Assert.Equal(10, res.GetProperty("questions").GetArrayLength());
            Assert.Equal(2, res.GetProperty("imageQuestionCount").GetInt32());
        }

        [Fact]
        public async Task Ask_VietnameseSpellingVariants_DiaLyAndDiaLi_TreatedAsSameCategoryInInventoryAndExamCreation()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            await SeedAdminAsync(db);

            // Seed 6 câu "Địa lý" và 6 câu "Địa lí" trong cùng Ngân hàng câu hỏi
            await SeedQuestionsAsync(db, "Địa lý", "Trung cấp", 6, contentPrefix: "DLy");
            await SeedQuestionsAsync(db, "Địa lí", "Trung cấp", 6, contentPrefix: "DLi");

            // 1. Tồn kho phải gộp thành 1 chủ đề "Địa lý" duy nhất với 12 câu (không tách làm 2 chủ đề)
            var inventory = await new BankInventoryService(db).GetInventoryAsync();
            Assert.Single(inventory.Categories);
            Assert.Equal("Địa lý", inventory.Categories[0].Category);
            Assert.Equal(12, inventory.Categories[0].Total);

            // 2. Tạo đề khi admin gõ "địa lí" -> khớp ngay Fast-path (0 gọi Groq), lấy đủ 10 câu từ cả 12 câu
            var groq = new ScriptedGroqClient();
            var controller = CreateChatbotController(db, groq);
            var res = ToJson(Assert.IsType<OkObjectResult>(await controller.Ask(new ChatRequest
            {
                Message = "Tạo đề Địa lí 10 câu"
            })).Value);

            Assert.True(res.GetProperty("hasDraft").GetBoolean());
            Assert.Equal(10, res.GetProperty("questions").GetArrayLength());
            Assert.Equal("Địa lý", res.GetProperty("category").GetString());
            Assert.Empty(groq.Calls);

            // 3. Kiểm tra khớp chéo cả ChatbotController và QuestionBankCandidateLoader (bao gồm Vật lý / Vật lí, Địa lý 12 / Địa lí 12)
            Assert.True(ChatbotController.IsCategoryMatch("Địa lý", "Địa lí"));
            Assert.True(ChatbotController.IsCategoryMatch("Địa lí", "Địa lý"));
            Assert.True(QuestionBankCandidateLoader.IsCategoryMatch("Vật lý", "Vật lí"));
            Assert.True(QuestionBankCandidateLoader.IsCategoryMatch("Địa lý 12", "Địa lí 12"));
            Assert.True(QuestionBankCandidateLoader.IsCategoryMatch("Kỹ thuật", "Kĩ thuật"));
            Assert.False(QuestionBankCandidateLoader.IsCategoryMatch("Địa lý", "Lịch sử"));
            Assert.False(QuestionBankCandidateLoader.IsCategoryMatch("C#", "C++"));
        }

        [Fact]
        public async Task Ask_CustomCategoryWithVietnameseIYVariant_DiaLy12AndDiaLi12_CreatesDraftWithoutGroq()
        {
            await using var conn = CreateConnection();
            await using var db = CreateContext(conn);
            await SeedAdminAsync(db);
            await SeedQuestionsAsync(db, "Địa lý 12", "Sơ cấp", 10, contentPrefix: "DL12");

            var groq = new ScriptedGroqClient();
            var controller = CreateChatbotController(db, groq);
            var res = ToJson(Assert.IsType<OkObjectResult>(await controller.Ask(new ChatRequest
            {
                Message = "Tạo đề địa lí 12 10 câu"
            })).Value);

            Assert.True(res.GetProperty("hasDraft").GetBoolean());
            Assert.Equal(10, res.GetProperty("questions").GetArrayLength());
            Assert.Equal("Địa lý 12", res.GetProperty("category").GetString());
            Assert.Empty(groq.Calls);
        }
    }
}
