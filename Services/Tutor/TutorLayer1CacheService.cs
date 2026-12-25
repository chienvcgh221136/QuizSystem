using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace QuizApi.Services.Tutor
{
    public sealed record TutorCacheLookupContext(
        string Question,
        int HistoryCount,
        int? ResultId,
        int? QuestionId,
        int? QuestionOrder,
        bool HadVisionImage,
        bool IsFlashcardQuizRequest);

    public sealed record TutorCacheStoreCandidate(
        string Question,
        string Answer,
        int HistoryCount,
        int? ResultId,
        int? QuestionId,
        int? QuestionOrder,
        bool HadVisionImage,
        bool IsFlashcardQuizRequest,
        bool IsComplete,
        string? Username,
        string? FullName);

    /// <summary>
    /// Cache tầng 1 (0 API call, 0 trừ quota ngày) cho câu hỏi lý thuyết thuần đầu hội thoại:
    /// chuẩn hóa bỏ dấu + chốt chữ số cacSo() + cổng an toàn 7 điều kiện luuDuoc().
    /// </summary>
    public sealed class TutorLayer1CacheService
    {
        public const string CacheVersion = "tutor_l1_v1";
        public const int DefaultMaxEntries = 500;
        public const int MinQuestionLength = 12;
        public const int MaxQuestionLength = 400;
        public const int MinAnswerLength = 40;
        public const int MaxAnswerLength = 6000;
        public static readonly TimeSpan DefaultTtl = TimeSpan.FromHours(24);

        private static readonly Regex NonAlphaNumRegex = new(@"[^a-z0-9]+", RegexOptions.Compiled);
        private static readonly Regex NumbersRegex = new(@"\d+", RegexOptions.Compiled);
        private static readonly Regex OperatorsRegex = new(
            @"\+\+|--|==|!=|<=|>=|&&|\|\||=>|->|<<|>>|[+\-*/%=<>#^]",
            RegexOptions.Compiled);
        private static readonly Regex PersonalOrExamIntentRegex = new(
            @"\b(diem so|diem thi|diem trung binh|diem cao|diem thap|diem cua (minh|toi|em|ban)|diem yeu|bao nhieu diem|may diem|duoc \S+ diem|dat \S+ diem|bai thi|bai vua|ket qua|cau sai|de nao|goi y de|lich su thi|tien do|minh sai|em sai|toi sai|de thi|lam de|cau hoi cua bai|phan tich bai|cham bai|de kiem tra|cau so \d+|cau \d+|do lai|on tap|luyen tap|flashcard|bai nay|de nay|sai o dau|lam sai|lo trinh|bo trong|bao nhieu bai|chua thuoc|thong ke|hoc mon|xep hang|cua minh|cua em|cua toi|hom qua|tuan nay|thang nay|lan truoc|gan nhat|trinh do cua)\b",
            RegexOptions.Compiled);

        private sealed class CacheEntry
        {
            public required string Key { get; init; }
            public required string Answer { get; set; }
            public required DateTimeOffset ExpiresAtUtc { get; set; }
        }

        private readonly int _maxEntries;
        private readonly TimeSpan _ttl;
        private readonly Func<DateTimeOffset> _utcClock;
        private readonly object _sync = new();
        private readonly Dictionary<string, LinkedListNode<CacheEntry>> _map = new(StringComparer.Ordinal);
        private readonly LinkedList<CacheEntry> _lru = new();

        public TutorLayer1CacheService(
            int maxEntries = DefaultMaxEntries,
            TimeSpan? ttl = null,
            Func<DateTimeOffset>? utcClock = null)
        {
            _maxEntries = Math.Max(1, maxEntries);
            _ttl = ttl.HasValue && ttl.Value > TimeSpan.Zero ? ttl.Value : DefaultTtl;
            _utcClock = utcClock ?? (() => DateTimeOffset.UtcNow);
        }

        public static string NormalizeQuestion(string? input)
        {
            if (string.IsNullOrWhiteSpace(input))
            {
                return string.Empty;
            }

            var lowered = input.Trim().ToLowerInvariant().Replace('đ', 'd');
            var formD = lowered.Normalize(NormalizationForm.FormD);
            var sb = new StringBuilder(formD.Length);
            foreach (var ch in formD)
            {
                if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
                {
                    sb.Append(ch);
                }
            }

            var asciiLike = sb.ToString().Normalize(NormalizationForm.FormC);
            return NonAlphaNumRegex.Replace(asciiLike, " ").Trim();
        }

        /// <summary>
        /// Mọi con số trong câu hỏi sắp xếp tăng dần. Hai câu khác con số không bao giờ trùng khóa.
        /// </summary>
        public static string ExtractNumbersSignature(string? input)
        {
            if (string.IsNullOrEmpty(input))
            {
                return string.Empty;
            }

            var matches = NumbersRegex.Matches(input);
            if (matches.Count == 0)
            {
                return string.Empty;
            }

            var nums = new List<string>(matches.Count);
            foreach (Match m in matches)
            {
                nums.Add(m.Value);
            }

            nums.Sort(StringComparer.Ordinal);
            return string.Join(' ', nums);
        }

        /// <summary>
        /// Chữ ký toán tử / ký hiệu ngữ nghĩa (toán học & lập trình: +, -, *, /, ++, #, <=, ...)
        /// theo thứ tự xuất hiện để tránh trùng khóa như "10 + 5" vs "10 - 5" hay "C++" vs "C#".
        /// </summary>
        public static string ExtractOperatorsSignature(string? input)
        {
            if (string.IsNullOrEmpty(input))
            {
                return string.Empty;
            }

            var matches = OperatorsRegex.Matches(input);
            if (matches.Count == 0)
            {
                return string.Empty;
            }

            var ops = new List<string>(matches.Count);
            foreach (Match m in matches)
            {
                ops.Add(m.Value);
            }

            return string.Join(' ', ops);
        }

        public static string BuildKey(string question)
        {
            var normalized = NormalizeQuestion(question);
            var numbersSig = ExtractNumbersSignature(question);
            var operatorsSig = ExtractOperatorsSignature(question);
            return $"{CacheVersion}|{normalized}|{numbersSig}|{operatorsSig}";
        }

        public static bool CanLookup(TutorCacheLookupContext ctx)
        {
            if (ctx == null || string.IsNullOrWhiteSpace(ctx.Question))
            {
                return false;
            }

            if (ctx.HistoryCount != 0)
            {
                return false;
            }

            if (ctx.ResultId.HasValue || ctx.QuestionId.HasValue || ctx.QuestionOrder.HasValue || ctx.HadVisionImage || ctx.IsFlashcardQuizRequest)
            {
                return false;
            }

            var trimmed = ctx.Question.Trim();
            if (trimmed.Length < MinQuestionLength || trimmed.Length > MaxQuestionLength)
            {
                return false;
            }

            var normalized = NormalizeQuestion(trimmed);
            if (string.IsNullOrWhiteSpace(normalized) || PersonalOrExamIntentRegex.IsMatch(normalized))
            {
                return false;
            }

            var masker = new TutorPiiMasker();
            masker.Mask(trimmed);
            if (masker.HasMappings)
            {
                return false;
            }

            return true;
        }

        /// <summary>
        /// Cổng an toàn luuDuoc(): kiểm tra đủ 7 điều kiện trước khi lưu vào Cache tầng 1.
        /// </summary>
        public static bool CanCache(TutorCacheStoreCandidate candidate)
        {
            if (candidate == null || !candidate.IsComplete || string.IsNullOrWhiteSpace(candidate.Answer))
            {
                return false;
            }

            var lookupCtx = new TutorCacheLookupContext(
                candidate.Question,
                candidate.HistoryCount,
                candidate.ResultId,
                candidate.QuestionId,
                candidate.QuestionOrder,
                candidate.HadVisionImage,
                candidate.IsFlashcardQuizRequest);

            if (!CanLookup(lookupCtx))
            {
                return false;
            }

            var trimmedAnswer = candidate.Answer.Trim();
            if (trimmedAnswer.Length < MinAnswerLength || trimmedAnswer.Length > MaxAnswerLength)
            {
                return false;
            }

            if (trimmedAnswer.Contains("[CARD_EXAM|", StringComparison.OrdinalIgnoreCase)
                || trimmedAnswer.Contains("[CARD_RESULT|", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var masker = new TutorPiiMasker();
            masker.Mask(candidate.Question);
            masker.Mask(trimmedAnswer);
            if (masker.HasMappings)
            {
                return false;
            }

            if (ContainsPersonalIdentifier(trimmedAnswer, candidate.Username, candidate.FullName))
            {
                return false;
            }

            return true;
        }

        public bool TryGet(TutorCacheLookupContext ctx, out string cachedAnswer)
        {
            cachedAnswer = string.Empty;
            if (!CanLookup(ctx))
            {
                return false;
            }

            var key = BuildKey(ctx.Question);
            var now = _utcClock();

            lock (_sync)
            {
                if (!_map.TryGetValue(key, out var node))
                {
                    return false;
                }

                if (now >= node.Value.ExpiresAtUtc)
                {
                    _lru.Remove(node);
                    _map.Remove(key);
                    return false;
                }

                // Đẩy lên đầu LRU
                _lru.Remove(node);
                _lru.AddFirst(node);
                cachedAnswer = node.Value.Answer;
                return true;
            }
        }

        public bool TryStore(TutorCacheStoreCandidate candidate)
        {
            if (!CanCache(candidate))
            {
                return false;
            }

            var key = BuildKey(candidate.Question);
            var answer = candidate.Answer.Trim();
            var expiresAt = _utcClock().Add(_ttl);

            lock (_sync)
            {
                if (_map.TryGetValue(key, out var existingNode))
                {
                    existingNode.Value.Answer = answer;
                    existingNode.Value.ExpiresAtUtc = expiresAt;
                    _lru.Remove(existingNode);
                    _lru.AddFirst(existingNode);
                    return true;
                }

                while (_map.Count >= _maxEntries && _lru.Last != null)
                {
                    var oldest = _lru.Last;
                    _lru.RemoveLast();
                    _map.Remove(oldest.Value.Key);
                }

                var entry = new CacheEntry
                {
                    Key = key,
                    Answer = answer,
                    ExpiresAtUtc = expiresAt
                };
                var newNode = _lru.AddFirst(entry);
                _map[key] = newNode;
                return true;
            }
        }

        private static bool ContainsPersonalIdentifier(string text, string? username, string? fullName)
        {
            if (!string.IsNullOrWhiteSpace(username))
            {
                var u = username.Trim();
                if (u.Length >= 3 && MatchesWordBoundary(text, u))
                {
                    return true;
                }
            }

            if (!string.IsNullOrWhiteSpace(fullName))
            {
                var lastToken = fullName
                    .Trim()
                    .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                    .LastOrDefault();

                if (!string.IsNullOrWhiteSpace(lastToken)
                    && lastToken.Length >= 2
                    && MatchesWordBoundary(text, lastToken))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool MatchesWordBoundary(string text, string token)
        {
            var pattern = $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(token)}(?![\p{{L}}\p{{N}}])";
            return Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase);
        }
    }
}
