using System;

namespace QuizApi.Models
{
    public class RevokedToken
    {
        public int Id { get; set; }
        public string Jti { get; set; } = string.Empty;
        public int? UserId { get; set; }
        public DateTime RevokedAtUtc { get; set; }
        public DateTime ExpiresAtUtc { get; set; }
    }
}
