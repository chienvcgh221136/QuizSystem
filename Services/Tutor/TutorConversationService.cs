using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using QuizApi.Controllers;
using QuizApi.Models;

namespace QuizApi.Services.Tutor
{
    public sealed record TutorConversationListItemDto(
        int ConversationId,
        string Title,
        DateTime CreatedAt,
        DateTime UpdatedAt,
        int MessageCount,
        string? LastPreview,
        string? ActiveRunId);

    public sealed record TutorConversationMessageDto(
        int MessageId,
        string UserMessage,
        string AiResponse,
        DateTime SentAt,
        string Status,
        string? Reason,
        int Revision,
        bool CanContinue,
        int ContinueCount,
        int MaxContinueCount,
        short? Feedback,
        bool FromCache);

    /// <summary>
    /// Quản lý đa hội thoại Gia sư AI bền vững theo UserId (bỏ khóa JWT jti),
    /// tự tiếp quản dữ liệu legacy tutor_chat_v6* mà không đụng tin nhắn Admin,
    /// và quản lý đánh giá Thích/Không thích (1 / -1 / null) chống IDOR.
    /// </summary>
    public sealed class TutorConversationService
    {
        public const int MaxConversationsPerUser = 100;
        public const int MaxTitleLength = 160;
        public const int AutoTitleMaxChars = 60;
        public const string DefaultConversationTitle = "Hội thoại mới";
        public const string LegacyAdoptedTitleFallback = "Hội thoại trước đó";

        public const string ConversationNotFoundCode = "CONVERSATION_NOT_FOUND";
        public const string ConversationLimitReachedCode = "CONVERSATION_LIMIT_REACHED";
        public const string InvalidTitleCode = "INVALID_TITLE";

        private static readonly Regex CollapseWhitespaceRegex = new(@"\s+", RegexOptions.Compiled);

        private readonly QuizDbContext _context;

        public TutorConversationService(QuizDbContext context)
        {
            _context = context;
        }

        public static string BuildSessionPrefix(int conversationId)
            => $"{ChatbotController.TutorChatMetadata}:conv_{conversationId}";

        public static string BuildAutoTitle(string? firstUserMessage)
        {
            if (string.IsNullOrWhiteSpace(firstUserMessage))
            {
                return DefaultConversationTitle;
            }

            var collapsed = CollapseWhitespaceRegex.Replace(firstUserMessage.Trim(), " ");
            if (collapsed.Length <= AutoTitleMaxChars)
            {
                return collapsed;
            }

            return collapsed.Substring(0, AutoTitleMaxChars - 3).TrimEnd() + "...";
        }

        public static string NormalizeTitleInput(string? rawTitle)
        {
            if (string.IsNullOrWhiteSpace(rawTitle))
            {
                return string.Empty;
            }

            var collapsed = CollapseWhitespaceRegex.Replace(rawTitle.Trim(), " ");
            return collapsed.Length > MaxTitleLength
                ? collapsed.Substring(0, MaxTitleLength).TrimEnd()
                : collapsed;
        }

        /// <summary>
        /// Tiếp quản idempotent toàn bộ dòng ChatMessages legacy của Tutor (ConversationId == null
        /// và Metadata có tiền tố tutor_chat_v6) sang 1 TutorConversation thuộc UserId.
        /// Tuyệt đối không chạm vào các dòng Admin Chatbot.
        /// </summary>
        public async Task<int> EnsureLegacyMigratedAsync(
            int userId,
            string username,
            CancellationToken ct = default)
        {
            if (userId <= 0 || string.IsNullOrWhiteSpace(username))
            {
                return 0;
            }

            const string tutorBase = ChatbotController.TutorChatMetadata;
            const string tutorPipe = ChatbotController.TutorChatMetadata + "|";
            const string tutorColon = ChatbotController.TutorChatMetadata + ":";

            var legacyRows = await _context.ChatMessages
                .Where(m => m.Username == username
                            && m.ConversationId == null
                            && m.Metadata != null
                            && (m.Metadata == tutorBase
                                || m.Metadata.StartsWith(tutorPipe)
                                || m.Metadata.StartsWith(tutorColon)))
                .OrderBy(m => m.SentAt)
                .ThenBy(m => m.MessageId)
                .ToListAsync(ct);

            if (legacyRows.Count == 0)
            {
                return 0;
            }

            var targetConv = await _context.TutorConversations
                .Where(c => c.UserId == userId)
                .OrderByDescending(c => c.UpdatedAt)
                .ThenByDescending(c => c.ConversationId)
                .FirstOrDefaultAsync(ct);

            if (targetConv == null)
            {
                var firstUserMsg = legacyRows
                    .Select(r => r.UserMessage)
                    .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
                var title = !string.IsNullOrWhiteSpace(firstUserMsg)
                    ? BuildAutoTitle(firstUserMsg)
                    : LegacyAdoptedTitleFallback;

                var createdAt = legacyRows.Min(r => r.SentAt);
                var updatedAt = legacyRows.Max(r => r.SentAt);

                targetConv = new TutorConversation
                {
                    UserId = userId,
                    Title = title,
                    CreatedAt = createdAt,
                    UpdatedAt = updatedAt
                };
                _context.TutorConversations.Add(targetConv);
                await _context.SaveChangesAsync(ct);
            }

            var sessionPrefix = BuildSessionPrefix(targetConv.ConversationId);
            foreach (var row in legacyRows)
            {
                row.ConversationId = targetConv.ConversationId;
                row.Metadata = RewriteMetadataPrefix(row.Metadata, sessionPrefix);
            }

            var latestLegacyTime = legacyRows.Max(r => r.SentAt);
            if (latestLegacyTime > targetConv.UpdatedAt)
            {
                targetConv.UpdatedAt = latestLegacyTime;
            }

            await _context.SaveChangesAsync(ct);
            return legacyRows.Count;
        }

        public async Task<List<TutorConversationListItemDto>> ListConversationsAsync(
            int userId,
            string username,
            Func<int, string?>? activeRunIdLookup = null,
            CancellationToken ct = default)
        {
            await EnsureLegacyMigratedAsync(userId, username, ct);

            var conversations = await _context.TutorConversations
                .AsNoTracking()
                .Where(c => c.UserId == userId)
                .OrderByDescending(c => c.UpdatedAt)
                .ThenByDescending(c => c.ConversationId)
                .ToListAsync(ct);

            if (conversations.Count == 0)
            {
                return new List<TutorConversationListItemDto>();
            }

            var convIds = conversations.Select(c => c.ConversationId).ToList();
            var rawMessages = await _context.ChatMessages
                .AsNoTracking()
                .Where(m => m.ConversationId.HasValue && convIds.Contains(m.ConversationId.Value))
                .OrderByDescending(m => m.SentAt)
                .ThenByDescending(m => m.MessageId)
                .Select(m => new { m.ConversationId, m.UserMessage, m.Metadata })
                .ToListAsync(ct);

            var statsByConv = new Dictionary<int, (int Count, string? LastPreview)>();
            foreach (var msg in rawMessages)
            {
                if (!msg.ConversationId.HasValue) continue;
                var cid = msg.ConversationId.Value;
                var meta = TutorMessageMetadata.ParseOrLegacy(msg.Metadata, BuildSessionPrefix(cid));
                if (meta.IsBlocked) continue;

                if (!statsByConv.TryGetValue(cid, out var cur))
                {
                    var preview = BuildPreview(msg.UserMessage);
                    statsByConv[cid] = (1, preview);
                }
                else
                {
                    statsByConv[cid] = (cur.Count + 1, cur.LastPreview);
                }
            }

            return conversations.Select(c =>
            {
                statsByConv.TryGetValue(c.ConversationId, out var stat);
                return new TutorConversationListItemDto(
                    c.ConversationId,
                    c.Title,
                    c.CreatedAt,
                    c.UpdatedAt,
                    stat.Count,
                    stat.LastPreview,
                    activeRunIdLookup?.Invoke(c.ConversationId));
            }).ToList();
        }

        public async Task<(TutorConversation? Conversation, string? ErrorCode, string? ErrorMessage)> CreateConversationAsync(
            int userId,
            string? title,
            CancellationToken ct = default)
        {
            int count = await _context.TutorConversations
                .AsNoTracking()
                .CountAsync(c => c.UserId == userId, ct);

            if (count >= MaxConversationsPerUser)
            {
                return (null, ConversationLimitReachedCode,
                    $"Bạn đã đạt giới hạn tối đa {MaxConversationsPerUser} cuộc trò chuyện Gia sư AI. Vui lòng xóa bớt hội thoại cũ trước khi tạo mới.");
            }

            var normalizedTitle = NormalizeTitleInput(title);
            if (string.IsNullOrEmpty(normalizedTitle))
            {
                normalizedTitle = DefaultConversationTitle;
            }

            var now = DateTime.UtcNow;
            var conv = new TutorConversation
            {
                UserId = userId,
                Title = normalizedTitle,
                CreatedAt = now,
                UpdatedAt = now
            };

            _context.TutorConversations.Add(conv);
            await _context.SaveChangesAsync(ct);
            return (conv, null, null);
        }

        public Task<TutorConversation?> GetOwnedConversationAsync(
            int userId,
            int conversationId,
            CancellationToken ct = default)
        {
            if (userId <= 0 || conversationId <= 0)
            {
                return Task.FromResult<TutorConversation?>(null);
            }

            return _context.TutorConversations
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.ConversationId == conversationId && c.UserId == userId, ct);
        }

        public async Task<(TutorConversation? Conversation, string? ErrorCode, string? ErrorMessage)> RenameConversationAsync(
            int userId,
            int conversationId,
            string? newTitle,
            CancellationToken ct = default)
        {
            var normalized = NormalizeTitleInput(newTitle);
            if (string.IsNullOrEmpty(normalized))
            {
                return (null, InvalidTitleCode, "Tiêu đề hội thoại không được để trống.");
            }

            var conv = await _context.TutorConversations
                .FirstOrDefaultAsync(c => c.ConversationId == conversationId && c.UserId == userId, ct);

            if (conv == null)
            {
                return (null, ConversationNotFoundCode, "Không tìm thấy cuộc trò chuyện.");
            }

            conv.Title = normalized;
            conv.UpdatedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync(ct);
            return (conv, null, null);
        }

        public async Task<bool> DeleteConversationAsync(
            int userId,
            int conversationId,
            Func<int, Task>? onBeforeDeleteAsync = null,
            CancellationToken ct = default)
        {
            var conv = await _context.TutorConversations
                .FirstOrDefaultAsync(c => c.ConversationId == conversationId && c.UserId == userId, ct);

            if (conv == null)
            {
                return false;
            }

            if (onBeforeDeleteAsync != null)
            {
                await onBeforeDeleteAsync(conversationId);
            }

            var useTx = _context.Database.IsRelational() && _context.Database.CurrentTransaction == null;
            await using var tx = useTx ? await _context.Database.BeginTransactionAsync(ct) : null;

            var childMessages = await _context.ChatMessages
                .Where(m => m.ConversationId == conversationId)
                .ToListAsync(ct);

            if (childMessages.Count > 0)
            {
                _context.ChatMessages.RemoveRange(childMessages);
            }

            _context.TutorConversations.Remove(conv);
            await _context.SaveChangesAsync(ct);

            if (tx != null)
            {
                await tx.CommitAsync(ct);
            }

            return true;
        }

        public async Task<int> DeleteAllTutorConversationsAsync(
            int userId,
            string username,
            Func<int, Task>? onBeforeDeleteAsync = null,
            CancellationToken ct = default)
        {
            await EnsureLegacyMigratedAsync(userId, username, ct);

            var conversations = await _context.TutorConversations
                .Where(c => c.UserId == userId)
                .ToListAsync(ct);

            if (conversations.Count == 0)
            {
                return 0;
            }

            var convIds = conversations.Select(c => c.ConversationId).ToList();
            if (onBeforeDeleteAsync != null)
            {
                foreach (var cid in convIds)
                {
                    await onBeforeDeleteAsync(cid);
                }
            }

            var useTx = _context.Database.IsRelational() && _context.Database.CurrentTransaction == null;
            await using var tx = useTx ? await _context.Database.BeginTransactionAsync(ct) : null;

            var messages = await _context.ChatMessages
                .Where(m => m.ConversationId.HasValue && convIds.Contains(m.ConversationId.Value))
                .ToListAsync(ct);

            if (messages.Count > 0)
            {
                _context.ChatMessages.RemoveRange(messages);
            }

            _context.TutorConversations.RemoveRange(conversations);
            await _context.SaveChangesAsync(ct);

            if (tx != null)
            {
                await tx.CommitAsync(ct);
            }

            return conversations.Count;
        }

        public async Task<TutorConversation?> ResolveDefaultConversationForReadAsync(
            int userId,
            string username,
            CancellationToken ct = default)
        {
            await EnsureLegacyMigratedAsync(userId, username, ct);

            return await _context.TutorConversations
                .AsNoTracking()
                .Where(c => c.UserId == userId)
                .OrderByDescending(c => c.UpdatedAt)
                .ThenByDescending(c => c.ConversationId)
                .FirstOrDefaultAsync(ct);
        }

        public async Task<(TutorConversation? Conversation, string? ErrorCode, string? ErrorMessage)> ResolveOrCreateConversationForSendAsync(
            int userId,
            string username,
            int? requestedConversationId,
            string firstUserMessage,
            CancellationToken ct = default)
        {
            if (requestedConversationId.HasValue)
            {
                if (requestedConversationId.Value <= 0)
                {
                    return (null, ConversationNotFoundCode, "Không tìm thấy cuộc trò chuyện.");
                }

                var owned = await GetOwnedConversationAsync(userId, requestedConversationId.Value, ct);
                if (owned == null)
                {
                    return (null, ConversationNotFoundCode, "Không tìm thấy cuộc trò chuyện.");
                }

                return (owned, null, null);
            }

            await EnsureLegacyMigratedAsync(userId, username, ct);

            var latest = await _context.TutorConversations
                .AsNoTracking()
                .Where(c => c.UserId == userId)
                .OrderByDescending(c => c.UpdatedAt)
                .ThenByDescending(c => c.ConversationId)
                .FirstOrDefaultAsync(ct);

            if (latest != null)
            {
                return (latest, null, null);
            }

            return await CreateConversationAsync(userId, BuildAutoTitle(firstUserMessage), ct);
        }

        public async Task<List<TutorConversationMessageDto>?> GetMessagesAsync(
            int userId,
            int conversationId,
            CancellationToken ct = default)
        {
            var conv = await GetOwnedConversationAsync(userId, conversationId, ct);
            if (conv == null)
            {
                return null;
            }

            var sessionPrefix = BuildSessionPrefix(conversationId);
            var rows = await _context.ChatMessages
                .AsNoTracking()
                .Where(m => m.ConversationId == conversationId)
                .OrderBy(m => m.SentAt)
                .ThenBy(m => m.MessageId)
                .Select(m => new { m.MessageId, m.UserMessage, m.AiResponse, m.SentAt, m.Metadata, m.Feedback })
                .ToListAsync(ct);

            var result = new List<TutorConversationMessageDto>(rows.Count);
            foreach (var row in rows)
            {
                var meta = TutorMessageMetadata.ParseOrLegacy(row.Metadata, sessionPrefix);
                if (meta.IsBlocked) continue;

                result.Add(new TutorConversationMessageDto(
                    row.MessageId,
                    row.UserMessage,
                    row.AiResponse,
                    row.SentAt,
                    meta.Status,
                    meta.Reason,
                    meta.Revision,
                    meta.CanContinue(),
                    meta.SuccessContinueCount,
                    TutorMessageMetadata.MaxContinueSuccessCount,
                    row.Feedback,
                    meta.FromCache));
            }

            return result;
        }

        public async Task<bool> ConversationExistsAsync(int conversationId, CancellationToken ct = default)
        {
            if (conversationId <= 0) return false;
            return await _context.TutorConversations
                .AsNoTracking()
                .AnyAsync(c => c.ConversationId == conversationId, ct);
        }

        public async Task<(bool Updated, string? EffectiveTitle)> TouchConversationAfterMessageAsync(
            int conversationId,
            string? firstUserMessageIfDefault,
            DateTime messageTime,
            CancellationToken ct = default)
        {
            var conv = await _context.TutorConversations
                .FirstOrDefaultAsync(c => c.ConversationId == conversationId, ct);

            if (conv == null)
            {
                return (false, null);
            }

            if (string.Equals(conv.Title, DefaultConversationTitle, StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(firstUserMessageIfDefault))
            {
                conv.Title = BuildAutoTitle(firstUserMessageIfDefault);
            }

            if (messageTime > conv.UpdatedAt)
            {
                conv.UpdatedAt = messageTime;
            }
            else
            {
                conv.UpdatedAt = DateTime.UtcNow;
            }

            await _context.SaveChangesAsync(ct);
            return (true, conv.Title);
        }

        public async Task<(bool Found, bool InvalidValue, short? Feedback)> SetMessageFeedbackAsync(
            int userId,
            string username,
            int messageId,
            short? feedback,
            CancellationToken ct = default)
        {
            if (feedback.HasValue && feedback.Value != 1 && feedback.Value != -1)
            {
                return (false, true, null);
            }

            if (messageId <= 0 || userId <= 0)
            {
                return (false, false, null);
            }

            var message = await _context.ChatMessages
                .FirstOrDefaultAsync(m => m.MessageId == messageId, ct);

            if (message == null)
            {
                return (false, false, null);
            }

            bool isOwner;
            if (message.ConversationId.HasValue)
            {
                isOwner = await _context.TutorConversations
                    .AsNoTracking()
                    .AnyAsync(c => c.ConversationId == message.ConversationId.Value && c.UserId == userId, ct);
            }
            else
            {
                isOwner = string.Equals(message.Username, username, StringComparison.OrdinalIgnoreCase)
                          && message.Metadata != null
                          && message.Metadata.StartsWith(ChatbotController.TutorChatMetadata, StringComparison.Ordinal);
            }

            if (!isOwner)
            {
                return (false, false, null);
            }

            message.Feedback = feedback;
            await _context.SaveChangesAsync(ct);
            return (true, false, message.Feedback);
        }

        private static string RewriteMetadataPrefix(string? existingMetadata, string newSessionPrefix)
        {
            if (string.IsNullOrWhiteSpace(existingMetadata))
            {
                return newSessionPrefix;
            }

            int pipeIdx = existingMetadata.IndexOf('|');
            if (pipeIdx < 0)
            {
                return newSessionPrefix;
            }

            return newSessionPrefix + existingMetadata.Substring(pipeIdx);
        }

        private static string? BuildPreview(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            var collapsed = CollapseWhitespaceRegex.Replace(text.Trim(), " ");
            return collapsed.Length <= 80 ? collapsed : collapsed.Substring(0, 77).TrimEnd() + "...";
        }
    }
}
