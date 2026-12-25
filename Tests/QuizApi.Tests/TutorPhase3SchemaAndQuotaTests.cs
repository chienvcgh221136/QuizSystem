using System;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using QuizApi.Models;
using QuizApi.Services;
using QuizApi.Services.Tutor;
using Xunit;

namespace QuizApi.Tests
{
    public class TutorPhase3SchemaAndQuotaTests
    {
        [Fact]
        public async Task Schema_PersistsTutorConversation_ChatMessageConversationIdAndFeedback_AndRejectsInvalidFeedback()
        {
            using var conn = TestSqliteSchemaHelper.CreateFullConnection();
            var options = new DbContextOptionsBuilder<QuizDbContext>().UseSqlite(conn).Options;
            await using var db = new QuizDbContext(options);

            var student = new User
            {
                Username = "phase3_schema_user",
                PasswordHash = "h",
                FullName = "Phase3 Schema",
                Role = "User",
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            };
            db.Users.Add(student);
            await db.SaveChangesAsync();

            var conv = new TutorConversation
            {
                UserId = student.UserId,
                Title = "Ôn tập Cấu trúc dữ liệu",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            db.TutorConversations.Add(conv);
            await db.SaveChangesAsync();
            Assert.True(conv.ConversationId > 0);

            var msgUp = new ChatMessage
            {
                Username = student.Username!,
                ConversationId = conv.ConversationId,
                UserMessage = "Stack khác Queue thế nào?",
                AiResponse = "Stack là LIFO, Queue là FIFO.",
                SentAt = DateTime.UtcNow,
                Feedback = 1,
                Metadata = new TutorMessageMetadata { FromCache = true }.Serialize($"tutor_chat_v6:conv_{conv.ConversationId}")
            };
            var msgDown = new ChatMessage
            {
                Username = student.Username!,
                ConversationId = conv.ConversationId,
                UserMessage = "Ví dụ Stack?",
                AiResponse = "Call stack.",
                SentAt = DateTime.UtcNow,
                Feedback = -1
            };
            var msgNull = new ChatMessage
            {
                Username = student.Username!,
                ConversationId = conv.ConversationId,
                UserMessage = "Ví dụ Queue?",
                AiResponse = "Hàng đợi in ấn.",
                SentAt = DateTime.UtcNow,
                Feedback = null
            };
            db.ChatMessages.AddRange(msgUp, msgDown, msgNull);
            await db.SaveChangesAsync();

            var loaded = await db.ChatMessages.AsNoTracking().SingleAsync(m => m.MessageId == msgUp.MessageId);
            Assert.Equal(conv.ConversationId, loaded.ConversationId);
            Assert.Equal((short)1, loaded.Feedback);

            // Giá trị Feedback ngoài (-1, 1, NULL) phải bị CHECK constraint từ chối
            db.ChatMessages.Add(new ChatMessage
            {
                Username = student.Username!,
                ConversationId = conv.ConversationId,
                UserMessage = "Invalid feedback",
                AiResponse = "Response",
                SentAt = DateTime.UtcNow,
                Feedback = 2
            });
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        }

        [Fact]
        public void TutorMessageMetadata_SerializesAndParsesFromCache_BackwardCompatible()
        {
            const string sessionPrefix = "tutor_chat_v6:conv_7";
            var meta = new TutorMessageMetadata
            {
                Status = TutorMessageMetadata.StatusComplete,
                FromCache = true
            };

            var serialized = meta.Serialize(sessionPrefix);
            Assert.StartsWith("tutor_chat_v6:conv_7|", serialized);

            var parsed = TutorMessageMetadata.ParseOrLegacy(serialized, sessionPrefix);
            Assert.True(parsed.FromCache);
            Assert.True(parsed.IsComplete);

            // JSON cũ chưa có field "cache" phải parse ra FromCache == false
            var legacy = TutorMessageMetadata.ParseOrLegacy($"{sessionPrefix}|{{\"v\":1,\"status\":\"complete\"}}", sessionPrefix);
            Assert.False(legacy.FromCache);
        }

        [Fact]
        public void UserAiDailyQuotaService_GetQuotaSnapshot_ReflectsReservedCommittedAndUnlimitedBypass()
        {
            var nowUtc = new DateTimeOffset(2026, 12, 25, 3, 0, 0, TimeSpan.Zero); // 10:00 VN
            var quota = new UserAiDailyQuotaService(
                new AiResilienceOptions { DailyQuotaEnabled = true, UserDailyLimit = 30, AdminDailyLimit = 0 },
                () => nowUtc);

            var initial = quota.GetQuotaSnapshot(userId: 42, role: "User");
            Assert.True(initial.Enabled);
            Assert.False(initial.IsUnlimitedBypass);
            Assert.Equal(30, initial.DailyLimit);
            Assert.Equal(0, initial.UsedToday);
            Assert.Equal(30, initial.Remaining);

            var r1 = quota.TryReserve(42, "User");
            Assert.True(r1.Allowed);
            var afterReserve = quota.GetQuotaSnapshot(42, "User");
            Assert.Equal(1, afterReserve.UsedToday);
            Assert.Equal(29, afterReserve.Remaining);

            Assert.True(quota.Commit(r1.Handle));
            var afterCommit = quota.GetQuotaSnapshot(42, "User");
            Assert.Equal(1, afterCommit.UsedToday);
            Assert.Equal(29, afterCommit.Remaining);

            var r2 = quota.TryReserve(42, "User");
            Assert.True(r2.Allowed);
            Assert.Equal(2, quota.GetQuotaSnapshot(42, "User").UsedToday);
            Assert.True(quota.Refund(r2.Handle));
            var afterRefund = quota.GetQuotaSnapshot(42, "User");
            Assert.Equal(1, afterRefund.UsedToday);
            Assert.Equal(29, afterRefund.Remaining);

            // Admin với AdminDailyLimit = 0 -> IsUnlimitedBypass = true
            var adminSnap = quota.GetQuotaSnapshot(userId: 1, role: "Admin");
            Assert.True(adminSnap.IsUnlimitedBypass);
        }
    }
}
