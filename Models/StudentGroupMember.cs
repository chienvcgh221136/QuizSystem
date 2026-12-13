using System;
using System.ComponentModel.DataAnnotations;

namespace QuizApi.Models
{
    public class StudentGroupMember
    {
        [Key]
        public int MemberId { get; set; }
        public int GroupId { get; set; }
        public int UserId { get; set; }
        public bool IsActive { get; set; } = true;
        public int? AddedBy { get; set; }
        public DateTime AddedAt { get; set; }
        public int? RemovedBy { get; set; }
        public DateTime? RemovedAt { get; set; }
    }
}
