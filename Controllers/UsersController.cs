using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using QuizApi.Models;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BCrypt.Net;
namespace QuizApi.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    [Authorize(Roles = "Admin")]
    public class UsersController : ControllerBase
    {
        private readonly QuizDbContext _context;

        public UsersController(QuizDbContext context)
        {
            _context = context;
        }

        [HttpGet]
        public async Task<ActionResult<IEnumerable<object>>> GetUsers()
        {
            return await _context.Users
                .Select(u => new {
                    u.UserId,
                    u.Username,
                    u.FullName,
                    u.Email,
                    u.Role,
                    u.CreatedAt
                })
                .ToListAsync();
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

            var existing = await _context.Users.FindAsync(id);
            if (existing == null) return NotFound();

            user.FullName = user.FullName?.Trim();
            user.Email = user.Email?.Trim();

            existing.FullName = user.FullName;
            existing.Email = user.Email;
            existing.Role = user.Role;
            if(!string.IsNullOrEmpty(user.PasswordHash))
                existing.PasswordHash = BCrypt.Net.BCrypt.HashPassword(user.PasswordHash);
            if (user.IsActive.HasValue)
                existing.IsActive = user.IsActive;
            try { await _context.SaveChangesAsync(); }
            catch (DbUpdateConcurrencyException) { if (!UserExists(id)) return NotFound(); else throw; }
            catch (DbUpdateException ex)
            {
                return BadRequest(new { message = "Không thể cập nhật người dùng. Dữ liệu không hợp lệ.", error = ex.InnerException?.Message ?? ex.Message });
            }

            return NoContent();
        }

        [HttpDelete("{id}")]
        public async Task<IActionResult> DeleteUser(int id)
        {
            var user = await _context.Users.FindAsync(id);
            if (user == null) return NotFound();

            _context.Users.Remove(user);
            await _context.SaveChangesAsync();

            return NoContent();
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

        private bool UserExists(int id) => _context.Users.Any(e => e.UserId == id);
    }
}
