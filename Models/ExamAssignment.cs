using System;
using System.ComponentModel.DataAnnotations;

namespace QuizApi.Models
{
    public class ExamAssignment
    {
        [Key]
        public int AssignmentId { get; set; }
        public int ExamId { get; set; }
        public string? Title { get; set; }
        public DateTime? OpenAt { get; set; }
        public DateTime? DueAt { get; set; }
        public bool IsActive { get; set; } = true;
        public int CreatedBy { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime? UpdatedAt { get; set; }
        public int? CancelledBy { get; set; }
        public DateTime? CancelledAt { get; set; }
    }
}
