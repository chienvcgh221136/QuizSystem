using System.ComponentModel.DataAnnotations;

namespace QuizApi.Models
{
    public class LoginRequest
    {
        [Required(ErrorMessage = "Vui lòng nhập tên đăng nhập.")]
        [StringLength(100, ErrorMessage = "Tên đăng nhập không được vượt quá 100 ký tự.")]
        public string Username { get; set; } = string.Empty;

        [Required(ErrorMessage = "Vui lòng nhập mật khẩu.")]
        [StringLength(200, ErrorMessage = "Mật khẩu không được vượt quá 200 ký tự.")]
        public string Password { get; set; } = string.Empty;
    }
}
