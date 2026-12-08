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
using System.Security.Claims;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using QuizApi.Models;

namespace QuizApi.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class AuthController : ControllerBase
    {
        private readonly QuizDbContext _context;
        private readonly IConfiguration _configuration;
        private readonly ILogger<AuthController> _logger;

        public AuthController(
            QuizDbContext context,
            IConfiguration configuration,
            ILogger<AuthController> logger)
        {
            _context = context;
            _configuration = configuration;
            _logger = logger;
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

                // Tìm user theo Username trước
                var user = await _context.Users.FirstOrDefaultAsync(u => u.Username == username);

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
                        new Claim(ClaimTypes.Role, user.Role ?? "User") // Cấp role từ Database
                    }),
                    Expires = DateTime.UtcNow.AddMinutes(expirationMinutes),
                    Issuer = Environment.GetEnvironmentVariable("JWT_ISSUER") ?? _configuration["JwtSettings:Issuer"],
                    Audience = Environment.GetEnvironmentVariable("JWT_AUDIENCE") ?? _configuration["JwtSettings:Audience"],
                    SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(key), SecurityAlgorithms.HmacSha256Signature)
                };

                var token = tokenHandler.CreateToken(tokenDescriptor);
                var tokenString = tokenHandler.WriteToken(token);

                return Ok(new
                {
                    message = "Đăng nhập thành công!",
                    token = tokenString,
                    user = new { user.UserId, user.Username, user.FullName, user.Email, user.Role }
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
    }
}
