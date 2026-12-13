using System;
using System.ComponentModel.DataAnnotations;

namespace QuizApi.Models
{
    public class ExamResultAssignmentLink
    {
        [Key]
        public int LinkId { get; set; }
        public int ResultId { get; set; }
        public int AssignmentId { get; set; }
        public DateTime CreatedAt { get; set; }
    }
}
