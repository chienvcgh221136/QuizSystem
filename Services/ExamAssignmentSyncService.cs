using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using QuizApi.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace QuizApi.Services
{
    public class ExamAssignmentSyncService
    {
        public const int MaxConcurrencyAttempts = 3;

        private readonly QuizDbContext _context;

        public ExamAssignmentSyncService(QuizDbContext context)
        {
            _context = context;
        }

        public static string NormalizeGroupName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return string.Empty;
            }

            return Regex.Replace(name.Trim(), @"\s+", " ").ToLowerInvariant();
        }

        public static string CleanDisplayName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return string.Empty;
            }

            return Regex.Replace(name.Trim(), @"\s+", " ");
        }

        public static bool IsDeadlockException(Exception ex)
        {
            Exception? current = ex;
            while (current != null)
            {
                if (current is SqlException sqlEx && sqlEx.Number == 1205)
                {
                    return true;
                }

                current = current.InnerException;
            }

            return false;
        }

        public static bool IsRecipientUniqueConstraintViolation(Exception ex)
        {
            Exception? current = ex;
            while (current != null)
            {
                if (current is SqlException sqlEx
                    && (sqlEx.Number == 2601 || sqlEx.Number == 2627)
                    && sqlEx.Message.Contains("UQ_ExamAssignmentRecipients_Assignment_User", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                if (current.Message.Contains("UQ_ExamAssignmentRecipients_Assignment_User", StringComparison.OrdinalIgnoreCase)
                    || (current.Message.Contains("UNIQUE constraint failed", StringComparison.OrdinalIgnoreCase)
                        && current.Message.Contains("ExamAssignmentRecipients", StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }

                current = current.InnerException;
            }

            return false;
        }

        public static bool IsGroupNameUniqueViolation(Exception ex)
        {
            Exception? current = ex;
            while (current != null)
            {
                if (current is SqlException sqlEx
                    && (sqlEx.Number == 2601 || sqlEx.Number == 2627)
                    && sqlEx.Message.Contains("UQ_StudentGroups_NormalizedName_Active", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                if (current.Message.Contains("UQ_StudentGroups_NormalizedName_Active", StringComparison.OrdinalIgnoreCase)
                    || (current.Message.Contains("UNIQUE constraint failed", StringComparison.OrdinalIgnoreCase)
                        && current.Message.Contains("StudentGroups.NormalizedName", StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }

                current = current.InnerException;
            }

            return false;
        }

        public static bool IsRetryableConcurrencyException(Exception ex)
        {
            return IsDeadlockException(ex) || IsRecipientUniqueConstraintViolation(ex);
        }

        /// <summary>
        /// Cấp độ khóa 1: Khóa các bản ghi StudentGroups theo GroupId tăng dần bằng UPDLOCK, HOLDLOCK.
        /// </summary>
        public async Task<List<StudentGroup>> LockStudentGroupsAsync(
            IEnumerable<int> groupIds,
            CancellationToken cancellationToken = default)
        {
            var orderedIds = groupIds.Where(id => id > 0).Distinct().OrderBy(id => id).ToList();
            if (orderedIds.Count == 0)
            {
                return new List<StudentGroup>();
            }

            var result = new List<StudentGroup>(orderedIds.Count);
            if (_context.Database.IsSqlServer())
            {
                foreach (var groupId in orderedIds)
                {
                    var group = await _context.StudentGroups
                        .FromSqlInterpolated($@"
                            SELECT *
                            FROM dbo.StudentGroups WITH (UPDLOCK, HOLDLOCK)
                            WHERE GroupId = {groupId}")
                        .FirstOrDefaultAsync(cancellationToken);

                    if (group != null)
                    {
                        result.Add(group);
                    }
                }
            }
            else
            {
                result = await _context.StudentGroups
                    .Where(g => orderedIds.Contains(g.GroupId))
                    .OrderBy(g => g.GroupId)
                    .ToListAsync(cancellationToken);
            }

            return result;
        }

        /// <summary>
        /// Cấp độ khóa 2: Khóa các bản ghi Exams theo ExamId tăng dần bằng UPDLOCK, HOLDLOCK.
        /// </summary>
        public async Task<List<Exam>> LockExamsAsync(
            IEnumerable<int> examIds,
            CancellationToken cancellationToken = default)
        {
            var orderedIds = examIds.Where(id => id > 0).Distinct().OrderBy(id => id).ToList();
            if (orderedIds.Count == 0)
            {
                return new List<Exam>();
            }

            var result = new List<Exam>(orderedIds.Count);
            if (_context.Database.IsSqlServer())
            {
                foreach (var examId in orderedIds)
                {
                    var exam = await _context.Exams
                        .FromSqlInterpolated($@"
                            SELECT *
                            FROM dbo.Exams WITH (UPDLOCK, HOLDLOCK)
                            WHERE ExamId = {examId}")
                        .FirstOrDefaultAsync(cancellationToken);

                    if (exam != null)
                    {
                        result.Add(exam);
                    }
                }
            }
            else
            {
                result = await _context.Exams
                    .Where(e => orderedIds.Contains(e.ExamId))
                    .OrderBy(e => e.ExamId)
                    .ToListAsync(cancellationToken);
            }

            return result;
        }

        /// <summary>
        /// Cấp độ khóa 3: Khóa các bản ghi ExamAssignments theo AssignmentId tăng dần bằng UPDLOCK, HOLDLOCK.
        /// </summary>
        public async Task<List<ExamAssignment>> LockExamAssignmentsAsync(
            IEnumerable<int> assignmentIds,
            CancellationToken cancellationToken = default)
        {
            var orderedIds = assignmentIds.Where(id => id > 0).Distinct().OrderBy(id => id).ToList();
            if (orderedIds.Count == 0)
            {
                return new List<ExamAssignment>();
            }

            var result = new List<ExamAssignment>(orderedIds.Count);
            if (_context.Database.IsSqlServer())
            {
                foreach (var assignmentId in orderedIds)
                {
                    var assignment = await _context.ExamAssignments
                        .FromSqlInterpolated($@"
                            SELECT *
                            FROM dbo.ExamAssignments WITH (UPDLOCK, HOLDLOCK)
                            WHERE AssignmentId = {assignmentId}")
                        .FirstOrDefaultAsync(cancellationToken);

                    if (assignment != null)
                    {
                        result.Add(assignment);
                    }
                }
            }
            else
            {
                result = await _context.ExamAssignments
                    .Where(a => orderedIds.Contains(a.AssignmentId))
                    .OrderBy(a => a.AssignmentId)
                    .ToListAsync(cancellationToken);
            }

            return result;
        }

        /// <summary>
        /// Đồng bộ danh sách ExamAssignmentRecipients, ghi ExamAssignmentRecipientHistory
        /// và tạo Notification cá nhân trong cùng database transaction.
        /// Caller chịu trách nhiệm đã khóa theo thứ tự StudentGroups -> Exams -> ExamAssignments trước khi gọi.
        /// </summary>
        public async Task SyncAssignmentRecipientsInTransactionAsync(
            ExamAssignment assignment,
            Exam exam,
            DateTime now,
            int? changedBy,
            string grantReason,
            string revokeReason,
            bool scheduleChanged = false,
            CancellationToken cancellationToken = default)
        {
            var targets = await _context.ExamAssignmentTargets
                .AsNoTracking()
                .Where(t => t.AssignmentId == assignment.AssignmentId)
                .ToListAsync(cancellationToken);

            var existingRecipients = await _context.ExamAssignmentRecipients
                .Where(r => r.AssignmentId == assignment.AssignmentId)
                .ToListAsync(cancellationToken);

            var recipientByUserId = existingRecipients.ToDictionary(r => r.UserId);

            // Đợt giao đã bị hủy -> thu hồi toàn bộ recipient đang active, không gửi thông báo cấp đề mới
            if (!assignment.IsActive)
            {
                foreach (var recipient in existingRecipients.Where(r => r.IsActive))
                {
                    var prevSource = recipient.SourceType;
                    recipient.IsActive = false;
                    recipient.RevokedAt = now;
                    recipient.RevokedReason = revokeReason;

                    _context.ExamAssignmentRecipientHistory.Add(new ExamAssignmentRecipientHistory
                    {
                        RecipientId = recipient.RecipientId,
                        Action = "Revoked",
                        PreviousSourceType = prevSource,
                        NewSourceType = null,
                        Reason = revokeReason,
                        ChangedBy = changedBy,
                        ChangedAt = now
                    });
                }

                await _context.SaveChangesAsync(cancellationToken);
                return;
            }

            // Tính tập nguồn mong muốn từ Targets hiện tại (chỉ nhóm active & user Role='User' && IsActive=true)
            var directUserIds = targets
                .Where(t => string.Equals(t.TargetType, "User", StringComparison.OrdinalIgnoreCase) && t.UserId.HasValue)
                .Select(t => t.UserId!.Value)
                .ToHashSet();

            var targetGroupIds = targets
                .Where(t => string.Equals(t.TargetType, "Group", StringComparison.OrdinalIgnoreCase) && t.GroupId.HasValue)
                .Select(t => t.GroupId!.Value)
                .Distinct()
                .ToList();

            var groupMemberUserIds = new HashSet<int>();
            if (targetGroupIds.Count > 0)
            {
                var activeGroupIds = await _context.StudentGroups
                    .AsNoTracking()
                    .Where(g => targetGroupIds.Contains(g.GroupId) && g.IsActive)
                    .Select(g => g.GroupId)
                    .ToListAsync(cancellationToken);

                if (activeGroupIds.Count > 0)
                {
                    var memberIds = await _context.StudentGroupMembers
                        .AsNoTracking()
                        .Where(m => activeGroupIds.Contains(m.GroupId) && m.IsActive)
                        .Select(m => m.UserId)
                        .Distinct()
                        .ToListAsync(cancellationToken);

                    foreach (var uid in memberIds)
                    {
                        groupMemberUserIds.Add(uid);
                    }
                }
            }

            var allCandidateIds = new HashSet<int>(directUserIds);
            allCandidateIds.UnionWith(groupMemberUserIds);

            var eligibleUserIds = new HashSet<int>();
            if (allCandidateIds.Count > 0)
            {
                var activeStudents = await _context.Users
                    .AsNoTracking()
                    .Where(u => allCandidateIds.Contains(u.UserId)
                                && u.Role == "User"
                                && u.IsActive == true)
                    .Select(u => u.UserId)
                    .ToListAsync(cancellationToken);

                eligibleUserIds = activeStudents.ToHashSet();
            }

            var desiredSources = new Dictionary<int, string>(eligibleUserIds.Count);
            foreach (var uid in eligibleUserIds)
            {
                bool inDirect = directUserIds.Contains(uid);
                bool inGroup = groupMemberUserIds.Contains(uid);
                desiredSources[uid] = (inDirect && inGroup)
                    ? "Both"
                    : inDirect
                        ? "Direct"
                        : "Group";
            }

            // Quy tắc 4.4.B: chỉ cấp mới / khôi phục khi đợt chưa quá hạn (DueAt == null || now < DueAt)
            bool canGrantNewOrRestore = assignment.DueAt == null || now < assignment.DueAt.Value;

            var newlyCreatedRecipients = new List<(ExamAssignmentRecipient Recipient, string SourceType)>();
            var grantedOrRestoredUserIds = new HashSet<int>();

            // 1. Xử lý các recipient hiện có
            foreach (var recipient in existingRecipients)
            {
                bool isDesired = desiredSources.TryGetValue(recipient.UserId, out var desiredSource);

                if (recipient.IsActive)
                {
                    if (!isDesired)
                    {
                        // Thu hồi quyền nhận đề
                        var prevSource = recipient.SourceType;
                        recipient.IsActive = false;
                        recipient.RevokedAt = now;
                        recipient.RevokedReason = revokeReason;

                        _context.ExamAssignmentRecipientHistory.Add(new ExamAssignmentRecipientHistory
                        {
                            RecipientId = recipient.RecipientId,
                            Action = "Revoked",
                            PreviousSourceType = prevSource,
                            NewSourceType = null,
                            Reason = revokeReason,
                            ChangedBy = changedBy,
                            ChangedAt = now
                        });
                    }
                    else if (!string.Equals(recipient.SourceType, desiredSource, StringComparison.Ordinal))
                    {
                        // Đổi nguồn khi vẫn đang active -> ghi SourceChanged, KHÔNG gửi thông báo cấp mới
                        var prevSource = recipient.SourceType;
                        recipient.SourceType = desiredSource!;

                        _context.ExamAssignmentRecipientHistory.Add(new ExamAssignmentRecipientHistory
                        {
                            RecipientId = recipient.RecipientId,
                            Action = "SourceChanged",
                            PreviousSourceType = prevSource,
                            NewSourceType = desiredSource,
                            Reason = grantReason,
                            ChangedBy = changedBy,
                            ChangedAt = now
                        });
                    }
                }
                else
                {
                    // Recipient đang bị thu hồi -> chỉ khôi phục khi nằm trong desiredSources VÀ đợt chưa quá hạn
                    if (isDesired && canGrantNewOrRestore)
                    {
                        var prevSource = recipient.SourceType;
                        recipient.IsActive = true;
                        recipient.SourceType = desiredSource!;
                        recipient.GrantedAt = now;
                        recipient.RevokedAt = null;
                        recipient.RevokedReason = null;

                        _context.ExamAssignmentRecipientHistory.Add(new ExamAssignmentRecipientHistory
                        {
                            RecipientId = recipient.RecipientId,
                            Action = "Granted",
                            PreviousSourceType = prevSource,
                            NewSourceType = desiredSource,
                            Reason = grantReason,
                            ChangedBy = changedBy,
                            ChangedAt = now
                        });

                        grantedOrRestoredUserIds.Add(recipient.UserId);
                    }
                }
            }

            // 2. Cấp mới các user chưa từng có bản ghi recipient (chỉ khi đợt chưa quá hạn)
            if (canGrantNewOrRestore)
            {
                foreach (var (uid, sourceType) in desiredSources.OrderBy(kv => kv.Key))
                {
                    if (recipientByUserId.ContainsKey(uid))
                    {
                        continue;
                    }

                    var newRecipient = new ExamAssignmentRecipient
                    {
                        AssignmentId = assignment.AssignmentId,
                        UserId = uid,
                        SourceType = sourceType,
                        IsActive = true,
                        GrantedAt = now,
                        RevokedAt = null,
                        RevokedReason = null
                    };

                    _context.ExamAssignmentRecipients.Add(newRecipient);
                    newlyCreatedRecipients.Add((newRecipient, sourceType));
                    grantedOrRestoredUserIds.Add(uid);
                }
            }

            await _context.SaveChangesAsync(cancellationToken);

            // Ghi lịch sử Granted cho các recipient vừa tạo sau khi có RecipientId
            if (newlyCreatedRecipients.Count > 0)
            {
                foreach (var (recipient, sourceType) in newlyCreatedRecipients)
                {
                    _context.ExamAssignmentRecipientHistory.Add(new ExamAssignmentRecipientHistory
                    {
                        RecipientId = recipient.RecipientId,
                        Action = "Granted",
                        PreviousSourceType = null,
                        NewSourceType = sourceType,
                        Reason = grantReason,
                        ChangedBy = changedBy,
                        ChangedAt = now
                    });
                }
            }

            // 3. Tạo thông báo cá nhân trong cùng transaction (Section 4.4.C)
            // Loại trừ học viên đã hoàn thành (Submitted/Expired) khỏi thông báo thi lại nhưng vẫn giữ nguyên recipient & lịch sử
            var scheduleSummary = BuildScheduleSummary(assignment.OpenAt, assignment.DueAt);
            var assignmentTitlePart = string.IsNullOrWhiteSpace(assignment.Title)
                ? string.Empty
                : $" ({assignment.Title})";

            HashSet<int> finalizedUserIds = new();
            if (grantedOrRestoredUserIds.Count > 0 || scheduleChanged)
            {
                finalizedUserIds = (await _context.ExamResults
                    .AsNoTracking()
                    .Where(r => r.ExamId == assignment.ExamId
                        && (r.Status == "Submitted" || r.Status == "Expired"))
                    .Select(r => r.UserId)
                    .Distinct()
                    .ToListAsync(cancellationToken))
                    .ToHashSet();
            }

            foreach (var uid in grantedOrRestoredUserIds.OrderBy(x => x))
            {
                if (finalizedUserIds.Contains(uid))
                {
                    continue;
                }

                _context.Notifications.Add(new Notification
                {
                    UserId = uid,
                    Title = "Bạn được giao đề thi mới",
                    Message = $"Đề thi \"{exam.Title}\"{assignmentTitlePart} đã được giao cho bạn. {scheduleSummary}",
                    Type = "Exam",
                    TargetId = exam.ExamId,
                    AssignmentId = assignment.AssignmentId,
                    IsRead = false,
                    CreatedAt = now
                });
            }

            if (scheduleChanged)
            {
                // Chỉ gửi cho các recipient đang active mà CHƯA nhận thông báo cấp mới/khôi phục và CHƯA hoàn thành đề
                var scheduleNotifyUserIds = existingRecipients
                    .Where(r => r.IsActive
                        && !grantedOrRestoredUserIds.Contains(r.UserId)
                        && !finalizedUserIds.Contains(r.UserId))
                    .Select(r => r.UserId)
                    .Distinct()
                    .OrderBy(x => x)
                    .ToList();

                foreach (var uid in scheduleNotifyUserIds)
                {
                    _context.Notifications.Add(new Notification
                    {
                        UserId = uid,
                        Title = "Cập nhật lịch thi",
                        Message = $"Lịch làm bài cho đề thi \"{exam.Title}\"{assignmentTitlePart} đã được cập nhật. {scheduleSummary}",
                        Type = "Exam",
                        TargetId = exam.ExamId,
                        AssignmentId = assignment.AssignmentId,
                        IsRead = false,
                        CreatedAt = now
                    });
                }
            }

            await _context.SaveChangesAsync(cancellationToken);
        }

        /// <summary>
        /// Thu hồi toàn bộ recipient active của một học viên khi tài khoản bị vô hiệu hóa (IsActive: true -> false).
        /// </summary>
        public async Task RevokeActiveRecipientsForDeactivatedUserAsync(
            int userId,
            int? changedBy,
            DateTime now,
            CancellationToken cancellationToken = default)
        {
            var activeRecipients = await _context.ExamAssignmentRecipients
                .Where(r => r.UserId == userId && r.IsActive)
                .OrderBy(r => r.AssignmentId)
                .ToListAsync(cancellationToken);

            if (activeRecipients.Count == 0)
            {
                return;
            }

            var assignmentIds = activeRecipients.Select(r => r.AssignmentId).Distinct().ToList();
            var assignments = await _context.ExamAssignments
                .AsNoTracking()
                .Where(a => assignmentIds.Contains(a.AssignmentId))
                .ToListAsync(cancellationToken);

            await LockExamsAsync(assignments.Select(a => a.ExamId), cancellationToken);
            await LockExamAssignmentsAsync(assignmentIds, cancellationToken);

            // Re-read after lock
            activeRecipients = await _context.ExamAssignmentRecipients
                .Where(r => r.UserId == userId && r.IsActive)
                .OrderBy(r => r.AssignmentId)
                .ToListAsync(cancellationToken);

            foreach (var recipient in activeRecipients)
            {
                var prevSource = recipient.SourceType;
                recipient.IsActive = false;
                recipient.RevokedAt = now;
                recipient.RevokedReason = "AccountDeactivated";

                _context.ExamAssignmentRecipientHistory.Add(new ExamAssignmentRecipientHistory
                {
                    RecipientId = recipient.RecipientId,
                    Action = "Revoked",
                    PreviousSourceType = prevSource,
                    NewSourceType = null,
                    Reason = "AccountDeactivated",
                    ChangedBy = changedBy,
                    ChangedAt = now
                });
            }

            await _context.SaveChangesAsync(cancellationToken);
        }

        /// <summary>
        /// Đồng bộ lại các đợt giao active & chưa quá hạn cho học viên vừa được kích hoạt lại (IsActive: false -> true).
        /// </summary>
        public async Task SyncAssignmentsForReactivatedUserAsync(
            int userId,
            int? changedBy,
            DateTime now,
            CancellationToken cancellationToken = default)
        {
            var activeGroupIds = await _context.StudentGroupMembers
                .AsNoTracking()
                .Where(m => m.UserId == userId && m.IsActive)
                .Join(_context.StudentGroups.AsNoTracking().Where(g => g.IsActive),
                    m => m.GroupId,
                    g => g.GroupId,
                    (m, g) => m.GroupId)
                .Distinct()
                .ToListAsync(cancellationToken);

            // Khóa nhóm theo thứ tự tăng dần trước khi khóa Exam và ExamAssignment
            await LockStudentGroupsAsync(activeGroupIds, cancellationToken);

            var directAssignmentIds = await _context.ExamAssignmentTargets
                .AsNoTracking()
                .Where(t => t.TargetType == "User" && t.UserId == userId)
                .Select(t => t.AssignmentId)
                .Distinct()
                .ToListAsync(cancellationToken);

            var groupAssignmentIds = activeGroupIds.Count > 0
                ? await _context.ExamAssignmentTargets
                    .AsNoTracking()
                    .Where(t => t.TargetType == "Group" && t.GroupId.HasValue && activeGroupIds.Contains(t.GroupId.Value))
                    .Select(t => t.AssignmentId)
                    .Distinct()
                    .ToListAsync(cancellationToken)
                : new List<int>();

            var candidateAssignmentIds = directAssignmentIds
                .Concat(groupAssignmentIds)
                .Distinct()
                .ToList();

            if (candidateAssignmentIds.Count == 0)
            {
                return;
            }

            var activeOpenOrUpcoming = await _context.ExamAssignments
                .AsNoTracking()
                .Where(a => candidateAssignmentIds.Contains(a.AssignmentId)
                            && a.IsActive
                            && (a.DueAt == null || a.DueAt > now))
                .ToListAsync(cancellationToken);

            if (activeOpenOrUpcoming.Count == 0)
            {
                return;
            }

            var examIds = activeOpenOrUpcoming.Select(a => a.ExamId).Distinct().ToList();
            var lockedExams = (await LockExamsAsync(examIds, cancellationToken))
                .ToDictionary(e => e.ExamId);

            var lockedAssignments = await LockExamAssignmentsAsync(
                activeOpenOrUpcoming.Select(a => a.AssignmentId),
                cancellationToken);

            foreach (var assignment in lockedAssignments)
            {
                if (!assignment.IsActive || (assignment.DueAt.HasValue && now >= assignment.DueAt.Value))
                {
                    continue;
                }

                if (!lockedExams.TryGetValue(assignment.ExamId, out var exam))
                {
                    continue;
                }

                await SyncAssignmentRecipientsInTransactionAsync(
                    assignment,
                    exam,
                    now,
                    changedBy,
                    grantReason: "AccountReactivated",
                    revokeReason: "TargetRemoved",
                    scheduleChanged: false,
                    cancellationToken: cancellationToken);
            }
        }

        /// <summary>
        /// Đồng bộ tất cả các đợt giao của một nhóm sau khi thêm hoặc xóa thành viên.
        /// Caller phải đã khóa StudentGroups (groupId) trong transaction trước khi gọi.
        /// </summary>
        public async Task SyncGroupAssignmentsAfterMemberChangeAsync(
            int groupId,
            bool isMemberAdded,
            int? changedBy,
            DateTime now,
            CancellationToken cancellationToken = default)
        {
            var assignmentIds = await _context.ExamAssignmentTargets
                .AsNoTracking()
                .Where(t => t.TargetType == "Group" && t.GroupId == groupId)
                .Select(t => t.AssignmentId)
                .Distinct()
                .ToListAsync(cancellationToken);

            if (assignmentIds.Count == 0)
            {
                return;
            }

            var candidateAssignmentsQuery = _context.ExamAssignments
                .AsNoTracking()
                .Where(a => assignmentIds.Contains(a.AssignmentId) && a.IsActive);

            // Khi thêm thành viên: chỉ đồng bộ các đợt giao còn hạn (DueAt == null || now < DueAt)
            if (isMemberAdded)
            {
                candidateAssignmentsQuery = candidateAssignmentsQuery.Where(a => a.DueAt == null || a.DueAt > now);
            }

            var candidateAssignments = await candidateAssignmentsQuery.ToListAsync(cancellationToken);
            if (candidateAssignments.Count == 0)
            {
                return;
            }

            var lockedExams = (await LockExamsAsync(candidateAssignments.Select(a => a.ExamId), cancellationToken))
                .ToDictionary(e => e.ExamId);

            var lockedAssignments = await LockExamAssignmentsAsync(
                candidateAssignments.Select(a => a.AssignmentId),
                cancellationToken);

            foreach (var assignment in lockedAssignments)
            {
                if (!assignment.IsActive)
                {
                    continue;
                }

                if (isMemberAdded && assignment.DueAt.HasValue && now >= assignment.DueAt.Value)
                {
                    continue;
                }

                if (!lockedExams.TryGetValue(assignment.ExamId, out var exam))
                {
                    continue;
                }

                await SyncAssignmentRecipientsInTransactionAsync(
                    assignment,
                    exam,
                    now,
                    changedBy,
                    grantReason: isMemberAdded ? "GroupMemberAdded" : "GroupMemberRemoved",
                    revokeReason: "GroupMemberRemoved",
                    scheduleChanged: false,
                    cancellationToken: cancellationToken);
            }
        }

        private static string BuildScheduleSummary(DateTime? openAt, DateTime? dueAt)
        {
            string openText = openAt.HasValue
                ? $"Mở từ {openAt.Value:dd/MM/yyyy HH:mm}"
                : "Mở ngay";
            string dueText = dueAt.HasValue
                ? $"Hạn nộp {dueAt.Value:dd/MM/yyyy HH:mm}"
                : "Không giới hạn hạn nộp";
            return $"{openText} · {dueText} (GMT+7).";
        }
    }
}
