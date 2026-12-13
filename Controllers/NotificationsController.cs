using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using QuizApi.Models;

namespace QuizApi.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    [Authorize]
    public class NotificationsController : ControllerBase
    {
        private readonly QuizDbContext _context;

        public NotificationsController(QuizDbContext context)
        {
            _context = context;
        }

        private int? GetCurrentUserId()
        {
            var userIdStr = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            return int.TryParse(userIdStr, out int parsedId) ? parsedId : null;
        }

        private IQueryable<Notification> VisibleNotificationsQuery(int? userId)
        {
            return _context.Notifications.Where(n =>
                (n.UserId == null || n.UserId == userId)
                && (n.Type.ToLower() != "exam"
                    || (n.TargetId != null
                        && _context.Exams.Any(e =>
                            e.ExamId == n.TargetId.Value
                            && e.Status == "Published"
                            && e.ApprovedAt != null
                            && (
                                // Nhánh 1: Thông báo gắn với đợt giao cụ thể -> độc lập với Exam.AccessMode, bắt buộc đợt & recipient đều active
                                (n.AssignmentId != null
                                    && userId != null
                                    && _context.ExamAssignments.Any(a =>
                                        a.AssignmentId == n.AssignmentId.Value
                                        && a.ExamId == e.ExamId
                                        && a.IsActive)
                                    && _context.ExamAssignmentRecipients.Any(r =>
                                        r.AssignmentId == n.AssignmentId.Value
                                        && r.UserId == userId.Value
                                        && r.IsActive))
                                ||
                                // Nhánh 2: Thông báo không gắn đợt giao (broadcast) -> chỉ hiển thị khi đề ở chế độ Public
                                (n.AssignmentId == null
                                    && e.AccessMode == "Public")
                            )))));
        }

        [HttpGet]
        public async Task<IActionResult> GetNotifications()
        {
            try
            {
                var userId = GetCurrentUserId();

                var notifications = await VisibleNotificationsQuery(userId)
                    .AsNoTracking()
                    .OrderByDescending(n => n.CreatedAt)
                    .ToListAsync();

                return Ok(notifications);
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "Lỗi hệ thống khi lấy danh sách thông báo.", error = ex.Message });
            }
        }

        [HttpPost("mark-all-read")]
        public async Task<IActionResult> MarkAllRead()
        {
            try
            {
                var userId = GetCurrentUserId();

                var unreadNotifications = await VisibleNotificationsQuery(userId)
                    .Where(n => !n.IsRead)
                    .ToListAsync();

                if (unreadNotifications.Any())
                {
                    foreach (var noti in unreadNotifications)
                    {
                        noti.IsRead = true;
                    }
                    await _context.SaveChangesAsync();
                }

                return Ok(new { message = "Đã đánh dấu tất cả thông báo là đã đọc." });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "Lỗi hệ thống khi cập nhật trạng thái thông báo.", error = ex.Message });
            }
        }
    }
}
