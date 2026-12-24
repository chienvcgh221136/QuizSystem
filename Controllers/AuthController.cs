using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using System;
using System.Data.Common;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using QuizApi.Models;
using QuizApi.Services;

namespace QuizApi.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class AuthController : ControllerBase
    {
        private readonly QuizDbContext _context;
        private readonly IConfiguration _configuration;
        private readonly ILogger<AuthController> _logger;
        private readonly ITokenRevocationService _tokenRevocationService;

        public AuthController(
            QuizDbContext context,
            IConfiguration configuration,
            ILogger<AuthController> logger,
            ITokenRevocationService? tokenRevocationService = null)
        {
            _context = context;
            _configuration = configuration;
            _logger = logger;
            _tokenRevocationService = tokenRevocationService ?? new TokenRevocationService(context);
        }

        [AllowAnonymous]
        [EnableRateLimiting("AuthLoginPolicy")]
        [HttpPost("login")]
        public async Task<IActionResult> Login([FromBody] LoginRequest request)
        {
            try
            {
                var username = request.Username?.Trim();
                if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(request.Password))
                {
                    return BadRequest(new { message = "Vui lòng nhập đầy đủ tên đăng nhập và mật khẩu." });
                }

                // Tìm user theo Username trước và đối chiếu chính xác chữ hoa/chữ thường
                // (SQL Server mặc định dùng collation không phân biệt hoa/thường)
                var matchingUsers = await _context.Users
                    .Where(u => u.Username == username)
                    .ToListAsync();
                var user = matchingUsers.FirstOrDefault(u => string.Equals(u.Username, username, StringComparison.Ordinal));

                if (user == null)
                {
                    _logger.LogWarning("Đăng nhập thất bại: không tìm thấy tài khoản.");
                    return Unauthorized(new { message = "Sai tài khoản, mật khẩu hoặc tài khoản đã bị khóa." });
                }

                bool isPasswordMatch = VerifyPasswordSafely(request.Password, user.PasswordHash, user.UserId);

                // Kiểm tra mật khẩu và tài khoản đang hoạt động
                if (!isPasswordMatch || user.IsActive == false)
                {
                    _logger.LogWarning("Đăng nhập thất bại cho UserId {UserId} (Active: {IsActive}).", user.UserId, user.IsActive);
                    return Unauthorized(new { message = "Sai tài khoản, mật khẩu hoặc tài khoản đã bị khóa." });
                }

                var secretKey = Environment.GetEnvironmentVariable("JWT_SECRET_KEY") ?? _configuration["JwtSettings:SecretKey"];
                if (string.IsNullOrWhiteSpace(secretKey) || Encoding.UTF8.GetByteCount(secretKey) < 32)
                {
                    _logger.LogError("Cấu hình JWT_SECRET_KEY không hợp lệ hoặc bị thiếu.");
                    return StatusCode(500, new { message = "Lỗi hệ thống khi đăng nhập." });
                }

                var expirationRaw = Environment.GetEnvironmentVariable("JWT_EXPIRATION")
                    ?? _configuration["JwtSettings:ExpirationInMinutes"];
                var expirationMinutes = double.TryParse(expirationRaw, out var parsedMinutes) && parsedMinutes > 0
                    ? parsedMinutes
                    : 60d;

                // Tạo Token (thống nhất UTF8 với JwtBearer trong Program.cs)
                var tokenHandler = new JwtSecurityTokenHandler();
                var key = Encoding.UTF8.GetBytes(secretKey);

                var tokenDescriptor = new SecurityTokenDescriptor
                {
                    Subject = new ClaimsIdentity(new[]
                    {
                        new Claim(ClaimTypes.NameIdentifier, user.UserId.ToString()),
                        new Claim(ClaimTypes.Name, user.Username!),
                        new Claim(ClaimTypes.Role, user.Role ?? "User"), // Cấp role từ Database
                        new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N"))
                    }),
                    Expires = DateTime.UtcNow.AddMinutes(expirationMinutes),
                    Issuer = Environment.GetEnvironmentVariable("JWT_ISSUER") ?? _configuration["JwtSettings:Issuer"],
                    Audience = Environment.GetEnvironmentVariable("JWT_AUDIENCE") ?? _configuration["JwtSettings:Audience"],
                    SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(key), SecurityAlgorithms.HmacSha256Signature)
                };

                var token = tokenHandler.CreateToken(tokenDescriptor);
                var tokenString = tokenHandler.WriteToken(token);

                var activeExamSession = await FindActiveExamSessionSafelyAsync(user.UserId);

                return Ok(new
                {
                    message = "Đăng nhập thành công!",
                    token = tokenString,
                    user = new { user.UserId, user.Username, user.FullName, user.Email, user.Role },
                    activeExamSession
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Lỗi hệ thống không mong muốn khi đăng nhập.");
                return StatusCode(500, new { message = "Lỗi hệ thống khi đăng nhập." });
            }
        }

        [Authorize]
        [EnableRateLimiting("AuthChangePasswordPolicy")]
        [HttpPost("change-password")]
        public async Task<IActionResult> ChangePassword(
            [FromBody] ChangePasswordRequest request,
            CancellationToken cancellationToken = default)
        {
            const int minPasswordLength = 6;
            const int maxPasswordUtf8Bytes = 72;

            // Bước 1-2: Xác thực JWT và kiểm tra UserId hợp lệ
            var userIdClaim = User?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (!int.TryParse(userIdClaim, out var userId) || userId <= 0)
            {
                return Unauthorized(new { message = "Phiên đăng nhập không hợp lệ." });
            }

            // Bước 3: Truy vấn tài khoản và kiểm tra IsActive
            var user = await _context.Users.FirstOrDefaultAsync(u => u.UserId == userId, cancellationToken);
            if (user == null || user.IsActive == false)
            {
                return Unauthorized(new { message = "Tài khoản không tồn tại hoặc đã bị khóa." });
            }

            // Bước 4: Kiểm tra CurrentPassword
            if (!VerifyPasswordSafely(request.CurrentPassword, user.PasswordHash, user.UserId))
            {
                return BadRequest(new { message = "Mật khẩu hiện tại không đúng." });
            }

            // Bước 5: Kiểm tra NewPassword không rỗng hoặc toàn khoảng trắng (không tự ý Trim)
            if (string.IsNullOrWhiteSpace(request.NewPassword))
            {
                return BadRequest(new { message = "Mật khẩu mới không được để trống hoặc chỉ chứa khoảng trắng." });
            }

            // Bước 6: Kiểm tra độ dài tối thiểu (UTF-16 code units) và tối đa 72 byte UTF-8 (giới hạn BCrypt)
            if (request.NewPassword.Length < minPasswordLength)
            {
                return BadRequest(new { message = $"Mật khẩu mới phải có ít nhất {minPasswordLength} ký tự." });
            }

            if (Encoding.UTF8.GetByteCount(request.NewPassword) > maxPasswordUtf8Bytes)
            {
                return BadRequest(new { message = $"Mật khẩu mới không được vượt quá {maxPasswordUtf8Bytes} byte UTF-8." });
            }

            // Bước 7: Kiểm tra ConfirmPassword khớp chính xác
            if (!string.Equals(request.NewPassword, request.ConfirmPassword, StringComparison.Ordinal))
            {
                return BadRequest(new { message = "Mật khẩu xác nhận không khớp." });
            }

            // Bước 8: Kiểm tra mật khẩu mới phải khác mật khẩu hiện tại
            if (VerifyPasswordSafely(request.NewPassword, user.PasswordHash, user.UserId))
            {
                return BadRequest(new { message = "Mật khẩu mới phải khác mật khẩu hiện tại." });
            }

            // Bước 9-10: Hash mật khẩu mới và lưu database
            user.PasswordHash = BCrypt.Net.BCrypt.HashPassword(request.NewPassword);
            try
            {
                await _context.SaveChangesAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is DbUpdateException || ex is DbException)
            {
                _logger.LogError(ex, "Lỗi cơ sở dữ liệu khi đổi mật khẩu cho User {UserId}.", user.UserId);
                return StatusCode(500, new { message = "Lỗi hệ thống khi đổi mật khẩu." });
            }

            // Bước 11: Chỉ ghi audit log sau khi lưu thành công (tuyệt đối không log mật khẩu)
            _logger.LogInformation("User {UserId} changed their password successfully", user.UserId);

            return Ok(new { message = "Đổi mật khẩu thành công!" });
        }

        [Authorize]
        [HttpPost("logout")]
        public async Task<IActionResult> Logout(CancellationToken cancellationToken = default)
        {
            var authorizationHeader = Request?.Headers.Authorization.ToString();
            var tokenId = TokenIdentifierHelper.ExtractTokenId(User, authorizationHeader);
            if (string.IsNullOrWhiteSpace(tokenId))
            {
                return Unauthorized(new { message = "Phiên đăng nhập không hợp lệ." });
            }

            var userIdClaim = User?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            int? userId = int.TryParse(userIdClaim, out var parsedUserId) && parsedUserId > 0
                ? parsedUserId
                : null;

            var expiresAtUtc = TokenIdentifierHelper.ExtractExpiresAtUtc(User, authorizationHeader)
                ?? DateTime.UtcNow.AddMinutes(GetConfiguredJwtExpirationMinutes());

            try
            {
                await _tokenRevocationService.RevokeTokenAsync(tokenId, userId, expiresAtUtc, cancellationToken);
            }
            catch (Exception ex) when (ex is DbUpdateException || ex is DbException)
            {
                _logger.LogError(ex, "Lỗi cơ sở dữ liệu khi thu hồi token đăng xuất cho User {UserId}.", userId);
                return StatusCode(500, new { message = "Lỗi hệ thống khi đăng xuất." });
            }

            _logger.LogInformation("User {UserId} logged out and revoked JWT token.", userId);

            return Ok(new { message = "Đăng xuất thành công!" });
        }

        private double GetConfiguredJwtExpirationMinutes()
        {
            var expirationRaw = Environment.GetEnvironmentVariable("JWT_EXPIRATION")
                ?? _configuration["JwtSettings:ExpirationInMinutes"];
            return double.TryParse(expirationRaw, out var parsedMinutes) && parsedMinutes > 0
                ? parsedMinutes
                : 60d;
        }

        private bool VerifyPasswordSafely(string password, string? passwordHash, int userId)
        {
            if (string.IsNullOrWhiteSpace(passwordHash))
            {
                _logger.LogWarning("UserId {UserId} chưa có PasswordHash hợp lệ.", userId);
                return false;
            }

            try
            {
                return BCrypt.Net.BCrypt.Verify(password, passwordHash);
            }
            catch (Exception ex) when (ex is BCrypt.Net.SaltParseException || ex is ArgumentException)
            {
                _logger.LogWarning(ex, "Định dạng PasswordHash của UserId {UserId} không hợp lệ.", userId);
                return false;
            }
        }

        private async Task<object?> FindActiveExamSessionSafelyAsync(int userId)
        {
            try
            {
                var active = await _context.ExamResults
                    .AsNoTracking()
                    .Where(r => r.UserId == userId && r.Status == "In_Progress")
                    .OrderByDescending(r => r.StartTime)
                    .ThenByDescending(r => r.ResultId)
                    .FirstOrDefaultAsync();

                if (active == null)
                {
                    return null;
                }

                var exam = await _context.Exams
                    .AsNoTracking()
                    .Where(e => e.ExamId == active.ExamId)
                    .Select(e => new { e.Title, e.TimeLimit })
                    .FirstOrDefaultAsync();

                var serverNow = AppTimeHelper.NowVietnam();
                var examStub = exam == null ? null : new Exam { TimeLimit = exam.TimeLimit };
                if (!ExamTimingHelper.TryGetEffectiveEndAndGraceTime(active, examStub, out var effectiveEndTime, out var graceEndTime))
                {
                    return null;
                }

                if (serverNow > graceEndTime)
                {
                    return null;
                }

                var remainingSeconds = (int)Math.Max(0, Math.Floor((effectiveEndTime - serverNow).TotalSeconds));
                bool inGracePeriod = serverNow > effectiveEndTime && serverNow <= graceEndTime;

                return new
                {
                    resultId = active.ResultId,
                    examId = active.ExamId,
                    examTitle = exam?.Title,
                    exitCount = active.ExitCount,
                    remainingSeconds,
                    isReadOnly = inGracePeriod,
                    inGracePeriod
                };
            }
            catch (DbException)
            {
                return null;
            }
        }
    }
}
