using System;
using System.ComponentModel.DataAnnotations;

namespace QuizApi.Models
{
    public class TutorConversation
    {
        [Key]
        public int ConversationId { get; set; }
        public int UserId { get; set; }
        public string Title { get; set; } = "Hội thoại mới";
        public DateTime CreatedAt { get; set; } = DateTime.Now;
        public DateTime UpdatedAt { get; set; } = DateTime.Now;
    }
}
