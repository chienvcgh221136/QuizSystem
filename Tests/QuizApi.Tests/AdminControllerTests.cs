using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using QuizApi.Controllers;
using QuizApi.Models;
using QuizApi.Services;
using Xunit;

namespace QuizApi.Tests
{
    public class AdminControllerTests
    {
        private static QuizDbContext CreateContext(SqliteConnection connection)
        {
            var options = new DbContextOptionsBuilder<QuizDbContext>()
                .UseSqlite(connection)
                .Options;
            return new QuizDbContext(options);
        }

        private static AdminController CreateAdminController(QuizDbContext db)
        {
            var controller = new AdminController(db);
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

        private sealed record ActivityDto(
            string UserName,
            string Initials,
            string ExamTitle,
            string Status,
            DateTimeOffset? Time,
            double? Score,
            double MaxScore,
            decimal? Percentage,
            bool? Passed);

        private static List<ActivityDto> DeserializeActivity(IActionResult actionResult)
        {
            var ok = Assert.IsType<OkObjectResult>(actionResult);
            var json = JsonSerializer.Serialize(ok.Value);
            return JsonSerializer.Deserialize<List<ActivityDto>>(json) ?? new List<ActivityDto>();
        }

        private static async Task<(User Student, List<Exam> Exams)> SeedUsersAndExamsAsync(QuizDbContext db, int examCount)
        {
            var student = new User
            {
                Username = "student1",
                PasswordHash = "hash",
                FullName = "Nguyễn Văn An",
                Role = "User",
                IsActive = true,
                CreatedAt = new DateTime(2026, 1, 1)
            };
            db.Users.Add(student);
            await db.SaveChangesAsync();

            var exams = new List<Exam>();
            for (int i = 1; i <= examCount; i++)
            {
                exams.Add(new Exam
                {
                    Title = $"Đề thi #{i}",
                    Category = "Lập trình",
                    Level = "Trung cấp",
                    TimeLimit = 30,
                    TotalScore = 10,
                    Status = "Published",
                    CreatedBy = "admin",
                    CreatedAt = new DateTime(2026, 1, 1)
                });
            }
            db.Exams.AddRange(exams);
            await db.SaveChangesAsync();

            return (student, exams);
        }

        [Fact]
        public async Task GetRecentActivity_SupportsPresetTimeFilters_UsingEffectiveActivityTime()
        {
            await using var conn = TestSqliteSchemaHelper.CreateFullConnection();
            await using var db = CreateContext(conn);
            var (student, exams) = await SeedUsersAndExamsAsync(db, 6);

            // Fixed Vietnam time: 2026-12-19 14:30:00 (+07:00)
            var fixedNow = new DateTime(2026, 12, 19, 14, 30, 0);
            using var _ = AppTimeHelper.OverrideNow(fixedNow);

            db.ExamResults.AddRange(
                // #1: Submitted today (started yesterday, submitted today -> should match "today")
                new ExamResult
                {
                    ExamId = exams[0].ExamId,
                    UserId = student.UserId,
                    StartTime = new DateTime(2026, 12, 18, 23, 50, 0),
                    SubmitTime = new DateTime(2026, 12, 19, 0, 15, 0),
                    Score = 8.0,
                    Percentage = 80m,
                    ScoringVersion = ScoringVersionHelper.Scale10V1,
                    Status = "Submitted"
                },
                // #2: In_Progress started today -> should match "today"
                new ExamResult
                {
                    ExamId = exams[1].ExamId,
                    UserId = student.UserId,
                    StartTime = new DateTime(2026, 12, 19, 10, 0, 0),
                    SubmitTime = null,
                    Status = "In_Progress"
                },
                // #3: 6 days ago (2026-12-13 00:05) -> inside 7d (Dec 13..Dec 19)
                new ExamResult
                {
                    ExamId = exams[2].ExamId,
                    UserId = student.UserId,
                    StartTime = new DateTime(2026, 12, 13, 0, 0, 0),
                    SubmitTime = new DateTime(2026, 12, 13, 0, 5, 0),
                    Score = 6.0,
                    Percentage = 60m,
                    ScoringVersion = ScoringVersionHelper.Scale10V1,
                    Status = "Submitted"
                },
                // #4: 7 days ago (2026-12-12 23:55) -> outside 7d, inside this_month & 30d
                new ExamResult
                {
                    ExamId = exams[3].ExamId,
                    UserId = student.UserId,
                    StartTime = new DateTime(2026, 12, 12, 23, 30, 0),
                    SubmitTime = new DateTime(2026, 12, 12, 23, 55, 0),
                    Score = 4.0,
                    Percentage = 40m,
                    ScoringVersion = ScoringVersionHelper.Scale10V1,
                    Status = "Submitted"
                },
                // #5: Previous month but within 30d (2026-11-25) -> outside this_month, inside 30d
                new ExamResult
                {
                    ExamId = exams[4].ExamId,
                    UserId = student.UserId,
                    StartTime = new DateTime(2026, 11, 25, 9, 0, 0),
                    SubmitTime = new DateTime(2026, 11, 25, 9, 20, 0),
                    Score = 7.0,
                    Percentage = 70m,
                    ScoringVersion = ScoringVersionHelper.Scale10V1,
                    Status = "Submitted"
                },
                // #6: Older than 30d (2026-11-01) -> only in "all"
                new ExamResult
                {
                    ExamId = exams[5].ExamId,
                    UserId = student.UserId,
                    StartTime = new DateTime(2026, 11, 1, 8, 0, 0),
                    SubmitTime = new DateTime(2026, 11, 1, 8, 30, 0),
                    Score = 9.0,
                    Percentage = 90m,
                    ScoringVersion = ScoringVersionHelper.Scale10V1,
                    Status = "Submitted"
                }
            );
            await db.SaveChangesAsync();

            var controller = CreateAdminController(db);

            // Default (all) -> all 6 sorted by effective time descending
            var allItems = DeserializeActivity(await controller.GetRecentActivity());
            Assert.Equal(6, allItems.Count);
            Assert.Equal(
                new[] { "Đề thi #2", "Đề thi #1", "Đề thi #3", "Đề thi #4", "Đề thi #5", "Đề thi #6" },
                allItems.Select(x => x.ExamTitle).ToArray());
            Assert.All(allItems, item => Assert.Equal(AppTimeHelper.VietnamOffset, item.Time!.Value.Offset));

            // today -> #2 (10:00) and #1 (00:15)
            var todayItems = DeserializeActivity(await controller.GetRecentActivity(range: "today"));
            Assert.Equal(new[] { "Đề thi #2", "Đề thi #1" }, todayItems.Select(x => x.ExamTitle).ToArray());

            // 7d -> #2, #1, #3
            var weekItems = DeserializeActivity(await controller.GetRecentActivity(range: "7d"));
            Assert.Equal(new[] { "Đề thi #2", "Đề thi #1", "Đề thi #3" }, weekItems.Select(x => x.ExamTitle).ToArray());

            // this_month -> #2, #1, #3, #4
            var monthItems = DeserializeActivity(await controller.GetRecentActivity(range: "this_month"));
            Assert.Equal(new[] { "Đề thi #2", "Đề thi #1", "Đề thi #3", "Đề thi #4" }, monthItems.Select(x => x.ExamTitle).ToArray());

            // 30d -> #2, #1, #3, #4, #5
            var thirtyDayItems = DeserializeActivity(await controller.GetRecentActivity(range: "30d"));
            Assert.Equal(new[] { "Đề thi #2", "Đề thi #1", "Đề thi #3", "Đề thi #4", "Đề thi #5" }, thirtyDayItems.Select(x => x.ExamTitle).ToArray());
        }

        [Fact]
        public async Task GetRecentActivity_SupportsCustomDateRange_AndExpandedDefaultLimit()
        {
            await using var conn = TestSqliteSchemaHelper.CreateFullConnection();
            await using var db = CreateContext(conn);
            var (student, exams) = await SeedUsersAndExamsAsync(db, 14);

            // Seed 12 attempts inside 2026-12-01..2026-12-10 and 2 attempts outside
            for (int i = 0; i < 12; i++)
            {
                var time = new DateTime(2026, 12, 1, 9, 0, 0).AddHours(i * 12);
                db.ExamResults.Add(new ExamResult
                {
                    ExamId = exams[i].ExamId,
                    UserId = student.UserId,
                    StartTime = time,
                    SubmitTime = time.AddMinutes(15),
                    Score = 8.0,
                    Percentage = 80m,
                    ScoringVersion = ScoringVersionHelper.Scale10V1,
                    Status = "Submitted"
                });
            }

            // Outside lower bound
            db.ExamResults.Add(new ExamResult
            {
                ExamId = exams[12].ExamId,
                UserId = student.UserId,
                StartTime = new DateTime(2026, 11, 30, 23, 0, 0),
                SubmitTime = new DateTime(2026, 11, 30, 23, 59, 0),
                Score = 5.0,
                Percentage = 50m,
                ScoringVersion = ScoringVersionHelper.Scale10V1,
                Status = "Submitted"
            });

            // Outside upper bound
            db.ExamResults.Add(new ExamResult
            {
                ExamId = exams[13].ExamId,
                UserId = student.UserId,
                StartTime = new DateTime(2026, 12, 11, 0, 0, 0),
                SubmitTime = new DateTime(2026, 12, 11, 0, 5, 0),
                Score = 9.0,
                Percentage = 90m,
                ScoringVersion = ScoringVersionHelper.Scale10V1,
                Status = "Submitted"
            });
            await db.SaveChangesAsync();

            var controller = CreateAdminController(db);

            // Unfiltered default still returns 10
            var defaultItems = DeserializeActivity(await controller.GetRecentActivity());
            Assert.Equal(10, defaultItems.Count);

            // Custom date range returns all 12 matching rows (default limit expands to 50)
            var customItems = DeserializeActivity(await controller.GetRecentActivity(
                range: "custom",
                fromDate: "2026-12-01",
                toDate: "2026-12-10"));
            Assert.Equal(12, customItems.Count);
            Assert.DoesNotContain(customItems, x => x.ExamTitle == "Đề thi #13" || x.ExamTitle == "Đề thi #14");

            // Open-ended fromDate only
            var fromOnlyItems = DeserializeActivity(await controller.GetRecentActivity(
                range: "custom",
                fromDate: "2026-12-11"));
            var singleFrom = Assert.Single(fromOnlyItems);
            Assert.Equal("Đề thi #14", singleFrom.ExamTitle);

            // Open-ended toDate only
            var toOnlyItems = DeserializeActivity(await controller.GetRecentActivity(
                range: "custom",
                toDate: "2026-11-30"));
            var singleTo = Assert.Single(toOnlyItems);
            Assert.Equal("Đề thi #13", singleTo.ExamTitle);
        }

        [Fact]
        public async Task GetRecentActivity_ReturnsBadRequest_OnInvalidTimeFilterParameters()
        {
            await using var conn = TestSqliteSchemaHelper.CreateFullConnection();
            await using var db = CreateContext(conn);
            var controller = CreateAdminController(db);

            Assert.IsType<BadRequestObjectResult>(await controller.GetRecentActivity(range: "invalid_range"));
            Assert.IsType<BadRequestObjectResult>(await controller.GetRecentActivity(range: "custom"));
            Assert.IsType<BadRequestObjectResult>(await controller.GetRecentActivity(fromDate: "19-12-2026"));
            Assert.IsType<BadRequestObjectResult>(await controller.GetRecentActivity(toDate: "not-a-date"));
            Assert.IsType<BadRequestObjectResult>(await controller.GetRecentActivity(
                range: "custom",
                fromDate: "2026-12-20",
                toDate: "2026-12-10"));
        }

        [Fact]
        public async Task GetStats_CountsOnlyActiveQuestions()
        {
            await using var conn = TestSqliteSchemaHelper.CreateFullConnection();
            await using var db = CreateContext(conn);

            db.QuestionBank.AddRange(
                new QuestionBank { Category = "C#", Level = "Sơ cấp", Content = "Active Q1", OptionA = "A", OptionB = "B", CorrectOption = "A", IsActive = true, CreatedAt = DateTime.UtcNow },
                new QuestionBank { Category = "C#", Level = "Sơ cấp", Content = "Active Q2", OptionA = "A", OptionB = "B", CorrectOption = "A", IsActive = true, CreatedAt = DateTime.UtcNow },
                new QuestionBank { Category = "C#", Level = "Sơ cấp", Content = "Retired Q3", OptionA = "A", OptionB = "B", CorrectOption = "A", IsActive = false, CreatedAt = DateTime.UtcNow }
            );
            await db.SaveChangesAsync();

            var controller = CreateAdminController(db);
            var ok = Assert.IsType<OkObjectResult>(await controller.GetStats());
            var json = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value)).RootElement;
            Assert.Equal(2, json.GetProperty("TotalQuestions").GetInt32());
        }
    }
}
