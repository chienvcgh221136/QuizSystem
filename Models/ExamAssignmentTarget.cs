using System.ComponentModel.DataAnnotations;

namespace QuizApi.Models
{
    public class ExamAssignmentTarget
    {
        [Key]
        public int TargetId { get; set; }
        public int AssignmentId { get; set; }
        public string TargetType { get; set; } = string.Empty; // Group, User
        public int? GroupId { get; set; }
        public int? UserId { get; set; }
    }
}
