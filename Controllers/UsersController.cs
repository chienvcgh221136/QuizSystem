using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using QuizApi.Models;
using QuizApi.Services;
using QuizApi.Services.ExamAssistant;
using QuizApi.Services.Tutor;
using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using BCrypt.Net;
namespace QuizApi.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    [Authorize(Roles = "Admin")]
    public class UsersController : ControllerBase
    {
        private static readonly SemaphoreSlim _excelCommitLock = new(1, 1);
        internal static SemaphoreSlim ExcelCommitLockForTesting => _excelCommitLock;
        internal static TimeSpan CommitLockTimeout { get; set; } = TimeSpan.FromSeconds(15);
        internal static TimeSpan SqlAppLockTimeout { get; set; } = TimeSpan.FromSeconds(15);

        private static readonly HashSet<string> AllowedExcelContentTypes = new(StringComparer.OrdinalIgnoreCase)
        {
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            "application/octet-stream",
            "application/zip",
            "application/x-zip-compressed"
        };

        private readonly QuizDbContext _context;
        private readonly ILogger<UsersController> _logger;
        private readonly ExamAssignmentSyncService _syncService;
        private readonly TutorLiveRunHub? _tutorLiveRunHub;

        public UsersController(QuizDbContext context)
            : this(context, NullLogger<UsersController>.Instance, null, null)
        {
        }

        [ActivatorUtilitiesConstructor]
        public UsersController(
            QuizDbContext context,
            ILogger<UsersController> logger,
            ExamAssignmentSyncService? syncService = null,
            TutorLiveRunHub? tutorLiveRunHub = null)
        {
            _context = context;
            _logger = logger ?? NullLogger<UsersController>.Instance;
            _syncService = syncService ?? new ExamAssignmentSyncService(context);
            _tutorLiveRunHub = tutorLiveRunHub;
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

        [HttpGet]
        public async Task<ActionResult<IEnumerable<object>>> GetUsers()
        {
            var users = await _context.Users
                .AsNoTracking()
                .Select(u => new
                {
                    u.UserId,
                    u.Username,
                    u.FullName,
                    u.Email,
                    u.Role,
                    IsActive = u.IsActive == true,
                    u.CreatedAt
                })
                .ToListAsync();

            if (users.Count == 0)
            {
                return Ok(users);
            }

            var now = AppTimeHelper.NowVietnam();

            var attemptStats = await _context.ExamResults
                .AsNoTracking()
                .GroupBy(r => r.UserId)
                .Select(g => new
                {
                    UserId = g.Key,
                    TotalCount = g.Count(),
                    InProgressCount = g.Count(r => r.Status == "In_Progress")
                })
                .ToDictionaryAsync(x => x.UserId);

            var activeGroupMemberships = await (
                from m in _context.StudentGroupMembers.AsNoTracking()
                join g in _context.StudentGroups.AsNoTracking() on m.GroupId equals g.GroupId
                where m.IsActive && g.IsActive
                select new { m.UserId, g.GroupId })
                .Distinct()
                .ToListAsync();

            var activeGroupMemberCounts = activeGroupMemberships
                .GroupBy(x => x.GroupId)
                .ToDictionary(g => g.Key, g => g.Count());

            var userGroupIdsMap = activeGroupMemberships
                .GroupBy(x => x.UserId)
                .ToDictionary(g => g.Key, g => g.Select(x => x.GroupId).ToHashSet());

            var allAssignmentRows = await _context.ExamAssignments
                .AsNoTracking()
                .Select(a => new { a.AssignmentId, a.IsActive, a.DueAt, a.CreatedBy })
                .ToListAsync();

            var activeEffectiveAssignmentIds = allAssignmentRows
                .Where(a => a.IsActive && (!a.DueAt.HasValue || now < a.DueAt.Value))
                .Select(a => a.AssignmentId)
                .ToHashSet();

            var assignmentTargets = await _context.ExamAssignmentTargets
                .AsNoTracking()
                .Select(t => new { t.AssignmentId, t.TargetType, t.UserId, t.GroupId })
                .ToListAsync();

            var assignmentRecipients = await _context.ExamAssignmentRecipients
                .AsNoTracking()
                .Select(r => new { r.AssignmentId, r.UserId })
                .ToListAsync();

            var groupTargetAssignmentsByGroup = assignmentTargets
                .Where(t => t.TargetType == "Group" && t.GroupId.HasValue)
                .GroupBy(t => t.GroupId!.Value)
                .ToDictionary(g => g.Key, g => g.Select(t => t.AssignmentId).ToList());

            var directTargetAssignmentsByUser = assignmentTargets
                .Where(t => t.TargetType == "User" && t.UserId.HasValue)
                .GroupBy(t => t.UserId!.Value)
                .ToDictionary(g => g.Key, g => g.Select(t => t.AssignmentId).ToList());

            var recipientAssignmentsByUser = assignmentRecipients
                .GroupBy(r => r.UserId)
                .ToDictionary(g => g.Key, g => g.Select(r => r.AssignmentId).ToList());

            var ownedGroupCounts = await _context.StudentGroups
                .AsNoTracking()
                .GroupBy(g => g.CreatedBy)
                .Select(g => new { UserId = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.UserId, x => x.Count);

            var ownedAssignmentCounts = allAssignmentRows
                .GroupBy(a => a.CreatedBy)
                .ToDictionary(g => g.Key, g => g.Count());

            var result = users.Select(u =>
            {
                attemptStats.TryGetValue(u.UserId, out var aStat);
                userGroupIdsMap.TryGetValue(u.UserId, out var memberGroups);

                int activeGroupCount = memberGroups?.Count ?? 0;
                int blockingGroupCount = memberGroups == null
                    ? 0
                    : memberGroups.Count(gid =>
                        activeGroupMemberCounts.TryGetValue(gid, out var cnt)
                        && (cnt - 1) < StudentGroupsController.MinimumGroupMembers);

                var involvedAssignmentIds = new HashSet<int>();
                if (directTargetAssignmentsByUser.TryGetValue(u.UserId, out var directIds))
                {
                    foreach (var aid in directIds) involvedAssignmentIds.Add(aid);
                }
                if (recipientAssignmentsByUser.TryGetValue(u.UserId, out var recIds))
                {
                    foreach (var aid in recIds) involvedAssignmentIds.Add(aid);
                }
                if (memberGroups != null)
                {
                    foreach (var gid in memberGroups)
                    {
                        if (groupTargetAssignmentsByGroup.TryGetValue(gid, out var gAssignIds))
                        {
                            foreach (var aid in gAssignIds) involvedAssignmentIds.Add(aid);
                        }
                    }
                }

                int blockingAssignmentCount = involvedAssignmentIds.Count(aid => activeEffectiveAssignmentIds.Contains(aid));
                int pastAssignmentCount = involvedAssignmentIds.Count - blockingAssignmentCount;

                return new
                {
                    u.UserId,
                    u.Username,
                    u.FullName,
                    u.Email,
                    u.Role,
                    u.IsActive,
                    u.CreatedAt,
                    AttemptCount = aStat?.TotalCount ?? 0,
                    InProgressAttemptCount = aStat?.InProgressCount ?? 0,
                    ActiveGroupCount = activeGroupCount,
                    BlockingGroupCount = blockingGroupCount,
                    BlockingAssignmentCount = blockingAssignmentCount,
                    PastAssignmentCount = pastAssignmentCount,
                    OwnedGroupCount = ownedGroupCounts.TryGetValue(u.UserId, out var og) ? og : 0,
                    OwnedAssignmentCount = ownedAssignmentCounts.TryGetValue(u.UserId, out var oa) ? oa : 0
                };
            }).ToList();

            return Ok(result);
        }

        [HttpGet("{id}")]
        public async Task<ActionResult<object>> GetUser(int id)
        {
            var user = await _context.Users
                .Select(u => new {
                    u.UserId,
                    u.Username,
                    u.FullName,
                    u.Email,
                    u.Role,
                    IsActive = u.IsActive == true,
                    u.CreatedAt
                })
                .FirstOrDefaultAsync(u => u.UserId == id);

            if (user == null) return NotFound();
            return user;
        }

        [HttpPost]
        public async Task<ActionResult<User>> CreateUser(User user)
        {
            user.Username = user.Username?.Trim();
            user.FullName = user.FullName?.Trim();
            user.Email = user.Email?.Trim();

            if (string.IsNullOrWhiteSpace(user.Username))
                return BadRequest(new { message = "Username is required" });

            if (await _context.Users.AnyAsync(u => u.Username != null && u.Username.ToLower() == user.Username.ToLower()))
                return BadRequest(new { message = "Username already exists" });

            string rawPassWord= string.IsNullOrEmpty(user.PasswordHash) ? "123456" : user.PasswordHash;
            user.PasswordHash = BCrypt.Net.BCrypt.HashPassword(rawPassWord);
            user.IsActive ??= true;
            
            user.CreatedAt = System.DateTime.Now;
            try
            {
                _context.Users.Add(user);
                await _context.SaveChangesAsync();
            }
            catch (DbUpdateException ex)
            {
                return BadRequest(new { message = "Không thể tạo người dùng. Có thể username hoặc dữ liệu bị trùng/không hợp lệ.", error = ex.InnerException?.Message ?? ex.Message });
            }

            return CreatedAtAction(nameof(GetUser), new { id = user.UserId }, user);
        }

        [HttpPut("{id}")]
        public async Task<IActionResult> UpdateUser(int id, User user)
        {
            if (id != user.UserId) return BadRequest();

            var adminId = await ResolveCurrentAdminUserIdAsync();
            if (adminId.HasValue && adminId.Value == id)
            {
                return Conflict(new
                {
                    message = "Không thể chỉnh sửa chính tài khoản đang đăng nhập.",
                    code = "CANNOT_EDIT_SELF"
                });
            }

            for (int attempt = 1; attempt <= ExamAssignmentSyncService.MaxConcurrencyAttempts; attempt++)
            {
                var now = AppTimeHelper.NowVietnam();
                await using var transaction = await _context.Database.BeginTransactionAsync();
                try
                {
                    var existing = await _context.Users.FindAsync(id);
                    if (existing == null)
                    {
                        await transaction.RollbackAsync();
                        return NotFound();
                    }

                    bool wasActive = existing.IsActive == true;
                    bool nextActive = user.IsActive ?? wasActive;

                    // Không cho phép vô hiệu hóa tài khoản khi học viên đang làm bài thi (In_Progress)
                    if (wasActive && !nextActive)
                    {
                        int inProgressCount = await _context.ExamResults
                            .AsNoTracking()
                            .CountAsync(r => r.UserId == id && r.Status == "In_Progress");

                        if (inProgressCount > 0)
                        {
                            await transaction.RollbackAsync();
                            return Conflict(new
                            {
                                message = $"Tài khoản đang có {inProgressCount} bài thi đang làm dở, không thể vô hiệu hóa.",
                                code = "USER_HAS_IN_PROGRESS_ATTEMPTS",
                                inProgressCount
                            });
                        }
                    }

                    user.FullName = user.FullName?.Trim();
                    user.Email = user.Email?.Trim();

                    existing.FullName = user.FullName;
                    existing.Email = user.Email;
                    existing.Role = user.Role;
                    if (!string.IsNullOrEmpty(user.PasswordHash))
                        existing.PasswordHash = BCrypt.Net.BCrypt.HashPassword(user.PasswordHash);
                    if (user.IsActive.HasValue)
                        existing.IsActive = user.IsActive;

                    await _context.SaveChangesAsync();

                    // Đồng bộ quyền nhận đề khi thay đổi trạng thái kích hoạt tài khoản (Section 4.4.B mục 7)
                    if (wasActive && !nextActive)
                    {
                        await _syncService.RevokeActiveRecipientsForDeactivatedUserAsync(id, adminId, now);
                    }
                    else if (!wasActive && nextActive && string.Equals(existing.Role, "User", StringComparison.OrdinalIgnoreCase))
                    {
                        await _syncService.SyncAssignmentsForReactivatedUserAsync(id, adminId, now);
                    }

                    await transaction.CommitAsync();
                    return NoContent();
                }
                catch (DbUpdateConcurrencyException)
                {
                    await transaction.RollbackAsync();
                    if (!UserExists(id)) return NotFound();
                    throw;
                }
                catch (Exception ex) when (attempt < ExamAssignmentSyncService.MaxConcurrencyAttempts && ExamAssignmentSyncService.IsRetryableConcurrencyException(ex))
                {
                    await transaction.RollbackAsync();
                    _context.ChangeTracker.Clear();
                    await Task.Delay(Random.Shared.Next(20, 51));
                }
                catch (DbUpdateException ex)
                {
                    await transaction.RollbackAsync();
                    return BadRequest(new { message = "Không thể cập nhật người dùng. Dữ liệu không hợp lệ.", error = ex.InnerException?.Message ?? ex.Message });
                }
                catch
                {
                    await transaction.RollbackAsync();
                    throw;
                }
            }

            return StatusCode(500, new { message = "Không thể cập nhật người dùng do xung đột đồng thời. Vui lòng thử lại." });
        }

        [HttpDelete("{id}")]
        public async Task<IActionResult> DeleteUser(int id)
        {
            var adminId = await ResolveCurrentAdminUserIdAsync();
            if (adminId.HasValue && adminId.Value == id)
            {
                return Conflict(new
                {
                    message = "Không thể xóa chính tài khoản đang đăng nhập.",
                    code = "CANNOT_DELETE_SELF"
                });
            }

            await using var transaction = await _context.Database.BeginTransactionAsync();
            try
            {
                var user = await _context.Users.FindAsync(id);
                if (user == null)
                {
                    await transaction.RollbackAsync();
                    return NotFound();
                }

                // 1. Bắt buộc tài khoản phải ở trạng thái đã vô hiệu hóa trước khi xóa cứng
                if (user.IsActive != false)
                {
                    await transaction.RollbackAsync();
                    return Conflict(new
                    {
                        message = "Chỉ có thể xóa vĩnh viễn tài khoản đã bị vô hiệu hóa. Vui lòng vô hiệu hóa tài khoản trước.",
                        code = "USER_MUST_BE_DEACTIVATED_BEFORE_DELETE"
                    });
                }

                // 2. Không cho xóa nếu đang có bài thi làm dở (In_Progress)
                int inProgressCount = await _context.ExamResults
                    .AsNoTracking()
                    .CountAsync(r => r.UserId == id && r.Status == "In_Progress");

                if (inProgressCount > 0)
                {
                    await transaction.RollbackAsync();
                    return Conflict(new
                    {
                        message = $"Tài khoản đang có {inProgressCount} bài thi đang làm dở, không thể xóa vĩnh viễn.",
                        code = "USER_HAS_IN_PROGRESS_ATTEMPTS",
                        inProgressCount
                    });
                }

                // 3. Nếu user đang nằm trong nhóm hoạt động, sau khi xóa nhóm đó vẫn phải còn >= 2 thành viên
                var userActiveGroupRows = await (
                    from m in _context.StudentGroupMembers.AsNoTracking()
                    join g in _context.StudentGroups.AsNoTracking() on m.GroupId equals g.GroupId
                    where m.UserId == id && m.IsActive && g.IsActive
                    select new { g.GroupId, g.Name })
                    .Distinct()
                    .ToListAsync();

                var userActiveGroupIds = userActiveGroupRows.Select(x => x.GroupId).ToList();
                if (userActiveGroupIds.Count > 0)
                {
                    var blockingGroupNames = new List<string>();
                    foreach (var grp in userActiveGroupRows)
                    {
                        int remainingCount = await _context.StudentGroupMembers
                            .AsNoTracking()
                            .CountAsync(m => m.GroupId == grp.GroupId && m.IsActive && m.UserId != id);

                        if (remainingCount < StudentGroupsController.MinimumGroupMembers)
                        {
                            blockingGroupNames.Add(grp.Name);
                        }
                    }

                    if (blockingGroupNames.Count > 0)
                    {
                        await transaction.RollbackAsync();
                        return Conflict(new
                        {
                            message = $"Không thể xóa vì sau khi xóa, nhóm ({string.Join(", ", blockingGroupNames)}) sẽ còn dưới {StudentGroupsController.MinimumGroupMembers} thành viên. Hãy thêm thành viên mới hoặc xóa nhóm trước.",
                            code = "USER_GROUP_MIN_MEMBERS_VIOLATION",
                            blockingGroups = blockingGroupNames
                        });
                    }
                }

                // 4. Không nằm trong đợt giao đề nào đang hoạt động (chưa hủy và chưa hết hạn)
                var now = AppTimeHelper.NowVietnam();
                int activeAssignmentCount = await _context.ExamAssignments
                    .AsNoTracking()
                    .Where(a => a.IsActive && (!a.DueAt.HasValue || now < a.DueAt.Value))
                    .Where(a =>
                        _context.ExamAssignmentTargets.Any(t =>
                            t.AssignmentId == a.AssignmentId
                            && ((t.TargetType == "User" && t.UserId == id)
                                || (t.TargetType == "Group" && t.GroupId.HasValue && userActiveGroupIds.Contains(t.GroupId.Value))))
                        || _context.ExamAssignmentRecipients.Any(r => r.AssignmentId == a.AssignmentId && r.UserId == id))
                    .Select(a => a.AssignmentId)
                    .Distinct()
                    .CountAsync();

                if (activeAssignmentCount > 0)
                {
                    await transaction.RollbackAsync();
                    return Conflict(new
                    {
                        message = $"Không thể xóa vì tài khoản vẫn nằm trong {activeAssignmentCount} đợt giao đề đang hoạt động (chưa hủy và chưa hết hạn).",
                        code = "USER_IN_ACTIVE_ASSIGNMENTS",
                        blockingAssignmentCount = activeAssignmentCount
                    });
                }

                // 5. Chuyển quyền CreatedBy của StudentGroups / ExamAssignments (cột NOT NULL) sang Admin đang thao tác
                bool ownsGroups = await _context.StudentGroups.AsNoTracking().AnyAsync(g => g.CreatedBy == id);
                bool ownsAssignments = await _context.ExamAssignments.AsNoTracking().AnyAsync(a => a.CreatedBy == id);
                if (ownsGroups || ownsAssignments)
                {
                    int? transferToAdminId = adminId.HasValue && adminId.Value != id
                        ? adminId.Value
                        : await _context.Users
                            .AsNoTracking()
                            .Where(u => u.UserId != id && u.Role == "Admin" && u.IsActive == true)
                            .OrderBy(u => u.UserId)
                            .Select(u => (int?)u.UserId)
                            .FirstOrDefaultAsync();

                    if (!transferToAdminId.HasValue)
                    {
                        await transaction.RollbackAsync();
                        return Conflict(new
                        {
                            message = "Không tìm thấy quản trị viên đang hoạt động để chuyển quyền sở hữu nhóm học viên hoặc đợt giao đề.",
                            code = "NO_ADMIN_FOR_OWNERSHIP_TRANSFER"
                        });
                    }

                    if (ownsGroups)
                    {
                        await _context.StudentGroups
                            .Where(g => g.CreatedBy == id)
                            .ExecuteUpdateAsync(s => s.SetProperty(g => g.CreatedBy, transferToAdminId.Value));
                    }

                    if (ownsAssignments)
                    {
                        await _context.ExamAssignments
                            .Where(a => a.CreatedBy == id)
                            .ExecuteUpdateAsync(s => s.SetProperty(a => a.CreatedBy, transferToAdminId.Value));
                    }
                }

                // 6. Gỡ các tham chiếu audit nullable (SetNull)
                await _context.StudentGroups
                    .Where(g => g.DeletedBy == id)
                    .ExecuteUpdateAsync(s => s.SetProperty(g => g.DeletedBy, (int?)null));

                await _context.StudentGroupMembers
                    .Where(m => m.AddedBy == id)
                    .ExecuteUpdateAsync(s => s.SetProperty(m => m.AddedBy, (int?)null));

                await _context.StudentGroupMembers
                    .Where(m => m.RemovedBy == id)
                    .ExecuteUpdateAsync(s => s.SetProperty(m => m.RemovedBy, (int?)null));

                await _context.ExamAssignments
                    .Where(a => a.CancelledBy == id)
                    .ExecuteUpdateAsync(s => s.SetProperty(a => a.CancelledBy, (int?)null));

                await _context.ExamAssignmentRecipientHistory
                    .Where(h => h.ChangedBy == id)
                    .ExecuteUpdateAsync(s => s.SetProperty(h => h.ChangedBy, (int?)null));

                await _context.Exams
                    .Where(e => e.ApprovedBy == id)
                    .ExecuteUpdateAsync(s => s.SetProperty(e => e.ApprovedBy, (int?)null));

                // 7. Xóa dữ liệu phụ thuộc theo đúng thứ tự FK lá -> gốc
                await _context.ExamResultAssignmentLinks
                    .Where(l => _context.ExamResults.Any(r => r.UserId == id && r.ResultId == l.ResultId))
                    .ExecuteDeleteAsync();

                await _context.ExamAssignmentRecipientHistory
                    .Where(h => _context.ExamAssignmentRecipients.Any(r => r.UserId == id && r.RecipientId == h.RecipientId))
                    .ExecuteDeleteAsync();

                await _context.ExamAssignmentRecipients
                    .Where(r => r.UserId == id)
                    .ExecuteDeleteAsync();

                await _context.ExamAssignmentTargets
                    .Where(t => t.UserId == id)
                    .ExecuteDeleteAsync();

                await _context.StudentGroupMembers
                    .Where(m => m.UserId == id)
                    .ExecuteDeleteAsync();

                await _context.WrongQuestionProgress
                    .Where(p => p.UserId == id)
                    .ExecuteDeleteAsync();

                await _context.UserAnswers
                    .Where(a => _context.ExamResults.Any(r => r.UserId == id && r.ResultId == a.ResultId))
                    .ExecuteDeleteAsync();

                await _context.ExamSnapshotQuestions
                    .Where(s => _context.ExamResults.Any(r => r.UserId == id && r.ResultId == s.ResultId))
                    .ExecuteDeleteAsync();

                await _context.ExamResults
                    .Where(r => r.UserId == id)
                    .ExecuteDeleteAsync();

                await _context.Notifications
                    .Where(n => n.UserId == id)
                    .ExecuteDeleteAsync();

                _tutorLiveRunHub?.CancelAllRunsForUser(id);

                await _context.ChatMessages
                    .Where(m => m.ConversationId.HasValue && _context.TutorConversations.Any(c => c.UserId == id && c.ConversationId == m.ConversationId.Value))
                    .ExecuteDeleteAsync();

                if (!string.IsNullOrWhiteSpace(user.Username))
                {
                    await _context.ChatMessages
                        .Where(m => m.Username == user.Username)
                        .ExecuteDeleteAsync();
                }

                await _context.TutorConversations
                    .Where(c => c.UserId == id)
                    .ExecuteDeleteAsync();

                _context.Entry(user).State = EntityState.Detached;
                await _context.Users
                    .Where(u => u.UserId == id)
                    .ExecuteDeleteAsync();

                await transaction.CommitAsync();
                return NoContent();
            }
            catch (DbUpdateException ex)
            {
                await transaction.RollbackAsync();
                return BadRequest(new
                {
                    message = "Không thể xóa người dùng do dữ liệu ràng buộc liên quan.",
                    error = ex.InnerException?.Message ?? ex.Message
                });
            }
        }

        [HttpGet("{id}/history")]
        public async Task<ActionResult<IEnumerable<object>>> GetUserHistory(int id)
        {
            var rawHistory = await _context.ExamResults
                .AsNoTracking()
                .Where(r => r.UserId == id && (r.Status == "Submitted" || r.Status == "Expired"))
                .Join(_context.Exams.AsNoTracking(),
                    r => r.ExamId,
                    e => e.ExamId,
                    (r, e) => new
                    {
                        r.ResultId,
                        e.Title,
                        r.Score,
                        ExamTotalScore = e.TotalScore,
                        r.StartTime,
                        r.SubmitTime,
                        r.Status,
                        r.Percentage,
                        r.ScoringVersion,
                        r.SnapshotVersion,
                        r.CorrectAnswers,
                        r.TotalQuestions,
                        Duration = r.SubmitTime != null && r.StartTime != null ? (r.SubmitTime - r.StartTime) : null
                    })
                .OrderByDescending(r => r.SubmitTime)
                .ToListAsync();

            return Ok(rawHistory.Select(h =>
            {
                var metrics = ScoringVersionHelper.ResolveResultMetrics(
                    h.Status,
                    h.ScoringVersion,
                    h.Score,
                    h.Percentage,
                    h.ExamTotalScore,
                    legacyNullPassedWhenMissing: true);

                return new
                {
                    h.ResultId,
                    h.Title,
                    h.Score,
                    TotalScore = metrics.MaxScore,
                    Duration = h.Duration.HasValue ? $"{(int)System.Math.Max(0, h.Duration.Value.TotalMinutes)} phút {h.Duration.Value.Seconds} giây" : "N/A",
                    SubmitTime = h.SubmitTime?.ToString("dd/MM/yyyy HH:mm"),
                    h.Status,
                    Percentage = metrics.Percentage,
                    Passed = metrics.Passed,
                    h.ScoringVersion,
                    h.SnapshotVersion,
                    h.CorrectAnswers,
                    h.TotalQuestions
                };
            }));
        }

        [HttpGet("{id}/created-exams")]
        public async Task<ActionResult<IEnumerable<object>>> GetAdminCreatedExams(int id)
        {
            var targetUser = await _context.Users
                .AsNoTracking()
                .FirstOrDefaultAsync(u => u.UserId == id);
            if (targetUser == null)
            {
                return NotFound(new { message = "Không tìm thấy người dùng." });
            }

            var targetUsername = targetUser.Username ?? string.Empty;
            var targetUsernameLower = targetUsername.ToLower();

            var linkedExamIds = new HashSet<int>();
            if (!string.IsNullOrWhiteSpace(targetUsername))
            {
                try
                {
                    var chatMessages = await _context.ChatMessages
                        .AsNoTracking()
                        .Where(m => m.Username == targetUsername &&
                                    !string.IsNullOrEmpty(m.Metadata) &&
                                    m.Metadata.Contains("linkedExamId"))
                        .ToListAsync();

                    foreach (var msg in chatMessages)
                    {
                        var snap = DraftLockAndLinkService.TryParseDraftMessage(msg);
                        if (snap?.Metadata.LinkedExamId is int linkedId && linkedId > 0)
                        {
                            linkedExamIds.Add(linkedId);
                        }
                    }
                }
                catch (System.Data.Common.DbException)
                {
                    // Bỏ qua an toàn nếu schema kiểm thử không tạo bảng ChatMessages
                }
            }

            var createdExams = await _context.Exams
                .AsNoTracking()
                .Where(e =>
                    (e.CreatedBy != null && e.CreatedBy.ToLower() == targetUsernameLower) ||
                    linkedExamIds.Contains(e.ExamId) ||
                    (e.CreatedBy == "AI" && e.ApprovedBy == id))
                .OrderByDescending(e => e.CreatedAt)
                .ThenByDescending(e => e.ExamId)
                .ToListAsync();

            var examIds = createdExams.Select(e => e.ExamId).ToList();

            var questionCounts = examIds.Count > 0
                ? await _context.ExamQuestions
                    .AsNoTracking()
                    .Where(eq => examIds.Contains(eq.ExamId))
                    .GroupBy(eq => eq.ExamId)
                    .Select(g => new { ExamId = g.Key, Count = g.Count() })
                    .ToDictionaryAsync(x => x.ExamId, x => x.Count)
                : new Dictionary<int, int>();

            var attemptCounts = examIds.Count > 0
                ? await _context.ExamResults
                    .AsNoTracking()
                    .Where(r => examIds.Contains(r.ExamId) && (r.Status == "Submitted" || r.Status == "Expired"))
                    .GroupBy(r => r.ExamId)
                    .Select(g => new { ExamId = g.Key, Count = g.Count() })
                    .ToDictionaryAsync(x => x.ExamId, x => x.Count)
                : new Dictionary<int, int>();

            return Ok(createdExams.Select(e => new
            {
                e.ExamId,
                Title = e.Title ?? "Đề thi chưa đặt tên",
                Category = e.Category ?? "Chung",
                Level = e.Level ?? "Trung cấp",
                e.TimeLimit,
                e.TotalScore,
                Status = string.IsNullOrWhiteSpace(e.Status) ? "Draft" : e.Status,
                AccessMode = string.IsNullOrWhiteSpace(e.AccessMode) ? "Public" : e.AccessMode,
                e.CreatedBy,
                CreatedByAI = string.Equals(e.CreatedBy, "AI", StringComparison.OrdinalIgnoreCase) ||
                              linkedExamIds.Contains(e.ExamId),
                CreatedAt = e.CreatedAt?.ToString("dd/MM/yyyy HH:mm"),
                ApprovedAt = e.ApprovedAt?.ToString("dd/MM/yyyy HH:mm"),
                QuestionCount = questionCounts.TryGetValue(e.ExamId, out var qc) ? qc : 0,
                AttemptCount = attemptCounts.TryGetValue(e.ExamId, out var ac) ? ac : 0
            }));
        }

        [HttpGet("import-template")]
        public IActionResult DownloadImportTemplate()
        {
            var bytes = UserExcelHelper.GenerateImportTemplate();
            return File(
                bytes,
                "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                "MauNhapHocSinh.xlsx");
        }

        [HttpPost("import-excel/preview")]
        [RequestSizeLimit(6_291_456)]
        public async Task<IActionResult> PreviewExcelImport(
            IFormFile? file,
            [FromForm] string? defaultPassword,
            CancellationToken cancellationToken = default)
        {
            if (!ValidateUploadedExcelFile(file, out var fileError))
            {
                return BadRequest(new { message = fileError });
            }

            var defaultPwdErr = UserExcelHelper.ValidateDefaultPassword(defaultPassword);
            if (defaultPwdErr != null)
            {
                return BadRequest(new { message = defaultPwdErr });
            }

            UserExcelParseResult parsed;
            try
            {
                using var stream = file!.OpenReadStream();
                parsed = UserExcelHelper.ParseExcelWorkbook(stream, defaultPassword);
            }
            catch (Exception)
            {
                return BadRequest(new { message = "Không thể đọc file Excel. Vui lòng kiểm tra file .xlsx không bị hỏng." });
            }

            if (!string.IsNullOrWhiteSpace(parsed.HeaderError))
            {
                return Ok(new UserExcelImportPreviewResponse
                {
                    HeaderError = parsed.HeaderError,
                    TotalRows = 0,
                    Rows = new List<UserExcelImportPreviewRowDto>()
                });
            }

            var existingUsernamesList = await _context.Users
                .AsNoTracking()
                .Where(u => u.Username != null)
                .Select(u => u.Username!)
                .ToListAsync(cancellationToken);

            var existingUsernames = new HashSet<string>(existingUsernamesList, StringComparer.OrdinalIgnoreCase);

            foreach (var row in parsed.Rows)
            {
                if (string.Equals(row.Status, "valid", StringComparison.Ordinal) &&
                    existingUsernames.Contains(row.Username))
                {
                    row.Status = "duplicate_in_db";
                    row.Message = "Tên đăng nhập đã tồn tại trong hệ thống.";
                }
            }

            return Ok(new UserExcelImportPreviewResponse
            {
                HeaderError = null,
                TotalRows = parsed.TotalRows,
                ValidCount = parsed.Rows.Count(r => r.Status == "valid"),
                InvalidCount = parsed.Rows.Count(r => r.Status == "invalid"),
                DuplicateInFileCount = parsed.Rows.Count(r => r.Status == "duplicate_in_file"),
                DuplicateInDbCount = parsed.Rows.Count(r => r.Status == "duplicate_in_db"),
                Rows = parsed.Rows
            });
        }

        [HttpPost("import-excel/commit")]
        [RequestSizeLimit(6_291_456)]
        public async Task<IActionResult> CommitExcelImport(
            IFormFile? file,
            [FromForm] string? defaultPassword,
            [FromForm] int[]? selectedRowNumbers,
            CancellationToken cancellationToken = default)
        {
            if (!ValidateUploadedExcelFile(file, out var fileError))
            {
                return BadRequest(new { message = fileError });
            }

            UserExcelCommitParseResult commitParsed;
            try
            {
                using var stream = file!.OpenReadStream();
                commitParsed = UserExcelHelper.ParseForCommit(stream, defaultPassword, selectedRowNumbers);
            }
            catch (Exception)
            {
                return BadRequest(new { message = "Không thể đọc file Excel. Vui lòng kiểm tra file .xlsx không bị hỏng." });
            }

            if (!string.IsNullOrWhiteSpace(commitParsed.ErrorMessage))
            {
                return BadRequest(new { message = commitParsed.ErrorMessage });
            }

            bool semaphoreAcquired = false;
            try
            {
                semaphoreAcquired = await _excelCommitLock.WaitAsync(CommitLockTimeout, cancellationToken);
                if (!semaphoreAcquired)
                {
                    return Conflict(new { message = "Hệ thống đang xử lý một lượt import khác. Vui lòng thử lại sau giây lát." });
                }

                await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);

                if (_context.Database.IsSqlServer())
                {
                    var dbConn = _context.Database.GetDbConnection();
                    await using var lockCmd = dbConn.CreateCommand();
                    lockCmd.Transaction = transaction.GetDbTransaction();
                    lockCmd.CommandText = @"
                        DECLARE @res INT;
                        EXEC @res = sp_getapplock
                            @Resource = N'QuizApi_Users_ExcelImportCommit',
                            @LockMode = N'Exclusive',
                            @LockOwner = N'Transaction',
                            @LockTimeout = @LockTimeoutMs;
                        SELECT @res;";
                    var timeoutParam = lockCmd.CreateParameter();
                    timeoutParam.ParameterName = "@LockTimeoutMs";
                    timeoutParam.Value = Math.Max(0, (int)SqlAppLockTimeout.TotalMilliseconds);
                    lockCmd.Parameters.Add(timeoutParam);

                    var lockResult = Convert.ToInt32(await lockCmd.ExecuteScalarAsync(cancellationToken));
                    if (lockResult < 0)
                    {
                        await transaction.RollbackAsync(CancellationToken.None);
                        return Conflict(new { message = "Hệ thống đang xử lý một lượt import khác. Vui lòng thử lại sau giây lát." });
                    }
                }

                var existingUsernamesList = await _context.Users
                    .AsNoTracking()
                    .Where(u => u.Username != null)
                    .Select(u => u.Username!)
                    .ToListAsync(cancellationToken);

                var existingUsernames = new HashSet<string>(existingUsernamesList, StringComparer.OrdinalIgnoreCase);

                var createdUsers = new List<UserExcelImportCreatedItemDto>();
                var skippedUsers = new List<UserExcelImportSkippedItemDto>();
                var importTimestamp = DateTime.Now;

                foreach (var candidate in commitParsed.Candidates)
                {
                    if (existingUsernames.Contains(candidate.Username))
                    {
                        skippedUsers.Add(new UserExcelImportSkippedItemDto
                        {
                            RowNumber = candidate.RowNumber,
                            Username = candidate.Username,
                            Reason = "Tên đăng nhập đã tồn tại trong hệ thống."
                        });
                        continue;
                    }

                    var newUser = new User
                    {
                        Username = candidate.Username,
                        PasswordHash = BCrypt.Net.BCrypt.HashPassword(candidate.PlainPassword),
                        FullName = candidate.FullName,
                        Email = candidate.Email,
                        Role = "User",
                        IsActive = true,
                        CreatedAt = importTimestamp
                    };

                    var savepointName = $"sp_user_import_{candidate.RowNumber}";
                    await transaction.CreateSavepointAsync(savepointName, cancellationToken);
                    try
                    {
                        _context.Users.Add(newUser);
                        await _context.SaveChangesAsync(cancellationToken);
                        await transaction.ReleaseSavepointAsync(savepointName, cancellationToken);

                        existingUsernames.Add(candidate.Username);
                        createdUsers.Add(new UserExcelImportCreatedItemDto
                        {
                            UserId = newUser.UserId,
                            Username = newUser.Username!,
                            FullName = newUser.FullName!,
                            Email = newUser.Email,
                            Role = newUser.Role!
                        });
                    }
                    catch (DbUpdateException ex) when (IsUniqueUsernameConstraintViolation(ex))
                    {
                        await transaction.RollbackToSavepointAsync(savepointName, CancellationToken.None);
                        _context.Entry(newUser).State = EntityState.Detached;

                        if (!await IsTransactionUsableAsync(transaction, cancellationToken))
                        {
                            throw new InvalidOperationException("Database transaction became unusable after savepoint rollback.", ex);
                        }

                        existingUsernames.Add(candidate.Username);
                        skippedUsers.Add(new UserExcelImportSkippedItemDto
                        {
                            RowNumber = candidate.RowNumber,
                            Username = candidate.Username,
                            Reason = "Tên đăng nhập đã tồn tại trong hệ thống (được tạo đồng thời bởi tiến trình khác)."
                        });
                    }
                }

                await transaction.CommitAsync(cancellationToken);

                var adminId = User?.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? "unknown";
                var adminUsername = User?.FindFirst(ClaimTypes.Name)?.Value ?? "unknown";
                _logger.LogInformation(
                    "Admin {AdminUserId} ({AdminUsername}) imported {CreatedCount} student accounts via Excel (skipped {SkippedDuplicates} duplicates).",
                    adminId,
                    adminUsername,
                    createdUsers.Count,
                    skippedUsers.Count);

                return Ok(new UserExcelImportCommitResponse
                {
                    CreatedCount = createdUsers.Count,
                    SkippedDuplicates = skippedUsers.Count,
                    CreatedUsers = createdUsers,
                    SkippedUsers = skippedUsers
                });
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                _context.ChangeTracker.Clear();
                return StatusCode(499, new { message = "Yêu cầu import đã bị hủy." });
            }
            catch (Exception ex)
            {
                _context.ChangeTracker.Clear();
                _logger.LogError(ex, "Lỗi hệ thống khi lưu danh sách học sinh từ file Excel.");
                return StatusCode(500, new { message = "Lỗi hệ thống khi lưu danh sách người dùng." });
            }
            finally
            {
                if (semaphoreAcquired)
                {
                    _excelCommitLock.Release();
                }
            }
        }

        private static bool ValidateUploadedExcelFile(IFormFile? file, out string? errorMessage)
        {
            errorMessage = null;
            if (file == null || file.Length == 0)
            {
                errorMessage = "Vui lòng chọn một file Excel (.xlsx).";
                return false;
            }

            if (!file.FileName.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase))
            {
                errorMessage = "Chỉ hỗ trợ định dạng Excel (.xlsx).";
                return false;
            }

            if (file.Length > UserExcelHelper.MaxImportFileBytes)
            {
                errorMessage = "File Excel vượt quá dung lượng tối đa 5MB.";
                return false;
            }

            if (!string.IsNullOrWhiteSpace(file.ContentType) && !AllowedExcelContentTypes.Contains(file.ContentType))
            {
                errorMessage = "Loại file không hợp lệ. Vui lòng chọn đúng file Excel (.xlsx).";
                return false;
            }

            return true;
        }

        private static bool IsUniqueUsernameConstraintViolation(DbUpdateException ex)
        {
            if (ex.InnerException is SqlException sqlEx)
            {
                return sqlEx.Number == 2627 || sqlEx.Number == 2601;
            }

            if (ex.InnerException != null &&
                string.Equals(ex.InnerException.GetType().FullName, "Microsoft.Data.Sqlite.SqliteException", StringComparison.Ordinal))
            {
                var errorCodeProp = ex.InnerException.GetType().GetProperty("SqliteErrorCode");
                var errorCode = errorCodeProp?.GetValue(ex.InnerException) as int?;
                return errorCode == 19 &&
                       ex.InnerException.Message.Contains("UNIQUE constraint failed", StringComparison.OrdinalIgnoreCase) &&
                       ex.InnerException.Message.Contains("Username", StringComparison.OrdinalIgnoreCase);
            }

            return false;
        }

        private async Task<bool> IsTransactionUsableAsync(IDbContextTransaction transaction, CancellationToken cancellationToken)
        {
            var dbTx = transaction.GetDbTransaction();
            if (dbTx?.Connection == null || dbTx.Connection.State != ConnectionState.Open)
            {
                return false;
            }

            if (_context.Database.IsSqlServer())
            {
                await using var stateCmd = dbTx.Connection.CreateCommand();
                stateCmd.Transaction = dbTx;
                stateCmd.CommandText = "SELECT XACT_STATE();";
                var state = Convert.ToInt32(await stateCmd.ExecuteScalarAsync(cancellationToken));
                return state == 1;
            }

            return true;
        }

        private bool UserExists(int id) => _context.Users.Any(e => e.UserId == id);
    }

    public sealed class UserExcelImportPreviewResponse
    {
        public string? HeaderError { get; set; }
        public int TotalRows { get; set; }
        public int ValidCount { get; set; }
        public int InvalidCount { get; set; }
        public int DuplicateInFileCount { get; set; }
        public int DuplicateInDbCount { get; set; }
        public List<UserExcelImportPreviewRowDto> Rows { get; set; } = new();
    }

    public sealed class UserExcelImportCreatedItemDto
    {
        public int UserId { get; set; }
        public string Username { get; set; } = string.Empty;
        public string FullName { get; set; } = string.Empty;
        public string? Email { get; set; }
        public string Role { get; set; } = "User";
    }

    public sealed class UserExcelImportSkippedItemDto
    {
        public int RowNumber { get; set; }
        public string Username { get; set; } = string.Empty;
        public string Reason { get; set; } = string.Empty;
    }

    public sealed class UserExcelImportCommitResponse
    {
        public int CreatedCount { get; set; }
        public int SkippedDuplicates { get; set; }
        public List<UserExcelImportCreatedItemDto> CreatedUsers { get; set; } = new();
        public List<UserExcelImportSkippedItemDto> SkippedUsers { get; set; } = new();
    }
}
