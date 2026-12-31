using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using QuizApi.Models;

namespace QuizApi.Services.ExamAssistant
{
    public static class QuestionBankCandidateLoader
    {
        public static readonly string[] CanonicalLevelsOrder = { "Sơ cấp", "Trung cấp", "Cao cấp" };

        public static readonly Dictionary<string, string[]> CategoryAliases = new(StringComparer.OrdinalIgnoreCase)
        {
            { "ASP.NET Core", new[] { "asp.net core", "aspnet core", "asp net core", "asp.net", "aspnet", "asp net" } },
            { "C#",           new[] { "c#", "csharp", "c sharp" } },
            { ".NET Core",    new[] { "dotnet", ".net", ".net core", "dotnet core" } },
            { "IT",           new[] { "công nghệ thông tin", "cntt", "information technology", "it" } },
            { "SQL",          new[] { "sql", "sql server", "database", "db", "t-sql", "tsql" } },
            { "Toán",         new[] { "toán", "math", "toán học", "mathematics" } },
            { "Địa lý",       new[] { "địa lý", "địa lí", "dia ly", "dia li", "geography" } },
            { "Vật lý",       new[] { "vật lý", "vật lí", "vat ly", "vat li", "physics" } },
        };

        public static readonly Dictionary<string, string[]> LevelAliases = new(StringComparer.OrdinalIgnoreCase)
        {
            { "Sơ cấp", new[] { "sơ cấp", "so cap", "dễ", "de", "cơ bản", "co ban", "elementary", "easy", "beginner", "basic" } },
            { "Trung cấp", new[] { "trung cấp", "trung cap", "trung bình", "trung binh", "intermediate", "medium" } },
            { "Cao cấp", new[] { "cao cấp", "cao cap", "nâng cao", "nang cao", "khó", "kho", "advanced", "hard" } },
        };

        private static readonly Regex QuestionPrefixRegex = new(
            @"^(?:câu(?:\s+hỏi)?(?:\s+số)?|question|bài|bai|q)\s*\d+\s*[:\.\-\)\]]*\s*|^\(?\d+\)?\s*[:\.\-\)]\s*",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex OptionPrefixRegex = new(
            @"^[a-d]\s*[:\.\)\-]\s*",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex NonAlphaNumSpaceRegex = new(
            @"[^\p{L}\p{N}\s]+",
            RegexOptions.Compiled);

        private static readonly Regex MultiWhitespaceRegex = new(
            @"\s+",
            RegexOptions.Compiled);

        private static readonly Regex VietnameseOpenSyllableYRegex = new(
            @"(?<![a-z])([bcdfghklmnpqrstvx]|ch|gh|gi|kh|ng|ngh|nh|ph|qu|th|tr)y(?![a-z])",
            RegexOptions.Compiled);

        private static readonly Regex VietnameseAccentedOpenSyllableIRegex = new(
            @"(?<![\p{L}])([bcdfghklmnpqrstvx]|ch|gh|gi|kh|ng|ngh|nh|ph|qu|th|tr)([iíìỉĩị])(?![\p{L}])",
            RegexOptions.Compiled);

        /// <summary>
        /// Quy đổi chính tả i/y tiếng Việt ở âm tiết mở (ly/li, ky/ki, my/mi...) trên chuỗi đã bỏ dấu, chữ thường.
        /// Giữ nguyên độ dài chuỗi (1 ký tự y -> 1 ký tự i) để không làm lệch chỉ số khớp span.
        /// </summary>
        public static string FoldVietnameseIY(string? foldedLowerValue)
        {
            if (string.IsNullOrEmpty(foldedLowerValue)) return string.Empty;
            return VietnameseOpenSyllableYRegex.Replace(foldedLowerValue, "$1i");
        }

        /// <summary>
        /// Chuẩn hóa tên chủ đề để so khớp (bỏ dấu + đồng nhất chính tả i/y tiếng Việt, giữ ký hiệu như #, +, .).
        /// </summary>
        public static string NormalizeCategoryForMatch(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return string.Empty;
            var folded = FoldVietnameseIY(RemoveDiacriticsAndLower(value));
            return MultiWhitespaceRegex.Replace(folded, " ").Trim();
        }

        /// <summary>
        /// Khóa gom nhóm chủ đề trong tồn kho: giữ dấu thanh và ký hiệu (#, +, .), chỉ gộp biến thể chính tả i/y (VD: "Địa lý 12" &amp; "Địa lí 12").
        /// </summary>
        public static string BuildCategoryGroupKey(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return string.Empty;
            var lower = MultiWhitespaceRegex.Replace(value.Trim().Normalize(NormalizationForm.FormC).ToLowerInvariant(), " ");
            return VietnameseAccentedOpenSyllableIRegex.Replace(lower, m =>
            {
                var mapped = m.Groups[2].Value[0] switch
                {
                    'i' => 'y',
                    'í' => 'ý',
                    'ì' => 'ỳ',
                    'ỉ' => 'ỷ',
                    'ĩ' => 'ỹ',
                    'ị' => 'ỵ',
                    var ch => ch
                };
                return m.Groups[1].Value + mapped;
            });
        }

        public static string RemoveDiacriticsAndLower(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return string.Empty;
            var decomposed = value.Trim().Replace('đ', 'd').Replace('Đ', 'D').Normalize(NormalizationForm.FormD);
            var sb = new StringBuilder(decomposed.Length);
            foreach (var ch in decomposed)
            {
                if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
                {
                    sb.Append(char.ToLowerInvariant(ch));
                }
            }
            return sb.ToString().Normalize(NormalizationForm.FormC);
        }

        public static string NormalizeForMatch(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return string.Empty;
            var folded = RemoveDiacriticsAndLower(value);
            return MultiWhitespaceRegex.Replace(NonAlphaNumSpaceRegex.Replace(folded, " "), " ").Trim();
        }

        public static string StripQuestionNumberPrefix(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            var current = text.Trim();
            for (int i = 0; i < 3; i++)
            {
                var next = QuestionPrefixRegex.Replace(current, string.Empty).TrimStart();
                if (next.Length == current.Length) break;
                current = next;
            }
            return current;
        }

        public static string NormalizeQuestionFingerprint(string? text)
        {
            var stripped = StripQuestionNumberPrefix(text);
            if (string.IsNullOrEmpty(stripped)) return string.Empty;
            var folded = RemoveDiacriticsAndLower(stripped);
            folded = NonAlphaNumSpaceRegex.Replace(folded, " ");
            return MultiWhitespaceRegex.Replace(folded, " ").Trim();
        }

        public static string BuildQuestionOptionSignature(IEnumerable<string?>? options)
        {
            if (options == null) return string.Empty;
            var normalized = new List<string>();
            foreach (var opt in options)
            {
                if (string.IsNullOrWhiteSpace(opt)) continue;
                var stripped = OptionPrefixRegex.Replace(opt.Trim(), string.Empty);
                var norm = NonAlphaNumSpaceRegex.Replace(RemoveDiacriticsAndLower(stripped), " ");
                norm = MultiWhitespaceRegex.Replace(norm, " ").Trim();
                if (!string.IsNullOrEmpty(norm))
                {
                    normalized.Add(norm);
                }
            }
            normalized.Sort(StringComparer.Ordinal);
            return string.Join("|", normalized);
        }

        private static bool HasDifferentNumericTokens(HashSet<string> tokensA, HashSet<string> tokensB)
        {
            var numsA = tokensA.Where(t => t.Any(char.IsDigit)).OrderBy(t => t, StringComparer.Ordinal).ToList();
            var numsB = tokensB.Where(t => t.Any(char.IsDigit)).OrderBy(t => t, StringComparer.Ordinal).ToList();
            return !numsA.SequenceEqual(numsB, StringComparer.Ordinal);
        }

        public static bool AreQuestionsNearDuplicate(
            string fpA,
            string fpB,
            string? optSigA = null,
            string? optSigB = null,
            string? imageIdA = null,
            string? imageIdB = null)
        {
            if (string.IsNullOrEmpty(fpA) || string.IsNullOrEmpty(fpB)) return false;
            if (imageIdA != null && imageIdB != null &&
                !string.Equals(imageIdA, imageIdB, StringComparison.Ordinal))
            {
                return false;
            }
            if (string.Equals(fpA, fpB, StringComparison.Ordinal)) return true;

            var tokensA = fpA.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
            var tokensB = fpB.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
            if (tokensA.Count == 0 || tokensB.Count == 0) return false;

            if (HasDifferentNumericTokens(tokensA, tokensB)) return false;

            int intersection = 0;
            foreach (var tok in tokensA)
            {
                if (tokensB.Contains(tok)) intersection++;
            }
            int union = tokensA.Count + tokensB.Count - intersection;
            if (union <= 0) return false;

            double jaccard = (double)intersection / union;
            if (tokensA.Count >= 8 && tokensB.Count >= 8 && jaccard >= 0.85)
                return true;

            if (!string.IsNullOrEmpty(optSigA) && !string.IsNullOrEmpty(optSigB) &&
                string.Equals(optSigA, optSigB, StringComparison.Ordinal) &&
                tokensA.Count >= 6 && tokensB.Count >= 6 && jaccard >= 0.85)
                return true;

            return false;
        }

        public static bool IsDuplicateAgainstSignatures(
            (string Fingerprint, string OptionSig) candidate,
            IReadOnlyList<(string Fingerprint, string OptionSig)> existingSignatures,
            HashSet<string>? fastExactSet = null)
        {
            if (string.IsNullOrEmpty(candidate.Fingerprint)) return true;
            if (fastExactSet != null && fastExactSet.Contains(candidate.Fingerprint)) return true;

            for (int i = 0; i < existingSignatures.Count; i++)
            {
                var ex = existingSignatures[i];
                if (AreQuestionsNearDuplicate(candidate.Fingerprint, ex.Fingerprint, candidate.OptionSig, ex.OptionSig))
                    return true;
            }
            return false;
        }

        public static bool IsDuplicateAgainstSignatures(
            (string Fingerprint, string OptionSig, string ImageIdentity) candidate,
            IReadOnlyList<(string Fingerprint, string OptionSig, string ImageIdentity)> existingSignatures,
            HashSet<(string Fingerprint, string ImageIdentity)>? fastExactSet = null)
        {
            if (string.IsNullOrEmpty(candidate.Fingerprint)) return true;
            if (fastExactSet != null && fastExactSet.Contains((candidate.Fingerprint, candidate.ImageIdentity))) return true;

            for (int i = 0; i < existingSignatures.Count; i++)
            {
                var ex = existingSignatures[i];
                if (AreQuestionsNearDuplicate(
                    candidate.Fingerprint,
                    ex.Fingerprint,
                    candidate.OptionSig,
                    ex.OptionSig,
                    candidate.ImageIdentity,
                    ex.ImageIdentity))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Tìm các câu hỏi bị trùng trong cùng danh mục (giữ câu có QuestionId nhỏ nhất làm bản gốc),
        /// dùng chung đúng quy tắc chống trùng với BankInventoryService và SlotAllocationSolver.
        /// Trả về map: duplicateQuestionId -> originalQuestionId.
        /// </summary>
        public static Dictionary<int, int> FindDuplicateOriginalsByCategory(IEnumerable<QuestionBank> activeQuestions)
        {
            var duplicateToOriginal = new Dictionary<int, int>();
            if (activeQuestions == null) return duplicateToOriginal;

            var byCategory = activeQuestions
                .Where(q => q != null && q.IsActive)
                .GroupBy(q => BuildCategoryGroupKey(QuestionExcelHelper.CanonicalizeCategory(q.Category)), StringComparer.OrdinalIgnoreCase);

            foreach (var group in byCategory)
            {
                var seen = new List<(int QuestionId, string Fingerprint, string OptionSig, string ImageIdentity)>();
                var exactMap = new Dictionary<(string Fingerprint, string ImageIdentity), int>();

                foreach (var q in group.OrderBy(x => x.QuestionId))
                {
                    var fp = NormalizeQuestionFingerprint(q.Content);
                    if (string.IsNullOrEmpty(fp)) continue;

                    var optSig = BuildQuestionOptionSignature(new[] { q.OptionA, q.OptionB, q.OptionC, q.OptionD });
                    var imageId = QuestionExcelHelper.NormalizeImageIdentity(q.ImageUrl);

                    if (exactMap.TryGetValue((fp, imageId), out var exactOrigId))
                    {
                        duplicateToOriginal[q.QuestionId] = exactOrigId;
                        continue;
                    }

                    int? matchedOrigId = null;
                    for (int i = 0; i < seen.Count; i++)
                    {
                        var ex = seen[i];
                        if (AreQuestionsNearDuplicate(fp, ex.Fingerprint, optSig, ex.OptionSig, imageId, ex.ImageIdentity))
                        {
                            matchedOrigId = ex.QuestionId;
                            break;
                        }
                    }

                    if (matchedOrigId.HasValue)
                    {
                        duplicateToOriginal[q.QuestionId] = matchedOrigId.Value;
                        continue;
                    }

                    seen.Add((q.QuestionId, fp, optSig, imageId));
                    exactMap[(fp, imageId)] = q.QuestionId;
                }
            }

            return duplicateToOriginal;
        }

        public static bool TryCanonicalizeLevel(string? rawLevel, out string canonicalLevel)
        {
            canonicalLevel = string.Empty;
            if (string.IsNullOrWhiteSpace(rawLevel)) return false;

            var trimmed = rawLevel.Trim();
            var normalized = NormalizeForMatch(trimmed);
            if (string.IsNullOrEmpty(normalized)) return false;

            foreach (var kv in LevelAliases)
            {
                if (string.Equals(trimmed, kv.Key, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(normalized, NormalizeForMatch(kv.Key), StringComparison.Ordinal))
                {
                    canonicalLevel = kv.Key;
                    return true;
                }

                foreach (var alias in kv.Value)
                {
                    if (string.Equals(trimmed, alias, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(normalized, NormalizeForMatch(alias), StringComparison.Ordinal))
                    {
                        canonicalLevel = kv.Key;
                        return true;
                    }
                }
            }

            return false;
        }

        public static bool TryResolveExplicitLevel(string? rawText, out string canonicalLevel)
        {
            canonicalLevel = "Trung cấp";
            if (string.IsNullOrWhiteSpace(rawText)) return false;

            var trimmed = rawText.Trim();
            var rawLower = trimmed.ToLowerInvariant();
            var normalized = NormalizeForMatch(trimmed);

            if (normalized.Equals("de", StringComparison.Ordinal))
            {
                canonicalLevel = "Sơ cấp";
                return true;
            }
            if (normalized.Equals("kho", StringComparison.Ordinal))
            {
                canonicalLevel = "Cao cấp";
                return true;
            }

            foreach (var kv in LevelAliases)
            {
                var canonicalNorm = NormalizeForMatch(kv.Key);
                if (normalized.Equals(canonicalNorm, StringComparison.Ordinal))
                {
                    canonicalLevel = kv.Key;
                    return true;
                }

                foreach (var alias in kv.Value)
                {
                    if (string.Equals(alias, "de", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(alias, "dễ", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(alias, "kho", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(alias, "khó", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var normAlias = NormalizeForMatch(alias);
                    if (string.IsNullOrEmpty(normAlias)) continue;
                    if (Regex.IsMatch(
                        normalized,
                        $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(normAlias)}(?![\p{{L}}\p{{N}}])"))
                    {
                        canonicalLevel = kv.Key;
                        return true;
                    }
                }
            }

            if (Regex.IsMatch(rawLower, @"(?<![\p{L}\p{N}])dễ(?![\p{L}\p{N}])"))
            {
                canonicalLevel = "Sơ cấp";
                return true;
            }
            if (Regex.IsMatch(rawLower, @"(?<!độ\s+)(?<![\p{L}\p{N}])khó(?![\p{L}\p{N}])"))
            {
                canonicalLevel = "Cao cấp";
                return true;
            }

            return false;
        }

        public static bool ContainsAlias(string source, string alias)
        {
            if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(alias)) return false;

            var rawSource = source.ToLowerInvariant();
            var rawAlias = alias.ToLowerInvariant().Trim();

            if (rawAlias is "c#" or "csharp" or "c sharp")
            {
                return Regex.IsMatch(
                    rawSource,
                    @"(?<![a-z0-9])(?:c#|csharp|c\s+sharp)(?![a-z0-9#])",
                    RegexOptions.IgnoreCase);
            }
            if (rawAlias is "dotnet" or ".net" or ".net core" or "dotnet core")
            {
                return Regex.IsMatch(
                    rawSource,
                    @"(?<![a-z0-9])(?:\.net(?:\s+core)?|dotnet(?:\s+core)?)(?![a-z0-9])",
                    RegexOptions.IgnoreCase);
            }
            if (rawAlias is "it")
            {
                return Regex.IsMatch(
                    rawSource,
                    @"(?<![\p{L}\p{N}])it(?![\p{L}\p{N}])",
                    RegexOptions.IgnoreCase);
            }
            if (rawAlias is "c++" or "cpp")
            {
                return Regex.IsMatch(
                    rawSource,
                    @"(?<![a-z0-9])(?:c\+\+|cpp)(?![a-z0-9+])",
                    RegexOptions.IgnoreCase);
            }

            var normalizedSource = NormalizeForMatch(source);
            var normalizedAlias = NormalizeForMatch(alias);
            if (string.IsNullOrWhiteSpace(normalizedAlias)) return false;

            // Bảo vệ tránh nhầm chuỗi ngắn (VD "db" trong "adblock", "ai" trong "bai")
            if (normalizedAlias.Length <= 3 || rawAlias.Any(ch => !char.IsLetterOrDigit(ch) && !char.IsWhiteSpace(ch)))
            {
                if (rawAlias.Any(ch => !char.IsLetterOrDigit(ch) && !char.IsWhiteSpace(ch)))
                {
                    return Regex.IsMatch(
                        rawSource,
                        $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(rawAlias)}(?![\p{{L}}\p{{N}}])",
                        RegexOptions.IgnoreCase);
                }

                return Regex.IsMatch(
                    normalizedSource,
                    $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(normalizedAlias)}(?![\p{{L}}\p{{N}}])");
            }

            return Regex.IsMatch(
                normalizedSource,
                $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(normalizedAlias)}(?![\p{{L}}\p{{N}}])");
        }

        public static string? ResolveCanonicalCategory(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            var trimmed = value.Trim();

            foreach (var kv in CategoryAliases)
            {
                if (string.Equals(trimmed, kv.Key, StringComparison.OrdinalIgnoreCase))
                    return kv.Key;
            }

            var normalizedTrimmed = NormalizeCategoryForMatch(trimmed);
            foreach (var kv in CategoryAliases)
            {
                foreach (var alias in kv.Value)
                {
                    if (string.Equals(trimmed, alias, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(normalizedTrimmed, NormalizeCategoryForMatch(alias), StringComparison.Ordinal))
                    {
                        return kv.Key;
                    }
                }
            }

            return QuestionExcelHelper.CanonicalizeCategory(trimmed);
        }

        public static bool IsCategoryMatch(string? left, string? right)
        {
            if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
            var lTrim = left.Trim();
            var rTrim = right.Trim();
            if (string.Equals(lTrim, rTrim, StringComparison.OrdinalIgnoreCase)) return true;

            var lCanon = ResolveCanonicalCategory(lTrim);
            var rCanon = ResolveCanonicalCategory(rTrim);
            if (!string.IsNullOrWhiteSpace(lCanon) && !string.IsNullOrWhiteSpace(rCanon) &&
                string.Equals(lCanon, rCanon, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return string.Equals(NormalizeCategoryForMatch(lTrim), NormalizeCategoryForMatch(rTrim), StringComparison.Ordinal);
        }

        /// <summary>
        /// Hàm chuẩn duy nhất kiểm tra câu hỏi trong QuestionBank có đủ điều kiện vào đề thi hay không (Spec mục 3).
        /// </summary>
        public static bool IsValidQuestionForExam(QuestionBank? q)
        {
            if (q == null || !q.IsActive) return false;

            // 2. Category hợp lệ và <= 50 ký tự sau chuẩn hóa
            var canonicalCategory = QuestionExcelHelper.CanonicalizeCategory(q.Category);
            if (string.IsNullOrWhiteSpace(canonicalCategory) || canonicalCategory.Length > 50)
                return false;

            // 3. Content không rỗng
            if (string.IsNullOrWhiteSpace(q.Content))
                return false;

            // 4. OptionA & OptionB bắt buộc <= 500; OptionC & OptionD <= 500 nếu khác null
            if (string.IsNullOrWhiteSpace(q.OptionA) || q.OptionA.Length > 500)
                return false;
            if (string.IsNullOrWhiteSpace(q.OptionB) || q.OptionB.Length > 500)
                return false;
            if (q.OptionC != null && q.OptionC.Length > 500)
                return false;
            if (q.OptionD != null && q.OptionD.Length > 500)
                return false;

            // 5. CorrectOption thuộc A|B|C|D và phương án tương ứng phải tồn tại & không rỗng
            var correct = (q.CorrectOption ?? string.Empty).Trim().ToUpperInvariant();
            if (correct is not ("A" or "B" or "C" or "D"))
                return false;
            if (correct == "C" && string.IsNullOrWhiteSpace(q.OptionC))
                return false;
            if (correct == "D" && string.IsNullOrWhiteSpace(q.OptionD))
                return false;

            // 6. Cấp độ hợp lệ thuộc Sơ cấp | Trung cấp | Cao cấp
            if (!TryCanonicalizeLevel(q.Level, out _))
                return false;

            // 7. ImageUrl (nếu có) dài <= 500 và thỏa IsValidImageUrlOrPath
            if (!string.IsNullOrWhiteSpace(q.ImageUrl))
            {
                if (q.ImageUrl.Trim().Length > 500)
                    return false;
                if (!QuestionExcelHelper.IsValidImageUrlOrPath(q.ImageUrl))
                    return false;
            }

            return true;
        }

        public static BankQuestionCandidate? TryBuildCandidate(QuestionBank q)
        {
            if (!IsValidQuestionForExam(q)) return null;
            if (!TryCanonicalizeLevel(q.Level, out var canonicalLevel)) return null;

            var fp = NormalizeQuestionFingerprint(q.Content);
            if (string.IsNullOrEmpty(fp)) return null;

            var optSig = BuildQuestionOptionSignature(new[] { q.OptionA, q.OptionB, q.OptionC, q.OptionD });
            var canonicalCategory = QuestionExcelHelper.CanonicalizeCategory(q.Category);
            var correct = (q.CorrectOption ?? string.Empty).Trim().ToUpperInvariant();
            var hasImage = !string.IsNullOrWhiteSpace(q.ImageUrl);
            var imageIdentity = QuestionExcelHelper.NormalizeImageIdentity(q.ImageUrl);

            var extraParts = string.Join(" ", new[]
            {
                q.Explanation,
                q.OptionA,
                q.OptionB,
                q.OptionC,
                q.OptionD
            }.Where(s => !string.IsNullOrWhiteSpace(s)));

            return new BankQuestionCandidate
            {
                Entity = q,
                CanonicalCategory = canonicalCategory,
                CanonicalLevel = canonicalLevel,
                CorrectOption = correct,
                HasImage = hasImage,
                ImageIdentity = imageIdentity,
                Fingerprint = fp,
                OptionSig = optSig,
                NormalizedContent = NormalizeForMatch(q.Content),
                NormalizedExtraText = NormalizeForMatch(extraParts)
            };
        }

        public static async Task<List<BankQuestionCandidate>> LoadValidCandidatesAsync(
            QuizDbContext context,
            string? categoryFilter = null,
            CancellationToken cancellationToken = default)
        {
            var rawActive = await context.QuestionBank
                .AsNoTracking()
                .Where(q => q.IsActive)
                .OrderBy(q => q.QuestionId)
                .ToListAsync(cancellationToken);

            var candidates = new List<BankQuestionCandidate>(rawActive.Count);
            foreach (var q in rawActive)
            {
                var candidate = TryBuildCandidate(q);
                if (candidate == null) continue;

                if (!string.IsNullOrWhiteSpace(categoryFilter) &&
                    !IsCategoryMatch(candidate.CanonicalCategory, categoryFilter))
                {
                    continue;
                }

                candidates.Add(candidate);
            }

            return candidates;
        }

        public static List<string> ExtractOptions(QuestionBank q)
        {
            var list = new List<string> { q.OptionA, q.OptionB };
            if (!string.IsNullOrWhiteSpace(q.OptionC)) list.Add(q.OptionC);
            if (!string.IsNullOrWhiteSpace(q.OptionD)) list.Add(q.OptionD);
            return list;
        }

        public static DraftQuestionItem ToDraftQuestionItem(BankQuestionCandidate c)
        {
            return new DraftQuestionItem
            {
                Id = c.QuestionId,
                Text = c.Entity.Content,
                Type = "Multiple Choice",
                Level = c.CanonicalLevel,
                Category = c.CanonicalCategory,
                Options = ExtractOptions(c.Entity),
                Answer = c.CorrectOption,
                ImageUrl = string.IsNullOrWhiteSpace(c.Entity.ImageUrl) ? null : c.Entity.ImageUrl.Trim(),
                BankStatus = "existing"
            };
        }

        public static string BuildDisplayCategoryLabel(IReadOnlyList<string> categories)
        {
            var distinct = categories
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Select(c => c.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (distinct.Count == 0) return "Chưa xác định";
            if (distinct.Count == 1)
                return distinct[0].Length > 50 ? distinct[0].Substring(0, 50).Trim() : distinct[0];
            if (distinct.Count > 3) return "Tổng hợp";

            var joined = string.Join(" & ", distinct);
            if (joined.Length <= 50) return joined;
            return "Tổng hợp";
        }

        public static string ResolveMajorityLevel(IReadOnlyDictionary<string, int> counts, string fallbackLevel = "Trung cấp")
        {
            if (counts == null || counts.Count == 0)
                return TryCanonicalizeLevel(fallbackLevel, out var fb) ? fb : "Trung cấp";

            int maxCount = counts.Values.Max();
            var topLevels = CanonicalLevelsOrder
                .Where(l => counts.TryGetValue(l, out var c) && c == maxCount)
                .ToList();

            if (topLevels.Count == 1) return topLevels[0];
            if (topLevels.Contains("Trung cấp")) return "Trung cấp";
            return topLevels.FirstOrDefault() ?? (TryCanonicalizeLevel(fallbackLevel, out var fb2) ? fb2 : "Trung cấp");
        }

        public static string BuildDistributionSummary(IReadOnlyDictionary<string, int> counts)
        {
            var parts = CanonicalLevelsOrder
                .Where(l => counts.TryGetValue(l, out var c) && c > 0)
                .Select(l => $"{counts[l]} {l}")
                .ToList();
            return string.Join(", ", parts);
        }
    }

    public sealed class BankInventoryService
    {
        private readonly QuizDbContext _context;

        public BankInventoryService(QuizDbContext context)
        {
            _context = context;
        }

        public async Task<BankInventoryDto> GetInventoryAsync(
            string? categoryFilter = null,
            CancellationToken cancellationToken = default)
        {
            var candidates = await QuestionBankCandidateLoader.LoadValidCandidatesAsync(
                _context,
                categoryFilter,
                cancellationToken);
            return BuildInventoryFromCandidates(candidates);
        }

        public static BankInventoryDto BuildInventoryFromCandidates(
            IEnumerable<BankQuestionCandidate> candidates,
            IEnumerable<string>? filterCategories = null)
        {
            var filterList = filterCategories?
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .ToList();

            var filtered = (filterList != null && filterList.Count > 0)
                ? candidates.Where(c => filterList.Any(fc => QuestionBankCandidateLoader.IsCategoryMatch(c.CanonicalCategory, fc)))
                : candidates;

            var list = filtered.ToList();
            var categoryDtos = list
                .GroupBy(c => QuestionBankCandidateLoader.BuildCategoryGroupKey(c.CanonicalCategory), StringComparer.OrdinalIgnoreCase)
                .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                .Select(g =>
                {
                    // Khớp cùng quy tắc chống trùng với SlotAllocationSolver để số tồn kho khớp 100% với số câu có thể bốc vào đề
                    var seenSigs = new List<(string Fingerprint, string OptionSig, string ImageIdentity)>();
                    var seenFps = new HashSet<(string Fingerprint, string ImageIdentity)>();
                    var uniqueItems = new List<BankQuestionCandidate>();
                    int duplicateSkipped = 0;

                    foreach (var item in g.OrderBy(c => c.QuestionId))
                    {
                        if (QuestionBankCandidateLoader.IsDuplicateAgainstSignatures((item.Fingerprint, item.OptionSig, item.ImageIdentity), seenSigs, seenFps))
                        {
                            duplicateSkipped++;
                            continue;
                        }

                        seenSigs.Add((item.Fingerprint, item.OptionSig, item.ImageIdentity));
                        seenFps.Add((item.Fingerprint, item.ImageIdentity));
                        uniqueItems.Add(item);
                    }

                    var byLevel = new Dictionary<string, int>(StringComparer.Ordinal);
                    var byLevelWithImages = new Dictionary<string, int>(StringComparer.Ordinal);
                    foreach (var lvl in QuestionBankCandidateLoader.CanonicalLevelsOrder)
                    {
                        byLevel[lvl] = uniqueItems.Count(i => i.CanonicalLevel == lvl);
                        byLevelWithImages[lvl] = uniqueItems.Count(i => i.CanonicalLevel == lvl && i.HasImage);
                    }

                    return new CategoryInventoryDto
                    {
                        Category = uniqueItems[0].CanonicalCategory,
                        Total = uniqueItems.Count,
                        WithImages = uniqueItems.Count(i => i.HasImage),
                        ByLevel = byLevel,
                        ByLevelWithImages = byLevelWithImages,
                        DuplicateCount = duplicateSkipped
                    };
                })
                .ToList();

            return new BankInventoryDto
            {
                TotalValidQuestions = categoryDtos.Sum(c => c.Total),
                TotalWithImages = categoryDtos.Sum(c => c.WithImages),
                TotalDuplicateQuestions = categoryDtos.Sum(c => c.DuplicateCount),
                Categories = categoryDtos
            };
        }

        public static string BuildInventorySummaryForPrompt(BankInventoryDto inventory)
        {
            if (inventory.Categories.Count == 0)
                return "Kho câu hỏi hiện đang trống (0 câu hợp lệ).";

            var lines = inventory.Categories.Select(c =>
            {
                int easy = c.ByLevel.GetValueOrDefault("Sơ cấp");
                int mid = c.ByLevel.GetValueOrDefault("Trung cấp");
                int hard = c.ByLevel.GetValueOrDefault("Cao cấp");
                return $"{c.Category}: {c.Total} câu (Sơ cấp: {easy}, Trung cấp: {mid}, Cao cấp: {hard}, Có ảnh: {c.WithImages})";
            });
            return string.Join("; ", lines);
        }

        public static string BuildHumanReadableInventoryMessage(BankInventoryDto inventory, string? requestedCategory = null)
        {
            if (!string.IsNullOrWhiteSpace(requestedCategory) && inventory.Categories.Count == 0)
            {
                return $"Hiện Ngân hàng câu hỏi chưa có câu hỏi hợp lệ nào cho chủ đề \"{requestedCategory}\".";
            }

            if (inventory.Categories.Count == 0)
            {
                return "Ngân hàng câu hỏi hiện chưa có câu hỏi hợp lệ nào để tạo đề.";
            }

            var sb = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(requestedCategory) && inventory.Categories.Count == 1)
            {
                var cat = inventory.Categories[0];
                string dupNote = cat.DuplicateCount > 0 ? $", đã loại {cat.DuplicateCount} câu trùng lặp" : string.Empty;
                sb.AppendLine($"Tồn kho hợp lệ của chủ đề **{cat.Category}**: tổng **{cat.Total} câu** (trong đó **{cat.WithImages} câu có hình ảnh**{dupNote}):");
                sb.AppendLine($"- Sơ cấp: {cat.ByLevel.GetValueOrDefault("Sơ cấp")} câu ({cat.ByLevelWithImages.GetValueOrDefault("Sơ cấp")} có ảnh)");
                sb.AppendLine($"- Trung cấp: {cat.ByLevel.GetValueOrDefault("Trung cấp")} câu ({cat.ByLevelWithImages.GetValueOrDefault("Trung cấp")} có ảnh)");
                sb.Append($"- Cao cấp: {cat.ByLevel.GetValueOrDefault("Cao cấp")} câu ({cat.ByLevelWithImages.GetValueOrDefault("Cao cấp")} có ảnh)");
                return sb.ToString();
            }

            string totalDupNote = inventory.TotalDuplicateQuestions > 0
                ? $" · đã loại {inventory.TotalDuplicateQuestions} câu trùng lặp"
                : string.Empty;
            sb.AppendLine($"Ngân hàng câu hỏi hiện có **{inventory.TotalValidQuestions} câu hợp lệ** thuộc **{inventory.Categories.Count} chủ đề** (**{inventory.TotalWithImages} câu có hình ảnh**{totalDupNote}):");
            foreach (var cat in inventory.Categories)
            {
                string catDupNote = cat.DuplicateCount > 0 ? $", Trùng loại: {cat.DuplicateCount}" : string.Empty;
                sb.AppendLine($"- **{cat.Category}**: {cat.Total} câu (Sơ cấp: {cat.ByLevel.GetValueOrDefault("Sơ cấp")}, Trung cấp: {cat.ByLevel.GetValueOrDefault("Trung cấp")}, Cao cấp: {cat.ByLevel.GetValueOrDefault("Cao cấp")}, Ảnh: {cat.WithImages}{catDupNote})");
            }
            return sb.ToString().TrimEnd();
        }
    }
}
