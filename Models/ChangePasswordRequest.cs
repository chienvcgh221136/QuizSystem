using System.ComponentModel.DataAnnotations;

namespace QuizApi.Models
{
    public class ChangePasswordRequest
    {
        [Required(ErrorMessage = "Vui lòng nhập mật khẩu hiện tại.")]
        [MaxLength(200, ErrorMessage = "Mật khẩu hiện tại không được vượt quá 200 ký tự.")]
        public string CurrentPassword { get; set; } = string.Empty;

        [Required(ErrorMessage = "Vui lòng nhập mật khẩu mới.")]
        [MaxLength(200, ErrorMessage = "Mật khẩu mới không được vượt quá 200 ký tự.")]
        public string NewPassword { get; set; } = string.Empty;

        [Required(ErrorMessage = "Vui lòng xác nhận mật khẩu mới.")]
        [MaxLength(200, ErrorMessage = "Mật khẩu xác nhận không được vượt quá 200 ký tự.")]
        public string ConfirmPassword { get; set; } = string.Empty;
    }
}
