using System;
using System.ComponentModel.DataAnnotations;

namespace QuizApi.Models
{
    public class ExamResult
    {
        [Key]
        public int ResultId { get; set; }
        public int ExamId { get; set; }
        public int UserId { get; set; }
        public DateTime? StartTime { get; set; }
        public DateTime? SubmitTime { get; set; }
        public double? Score { get; set; }
        public string? Status { get; set; } // In_Progress, Submitted, Expired
        public int SnapshotVersion { get; set; } = 0;
        public string? ScoringVersion { get; set; }
        public int? TotalQuestions { get; set; }
        public int? CorrectAnswers { get; set; }
        public decimal? Percentage { get; set; }
        public int? TimeLimitMinutes { get; set; }
        public int ExitCount { get; set; } = 0;
        public int? AssignmentId { get; set; }
        public DateTime? EffectiveDeadline { get; set; }
    }
}
