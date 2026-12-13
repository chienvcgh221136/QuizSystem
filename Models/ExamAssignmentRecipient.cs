using System;
using System.ComponentModel.DataAnnotations;

namespace QuizApi.Models
{
    public class ExamAssignmentRecipient
    {
        [Key]
        public int RecipientId { get; set; }
        public int AssignmentId { get; set; }
        public int UserId { get; set; }
        public string SourceType { get; set; } = string.Empty; // Group, Direct, Both
        public bool IsActive { get; set; } = true;
        public DateTime GrantedAt { get; set; }
        public DateTime? RevokedAt { get; set; }
        public string? RevokedReason { get; set; }
    }
}
