using System;
using System.ComponentModel.DataAnnotations;

namespace QuizApi.Models
{
    public class ExamAssignmentRecipientHistory
    {
        [Key]
        public int HistoryId { get; set; }
        public int RecipientId { get; set; }
        public string Action { get; set; } = string.Empty; // Granted, Revoked, SourceChanged
        public string? PreviousSourceType { get; set; } // Group, Direct, Both
        public string? NewSourceType { get; set; } // Group, Direct, Both
        public string? Reason { get; set; }
        public int? ChangedBy { get; set; }
        public DateTime ChangedAt { get; set; }
    }
}
