using System;
using System.ComponentModel.DataAnnotations;

namespace QuizApi.Models
{
    /// <summary>
    /// Tiến độ ôn tập câu hỏi làm sai / bỏ trống theo từng (UserId, QuestionId).
    /// </summary>
    public class WrongQuestionProgress
    {
        [Key]
        public int ProgressId { get; set; }
        public int UserId { get; set; }
        public int QuestionId { get; set; }
        public bool IsMastered { get; set; } = false;
        public bool IsDismissed { get; set; } = false;
        public int? LastMissedResultId { get; set; }
        public DateTime? LastMissedAt { get; set; }
        public DateTime? MasteredAt { get; set; }
        public DateTime? DismissedAt { get; set; }
        public DateTime? LastAttemptAt { get; set; }
        public int AttemptCount { get; set; } = 0;
    }
}
