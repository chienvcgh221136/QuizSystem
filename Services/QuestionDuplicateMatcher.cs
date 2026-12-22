using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using QuizApi.Models;

namespace QuizApi.Services
{
    /// <summary>
    /// Bộ chuẩn hóa và so khớp trùng lặp câu hỏi thống nhất cho luồng tạo đề từ tệp PDF/Word bằng AI
    /// (áp dụng đồng nhất ở bước xem trước bản thảo và bước lưu vào QuestionBank).
    /// </summary>
    public static class QuestionDuplicateMatcher
    {
        private static readonly Regex QuestionPrefixRegex = new(
            @"^(?:câu(?:\s+hỏi)?(?:\s+số)?|question|bài|bai|q)\s*\d+\s*[:\.\-\)\]]*\s*|^\(?\d+\)?\s*[:\.\-\)]\s*",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex OptionPrefixRegex = new(
            @"^[a-d]\s*[:\.\)\-]\s*",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex MarkdownWrapperRegex = new(
            @"(?:\*\*|__|~~|`|\\left|\\right|\$)",
            RegexOptions.Compiled);

        private static readonly Regex MathOperatorPadRegex = new(
            @"\s*([+\-*/=<>^%])\s*",
            RegexOptions.Compiled);

        private static readonly Regex NonCanonicalCharRegex = new(
            @"[^\p{L}\p{N}\s+\-*/=<>^%]+",
            RegexOptions.Compiled);

        private static readonly Regex MultiWhitespaceRegex = new(
            @"\s+",
            RegexOptions.Compiled);

        public sealed record CandidateKey(
            string ExactSignature,
            string ImageIdentity,
            string CanonicalContent,
            string CanonicalOptionSignature,
            string FoldedContent,
            string FoldedOptionSignature,
            HashSet<string> FoldedTokens,
            List<string> NumericAndOperatorTokens);

        public static CandidateKey BuildKey(
            string? content,
            string? optionA,
            string? optionB,
            string? optionC,
            string? optionD,
            string? imageUrl)
        {
            var exactSig = QuestionExcelHelper.BuildDuplicateSignature(
                content, optionA, optionB, optionC, optionD, imageUrl);
            var imageId = QuestionExcelHelper.NormalizeImageIdentity(imageUrl);

            var canonicalContent = NormalizeCanonicalQuestionText(content);
            var foldedContent = RemoveDiacritics(canonicalContent);

            var options = new[] { optionA, optionB, optionC, optionD };
            var canonicalOptions = new List<string>(4);
            var foldedOptions = new List<string>(4);
            foreach (var opt in options)
            {
                var normOpt = NormalizeCanonicalOptionText(opt);
                if (!string.IsNullOrEmpty(normOpt))
                {
                    canonicalOptions.Add(normOpt);
                    foldedOptions.Add(RemoveDiacritics(normOpt));
                }
            }
            canonicalOptions.Sort(StringComparer.Ordinal);
            foldedOptions.Sort(StringComparer.Ordinal);

            var canonicalOptSig = string.Join("\u001f", canonicalOptions);
            var foldedOptSig = string.Join("\u001f", foldedOptions);

            var foldedTokens = foldedContent
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .ToHashSet(StringComparer.Ordinal);

            var numOpTokens = foldedContent
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Where(IsNumericOrOperatorToken)
                .OrderBy(t => t, StringComparer.Ordinal)
                .ToList();

            return new CandidateKey(
                exactSig,
                imageId,
                canonicalContent,
                canonicalOptSig,
                foldedContent,
                foldedOptSig,
                foldedTokens,
                numOpTokens);
        }

        public static CandidateKey BuildKey(QuestionBank q)
        {
            return BuildKey(q.Content, q.OptionA, q.OptionB, q.OptionC, q.OptionD, q.ImageUrl);
        }

        public static string NormalizeCanonicalQuestionText(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return string.Empty;
            var cleaned = PrepareText(value);
            for (int i = 0; i < 3; i++)
            {
                var stripped = QuestionPrefixRegex.Replace(cleaned, string.Empty).TrimStart();
                if (stripped.Length == cleaned.Length) break;
                cleaned = stripped;
            }
            return FinalizeCanonicalText(cleaned);
        }

        public static string NormalizeCanonicalOptionText(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return string.Empty;
            var cleaned = PrepareText(value);
            cleaned = OptionPrefixRegex.Replace(cleaned, string.Empty).TrimStart();
            return FinalizeCanonicalText(cleaned);
        }

        public static bool IsEquivalent(CandidateKey a, CandidateKey b)
        {
            if (string.Equals(a.ExactSignature, b.ExactSignature, StringComparison.Ordinal))
                return true;

            if (!string.Equals(a.ImageIdentity, b.ImageIdentity, StringComparison.Ordinal))
                return false;

            if (!string.IsNullOrEmpty(a.CanonicalContent) &&
                !string.IsNullOrEmpty(a.CanonicalOptionSignature) &&
                string.Equals(a.CanonicalContent, b.CanonicalContent, StringComparison.Ordinal) &&
                string.Equals(a.CanonicalOptionSignature, b.CanonicalOptionSignature, StringComparison.Ordinal))
            {
                return true;
            }

            if (string.IsNullOrEmpty(a.FoldedContent) ||
                string.IsNullOrEmpty(b.FoldedContent) ||
                string.IsNullOrEmpty(a.FoldedOptionSignature) ||
                !string.Equals(a.FoldedOptionSignature, b.FoldedOptionSignature, StringComparison.Ordinal))
            {
                return false;
            }

            return AreFoldedContentsEquivalentOrNearDuplicate(a, b);
        }

        internal static bool AreFoldedContentsEquivalentOrNearDuplicate(CandidateKey a, CandidateKey b)
        {
            // Bảo toàn tuyệt đối các khác biệt về con số và toán tử toán học (+, -, *, /, =, <, >, ^, %)
            if (!a.NumericAndOperatorTokens.SequenceEqual(b.NumericAndOperatorTokens, StringComparer.Ordinal))
                return false;

            if (string.Equals(a.FoldedContent, b.FoldedContent, StringComparison.Ordinal))
                return true;

            int countA = a.FoldedTokens.Count;
            int countB = b.FoldedTokens.Count;
            if (countA < 6 || countB < 6)
                return false;

            int intersection = 0;
            foreach (var token in a.FoldedTokens)
            {
                if (b.FoldedTokens.Contains(token))
                    intersection++;
            }

            int union = countA + countB - intersection;
            if (union <= 0) return false;

            double jaccard = (double)intersection / union;
            if (jaccard >= 0.85)
                return true;

            int minCount = Math.Min(countA, countB);
            int maxCount = Math.Max(countA, countB);
            if (intersection == minCount && (double)minCount / maxCount >= 0.75)
                return true;

            return false;
        }

        private static string PrepareText(string value)
        {
            var normalized = value.Normalize(NormalizationForm.FormC)
                .Replace('−', '-')
                .Replace('–', '-')
                .Replace('—', '-')
                .Replace('×', '*')
                .Replace('÷', '/')
                .Replace("≤", "<=")
                .Replace("≥", ">=")
                .Replace("≠", "!=");

            normalized = MarkdownWrapperRegex.Replace(normalized, " ");
            return normalized.Trim();
        }

        private static string FinalizeCanonicalText(string cleaned)
        {
            if (string.IsNullOrWhiteSpace(cleaned)) return string.Empty;
            var lower = cleaned.ToLowerInvariant();
            lower = MathOperatorPadRegex.Replace(lower, " $1 ");
            lower = NonCanonicalCharRegex.Replace(lower, " ");
            return MultiWhitespaceRegex.Replace(lower, " ").Trim();
        }

        private static string RemoveDiacritics(string value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            var decomposed = value.Replace('đ', 'd').Replace('Đ', 'D').Normalize(NormalizationForm.FormD);
            var sb = new StringBuilder(decomposed.Length);
            foreach (var ch in decomposed)
            {
                if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
                {
                    sb.Append(ch);
                }
            }
            return sb.ToString().Normalize(NormalizationForm.FormC);
        }

        private static bool IsNumericOrOperatorToken(string token)
        {
            foreach (var ch in token)
            {
                if (char.IsDigit(ch) ||
                    ch is '+' or '-' or '*' or '/' or '=' or '<' or '>' or '^' or '%')
                {
                    return true;
                }
            }
            return false;
        }
    }

    /// <summary>
    /// Chỉ mục tra cứu trùng lặp câu hỏi theo 3 tầng:
    /// 1) Exact signature (O(1))
    /// 2) Canonical content + options + image identity (O(1))
    /// 3) Near-duplicate trong cùng nhóm (ImageIdentity, FoldedOptionSignature)
    /// </summary>
    public sealed class QuestionDuplicateIndex<TValue>
    {
        private readonly Dictionary<string, TValue> _byExactSig = new(StringComparer.Ordinal);
        private readonly Dictionary<string, TValue> _byCanonicalKey = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<(QuestionDuplicateMatcher.CandidateKey Key, TValue Value)>> _byFoldedOptionBucket
            = new(StringComparer.Ordinal);

        public void Add(QuestionDuplicateMatcher.CandidateKey key, TValue value)
        {
            if (!_byExactSig.ContainsKey(key.ExactSignature))
            {
                _byExactSig[key.ExactSignature] = value;
            }

            if (!string.IsNullOrEmpty(key.CanonicalContent) && !string.IsNullOrEmpty(key.CanonicalOptionSignature))
            {
                var canonicalKey = BuildCanonicalCompositeKey(key);
                if (!_byCanonicalKey.ContainsKey(canonicalKey))
                {
                    _byCanonicalKey[canonicalKey] = value;
                }
            }

            if (!string.IsNullOrEmpty(key.FoldedContent) && !string.IsNullOrEmpty(key.FoldedOptionSignature))
            {
                var bucketKey = BuildFoldedOptionBucketKey(key);
                if (!_byFoldedOptionBucket.TryGetValue(bucketKey, out var list))
                {
                    list = new List<(QuestionDuplicateMatcher.CandidateKey, TValue)>();
                    _byFoldedOptionBucket[bucketKey] = list;
                }
                list.Add((key, value));
            }
        }

        public bool TryFindMatch(QuestionDuplicateMatcher.CandidateKey candidate, out TValue matched)
        {
            if (_byExactSig.TryGetValue(candidate.ExactSignature, out matched!))
            {
                return true;
            }

            if (!string.IsNullOrEmpty(candidate.CanonicalContent) &&
                !string.IsNullOrEmpty(candidate.CanonicalOptionSignature))
            {
                var canonicalKey = BuildCanonicalCompositeKey(candidate);
                if (_byCanonicalKey.TryGetValue(canonicalKey, out matched!))
                {
                    return true;
                }
            }

            if (!string.IsNullOrEmpty(candidate.FoldedContent) &&
                !string.IsNullOrEmpty(candidate.FoldedOptionSignature))
            {
                var bucketKey = BuildFoldedOptionBucketKey(candidate);
                if (_byFoldedOptionBucket.TryGetValue(bucketKey, out var bucket))
                {
                    foreach (var (existingKey, value) in bucket)
                    {
                        if (QuestionDuplicateMatcher.AreFoldedContentsEquivalentOrNearDuplicate(candidate, existingKey))
                        {
                            matched = value;
                            return true;
                        }
                    }
                }
            }

            matched = default!;
            return false;
        }

        private static string BuildCanonicalCompositeKey(QuestionDuplicateMatcher.CandidateKey key)
            => string.Concat(key.ImageIdentity, "\u001e", key.CanonicalContent, "\u001e", key.CanonicalOptionSignature);

        private static string BuildFoldedOptionBucketKey(QuestionDuplicateMatcher.CandidateKey key)
            => string.Concat(key.ImageIdentity, "\u001e", key.FoldedOptionSignature);
    }
}
