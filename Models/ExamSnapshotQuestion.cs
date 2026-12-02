using System;

namespace QuizApi.Models
{
    /// <summary>
    /// Lưu bản chụp bất biến (immutable snapshot) của từng câu hỏi tại thời điểm người dùng bắt đầu làm bài.
    /// Không tạo khóa ngoại cứng tới QuestionBank để bảo toàn dữ liệu lịch sử nếu câu hỏi gốc bị sửa hoặc xóa.
    /// </summary>
    public class ExamSnapshotQuestion
    {
        public int SnapshotQuestionId { get; set; }
        public int ResultId { get; set; }
        public int ExamId { get; set; }
        public int QuestionId { get; set; }
        public string QuestionContent { get; set; } = string.Empty;
        public string OptionA { get; set; } = string.Empty;
        public string OptionB { get; set; } = string.Empty;
        public string? OptionC { get; set; }
        public string? OptionD { get; set; }
        public string CorrectOption { get; set; } = "A";
        public int QuestionOrder { get; set; }
        public string? ImageUrl { get; set; }
        public string? Explanation { get; set; }
        public int SnapshotVersion { get; set; } = 1;
        public DateTime CreatedAt { get; set; } = DateTime.Now;
    }
}
