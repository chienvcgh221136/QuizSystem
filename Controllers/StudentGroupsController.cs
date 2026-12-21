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
    public sealed class CreateStudentGroupRequest
    {
        public string Name { get; set; } = string.Empty;
        public string? Description { get; set; }
        public List<int>? UserIds { get; set; }
    }

    public sealed class UpdateStudentGroupRequest
    {
        public string Name { get; set; } = string.Empty;
        public string? Description { get; set; }
    }

    public sealed class AddGroupMembersRequest
    {
        public List<int> UserIds { get; set; } = new();
    }

    [Route("api/[controller]")]
    [ApiController]
    [Authorize(Roles = "Admin")]
    public class StudentGroupsController : ControllerBase
    {
        public const int MinimumGroupMembers = 2;
        private readonly QuizDbContext _context;
        private readonly ExamAssignmentSyncService _syncService;

        public StudentGroupsController(QuizDbContext context, ExamAssignmentSyncService? syncService = null)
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

        [HttpGet]
        public async Task<IActionResult> GetGroups()
        {
            var groups = await _context.StudentGroups
                .AsNoTracking()
                .Where(g => g.IsActive)
                .OrderByDescending(g => g.CreatedAt)
                .ThenByDescending(g => g.GroupId)
                .ToListAsync();

            var groupIds = groups.Select(g => g.GroupId).ToList();

            var memberCounts = groupIds.Count > 0
                ? await _context.StudentGroupMembers
                    .AsNoTracking()
                    .Where(m => groupIds.Contains(m.GroupId) && m.IsActive)
                    .GroupBy(m => m.GroupId)
                    .Select(g => new { GroupId = g.Key, Count = g.Count() })
                    .ToDictionaryAsync(x => x.GroupId, x => x.Count)
                : new Dictionary<int, int>();

            var activeAssignmentCounts = groupIds.Count > 0
                ? await (from t in _context.ExamAssignmentTargets.AsNoTracking()
                         join a in _context.ExamAssignments.AsNoTracking() on t.AssignmentId equals a.AssignmentId
                         where t.TargetType == "Group"
                               && t.GroupId.HasValue
                               && groupIds.Contains(t.GroupId.Value)
                               && a.IsActive
                         group a.AssignmentId by t.GroupId!.Value into grp
                         select new { GroupId = grp.Key, Count = grp.Distinct().Count() })
                    .ToDictionaryAsync(x => x.GroupId, x => x.Count)
                : new Dictionary<int, int>();

            var result = groups.Select(g => new
            {
                g.GroupId,
                g.Name,
                g.Description,
                g.IsActive,
                g.CreatedBy,
                CreatedAt = AppTimeHelper.ToVietnamOffset(g.CreatedAt),
                UpdatedAt = AppTimeHelper.ToVietnamOffset(g.UpdatedAt),
                ActiveMemberCount = memberCounts.TryGetValue(g.GroupId, out var mc) ? mc : 0,
                ActiveAssignmentCount = activeAssignmentCounts.TryGetValue(g.GroupId, out var ac) ? ac : 0
            }).ToList();

            return Ok(result);
        }

        [HttpGet("{id}")]
        public async Task<IActionResult> GetGroup(int id)
        {
            var group = await _context.StudentGroups
                .AsNoTracking()
                .FirstOrDefaultAsync(g => g.GroupId == id && g.IsActive);

            if (group == null)
            {
                return NotFound(new { message = "Không tìm thấy nhóm học viên." });
            }

            var members = await (from m in _context.StudentGroupMembers.AsNoTracking()
                                 join u in _context.Users.AsNoTracking() on m.UserId equals u.UserId
                                 where m.GroupId == id && m.IsActive
                                 orderby m.AddedAt descending, m.MemberId descending
                                 select new
                                 {
                                     m.MemberId,
                                     m.UserId,
                                     u.Username,
                                     u.FullName,
                                     u.Email,
                                     IsAccountActive = u.IsActive == true,
                                     m.AddedBy,
                                     m.AddedAt
                                 }).ToListAsync();

            var activeAssignmentCount = await (from t in _context.ExamAssignmentTargets.AsNoTracking()
                                               join a in _context.ExamAssignments.AsNoTracking() on t.AssignmentId equals a.AssignmentId
                                               where t.TargetType == "Group" && t.GroupId == id && a.IsActive
                                               select a.AssignmentId)
                .Distinct()
                .CountAsync();

            return Ok(new
            {
                group.GroupId,
                group.Name,
                group.Description,
                group.IsActive,
                group.CreatedBy,
                CreatedAt = AppTimeHelper.ToVietnamOffset(group.CreatedAt),
                UpdatedAt = AppTimeHelper.ToVietnamOffset(group.UpdatedAt),
                ActiveMemberCount = members.Count,
                ActiveAssignmentCount = activeAssignmentCount,
                Members = members.Select(m => new
                {
                    m.MemberId,
                    m.UserId,
                    m.Username,
                    m.FullName,
                    m.Email,
                    m.IsAccountActive,
                    m.AddedBy,
                    AddedAt = AppTimeHelper.ToVietnamOffset(m.AddedAt)
                }).ToList()
            });
        }

        [HttpPost]
        public async Task<IActionResult> CreateGroup([FromBody] CreateStudentGroupRequest? request)
        {
            if (request == null)
            {
                return BadRequest(new { message = "Dữ liệu nhóm không hợp lệ." });
            }

            var displayName = ExamAssignmentSyncService.CleanDisplayName(request.Name);
            if (string.IsNullOrWhiteSpace(displayName))
            {
                return BadRequest(new { message = "Vui lòng nhập tên nhóm học viên." });
            }

            if (displayName.Length > 120)
            {
                return BadRequest(new { message = "Tên nhóm không được vượt quá 120 ký tự." });
            }

            var description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim();
            if (description != null && description.Length > 500)
            {
                return BadRequest(new { message = "Mô tả nhóm không được vượt quá 500 ký tự." });
            }

            var normalizedName = ExamAssignmentSyncService.NormalizeGroupName(displayName);
            var adminId = await ResolveCurrentAdminUserIdAsync();
            if (!adminId.HasValue)
            {
                return Unauthorized(new { message = "Không xác định được tài khoản quản trị." });
            }

            var requestedUserIds = (request.UserIds ?? new List<int>())
                .Where(id => id > 0)
                .Distinct()
                .OrderBy(id => id)
                .ToList();

            if (requestedUserIds.Count < MinimumGroupMembers)
            {
                return BadRequest(new
                {
                    message = $"Mỗi nhóm học viên bắt buộc phải có ít nhất {MinimumGroupMembers} thành viên.",
                    code = "GROUP_MIN_MEMBERS_REQUIRED"
                });
            }

            if (requestedUserIds.Count > 0)
            {
                var validUsers = await _context.Users
                    .AsNoTracking()
                    .Where(u => requestedUserIds.Contains(u.UserId))
                    .Select(u => new { u.UserId, u.Role, u.IsActive })
                    .ToListAsync();

                var validMap = validUsers.ToDictionary(u => u.UserId);
                foreach (var uid in requestedUserIds)
                {
                    if (!validMap.TryGetValue(uid, out var u))
                    {
                        return BadRequest(new { message = $"Không tìm thấy tài khoản UserId={uid}." });
                    }

                    if (!string.Equals(u.Role, "User", StringComparison.OrdinalIgnoreCase) || u.IsActive != true)
                    {
                        return BadRequest(new { message = $"Tài khoản UserId={uid} không phải học viên đang hoạt động." });
                    }
                }
            }

            var now = AppTimeHelper.NowVietnam();

            await using var transaction = await _context.Database.BeginTransactionAsync();
            try
            {
                bool duplicateName = await _context.StudentGroups
                    .AsNoTracking()
                    .AnyAsync(g => g.IsActive && g.NormalizedName == normalizedName);

                if (duplicateName)
                {
                    await transaction.RollbackAsync();
                    return Conflict(new { message = "Tên nhóm học viên đã tồn tại." });
                }

                var group = new StudentGroup
                {
                    Name = displayName,
                    NormalizedName = normalizedName,
                    Description = description,
                    IsActive = true,
                    CreatedBy = adminId.Value,
                    CreatedAt = now,
                    UpdatedAt = null,
                    DeletedBy = null,
                    DeletedAt = null
                };

                _context.StudentGroups.Add(group);
                await _context.SaveChangesAsync();

                foreach (var uid in requestedUserIds)
                {
                    _context.StudentGroupMembers.Add(new StudentGroupMember
                    {
                        GroupId = group.GroupId,
                        UserId = uid,
                        IsActive = true,
                        AddedBy = adminId.Value,
                        AddedAt = now,
                        RemovedBy = null,
                        RemovedAt = null
                    });
                }

                if (requestedUserIds.Count > 0)
                {
                    await _context.SaveChangesAsync();
                }

                await transaction.CommitAsync();

                return CreatedAtAction(nameof(GetGroup), new { id = group.GroupId }, new
                {
                    group.GroupId,
                    group.Name,
                    group.Description,
                    group.IsActive,
                    group.CreatedBy,
                    CreatedAt = AppTimeHelper.ToVietnamOffset(group.CreatedAt),
                    ActiveMemberCount = requestedUserIds.Count,
                    ActiveAssignmentCount = 0
                });
            }
            catch (DbUpdateException ex) when (ExamAssignmentSyncService.IsGroupNameUniqueViolation(ex))
            {
                await transaction.RollbackAsync();
                return Conflict(new { message = "Tên nhóm học viên đã tồn tại." });
            }
            catch
            {
                await transaction.RollbackAsync();
                throw;
            }
        }

        [HttpPut("{id}")]
        public async Task<IActionResult> UpdateGroup(int id, [FromBody] UpdateStudentGroupRequest? request)
        {
            if (request == null)
            {
                return BadRequest(new { message = "Dữ liệu cập nhật không hợp lệ." });
            }

            var displayName = ExamAssignmentSyncService.CleanDisplayName(request.Name);
            if (string.IsNullOrWhiteSpace(displayName))
            {
                return BadRequest(new { message = "Vui lòng nhập tên nhóm học viên." });
            }

            if (displayName.Length > 120)
            {
                return BadRequest(new { message = "Tên nhóm không được vượt quá 120 ký tự." });
            }

            var description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim();
            if (description != null && description.Length > 500)
            {
                return BadRequest(new { message = "Mô tả nhóm không được vượt quá 500 ký tự." });
            }

            var normalizedName = ExamAssignmentSyncService.NormalizeGroupName(displayName);
            var now = AppTimeHelper.NowVietnam();

            await using var transaction = await _context.Database.BeginTransactionAsync();
            try
            {
                var lockedGroups = await _syncService.LockStudentGroupsAsync(new[] { id });
                var group = lockedGroups.FirstOrDefault();
                if (group == null || !group.IsActive)
                {
                    await transaction.RollbackAsync();
                    return NotFound(new { message = "Không tìm thấy nhóm học viên." });
                }

                bool duplicateName = await _context.StudentGroups
                    .AsNoTracking()
                    .AnyAsync(g => g.IsActive && g.GroupId != id && g.NormalizedName == normalizedName);

                if (duplicateName)
                {
                    await transaction.RollbackAsync();
                    return Conflict(new { message = "Tên nhóm học viên đã tồn tại." });
                }

                group.Name = displayName;
                group.NormalizedName = normalizedName;
                group.Description = description;
                group.UpdatedAt = now;

                await _context.SaveChangesAsync();
                await transaction.CommitAsync();

                return Ok(new
                {
                    message = "Cập nhật nhóm học viên thành công.",
                    data = new
                    {
                        group.GroupId,
                        group.Name,
                        group.Description,
                        group.IsActive,
                        UpdatedAt = AppTimeHelper.ToVietnamOffset(group.UpdatedAt)
                    }
                });
            }
            catch (DbUpdateException ex) when (ExamAssignmentSyncService.IsGroupNameUniqueViolation(ex))
            {
                await transaction.RollbackAsync();
                return Conflict(new { message = "Tên nhóm học viên đã tồn tại." });
            }
            catch
            {
                await transaction.RollbackAsync();
                throw;
            }
        }

        [HttpDelete("{id}")]
        public async Task<IActionResult> DeleteGroup(int id)
        {
            var adminId = await ResolveCurrentAdminUserIdAsync();
            if (!adminId.HasValue)
            {
                return Unauthorized(new { message = "Không xác định được tài khoản quản trị." });
            }

            for (int attempt = 1; attempt <= ExamAssignmentSyncService.MaxConcurrencyAttempts; attempt++)
            {
                var now = AppTimeHelper.NowVietnam();
                await using var transaction = await _context.Database.BeginTransactionAsync();
                try
                {
                    // Thứ tự khóa chuẩn: StudentGroups -> kiểm tra ExamAssignments active
                    var lockedGroups = await _syncService.LockStudentGroupsAsync(new[] { id });
                    var group = lockedGroups.FirstOrDefault();
                    if (group == null || !group.IsActive)
                    {
                        await transaction.RollbackAsync();
                        return NotFound(new { message = "Không tìm thấy nhóm học viên." });
                    }

                    bool hasActiveAssignments = await (from t in _context.ExamAssignmentTargets.AsNoTracking()
                                                       join a in _context.ExamAssignments.AsNoTracking() on t.AssignmentId equals a.AssignmentId
                                                       where t.TargetType == "Group" && t.GroupId == id && a.IsActive
                                                       select a.AssignmentId)
                        .AnyAsync();

                    if (hasActiveAssignments)
                    {
                        await transaction.RollbackAsync();
                        return Conflict(new
                        {
                            message = "Nhóm học viên đang được sử dụng bởi đợt giao đề đang hoạt động. Vui lòng hủy hoặc cập nhật các đợt giao trước khi xóa nhóm.",
                            code = "GROUP_HAS_ACTIVE_ASSIGNMENTS"
                        });
                    }

                    // Xóa mềm nhóm và toàn bộ thành viên đang active trong cùng transaction, giữ nguyên lịch sử
                    group.IsActive = false;
                    group.DeletedAt = now;
                    group.DeletedBy = adminId.Value;
                    group.UpdatedAt = now;

                    var activeMembers = await _context.StudentGroupMembers
                        .Where(m => m.GroupId == id && m.IsActive)
                        .ToListAsync();

                    foreach (var member in activeMembers)
                    {
                        member.IsActive = false;
                        member.RemovedAt = now;
                        member.RemovedBy = adminId.Value;
                    }

                    await _context.SaveChangesAsync();
                    await transaction.CommitAsync();

                    return Ok(new { message = "Đã xóa nhóm học viên thành công." });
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

            return StatusCode(500, new { message = "Không thể xóa nhóm do xung đột đồng thời. Vui lòng thử lại." });
        }

        [HttpPost("{id}/members")]
        public async Task<IActionResult> AddMembers(int id, [FromBody] AddGroupMembersRequest? request)
        {
            if (request == null || request.UserIds == null || request.UserIds.Count == 0)
            {
                return BadRequest(new { message = "Vui lòng chọn ít nhất một học viên để thêm vào nhóm." });
            }

            var adminId = await ResolveCurrentAdminUserIdAsync();
            if (!adminId.HasValue)
            {
                return Unauthorized(new { message = "Không xác định được tài khoản quản trị." });
            }

            var requestedUserIds = request.UserIds
                .Where(uid => uid > 0)
                .Distinct()
                .OrderBy(uid => uid)
                .ToList();

            if (requestedUserIds.Count == 0)
            {
                return BadRequest(new { message = "Danh sách học viên không hợp lệ." });
            }

            var users = await _context.Users
                .AsNoTracking()
                .Where(u => requestedUserIds.Contains(u.UserId))
                .Select(u => new { u.UserId, u.Role, u.IsActive })
                .ToListAsync();

            var userMap = users.ToDictionary(u => u.UserId);
            foreach (var uid in requestedUserIds)
            {
                if (!userMap.TryGetValue(uid, out var u))
                {
                    return BadRequest(new { message = $"Không tìm thấy tài khoản UserId={uid}." });
                }

                if (!string.Equals(u.Role, "User", StringComparison.OrdinalIgnoreCase) || u.IsActive != true)
                {
                    return BadRequest(new { message = $"Chỉ có thể thêm tài khoản học viên đang hoạt động (UserId={uid})." });
                }
            }

            for (int attempt = 1; attempt <= ExamAssignmentSyncService.MaxConcurrencyAttempts; attempt++)
            {
                var now = AppTimeHelper.NowVietnam();
                await using var transaction = await _context.Database.BeginTransactionAsync();
                try
                {
                    // Thứ tự khóa: StudentGroups -> Exams -> ExamAssignments
                    var lockedGroups = await _syncService.LockStudentGroupsAsync(new[] { id });
                    var group = lockedGroups.FirstOrDefault();
                    if (group == null || !group.IsActive)
                    {
                        await transaction.RollbackAsync();
                        return NotFound(new { message = "Không tìm thấy nhóm học viên." });
                    }

                    var existingActiveUserIds = (await _context.StudentGroupMembers
                        .AsNoTracking()
                        .Where(m => m.GroupId == id && m.IsActive && requestedUserIds.Contains(m.UserId))
                        .Select(m => m.UserId)
                        .ToListAsync())
                        .ToHashSet();

                    int addedCount = 0;
                    foreach (var uid in requestedUserIds)
                    {
                        if (existingActiveUserIds.Contains(uid))
                        {
                            continue;
                        }

                        // Quy tắc lịch sử 4.3.C: LUÔN tạo bản ghi MemberId mới, tuyệt đối không tái sử dụng bản ghi cũ
                        _context.StudentGroupMembers.Add(new StudentGroupMember
                        {
                            GroupId = id,
                            UserId = uid,
                            IsActive = true,
                            AddedBy = adminId.Value,
                            AddedAt = now,
                            RemovedBy = null,
                            RemovedAt = null
                        });
                        addedCount++;
                    }

                    if (addedCount > 0)
                    {
                        group.UpdatedAt = now;
                        await _context.SaveChangesAsync();

                        await _syncService.SyncGroupAssignmentsAfterMemberChangeAsync(
                            groupId: id,
                            isMemberAdded: true,
                            changedBy: adminId.Value,
                            now: now);
                    }

                    await transaction.CommitAsync();

                    return Ok(new
                    {
                        message = addedCount > 0
                            ? $"Đã thêm {addedCount} học viên vào nhóm."
                            : "Tất cả học viên đã thuộc nhóm này.",
                        addedCount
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

            return StatusCode(500, new { message = "Không thể thêm thành viên do xung đột đồng thời. Vui lòng thử lại." });
        }

        [HttpDelete("{id}/members/{userId}")]
        public async Task<IActionResult> RemoveMember(int id, int userId)
        {
            var adminId = await ResolveCurrentAdminUserIdAsync();
            if (!adminId.HasValue)
            {
                return Unauthorized(new { message = "Không xác định được tài khoản quản trị." });
            }

            for (int attempt = 1; attempt <= ExamAssignmentSyncService.MaxConcurrencyAttempts; attempt++)
            {
                var now = AppTimeHelper.NowVietnam();
                await using var transaction = await _context.Database.BeginTransactionAsync();
                try
                {
                    // Thứ tự khóa: StudentGroups -> Exams -> ExamAssignments
                    var lockedGroups = await _syncService.LockStudentGroupsAsync(new[] { id });
                    var group = lockedGroups.FirstOrDefault();
                    if (group == null || !group.IsActive)
                    {
                        await transaction.RollbackAsync();
                        return NotFound(new { message = "Không tìm thấy nhóm học viên." });
                    }

                    var activeMember = await _context.StudentGroupMembers
                        .FirstOrDefaultAsync(m => m.GroupId == id && m.UserId == userId && m.IsActive);

                    if (activeMember == null)
                    {
                        await transaction.RollbackAsync();
                        return NotFound(new { message = "Học viên không nằm trong nhóm này." });
                    }

                    int activeMemberCount = await _context.StudentGroupMembers
                        .CountAsync(m => m.GroupId == id && m.IsActive);

                    if (activeMemberCount - 1 < MinimumGroupMembers)
                    {
                        await transaction.RollbackAsync();
                        return Conflict(new
                        {
                            message = $"Nhóm học viên bắt buộc phải có ít nhất {MinimumGroupMembers} thành viên. Hãy thêm thành viên mới hoặc xóa nhóm thay vì gỡ thành viên này.",
                            code = "GROUP_MIN_MEMBERS_REQUIRED"
                        });
                    }

                    activeMember.IsActive = false;
                    activeMember.RemovedAt = now;
                    activeMember.RemovedBy = adminId.Value;
                    group.UpdatedAt = now;

                    await _context.SaveChangesAsync();

                    await _syncService.SyncGroupAssignmentsAfterMemberChangeAsync(
                        groupId: id,
                        isMemberAdded: false,
                        changedBy: adminId.Value,
                        now: now);

                    await transaction.CommitAsync();

                    return Ok(new { message = "Đã xóa học viên khỏi nhóm." });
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

            return StatusCode(500, new { message = "Không thể xóa thành viên do xung đột đồng thời. Vui lòng thử lại." });
        }
    }
}
