using System;
using QuizApi.Services.Tutor;
using Xunit;

namespace QuizApi.Tests
{
    public class TutorLayer1CacheTests
    {
        private static TutorCacheLookupContext PureLookup(string question) => new(
            Question: question,
            HistoryCount: 0,
            ResultId: null,
            QuestionId: null,
            QuestionOrder: null,
            HadVisionImage: false,
            IsFlashcardQuizRequest: false);

        private static TutorCacheStoreCandidate PureCandidate(
            string question,
            string answer,
            int historyCount = 0,
            int? resultId = null,
            int? questionId = null,
            int? questionOrder = null,
            bool hadVisionImage = false,
            bool isFlashcardQuizRequest = false,
            bool isComplete = true,
            string? username = "student01",
            string? fullName = "Nguyễn Ngọc Ánh") => new(
            Question: question,
            Answer: answer,
            HistoryCount: historyCount,
            ResultId: resultId,
            QuestionId: questionId,
            QuestionOrder: questionOrder,
            HadVisionImage: hadVisionImage,
            IsFlashcardQuizRequest: isFlashcardQuizRequest,
            IsComplete: isComplete,
            Username: username,
            FullName: fullName);

        [Fact]
        public void TryGet_MatchesDiacriticCaseAndPunctuationVariants_AndRejectsDifferentNumbers()
        {
            var cache = new TutorLayer1CacheService();
            const string answer = "Stack hoạt động theo nguyên tắc LIFO (vào sau ra trước), còn Queue hoạt động theo FIFO (vào trước ra trước).";

            Assert.True(cache.TryStore(PureCandidate("Phân biệt Stack và Queue là gì?", answer)));

            // Khác dấu, hoa thường, dấu câu -> HIT
            Assert.True(cache.TryGet(PureLookup("  phan biet stack va queue la gi  "), out var hit));
            Assert.Equal(answer, hit);

            // Khác con số -> KHÔNG bao giờ hit nhầm (cacSo())
            const string tcpAnswer = "Bước 1 trong bắt tay 3 bước TCP là SYN, bước 2 là SYN-ACK. Cả hai bước giúp đồng bộ số thứ tự gói tin.";
            Assert.True(cache.TryStore(PureCandidate("Phân biệt bước 1 và bước 2 trong TCP?", tcpAnswer)));
            Assert.True(cache.TryGet(PureLookup("phan biet buoc 1 va buoc 2 trong tcp"), out _));
            Assert.False(cache.TryGet(PureLookup("Phân biệt bước 1 và bước 3 trong TCP?"), out _));

            // Độ phức tạp khác bậc mũ
            const string bigOAnswer = "Độ phức tạp O(n^2) tăng bình phương theo kích thước dữ liệu, chậm hơn rất nhiều so với O(n) tuyến tính.";
            Assert.True(cache.TryStore(PureCandidate("Độ phức tạp O(n^2) khác gì O(n)?", bigOAnswer)));
            Assert.False(cache.TryGet(PureLookup("Độ phức tạp O(n^3) khác gì O(n)?"), out _));
        }

        [Fact]
        public void CanCache_RejectsAll7UnsafeConditions()
        {
            const string goodQ = "Giải thích sự khác nhau giữa INNER JOIN và LEFT JOIN trong SQL?";
            const string goodA = "INNER JOIN chỉ trả về các dòng khớp ở cả hai bảng, còn LEFT JOIN giữ lại toàn bộ dòng ở bảng bên trái kể cả khi bảng phải không khớp.";

            Assert.True(TutorLayer1CacheService.CanCache(PureCandidate(goodQ, goodA)));

            // 1. Có lịch sử hội thoại
            Assert.False(TutorLayer1CacheService.CanCache(PureCandidate(goodQ, goodA, historyCount: 1)));

            // 2. Có ngữ cảnh bài thi / câu hỏi / ảnh / flashcard
            Assert.False(TutorLayer1CacheService.CanCache(PureCandidate(goodQ, goodA, resultId: 10)));
            Assert.False(TutorLayer1CacheService.CanCache(PureCandidate(goodQ, goodA, questionId: 20)));
            Assert.False(TutorLayer1CacheService.CanCache(PureCandidate(goodQ, goodA, questionOrder: 1)));
            Assert.False(TutorLayer1CacheService.CanCache(PureCandidate(goodQ, goodA, hadVisionImage: true)));
            Assert.False(TutorLayer1CacheService.CanCache(PureCandidate(goodQ, goodA, isFlashcardQuizRequest: true)));

            // 3. Ý định cá nhân hóa / hỏi điểm / gợi ý đề thi
            Assert.False(TutorLayer1CacheService.CanLookup(PureLookup("Điểm của mình bài vừa làm thế nào?")));
            Assert.False(TutorLayer1CacheService.CanLookup(PureLookup("Gợi ý đề thi phù hợp cho mình với")));
            Assert.False(TutorLayer1CacheService.CanCache(PureCandidate("Xem lịch sử thi của mình giúp với", goodA)));

            // 4. Độ dài không hợp lệ hoặc incomplete
            Assert.False(TutorLayer1CacheService.CanCache(PureCandidate("SQL là gì", goodA))); // < 12 chars
            Assert.False(TutorLayer1CacheService.CanCache(PureCandidate(goodQ, "Ngắn quá"))); // < 40 chars
            Assert.False(TutorLayer1CacheService.CanCache(PureCandidate(goodQ, goodA, isComplete: false)));

            // 5. Chứa PII (email / SĐT có ngữ cảnh hoặc phân cách)
            Assert.False(TutorLayer1CacheService.CanCache(PureCandidate(
                "Gửi giải thích SQL qua email an.nguyen@gmail.com giúp mình", goodA)));
            Assert.False(TutorLayer1CacheService.CanCache(PureCandidate(
                goodQ, goodA + " Liên hệ sđt 0912345678 nếu cần thêm.")));

            // 6. Chứa thẻ hệ thống [CARD_EXAM|...] / [CARD_RESULT|...]
            Assert.False(TutorLayer1CacheService.CanCache(PureCandidate(
                goodQ, goodA + "\n[CARD_EXAM|5|Đề SQL cơ bản|SQL]")));
            Assert.False(TutorLayer1CacheService.CanCache(PureCandidate(
                goodQ, goodA + "\n[CARD_RESULT|9|Đề SQL|SQL]")));

            // 7. Nhắc username hoặc tên riêng Unicode của học viên ("Ánh")
            Assert.False(TutorLayer1CacheService.CanCache(PureCandidate(
                goodQ, "Chào student01, " + goodA, username: "student01", fullName: "Nguyễn Ngọc Ánh")));
            Assert.False(TutorLayer1CacheService.CanCache(PureCandidate(
                goodQ, "Chào Ánh nhé! " + goodA, username: "student01", fullName: "Nguyễn Ngọc Ánh")));
            // Không nhầm chuỗi con nằm giữa từ khác ("sánh" != "Ánh")
            Assert.True(TutorLayer1CacheService.CanCache(PureCandidate(
                goodQ, "Để so sánh hai phép nối: " + goodA, username: "student01", fullName: "Nguyễn Ngọc Ánh")));
        }

        [Fact]
        public void LruEvictionAndTtlExpiry_RespectsCapacityAndClock()
        {
            var now = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
            var cache = new TutorLayer1CacheService(maxEntries: 2, ttl: TimeSpan.FromHours(1), utcClock: () => now);

            const string a1 = "Câu trả lời số 1 đủ dài hơn bốn mươi ký tự để hợp lệ lưu vào bộ nhớ đệm tầng 1.";
            const string a2 = "Câu trả lời số 2 đủ dài hơn bốn mươi ký tự để hợp lệ lưu vào bộ nhớ đệm tầng 1.";
            const string a3 = "Câu trả lời số 3 đủ dài hơn bốn mươi ký tự để hợp lệ lưu vào bộ nhớ đệm tầng 1.";

            Assert.True(cache.TryStore(PureCandidate("Khái niệm Polymorphism trong OOP là gì?", a1)));
            Assert.True(cache.TryStore(PureCandidate("Khái niệm Encapsulation trong OOP là gì?", a2)));

            // Touch entry 1 để entry 2 thành LRU
            Assert.True(cache.TryGet(PureLookup("Khái niệm Polymorphism trong OOP là gì?"), out _));

            // Thêm entry 3 -> đẩy entry 2 (LRU), giữ entry 1 và 3
            Assert.True(cache.TryStore(PureCandidate("Khái niệm Abstraction trong OOP là gì?", a3)));
            Assert.True(cache.TryGet(PureLookup("Khái niệm Polymorphism trong OOP là gì?"), out _));
            Assert.False(cache.TryGet(PureLookup("Khái niệm Encapsulation trong OOP là gì?"), out _));
            Assert.True(cache.TryGet(PureLookup("Khái niệm Abstraction trong OOP là gì?"), out _));

            // Quá TTL 1 giờ -> tự hết hạn
            now = now.AddHours(1).AddSeconds(1);
            Assert.False(cache.TryGet(PureLookup("Khái niệm Polymorphism trong OOP là gì?"), out _));
        }

        [Fact]
        public void OperatorsAndPersonalScoreIntents_PreventCollisionsAndFalseCacheHits()
        {
            var cache = new TutorLayer1CacheService();
            const string addAnswer = "Kết quả phép cộng mười cộng năm bằng mười lăm, đây là phép toán số học cơ bản.";
            const string cppAnswer = "C++ là ngôn ngữ biên dịch đa mô hình hỗ trợ con trỏ và quản lý bộ nhớ thủ công.";

            // 1. Toán tử khác nhau (+ vs -, C++ vs C#) không bao giờ trùng khóa cache
            Assert.True(cache.TryStore(PureCandidate("Tính 10 + 5 bằng bao nhiêu?", addAnswer)));
            Assert.True(cache.TryGet(PureLookup("Tinh 10 + 5 bang bao nhieu"), out var gotAdd));
            Assert.Equal(addAnswer, gotAdd);
            Assert.False(cache.TryGet(PureLookup("Tính 10 - 5 bằng bao nhiêu?"), out _));
            Assert.False(cache.TryGet(PureLookup("Tính 10 * 5 bằng bao nhiêu?"), out _));

            Assert.True(cache.TryStore(PureCandidate("Phân biệt C++ và Java khác nhau gì?", cppAnswer)));
            Assert.True(cache.TryGet(PureLookup("phan biet c++ va java khac nhau gi"), out var gotCpp));
            Assert.Equal(cppAnswer, gotCpp);
            Assert.False(cache.TryGet(PureLookup("Phân biệt C# và Java khác nhau gì?"), out _));

            // 2. Câu hỏi điểm số / thống kê cá nhân ở lượt 0 không được vào cache (để nạp <student_memory>)
            Assert.False(TutorLayer1CacheService.CanLookup(PureLookup("Tôi được bao nhiêu điểm?")));
            Assert.False(TutorLayer1CacheService.CanLookup(PureLookup("Mình đã làm bao nhiêu bài rồi?")));
            Assert.False(TutorLayer1CacheService.CanLookup(PureLookup("Còn bao nhiêu câu chưa thuộc?")));
            Assert.False(TutorLayer1CacheService.CanLookup(PureLookup("Thống kê học tập của tôi")));
            // Nhưng câu lý thuyết chứa từ "ưu điểm / nhược điểm" vẫn được tra cache bình thường
            Assert.True(TutorLayer1CacheService.CanLookup(PureLookup("Ưu điểm và nhược điểm của Stack là gì?")));
        }
    }
}
