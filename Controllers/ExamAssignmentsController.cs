using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using QuizApi.Models;
using QuizApi.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;

namespace QuizApi.Controllers
{
    public sealed class UpsertExamAssignmentRequest
    {
        public string? Title { get; set; }
        public DateTimeOffset? OpenAt { get; set; }
        public DateTimeOffset? DueAt { get; set; }
        public List<int>? GroupIds { get; set; }
        public List<int>? UserIds { get; set; }
    }

    public sealed class UpdateExamAccessModeRequest
    {
        public string AccessMode { get; set; } = string.Empty;
    }

    [ApiController]
    [Authorize(Roles = "Admin")]
    public class ExamAssignmentsController : ControllerBase
    {
        private readonly QuizDbContext _context;
        private readonly ExamAssignmentSyncService _syncService;

        public ExamAssignmentsController(QuizDbContext context, ExamAssignmentSyncService? syncService = null)
        {
            _context = context;
            _syncService = syncService ?? new ExamAssignmentSyncService(context);
        }

        private async Task<int?> ResolveCurrentAdminUserIdAsync()
        {
            var idClaim = User?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (int.TryParse(idClaim, out int userId) && userId > 0)
            {
                bool exists = await _context.Users.AsNoTracking().AnyAsync(u => u.UserId == userId);
                if (exists) return userId;
            }

            var username = User?.Identity?.Name;
            if (!string.IsNullOrWhiteSpace(username))
            {
                var user = await _context.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Username == username);
                if (user != null) return user.UserId;
            }

            return null;
        }

        private static string ComputeAssignmentAvailabilityStatus(ExamAssignment a, DateTime now)
        {
            if (!a.IsActive) return "Cancelled";
            if (a.DueAt.HasValue && now >= a.DueAt.Value) return "Overdue";
            if (a.OpenAt.HasValue && now < a.OpenAt.Value) return "Upcoming";
            return "Open";
        }

        private sealed record RecipientClassification(
            string Status,
            string? OverdueType,
            ExamResult? LinkedOrExistingResult);

        private static RecipientClassification ClassifyRecipient(
            ExamAssignment assignment,
            Exam exam,
            ExamAssignmentRecipient recipient,
            HashSet<int> linkedResultIds,
            Dictionary<int, ExamResult> examResultsByUserId,
            DateTime now)
        {
            examResultsByUserId.TryGetValue(recipient.UserId, out var result);
            bool isLinked = result != null && (linkedResultIds.Contains(result.ResultId) || result.AssignmentId == assignment.AssignmentId);

            // 1. Có liên kết kết quả với đợt A
            if (isLinked && result != null)
            {
                if (string.Equals(result.Status, "Submitted", StringComparison.Ordinal))
                {
                    return new RecipientClassification("Submitted", null, result);
                }

                if (string.Equals(result.Status, "Expired", StringComparison.Ordinal))
                {
                    return new RecipientClassification("Expired", null, result);
                }

                // In_Progress
                bool hasEnd = ExamTimingHelper.TryGetEffectiveEndTime(result, exam, out var effectiveEndTime);
                if (hasEnd && now <= effectiveEndTime)
                {
                    return new RecipientClassification("InProgress", null, result);
                }

                return new RecipientClassification("Overdue", "InProgress", result);
            }

            // 2. Không có liên kết với đợt A, nhưng học viên đã có ExamResult của ExamId
            if (result != null)
            {
                if (string.Equals(result.Status, "Submitted", StringComparison.Ordinal)
                    || string.Equals(result.Status, "Expired", StringComparison.Ordinal))
                {
                    return new RecipientClassification("CompletedBeforeAssignment", null, result);
                }

                return new RecipientClassification("AttemptedBefore", null, result);
            }

            // 3. Chưa từng có ExamResult của ExamId
            if (!recipient.IsActive)
            {
                return new RecipientClassification("Revoked", null, null);
            }

            if (assignment.DueAt.HasValue && now >= assignment.DueAt.Value)
            {
                return new RecipientClassification("Overdue", "NotStarted", null);
            }

            return new RecipientClassification("NotStarted", null, null);
        }

        private sealed class AssignmentStatsDto
        {
            public int TotalRecipients { get; set; }
            public int ActiveRecipientCount { get; set; }
            public int SubmittedCount { get; set; }
            public int ExpiredCount { get; set; }
            public int InProgressCount { get; set; }
            public int OverdueCount { get; set; }
            public int OverdueNotStartedCount { get; set; }
            public int OverdueInProgressCount { get; set; }
            public int CompletedBeforeCount { get; set; }
            public int AttemptedBeforeCount { get; set; }
            public int RevokedCount { get; set; }
            public int NotStartedCount { get; set; }
        }

        private static AssignmentStatsDto BuildStats(
            ExamAssignment assignment,
            Exam exam,
            IReadOnlyList<ExamAssignmentRecipient> recipients,
            HashSet<int> linkedResultIds,
            Dictionary<int, ExamResult> examResultsByUserId,
            DateTime now)
        {
            var stats = new AssignmentStatsDto
            {
                TotalRecipients = recipients.Count,
                ActiveRecipientCount = recipients.Count(r => r.IsActive)
            };

            foreach (var rec in recipients)
            {
                var cls = ClassifyRecipient(assignment, exam, rec, linkedResultIds, examResultsByUserId, now);
                switch (cls.Status)
                {
                    case "Submitted":
                        stats.SubmittedCount++;
                        break;
                    case "Expired":
                        stats.ExpiredCount++;
                        break;
                    case "InProgress":
                        stats.InProgressCount++;
                        break;
                    case "Overdue":
                        stats.OverdueCount++;
                        if (cls.OverdueType == "InProgress") stats.OverdueInProgressCount++;
                        else stats.OverdueNotStartedCount++;
                        break;
                    case "CompletedBeforeAssignment":
                        stats.CompletedBeforeCount++;
                        break;
                    case "AttemptedBefore":
                        stats.AttemptedBeforeCount++;
                        break;
                    case "Revoked":
                        stats.RevokedCount++;
                        break;
                    case "NotStarted":
                        stats.NotStartedCount++;
                        break;
                }
            }

            return stats;
        }

        [HttpGet("api/exams/{examId}/assignments")]
        public async Task<IActionResult> GetExamAssignments(int examId)
        {
            var exam = await _context.Exams
                .AsNoTracking()
                .FirstOrDefaultAsync(e => e.ExamId == examId);

            if (exam == null)
            {
                return NotFound(new { message = "Không tìm thấy đề thi." });
            }

            var now = AppTimeHelper.NowVietnam();

            var assignments = await _context.ExamAssignments
                .AsNoTracking()
                .Where(a => a.ExamId == examId)
                .OrderByDescending(a => a.IsActive)
                .ThenByDescending(a => a.CreatedAt)
                .ThenByDescending(a => a.AssignmentId)
                .ToListAsync();

            var assignmentIds = assignments.Select(a => a.AssignmentId).ToList();

            // Nạp theo lô toàn bộ dữ liệu liên quan để tránh N+1
            var allTargets = assignmentIds.Count > 0
                ? await _context.ExamAssignmentTargets
                    .AsNoTracking()
                    .Where(t => assignmentIds.Contains(t.AssignmentId))
                    .ToListAsync()
                : new List<ExamAssignmentTarget>();

            var allRecipients = assignmentIds.Count > 0
                ? await _context.ExamAssignmentRecipients
                    .AsNoTracking()
                    .Where(r => assignmentIds.Contains(r.AssignmentId))
                    .ToListAsync()
                : new List<ExamAssignmentRecipient>();

            var allLinks = assignmentIds.Count > 0
                ? await _context.ExamResultAssignmentLinks
                    .AsNoTracking()
                    .Where(l => assignmentIds.Contains(l.AssignmentId))
                    .ToListAsync()
                : new List<ExamResultAssignmentLink>();

            var examResults = await _context.ExamResults
                .AsNoTracking()
                .Where(r => r.ExamId == examId)
                .ToListAsync();

            var resultsByUserId = examResults
                .GroupBy(r => r.UserId)
                .ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.ResultId).First());

            var groupIds = allTargets.Where(t => t.GroupId.HasValue).Select(t => t.GroupId!.Value).Distinct().ToList();
            var groupNames = groupIds.Count > 0
                ? await _context.StudentGroups
                    .AsNoTracking()
                    .Where(g => groupIds.Contains(g.GroupId))
                    .ToDictionaryAsync(g => g.GroupId, g => new { g.Name, g.IsActive })
                : new Dictionary<int, object>().ToDictionary(k => k.Key, _ => new { Name = string.Empty, IsActive = false });

            var directUserIds = allTargets.Where(t => t.UserId.HasValue).Select(t => t.UserId!.Value).Distinct().ToList();
            var userNames = directUserIds.Count > 0
                ? await _context.Users
                    .AsNoTracking()
                    .Where(u => directUserIds.Contains(u.UserId))
                    .ToDictionaryAsync(u => u.UserId, u => new { u.Username, u.FullName, IsActive = u.IsActive == true })
                : new Dictionary<int, object>().ToDictionary(k => k.Key, _ => new { Username = (string?)null, FullName = (string?)null, IsActive = false });

            var targetsByAssignment = allTargets.GroupBy(t => t.AssignmentId).ToDictionary(g => g.Key, g => g.ToList());
            var recipientsByAssignment = allRecipients.GroupBy(r => r.AssignmentId).ToDictionary(g => g.Key, g => g.ToList());
            var linksByAssignment = allLinks
                .GroupBy(l => l.AssignmentId)
                .ToDictionary(g => g.Key, g => g.Select(x => x.ResultId).ToHashSet());

            var items = assignments.Select(a =>
            {
                targetsByAssignment.TryGetValue(a.AssignmentId, out var aTargets);
                aTargets ??= new List<ExamAssignmentTarget>();

                recipientsByAssignment.TryGetValue(a.AssignmentId, out var aRecipients);
                aRecipients ??= new List<ExamAssignmentRecipient>();

                linksByAssignment.TryGetValue(a.AssignmentId, out var aLinks);
                aLinks ??= new HashSet<int>();

                var stats = BuildStats(a, exam, aRecipients, aLinks, resultsByUserId, now);

                return new
                {
                    a.AssignmentId,
                    a.ExamId,
                    a.Title,
                    OpenAt = AppTimeHelper.ToVietnamOffset(a.OpenAt),
                    DueAt = AppTimeHelper.ToVietnamOffset(a.DueAt),
                    a.IsActive,
                    AvailabilityStatus = ComputeAssignmentAvailabilityStatus(a, now),
                    a.CreatedBy,
                    CreatedAt = AppTimeHelper.ToVietnamOffset(a.CreatedAt),
                    UpdatedAt = AppTimeHelper.ToVietnamOffset(a.UpdatedAt),
                    a.CancelledBy,
                    CancelledAt = AppTimeHelper.ToVietnamOffset(a.CancelledAt),
                    GroupCount = aTargets.Count(t => t.TargetType == "Group"),
                    DirectUserCount = aTargets.Count(t => t.TargetType == "User"),
                    Groups = aTargets
                        .Where(t => t.TargetType == "Group" && t.GroupId.HasValue)
                        .Select(t => new
                        {
                            GroupId = t.GroupId!.Value,
                            Name = groupNames.TryGetValue(t.GroupId!.Value, out var g) ? g.Name : $"Nhóm #{t.GroupId!.Value}",
                            IsActive = groupNames.TryGetValue(t.GroupId!.Value, out var g2) && g2.IsActive
                        }).ToList(),
                    Users = aTargets
                        .Where(t => t.TargetType == "User" && t.UserId.HasValue)
                        .Select(t => new
                        {
                            UserId = t.UserId!.Value,
                            Username = userNames.TryGetValue(t.UserId!.Value, out var u) ? u.Username : null,
                            FullName = userNames.TryGetValue(t.UserId!.Value, out var u2) ? u2.FullName : null,
                            IsActive = userNames.TryGetValue(t.UserId!.Value, out var u3) && u3.IsActive
                        }).ToList(),
                    Stats = stats
                };
            }).ToList();

            return Ok(new
            {
                ExamId = exam.ExamId,
                ExamTitle = exam.Title,
                exam.Status,
                exam.AccessMode,
                exam.TimeLimit,
                ServerTime = AppTimeHelper.ToVietnamOffset(now),
                Assignments = items
            });
        }

        [HttpGet("api/assignments/{assignmentId}")]
        public async Task<IActionResult> GetAssignmentDetail(int assignmentId)
        {
            var assignment = await _context.ExamAssignments
                .AsNoTracking()
                .FirstOrDefaultAsync(a => a.AssignmentId == assignmentId);

            if (assignment == null)
            {
                return NotFound(new { message = "Không tìm thấy đợt giao đề." });
            }

            var exam = await _context.Exams
                .AsNoTracking()
                .FirstOrDefaultAsync(e => e.ExamId == assignment.ExamId);

            if (exam == null)
            {
                return NotFound(new { message = "Không tìm thấy đề thi của đợt giao." });
            }

            var now = AppTimeHelper.NowVietnam();

            var targets = await _context.ExamAssignmentTargets
                .AsNoTracking()
                .Where(t => t.AssignmentId == assignmentId)
                .ToListAsync();

            var recipients = await _context.ExamAssignmentRecipients
                .AsNoTracking()
                .Where(r => r.AssignmentId == assignmentId)
                .OrderByDescending(r => r.IsActive)
                .ThenBy(r => r.RecipientId)
                .ToListAsync();

            var recipientIds = recipients.Select(r => r.RecipientId).ToList();

            var historyEntries = recipientIds.Count > 0
                ? await _context.ExamAssignmentRecipientHistory
                    .AsNoTracking()
                    .Where(h => recipientIds.Contains(h.RecipientId))
                    .OrderByDescending(h => h.ChangedAt)
                    .ThenByDescending(h => h.HistoryId)
                    .ToListAsync()
                : new List<ExamAssignmentRecipientHistory>();

            var linkedResultIds = (await _context.ExamResultAssignmentLinks
                .AsNoTracking()
                .Where(l => l.AssignmentId == assignmentId)
                .Select(l => l.ResultId)
                .ToListAsync())
                .ToHashSet();

            var examResults = await _context.ExamResults
                .AsNoTracking()
                .Where(r => r.ExamId == assignment.ExamId)
                .ToListAsync();

            var resultsByUserId = examResults
                .GroupBy(r => r.UserId)
                .ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.ResultId).First());

            var userIdsNeeded = recipients.Select(r => r.UserId)
                .Concat(targets.Where(t => t.UserId.HasValue).Select(t => t.UserId!.Value))
                .Concat(historyEntries.Where(h => h.ChangedBy.HasValue).Select(h => h.ChangedBy!.Value))
                .Distinct()
                .ToList();

            var usersMap = userIdsNeeded.Count > 0
                ? await _context.Users
                    .AsNoTracking()
                    .Where(u => userIdsNeeded.Contains(u.UserId))
                    .ToDictionaryAsync(u => u.UserId)
                : new Dictionary<int, User>();

            var groupIdsNeeded = targets
                .Where(t => t.GroupId.HasValue)
                .Select(t => t.GroupId!.Value)
                .Distinct()
                .ToList();

            var groupsMap = groupIdsNeeded.Count > 0
                ? await _context.StudentGroups
                    .AsNoTracking()
                    .Where(g => groupIdsNeeded.Contains(g.GroupId))
                    .ToDictionaryAsync(g => g.GroupId)
                : new Dictionary<int, StudentGroup>();

            var stats = BuildStats(assignment, exam, recipients, linkedResultIds, resultsByUserId, now);
            var recipientById = recipients.ToDictionary(r => r.RecipientId);

            var recipientDtos = recipients.Select(rec =>
            {
                usersMap.TryGetValue(rec.UserId, out var u);
                var cls = ClassifyRecipient(assignment, exam, rec, linkedResultIds, resultsByUserId, now);
                return new
                {
                    rec.RecipientId,
                    rec.UserId,
                    Username = u?.Username,
                    FullName = u?.FullName,
                    Email = u?.Email,
                    IsAccountActive = u?.IsActive == true,
                    rec.SourceType,
                    rec.IsActive,
                    GrantedAt = AppTimeHelper.ToVietnamOffset(rec.GrantedAt),
                    RevokedAt = AppTimeHelper.ToVietnamOffset(rec.RevokedAt),
                    rec.RevokedReason,
                    Status = cls.Status,
                    OverdueType = cls.OverdueType,
                    ResultId = cls.LinkedOrExistingResult?.ResultId,
                    Score = cls.LinkedOrExistingResult?.Score,
                    Percentage = cls.LinkedOrExistingResult?.Percentage,
                    SubmitTime = AppTimeHelper.ToVietnamOffset(cls.LinkedOrExistingResult?.SubmitTime)
                };
            }).ToList();

            var historyDtos = historyEntries.Select(h =>
            {
                recipientById.TryGetValue(h.RecipientId, out var rec);
                User? student = null;
                if (rec != null) usersMap.TryGetValue(rec.UserId, out student);
                User? actor = null;
                if (h.ChangedBy.HasValue) usersMap.TryGetValue(h.ChangedBy.Value, out actor);

                return new
                {
                    h.HistoryId,
                    h.RecipientId,
                    UserId = rec?.UserId,
                    Username = student?.Username,
                    FullName = student?.FullName,
                    h.Action,
                    h.PreviousSourceType,
                    h.NewSourceType,
                    h.Reason,
                    h.ChangedBy,
                    ChangedByName = actor != null
                        ? (!string.IsNullOrWhiteSpace(actor.FullName) ? actor.FullName : actor.Username)
                        : null,
                    ChangedAt = AppTimeHelper.ToVietnamOffset(h.ChangedAt)
                };
            }).ToList();

            return Ok(new
            {
                assignment.AssignmentId,
                assignment.ExamId,
                ExamTitle = exam.Title,
                assignment.Title,
                OpenAt = AppTimeHelper.ToVietnamOffset(assignment.OpenAt),
                DueAt = AppTimeHelper.ToVietnamOffset(assignment.DueAt),
                assignment.IsActive,
                AvailabilityStatus = ComputeAssignmentAvailabilityStatus(assignment, now),
                assignment.CreatedBy,
                CreatedAt = AppTimeHelper.ToVietnamOffset(assignment.CreatedAt),
                UpdatedAt = AppTimeHelper.ToVietnamOffset(assignment.UpdatedAt),
                assignment.CancelledBy,
                CancelledAt = AppTimeHelper.ToVietnamOffset(assignment.CancelledAt),
                ServerTime = AppTimeHelper.ToVietnamOffset(now),
                Stats = stats,
                Targets = new
                {
                    Groups = targets
                        .Where(t => t.TargetType == "Group" && t.GroupId.HasValue)
                        .Select(t =>
                        {
                            groupsMap.TryGetValue(t.GroupId!.Value, out var g);
                            return new
                            {
                                GroupId = t.GroupId!.Value,
                                Name = g?.Name ?? $"Nhóm #{t.GroupId!.Value}",
                                IsActive = g?.IsActive ?? false
                            };
                        }).ToList(),
                    Users = targets
                        .Where(t => t.TargetType == "User" && t.UserId.HasValue)
                        .Select(t =>
                        {
                            usersMap.TryGetValue(t.UserId!.Value, out var u);
                            return new
                            {
                                UserId = t.UserId!.Value,
                                Username = u?.Username,
                                FullName = u?.FullName,
                                Email = u?.Email,
                                IsActive = u?.IsActive == true
                            };
                        }).ToList()
                },
                Recipients = recipientDtos,
                History = historyDtos
            });
        }

        [HttpPost("api/exams/{examId}/assignments")]
        public async Task<IActionResult> CreateAssignment(int examId, [FromBody] UpsertExamAssignmentRequest? request)
        {
            if (request == null)
            {
                return BadRequest(new { message = "Dữ liệu giao đề không hợp lệ." });
            }

            var adminId = await ResolveCurrentAdminUserIdAsync();
            if (!adminId.HasValue)
            {
                return Unauthorized(new { message = "Không xác định được tài khoản quản trị." });
            }

            var title = string.IsNullOrWhiteSpace(request.Title) ? null : request.Title.Trim();
            if (title != null && title.Length > 200)
            {
                return BadRequest(new { message = "Tiêu đề đợt giao không được vượt quá 200 ký tự." });
            }

            var groupIds = (request.GroupIds ?? new List<int>()).Where(id => id > 0).Distinct().OrderBy(id => id).ToList();
            var userIds = (request.UserIds ?? new List<int>()).Where(id => id > 0).Distinct().OrderBy(id => id).ToList();

            if (groupIds.Count == 0 && userIds.Count == 0)
            {
                return BadRequest(new { message = "Vui lòng chọn ít nhất một nhóm học viên hoặc một học viên." });
            }

            DateTime? openAt = AppTimeHelper.ToVietnamLocal(request.OpenAt);
            DateTime? dueAt = AppTimeHelper.ToVietnamLocal(request.DueAt);

            if (openAt.HasValue && dueAt.HasValue && dueAt.Value <= openAt.Value)
            {
                return BadRequest(new { message = "Hạn nộp (DueAt) phải sau thời gian mở đề (OpenAt)." });
            }

            for (int attempt = 1; attempt <= ExamAssignmentSyncService.MaxConcurrencyAttempts; attempt++)
            {
                var now = AppTimeHelper.NowVietnam();

                // Quy tắc 4.4.B: tạo mới bắt buộc DueAt == null || now < DueAt
                if (dueAt.HasValue && now >= dueAt.Value)
                {
                    return BadRequest(new { message = "Hạn nộp (DueAt) phải lớn hơn thời điểm hiện tại." });
                }

                await using var transaction = await _context.Database.BeginTransactionAsync();
                try
                {
                    // Thứ tự khóa chuẩn 4.4.A: StudentGroups (tăng dần) -> Exams -> ExamAssignments
                    var lockedGroups = await _syncService.LockStudentGroupsAsync(groupIds);
                    var groupMap = lockedGroups.ToDictionary(g => g.GroupId);

                    foreach (var gid in groupIds)
                    {
                        if (!groupMap.TryGetValue(gid, out var g))
                        {
                            await transaction.RollbackAsync();
                            return BadRequest(new { message = $"Không tìm thấy nhóm học viên GroupId={gid}." });
                        }

                        if (!g.IsActive)
                        {
                            await transaction.RollbackAsync();
                            return Conflict(new
                            {
                                message = $"Nhóm học viên \"{g.Name}\" đã bị xóa và không thể chọn để giao đề.",
                                code = "GROUP_INACTIVE"
                            });
                        }
                    }

                    if (userIds.Count > 0)
                    {
                        var targetUsers = await _context.Users
                            .AsNoTracking()
                            .Where(u => userIds.Contains(u.UserId))
                            .Select(u => new { u.UserId, u.Role, u.IsActive })
                            .ToListAsync();

                        var userMap = targetUsers.ToDictionary(u => u.UserId);
                        foreach (var uid in userIds)
                        {
                            if (!userMap.TryGetValue(uid, out var u))
                            {
                                await transaction.RollbackAsync();
                                return BadRequest(new { message = $"Không tìm thấy tài khoản UserId={uid}." });
                            }

                            if (!string.Equals(u.Role, "User", StringComparison.OrdinalIgnoreCase) || u.IsActive != true)
                            {
                                await transaction.RollbackAsync();
                                return BadRequest(new { message = $"Tài khoản UserId={uid} không phải học viên đang hoạt động." });
                            }
                        }
                    }

                    var lockedExams = await _syncService.LockExamsAsync(new[] { examId });
                    var exam = lockedExams.FirstOrDefault();
                    if (exam == null)
                    {
                        await transaction.RollbackAsync();
                        return NotFound(new { message = "Không tìm thấy đề thi." });
                    }

                    // Nếu đề đang là Public -> chuyển sang Assigned và xóa broadcast notifications cũ (UserId == null)
                    if (!string.Equals(exam.AccessMode, "Assigned", StringComparison.Ordinal))
                    {
                        exam.AccessMode = "Assigned";
                        var broadcastNotifications = await _context.Notifications
                            .Where(n => n.UserId == null && n.Type.ToLower() == "exam" && n.TargetId == examId)
                            .ToListAsync();

                        if (broadcastNotifications.Count > 0)
                        {
                            _context.Notifications.RemoveRange(broadcastNotifications);
                        }
                    }

                    var assignment = new ExamAssignment
                    {
                        ExamId = examId,
                        Title = title,
                        OpenAt = openAt,
                        DueAt = dueAt,
                        IsActive = true,
                        CreatedBy = adminId.Value,
                        CreatedAt = now,
                        UpdatedAt = null,
                        CancelledBy = null,
                        CancelledAt = null
                    };

                    _context.ExamAssignments.Add(assignment);
                    await _context.SaveChangesAsync();

                    foreach (var gid in groupIds)
                    {
                        _context.ExamAssignmentTargets.Add(new ExamAssignmentTarget
                        {
                            AssignmentId = assignment.AssignmentId,
                            TargetType = "Group",
                            GroupId = gid,
                            UserId = null
                        });
                    }

                    foreach (var uid in userIds)
                    {
                        _context.ExamAssignmentTargets.Add(new ExamAssignmentTarget
                        {
                            AssignmentId = assignment.AssignmentId,
                            TargetType = "User",
                            GroupId = null,
                            UserId = uid
                        });
                    }

                    await _context.SaveChangesAsync();

                    await _syncService.SyncAssignmentRecipientsInTransactionAsync(
                        assignment,
                        exam,
                        now,
                        changedBy: adminId.Value,
                        grantReason: "AssignmentCreated",
                        revokeReason: "TargetRemoved",
                        scheduleChanged: false);

                    await transaction.CommitAsync();

                    return CreatedAtAction(nameof(GetAssignmentDetail), new { assignmentId = assignment.AssignmentId }, new
                    {
                        message = "Giao đề thi thành công.",
                        assignmentId = assignment.AssignmentId,
                        examId = assignment.ExamId,
                        accessMode = exam.AccessMode,
                        title = assignment.Title,
                        openAt = AppTimeHelper.ToVietnamOffset(assignment.OpenAt),
                        dueAt = AppTimeHelper.ToVietnamOffset(assignment.DueAt),
                        isActive = assignment.IsActive,
                        createdAt = AppTimeHelper.ToVietnamOffset(assignment.CreatedAt)
                    });
                }
                catch (Exception ex) when (attempt < ExamAssignmentSyncService.MaxConcurrencyAttempts && ExamAssignmentSyncService.IsRetryableConcurrencyException(ex))
                {
                    await transaction.RollbackAsync();
                    _context.ChangeTracker.Clear();
                    await Task.Delay(Random.Shared.Next(20, 51));
                }
                catch
                {
                    await transaction.RollbackAsync();
                    throw;
                }
            }

            return StatusCode(500, new { message = "Không thể tạo đợt giao đề do xung đột đồng thời. Vui lòng thử lại." });
        }

        [HttpPut("api/assignments/{assignmentId}")]
        public async Task<IActionResult> UpdateAssignment(int assignmentId, [FromBody] UpsertExamAssignmentRequest? request)
        {
            if (request == null)
            {
                return BadRequest(new { message = "Dữ liệu cập nhật đợt giao không hợp lệ." });
            }

            var adminId = await ResolveCurrentAdminUserIdAsync();
            if (!adminId.HasValue)
            {
                return Unauthorized(new { message = "Không xác định được tài khoản quản trị." });
            }

            var title = string.IsNullOrWhiteSpace(request.Title) ? null : request.Title.Trim();
            if (title != null && title.Length > 200)
            {
                return BadRequest(new { message = "Tiêu đề đợt giao không được vượt quá 200 ký tự." });
            }

            var newGroupIds = (request.GroupIds ?? new List<int>()).Where(id => id > 0).Distinct().OrderBy(id => id).ToList();
            var newUserIds = (request.UserIds ?? new List<int>()).Where(id => id > 0).Distinct().OrderBy(id => id).ToList();

            if (newGroupIds.Count == 0 && newUserIds.Count == 0)
            {
                return BadRequest(new { message = "Vui lòng chọn ít nhất một nhóm học viên hoặc một học viên." });
            }

            DateTime? newOpenAt = AppTimeHelper.ToVietnamLocal(request.OpenAt);
            DateTime? newDueAt = AppTimeHelper.ToVietnamLocal(request.DueAt);

            if (newOpenAt.HasValue && newDueAt.HasValue && newDueAt.Value <= newOpenAt.Value)
            {
                return BadRequest(new { message = "Hạn nộp (DueAt) phải sau thời gian mở đề (OpenAt)." });
            }

            for (int attempt = 1; attempt <= ExamAssignmentSyncService.MaxConcurrencyAttempts; attempt++)
            {
                var now = AppTimeHelper.NowVietnam();

                // Đọc trước examId và oldGroupIds để xây dựng tập khóa hợp nhất StudentGroups (oldGroupIds ∪ newGroupIds)
                var preInfo = await _context.ExamAssignments
                    .AsNoTracking()
                    .Where(a => a.AssignmentId == assignmentId)
                    .Select(a => new { a.AssignmentId, a.ExamId, a.IsActive })
                    .FirstOrDefaultAsync();

                if (preInfo == null)
                {
                    return NotFound(new { message = "Không tìm thấy đợt giao đề." });
                }

                if (!preInfo.IsActive)
                {
                    return Conflict(new { message = "Đợt giao đã bị hủy, không thể chỉnh sửa." });
                }

                var preOldGroupIds = await _context.ExamAssignmentTargets
                    .AsNoTracking()
                    .Where(t => t.AssignmentId == assignmentId && t.TargetType == "Group" && t.GroupId.HasValue)
                    .Select(t => t.GroupId!.Value)
                    .Distinct()
                    .ToListAsync();

                var allGroupIdsToLock = preOldGroupIds
                    .Concat(newGroupIds)
                    .Distinct()
                    .OrderBy(id => id)
                    .ToList();

                await using var transaction = await _context.Database.BeginTransactionAsync();
                try
                {
                    // Thứ tự khóa chuẩn 4.4.A: StudentGroups (allGroupIds tăng dần) -> Exams -> ExamAssignments
                    var lockedGroups = await _syncService.LockStudentGroupsAsync(allGroupIdsToLock);
                    var lockedGroupMap = lockedGroups.ToDictionary(g => g.GroupId);

                    var lockedExams = await _syncService.LockExamsAsync(new[] { preInfo.ExamId });
                    var exam = lockedExams.FirstOrDefault();

                    var lockedAssignments = await _syncService.LockExamAssignmentsAsync(new[] { assignmentId });
                    var assignment = lockedAssignments.FirstOrDefault();

                    if (assignment == null || exam == null)
                    {
                        await transaction.RollbackAsync();
                        return NotFound(new { message = "Không tìm thấy đợt giao đề." });
                    }

                    if (!assignment.IsActive)
                    {
                        await transaction.RollbackAsync();
                        return Conflict(new { message = "Đợt giao đã bị hủy, không thể chỉnh sửa." });
                    }

                    // Đọc lại targets sau khi giữ khóa để đảm bảo không bỏ sót groupId mới phát sinh trước khi khóa
                    var currentTargets = await _context.ExamAssignmentTargets
                        .Where(t => t.AssignmentId == assignmentId)
                        .ToListAsync();

                    var currentGroupIds = currentTargets
                        .Where(t => t.TargetType == "Group" && t.GroupId.HasValue)
                        .Select(t => t.GroupId!.Value)
                        .ToHashSet();

                    var lockedGroupIdSet = allGroupIdsToLock.ToHashSet();
                    if (!currentGroupIds.IsSubsetOf(lockedGroupIdSet))
                    {
                        // Có giao dịch đồng thời thêm group mới trước khi lấy khóa -> rollback & retry với tập hợp đầy đủ
                        await transaction.RollbackAsync();
                        _context.ChangeTracker.Clear();
                        if (attempt < ExamAssignmentSyncService.MaxConcurrencyAttempts)
                        {
                            continue;
                        }
                        return Conflict(new { message = "Đợt giao vừa bị thay đổi đồng thời. Vui lòng thử lại." });
                    }

                    // Kiểm tra toàn bộ nhóm đích mới phải còn hoạt động sau khi đã giữ khóa
                    foreach (var gid in newGroupIds)
                    {
                        if (!lockedGroupMap.TryGetValue(gid, out var g))
                        {
                            await transaction.RollbackAsync();
                            return BadRequest(new { message = $"Không tìm thấy nhóm học viên GroupId={gid}." });
                        }

                        if (!g.IsActive)
                        {
                            await transaction.RollbackAsync();
                            return Conflict(new
                            {
                                message = $"Nhóm học viên \"{g.Name}\" đã bị xóa và không thể chọn để giao đề.",
                                code = "GROUP_INACTIVE"
                            });
                        }
                    }

                    // Kiểm tra toàn bộ user đích mới phải là Role == "User" && IsActive == true
                    if (newUserIds.Count > 0)
                    {
                        var targetUsers = await _context.Users
                            .AsNoTracking()
                            .Where(u => newUserIds.Contains(u.UserId))
                            .Select(u => new { u.UserId, u.Role, u.IsActive })
                            .ToListAsync();

                        var userMap = targetUsers.ToDictionary(u => u.UserId);
                        foreach (var uid in newUserIds)
                        {
                            if (!userMap.TryGetValue(uid, out var u))
                            {
                                await transaction.RollbackAsync();
                                return BadRequest(new { message = $"Không tìm thấy tài khoản UserId={uid}." });
                            }

                            if (!string.Equals(u.Role, "User", StringComparison.OrdinalIgnoreCase) || u.IsActive != true)
                            {
                                await transaction.RollbackAsync();
                                return BadRequest(new { message = $"Tài khoản UserId={uid} không phải học viên đang hoạt động." });
                            }
                        }
                    }

                    // Kiểm tra quy tắc đổi DueAt:
                    // Nếu thay đổi DueAt sang giá trị khác null mới -> phải > now (cho phép gia hạn đợt quá hạn bằng DueAt > now hoặc DueAt = null;
                    // hoặc giữ nguyên DueAt cũ của đợt đã quá hạn khi chỉ đổi Title/targets)
                    bool dueAtChanged = assignment.DueAt != newDueAt;
                    if (dueAtChanged && newDueAt.HasValue && now >= newDueAt.Value)
                    {
                        await transaction.RollbackAsync();
                        return BadRequest(new { message = "Hạn nộp mới (DueAt) phải lớn hơn thời điểm hiện tại." });
                    }

                    bool scheduleChanged = assignment.OpenAt != newOpenAt || dueAtChanged;

                    assignment.Title = title;
                    assignment.OpenAt = newOpenAt;
                    assignment.DueAt = newDueAt;
                    assignment.UpdatedAt = now;

                    // Thay thế toàn bộ Targets
                    if (currentTargets.Count > 0)
                    {
                        _context.ExamAssignmentTargets.RemoveRange(currentTargets);
                        await _context.SaveChangesAsync();
                    }

                    foreach (var gid in newGroupIds)
                    {
                        _context.ExamAssignmentTargets.Add(new ExamAssignmentTarget
                        {
                            AssignmentId = assignmentId,
                            TargetType = "Group",
                            GroupId = gid,
                            UserId = null
                        });
                    }

                    foreach (var uid in newUserIds)
                    {
                        _context.ExamAssignmentTargets.Add(new ExamAssignmentTarget
                        {
                            AssignmentId = assignmentId,
                            TargetType = "User",
                            GroupId = null,
                            UserId = uid
                        });
                    }

                    await _context.SaveChangesAsync();

                    await _syncService.SyncAssignmentRecipientsInTransactionAsync(
                        assignment,
                        exam,
                        now,
                        changedBy: adminId.Value,
                        grantReason: "AssignmentUpdated",
                        revokeReason: "TargetRemoved",
                        scheduleChanged: scheduleChanged);

                    await transaction.CommitAsync();

                    return Ok(new
                    {
                        message = "Cập nhật đợt giao đề thành công.",
                        assignmentId = assignment.AssignmentId,
                        examId = assignment.ExamId,
                        title = assignment.Title,
                        openAt = AppTimeHelper.ToVietnamOffset(assignment.OpenAt),
                        dueAt = AppTimeHelper.ToVietnamOffset(assignment.DueAt),
                        isActive = assignment.IsActive,
                        updatedAt = AppTimeHelper.ToVietnamOffset(assignment.UpdatedAt)
                    });
                }
                catch (Exception ex) when (attempt < ExamAssignmentSyncService.MaxConcurrencyAttempts && ExamAssignmentSyncService.IsRetryableConcurrencyException(ex))
                {
                    await transaction.RollbackAsync();
                    _context.ChangeTracker.Clear();
                    await Task.Delay(Random.Shared.Next(20, 51));
                }
                catch
                {
                    await transaction.RollbackAsync();
                    throw;
                }
            }

            return StatusCode(500, new { message = "Không thể cập nhật đợt giao do xung đột đồng thời. Vui lòng thử lại." });
        }

        [HttpPost("api/assignments/{assignmentId}/cancel")]
        public async Task<IActionResult> CancelAssignment(int assignmentId)
        {
            var adminId = await ResolveCurrentAdminUserIdAsync();
            if (!adminId.HasValue)
            {
                return Unauthorized(new { message = "Không xác định được tài khoản quản trị." });
            }

            for (int attempt = 1; attempt <= ExamAssignmentSyncService.MaxConcurrencyAttempts; attempt++)
            {
                var now = AppTimeHelper.NowVietnam();

                var preInfo = await _context.ExamAssignments
                    .AsNoTracking()
                    .Where(a => a.AssignmentId == assignmentId)
                    .Select(a => new { a.AssignmentId, a.ExamId })
                    .FirstOrDefaultAsync();

                if (preInfo == null)
                {
                    return NotFound(new { message = "Không tìm thấy đợt giao đề." });
                }

                await using var transaction = await _context.Database.BeginTransactionAsync();
                try
                {
                    // Thứ tự khóa chuẩn: Exams -> ExamAssignments
                    var lockedExams = await _syncService.LockExamsAsync(new[] { preInfo.ExamId });
                    var exam = lockedExams.FirstOrDefault();

                    var lockedAssignments = await _syncService.LockExamAssignmentsAsync(new[] { assignmentId });
                    var assignment = lockedAssignments.FirstOrDefault();

                    if (assignment == null || exam == null)
                    {
                        await transaction.RollbackAsync();
                        return NotFound(new { message = "Không tìm thấy đợt giao đề." });
                    }

                    if (!assignment.IsActive)
                    {
                        await transaction.RollbackAsync();
                        return BadRequest(new { message = "Đợt giao này đã bị hủy trước đó." });
                    }

                    assignment.IsActive = false;
                    assignment.CancelledAt = now;
                    assignment.CancelledBy = adminId.Value;
                    assignment.UpdatedAt = now;

                    await _context.SaveChangesAsync();

                    // Thu hồi toàn bộ recipient đang active; giữ nguyên AccessMode, EffectiveDeadline, ExamResults.AssignmentId và ExamResultAssignmentLinks
                    await _syncService.SyncAssignmentRecipientsInTransactionAsync(
                        assignment,
                        exam,
                        now,
                        changedBy: adminId.Value,
                        grantReason: "AssignmentCancelled",
                        revokeReason: "AssignmentCancelled",
                        scheduleChanged: false);

                    await transaction.CommitAsync();

                    return Ok(new
                    {
                        message = "Đã hủy đợt giao đề thành công.",
                        assignmentId = assignment.AssignmentId,
                        examId = assignment.ExamId,
                        isActive = assignment.IsActive,
                        cancelledAt = AppTimeHelper.ToVietnamOffset(assignment.CancelledAt),
                        accessMode = exam.AccessMode
                    });
                }
                catch (Exception ex) when (attempt < ExamAssignmentSyncService.MaxConcurrencyAttempts && ExamAssignmentSyncService.IsRetryableConcurrencyException(ex))
                {
                    await transaction.RollbackAsync();
                    _context.ChangeTracker.Clear();
                    await Task.Delay(Random.Shared.Next(20, 51));
                }
                catch
                {
                    await transaction.RollbackAsync();
                    throw;
                }
            }

            return StatusCode(500, new { message = "Không thể hủy đợt giao do xung đột đồng thời. Vui lòng thử lại." });
        }

        [HttpPut("api/exams/{examId}/access-mode")]
        public async Task<IActionResult> UpdateExamAccessMode(int examId, [FromBody] UpdateExamAccessModeRequest? request)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.AccessMode))
            {
                return BadRequest(new { message = "Vui lòng chọn chế độ truy cập hợp lệ (Public hoặc Assigned)." });
            }

            string? targetMode = request.AccessMode.Trim() switch
            {
                var m when string.Equals(m, "Public", StringComparison.OrdinalIgnoreCase) => "Public",
                var m when string.Equals(m, "Assigned", StringComparison.OrdinalIgnoreCase) => "Assigned",
                _ => null
            };

            if (targetMode == null)
            {
                return BadRequest(new { message = "Chế độ truy cập không hợp lệ. Chỉ chấp nhận: Public, Assigned." });
            }

            await using var transaction = await _context.Database.BeginTransactionAsync();
            try
            {
                // Khóa Exams (UPDLOCK, HOLDLOCK) trong transaction
                var lockedExams = await _syncService.LockExamsAsync(new[] { examId });
                var exam = lockedExams.FirstOrDefault();
                if (exam == null)
                {
                    await transaction.RollbackAsync();
                    return NotFound(new { message = "Không tìm thấy đề thi." });
                }

                if (string.Equals(exam.AccessMode, targetMode, StringComparison.Ordinal))
                {
                    await transaction.CommitAsync();
                    return Ok(new
                    {
                        message = "Chế độ truy cập đề thi không thay đổi.",
                        examId = exam.ExamId,
                        accessMode = exam.AccessMode
                    });
                }

                if (targetMode == "Public")
                {
                    bool hasActiveAssignments = await _context.ExamAssignments
                        .AsNoTracking()
                        .AnyAsync(a => a.ExamId == examId && a.IsActive);

                    if (hasActiveAssignments)
                    {
                        await transaction.RollbackAsync();
                        return Conflict(new
                        {
                            message = "Không thể chuyển sang Công khai khi đề thi vẫn còn đợt giao đang hoạt động. Vui lòng hủy tất cả đợt giao trước.",
                            code = "EXAM_HAS_ACTIVE_ASSIGNMENTS"
                        });
                    }

                    exam.AccessMode = "Public";
                }
                else
                {
                    // Public -> Assigned: xóa broadcast notifications cũ (UserId == null)
                    exam.AccessMode = "Assigned";

                    var broadcastNotifications = await _context.Notifications
                        .Where(n => n.UserId == null && n.Type.ToLower() == "exam" && n.TargetId == examId)
                        .ToListAsync();

                    if (broadcastNotifications.Count > 0)
                    {
                        _context.Notifications.RemoveRange(broadcastNotifications);
                    }
                }

                await _context.SaveChangesAsync();
                await transaction.CommitAsync();

                return Ok(new
                {
                    message = targetMode == "Assigned"
                        ? "Đã chuyển đề thi sang chế độ Chỉ định."
                        : "Đã chuyển đề thi sang chế độ Công khai.",
                    examId = exam.ExamId,
                    accessMode = exam.AccessMode
                });
            }
            catch
            {
                await transaction.RollbackAsync();
                throw;
            }
        }
    }
}
