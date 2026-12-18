using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using QuizApi.Models;

namespace QuizApi.Services.ExamAssistant
{
    public sealed class DraftLockHandle : IAsyncDisposable
    {
        private readonly SemaphoreSlim? _semaphore;
        private int _disposed;

        public bool Acquired { get; }
        public string LockName { get; }

        public DraftLockHandle(string lockName, bool acquired, SemaphoreSlim? semaphore = null)
        {
            LockName = lockName;
            Acquired = acquired;
            _semaphore = semaphore;
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0 && Acquired && _semaphore != null)
            {
                _semaphore.Release();
            }
            return ValueTask.CompletedTask;
        }
    }

    public sealed class DraftLinkOperationResult
    {
        public bool Success { get; set; }
        public bool IsConflict { get; set; }
        public string? ErrorMessage { get; set; }
        public DraftMetadataV2? LatestDraft { get; set; }
    }

    public sealed class DraftLockAndLinkService
    {
        private const string TutorChatMetadataPrefix = "tutor_chat_v6";
        private const int DefaultLockTimeoutMs = 5000;

        private static readonly ConcurrentDictionary<string, SemaphoreSlim> InProcessLocks = new(StringComparer.OrdinalIgnoreCase);

        public static readonly JsonSerializerOptions MetadataJsonOptions = new()
        {
            Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
            PropertyNameCaseInsensitive = true
        };

        public static string BuildLockName(string username, string draftId)
        {
            var safeUser = (username ?? "admin").Trim().ToLowerInvariant();
            var safeDraft = (draftId ?? string.Empty).Trim().ToLowerInvariant();
            var raw = $"quizchat_draft_{safeUser}_{safeDraft}";
            return raw.Length > 250 ? raw.Substring(0, 250) : raw;
        }

        public static async Task<DraftLockHandle> AcquireLockAsync(
            QuizDbContext context,
            IDbContextTransaction transaction,
            string username,
            string draftId,
            int timeoutMs = DefaultLockTimeoutMs,
            CancellationToken cancellationToken = default)
        {
            var lockName = BuildLockName(username, draftId);

            if (context.Database.IsSqlServer())
            {
                var dbConn = context.Database.GetDbConnection();
                await using var cmd = dbConn.CreateCommand();
                cmd.Transaction = transaction.GetDbTransaction();
                cmd.CommandText = @"
                    DECLARE @res INT;
                    EXEC @res = sp_getapplock
                        @Resource = @LockResource,
                        @LockMode = N'Exclusive',
                        @LockOwner = N'Transaction',
                        @LockTimeout = @LockTimeoutMs;
                    SELECT @res;";

                var resParam = cmd.CreateParameter();
                resParam.ParameterName = "@LockResource";
                resParam.Value = lockName;
                cmd.Parameters.Add(resParam);

                var timeoutParam = cmd.CreateParameter();
                timeoutParam.ParameterName = "@LockTimeoutMs";
                timeoutParam.Value = Math.Max(0, timeoutMs);
                cmd.Parameters.Add(timeoutParam);

                var scalar = await cmd.ExecuteScalarAsync(cancellationToken);
                var lockResult = Convert.ToInt32(scalar);
                return new DraftLockHandle(lockName, acquired: lockResult >= 0, semaphore: null);
            }

            var sem = InProcessLocks.GetOrAdd(lockName, _ => new SemaphoreSlim(1, 1));
            bool entered = await sem.WaitAsync(Math.Max(0, timeoutMs), cancellationToken);
            return new DraftLockHandle(lockName, acquired: entered, semaphore: entered ? sem : null);
        }

        public static DraftSnapshot? TryParseDraftMessage(
            ChatMessage msg,
            IReadOnlyDictionary<int, string>? questionIdToCategory = null,
            IReadOnlyCollection<string>? allowedCategories = null)
        {
            if (msg == null || string.IsNullOrWhiteSpace(msg.Metadata) ||
                msg.Metadata.StartsWith(TutorChatMetadataPrefix, StringComparison.Ordinal))
            {
                return null;
            }

            try
            {
                using var doc = JsonDocument.Parse(msg.Metadata);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return null;

                if (!root.TryGetProperty("intent", out var intentProp) ||
                    !string.Equals(intentProp.GetString(), "create_exam", StringComparison.Ordinal))
                {
                    return null;
                }

                if (!root.TryGetProperty("questions", out var qsProp) || qsProp.ValueKind != JsonValueKind.Array)
                {
                    return null;
                }

                bool hasSchemaV2 = root.TryGetProperty("schemaVersion", out var svProp) &&
                                   svProp.ValueKind == JsonValueKind.Number &&
                                   svProp.TryGetInt32(out var sv) && sv >= 2;

                string draftId = root.TryGetProperty("draftId", out var didProp) && didProp.ValueKind == JsonValueKind.String &&
                                 !string.IsNullOrWhiteSpace(didProp.GetString())
                    ? didProp.GetString()!.Trim()
                    : $"legacy-{msg.MessageId}";

                int revision = root.TryGetProperty("revision", out var revProp) && revProp.ValueKind == JsonValueKind.Number &&
                               revProp.TryGetInt32(out var revVal) && revVal > 0
                    ? revVal
                    : 1;

                int? linkedExamId = null;
                if (root.TryGetProperty("linkedExamId", out var leProp) && leProp.ValueKind == JsonValueKind.Number &&
                    leProp.TryGetInt32(out var leVal) && leVal > 0)
                {
                    linkedExamId = leVal;
                }

                string title = root.TryGetProperty("title", out var tProp) && tProp.ValueKind == JsonValueKind.String
                    ? tProp.GetString() ?? "Đề thi"
                    : "Đề thi";

                string? description = root.TryGetProperty("description", out var dProp) && dProp.ValueKind == JsonValueKind.String
                    ? dProp.GetString()
                    : null;

                string rawCategory = root.TryGetProperty("category", out var cProp) && cProp.ValueKind == JsonValueKind.String
                    ? cProp.GetString() ?? string.Empty
                    : string.Empty;

                string rawLevel = root.TryGetProperty("level", out var lProp) && lProp.ValueKind == JsonValueKind.String
                    ? lProp.GetString() ?? "Trung cấp"
                    : "Trung cấp";
                string canonicalLevel = QuestionBankCandidateLoader.TryCanonicalizeLevel(rawLevel, out var cl) ? cl : "Trung cấp";

                int timeLimit = 30;
                if (root.TryGetProperty("timeLimit", out var tlProp))
                {
                    if (tlProp.ValueKind == JsonValueKind.Number && tlProp.TryGetInt32(out var tlNum))
                        timeLimit = tlNum;
                    else if (tlProp.ValueKind == JsonValueKind.String && int.TryParse(tlProp.GetString(), out var tlStr))
                        timeLimit = tlStr;
                }
                timeLimit = Math.Clamp(timeLimit, 15, 120);

                double totalScore = 10.0;
                if (root.TryGetProperty("totalScore", out var tsProp) && tsProp.ValueKind == JsonValueKind.Number &&
                    tsProp.TryGetDouble(out var tsVal) && tsVal > 0)
                {
                    totalScore = tsVal;
                }

                bool createdByAI = !root.TryGetProperty("createdByAI", out var aiProp) ||
                                   aiProp.ValueKind != JsonValueKind.False;

                bool fromFileImport = root.TryGetProperty("fromFileImport", out var fiProp) &&
                                      fiProp.ValueKind == JsonValueKind.True;

                string? message = root.TryGetProperty("message", out var mProp) && mProp.ValueKind == JsonValueKind.String
                    ? mProp.GetString()
                    : msg.AiResponse;

                string? sessionKey = root.TryGetProperty("sessionKey", out var skProp) && skProp.ValueKind == JsonValueKind.String &&
                                     !string.IsNullOrWhiteSpace(skProp.GetString())
                    ? skProp.GetString()!.Trim()
                    : null;

                var questions = new List<DraftQuestionItem>();
                foreach (var qElem in qsProp.EnumerateArray())
                {
                    var item = ParseDraftQuestionItem(qElem, canonicalLevel, questionIdToCategory);
                    if (item != null) questions.Add(item);
                }

                var levelDist = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var q in questions)
                {
                    var ql = QuestionBankCandidateLoader.TryCanonicalizeLevel(q.Level, out var qcl) ? qcl : canonicalLevel;
                    q.Level = ql;
                    levelDist[ql] = levelDist.GetValueOrDefault(ql) + 1;
                }

                int imageCount = questions.Count(q => !string.IsNullOrWhiteSpace(q.ImageUrl));

                // Nguồn dữ liệu thẩm quyền cho categories:
                // 1) Mảng "categories" trong metadata v2 (nếu có và không rỗng),
                // 2) Suy trực tiếp từ Category thực tế của từng câu hỏi (từ DB hoặc trường category trên câu hỏi),
                // 3) Chỉ dùng rawCategory nếu nó khớp trực tiếp một danh mục hợp lệ trong allowedCategories — tuyệt đối không tách theo '&'.
                var categories = new List<string>();
                if (hasSchemaV2 && root.TryGetProperty("categories", out var catsProp) && catsProp.ValueKind == JsonValueKind.Array)
                {
                    foreach (var ce in catsProp.EnumerateArray())
                    {
                        if (ce.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(ce.GetString()))
                        {
                            categories.Add(ce.GetString()!.Trim());
                        }
                    }
                }

                if (categories.Count == 0)
                {
                    var derived = questions
                        .Select(q => q.Category)
                        .Where(c => !string.IsNullOrWhiteSpace(c))
                        .Select(c => c!.Trim())
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    if (derived.Count > 0)
                    {
                        categories = derived;
                    }
                    else if (!string.IsNullOrWhiteSpace(rawCategory) &&
                             !rawCategory.Contains('&', StringComparison.Ordinal) &&
                             allowedCategories != null &&
                             allowedCategories.Any(ac => QuestionBankCandidateLoader.IsCategoryMatch(ac, rawCategory)))
                    {
                        var matched = allowedCategories.First(ac => QuestionBankCandidateLoader.IsCategoryMatch(ac, rawCategory));
                        categories.Add(matched);
                    }
                }

                categories = categories
                    .Where(c => !string.IsNullOrWhiteSpace(c))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var displayCategory = !string.IsNullOrWhiteSpace(rawCategory)
                    ? rawCategory.Trim()
                    : QuestionBankCandidateLoader.BuildDisplayCategoryLabel(categories);

                var metadata = new DraftMetadataV2
                {
                    SchemaVersion = hasSchemaV2 ? 2 : 1,
                    DraftId = draftId,
                    Revision = revision,
                    LinkedExamId = linkedExamId,
                    Intent = "create_exam",
                    Title = title,
                    Description = description,
                    Category = displayCategory,
                    Categories = categories,
                    Level = QuestionBankCandidateLoader.ResolveMajorityLevel(levelDist, canonicalLevel),
                    LevelDistribution = levelDist,
                    ImageQuestionCount = imageCount,
                    TimeLimit = timeLimit,
                    TotalScore = totalScore,
                    CreatedByAI = createdByAI,
                    FromFileImport = fromFileImport,
                    Questions = questions,
                    Message = message,
                    SessionKey = sessionKey
                };

                return new DraftSnapshot
                {
                    MessageId = msg.MessageId,
                    Username = msg.Username,
                    SentAt = msg.SentAt,
                    IsLegacyV1 = !hasSchemaV2,
                    Metadata = metadata
                };
            }
            catch
            {
                return null;
            }
        }

        private static DraftQuestionItem? ParseDraftQuestionItem(
            JsonElement qElem,
            string fallbackLevel,
            IReadOnlyDictionary<int, string>? questionIdToCategory)
        {
            if (qElem.ValueKind != JsonValueKind.Object) return null;

            int? id = null;
            if (qElem.TryGetProperty("id", out var idProp))
            {
                if (idProp.ValueKind == JsonValueKind.Number && idProp.TryGetInt32(out var idVal) && idVal > 0)
                    id = idVal;
                else if (idProp.ValueKind == JsonValueKind.String && int.TryParse(idProp.GetString(), out var idStr) && idStr > 0)
                    id = idStr;
            }

            string text = qElem.TryGetProperty("text", out var textProp) && textProp.ValueKind == JsonValueKind.String
                ? textProp.GetString() ?? string.Empty
                : string.Empty;

            string type = qElem.TryGetProperty("type", out var typeProp) && typeProp.ValueKind == JsonValueKind.String
                ? typeProp.GetString() ?? "Multiple Choice"
                : "Multiple Choice";

            string level = qElem.TryGetProperty("level", out var lvlProp) && lvlProp.ValueKind == JsonValueKind.String
                ? lvlProp.GetString() ?? fallbackLevel
                : fallbackLevel;

            string? category = qElem.TryGetProperty("category", out var catProp) && catProp.ValueKind == JsonValueKind.String
                ? catProp.GetString()
                : null;
            if (string.IsNullOrWhiteSpace(category) && id.HasValue &&
                questionIdToCategory != null && questionIdToCategory.TryGetValue(id.Value, out var dbCat))
            {
                category = dbCat;
            }

            var options = new List<string>();
            if (qElem.TryGetProperty("options", out var optsProp) && optsProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var opt in optsProp.EnumerateArray())
                {
                    options.Add(opt.ValueKind == JsonValueKind.String ? opt.GetString() ?? string.Empty : opt.ToString());
                }
            }

            string answer = qElem.TryGetProperty("answer", out var ansProp) && ansProp.ValueKind == JsonValueKind.String
                ? ansProp.GetString() ?? "A"
                : "A";

            string? imageUrl = null;
            if (qElem.TryGetProperty("imageUrl", out var imgProp) && imgProp.ValueKind == JsonValueKind.String)
            {
                var s = imgProp.GetString();
                if (!string.IsNullOrWhiteSpace(s)) imageUrl = s.Trim();
            }

            string? bankStatus = null;
            if (qElem.TryGetProperty("bankStatus", out var bsProp) && bsProp.ValueKind == JsonValueKind.String)
            {
                bankStatus = bsProp.GetString();
            }

            return new DraftQuestionItem
            {
                Id = id,
                Text = text,
                Type = type,
                Level = level,
                Category = category,
                Options = options,
                Answer = answer,
                ImageUrl = imageUrl,
                BankStatus = bankStatus
            };
        }

        public static bool MatchesAdminSession(string? metadataJson, string? sessionKey)
        {
            if (string.IsNullOrWhiteSpace(sessionKey)) return true;
            if (string.IsNullOrWhiteSpace(metadataJson) ||
                metadataJson.StartsWith(TutorChatMetadataPrefix, StringComparison.Ordinal))
            {
                return false;
            }

            try
            {
                using var doc = JsonDocument.Parse(metadataJson);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
                if (!doc.RootElement.TryGetProperty("sessionKey", out var skProp) ||
                    skProp.ValueKind != JsonValueKind.String)
                {
                    return false;
                }

                return string.Equals(skProp.GetString(), sessionKey.Trim(), StringComparison.Ordinal);
            }
            catch
            {
                return false;
            }
        }

        public static Task<DraftSnapshot?> ResolveTargetDraftAsync(
            QuizDbContext context,
            string username,
            string? expectedDraftId,
            CancellationToken cancellationToken = default)
            => ResolveTargetDraftAsync(context, username, expectedDraftId, sessionKey: null, cancellationToken);

        public static async Task<DraftSnapshot?> ResolveTargetDraftAsync(
            QuizDbContext context,
            string username,
            string? expectedDraftId,
            string? sessionKey,
            CancellationToken cancellationToken = default)
        {
            var rawMessages = await context.ChatMessages
                .AsNoTracking()
                .Where(m => m.Username == username &&
                            !string.IsNullOrEmpty(m.Metadata) &&
                            !m.Metadata.StartsWith(TutorChatMetadataPrefix))
                .OrderByDescending(m => m.SentAt)
                .ThenByDescending(m => m.MessageId)
                .Take(120)
                .ToListAsync(cancellationToken);

            if (rawMessages.Count == 0) return null;

            var qIdMap = await context.QuestionBank
                .AsNoTracking()
                .Select(q => new { q.QuestionId, q.Category })
                .ToDictionaryAsync(x => x.QuestionId, x => QuestionExcelHelper.CanonicalizeCategory(x.Category), cancellationToken);

            var allowedCategories = qIdMap.Values
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var snapshots = new List<DraftSnapshot>();
            foreach (var m in rawMessages)
            {
                var snap = TryParseDraftMessage(m, qIdMap, allowedCategories);
                if (snap == null) continue;
                if (!string.IsNullOrWhiteSpace(sessionKey) &&
                    !string.Equals(snap.Metadata.SessionKey, sessionKey.Trim(), StringComparison.Ordinal))
                {
                    continue;
                }
                snapshots.Add(snap);
            }

            if (snapshots.Count == 0) return null;

            if (!string.IsNullOrWhiteSpace(expectedDraftId))
            {
                var matching = snapshots
                    .Where(s => string.Equals(s.Metadata.DraftId, expectedDraftId.Trim(), StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(s => s.Metadata.Revision)
                    .ThenByDescending(s => s.MessageId)
                    .FirstOrDefault();
                return matching;
            }

            var latest = snapshots
                .OrderByDescending(s => s.SentAt)
                .ThenByDescending(s => s.MessageId)
                .First();

            return snapshots
                .Where(s => string.Equals(s.Metadata.DraftId, latest.Metadata.DraftId, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(s => s.Metadata.Revision)
                .ThenByDescending(s => s.MessageId)
                .First();
        }

        public static Task<DraftSnapshot?> GetLatestEditableDraftAsync(
            QuizDbContext context,
            string username,
            CancellationToken cancellationToken = default)
            => GetLatestEditableDraftAsync(context, username, sessionKey: null, cancellationToken);

        public static async Task<DraftSnapshot?> GetLatestEditableDraftAsync(
            QuizDbContext context,
            string username,
            string? sessionKey,
            CancellationToken cancellationToken = default)
        {
            var rawMessages = await context.ChatMessages
                .AsNoTracking()
                .Where(m => m.Username == username &&
                            !string.IsNullOrEmpty(m.Metadata) &&
                            !m.Metadata.StartsWith(TutorChatMetadataPrefix))
                .OrderByDescending(m => m.SentAt)
                .ThenByDescending(m => m.MessageId)
                .Take(150)
                .ToListAsync(cancellationToken);

            if (rawMessages.Count == 0) return null;

            var qIdMap = await context.QuestionBank
                .AsNoTracking()
                .Select(q => new { q.QuestionId, q.Category })
                .ToDictionaryAsync(x => x.QuestionId, x => QuestionExcelHelper.CanonicalizeCategory(x.Category), cancellationToken);

            var allowedCategories = qIdMap.Values
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var parsed = new List<DraftSnapshot>();
            foreach (var m in rawMessages)
            {
                var snap = TryParseDraftMessage(m, qIdMap, allowedCategories);
                if (snap == null) continue;
                if (!string.IsNullOrWhiteSpace(sessionKey) &&
                    !string.Equals(snap.Metadata.SessionKey, sessionKey.Trim(), StringComparison.Ordinal))
                {
                    continue;
                }
                parsed.Add(snap);
            }

            if (parsed.Count == 0) return null;

            // Nhóm theo draftId -> lấy revision cao nhất mỗi draftId, sắp theo mới nhất
            var latestPerDraft = parsed
                .GroupBy(s => s.Metadata.DraftId, StringComparer.OrdinalIgnoreCase)
                .Select(g => g
                    .OrderByDescending(s => s.Metadata.Revision)
                    .ThenByDescending(s => s.MessageId)
                    .First())
                .OrderByDescending(s => s.SentAt)
                .ThenByDescending(s => s.MessageId)
                .ToList();

            var linkedIds = latestPerDraft
                .Where(s => s.Metadata.LinkedExamId.HasValue)
                .Select(s => s.Metadata.LinkedExamId!.Value)
                .Distinct()
                .ToList();

            var examStatuses = linkedIds.Count > 0
                ? await context.Exams
                    .AsNoTracking()
                    .Where(e => linkedIds.Contains(e.ExamId))
                    .ToDictionaryAsync(e => e.ExamId, e => e.Status ?? string.Empty, cancellationToken)
                : new Dictionary<int, string>();

            foreach (var candidate in latestPerDraft)
            {
                if (!candidate.Metadata.LinkedExamId.HasValue)
                {
                    return candidate;
                }

                if (examStatuses.TryGetValue(candidate.Metadata.LinkedExamId.Value, out var status) &&
                    string.Equals(status, "Draft", StringComparison.OrdinalIgnoreCase))
                {
                    return candidate;
                }
            }

            return null;
        }

        public static async Task<(string Username, string DraftId)?> FindLinkedDraftForExamAsync(
            QuizDbContext context,
            int examId,
            CancellationToken cancellationToken = default)
        {
            var marker = $"\"linkedExamId\":{examId}";
            var markerSpace = $"\"linkedExamId\": {examId}";

            List<ChatMessage> messages;
            try
            {
                messages = await context.ChatMessages
                    .AsNoTracking()
                    .Where(m => !string.IsNullOrEmpty(m.Metadata) &&
                                !m.Metadata.StartsWith(TutorChatMetadataPrefix) &&
                                (m.Metadata.Contains(marker) || m.Metadata.Contains(markerSpace)))
                    .OrderByDescending(m => m.MessageId)
                    .Take(20)
                    .ToListAsync(cancellationToken);
            }
            catch (System.Data.Common.DbException)
            {
                // Bỏ qua an toàn nếu schema test tối giản không tạo bảng ChatMessages
                return null;
            }

            foreach (var msg in messages)
            {
                var snap = TryParseDraftMessage(msg);
                if (snap != null && snap.Metadata.LinkedExamId == examId)
                {
                    return (snap.Username, snap.Metadata.DraftId);
                }
            }

            return null;
        }

        /// <summary>
        /// Gắn linkedExamId vào revision mới nhất của draft trong cùng transaction (dưới khóa độc quyền đã được giữ).
        /// </summary>
        public static async Task<DraftLinkOperationResult> ValidateAndLinkDraftInTransactionAsync(
            QuizDbContext context,
            string username,
            string draftId,
            int? expectedRevision,
            int targetExamId,
            bool requireExistingExamMatch,
            CancellationToken cancellationToken = default)
        {
            var latestSnap = await ResolveTargetDraftAsync(context, username, draftId, cancellationToken);
            if (latestSnap == null)
            {
                return new DraftLinkOperationResult
                {
                    Success = false,
                    IsConflict = true,
                    ErrorMessage = "Không tìm thấy bản thảo chat tương ứng thuộc tài khoản của bạn."
                };
            }

            if (!string.Equals(latestSnap.Username, username, StringComparison.OrdinalIgnoreCase))
            {
                return new DraftLinkOperationResult
                {
                    Success = false,
                    IsConflict = true,
                    ErrorMessage = "Bạn không có quyền thao tác trên bản thảo này."
                };
            }

            if (expectedRevision.HasValue && latestSnap.Metadata.Revision != expectedRevision.Value)
            {
                return new DraftLinkOperationResult
                {
                    Success = false,
                    IsConflict = true,
                    ErrorMessage = $"Bản thảo đã được cập nhật lên phiên bản {latestSnap.Metadata.Revision} (bạn đang thao tác ở phiên bản {expectedRevision.Value}). Vui lòng đồng bộ lại trước khi lưu hoặc xuất bản.",
                    LatestDraft = latestSnap.Metadata
                };
            }

            if (latestSnap.Metadata.LinkedExamId.HasValue &&
                latestSnap.Metadata.LinkedExamId.Value != targetExamId)
            {
                return new DraftLinkOperationResult
                {
                    Success = false,
                    IsConflict = true,
                    ErrorMessage = $"Bản thảo này đã được liên kết với đề thi #{latestSnap.Metadata.LinkedExamId.Value}, không khớp với đề #{targetExamId}.",
                    LatestDraft = latestSnap.Metadata
                };
            }

            if (requireExistingExamMatch && latestSnap.Metadata.LinkedExamId.HasValue &&
                latestSnap.Metadata.LinkedExamId.Value != targetExamId)
            {
                return new DraftLinkOperationResult
                {
                    Success = false,
                    IsConflict = true,
                    ErrorMessage = "Liên kết giữa bản thảo chat và đề thi không khớp.",
                    LatestDraft = latestSnap.Metadata
                };
            }

            // Cập nhật linkedExamId trực tiếp trên bản ghi revision mới nhất của draftId
            var trackedMsg = await context.ChatMessages.FirstOrDefaultAsync(
                m => m.MessageId == latestSnap.MessageId,
                cancellationToken);

            if (trackedMsg != null)
            {
                latestSnap.Metadata.SchemaVersion = 2;
                latestSnap.Metadata.LinkedExamId = targetExamId;
                trackedMsg.Metadata = JsonSerializer.Serialize(latestSnap.Metadata, MetadataJsonOptions);
                await context.SaveChangesAsync(cancellationToken);
            }

            return new DraftLinkOperationResult
            {
                Success = true,
                LatestDraft = latestSnap.Metadata
            };
        }
    }
}
