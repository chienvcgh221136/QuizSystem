using System;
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

            // Đang hoạt động -> chặn xóa (bắt buộc vô hiệu hóa trước)
            var activeBlock = await controller.DeleteUser(targetUser.UserId);
            Assert.IsType<ConflictObjectResult>(activeBlock);

            // Vô hiệu hóa -> cho phép xóa cứng sạch dữ liệu phụ thuộc
            var persistedTarget = await db.Users.FindAsync(targetUser.UserId);
            persistedTarget!.IsActive = false;
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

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

        [Fact]
        public async Task UpdateUser_BlocksAdminFromEditingOwnAccount_WhileAllowingEditingOtherUsers()
        {
            await using var connection = CreateForeignKeyEnforcedConnection();
            await using var db = CreateContext(connection);

            var admin = new User
            {
                Username = "admin_self",
                PasswordHash = "hash",
                FullName = "Admin Gốc",
                Email = "admin@example.com",
                Role = "Admin",
                IsActive = true,
                CreatedAt = DateTime.Now
            };
            var student = new User
            {
                Username = "student_other",
                PasswordHash = "hash",
                FullName = "Học Viên",
                Email = "student@example.com",
                Role = "User",
                IsActive = true,
                CreatedAt = DateTime.Now
            };
            db.Users.AddRange(admin, student);
            await db.SaveChangesAsync();

            var controller = new UsersController(db)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                        {
                            new Claim(ClaimTypes.NameIdentifier, admin.UserId.ToString()),
                            new Claim(ClaimTypes.Name, admin.Username!),
                            new Claim(ClaimTypes.Role, "Admin")
                        }, "TestAuth"))
                    }
                }
            };

            // Admin tự sửa chính mình -> 409 Conflict (CANNOT_EDIT_SELF) và DB không đổi
            var selfEditRes = await controller.UpdateUser(admin.UserId, new User
            {
                UserId = admin.UserId,
                Username = admin.Username,
                FullName = "Tên Mới",
                Email = "new@example.com",
                Role = "User",
                IsActive = false
            });
            var conflict = Assert.IsType<ConflictObjectResult>(selfEditRes);
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(conflict.Value));
            Assert.Equal("CANNOT_EDIT_SELF", doc.RootElement.GetProperty("code").GetString());

            var persistedAdmin = await db.Users.AsNoTracking().SingleAsync(u => u.UserId == admin.UserId);
            Assert.Equal("Admin Gốc", persistedAdmin.FullName);
            Assert.Equal("Admin", persistedAdmin.Role);
            Assert.True(persistedAdmin.IsActive);

            // Admin sửa tài khoản khác -> 204 NoContent
            var otherEditRes = await controller.UpdateUser(student.UserId, new User
            {
                UserId = student.UserId,
                Username = student.Username,
                FullName = "Học Viên Đã Sửa",
                Email = "updated@example.com",
                Role = "User",
                IsActive = true
            });
            Assert.IsType<NoContentResult>(otherEditRes);

            var persistedStudent = await db.Users.AsNoTracking().SingleAsync(u => u.UserId == student.UserId);
            Assert.Equal("Học Viên Đã Sửa", persistedStudent.FullName);
        }

        [Fact]
        public async Task DeactivateAndDeleteUser_EnforcesInProgress_GroupMin2_AssignmentStatus_AndTransfersCreatedBy()
        {
            var now = new DateTime(2026, 12, 22, 1, 0, 0);
            using var _ = AppTimeHelper.OverrideNow(now);

            await using var conn = CreateForeignKeyEnforcedConnection();
            await using var db = CreateContext(connection: conn);

            var currentAdmin = new User { Username = "admin_exec", PasswordHash = "hash", FullName = "Admin Exec", Role = "Admin", IsActive = true, CreatedAt = now };
            var oldAdmin = new User { Username = "admin_old", PasswordHash = "hash", FullName = "Old Admin", Role = "Admin", IsActive = false, CreatedAt = now };
            var sTarget = new User { Username = "s_target", PasswordHash = "hash", FullName = "Target Student", Role = "User", IsActive = true, CreatedAt = now };
            var s2 = new User { Username = "s_two", PasswordHash = "hash", FullName = "Student Two", Role = "User", IsActive = true, CreatedAt = now };
            var s3 = new User { Username = "s_three", PasswordHash = "hash", FullName = "Student Three", Role = "User", IsActive = true, CreatedAt = now };
            db.Users.AddRange(currentAdmin, oldAdmin, sTarget, s2, s3);
            await db.SaveChangesAsync();

            var exam = new Exam
            {
                Title = "Đề Test Delete User",
                Category = "C#",
                Level = "Trung cấp",
                TimeLimit = 20,
                TotalScore = 10,
                Status = "Published",
                AccessMode = "Assigned",
                CreatedBy = oldAdmin.Username,
                CreatedAt = now
            };
            db.Exams.Add(exam);
            await db.SaveChangesAsync();

            var usersCtrl = new UsersController(db)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                        {
                            new Claim(ClaimTypes.NameIdentifier, currentAdmin.UserId.ToString()),
                            new Claim(ClaimTypes.Name, currentAdmin.Username!),
                            new Claim(ClaimTypes.Role, "Admin")
                        }, "TestAuth"))
                    }
                }
            };
            var groupsCtrl = new StudentGroupsController(db, new ExamAssignmentSyncService(db))
            {
                ControllerContext = usersCtrl.ControllerContext
            };
            var assignCtrl = new ExamAssignmentsController(db, new ExamAssignmentSyncService(db))
            {
                ControllerContext = usersCtrl.ControllerContext
            };

            // 1. Tạo nhóm < 2 thành viên -> 400 BadRequest; gỡ xuống < 2 -> 409 Conflict
            Assert.IsType<BadRequestObjectResult>(await groupsCtrl.CreateGroup(new CreateStudentGroupRequest
            {
                Name = "Nhóm Thiếu Người",
                UserIds = new System.Collections.Generic.List<int> { sTarget.UserId }
            }));

            var gRes = Assert.IsType<CreatedAtActionResult>(await groupsCtrl.CreateGroup(new CreateStudentGroupRequest
            {
                Name = "Nhóm Đủ 2 Người",
                UserIds = new System.Collections.Generic.List<int> { sTarget.UserId, s2.UserId }
            }));
            int groupId = JsonDocument.Parse(JsonSerializer.Serialize(gRes.Value, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }))
                .RootElement.GetProperty("groupId").GetInt32();

            var removeMinBlock = Assert.IsType<ConflictObjectResult>(await groupsCtrl.RemoveMember(groupId, sTarget.UserId));
            Assert.Equal("GROUP_MIN_MEMBERS_REQUIRED", JsonDocument.Parse(JsonSerializer.Serialize(removeMinBlock.Value)).RootElement.GetProperty("code").GetString());

            // 2. Tạo đợt giao đề đang mở cho nhóm
            var aRes = Assert.IsType<CreatedAtActionResult>(await assignCtrl.CreateAssignment(exam.ExamId, new UpsertExamAssignmentRequest
            {
                Title = "Đợt Đang Mở",
                OpenAt = AppTimeHelper.ToVietnamOffset(now.AddMinutes(-10)),
                DueAt = AppTimeHelper.ToVietnamOffset(now.AddMinutes(30)),
                GroupIds = new System.Collections.Generic.List<int> { groupId }
            }));
            int assignmentId = JsonDocument.Parse(JsonSerializer.Serialize(aRes.Value, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }))
                .RootElement.GetProperty("assignmentId").GetInt32();

            // 3. Seed bài thi In_Progress cho sTarget -> không thể vô hiệu hóa
            var inProgressResult = new ExamResult
            {
                ExamId = exam.ExamId,
                UserId = sTarget.UserId,
                StartTime = now.AddMinutes(-5),
                Status = "In_Progress",
                SnapshotVersion = 1,
                AssignmentId = assignmentId
            };
            db.ExamResults.Add(inProgressResult);
            await db.SaveChangesAsync();

            var deactBlocked = Assert.IsType<ConflictObjectResult>(await usersCtrl.UpdateUser(sTarget.UserId, new User
            {
                UserId = sTarget.UserId,
                Username = sTarget.Username,
                FullName = sTarget.FullName,
                Role = "User",
                IsActive = false
            }));
            Assert.Equal("USER_HAS_IN_PROGRESS_ATTEMPTS", JsonDocument.Parse(JsonSerializer.Serialize(deactBlocked.Value)).RootElement.GetProperty("code").GetString());

            // 4. Hoàn thành bài thi -> Vô hiệu hóa thành công
            inProgressResult.Status = "Submitted";
            inProgressResult.SubmitTime = now;
            await db.SaveChangesAsync();

            Assert.IsType<NoContentResult>(await usersCtrl.UpdateUser(sTarget.UserId, new User
            {
                UserId = sTarget.UserId,
                Username = sTarget.Username,
                FullName = sTarget.FullName,
                Role = "User",
                IsActive = false
            }));

            // 5. Đang nằm trong nhóm chỉ có 2 người (sTarget, s2) -> bị chặn USER_GROUP_MIN_MEMBERS_VIOLATION
            var groupMinBlocked = Assert.IsType<ConflictObjectResult>(await usersCtrl.DeleteUser(sTarget.UserId));
            Assert.Equal("USER_GROUP_MIN_MEMBERS_VIOLATION", JsonDocument.Parse(JsonSerializer.Serialize(groupMinBlocked.Value)).RootElement.GetProperty("code").GetString());

            // 6. Thêm s3 vào nhóm (3 người -> xóa sTarget còn 2 người) nhưng vẫn trong đợt giao đang hoạt động -> bị chặn USER_IN_ACTIVE_ASSIGNMENTS
            Assert.IsType<OkObjectResult>(await groupsCtrl.AddMembers(groupId, new AddGroupMembersRequest
            {
                UserIds = new System.Collections.Generic.List<int> { s3.UserId }
            }));

            var activeAssignBlocked = Assert.IsType<ConflictObjectResult>(await usersCtrl.DeleteUser(sTarget.UserId));
            Assert.Equal("USER_IN_ACTIVE_ASSIGNMENTS", JsonDocument.Parse(JsonSerializer.Serialize(activeAssignBlocked.Value)).RootElement.GetProperty("code").GetString());

            // 7. Hủy đợt giao đề -> sTarget đủ điều kiện xóa vĩnh viễn!
            Assert.IsType<OkObjectResult>(await assignCtrl.CancelAssignment(assignmentId));
            Assert.IsType<NoContentResult>(await usersCtrl.DeleteUser(sTarget.UserId));
            Assert.Null(await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.UserId == sTarget.UserId));
            Assert.Equal(2, await db.StudentGroupMembers.AsNoTracking().CountAsync(m => m.GroupId == groupId && m.IsActive));

            // 8. Admin cũ (oldAdmin đã vô hiệu hóa) từng tạo nhóm khác -> khi xóa, quyền CreatedBy được chuyển sang currentAdmin
            var ownedGroup = new StudentGroup
            {
                Name = "Nhóm Do OldAdmin Tạo",
                NormalizedName = "NHÓM DO OLDADMIN TẠO",
                IsActive = true,
                CreatedBy = oldAdmin.UserId,
                CreatedAt = now
            };
            db.StudentGroups.Add(ownedGroup);
            await db.SaveChangesAsync();

            Assert.IsType<NoContentResult>(await usersCtrl.DeleteUser(oldAdmin.UserId));
            Assert.Null(await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.UserId == oldAdmin.UserId));
            var transferredGroup = await db.StudentGroups.AsNoTracking().SingleAsync(g => g.GroupId == ownedGroup.GroupId);
            Assert.Equal(currentAdmin.UserId, transferredGroup.CreatedBy);
        }
    }
}
