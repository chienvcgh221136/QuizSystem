using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using QuizApi.Controllers;
using QuizApi.Models;
using QuizApi.Services.Tutor;
using Xunit;

namespace QuizApi.Tests
{
    public class TutorConversationServiceTests
    {
        private static (Microsoft.Data.Sqlite.SqliteConnection Conn, QuizDbContext Db) CreateDb()
        {
            var conn = TestSqliteSchemaHelper.CreateFullConnection();
            var options = new DbContextOptionsBuilder<QuizDbContext>().UseSqlite(conn).Options;
            return (conn, new QuizDbContext(options));
        }

        [Fact]
        public async Task CreateRenameListDelete_EnforcesOwnershipAnd100ConversationLimit()
        {
            using var conn = CreateDb().Conn;
            var options = new DbContextOptionsBuilder<QuizDbContext>().UseSqlite(conn).Options;
            await using var db = new QuizDbContext(options);

            var userA = new User { Username = "conv_a", PasswordHash = "h", FullName = "A", Role = "User", IsActive = true, CreatedAt = DateTime.UtcNow };
            var userB = new User { Username = "conv_b", PasswordHash = "h", FullName = "B", Role = "User", IsActive = true, CreatedAt = DateTime.UtcNow };
            db.Users.AddRange(userA, userB);
            await db.SaveChangesAsync();

            var svc = new TutorConversationService(db);
            var (convA, errCode, _) = await svc.CreateConversationAsync(userA.UserId, "Học C# LINQ");
            Assert.NotNull(convA);
            Assert.Null(errCode);
            Assert.Equal("Học C# LINQ", convA!.Title);

            // User B không thể đọc, đổi tên hoặc xóa hội thoại của User A (anti-IDOR)
            Assert.Null(await svc.GetOwnedConversationAsync(userB.UserId, convA.ConversationId));
            var (renamedByB, renameErrB, _) = await svc.RenameConversationAsync(userB.UserId, convA.ConversationId, "Hack");
            Assert.Null(renamedByB);
            Assert.Equal(TutorConversationService.ConversationNotFoundCode, renameErrB);
            Assert.False(await svc.DeleteConversationAsync(userB.UserId, convA.ConversationId));

            // User A đổi tên thành công
            var (renamedByA, renameErrA, _) = await svc.RenameConversationAsync(userA.UserId, convA.ConversationId, "Ôn tập LINQ nâng cao");
            Assert.NotNull(renamedByA);
            Assert.Null(renameErrA);
            Assert.Equal("Ôn tập LINQ nâng cao", renamedByA!.Title);

            // Tạo đủ 100 hội thoại cho User A -> hội thoại thứ 101 bị chặn
            for (int i = 1; i < TutorConversationService.MaxConversationsPerUser; i++)
            {
                db.TutorConversations.Add(new TutorConversation
                {
                    UserId = userA.UserId,
                    Title = $"Conv {i}",
                    CreatedAt = DateTime.UtcNow.AddMinutes(-i),
                    UpdatedAt = DateTime.UtcNow.AddMinutes(-i)
                });
            }
            await db.SaveChangesAsync();

            var (overflow, overflowCode, _) = await svc.CreateConversationAsync(userA.UserId, "Thứ 101");
            Assert.Null(overflow);
            Assert.Equal(TutorConversationService.ConversationLimitReachedCode, overflowCode);

            // User A xóa convA kèm callback hủy live run
            int? canceledConvId = null;
            var deleted = await svc.DeleteConversationAsync(
                userA.UserId,
                convA.ConversationId,
                onBeforeDeleteAsync: id =>
                {
                    canceledConvId = id;
                    return Task.CompletedTask;
                });
            Assert.True(deleted);
            Assert.Equal(convA.ConversationId, canceledConvId);
            Assert.Null(await svc.GetOwnedConversationAsync(userA.UserId, convA.ConversationId));
        }

        [Fact]
        public async Task EnsureLegacyMigrated_AdoptsTutorChatV6RowsAcrossOldJtis_AndNeverTouchesAdminMessages()
        {
            using var conn = CreateDb().Conn;
            var options = new DbContextOptionsBuilder<QuizDbContext>().UseSqlite(conn).Options;
            await using var db = new QuizDbContext(options);

            var user = new User { Username = "legacy_user", PasswordHash = "h", FullName = "Legacy", Role = "Admin", IsActive = true, CreatedAt = DateTime.UtcNow };
            db.Users.Add(user);
            await db.SaveChangesAsync();

            var t1 = DateTime.UtcNow.AddMinutes(-30);
            var t2 = DateTime.UtcNow.AddMinutes(-20);
            var t3 = DateTime.UtcNow.AddMinutes(-10);

            db.ChatMessages.AddRange(
                new ChatMessage { Username = user.Username!, UserMessage = "Câu hỏi đầu tiên về đệ quy", AiResponse = "Đệ quy là...", SentAt = t1, Metadata = ChatbotController.TutorChatMetadata },
                new ChatMessage { Username = user.Username!, UserMessage = "Câu phiên jti 1", AiResponse = "Trả lời jti 1", SentAt = t2, Metadata = $"{ChatbotController.TutorChatMetadata}:jti-1|{{\"v\":1,\"status\":\"complete\"}}" },
                new ChatMessage { Username = user.Username!, UserMessage = "Câu phiên jti 2", AiResponse = "Trả lời jti 2", SentAt = t3, Metadata = $"{ChatbotController.TutorChatMetadata}:jti-2|{{\"v\":1,\"status\":\"incomplete\",\"reason\":\"length\"}}" },
                new ChatMessage { Username = user.Username!, UserMessage = "Tạo đề SQL 10 câu", AiResponse = "Đã tạo bản thảo", SentAt = t3, Metadata = "{\"schemaVersion\":2,\"draftId\":\"d1\"}" }
            );
            await db.SaveChangesAsync();

            var svc = new TutorConversationService(db);
            int adopted = await svc.EnsureLegacyMigratedAsync(user.UserId, user.Username!);
            Assert.Equal(3, adopted);

            // Idempotent trên lần gọi thứ 2
            Assert.Equal(0, await svc.EnsureLegacyMigratedAsync(user.UserId, user.Username!));

            var conv = await db.TutorConversations.SingleAsync(c => c.UserId == user.UserId);
            Assert.Equal("Câu hỏi đầu tiên về đệ quy", conv.Title);

            var tutorRows = await db.ChatMessages.Where(m => m.ConversationId == conv.ConversationId).OrderBy(m => m.SentAt).ToListAsync();
            Assert.Equal(3, tutorRows.Count);
            var expectedPrefix = TutorConversationService.BuildSessionPrefix(conv.ConversationId);
            Assert.All(tutorRows, m => Assert.True(TutorMessageMetadata.IsInSession(m.Metadata, expectedPrefix)));

            // Tin nhắn Admin hoàn toàn không bị đụng vào và vẫn tách biệt khỏi tiền tố tutor_chat_v6
            var adminRow = await db.ChatMessages.SingleAsync(m => m.UserMessage == "Tạo đề SQL 10 câu");
            Assert.Null(adminRow.ConversationId);
            Assert.Equal("{\"schemaVersion\":2,\"draftId\":\"d1\"}", adminRow.Metadata);
        }

        [Fact]
        public async Task AdminUsingTutor_RowsKeepTutorChatV6Prefix_ExcludedByAdminFilter()
        {
            using var conn = CreateDb().Conn;
            var options = new DbContextOptionsBuilder<QuizDbContext>().UseSqlite(conn).Options;
            await using var db = new QuizDbContext(options);

            var admin = new User { Username = "admin_tutor", PasswordHash = "h", FullName = "Admin", Role = "Admin", IsActive = true, CreatedAt = DateTime.UtcNow };
            db.Users.Add(admin);
            await db.SaveChangesAsync();

            var svc = new TutorConversationService(db);
            var (conv, _, _) = await svc.CreateConversationAsync(admin.UserId, "Admin test tutor");
            var prefix = TutorConversationService.BuildSessionPrefix(conv!.ConversationId);
            var meta = new TutorMessageMetadata { Status = TutorMessageMetadata.StatusComplete }.Serialize(prefix);

            db.ChatMessages.Add(new ChatMessage
            {
                Username = admin.Username!,
                ConversationId = conv.ConversationId,
                UserMessage = "Hỏi thử gia sư",
                AiResponse = "Trả lời gia sư",
                SentAt = DateTime.UtcNow,
                Metadata = meta
            });
            await db.SaveChangesAsync();

            // Bộ lọc cô lập Admin Chatbot: !m.Metadata.StartsWith("tutor_chat_v6")
            var adminVisible = await db.ChatMessages
                .Where(m => m.Username == admin.Username && (m.Metadata == null || !m.Metadata.StartsWith(ChatbotController.TutorChatMetadata)))
                .ToListAsync();
            Assert.Empty(adminVisible);
        }

        [Fact]
        public async Task GetMessages_HidesBlocked_PreservesIncompleteFeedbackAndFromCache_AndSetFeedbackEnforcesOwnership()
        {
            using var conn = CreateDb().Conn;
            var options = new DbContextOptionsBuilder<QuizDbContext>().UseSqlite(conn).Options;
            await using var db = new QuizDbContext(options);

            var userA = new User { Username = "msg_a", PasswordHash = "h", FullName = "A", Role = "User", IsActive = true, CreatedAt = DateTime.UtcNow };
            var userB = new User { Username = "msg_b", PasswordHash = "h", FullName = "B", Role = "User", IsActive = true, CreatedAt = DateTime.UtcNow };
            db.Users.AddRange(userA, userB);
            await db.SaveChangesAsync();

            var svc = new TutorConversationService(db);
            var (conv, _, _) = await svc.CreateConversationAsync(userA.UserId, "Toán");
            var prefix = TutorConversationService.BuildSessionPrefix(conv!.ConversationId);

            var mCached = new ChatMessage
            {
                Username = userA.Username!,
                ConversationId = conv.ConversationId,
                UserMessage = "Định lý Pythagoras là gì?",
                AiResponse = "Trong tam giác vuông...",
                SentAt = DateTime.UtcNow.AddMinutes(-3),
                Feedback = 1,
                Metadata = new TutorMessageMetadata { Status = TutorMessageMetadata.StatusComplete, FromCache = true }.Serialize(prefix)
            };
            var mIncomplete = new ChatMessage
            {
                Username = userA.Username!,
                ConversationId = conv.ConversationId,
                UserMessage = "Chứng minh giúp mình",
                AiResponse = "Bước 1...",
                SentAt = DateTime.UtcNow.AddMinutes(-2),
                Metadata = new TutorMessageMetadata { Status = TutorMessageMetadata.StatusIncomplete, Reason = TutorMessageMetadata.ReasonLength, Revision = 2 }.Serialize(prefix)
            };
            var mBlocked = new ChatMessage
            {
                Username = userA.Username!,
                ConversationId = conv.ConversationId,
                UserMessage = "Bị chặn",
                AiResponse = "Bị chặn",
                SentAt = DateTime.UtcNow.AddMinutes(-1),
                Metadata = new TutorMessageMetadata { Status = TutorMessageMetadata.StatusComplete, IsBlocked = true }.Serialize(prefix)
            };
            db.ChatMessages.AddRange(mCached, mIncomplete, mBlocked);
            await db.SaveChangesAsync();

            var msgs = await svc.GetMessagesAsync(userA.UserId, conv.ConversationId);
            Assert.NotNull(msgs);
            Assert.Equal(2, msgs!.Count);
            Assert.True(msgs[0].FromCache);
            Assert.Equal((short)1, msgs[0].Feedback);
            Assert.Equal("incomplete", msgs[1].Status);
            Assert.True(msgs[1].CanContinue);

            // User B không thể chấm feedback tin nhắn của User A
            var (foundB, _, _) = await svc.SetMessageFeedbackAsync(userB.UserId, userB.Username!, mCached.MessageId, -1);
            Assert.False(foundB);

            // Giá trị không hợp lệ (2) bị từ chối
            var (foundInv, invalidVal, _) = await svc.SetMessageFeedbackAsync(userA.UserId, userA.Username!, mCached.MessageId, 2);
            Assert.True(invalidVal);
            Assert.False(foundInv);

            // User A đổi sang -1 rồi bỏ chọn (null)
            var (foundA1, invA1, valA1) = await svc.SetMessageFeedbackAsync(userA.UserId, userA.Username!, mCached.MessageId, -1);
            Assert.True(foundA1);
            Assert.False(invA1);
            Assert.Equal((short)-1, valA1);

            var (foundA2, invA2, valA2) = await svc.SetMessageFeedbackAsync(userA.UserId, userA.Username!, mCached.MessageId, null);
            Assert.True(foundA2);
            Assert.False(invA2);
            Assert.Null(valA2);
        }
    }
}
