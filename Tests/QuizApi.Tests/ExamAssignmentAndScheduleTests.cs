using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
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
using QuizApi.Services.ExamAssistant;
using Xunit;

namespace QuizApi.Tests
{
    public class ExamAssignmentAndScheduleTests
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

        private static StudentGroupsController CreateGroupsController(QuizDbContext db, User admin)
        {
            var ctrl = new StudentGroupsController(db, new ExamAssignmentSyncService(db));
            ctrl.ControllerContext = CreateControllerContext(admin.UserId, admin.Username!, "Admin");
            return ctrl;
        }

        private static ExamAssignmentsController CreateAssignmentsController(QuizDbContext db, User admin)
        {
            var ctrl = new ExamAssignmentsController(db, new ExamAssignmentSyncService(db));
            ctrl.ControllerContext = CreateControllerContext(admin.UserId, admin.Username!, "Admin");
            return ctrl;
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

        private static ExamResultsController CreateExamResultsController(QuizDbContext db, User user)
        {
            var services = new ServiceCollection().BuildServiceProvider();
            var wrongSvc = new WrongQuestionService(db, NullLogger<WrongQuestionService>.Instance, services);
            var finSvc = new ExamSessionFinalizationService(db, wrongSvc, NullLogger<ExamSessionFinalizationService>.Instance);
            var ctrl = new ExamResultsController(db, wrongSvc, NullLogger<ExamResultsController>.Instance, finSvc);
            ctrl.ControllerContext = CreateControllerContext(user.UserId, user.Username!, user.Role!);
            return ctrl;
        }

        private static NotificationsController CreateNotificationsController(QuizDbContext db, User user)
        {
            var ctrl = new NotificationsController(db);
            ctrl.ControllerContext = CreateControllerContext(user.UserId, user.Username!, user.Role!);
            return ctrl;
        }

        private static UsersController CreateUsersController(QuizDbContext db, User admin)
        {
            var ctrl = new UsersController(db, NullLogger<UsersController>.Instance, new ExamAssignmentSyncService(db));
            ctrl.ControllerContext = CreateControllerContext(admin.UserId, admin.Username!, "Admin");
            return ctrl;
        }

        private static async Task<User> SeedUserAsync(QuizDbContext db, string username, string role = "User", bool isActive = true)
        {
            var u = new User
            {
                Username = username,
                PasswordHash = "hash",
                FullName = username,
                Email = $"{username}@test.local",
                Role = role,
                IsActive = isActive,
                CreatedAt = AppTimeHelper.NowVietnam()
            };
            db.Users.Add(u);
            await db.SaveChangesAsync();
            return u;
        }

        private static async Task<Exam> SeedExamWith10QuestionsAsync(
            QuizDbContext db,
            string title,
            string status = "Published",
            string accessMode = "Public",
            int timeLimit = 30,
            int? approvedBy = null)
        {
            var now = AppTimeHelper.NowVietnam();
            var exam = new Exam
            {
                Title = title,
                Category = "C#",
                Level = "Trung cấp",
                TimeLimit = timeLimit,
                TotalScore = 10,
                Status = status,
                AccessMode = accessMode,
                CreatedBy = "admin",
                CreatedAt = now,
                ApprovedBy = approvedBy,
                ApprovedAt = status == "Published" ? now : null
            };
            db.Exams.Add(exam);
            await db.SaveChangesAsync();

            var qs = new List<QuestionBank>();
            for (int i = 1; i <= 10; i++)
            {
                qs.Add(new QuestionBank
                {
                    Category = "C#",
                    Level = "Trung cấp",
                    Content = $"{title} - Câu {i}?",
                    OptionA = "Đáp án A",
                    OptionB = "Đáp án B",
                    OptionC = "Đáp án C",
                    OptionD = "Đáp án D",
                    CorrectOption = "A",
                    IsActive = true,
                    CreatedAt = now
                });
            }
            db.QuestionBank.AddRange(qs);
            await db.SaveChangesAsync();

            for (int i = 0; i < qs.Count; i++)
            {
                db.ExamQuestions.Add(new ExamQuestion
                {
                    ExamId = exam.ExamId,
                    QuestionId = qs[i].QuestionId,
                    OrderIndex = i + 1
                });
            }
            await db.SaveChangesAsync();
            return exam;
        }

        private static JsonElement ToJson(object? value) =>
            JsonSerializer.SerializeToElement(value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        // 1. Khử trùng & Nguồn người nhận (Group, Direct, Both)
        [Fact]
        public async Task Deduplication_BothAndMultiGroupProduceSingleRecipientWithAccurateSourceType()
        {
            var now = new DateTime(2026, 12, 13, 9, 0, 0);
            using var _ = AppTimeHelper.OverrideNow(now);

            await using var conn = TestSqliteSchemaHelper.CreateFullConnection();
            await using var db = CreateContext(conn);

            var admin = await SeedUserAsync(db, "admin", "Admin");
            var sBoth = await SeedUserAsync(db, "student_both");
            var sTwoGroups = await SeedUserAsync(db, "student_2groups");
            var sGroupBAnchor = await SeedUserAsync(db, "student_b_anchor");
            var exam = await SeedExamWith10QuestionsAsync(db, "Đề Khử Trùng", approvedBy: admin.UserId);

            var groupsCtrl = CreateGroupsController(db, admin);
            var g1Res = Assert.IsType<CreatedAtActionResult>(await groupsCtrl.CreateGroup(new CreateStudentGroupRequest
            {
                Name = "Nhóm A",
                UserIds = new List<int> { sBoth.UserId, sTwoGroups.UserId }
            }));
            int group1Id = ToJson(g1Res.Value).GetProperty("groupId").GetInt32();

            var g2Res = Assert.IsType<CreatedAtActionResult>(await groupsCtrl.CreateGroup(new CreateStudentGroupRequest
            {
                Name = "Nhóm B",
                UserIds = new List<int> { sTwoGroups.UserId, sGroupBAnchor.UserId }
            }));
            int group2Id = ToJson(g2Res.Value).GetProperty("groupId").GetInt32();

            var assignCtrl = CreateAssignmentsController(db, admin);
            var createRes = Assert.IsType<CreatedAtActionResult>(await assignCtrl.CreateAssignment(exam.ExamId, new UpsertExamAssignmentRequest
            {
                Title = "Đợt 1",
                GroupIds = new List<int> { group1Id, group2Id },
                UserIds = new List<int> { sBoth.UserId }
            }));
            int assignmentId = ToJson(createRes.Value).GetProperty("assignmentId").GetInt32();

            var recipients = await db.ExamAssignmentRecipients
                .AsNoTracking()
                .Where(r => r.AssignmentId == assignmentId)
                .OrderBy(r => r.UserId)
                .ToListAsync();

            Assert.Equal(3, recipients.Count);
            var recBoth = Assert.Single(recipients, r => r.UserId == sBoth.UserId);
            Assert.Equal("Both", recBoth.SourceType);
            Assert.True(recBoth.IsActive);

            var recMultiGroup = Assert.Single(recipients, r => r.UserId == sTwoGroups.UserId);
            Assert.Equal("Group", recMultiGroup.SourceType);
            Assert.True(recMultiGroup.IsActive);
        }

        // 2. Lịch sử kiểm toán (Granted, SourceChanged, Revoked) & FK NO ACTION
        [Fact]
        public async Task RecipientHistory_TracksAllTransitions_AndEnforcesNoActionFkOnDelete()
        {
            var now = new DateTime(2026, 12, 13, 9, 0, 0);
            using var _ = AppTimeHelper.OverrideNow(now);

            await using var conn = TestSqliteSchemaHelper.CreateFullConnection();
            await using var db = CreateContext(conn);

            var admin = await SeedUserAsync(db, "admin", "Admin");
            var student = await SeedUserAsync(db, "student1");
            var otherStudent = await SeedUserAsync(db, "student2");
            var anchorStudent = await SeedUserAsync(db, "student3");
            var exam = await SeedExamWith10QuestionsAsync(db, "Đề Audit", approvedBy: admin.UserId);

            var groupsCtrl = CreateGroupsController(db, admin);
            var gRes = Assert.IsType<CreatedAtActionResult>(await groupsCtrl.CreateGroup(new CreateStudentGroupRequest
            {
                Name = "Lớp 12A",
                UserIds = new List<int> { otherStudent.UserId, anchorStudent.UserId }
            }));
            int groupId = ToJson(gRes.Value).GetProperty("groupId").GetInt32();

            var assignCtrl = CreateAssignmentsController(db, admin);
            // Step 1: Granted Direct
            var cRes = Assert.IsType<CreatedAtActionResult>(await assignCtrl.CreateAssignment(exam.ExamId, new UpsertExamAssignmentRequest
            {
                GroupIds = new List<int> { groupId },
                UserIds = new List<int> { student.UserId }
            }));
            int assignmentId = ToJson(cRes.Value).GetProperty("assignmentId").GetInt32();

            // Step 2: Add student to group -> SourceChanged Direct -> Both
            Assert.IsType<OkObjectResult>(await groupsCtrl.AddMembers(groupId, new AddGroupMembersRequest
            {
                UserIds = new List<int> { student.UserId }
            }));

            // Step 3: Remove student from group -> SourceChanged Both -> Direct
            Assert.IsType<OkObjectResult>(await groupsCtrl.RemoveMember(groupId, student.UserId));

            // Step 4: Remove direct target -> Revoked
            Assert.IsType<OkObjectResult>(await assignCtrl.UpdateAssignment(assignmentId, new UpsertExamAssignmentRequest
            {
                GroupIds = new List<int> { groupId },
                UserIds = new List<int>()
            }));

            // Step 5: Re-add direct target -> Granted again
            Assert.IsType<OkObjectResult>(await assignCtrl.UpdateAssignment(assignmentId, new UpsertExamAssignmentRequest
            {
                GroupIds = new List<int> { groupId },
                UserIds = new List<int> { student.UserId }
            }));

            var recipient = await db.ExamAssignmentRecipients.SingleAsync(r => r.AssignmentId == assignmentId && r.UserId == student.UserId);
            var history = await db.ExamAssignmentRecipientHistory
                .AsNoTracking()
                .Where(h => h.RecipientId == recipient.RecipientId)
                .OrderBy(h => h.HistoryId)
                .ToListAsync();

            Assert.Equal(5, history.Count);
            Assert.Equal(("Granted", (string?)null, "Direct"), (history[0].Action, history[0].PreviousSourceType, history[0].NewSourceType));
            Assert.Equal(("SourceChanged", "Direct", "Both"), (history[1].Action, history[1].PreviousSourceType, history[1].NewSourceType));
            Assert.Equal(("SourceChanged", "Both", "Direct"), (history[2].Action, history[2].PreviousSourceType, history[2].NewSourceType));
            Assert.Equal(("Revoked", "Direct", (string?)null), (history[3].Action, history[3].PreviousSourceType, history[3].NewSourceType));
            Assert.Equal(("Granted", "Direct", "Direct"), (history[4].Action, history[4].PreviousSourceType, history[4].NewSourceType));

            // Verify FK NO ACTION prevents hard-deleting recipient at DB level (ExecuteDeleteAsync bypasses EF tracker)
            await Assert.ThrowsAsync<SqliteException>(() =>
                db.ExamAssignmentRecipients
                    .Where(r => r.RecipientId == recipient.RecipientId)
                    .ExecuteDeleteAsync());
        }

        // 3. Thành viên nhóm tạo MemberId mới & Xóa mềm nhóm
        [Fact]
        public async Task StudentGroupMembers_ReAddCreatesNewMemberId_AndSoftDeleteUpdatesMembersAndBlocksActiveAssignment()
        {
            var now = new DateTime(2026, 12, 13, 9, 0, 0);
            using var _ = AppTimeHelper.OverrideNow(now);

            await using var conn = TestSqliteSchemaHelper.CreateFullConnection();
            await using var db = CreateContext(conn);

            var admin = await SeedUserAsync(db, "admin", "Admin");
            var student = await SeedUserAsync(db, "s1");
            var anchor1 = await SeedUserAsync(db, "anchor1");
            var anchor2 = await SeedUserAsync(db, "anchor2");
            var exam = await SeedExamWith10QuestionsAsync(db, "Đề Nhóm", approvedBy: admin.UserId);

            var groupsCtrl = CreateGroupsController(db, admin);
            var gRes = Assert.IsType<CreatedAtActionResult>(await groupsCtrl.CreateGroup(new CreateStudentGroupRequest
            {
                Name = "  Nhóm   Toán  1  ",
                UserIds = new List<int> { student.UserId, anchor1.UserId, anchor2.UserId }
            }));
            int groupId = ToJson(gRes.Value).GetProperty("groupId").GetInt32();

            // Normalized duplicate name rejected with 409
            Assert.IsType<ConflictObjectResult>(await groupsCtrl.CreateGroup(new CreateStudentGroupRequest
            {
                Name = "nhóm toán 1",
                UserIds = new List<int> { anchor1.UserId, anchor2.UserId }
            }));

            int firstMemberId = (await db.StudentGroupMembers.SingleAsync(m => m.GroupId == groupId && m.UserId == student.UserId)).MemberId;

            // Remove -> Re-add creates new MemberId without overwriting old row
            Assert.IsType<OkObjectResult>(await groupsCtrl.RemoveMember(groupId, student.UserId));
            Assert.IsType<OkObjectResult>(await groupsCtrl.AddMembers(groupId, new AddGroupMembersRequest { UserIds = new List<int> { student.UserId } }));

            var allMemberRows = await db.StudentGroupMembers
                .AsNoTracking()
                .Where(m => m.GroupId == groupId && m.UserId == student.UserId)
                .OrderBy(m => m.MemberId)
                .ToListAsync();

            Assert.Equal(2, allMemberRows.Count);
            Assert.Equal(firstMemberId, allMemberRows[0].MemberId);
            Assert.False(allMemberRows[0].IsActive);
            Assert.NotNull(allMemberRows[0].RemovedAt);
            Assert.Equal(admin.UserId, allMemberRows[0].RemovedBy);
            Assert.True(allMemberRows[1].MemberId > firstMemberId);
            Assert.True(allMemberRows[1].IsActive);
            Assert.Null(allMemberRows[1].RemovedAt);

            // Assign exam to group -> DeleteGroup blocked with 409
            var assignCtrl = CreateAssignmentsController(db, admin);
            var aRes = Assert.IsType<CreatedAtActionResult>(await assignCtrl.CreateAssignment(exam.ExamId, new UpsertExamAssignmentRequest
            {
                GroupIds = new List<int> { groupId }
            }));
            int assignmentId = ToJson(aRes.Value).GetProperty("assignmentId").GetInt32();

            Assert.IsType<ConflictObjectResult>(await groupsCtrl.DeleteGroup(groupId));

            // Cancel assignment -> DeleteGroup soft-deletes group AND active members atomically
            Assert.IsType<OkObjectResult>(await assignCtrl.CancelAssignment(assignmentId));
            Assert.IsType<OkObjectResult>(await groupsCtrl.DeleteGroup(groupId));

            var deletedGroup = await db.StudentGroups.AsNoTracking().SingleAsync(g => g.GroupId == groupId);
            Assert.False(deletedGroup.IsActive);
            Assert.NotNull(deletedGroup.DeletedAt);
            Assert.Equal(admin.UserId, deletedGroup.DeletedBy);

            var secondMember = await db.StudentGroupMembers.AsNoTracking().SingleAsync(m => m.MemberId == allMemberRows[1].MemberId);
            Assert.False(secondMember.IsActive);
            Assert.NotNull(secondMember.RemovedAt);
            Assert.Equal(admin.UserId, secondMember.RemovedBy);
        }

        // 4. Chính sách DueAt thống nhất, Exam.Status, IsActive, Ranh giới OpenAt/DueAt & DELETE user 409
        [Fact]
        public async Task UnifiedDueAtPolicy_Boundaries_InactiveUser_AndDeleteUserProtection()
        {
            var t0 = new DateTime(2026, 12, 13, 10, 0, 0);
            await using var conn = TestSqliteSchemaHelper.CreateFullConnection();
            await using var db = CreateContext(conn);

            var admin = await SeedUserAsync(db, "admin", "Admin");
            var s1 = await SeedUserAsync(db, "s1");
            var s2 = await SeedUserAsync(db, "s2");
            var sAnchor = await SeedUserAsync(db, "s_anchor");
            var sInactive = await SeedUserAsync(db, "s_inactive", isActive: false);
            var exam = await SeedExamWith10QuestionsAsync(db, "Đề Chính Sách", status: "Published", approvedBy: admin.UserId);

            var groupsCtrl = CreateGroupsController(db, admin);
            var assignCtrl = CreateAssignmentsController(db, admin);
            var usersCtrl = CreateUsersController(db, admin);
            var examsCtrl = CreateExamsController(db, admin);

            int groupId;
            int assignmentId;
            using (AppTimeHelper.OverrideNow(t0))
            {
                var gRes = Assert.IsType<CreatedAtActionResult>(await groupsCtrl.CreateGroup(new CreateStudentGroupRequest
                {
                    Name = "Nhóm Chính Sách",
                    UserIds = new List<int> { s1.UserId, sAnchor.UserId }
                }));
                groupId = ToJson(gRes.Value).GetProperty("groupId").GetInt32();

                // Reject inactive user in target
                Assert.IsType<BadRequestObjectResult>(await assignCtrl.CreateAssignment(exam.ExamId, new UpsertExamAssignmentRequest
                {
                    UserIds = new List<int> { sInactive.UserId }
                }));

                // Create assignment opening at 10:30, due at 11:00
                var aRes = Assert.IsType<CreatedAtActionResult>(await assignCtrl.CreateAssignment(exam.ExamId, new UpsertExamAssignmentRequest
                {
                    Title = "Đợt Ranh Giới",
                    OpenAt = AppTimeHelper.ToVietnamOffset(t0.AddMinutes(30)),
                    DueAt = AppTimeHelper.ToVietnamOffset(t0.AddMinutes(60)),
                    GroupIds = new List<int> { groupId }
                }));
                assignmentId = ToJson(aRes.Value).GetProperty("assignmentId").GetInt32();
            }

            // Before OpenAt (10:29:59): StartExam forbidden
            using (AppTimeHelper.OverrideNow(t0.AddMinutes(29).AddSeconds(59)))
            {
                var s1ResCtrl = CreateExamResultsController(db, s1);
                var res = Assert.IsType<ObjectResult>(await s1ResCtrl.StartExam(new StartExamRequest { ExamId = exam.ExamId }));
                Assert.Equal(403, res.StatusCode);
                Assert.Equal("EXAM_NOT_OPEN_YET", ToJson(res.Value).GetProperty("code").GetString());
            }

            // At exact DueAt (11:00:00): StartExam forbidden AND adding s2 to group MUST NOT grant new recipient!
            using (AppTimeHelper.OverrideNow(t0.AddMinutes(60)))
            {
                var s1ResCtrl = CreateExamResultsController(db, s1);
                var startAtDue = Assert.IsType<ObjectResult>(await s1ResCtrl.StartExam(new StartExamRequest { ExamId = exam.ExamId }));
                Assert.Equal(403, startAtDue.StatusCode);
                Assert.Equal("EXAM_OVERDUE", ToJson(startAtDue.Value).GetProperty("code").GetString());

                // Add s2 to group when assignment is already Overdue -> s2 does NOT get recipient, s1 preserved
                Assert.IsType<OkObjectResult>(await groupsCtrl.AddMembers(groupId, new AddGroupMembersRequest { UserIds = new List<int> { s2.UserId } }));
                Assert.False(await db.ExamAssignmentRecipients.AnyAsync(r => r.AssignmentId == assignmentId && r.UserId == s2.UserId));
                Assert.True(await db.ExamAssignmentRecipients.AnyAsync(r => r.AssignmentId == assignmentId && r.UserId == s1.UserId && r.IsActive));
            }

            // Deactivate s1 -> revokes s1's active recipient; reactivate while Overdue -> does NOT re-grant!
            using (AppTimeHelper.OverrideNow(t0.AddMinutes(65)))
            {
                Assert.IsType<NoContentResult>(await usersCtrl.UpdateUser(s1.UserId, new User
                {
                    UserId = s1.UserId,
                    Username = s1.Username,
                    FullName = s1.FullName,
                    Role = "User",
                    IsActive = false
                }));
                var recAfterDeact = await db.ExamAssignmentRecipients.AsNoTracking().SingleAsync(r => r.AssignmentId == assignmentId && r.UserId == s1.UserId);
                Assert.False(recAfterDeact.IsActive);
                Assert.Equal("AccountDeactivated", recAfterDeact.RevokedReason);

                Assert.IsType<NoContentResult>(await usersCtrl.UpdateUser(s1.UserId, new User
                {
                    UserId = s1.UserId,
                    Username = s1.Username,
                    FullName = s1.FullName,
                    Role = "User",
                    IsActive = true
                }));
                var recAfterReactOverdue = await db.ExamAssignmentRecipients.AsNoTracking().SingleAsync(r => r.AssignmentId == assignmentId && r.UserId == s1.UserId);
                Assert.False(recAfterReactOverdue.IsActive);
            }

            // Archive exam, extend assignment DueAt = null via PUT -> syncs independently of Archived status, restores s1 & grants s2 (both active in group)
            using (AppTimeHelper.OverrideNow(t0.AddMinutes(70)))
            {
                Assert.IsType<OkObjectResult>(await examsCtrl.ArchiveExam(exam.ExamId));
                Assert.IsType<OkObjectResult>(await assignCtrl.UpdateAssignment(assignmentId, new UpsertExamAssignmentRequest
                {
                    Title = "Đợt Gia Hạn Không Giới Hạn",
                    OpenAt = AppTimeHelper.ToVietnamOffset(t0.AddMinutes(80)),
                    DueAt = null,
                    GroupIds = new List<int> { groupId }
                }));

                var recS1 = await db.ExamAssignmentRecipients.AsNoTracking().SingleAsync(r => r.AssignmentId == assignmentId && r.UserId == s1.UserId);
                var recS2 = await db.ExamAssignmentRecipients.AsNoTracking().SingleAsync(r => r.AssignmentId == assignmentId && r.UserId == s2.UserId);
                Assert.True(recS1.IsActive);
                Assert.True(recS2.IsActive);

                // Restore -> Approve (Assigned) -> at exact OpenAt (11:20:00) StartExam succeeds!
                Assert.IsType<OkObjectResult>(await examsCtrl.RestoreExam(exam.ExamId));
                Assert.IsType<OkObjectResult>(await examsCtrl.ApproveExam(exam.ExamId, new ApproveExamRequest { AccessMode = "Assigned" }));
            }

            using (AppTimeHelper.OverrideNow(t0.AddMinutes(80)))
            {
                var s2ResCtrl = CreateExamResultsController(db, s2);
                var startAtOpen = Assert.IsType<OkObjectResult>(await s2ResCtrl.StartExam(new StartExamRequest { ExamId = exam.ExamId }));
                Assert.False(ToJson(startAtOpen.Value).GetProperty("resumed").GetBoolean());
            }

            // DELETE /api/users/{id} blocked with 409 for admin (CreatedBy), s1 (recipient/group member), s2 (ExamResultAssignmentLinks)
            Assert.IsType<ConflictObjectResult>(await usersCtrl.DeleteUser(admin.UserId));
            Assert.IsType<ConflictObjectResult>(await usersCtrl.DeleteUser(s1.UserId));
            Assert.IsType<ConflictObjectResult>(await usersCtrl.DeleteUser(s2.UserId));

            // TimeLimit <= 0 rejected with 400 on StartExam
            var invalidExam = await SeedExamWith10QuestionsAsync(db, "Đề TimeLimit 0", status: "Published", timeLimit: 0, approvedBy: admin.UserId);
            var s1Ctrl = CreateExamResultsController(db, s1);
            Assert.IsType<BadRequestObjectResult>(await s1Ctrl.StartExam(new StartExamRequest { ExamId = invalidExam.ExamId }));
        }

        // 5. Tách 3 quyền thi & Admin preview (Hướng A)
        [Fact]
        public async Task ThreeRightsSeparation_AndAdminPreviewOptionA()
        {
            var now = new DateTime(2026, 12, 13, 14, 0, 0);
            using var _ = AppTimeHelper.OverrideNow(now);

            await using var conn = TestSqliteSchemaHelper.CreateFullConnection();
            await using var db = CreateContext(conn);

            var admin = await SeedUserAsync(db, "admin", "Admin");
            var student = await SeedUserAsync(db, "student_inprog");
            var publicExam = await SeedExamWith10QuestionsAsync(db, "Đề Công Khai", accessMode: "Public", approvedBy: admin.UserId);
            var assignedExam = await SeedExamWith10QuestionsAsync(db, "Đề Chỉ Định", accessMode: "Assigned", approvedBy: admin.UserId);

            var assignCtrl = CreateAssignmentsController(db, admin);
            var aRes = Assert.IsType<CreatedAtActionResult>(await assignCtrl.CreateAssignment(assignedExam.ExamId, new UpsertExamAssignmentRequest
            {
                UserIds = new List<int> { student.UserId }
            }));
            int assignmentId = ToJson(aRes.Value).GetProperty("assignmentId").GetInt32();

            // Admin preview on overview returns isPreviewOnly = true; StartExam returns 403 ADMIN_PREVIEW_READONLY
            var adminExamsCtrl = CreateExamsController(db, admin);
            var adminOverview = Assert.IsType<OkObjectResult>(await adminExamsCtrl.GetExamOverview(assignedExam.ExamId));
            Assert.True(ToJson(adminOverview.Value).GetProperty("isPreviewOnly").GetBoolean());
            Assert.False(ToJson(adminOverview.Value).GetProperty("canStart").GetBoolean());

            var adminResCtrl = CreateExamResultsController(db, admin);
            var adminStart = Assert.IsType<ObjectResult>(await adminResCtrl.StartExam(new StartExamRequest { ExamId = assignedExam.ExamId }));
            Assert.Equal(403, adminStart.StatusCode);
            Assert.Equal("ADMIN_PREVIEW_READONLY", ToJson(adminStart.Value).GetProperty("code").GetString());
            Assert.Equal(0, await db.ExamResults.CountAsync(r => r.UserId == admin.UserId));

            // Student starts assigned exam
            var studentResCtrl = CreateExamResultsController(db, student);
            var startRes = Assert.IsType<OkObjectResult>(await studentResCtrl.StartExam(new StartExamRequest { ExamId = assignedExam.ExamId }));
            int resultId = ToJson(startRes.Value).GetProperty("resultId").GetInt32();

            // Admin cancels assignment AND archives exam while student is In_Progress!
            Assert.IsType<OkObjectResult>(await assignCtrl.CancelAssignment(assignmentId));
            Assert.IsType<OkObjectResult>(await adminExamsCtrl.ArchiveExam(assignedExam.ExamId));

            // Student STILL sees assignedExam in GET /api/exams AND ?assignedOnly=true (without publicExam leaking in!)
            var studentExamsCtrl = CreateExamsController(db, student);
            var allExamsRes = Assert.IsType<OkObjectResult>(await studentExamsCtrl.GetAllExams(assignedOnly: false));
            var allIds = ToJson(allExamsRes.Value).EnumerateArray().Select(x => x.GetProperty("examId").GetInt32()).ToList();
            Assert.Contains(publicExam.ExamId, allIds);
            Assert.Contains(assignedExam.ExamId, allIds);

            var assignedOnlyRes = Assert.IsType<OkObjectResult>(await studentExamsCtrl.GetAllExams(assignedOnly: true));
            var assignedOnlyIds = ToJson(assignedOnlyRes.Value).EnumerateArray().Select(x => x.GetProperty("examId").GetInt32()).ToList();
            Assert.Contains(assignedExam.ExamId, assignedOnlyIds);
            Assert.DoesNotContain(publicExam.ExamId, assignedOnlyIds);

            // Student can resume, submit, and view result
            var resumeRes = Assert.IsType<OkObjectResult>(await studentResCtrl.StartExam(new StartExamRequest { ExamId = assignedExam.ExamId }));
            Assert.True(ToJson(resumeRes.Value).GetProperty("resumed").GetBoolean());
            Assert.IsType<OkObjectResult>(await studentResCtrl.SubmitExam(resultId, new SubmitExamRequest()));
            Assert.IsType<OkObjectResult>(await studentResCtrl.GetResult(resultId));
        }

        // 6. Thông báo & Chuyển chế độ (AccessMode + Notification deduplication + Cancelled hidden after Public)
        [Fact]
        public async Task Notifications_RespectsCancellationAfterPublicSwitch_AndDeduplicatesOnPut()
        {
            var now = new DateTime(2026, 12, 13, 15, 0, 0);
            using var _ = AppTimeHelper.OverrideNow(now);

            await using var conn = TestSqliteSchemaHelper.CreateFullConnection();
            await using var db = CreateContext(conn);

            var admin = await SeedUserAsync(db, "admin", "Admin");
            var s1 = await SeedUserAsync(db, "s1");
            var s2 = await SeedUserAsync(db, "s2");
            var exam = await SeedExamWith10QuestionsAsync(db, "Đề Thông Báo", status: "Draft");

            var examsCtrl = CreateExamsController(db, admin);
            var assignCtrl = CreateAssignmentsController(db, admin);
            var notiS1 = CreateNotificationsController(db, s1);

            // Approve as Public -> broadcast notification created
            Assert.IsType<OkObjectResult>(await examsCtrl.ApproveExam(exam.ExamId, new ApproveExamRequest { AccessMode = "Public" }));
            Assert.Equal(1, await db.Notifications.CountAsync(n => n.TargetId == exam.ExamId && n.UserId == null));

            // Create assignment -> switches Public -> Assigned & deletes old broadcast notification, sends 1 personal notification to s1
            var aRes = Assert.IsType<CreatedAtActionResult>(await assignCtrl.CreateAssignment(exam.ExamId, new UpsertExamAssignmentRequest
            {
                Title = "Đợt 1",
                OpenAt = AppTimeHelper.ToVietnamOffset(now),
                DueAt = AppTimeHelper.ToVietnamOffset(now.AddHours(2)),
                UserIds = new List<int> { s1.UserId }
            }));
            int assignmentId = ToJson(aRes.Value).GetProperty("assignmentId").GetInt32();

            Assert.Equal(0, await db.Notifications.CountAsync(n => n.TargetId == exam.ExamId && n.UserId == null));
            Assert.Equal(1, await db.Notifications.CountAsync(n => n.UserId == s1.UserId && n.AssignmentId == assignmentId));

            // PUT changing ONLY Title -> 0 new notifications!
            Assert.IsType<OkObjectResult>(await assignCtrl.UpdateAssignment(assignmentId, new UpsertExamAssignmentRequest
            {
                Title = "Đợt 1 (đổi tên)",
                OpenAt = AppTimeHelper.ToVietnamOffset(now),
                DueAt = AppTimeHelper.ToVietnamOffset(now.AddHours(2)),
                UserIds = new List<int> { s1.UserId }
            }));
            Assert.Equal(1, await db.Notifications.CountAsync(n => n.UserId == s1.UserId && n.AssignmentId == assignmentId));

            // PUT simultaneously granting s2 AND changing schedule -> s1 gets 1 schedule update (+1=2), s2 gets ONLY 1 grant notification!
            Assert.IsType<OkObjectResult>(await assignCtrl.UpdateAssignment(assignmentId, new UpsertExamAssignmentRequest
            {
                Title = "Đợt 1 (gia hạn)",
                OpenAt = AppTimeHelper.ToVietnamOffset(now),
                DueAt = AppTimeHelper.ToVietnamOffset(now.AddHours(4)),
                UserIds = new List<int> { s1.UserId, s2.UserId }
            }));
            Assert.Equal(2, await db.Notifications.CountAsync(n => n.UserId == s1.UserId && n.AssignmentId == assignmentId));
            Assert.Equal(1, await db.Notifications.CountAsync(n => n.UserId == s2.UserId && n.AssignmentId == assignmentId));

            // Cannot switch Assigned -> Public while active assignment exists
            Assert.IsType<ConflictObjectResult>(await assignCtrl.UpdateExamAccessMode(exam.ExamId, new UpdateExamAccessModeRequest { AccessMode = "Public" }));

            // Cancel assignment A, then switch Assigned -> Public: notification with AssignmentId == A MUST remain hidden!
            Assert.IsType<OkObjectResult>(await assignCtrl.CancelAssignment(assignmentId));
            Assert.IsType<OkObjectResult>(await assignCtrl.UpdateExamAccessMode(exam.ExamId, new UpdateExamAccessModeRequest { AccessMode = "Public" }));

            var visibleNotis = Assert.IsType<List<Notification>>(Assert.IsType<OkObjectResult>(await notiS1.GetNotifications()).Value);
            Assert.DoesNotContain(visibleNotis, n => n.AssignmentId == assignmentId);
        }

        // 7. Thống kê 8 trạng thái, AttemptedBefore, Revoked, overdueType & ExamResultAssignmentLinks
        [Fact]
        public async Task AssignmentStatistics_ClassifiesAll8StatesAndOverdueTypesAccurately()
        {
            var t0 = new DateTime(2026, 12, 13, 8, 0, 0);
            await using var conn = TestSqliteSchemaHelper.CreateFullConnection();
            await using var db = CreateContext(conn);

            var admin = await SeedUserAsync(db, "admin", "Admin");
            var sSubmitted = await SeedUserAsync(db, "s_submitted");
            var sInProgOk = await SeedUserAsync(db, "s_inprog_ok");
            var sInProgOverdue = await SeedUserAsync(db, "s_inprog_overdue");
            var sAttemptedBefore = await SeedUserAsync(db, "s_attempted_before");
            var sCompletedBefore = await SeedUserAsync(db, "s_completed_before");
            var sRevoked = await SeedUserAsync(db, "s_revoked");
            var sOverdueNotStarted = await SeedUserAsync(db, "s_overdue_notstarted");
            var exam = await SeedExamWith10QuestionsAsync(db, "Đề Thống Kê", accessMode: "Assigned", timeLimit: 30, approvedBy: admin.UserId);

            var assignCtrl = CreateAssignmentsController(db, admin);
            int asg1Id;
            int asg2Id;

            using (AppTimeHelper.OverrideNow(t0))
            {
                // Đợt 1 cho sAttemptedBefore và sCompletedBefore
                var a1 = Assert.IsType<CreatedAtActionResult>(await assignCtrl.CreateAssignment(exam.ExamId, new UpsertExamAssignmentRequest
                {
                    Title = "Đợt 1",
                    UserIds = new List<int> { sAttemptedBefore.UserId, sCompletedBefore.UserId }
                }));
                asg1Id = ToJson(a1.Value).GetProperty("assignmentId").GetInt32();

                // sAttemptedBefore bắt đầu ở Đợt 1 (vẫn đang In_Progress)
                Assert.IsType<OkObjectResult>(await CreateExamResultsController(db, sAttemptedBefore).StartExam(new StartExamRequest { ExamId = exam.ExamId }));

                // sCompletedBefore hoàn thành ở Đợt 1
                var cStart = Assert.IsType<OkObjectResult>(await CreateExamResultsController(db, sCompletedBefore).StartExam(new StartExamRequest { ExamId = exam.ExamId }));
                int cResId = ToJson(cStart.Value).GetProperty("resultId").GetInt32();
                Assert.IsType<OkObjectResult>(await CreateExamResultsController(db, sCompletedBefore).SubmitExam(cResId, new SubmitExamRequest()));

                // Đợt 2 có hạn 09:00 (t0 + 60m)
                var a2 = Assert.IsType<CreatedAtActionResult>(await assignCtrl.CreateAssignment(exam.ExamId, new UpsertExamAssignmentRequest
                {
                    Title = "Đợt 2",
                    DueAt = AppTimeHelper.ToVietnamOffset(t0.AddMinutes(60)),
                    UserIds = new List<int>
                    {
                        sSubmitted.UserId,
                        sInProgOk.UserId,
                        sInProgOverdue.UserId,
                        sAttemptedBefore.UserId,
                        sCompletedBefore.UserId,
                        sRevoked.UserId,
                        sOverdueNotStarted.UserId
                    }
                }));
                asg2Id = ToJson(a2.Value).GetProperty("assignmentId").GetInt32();

                // sSubmitted nộp bài trong Đợt 2
                var subStart = Assert.IsType<OkObjectResult>(await CreateExamResultsController(db, sSubmitted).StartExam(new StartExamRequest { ExamId = exam.ExamId }));
                int subResId = ToJson(subStart.Value).GetProperty("resultId").GetInt32();
                Assert.IsType<OkObjectResult>(await CreateExamResultsController(db, sSubmitted).SubmitExam(subResId, new SubmitExamRequest()));

                // sInProgOverdue bắt đầu lúc 08:00 (hết giờ làm 30p lúc 08:30)
                Assert.IsType<OkObjectResult>(await CreateExamResultsController(db, sInProgOverdue).StartExam(new StartExamRequest { ExamId = exam.ExamId }));

                // Thu hồi sRevoked trước khi thi
                Assert.IsType<OkObjectResult>(await assignCtrl.UpdateAssignment(asg2Id, new UpsertExamAssignmentRequest
                {
                    Title = "Đợt 2",
                    DueAt = AppTimeHelper.ToVietnamOffset(t0.AddMinutes(60)),
                    UserIds = new List<int>
                    {
                        sSubmitted.UserId,
                        sInProgOk.UserId,
                        sInProgOverdue.UserId,
                        sAttemptedBefore.UserId,
                        sCompletedBefore.UserId,
                        sOverdueNotStarted.UserId
                    }
                }));
            }

            // Lúc 08:40: sInProgOk bắt đầu làm (effectiveDeadline = 09:00)
            using (AppTimeHelper.OverrideNow(t0.AddMinutes(40)))
            {
                Assert.IsType<OkObjectResult>(await CreateExamResultsController(db, sInProgOk).StartExam(new StartExamRequest { ExamId = exam.ExamId }));
            }

            // Lúc 08:45: kiểm tra thống kê (sInProgOk đang InProgress; sInProgOverdue đã quá 08:30 -> Overdue InProgress; sOverdueNotStarted chưa quá 09:00 -> NotStarted)
            using (AppTimeHelper.OverrideNow(t0.AddMinutes(45)))
            {
                var detailRes = Assert.IsType<OkObjectResult>(await assignCtrl.GetAssignmentDetail(asg2Id));
                var stats = ToJson(detailRes.Value).GetProperty("stats");
                Assert.Equal(1, stats.GetProperty("submittedCount").GetInt32());
                Assert.Equal(1, stats.GetProperty("inProgressCount").GetInt32());
                Assert.Equal(1, stats.GetProperty("overdueInProgressCount").GetInt32());
                Assert.Equal(0, stats.GetProperty("overdueNotStartedCount").GetInt32());
                Assert.Equal(1, stats.GetProperty("attemptedBeforeCount").GetInt32());
                Assert.Equal(1, stats.GetProperty("completedBeforeCount").GetInt32());
                Assert.Equal(1, stats.GetProperty("revokedCount").GetInt32());
                Assert.Equal(1, stats.GetProperty("notStartedCount").GetInt32());

                // Đảm bảo không tự thêm link Đợt 2 cho kết quả Đợt 1 của sAttemptedBefore
                var attBeforeResult = await db.ExamResults.SingleAsync(r => r.UserId == sAttemptedBefore.UserId);
                Assert.False(await db.ExamResultAssignmentLinks.AnyAsync(l => l.ResultId == attBeforeResult.ResultId && l.AssignmentId == asg2Id));
            }

            // Lúc 09:00: sOverdueNotStarted chuyển sang Overdue NotStarted
            using (AppTimeHelper.OverrideNow(t0.AddMinutes(60)))
            {
                var detailRes = Assert.IsType<OkObjectResult>(await assignCtrl.GetAssignmentDetail(asg2Id));
                var stats = ToJson(detailRes.Value).GetProperty("stats");
                Assert.Equal(1, stats.GetProperty("overdueNotStartedCount").GetInt32());
            }
        }

        // 8. Thời lượng giây (45s), Nhiều đợt Open & EffectiveDeadline min, Grace Period bỏ payload, Worker idempotent & +07:00
        [Fact]
        public async Task Timing_MultiOpenEffectiveDeadline_GracePeriodIgnoresPayload_AndWorkerIsIdempotent()
        {
            var t0 = new DateTime(2026, 12, 13, 9, 0, 0);
            await using var conn = TestSqliteSchemaHelper.CreateFullConnection();
            await using var db = CreateContext(conn);

            var admin = await SeedUserAsync(db, "admin", "Admin");
            var sUpcoming = await SeedUserAsync(db, "s_upcoming");
            var sMulti = await SeedUserAsync(db, "s_multi");
            var exam = await SeedExamWith10QuestionsAsync(db, "Đề Thời Gian", accessMode: "Assigned", timeLimit: 30, approvedBy: admin.UserId);

            var assignCtrl = CreateAssignmentsController(db, admin);
            int asgAId;
            int asgBId;

            using (AppTimeHelper.OverrideNow(t0))
            {
                // 8a. Upcoming còn đúng 45 giây giữa OpenAt và DueAt + nhiều đợt Upcoming sắp theo OpenAt ASC
                Assert.IsType<CreatedAtActionResult>(await assignCtrl.CreateAssignment(exam.ExamId, new UpsertExamAssignmentRequest
                {
                    Title = "Đợt Sắp Mở 2",
                    OpenAt = AppTimeHelper.ToVietnamOffset(t0.AddMinutes(20)),
                    DueAt = AppTimeHelper.ToVietnamOffset(t0.AddMinutes(40)),
                    UserIds = new List<int> { sUpcoming.UserId }
                }));
                Assert.IsType<CreatedAtActionResult>(await assignCtrl.CreateAssignment(exam.ExamId, new UpsertExamAssignmentRequest
                {
                    Title = "Đợt Sắp Mở 1 (45s)",
                    OpenAt = AppTimeHelper.ToVietnamOffset(t0.AddMinutes(10)),
                    DueAt = AppTimeHelper.ToVietnamOffset(t0.AddMinutes(10).AddSeconds(45)),
                    UserIds = new List<int> { sUpcoming.UserId }
                }));

                var overviewRes = Assert.IsType<OkObjectResult>(await CreateExamsController(db, sUpcoming).GetExamOverview(exam.ExamId));
                var ovJson = ToJson(overviewRes.Value);
                Assert.Equal("Upcoming", ovJson.GetProperty("availabilityStatus").GetString());
                Assert.Equal(45, ovJson.GetProperty("effectiveMaxDurationSeconds").GetInt32());
                Assert.Equal(2, ovJson.GetProperty("upcomingAssignments").GetArrayLength());
                Assert.Equal("Đợt Sắp Mở 1 (45s)", ovJson.GetProperty("upcomingAssignments")[0].GetProperty("title").GetString());
                Assert.EndsWith("+07:00", ovJson.GetProperty("serverTime").GetString());

                // 8b. Nhiều đợt Open cùng lúc: Đợt A (DueAt = 09:15) + Đợt B (DueAt = null)
                var aRes = Assert.IsType<CreatedAtActionResult>(await assignCtrl.CreateAssignment(exam.ExamId, new UpsertExamAssignmentRequest
                {
                    Title = "Đợt A (Hạn 09:15)",
                    OpenAt = AppTimeHelper.ToVietnamOffset(t0),
                    DueAt = AppTimeHelper.ToVietnamOffset(t0.AddMinutes(15)),
                    UserIds = new List<int> { sMulti.UserId }
                }));
                asgAId = ToJson(aRes.Value).GetProperty("assignmentId").GetInt32();

                var bRes = Assert.IsType<CreatedAtActionResult>(await assignCtrl.CreateAssignment(exam.ExamId, new UpsertExamAssignmentRequest
                {
                    Title = "Đợt B (Không giới hạn)",
                    OpenAt = AppTimeHelper.ToVietnamOffset(t0),
                    DueAt = null,
                    UserIds = new List<int> { sMulti.UserId }
                }));
                asgBId = ToJson(bRes.Value).GetProperty("assignmentId").GetInt32();
            }

            int resultId;
            int q1Id;
            int q2Id;
            // StartExam lúc 09:00 -> representative = B (DueAt IS NULL), EffectiveDeadline = 09:15 (min(09:30, 09:15)), links cả A và B
            using (AppTimeHelper.OverrideNow(t0))
            {
                var startRes = Assert.IsType<OkObjectResult>(await CreateExamResultsController(db, sMulti).StartExam(new StartExamRequest { ExamId = exam.ExamId }));
                var sJson = ToJson(startRes.Value);
                resultId = sJson.GetProperty("resultId").GetInt32();
                q1Id = sJson.GetProperty("questions")[0].GetProperty("questionId").GetInt32();
                q2Id = sJson.GetProperty("questions")[1].GetProperty("questionId").GetInt32();

                var persisted = await db.ExamResults.AsNoTracking().SingleAsync(r => r.ResultId == resultId);
                Assert.Equal(asgBId, persisted.AssignmentId);
                Assert.Equal(t0.AddMinutes(15), persisted.EffectiveDeadline);

                var links = await db.ExamResultAssignmentLinks.AsNoTracking().Where(l => l.ResultId == resultId).Select(l => l.AssignmentId).ToListAsync();
                Assert.Contains(asgAId, links);
                Assert.Contains(asgBId, links);

                // Hủy Đợt A trong khi đang thi -> KHÔNG thay đổi EffectiveDeadline, AssignmentId hay ExamResultAssignmentLinks
                Assert.IsType<OkObjectResult>(await assignCtrl.CancelAssignment(asgAId));
                var afterCancel = await db.ExamResults.AsNoTracking().SingleAsync(r => r.ResultId == resultId);
                Assert.Equal(asgBId, afterCancel.AssignmentId);
                Assert.Equal(t0.AddMinutes(15), afterCancel.EffectiveDeadline);
                Assert.Equal(2, await db.ExamResultAssignmentLinks.CountAsync(l => l.ResultId == resultId));

                // Lưu đáp án câu 1 trước hạn (A = đúng)
                Assert.IsType<OkObjectResult>(await CreateExamResultsController(db, sMulti).SaveAnswers(resultId, new SaveAnswersRequest
                {
                    Answers = new List<SaveAnswerItemDto> { new() { QuestionId = q1Id, SelectedOption = "A" } }
                }));
            }

            // 8c. Trong Grace Period (09:15:30): GetExamSession trả isReadOnly=true; SaveAnswers bị chặn 409; SubmitExam BỎ QUA payload câu 2!
            using (AppTimeHelper.OverrideNow(t0.AddMinutes(15).AddSeconds(30)))
            {
                var resCtrl = CreateExamResultsController(db, sMulti);
                var sessionRes = Assert.IsType<OkObjectResult>(await resCtrl.GetExamSession(resultId));
                var sessJson = ToJson(sessionRes.Value);
                Assert.True(sessJson.GetProperty("isReadOnly").GetBoolean());
                Assert.True(sessJson.GetProperty("inGracePeriod").GetBoolean());
                Assert.Equal(0, sessJson.GetProperty("remainingSeconds").GetInt32());

                // SaveAnswers blocked 409 EXAM_TIME_EXPIRED
                var saveBlocked = Assert.IsType<ConflictObjectResult>(await resCtrl.SaveAnswers(resultId, new SaveAnswersRequest
                {
                    Answers = new List<SaveAnswerItemDto> { new() { QuestionId = q2Id, SelectedOption = "A" } }
                }));
                Assert.Equal("EXAM_TIME_EXPIRED", ToJson(saveBlocked.Value).GetProperty("code").GetString());

                // SubmitExam trong grace period gửi kèm câu 2 (A) -> PHẢI bị bỏ qua, chỉ chấm câu 1 đã lưu -> 1/10 (1.0 điểm), Status = Submitted
                var submitGrace = Assert.IsType<OkObjectResult>(await resCtrl.SubmitExam(resultId, new SubmitExamRequest
                {
                    Answers = new List<AnswerItem>
                    {
                        new() { QuestionId = q1Id, SelectedOption = "A" },
                        new() { QuestionId = q2Id, SelectedOption = "A" }
                    }
                }));
                var subJson = ToJson(submitGrace.Value);
                Assert.Equal("Submitted", subJson.GetProperty("status").GetString());
                Assert.Equal(1, subJson.GetProperty("correctAnswers").GetInt32());
                Assert.Equal(1.0, subJson.GetProperty("score").GetDouble());
            }

            // 8d. Worker tự động chốt phiên quá GraceEndTime và chạy lại idempotent
            var sWorker = await SeedUserAsync(db, "s_worker");
            using (AppTimeHelper.OverrideNow(t0))
            {
                Assert.IsType<CreatedAtActionResult>(await assignCtrl.CreateAssignment(exam.ExamId, new UpsertExamAssignmentRequest
                {
                    Title = "Đợt Worker",
                    DueAt = AppTimeHelper.ToVietnamOffset(t0.AddMinutes(5)),
                    UserIds = new List<int> { sWorker.UserId }
                }));
                var wStart = Assert.IsType<OkObjectResult>(await CreateExamResultsController(db, sWorker).StartExam(new StartExamRequest { ExamId = exam.ExamId }));
                int wResId = ToJson(wStart.Value).GetProperty("resultId").GetInt32();
                int wQ1 = ToJson(wStart.Value).GetProperty("questions")[0].GetProperty("questionId").GetInt32();
                Assert.IsType<OkObjectResult>(await CreateExamResultsController(db, sWorker).SaveAnswers(wResId, new SaveAnswersRequest
                {
                    Answers = new List<SaveAnswerItemDto> { new() { QuestionId = wQ1, SelectedOption = "A" } }
                }));
            }

            // Quá 09:05 + 60s grace (09:06:05) -> Worker chốt Expired, chạy lần 2 trả 0 (idempotent)
            using (AppTimeHelper.OverrideNow(t0.AddMinutes(6).AddSeconds(5)))
            {
                var services = new ServiceCollection().BuildServiceProvider();
                var wrongSvc = new WrongQuestionService(db, NullLogger<WrongQuestionService>.Instance, services);
                var finalizer = new ExamSessionFinalizationService(db, wrongSvc, NullLogger<ExamSessionFinalizationService>.Instance);

                int count1 = await finalizer.ProcessExpiredSessionsBatchAsync(100);
                Assert.Equal(1, count1);

                var workerResult = await db.ExamResults.AsNoTracking().SingleAsync(r => r.UserId == sWorker.UserId);
                Assert.Equal("Expired", workerResult.Status);
                Assert.Equal(1, workerResult.CorrectAnswers);
                Assert.Equal(1.0, workerResult.Score);

                int count2 = await finalizer.ProcessExpiredSessionsBatchAsync(100);
                Assert.Equal(0, count2);

                // Verify ExamResultAssignmentLinks.ResultId FK NO ACTION prevents hard-deleting linked ExamResult
                await Assert.ThrowsAsync<SqliteException>(() =>
                    db.ExamResults.Where(r => r.ResultId == resultId).ExecuteDeleteAsync());
            }
        }

        [Fact]
        public async Task OverdueOverview_ExtendWithNullDueAt_DoesNotReviveRevokedUser_AndLazyFinalizeInSession()
        {
            var t0 = new DateTime(2026, 12, 13, 11, 0, 0);
            await using var conn = TestSqliteSchemaHelper.CreateFullConnection();
            await using var db = CreateContext(conn);

            var admin = await SeedUserAsync(db, "admin", "Admin");
            var sActive = await SeedUserAsync(db, "s_active");
            var sRevoked = await SeedUserAsync(db, "s_revoked");
            var exam = await SeedExamWith10QuestionsAsync(db, "Đề Gia Hạn", accessMode: "Assigned", timeLimit: 15, approvedBy: admin.UserId);

            var assignCtrl = CreateAssignmentsController(db, admin);
            int assignmentId;

            using (AppTimeHelper.OverrideNow(t0))
            {
                var aRes = Assert.IsType<CreatedAtActionResult>(await assignCtrl.CreateAssignment(exam.ExamId, new UpsertExamAssignmentRequest
                {
                    Title = "Đợt Hạn Ngắn",
                    DueAt = AppTimeHelper.ToVietnamOffset(t0.AddMinutes(10)),
                    UserIds = new List<int> { sActive.UserId, sRevoked.UserId }
                }));
                assignmentId = ToJson(aRes.Value).GetProperty("assignmentId").GetInt32();

                // Revoke sRevoked before due date by removing from targets
                Assert.IsType<OkObjectResult>(await assignCtrl.UpdateAssignment(assignmentId, new UpsertExamAssignmentRequest
                {
                    Title = "Đợt Hạn Ngắn",
                    DueAt = AppTimeHelper.ToVietnamOffset(t0.AddMinutes(10)),
                    UserIds = new List<int> { sActive.UserId }
                }));
            }

            // Past DueAt (11:15): sActive can view Overdue overview with canStart=false
            using (AppTimeHelper.OverrideNow(t0.AddMinutes(15)))
            {
                var ovRes = Assert.IsType<OkObjectResult>(await CreateExamsController(db, sActive).GetExamOverview(exam.ExamId, assignmentId));
                var ovJson = ToJson(ovRes.Value);
                Assert.Equal("Overdue", ovJson.GetProperty("availabilityStatus").GetString());
                Assert.False(ovJson.GetProperty("canStart").GetBoolean());
                Assert.Equal(assignmentId, ovJson.GetProperty("focusedAssignment").GetProperty("assignmentId").GetInt32());

                // Extend overdue assignment with DueAt = null -> re-opens for sActive, does NOT revive sRevoked!
                Assert.IsType<OkObjectResult>(await assignCtrl.UpdateAssignment(assignmentId, new UpsertExamAssignmentRequest
                {
                    Title = "Đợt Mở Lại",
                    DueAt = null,
                    UserIds = new List<int> { sActive.UserId }
                }));

                var recRevoked = await db.ExamAssignmentRecipients.AsNoTracking().SingleAsync(r => r.AssignmentId == assignmentId && r.UserId == sRevoked.UserId);
                Assert.False(recRevoked.IsActive);

                var ovAfter = Assert.IsType<OkObjectResult>(await CreateExamsController(db, sActive).GetExamOverview(exam.ExamId));
                Assert.Equal("Open", ToJson(ovAfter.Value).GetProperty("availabilityStatus").GetString());
                Assert.True(ToJson(ovAfter.Value).GetProperty("canStart").GetBoolean());
            }

            // Start at 11:15 (TimeLimit 15 -> EffectiveDeadline 11:30, GraceEndTime 11:31)
            int resId;
            using (AppTimeHelper.OverrideNow(t0.AddMinutes(15)))
            {
                var st = Assert.IsType<OkObjectResult>(await CreateExamResultsController(db, sActive).StartExam(new StartExamRequest { ExamId = exam.ExamId }));
                resId = ToJson(st.Value).GetProperty("resultId").GetInt32();
            }

            // At 11:32 (past GraceEndTime): GetExamSession lazy-finalizes to Expired and returns 409 EXAM_EXPIRED
            using (AppTimeHelper.OverrideNow(t0.AddMinutes(32)))
            {
                var sessRes = Assert.IsType<ConflictObjectResult>(await CreateExamResultsController(db, sActive).GetExamSession(resId));
                Assert.Equal("EXAM_EXPIRED", ToJson(sessRes.Value).GetProperty("code").GetString());
                var persisted = await db.ExamResults.AsNoTracking().SingleAsync(r => r.ResultId == resId);
                Assert.Equal("Expired", persisted.Status);
            }
        }

        [Fact]
        [Trait("Category", "Unit")]
        public async Task Notifications_SkipsCompletedBeforeStudents_WhileKeepingRecipientHistoryAndStats()
        {
            var now = new DateTime(2026, 12, 20, 10, 0, 0);
            using var _ = AppTimeHelper.OverrideNow(now);

            await using var conn = TestSqliteSchemaHelper.CreateFullConnection();
            await using var db = CreateContext(conn);

            var admin = await SeedUserAsync(db, "admin_noti_skip", "Admin");
            var sSubmitted = await SeedUserAsync(db, "s_submitted");
            var sExpired = await SeedUserAsync(db, "s_expired");
            var sInProgress = await SeedUserAsync(db, "s_inprogress");
            var sFresh = await SeedUserAsync(db, "s_fresh");

            var exam = await SeedExamWith10QuestionsAsync(db, "Đề Giao Lại Không Spam", accessMode: "Public", approvedBy: admin.UserId);

            // Seed prior results before the new assignment
            db.ExamResults.AddRange(
                new ExamResult
                {
                    ExamId = exam.ExamId,
                    UserId = sSubmitted.UserId,
                    StartTime = now.AddHours(-3),
                    SubmitTime = now.AddHours(-2),
                    Score = 8.0,
                    Status = "Submitted",
                    SnapshotVersion = 1,
                    ScoringVersion = "SCALE10_V1"
                },
                new ExamResult
                {
                    ExamId = exam.ExamId,
                    UserId = sExpired.UserId,
                    StartTime = now.AddHours(-3),
                    SubmitTime = now.AddHours(-2),
                    Score = 5.0,
                    Status = "Expired",
                    SnapshotVersion = 1,
                    ScoringVersion = "SCALE10_V1"
                },
                new ExamResult
                {
                    ExamId = exam.ExamId,
                    UserId = sInProgress.UserId,
                    StartTime = now.AddMinutes(-5),
                    Status = "In_Progress",
                    SnapshotVersion = 1,
                    ScoringVersion = "SCALE10_V1",
                    EffectiveDeadline = now.AddMinutes(25)
                });
            await db.SaveChangesAsync();

            var assignCtrl = CreateAssignmentsController(db, admin);
            var createRes = Assert.IsType<CreatedAtActionResult>(await assignCtrl.CreateAssignment(exam.ExamId, new UpsertExamAssignmentRequest
            {
                Title = "Đợt giao lại",
                OpenAt = AppTimeHelper.ToVietnamOffset(now),
                DueAt = AppTimeHelper.ToVietnamOffset(now.AddHours(2)),
                UserIds = new List<int> { sSubmitted.UserId, sExpired.UserId, sInProgress.UserId, sFresh.UserId }
            }));
            int assignmentId = ToJson(createRes.Value).GetProperty("assignmentId").GetInt32();

            // All 4 keep active recipients & Granted history
            Assert.Equal(4, await db.ExamAssignmentRecipients.CountAsync(r => r.AssignmentId == assignmentId && r.IsActive));
            Assert.Equal(4, await db.ExamAssignmentRecipientHistory.CountAsync(h => h.Action == "Granted"));

            // Admin detail stats accurately classify all 4
            var detailRes = Assert.IsType<OkObjectResult>(await assignCtrl.GetAssignmentDetail(assignmentId));
            var stats = ToJson(detailRes.Value).GetProperty("stats");
            Assert.Equal(2, stats.GetProperty("completedBeforeCount").GetInt32());
            Assert.Equal(1, stats.GetProperty("attemptedBeforeCount").GetInt32());
            Assert.Equal(1, stats.GetProperty("notStartedCount").GetInt32());

            // Finalized students receive 0 notifications; InProgress and Fresh receive 1 each
            Assert.Equal(0, await db.Notifications.CountAsync(n => n.AssignmentId == assignmentId && n.UserId == sSubmitted.UserId));
            Assert.Equal(0, await db.Notifications.CountAsync(n => n.AssignmentId == assignmentId && n.UserId == sExpired.UserId));
            Assert.Equal(1, await db.Notifications.CountAsync(n => n.AssignmentId == assignmentId && n.UserId == sInProgress.UserId));
            Assert.Equal(1, await db.Notifications.CountAsync(n => n.AssignmentId == assignmentId && n.UserId == sFresh.UserId));

            // Schedule update also skips finalized students while notifying InProgress and Fresh
            Assert.IsType<OkObjectResult>(await assignCtrl.UpdateAssignment(assignmentId, new UpsertExamAssignmentRequest
            {
                Title = "Đợt giao lại (gia hạn)",
                OpenAt = AppTimeHelper.ToVietnamOffset(now),
                DueAt = AppTimeHelper.ToVietnamOffset(now.AddHours(5)),
                UserIds = new List<int> { sSubmitted.UserId, sExpired.UserId, sInProgress.UserId, sFresh.UserId }
            }));

            Assert.Equal(0, await db.Notifications.CountAsync(n => n.AssignmentId == assignmentId && n.UserId == sSubmitted.UserId));
            Assert.Equal(0, await db.Notifications.CountAsync(n => n.AssignmentId == assignmentId && n.UserId == sExpired.UserId));
            Assert.Equal(2, await db.Notifications.CountAsync(n => n.AssignmentId == assignmentId && n.UserId == sInProgress.UserId));
            Assert.Equal(2, await db.Notifications.CountAsync(n => n.AssignmentId == assignmentId && n.UserId == sFresh.UserId));
        }
    }
}
