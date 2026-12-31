using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace QuizApi.Services.ExamAssistant
{
    public static class ConstraintSignalExtractor
    {
        public static readonly Regex UnsupportedPercentageConstraintRegex = new(
            @"(?:không\s+quá|tối\s+đa|ít\s+nhất|tập\s+trung|chiếm|khoảng)\s*\d+\s*%",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static readonly Regex UnsupportedNegativeQualitativeRegex = new(
            @"(?:tránh(?:\s+những|\s+các)?\s+câu\s+(?:quá\s+)?(?:dễ|khó|dài|ngắn|lý\s+thuyết|thực\s+hành)|hạn\s+chế\s+câu\s+(?:quá\s+)?(?:dễ|khó|dài|ngắn|lý\s+thuyết|thực\s+hành)|không\s+lấy\s+câu\s+(?:quá\s+)?(?:dễ|khó|dài|ngắn|lý\s+thuyết)|loại\s+trừ\s+câu\s+(?:quá\s+)?(?:dễ|khó|dài|lý\s+thuyết))",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex MaximizeLevelRegex = new(
            @"(?:(?:nhiều|càng\s+nhiều)\s+(?:câu\s+)?(sơ\s+cấp|so\s+cap|trung\s+cấp|trung\s+cap|cao\s+cấp|cao\s+cap|dễ|khó|nâng\s+cao|cơ\s+bản|trung\s+bình)\s+nhất(?:\s+có\s+thể)?|tối\s+đa\s+(?:câu\s+)?(sơ\s+cấp|so\s+cap|trung\s+cấp|trung\s+cap|cao\s+cấp|cao\s+cap|dễ|khó|nâng\s+cao|cơ\s+bản|trung\s+bình)|(?:ưu\s+tiên|nghiêng\s+về|chủ\s+yếu(?:\s+là)?)\s+(?:câu\s+)?(sơ\s+cấp|so\s+cap|trung\s+cấp|trung\s+cap|cao\s+cấp|cao\s+cap|dễ|khó|nâng\s+cao|cơ\s+bản|trung\s+bình))",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex OnlyImageRegex = new(
            @"(?:chỉ\s+(?:lấy\s+)?(?:các\s+|những\s+)?câu(?:\s+hỏi)?\s+(?:có|kèm)\s+(?:hình\s+ảnh|hình\s+vẽ|ảnh)|toàn\s+bộ\s+câu(?:\s+hỏi)?\s+(?:có|kèm)\s+(?:hình\s+ảnh|hình\s+vẽ|ảnh)|100%\s+câu\s+(?:có\s+)?(?:hình\s+ảnh|ảnh)|chỉ\s+câu\s+(?:có\s+)?(?:hình\s+ảnh|ảnh))",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex ExcludeImageRegex = new(
            @"(?:không\s+(?:lấy\s+|chọn\s+)?câu(?:\s+hỏi)?\s+(?:có|kèm)\s+(?:hình\s+ảnh|hình\s+vẽ|ảnh)|không\s+(?:có\s+)?(?:hình\s+ảnh|ảnh)|loại\s+bỏ\s+câu(?:\s+hỏi)?\s+(?:có\s+)?(?:hình\s+ảnh|ảnh)|chỉ\s+(?:lấy\s+)?câu\s+(?:dạng\s+)?chữ)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex PreferImageRegex = new(
            @"(?:ưu\s+tiên\s+(?:các\s+|những\s+)?câu(?:\s+hỏi)?\s+(?:có|kèm)\s+(?:hình\s+ảnh|hình\s+vẽ|ảnh)|ưu\s+tiên\s+(?:có\s+)?(?:hình\s+ảnh|ảnh)|nhiều\s+câu(?:\s+hỏi)?\s+(?:có|kèm)\s+(?:hình\s+ảnh|hình\s+vẽ|ảnh)\s+nhất(?:\s+có\s+thể)?)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex MinImageStrictRegex = new(
            @"(?:ít\s+nhất|tối\s+thiểu|bắt\s+buộc(?:\s+có)?|phải\s+có)\s+(\d+)\s*câu(?:\s+hỏi)?\s+(?:có|kèm)\s+(?:hình\s+ảnh|hình\s+vẽ|ảnh)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex MinImageFlexibleRegex = new(
            @"(?:(?:trong\s+đó\s+có|khoảng|ưu\s+tiên\s+có(?:\s+khoảng)?|có\s+khoảng)\s+(\d+)\s*câu(?:\s+hỏi)?\s+(?:có|kèm)\s+(?:hình\s+ảnh|hình\s+vẽ|ảnh)|(?:toàn\s+đề\s+|tổng\s+cộng\s+)?có\s+(\d+)\s*câu(?:\s+hỏi)?\s+(?:có|kèm)\s+(?:hình\s+ảnh|hình\s+vẽ|ảnh))",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex StrictKeywordRegex = new(
            @"(?:chỉ\s+(?:lấy\s+)?(?:các\s+|những\s+)?(?:câu(?:\s+hỏi)?\s+)?(?:về|liên\s+quan\s+(?:đến|tới)|chứa\s+từ\s+khóa|thuộc\s+chuyên\s+đề))\s+([^,.;!?]+)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex PreferKeywordRegex = new(
            @"(?:(?:về|liên\s+quan\s+(?:đến|tới)|tập\s+trung\s+vào|chuyên\s+đề|chứa\s+từ\s+khóa)\s+)([^,.;!?]+)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex AndKeywordCueRegex = new(
            @"(?:kết\s+hợp\s+cả|cả\s+.+?\s+(?:lẫn|và)\s+|đồng\s+thời\s+(?:về|chứa)\s+)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex SoftFillCueRegex = new(
            @"(?:nhiều\s+.+?\s+nhất(?:\s+có\s+thể)?|tối\s+đa\s+(?:câu\s+)?(?:sơ|trung|cao|dễ|khó)|ưu\s+tiên|khoảng|nghiêng\s+về|chủ\s+yếu|thiếu\s+thì\s+bù)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex StrictCueRegex = new(
            @"(?:chỉ\s+lấy|toàn\s+bộ|100%|bắt\s+buộc|chia\s+đều\s+đúng\s+bằng\s+nhau)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex CompositeAllCategoriesRegex = new(
            @"(?:đề\s+tổng\s+hợp|tổng\s+hợp\s+(?:tất\s+cả|các\s+môn|nhiều\s+chủ\s+đề|\d+\s*câu)|trộn\s+tất\s+cả(?:\s+môn|\s+chủ\s+đề)?|nhiều\s+chủ\s+đề)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static ConstraintSignalSet Extract(string? rawUserMsg, IReadOnlyList<string> allowedCategories)
        {
            var signals = new ConstraintSignalSet();
            if (string.IsNullOrWhiteSpace(rawUserMsg)) return signals;

            string text = rawUserMsg.Trim().Normalize(NormalizationForm.FormC);

            // Kiểm tra ràng buộc phức tạp chưa hỗ trợ (phủ định định tính / tỷ lệ %)
            var pctMatch = UnsupportedPercentageConstraintRegex.Match(text);
            if (pctMatch.Success)
            {
                signals.HasUnsupportedComplexConstraint = true;
                signals.UnsupportedConstraintDetail = pctMatch.Value;
            }
            var negMatch = UnsupportedNegativeQualitativeRegex.Match(text);
            if (negMatch.Success)
            {
                signals.HasUnsupportedComplexConstraint = true;
                signals.UnsupportedConstraintDetail = negMatch.Value;
            }

            // 1. TimeLimit
            var timeReq = ParseTimeLimit(text);
            if (timeReq.HasTimeRequest && !timeReq.IsRelative && timeReq.TargetMinutes.HasValue)
            {
                signals.TimeLimitMinutes = timeReq.TargetMinutes.Value;
                if (timeReq.TargetMinutes.Value < 15 || timeReq.TargetMinutes.Value > 120)
                {
                    signals.HasInvalidTimeLimit = true;
                }
            }

            // 2. ImagePreference & MinImageCount
            if (OnlyImageRegex.IsMatch(text))
            {
                signals.ImagePreference = ImagePreference.OnlyImage;
            }
            else if (ExcludeImageRegex.IsMatch(text))
            {
                signals.ImagePreference = ImagePreference.ExcludeImage;
            }
            else if (PreferImageRegex.IsMatch(text))
            {
                signals.ImagePreference = ImagePreference.PreferImage;
            }

            var minImgStrict = MinImageStrictRegex.Match(text);
            if (minImgStrict.Success && int.TryParse(minImgStrict.Groups[1].Value, out int minImgStrictVal) && minImgStrictVal > 0)
            {
                signals.MinImageCount = minImgStrictVal;
                signals.MinImageFillPolicy = FillPolicy.Strict;
            }
            else
            {
                var minImgFlex = MinImageFlexibleRegex.Match(text);
                if (minImgFlex.Success)
                {
                    var valStr = !string.IsNullOrEmpty(minImgFlex.Groups[1].Value)
                        ? minImgFlex.Groups[1].Value
                        : minImgFlex.Groups[2].Value;
                    if (int.TryParse(valStr, out int minImgFlexVal) && minImgFlexVal > 0)
                    {
                        signals.MinImageCount = minImgFlexVal;
                        signals.MinImageFillPolicy = FillPolicy.Flexible;
                    }
                }
            }

            // 3. Soft/Strict cues & MaximizeLevel
            signals.HasSoftFillCue = SoftFillCueRegex.IsMatch(text);
            signals.HasStrictCue = StrictCueRegex.IsMatch(text);

            var maxMatch = MaximizeLevelRegex.Match(text);
            if (maxMatch.Success)
            {
                var lvlRaw = !string.IsNullOrEmpty(maxMatch.Groups[1].Value) ? maxMatch.Groups[1].Value
                    : !string.IsNullOrEmpty(maxMatch.Groups[2].Value) ? maxMatch.Groups[2].Value
                    : maxMatch.Groups[3].Value;
                if (QuestionBankCandidateLoader.TryCanonicalizeLevel(lvlRaw, out var canonMax))
                {
                    signals.MaximizeLevel = canonMax;
                    signals.ExpectedFillPolicy = FillPolicy.Flexible;
                }
            }

            // 4. ParseLevelDistribution + ExplicitTotal (xóa cụm ảnh trước để "5 câu ảnh" không bị đếm thành total)
            string textWithoutImgCounts = MinImageStrictRegex.Replace(text, " ");
            textWithoutImgCounts = MinImageFlexibleRegex.Replace(textWithoutImgCounts, " ");

            // Tìm CategorySlices với thứ tự xuất hiện trong prompt
            var matchedCats = FindCategoriesInOrder(text, allowedCategories);
            if (matchedCats.Count == 0 && CompositeAllCategoriesRegex.IsMatch(text))
            {
                signals.IsAllCategoriesComposite = true;
            }

            // Kiểm tra số câu riêng cho từng category (VD "10 câu C# và 10 câu SQL")
            if (matchedCats.Count >= 2)
            {
                bool allExplicit = true;
                foreach (var (cat, pos, aliasLen) in matchedCats)
                {
                    int? perCatCount = TryExtractCountAdjacentToCategory(text, pos, aliasLen);
                    signals.CategorySlices.Add((cat, perCatCount));
                    if (!perCatCount.HasValue) allExplicit = false;
                }

                bool hasSoftCross = Regex.IsMatch(text, @"(?:khoảng|thiếu\s+thì\s+bù(?:\s+chéo)?|tự\s+cân\s+bằng)", RegexOptions.IgnoreCase);
                bool hasStrictEqual = Regex.IsMatch(text, @"chia\s+đều\s+đúng\s+bằng\s+nhau", RegexOptions.IgnoreCase);

                if (hasStrictEqual)
                {
                    signals.CrossCategoryFillPolicy = FillPolicy.Strict;
                }
                else if (allExplicit && !hasSoftCross)
                {
                    signals.CrossCategoryFillPolicy = FillPolicy.Strict;
                }
                else
                {
                    signals.CrossCategoryFillPolicy = FillPolicy.Flexible;
                }
            }
            else if (matchedCats.Count == 1)
            {
                signals.CategorySlices.Add((matchedCats[0].Category, null));
            }

            // Phân bổ độ khó & tổng số câu
            var (dist, explicitTotal) = ParseLevelDistribution(textWithoutImgCounts);
            foreach (var kv in dist)
            {
                signals.ExactDistribution[kv.Key] = kv.Value;
            }

            if (explicitTotal.HasValue)
            {
                signals.TotalCount = explicitTotal.Value;
            }
            else if (signals.CategorySlices.Count >= 2 && signals.CategorySlices.All(s => s.Count.HasValue))
            {
                signals.TotalCount = signals.CategorySlices.Sum(s => s.Count!.Value);
            }
            else if (dist.Count > 0)
            {
                signals.TotalCount = dist.Values.Sum();
            }

            // Xác định FillPolicy kỳ vọng cho độ khó
            if (dist.Count == 0 && signals.MaximizeLevel == null &&
                QuestionBankCandidateLoader.TryResolveExplicitLevel(text, out var explicitSingleLvl))
            {
                signals.ExplicitSingleLevel = explicitSingleLvl;
            }

            if (signals.ExpectedFillPolicy == null)
            {
                if (signals.MaximizeLevel != null)
                {
                    signals.ExpectedFillPolicy = FillPolicy.Flexible;
                }
                else if (dist.Count > 0 && Regex.IsMatch(text, @"(?:ưu\s+tiên|khoảng)\s+\d+\s*(?:câu\s+)?(?:sơ|trung|cao|dễ|khó)", RegexOptions.IgnoreCase))
                {
                    signals.ExpectedFillPolicy = FillPolicy.Flexible;
                }
                else if (dist.Count > 0 || QuestionBankCandidateLoader.TryResolveExplicitLevel(text, out _))
                {
                    signals.ExpectedFillPolicy = FillPolicy.Strict;
                }
            }

            // 5. Keywords, KeywordMatchMode, KeywordOperator
            ExtractKeywords(text, allowedCategories, signals);

            return signals;
        }

        private static void ExtractKeywords(
            string text,
            IReadOnlyList<string> allowedCategories,
            ConstraintSignalSet signals)
        {
            Match? kwMatch = StrictKeywordRegex.Match(text);
            if (kwMatch.Success)
            {
                signals.KeywordMatchMode = KeywordMatchMode.Strict;
            }
            else
            {
                kwMatch = PreferKeywordRegex.Match(text);
                if (kwMatch.Success)
                {
                    signals.KeywordMatchMode = KeywordMatchMode.Prefer;
                }
            }

            if (kwMatch == null || !kwMatch.Success) return;

            string rawChunk = kwMatch.Groups[1].Value.Trim();
            // Cắt bỏ các mệnh đề điều kiện theo sau (VD "ưu tiên...", "chỉ lấy...", "trong đó...", "có ít nhất...")
            rawChunk = Regex.Split(
                rawChunk,
                @"\b(?:ưu\s+tiên|chỉ\s+lấy|không\s+lấy|trong\s+đó|có\s+ít\s+nhất|ít\s+nhất|tối\s+thiểu|khoảng|thời\s+gian|\d+\s*(?:câu|phút))\b",
                RegexOptions.IgnoreCase)[0].Trim();

            if (string.IsNullOrWhiteSpace(rawChunk)) return;

            bool isAnd = AndKeywordCueRegex.IsMatch(text);
            signals.KeywordOperator = isAnd ? KeywordOperator.And : KeywordOperator.Or;

            // Tách theo "và", "lẫn", "hoặc", ",", "&" nhưng giữ nguyên "Async/Await"
            var rawTokens = Regex.Split(rawChunk, @"\s*(?:,|\bvà\b|\blẫn\b|\bhoặc\b|\band\b|\bor\b|\bcả\b)\s*", RegexOptions.IgnoreCase);
            foreach (var tok in rawTokens)
            {
                var cleaned = tok.Trim().Trim('.', ';', ':', '"', '\'', '(', ')');
                if (string.IsNullOrWhiteSpace(cleaned) || cleaned.Length < 2) continue;
                // Loại bỏ các từ nhiễu kiểu "các câu", "độ khó", "hình ảnh"
                var norm = QuestionBankCandidateLoader.NormalizeForMatch(cleaned);
                if (norm is "hinh anh" or "anh" or "do kho" or "so cap" or "trung cap" or "cao cap" or "ket hop")
                    continue;
                if (allowedCategories.Any(c => string.Equals(c, cleaned, StringComparison.OrdinalIgnoreCase)))
                    continue;

                if (!signals.Keywords.Contains(cleaned, StringComparer.OrdinalIgnoreCase))
                {
                    signals.Keywords.Add(cleaned);
                }
            }
        }

        public static List<(string Category, int Position, int Length)> FindCategoriesInOrder(
            string text,
            IReadOnlyList<string> allowedCategories)
        {
            var found = new List<(string Category, int Position, int Length)>();
            if (string.IsNullOrWhiteSpace(text)) return found;

            var candidateCatalog = new List<(string Canonical, List<string> Aliases)>();
            var addedCanon = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1. Ưu tiên các danh mục thật có trong DB (sắp xếp dài nhất trước để "ASP.NET Core" khớp trước ".NET Core")
            foreach (var dbCat in allowedCategories.Where(c => !string.IsNullOrWhiteSpace(c)).OrderByDescending(c => c.Length))
            {
                var canonical = QuestionBankCandidateLoader.ResolveCanonicalCategory(dbCat) ?? dbCat.Trim();
                if (!addedCanon.Add(canonical)) continue;

                var aliases = new List<string> { dbCat.Trim() };
                if (QuestionBankCandidateLoader.CategoryAliases.TryGetValue(canonical, out var knownAliases))
                {
                    aliases.AddRange(knownAliases);
                }
                candidateCatalog.Add((dbCat.Trim(), aliases.Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(a => a.Length).ToList()));
            }

            // 2. Bổ sung CategoryAliases mặc định chưa có trong DB (VD "Toán" để Fast-path trả thiếu ngay không cần gọi Groq)
            foreach (var kv in QuestionBankCandidateLoader.CategoryAliases.OrderByDescending(k => k.Key.Length))
            {
                if (!addedCanon.Add(kv.Key)) continue;
                var aliases = new List<string> { kv.Key };
                aliases.AddRange(kv.Value);
                candidateCatalog.Add((kv.Key, aliases.Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(a => a.Length).ToList()));
            }

            var occupiedSpans = new List<(int Start, int End)>();

            foreach (var (canonical, aliases) in candidateCatalog)
            {
                int bestPos = int.MaxValue;
                int bestLen = 0;

                foreach (var alias in aliases)
                {
                    var match = FindAliasMatchSpan(text, alias);
                    if (!match.HasValue) continue;
                    bool overlaps = occupiedSpans.Any(s => match.Value.Start < s.End && s.Start < match.Value.Start + match.Value.Length);
                    if (overlaps) continue;

                    if (match.Value.Start < bestPos || (match.Value.Start == bestPos && match.Value.Length > bestLen))
                    {
                        bestPos = match.Value.Start;
                        bestLen = match.Value.Length;
                    }
                }

                if (bestPos != int.MaxValue)
                {
                    found.Add((canonical, bestPos, bestLen));
                    occupiedSpans.Add((bestPos, bestPos + bestLen));
                }
            }

            return found.OrderBy(x => x.Position).ToList();
        }

        private static (int Start, int Length)? FindAliasMatchSpan(string source, string alias)
        {
            if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(alias)) return null;
            var rawAlias = alias.Trim().ToLowerInvariant();

            string pattern;
            if (rawAlias is "c#" or "csharp" or "c sharp")
            {
                pattern = @"(?<![a-z0-9])(?:c#|csharp|c\s+sharp)(?![a-z0-9#])";
            }
            else if (rawAlias is "dotnet" or ".net" or ".net core" or "dotnet core")
            {
                pattern = @"(?<![a-z0-9])(?:\.net(?:\s+core)?|dotnet(?:\s+core)?)(?![a-z0-9])";
            }
            else if (rawAlias is "c++" or "cpp")
            {
                pattern = @"(?<![a-z0-9])(?:c\+\+|cpp)(?![a-z0-9+])";
            }
            else
            {
                pattern = $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(rawAlias)}(?![\p{{L}}\p{{N}}])";
            }

            var m = Regex.Match(source, pattern, RegexOptions.IgnoreCase);
            if (m.Success) return (m.Index, m.Length);

            // Thử không dấu + đồng nhất i/y tiếng Việt nếu alias có chữ tiếng Việt (nhưng tránh "toan" khớp vào "toàn bộ")
            if (rawAlias.Any(ch => ch > 127) && rawAlias != "toán")
            {
                var foldedSource = QuestionBankCandidateLoader.FoldVietnameseIY(
                    QuestionBankCandidateLoader.RemoveDiacriticsAndLower(source));
                var foldedAlias = QuestionBankCandidateLoader.FoldVietnameseIY(
                    QuestionBankCandidateLoader.RemoveDiacriticsAndLower(alias));
                var fm = Regex.Match(foldedSource, $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(foldedAlias)}(?![\p{{L}}\p{{N}}])");
                if (fm.Success) return (fm.Index, fm.Length);
            }

            return null;
        }

        private static int? TryExtractCountAdjacentToCategory(string text, int catPos, int catLen)
        {
            // Pattern trước category: "10 câu C#", "10 C#" (không cắt dấu '-' của số âm như "-10 câu C#")
            string before = text.Substring(Math.Max(0, catPos - 25), Math.Min(25, catPos));
            var beforeMatch = Regex.Match(
                before,
                @"(?<![\p{L}\d\-−])(\d+)\s*(?:câu(?:\s+hỏi)?\s+|questions?\s+)?$",
                RegexOptions.IgnoreCase);
            if (beforeMatch.Success && int.TryParse(beforeMatch.Groups[1].Value, out int cBefore) && cBefore > 0)
            {
                return cBefore;
            }

            // Pattern sau category: "C# 10 câu", "C#: 10 câu", "C# - 10 câu", "C# (10 câu)" (không nhầm "C# -20 câu")
            int afterStart = Math.Min(text.Length, catPos + catLen);
            string after = text.Substring(afterStart, Math.Min(25, text.Length - afterStart));
            if (Regex.IsMatch(after, @"^\s*[-−]\d"))
            {
                return null;
            }
            var afterMatch = Regex.Match(
                after,
                @"^\s*(?::|-\s+|\(|gồm)?\s*(?<![\-−])(\d+)\s*(?:câu|cau|questions?)\b",
                RegexOptions.IgnoreCase);
            if (afterMatch.Success && int.TryParse(afterMatch.Groups[1].Value, out int cAfter) && cAfter > 0)
            {
                return cAfter;
            }

            return null;
        }

        public static (Dictionary<string, int> Distribution, int? ExplicitTotal) ParseLevelDistribution(string message)
        {
            var distribution = new Dictionary<string, int>(StringComparer.Ordinal);
            if (string.IsNullOrWhiteSpace(message))
                return (distribution, null);

            var aliasToCanonical = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in QuestionBankCandidateLoader.LevelAliases)
            {
                foreach (var alias in kv.Value)
                {
                    aliasToCanonical[alias] = kv.Key;
                }
            }

            var sortedAliases = aliasToCanonical.Keys
                .OrderByDescending(k => k.Length)
                .Select(Regex.Escape);
            string levelPattern = string.Join("|", sortedAliases);

            string remaining = message;
            var matchedSpans = new List<(int Start, int Length)>();
            int? invalidCountFromLevel = null;

            var numBeforeLevel = new Regex(
                $@"(?<![\p{{L}}\d])([-−]?\d+)\s*(?:(?:câu|cau)(?:\s+hỏi)?\s+|questions?\s+)?({levelPattern})(?![\p{{L}}\d])",
                RegexOptions.IgnoreCase);

            foreach (Match m in numBeforeLevel.Matches(message))
            {
                var rawNum = m.Groups[1].Value.Replace('−', '-');
                if (int.TryParse(rawNum, out int count) &&
                    aliasToCanonical.TryGetValue(m.Groups[2].Value.Trim(), out var canonical))
                {
                    if (count > 0)
                    {
                        distribution[canonical] = distribution.GetValueOrDefault(canonical) + count;
                        matchedSpans.Add((m.Index, m.Length));
                    }
                    else
                    {
                        invalidCountFromLevel ??= count;
                    }
                }
            }

            var levelBeforeNum = new Regex(
                $@"(?<![\p{{L}}\d])({levelPattern})\s*(?::|-\s+|=|\blà\b|\bgồm\b)?\s*([-−]?\d+)(?!\d)(?!\s*(?:phút|phut|p(?![\p{{L}}\d])|mins?|minutes?|giờ|gio|tiếng|tieng|h(?![\p{{L}}\d])|điểm|diem))\s*(?:câu|cau|câu hỏi|questions?)?(?![\p{{L}}\d])",
                RegexOptions.IgnoreCase);

            foreach (Match m in levelBeforeNum.Matches(message))
            {
                bool overlaps = matchedSpans.Any(s => m.Index < s.Start + s.Length && s.Start < m.Index + m.Length);
                if (overlaps) continue;

                var rawNum = m.Groups[2].Value.Replace('−', '-');
                if (int.TryParse(rawNum, out int count) &&
                    aliasToCanonical.TryGetValue(m.Groups[1].Value.Trim(), out var canonical))
                {
                    if (count > 0)
                    {
                        distribution[canonical] = distribution.GetValueOrDefault(canonical) + count;
                        matchedSpans.Add((m.Index, m.Length));
                    }
                    else
                    {
                        invalidCountFromLevel ??= count;
                    }
                }
            }

            if (matchedSpans.Count > 0)
            {
                var sb = new StringBuilder(message);
                foreach (var span in matchedSpans.OrderByDescending(s => s.Start))
                {
                    sb.Remove(span.Start, span.Length);
                }
                remaining = sb.ToString();
            }

            int? explicitTotal = ParseRequestedQuestionCount(remaining) ?? invalidCountFromLevel;
            return (distribution, explicitTotal);
        }

        public static int? ParseRequestedQuestionCount(string? message)
        {
            if (string.IsNullOrWhiteSpace(message)) return null;

            // Nhận diện số câu âm (VD: "-20 câu", "−20 câu", "âm 20 câu") mà không nhầm với "C# - 20 câu" hay "10-20 câu"
            var negativeMatch = Regex.Match(
                message,
                @"(?<![\p{L}\d])(?:[-−](\d+)|âm\s+(\d+))\s*(?:câu(?:\s+hỏi)?|cau(?:\s+hoi)?|questions?)(?![\p{L}\d])",
                RegexOptions.IgnoreCase);
            if (negativeMatch.Success)
            {
                var digits = !string.IsNullOrEmpty(negativeMatch.Groups[1].Value)
                    ? negativeMatch.Groups[1].Value
                    : negativeMatch.Groups[2].Value;
                if (int.TryParse(digits, out int negMag))
                {
                    return -Math.Abs(negMag);
                }
            }

            var match = Regex.Match(
                message,
                @"(?<![\p{L}\d])(\d+)\s*(?:câu(?:\s+hỏi)?|cau(?:\s+hoi)?|questions?)(?![\p{L}\d])",
                RegexOptions.IgnoreCase);
            if (match.Success && int.TryParse(match.Groups[1].Value, out int count))
            {
                return count;
            }
            return null;
        }

        public sealed class ParsedTimeLimit
        {
            public bool HasTimeRequest { get; init; }
            public bool IsRelative { get; init; }
            public int? TargetMinutes { get; init; }
            public int DeltaMinutes { get; init; }
        }

        public static ParsedTimeLimit ParseTimeLimit(string? message)
        {
            if (string.IsNullOrWhiteSpace(message))
                return new ParsedTimeLimit();

            string normalized = message.Trim().Normalize(NormalizationForm.FormC);
            int? parsedMinutes = null;

            var hourMinuteMatch = Regex.Match(
                normalized,
                @"(?<![\p{L}\d])(\d+)\s*(?:giờ|gio|tiếng|tieng|h)\s*(\d+)\s*(?:phút|phut|p|mins?|minutes?)?(?![\p{L}\d])",
                RegexOptions.IgnoreCase);
            if (hourMinuteMatch.Success &&
                int.TryParse(hourMinuteMatch.Groups[1].Value, out int hmHours) &&
                int.TryParse(hourMinuteMatch.Groups[2].Value, out int hmMins) &&
                hmMins < 60)
            {
                parsedMinutes = (hmHours * 60) + hmMins;
            }

            if (!parsedMinutes.HasValue)
            {
                var hourMatch = Regex.Match(
                    normalized,
                    @"(?<![\p{L}\d])(\d+(?:[.,]\d+)?)\s*(?:giờ|gio|tiếng|tieng|h)(?![\p{L}\d])",
                    RegexOptions.IgnoreCase);
                if (hourMatch.Success &&
                    double.TryParse(hourMatch.Groups[1].Value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double hours))
                {
                    parsedMinutes = (int)Math.Round(hours * 60);
                }
            }

            if (!parsedMinutes.HasValue)
            {
                var minuteMatch = Regex.Match(
                    normalized,
                    @"(?<![\p{L}\d])(\d+)\s*(?:phút|phut|p|mins?|minutes?)(?![\p{L}\d])",
                    RegexOptions.IgnoreCase);
                if (minuteMatch.Success && int.TryParse(minuteMatch.Groups[1].Value, out int mins))
                {
                    parsedMinutes = mins;
                }
            }

            if (!parsedMinutes.HasValue)
            {
                var bareTimeMatch = Regex.Match(
                    normalized,
                    @"(?<![\p{L}\d])(?:thời\s+gian(?:\s+làm\s+bài)?|thời\s+lượng|time\s*limit|duration)\s*(?:làm\s+bài\s+)?(?:là|thành|lên|xuống|còn|về|sang|tới|đến|to|:|=)?\s*(\d+)(?![\p{L}\d])(?!\s*(?:câu|cau|câu\s+hỏi|questions?|điểm|diem))",
                    RegexOptions.IgnoreCase);
                if (bareTimeMatch.Success && int.TryParse(bareTimeMatch.Groups[1].Value, out int bareMins))
                {
                    parsedMinutes = bareMins;
                }
            }

            if (!parsedMinutes.HasValue)
                return new ParsedTimeLimit();

            bool hasAbsoluteCue = Regex.IsMatch(
                normalized,
                @"(?<![\p{L}\d])(?:thành|lên|xuống|còn|về|là|tới|đến|sang|bằng|đặt|để|cho|to|:|=)(?![\p{L}\d])",
                RegexOptions.IgnoreCase);
            bool hasRelativeAddCue = Regex.IsMatch(
                normalized,
                @"(?<![\p{L}\d])(?:cộng\s+thêm|tăng\s+thêm|thêm\s+\d+\s*(?:phút|phut|p|mins?|minutes?|giờ|gio|tiếng|tieng|h)|add\s+\d+\s*(?:mins?|minutes?|hours?|h))(?![\p{L}\d])",
                RegexOptions.IgnoreCase);
            bool hasRelativeSubCue = Regex.IsMatch(
                normalized,
                @"(?<![\p{L}\d])(?:giảm\s+(?:đi|bớt)|rút\s+bớt|bớt|trừ)(?![\p{L}\d])",
                RegexOptions.IgnoreCase);

            bool hasIncreaseVerbOnly = !hasAbsoluteCue && Regex.IsMatch(
                normalized,
                @"(?<![\p{L}\d])(?:tăng|nâng|kéo\s+dài)(?![\p{L}\d])",
                RegexOptions.IgnoreCase);
            bool hasDecreaseVerbOnly = !hasAbsoluteCue && Regex.IsMatch(
                normalized,
                @"(?<![\p{L}\d])(?:giảm|rút\s+ngắn|hạ)(?![\p{L}\d])",
                RegexOptions.IgnoreCase);

            if (hasRelativeAddCue || hasIncreaseVerbOnly)
            {
                return new ParsedTimeLimit { HasTimeRequest = true, IsRelative = true, DeltaMinutes = parsedMinutes.Value };
            }
            if (hasRelativeSubCue || hasDecreaseVerbOnly)
            {
                return new ParsedTimeLimit { HasTimeRequest = true, IsRelative = true, DeltaMinutes = -parsedMinutes.Value };
            }

            return new ParsedTimeLimit { HasTimeRequest = true, IsRelative = false, TargetMinutes = parsedMinutes.Value };
        }
    }

    public sealed class ExamPlanValidator
    {
        public const int MinExamQuestionCount = 10;
        public const int MaxExamQuestionCount = 100;
        public const int MinExamTimeLimitMinutes = 15;
        public const int MaxExamTimeLimitMinutes = 120;

        private static readonly HashSet<string> AllowedRootFields = new(StringComparer.OrdinalIgnoreCase)
        {
            "intent", "totalCount", "timeLimitMinutes", "categorySlices", "crossCategoryFillPolicy",
            "globalConstraints", "isAllCategoriesComposite", "modificationPlan", "inventoryPlan",
            "message",
            // Legacy v1 fields (chỉ cho phép khi intent == resolve_exam_request hoặc chat)
            "category", "level", "questionCount", "levelDistribution"
        };

        private static readonly HashSet<string> ForbiddenFabricationFields = new(StringComparer.OrdinalIgnoreCase)
        {
            "questions", "questionIds", "items", "generatedQuestions"
        };

        private static readonly HashSet<string> AllowedSliceFields = new(StringComparer.OrdinalIgnoreCase)
        {
            "category", "targetCount", "isExplicitCategoryCount", "exactDistribution",
            "maximizeLevel", "fillPolicy", "keywords", "keywordMatchMode", "keywordOperator",
            "imagePreference", "minImageCount", "minImageFillPolicy", "keywordSubSlices"
        };

        private static readonly HashSet<string> AllowedGlobalFields = new(StringComparer.OrdinalIgnoreCase)
        {
            "globalExactDistribution", "globalMaximizeLevel", "globalFillPolicy",
            "globalImagePreference", "globalMinImageCount", "globalMinImageFillPolicy"
        };

        private static readonly HashSet<string> AllowedModFields = new(StringComparer.OrdinalIgnoreCase)
        {
            "newTimeLimitMinutes", "deltaTimeMinutes", "isDeleteAll", "deleteIndexes",
            "deleteByLevel", "deleteCount", "deleteKeywords", "targetTotalAfterDelete",
            "deleteFromEnd", "deleteFromStart", "replaceTargets", "addSlices", "reorderMode"
        };

        private static readonly HashSet<string> AllowedReplaceFields = new(StringComparer.OrdinalIgnoreCase)
        {
            "questionIndexes", "fromLevel", "fromKeywords", "fromHasImage", "fromCategory",
            "count", "selectFromEnd", "replaceAll", "toCategory", "toLevel", "toKeywords",
            "toKeywordMatchMode", "toKeywordOperator", "toImagePreference", "fillPolicy"
        };

        private static readonly HashSet<string> AllowedAddSliceFields = new(StringComparer.OrdinalIgnoreCase)
        {
            "category", "addCount", "targetTotal", "distribution", "maximizeLevel",
            "keywords", "keywordMatchMode", "keywordOperator", "imagePreference", "fillPolicy"
        };

        private static readonly HashSet<string> AllowedInventoryFields = new(StringComparer.OrdinalIgnoreCase)
        {
            "category", "level", "hasImageOnly", "keywords"
        };

        /// <summary>
        /// Tầng 1: Parse & kiểm tra Schema nghiêm ngặt (tắt số dạng chuỗi, cấm trường lạ/questions, hỗ trợ Legacy Adapter v1).
        /// </summary>
        public static (bool Success, AssistantIntent Intent, ExamCreationPlan? CreatePlan, ExamModificationPlan? ModPlan, CheckInventoryPlan? InvPlan, bool UsedLegacyAdapter, string? Error)
            ParseAndValidateGroqJson(string rawJson, IReadOnlyList<string> allowedCategories)
        {
            if (string.IsNullOrWhiteSpace(rawJson))
                return (false, AssistantIntent.OutOfScope, null, null, null, false, "Phản hồi JSON từ AI bị rỗng.");

            string cleaned = rawJson.Replace("```json", "", StringComparison.OrdinalIgnoreCase)
                .Replace("```", "", StringComparison.OrdinalIgnoreCase)
                .Trim();

            int start = cleaned.IndexOf('{');
            int end = cleaned.LastIndexOf('}');
            if (start < 0 || end <= start)
                return (false, AssistantIntent.OutOfScope, null, null, null, false, "Phản hồi từ AI không chứa JSON hợp lệ.");

            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(cleaned.Substring(start, end - start + 1));
            }
            catch (JsonException ex)
            {
                return (false, AssistantIntent.OutOfScope, null, null, null, false, $"JSON không hợp lệ: {ex.Message}");
            }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    return (false, AssistantIntent.OutOfScope, null, null, null, false, "Root JSON phải là object.");

                // Kiểm tra cấm trường lạ & cấm mảng questions/questionIds
                foreach (var prop in root.EnumerateObject())
                {
                    if (ForbiddenFabricationFields.Contains(prop.Name))
                        return (false, AssistantIntent.OutOfScope, null, null, null, false, $"Từ chối trường cấm '{prop.Name}' trong kế hoạch AI.");
                    if (!AllowedRootFields.Contains(prop.Name))
                        return (false, AssistantIntent.OutOfScope, null, null, null, false, $"Trường không hợp lệ '{prop.Name}' trong JSON kế hoạch.");
                }

                if (!root.TryGetProperty("intent", out var intentProp) || intentProp.ValueKind != JsonValueKind.String)
                    return (false, AssistantIntent.OutOfScope, null, null, null, false, "Thiếu trường bắt buộc 'intent'.");

                string rawIntent = (intentProp.GetString() ?? string.Empty).Trim();

                // Legacy Adapter cho 2 intent v1 cũ: "resolve_exam_request" và "chat"
                if (string.Equals(rawIntent, "chat", StringComparison.OrdinalIgnoreCase))
                {
                    return (true, AssistantIntent.OutOfScope, null, null, null, true, null);
                }

                if (string.Equals(rawIntent, "resolve_exam_request", StringComparison.OrdinalIgnoreCase))
                {
                    return ParseLegacyResolveExamRequest(root, allowedCategories);
                }

                if (string.Equals(rawIntent, "OutOfScope", StringComparison.OrdinalIgnoreCase))
                {
                    return (true, AssistantIntent.OutOfScope, null, null, null, false, null);
                }

                if (string.Equals(rawIntent, "CheckInventory", StringComparison.OrdinalIgnoreCase))
                {
                    var invPlan = new CheckInventoryPlan();
                    if (root.TryGetProperty("inventoryPlan", out var ipProp) && ipProp.ValueKind != JsonValueKind.Null)
                    {
                        if (ipProp.ValueKind != JsonValueKind.Object)
                            return (false, AssistantIntent.OutOfScope, null, null, null, false, "inventoryPlan phải là object.");
                        foreach (var p in ipProp.EnumerateObject())
                        {
                            if (!AllowedInventoryFields.Contains(p.Name))
                                return (false, AssistantIntent.OutOfScope, null, null, null, false, $"Trường lạ '{p.Name}' trong inventoryPlan.");
                        }
                        if (ipProp.TryGetProperty("category", out var cProp) && cProp.ValueKind == JsonValueKind.String)
                            invPlan.Category = cProp.GetString()?.Trim();
                        if (ipProp.TryGetProperty("level", out var lProp) && lProp.ValueKind == JsonValueKind.String)
                        {
                            var lVal = lProp.GetString();
                            if (!string.IsNullOrWhiteSpace(lVal))
                            {
                                if (!QuestionBankCandidateLoader.TryCanonicalizeLevel(lVal, out var canonLvl))
                                    return (false, AssistantIntent.OutOfScope, null, null, null, false, $"Cấp độ không hợp lệ '{lVal}'.");
                                invPlan.Level = canonLvl;
                            }
                        }
                        if (ipProp.TryGetProperty("hasImageOnly", out var imgProp) && imgProp.ValueKind != JsonValueKind.Null)
                        {
                            if (imgProp.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                                return (false, AssistantIntent.OutOfScope, null, null, null, false, "hasImageOnly phải là boolean.");
                            invPlan.HasImageOnly = imgProp.GetBoolean();
                        }
                        if (ipProp.TryGetProperty("keywords", out var kwsProp) && kwsProp.ValueKind != JsonValueKind.Null)
                        {
                            if (!TryParseStringList(kwsProp, out var kws, out var err))
                                return (false, AssistantIntent.OutOfScope, null, null, null, false, err);
                            invPlan.Keywords = kws;
                        }
                    }
                    return (true, AssistantIntent.CheckInventory, null, null, invPlan, false, null);
                }

                if (string.Equals(rawIntent, "CreateExam", StringComparison.OrdinalIgnoreCase))
                {
                    return ParseCreateExamPlanV2(root, allowedCategories);
                }

                if (string.Equals(rawIntent, "ModifyDraft", StringComparison.OrdinalIgnoreCase))
                {
                    return ParseModifyDraftPlanV2(root);
                }

                return (false, AssistantIntent.OutOfScope, null, null, null, false, $"Giá trị intent không hợp lệ: '{rawIntent}'.");
            }
        }

        private static (bool Success, AssistantIntent Intent, ExamCreationPlan? CreatePlan, ExamModificationPlan? ModPlan, CheckInventoryPlan? InvPlan, bool UsedLegacyAdapter, string? Error)
            ParseLegacyResolveExamRequest(JsonElement root, IReadOnlyList<string> allowedCategories)
        {
            string rawCat = root.TryGetProperty("category", out var cProp) && cProp.ValueKind == JsonValueKind.String
                ? (cProp.GetString() ?? string.Empty).Trim()
                : string.Empty;

            int total = 10;
            if (root.TryGetProperty("questionCount", out var qcProp) && qcProp.ValueKind != JsonValueKind.Null)
            {
                if (!TryGetStrictInt(qcProp, out total))
                    return (false, AssistantIntent.OutOfScope, null, null, null, true, "questionCount phải là số nguyên (không chấp nhận chuỗi).");
            }

            string? level = null;
            if (root.TryGetProperty("level", out var lvlProp) && lvlProp.ValueKind == JsonValueKind.String)
            {
                var lStr = lvlProp.GetString();
                if (!string.IsNullOrWhiteSpace(lStr))
                {
                    if (!QuestionBankCandidateLoader.TryCanonicalizeLevel(lStr, out var canon))
                        return (false, AssistantIntent.OutOfScope, null, null, null, true, $"Cấp độ không hợp lệ: '{lStr}'.");
                    level = canon;
                }
            }

            var resolvedCat = MapCategoryToAllowed(rawCat, allowedCategories);
            var slice = new CategorySlicePlan
            {
                Category = resolvedCat ?? rawCat,
                TargetCount = total,
                FillPolicy = FillPolicy.Strict
            };
            if (!string.IsNullOrWhiteSpace(level))
            {
                slice.ExactDistribution[level] = total;
            }

            var plan = new ExamCreationPlan
            {
                TotalCount = total,
                CategorySlices = string.IsNullOrWhiteSpace(slice.Category) ? new() : new() { slice },
                MissingCategory = string.IsNullOrWhiteSpace(slice.Category),
                UnknownRequestedCategory = resolvedCat == null && !string.IsNullOrWhiteSpace(rawCat) ? rawCat : null
            };

            return (true, AssistantIntent.CreateExam, plan, null, null, true, null);
        }

        private static (bool Success, AssistantIntent Intent, ExamCreationPlan? CreatePlan, ExamModificationPlan? ModPlan, CheckInventoryPlan? InvPlan, bool UsedLegacyAdapter, string? Error)
            ParseCreateExamPlanV2(JsonElement root, IReadOnlyList<string> allowedCategories)
        {
            if (!root.TryGetProperty("totalCount", out var tcProp) || !TryGetStrictInt(tcProp, out int totalCount))
                return (false, AssistantIntent.OutOfScope, null, null, null, false, "Thiếu hoặc sai kiểu trường bắt buộc 'totalCount' (phải là số nguyên).");

            var plan = new ExamCreationPlan
            {
                TotalCount = totalCount
            };

            if (root.TryGetProperty("timeLimitMinutes", out var tlProp) && tlProp.ValueKind != JsonValueKind.Null)
            {
                if (!TryGetStrictInt(tlProp, out int tl))
                    return (false, AssistantIntent.OutOfScope, null, null, null, false, "timeLimitMinutes phải là số nguyên.");
                plan.TimeLimitMinutes = tl;
            }

            if (root.TryGetProperty("crossCategoryFillPolicy", out var ccpProp) && ccpProp.ValueKind != JsonValueKind.Null)
            {
                if (!TryParseStrictEnum<FillPolicy>(ccpProp, out var ccp))
                    return (false, AssistantIntent.OutOfScope, null, null, null, false, "crossCategoryFillPolicy không hợp lệ.");
                plan.CrossCategoryFillPolicy = ccp;
            }

            if (root.TryGetProperty("isAllCategoriesComposite", out var compProp) && compProp.ValueKind != JsonValueKind.Null)
            {
                if (compProp.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    return (false, AssistantIntent.OutOfScope, null, null, null, false, "isAllCategoriesComposite phải là boolean.");
                plan.IsAllCategoriesComposite = compProp.GetBoolean();
            }

            if (!root.TryGetProperty("categorySlices", out var slicesProp) || slicesProp.ValueKind != JsonValueKind.Array)
                return (false, AssistantIntent.OutOfScope, null, null, null, false, "Thiếu trường bắt buộc 'categorySlices' (phải là mảng).");

            foreach (var sElem in slicesProp.EnumerateArray())
            {
                if (sElem.ValueKind != JsonValueKind.Object)
                    return (false, AssistantIntent.OutOfScope, null, null, null, false, "Mỗi phần tử trong categorySlices phải là object.");

                foreach (var p in sElem.EnumerateObject())
                {
                    if (!AllowedSliceFields.Contains(p.Name))
                        return (false, AssistantIntent.OutOfScope, null, null, null, false, $"Trường lạ '{p.Name}' trong categorySlices.");
                }

                if (!sElem.TryGetProperty("category", out var catProp) || catProp.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(catProp.GetString()))
                    return (false, AssistantIntent.OutOfScope, null, null, null, false, "Thiếu trường bắt buộc 'category' trong categorySlices.");

                if (!sElem.TryGetProperty("targetCount", out var stcProp) || !TryGetStrictInt(stcProp, out int sTarget))
                    return (false, AssistantIntent.OutOfScope, null, null, null, false, "Thiếu hoặc sai kiểu 'targetCount' trong categorySlices.");

                var rawCat = catProp.GetString()!.Trim();
                var mappedCat = MapCategoryToAllowed(rawCat, allowedCategories);
                var slice = new CategorySlicePlan
                {
                    Category = mappedCat ?? rawCat,
                    TargetCount = sTarget
                };

                if (mappedCat == null && string.IsNullOrEmpty(plan.UnknownRequestedCategory))
                {
                    plan.UnknownRequestedCategory = rawCat;
                }

                if (sElem.TryGetProperty("isExplicitCategoryCount", out var iecProp) && iecProp.ValueKind != JsonValueKind.Null)
                {
                    if (iecProp.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        return (false, AssistantIntent.OutOfScope, null, null, null, false, "isExplicitCategoryCount phải là boolean.");
                    slice.IsExplicitCategoryCount = iecProp.GetBoolean();
                }

                if (sElem.TryGetProperty("exactDistribution", out var edProp) && edProp.ValueKind != JsonValueKind.Null)
                {
                    if (!TryParseLevelDistributionObject(edProp, out var dist, out var err))
                        return (false, AssistantIntent.OutOfScope, null, null, null, false, err);
                    slice.ExactDistribution = dist;
                }

                if (sElem.TryGetProperty("maximizeLevel", out var mlProp) && mlProp.ValueKind != JsonValueKind.Null)
                {
                    if (mlProp.ValueKind != JsonValueKind.String)
                        return (false, AssistantIntent.OutOfScope, null, null, null, false, "maximizeLevel phải là chuỗi.");
                    var mlStr = mlProp.GetString();
                    if (!string.IsNullOrWhiteSpace(mlStr))
                    {
                        if (!QuestionBankCandidateLoader.TryCanonicalizeLevel(mlStr, out var mlCanon))
                            return (false, AssistantIntent.OutOfScope, null, null, null, false, $"maximizeLevel không hợp lệ: '{mlStr}'.");
                        slice.MaximizeLevel = mlCanon;
                    }
                }

                if (sElem.TryGetProperty("fillPolicy", out var fpProp) && fpProp.ValueKind != JsonValueKind.Null)
                {
                    if (!TryParseStrictEnum<FillPolicy>(fpProp, out var fp))
                        return (false, AssistantIntent.OutOfScope, null, null, null, false, "fillPolicy không hợp lệ.");
                    slice.FillPolicy = fp;
                }

                if (sElem.TryGetProperty("keywords", out var kwProp) && kwProp.ValueKind != JsonValueKind.Null)
                {
                    if (!TryParseStringList(kwProp, out var kws, out var err))
                        return (false, AssistantIntent.OutOfScope, null, null, null, false, err);
                    slice.Keywords = kws;
                }

                if (sElem.TryGetProperty("keywordMatchMode", out var kmmProp) && kmmProp.ValueKind != JsonValueKind.Null)
                {
                    if (!TryParseStrictEnum<KeywordMatchMode>(kmmProp, out var kmm))
                        return (false, AssistantIntent.OutOfScope, null, null, null, false, "keywordMatchMode không hợp lệ.");
                    slice.KeywordMatchMode = kmm;
                }

                if (sElem.TryGetProperty("keywordOperator", out var koProp) && koProp.ValueKind != JsonValueKind.Null)
                {
                    if (!TryParseStrictEnum<KeywordOperator>(koProp, out var ko))
                        return (false, AssistantIntent.OutOfScope, null, null, null, false, "keywordOperator không hợp lệ.");
                    slice.KeywordOperator = ko;
                }

                if (sElem.TryGetProperty("imagePreference", out var ipProp) && ipProp.ValueKind != JsonValueKind.Null)
                {
                    if (!TryParseStrictEnum<ImagePreference>(ipProp, out var ip))
                        return (false, AssistantIntent.OutOfScope, null, null, null, false, "imagePreference không hợp lệ.");
                    slice.ImagePreference = ip;
                }

                if (sElem.TryGetProperty("minImageCount", out var micProp) && micProp.ValueKind != JsonValueKind.Null)
                {
                    if (!TryGetStrictInt(micProp, out int mic))
                        return (false, AssistantIntent.OutOfScope, null, null, null, false, "minImageCount phải là số nguyên.");
                    slice.MinImageCount = mic;
                }

                if (sElem.TryGetProperty("minImageFillPolicy", out var mifpProp) && mifpProp.ValueKind != JsonValueKind.Null)
                {
                    if (!TryParseStrictEnum<FillPolicy>(mifpProp, out var mifp))
                        return (false, AssistantIntent.OutOfScope, null, null, null, false, "minImageFillPolicy không hợp lệ.");
                    slice.MinImageFillPolicy = mifp;
                    slice.IsExplicitMinImagePolicy = true;
                }

                plan.CategorySlices.Add(slice);
            }

            if (root.TryGetProperty("globalConstraints", out var gcProp) && gcProp.ValueKind != JsonValueKind.Null)
            {
                if (gcProp.ValueKind != JsonValueKind.Object)
                    return (false, AssistantIntent.OutOfScope, null, null, null, false, "globalConstraints phải là object.");

                foreach (var p in gcProp.EnumerateObject())
                {
                    if (!AllowedGlobalFields.Contains(p.Name))
                        return (false, AssistantIntent.OutOfScope, null, null, null, false, $"Trường lạ '{p.Name}' trong globalConstraints.");
                }

                var gc = new GlobalConstraintsPlan();
                if (gcProp.TryGetProperty("globalExactDistribution", out var gedProp) && gedProp.ValueKind != JsonValueKind.Null)
                {
                    if (!TryParseLevelDistributionObject(gedProp, out var gdist, out var err))
                        return (false, AssistantIntent.OutOfScope, null, null, null, false, err);
                    gc.GlobalExactDistribution = gdist;
                }
                if (gcProp.TryGetProperty("globalMaximizeLevel", out var gmlProp) && gmlProp.ValueKind != JsonValueKind.Null)
                {
                    if (gmlProp.ValueKind != JsonValueKind.String)
                        return (false, AssistantIntent.OutOfScope, null, null, null, false, "globalMaximizeLevel phải là chuỗi.");
                    var gmlStr = gmlProp.GetString();
                    if (!string.IsNullOrWhiteSpace(gmlStr))
                    {
                        if (!QuestionBankCandidateLoader.TryCanonicalizeLevel(gmlStr, out var gmlCanon))
                            return (false, AssistantIntent.OutOfScope, null, null, null, false, $"globalMaximizeLevel không hợp lệ: '{gmlStr}'.");
                        gc.GlobalMaximizeLevel = gmlCanon;
                    }
                }
                if (gcProp.TryGetProperty("globalFillPolicy", out var gfpProp) && gfpProp.ValueKind != JsonValueKind.Null)
                {
                    if (!TryParseStrictEnum<FillPolicy>(gfpProp, out var gfp))
                        return (false, AssistantIntent.OutOfScope, null, null, null, false, "globalFillPolicy không hợp lệ.");
                    gc.GlobalFillPolicy = gfp;
                }
                if (gcProp.TryGetProperty("globalImagePreference", out var gipProp) && gipProp.ValueKind != JsonValueKind.Null)
                {
                    if (!TryParseStrictEnum<ImagePreference>(gipProp, out var gip))
                        return (false, AssistantIntent.OutOfScope, null, null, null, false, "globalImagePreference không hợp lệ.");
                    gc.GlobalImagePreference = gip;
                }
                if (gcProp.TryGetProperty("globalMinImageCount", out var gmicProp) && gmicProp.ValueKind != JsonValueKind.Null)
                {
                    if (!TryGetStrictInt(gmicProp, out int gmic))
                        return (false, AssistantIntent.OutOfScope, null, null, null, false, "globalMinImageCount phải là số nguyên.");
                    gc.GlobalMinImageCount = gmic;
                }
                if (gcProp.TryGetProperty("globalMinImageFillPolicy", out var gmifpProp) && gmifpProp.ValueKind != JsonValueKind.Null)
                {
                    if (!TryParseStrictEnum<FillPolicy>(gmifpProp, out var gmifp))
                        return (false, AssistantIntent.OutOfScope, null, null, null, false, "globalMinImageFillPolicy không hợp lệ.");
                    gc.GlobalMinImageFillPolicy = gmifp;
                }

                plan.GlobalConstraints = gc;
            }

            if (plan.CategorySlices.Count == 0 && !plan.IsAllCategoriesComposite)
            {
                plan.MissingCategory = true;
            }

            return (true, AssistantIntent.CreateExam, plan, null, null, false, null);
        }

        private static (bool Success, AssistantIntent Intent, ExamCreationPlan? CreatePlan, ExamModificationPlan? ModPlan, CheckInventoryPlan? InvPlan, bool UsedLegacyAdapter, string? Error)
            ParseModifyDraftPlanV2(JsonElement root)
        {
            if (!root.TryGetProperty("modificationPlan", out var mpProp) || mpProp.ValueKind != JsonValueKind.Object)
                return (false, AssistantIntent.OutOfScope, null, null, null, false, "Thiếu trường bắt buộc 'modificationPlan'.");

            foreach (var p in mpProp.EnumerateObject())
            {
                if (!AllowedModFields.Contains(p.Name))
                    return (false, AssistantIntent.OutOfScope, null, null, null, false, $"Trường lạ '{p.Name}' trong modificationPlan.");
            }

            var mod = new ExamModificationPlan();

            if (mpProp.TryGetProperty("newTimeLimitMinutes", out var ntl) && ntl.ValueKind != JsonValueKind.Null)
            {
                if (!TryGetStrictInt(ntl, out int v)) return (false, AssistantIntent.OutOfScope, null, null, null, false, "newTimeLimitMinutes phải là số nguyên.");
                mod.NewTimeLimitMinutes = v;
            }
            if (mpProp.TryGetProperty("deltaTimeMinutes", out var dtl) && dtl.ValueKind != JsonValueKind.Null)
            {
                if (!TryGetStrictInt(dtl, out int v)) return (false, AssistantIntent.OutOfScope, null, null, null, false, "deltaTimeMinutes phải là số nguyên.");
                mod.DeltaTimeMinutes = v;
            }
            if (mpProp.TryGetProperty("isDeleteAll", out var ida) && ida.ValueKind != JsonValueKind.Null)
            {
                if (ida.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return (false, AssistantIntent.OutOfScope, null, null, null, false, "isDeleteAll phải là boolean.");
                mod.IsDeleteAll = ida.GetBoolean();
            }
            if (mpProp.TryGetProperty("deleteIndexes", out var diProp) && diProp.ValueKind != JsonValueKind.Null)
            {
                if (!TryParseIntList(diProp, out var idxs, out var err)) return (false, AssistantIntent.OutOfScope, null, null, null, false, err);
                mod.DeleteIndexes = idxs;
            }
            if (mpProp.TryGetProperty("deleteByLevel", out var dbl) && dbl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(dbl.GetString()))
            {
                if (!QuestionBankCandidateLoader.TryCanonicalizeLevel(dbl.GetString(), out var c)) return (false, AssistantIntent.OutOfScope, null, null, null, false, "deleteByLevel không hợp lệ.");
                mod.DeleteByLevel = c;
            }
            if (mpProp.TryGetProperty("deleteCount", out var dc) && dc.ValueKind != JsonValueKind.Null)
            {
                if (!TryGetStrictInt(dc, out int v)) return (false, AssistantIntent.OutOfScope, null, null, null, false, "deleteCount phải là số nguyên.");
                mod.DeleteCount = v;
            }
            if (mpProp.TryGetProperty("deleteKeywords", out var dk) && dk.ValueKind != JsonValueKind.Null)
            {
                if (!TryParseStringList(dk, out var kws, out var err)) return (false, AssistantIntent.OutOfScope, null, null, null, false, err);
                mod.DeleteKeywords = kws;
            }
            if (mpProp.TryGetProperty("targetTotalAfterDelete", out var ttad) && ttad.ValueKind != JsonValueKind.Null)
            {
                if (!TryGetStrictInt(ttad, out int v)) return (false, AssistantIntent.OutOfScope, null, null, null, false, "targetTotalAfterDelete phải là số nguyên.");
                mod.TargetTotalAfterDelete = v;
            }
            if (mpProp.TryGetProperty("deleteFromEnd", out var dfe) && dfe.ValueKind != JsonValueKind.Null)
            {
                if (dfe.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return (false, AssistantIntent.OutOfScope, null, null, null, false, "deleteFromEnd phải là boolean.");
                mod.DeleteFromEnd = dfe.GetBoolean();
            }
            if (mpProp.TryGetProperty("deleteFromStart", out var dfs) && dfs.ValueKind != JsonValueKind.Null)
            {
                if (dfs.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return (false, AssistantIntent.OutOfScope, null, null, null, false, "deleteFromStart phải là boolean.");
                mod.DeleteFromStart = dfs.GetBoolean();
            }
            if (mpProp.TryGetProperty("reorderMode", out var rm) && rm.ValueKind != JsonValueKind.Null)
            {
                if (!TryParseStrictEnum<ReorderMode>(rm, out var mode)) return (false, AssistantIntent.OutOfScope, null, null, null, false, "reorderMode không hợp lệ.");
                mod.ReorderMode = mode;
            }

            if (mpProp.TryGetProperty("replaceTargets", out var rtsProp) && rtsProp.ValueKind != JsonValueKind.Null)
            {
                if (rtsProp.ValueKind != JsonValueKind.Array) return (false, AssistantIntent.OutOfScope, null, null, null, false, "replaceTargets phải là mảng.");
                foreach (var rtElem in rtsProp.EnumerateArray())
                {
                    if (rtElem.ValueKind != JsonValueKind.Object) return (false, AssistantIntent.OutOfScope, null, null, null, false, "Phần tử replaceTargets phải là object.");
                    foreach (var p in rtElem.EnumerateObject())
                    {
                        if (!AllowedReplaceFields.Contains(p.Name))
                            return (false, AssistantIntent.OutOfScope, null, null, null, false, $"Trường lạ '{p.Name}' trong replaceTargets.");
                    }

                    var rt = new ReplaceTargetPlan();
                    if (rtElem.TryGetProperty("questionIndexes", out var qi) && qi.ValueKind != JsonValueKind.Null)
                    {
                        if (!TryParseIntList(qi, out var list, out var err)) return (false, AssistantIntent.OutOfScope, null, null, null, false, err);
                        rt.QuestionIndexes = list;
                    }
                    if (rtElem.TryGetProperty("fromLevel", out var fl) && fl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(fl.GetString()))
                    {
                        if (!QuestionBankCandidateLoader.TryCanonicalizeLevel(fl.GetString(), out var c)) return (false, AssistantIntent.OutOfScope, null, null, null, false, "fromLevel không hợp lệ.");
                        rt.FromLevel = c;
                    }
                    if (rtElem.TryGetProperty("fromKeywords", out var fkw) && fkw.ValueKind != JsonValueKind.Null)
                    {
                        if (!TryParseStringList(fkw, out var list, out var err)) return (false, AssistantIntent.OutOfScope, null, null, null, false, err);
                        rt.FromKeywords = list;
                    }
                    if (rtElem.TryGetProperty("fromHasImage", out var fhi) && fhi.ValueKind != JsonValueKind.Null)
                    {
                        if (fhi.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return (false, AssistantIntent.OutOfScope, null, null, null, false, "fromHasImage phải là boolean.");
                        rt.FromHasImage = fhi.GetBoolean();
                    }
                    if (rtElem.TryGetProperty("fromCategory", out var fc) && fc.ValueKind == JsonValueKind.String)
                        rt.FromCategory = fc.GetString()?.Trim();
                    if (rtElem.TryGetProperty("count", out var cnt) && cnt.ValueKind != JsonValueKind.Null)
                    {
                        if (!TryGetStrictInt(cnt, out int v)) return (false, AssistantIntent.OutOfScope, null, null, null, false, "replaceTarget.count phải là số nguyên.");
                        rt.Count = v;
                    }
                    if (rtElem.TryGetProperty("selectFromEnd", out var sfe) && sfe.ValueKind != JsonValueKind.Null)
                    {
                        if (sfe.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return (false, AssistantIntent.OutOfScope, null, null, null, false, "selectFromEnd phải là boolean.");
                        rt.SelectFromEnd = sfe.GetBoolean();
                    }
                    if (rtElem.TryGetProperty("replaceAll", out var ra) && ra.ValueKind != JsonValueKind.Null)
                    {
                        if (ra.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return (false, AssistantIntent.OutOfScope, null, null, null, false, "replaceAll phải là boolean.");
                        rt.ReplaceAll = ra.GetBoolean();
                    }
                    if (rtElem.TryGetProperty("toCategory", out var tc) && tc.ValueKind == JsonValueKind.String)
                        rt.ToCategory = tc.GetString()?.Trim();
                    if (rtElem.TryGetProperty("toLevel", out var tl) && tl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(tl.GetString()))
                    {
                        if (!QuestionBankCandidateLoader.TryCanonicalizeLevel(tl.GetString(), out var c)) return (false, AssistantIntent.OutOfScope, null, null, null, false, "toLevel không hợp lệ.");
                        rt.ToLevel = c;
                    }
                    if (rtElem.TryGetProperty("toKeywords", out var tkw) && tkw.ValueKind != JsonValueKind.Null)
                    {
                        if (!TryParseStringList(tkw, out var list, out var err)) return (false, AssistantIntent.OutOfScope, null, null, null, false, err);
                        rt.ToKeywords = list;
                    }
                    if (rtElem.TryGetProperty("toKeywordMatchMode", out var tkmm) && tkmm.ValueKind != JsonValueKind.Null)
                    {
                        if (!TryParseStrictEnum<KeywordMatchMode>(tkmm, out var v)) return (false, AssistantIntent.OutOfScope, null, null, null, false, "toKeywordMatchMode không hợp lệ.");
                        rt.ToKeywordMatchMode = v;
                    }
                    if (rtElem.TryGetProperty("toKeywordOperator", out var tko) && tko.ValueKind != JsonValueKind.Null)
                    {
                        if (!TryParseStrictEnum<KeywordOperator>(tko, out var v)) return (false, AssistantIntent.OutOfScope, null, null, null, false, "toKeywordOperator không hợp lệ.");
                        rt.ToKeywordOperator = v;
                    }
                    if (rtElem.TryGetProperty("toImagePreference", out var tip) && tip.ValueKind != JsonValueKind.Null)
                    {
                        if (!TryParseStrictEnum<ImagePreference>(tip, out var v)) return (false, AssistantIntent.OutOfScope, null, null, null, false, "toImagePreference không hợp lệ.");
                        rt.ToImagePreference = v;
                    }
                    if (rtElem.TryGetProperty("fillPolicy", out var fp) && fp.ValueKind != JsonValueKind.Null)
                    {
                        if (!TryParseStrictEnum<FillPolicy>(fp, out var v)) return (false, AssistantIntent.OutOfScope, null, null, null, false, "replaceTarget.fillPolicy không hợp lệ.");
                        rt.FillPolicy = v;
                    }

                    mod.ReplaceTargets.Add(rt);
                }
            }

            if (mpProp.TryGetProperty("addSlices", out var addsProp) && addsProp.ValueKind != JsonValueKind.Null)
            {
                if (addsProp.ValueKind != JsonValueKind.Array) return (false, AssistantIntent.OutOfScope, null, null, null, false, "addSlices phải là mảng.");
                foreach (var asElem in addsProp.EnumerateArray())
                {
                    if (asElem.ValueKind != JsonValueKind.Object) return (false, AssistantIntent.OutOfScope, null, null, null, false, "Phần tử addSlices phải là object.");
                    foreach (var p in asElem.EnumerateObject())
                    {
                        if (!AllowedAddSliceFields.Contains(p.Name))
                            return (false, AssistantIntent.OutOfScope, null, null, null, false, $"Trường lạ '{p.Name}' trong addSlices.");
                    }

                    var add = new AddSlicePlan();
                    if (asElem.TryGetProperty("category", out var c) && c.ValueKind == JsonValueKind.String)
                        add.Category = c.GetString()?.Trim();
                    if (asElem.TryGetProperty("addCount", out var ac) && ac.ValueKind != JsonValueKind.Null)
                    {
                        if (!TryGetStrictInt(ac, out int v)) return (false, AssistantIntent.OutOfScope, null, null, null, false, "addCount phải là số nguyên.");
                        add.AddCount = v;
                    }
                    if (asElem.TryGetProperty("targetTotal", out var tt) && tt.ValueKind != JsonValueKind.Null)
                    {
                        if (!TryGetStrictInt(tt, out int v)) return (false, AssistantIntent.OutOfScope, null, null, null, false, "targetTotal phải là số nguyên.");
                        add.TargetTotal = v;
                    }
                    if (asElem.TryGetProperty("distribution", out var dProp) && dProp.ValueKind != JsonValueKind.Null)
                    {
                        if (!TryParseLevelDistributionObject(dProp, out var dist, out var err)) return (false, AssistantIntent.OutOfScope, null, null, null, false, err);
                        add.Distribution = dist;
                    }
                    if (asElem.TryGetProperty("maximizeLevel", out var ml) && ml.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(ml.GetString()))
                    {
                        if (!QuestionBankCandidateLoader.TryCanonicalizeLevel(ml.GetString(), out var cLvl)) return (false, AssistantIntent.OutOfScope, null, null, null, false, "addSlice.maximizeLevel không hợp lệ.");
                        add.MaximizeLevel = cLvl;
                    }
                    if (asElem.TryGetProperty("keywords", out var kws) && kws.ValueKind != JsonValueKind.Null)
                    {
                        if (!TryParseStringList(kws, out var list, out var err)) return (false, AssistantIntent.OutOfScope, null, null, null, false, err);
                        add.Keywords = list;
                    }
                    if (asElem.TryGetProperty("keywordMatchMode", out var kmm) && kmm.ValueKind != JsonValueKind.Null)
                    {
                        if (!TryParseStrictEnum<KeywordMatchMode>(kmm, out var v)) return (false, AssistantIntent.OutOfScope, null, null, null, false, "addSlice.keywordMatchMode không hợp lệ.");
                        add.KeywordMatchMode = v;
                    }
                    if (asElem.TryGetProperty("keywordOperator", out var ko) && ko.ValueKind != JsonValueKind.Null)
                    {
                        if (!TryParseStrictEnum<KeywordOperator>(ko, out var v)) return (false, AssistantIntent.OutOfScope, null, null, null, false, "addSlice.keywordOperator không hợp lệ.");
                        add.KeywordOperator = v;
                    }
                    if (asElem.TryGetProperty("imagePreference", out var ip) && ip.ValueKind != JsonValueKind.Null)
                    {
                        if (!TryParseStrictEnum<ImagePreference>(ip, out var v)) return (false, AssistantIntent.OutOfScope, null, null, null, false, "addSlice.imagePreference không hợp lệ.");
                        add.ImagePreference = v;
                    }
                    if (asElem.TryGetProperty("fillPolicy", out var fp) && fp.ValueKind != JsonValueKind.Null)
                    {
                        if (!TryParseStrictEnum<FillPolicy>(fp, out var v)) return (false, AssistantIntent.OutOfScope, null, null, null, false, "addSlice.fillPolicy không hợp lệ.");
                        add.FillPolicy = v;
                    }

                    mod.AddSlices.Add(add);
                }
            }

            return (true, AssistantIntent.ModifyDraft, null, mod, null, false, null);
        }

        /// <summary>
        /// Tầng 2: Validate Nghiệp vụ & Tính nhất quán trên ExamCreationPlan.
        /// </summary>
        public static PlanValidationResult ValidateCreationBusinessRules(
            ExamCreationPlan plan,
            IReadOnlyList<string> allowedCategories)
        {
            var errors = new List<string>();

            if (plan.TotalCount < MinExamQuestionCount || plan.TotalCount > MaxExamQuestionCount)
            {
                errors.Add($"Số câu hỏi phải nằm trong khoảng {MinExamQuestionCount}-{MaxExamQuestionCount} câu (bạn đang yêu cầu {plan.TotalCount} câu). Vui lòng điều chỉnh lại số lượng câu hỏi trong khoảng {MinExamQuestionCount}-{MaxExamQuestionCount} câu.");
            }

            if (plan.TimeLimitMinutes.HasValue &&
                (plan.TimeLimitMinutes.Value < MinExamTimeLimitMinutes || plan.TimeLimitMinutes.Value > MaxExamTimeLimitMinutes))
            {
                errors.Add($"Theo quy định tạo đề của hệ thống, thời gian làm bài phải từ {MinExamTimeLimitMinutes} đến {MaxExamTimeLimitMinutes} phút (bạn đang yêu cầu {plan.TimeLimitMinutes.Value} phút). Vui lòng điều chỉnh lại trong khoảng {MinExamTimeLimitMinutes}–{MaxExamTimeLimitMinutes} phút.");
            }

            if (!plan.MissingCategory && !plan.IsAllCategoriesComposite && plan.CategorySlices.Count > 0)
            {
                var seenCats = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                int sliceTotalSum = 0;

                foreach (var slice in plan.CategorySlices)
                {
                    if (string.IsNullOrWhiteSpace(slice.Category))
                    {
                        errors.Add("Tên chủ đề trong lát cắt không được để trống.");
                        continue;
                    }

                    var mapped = MapCategoryToAllowed(slice.Category, allowedCategories);
                    if (mapped != null)
                    {
                        slice.Category = mapped;
                    }

                    if (!seenCats.Add(slice.Category))
                    {
                        errors.Add($"Chủ đề \"{slice.Category}\" bị lặp lại trong nhiều lát cắt.");
                    }

                    if (slice.TargetCount < 1)
                    {
                        errors.Add($"Số câu mục tiêu của chủ đề \"{slice.Category}\" phải >= 1.");
                    }
                    sliceTotalSum += slice.TargetCount;

                    int distSum = 0;
                    foreach (var kv in slice.ExactDistribution)
                    {
                        if (!QuestionBankCandidateLoader.TryCanonicalizeLevel(kv.Key, out _))
                        {
                            errors.Add($"Cấp độ \"{kv.Key}\" không hợp lệ.");
                        }
                        if (kv.Value < 0)
                        {
                            errors.Add($"Số lượng câu cho mức \"{kv.Key}\" không được âm.");
                        }
                        distSum += kv.Value;
                    }

                    if (distSum > slice.TargetCount)
                    {
                        string distText = QuestionBankCandidateLoader.BuildDistributionSummary(slice.ExactDistribution);
                        errors.Add($"Tổng số câu theo từng độ khó ({distText} = {distSum} câu) vượt quá tổng {slice.TargetCount} câu bạn đã yêu cầu. Vui lòng kiểm tra lại.");
                    }

                    if (slice.MinImageCount.HasValue && (slice.MinImageCount.Value < 0 || slice.MinImageCount.Value > slice.TargetCount))
                    {
                        errors.Add($"Số câu có hình ảnh tối thiểu ({slice.MinImageCount.Value}) phải nằm trong khoảng 0–{slice.TargetCount}.");
                    }

                    if (slice.ImagePreference == ImagePreference.ExcludeImage && slice.MinImageCount.GetValueOrDefault() > 0)
                    {
                        errors.Add("Mâu thuẫn điều kiện hình ảnh: không thể vừa loại bỏ câu có ảnh vừa yêu cầu số câu có ảnh tối thiểu > 0.");
                    }
                }

                if (sliceTotalSum != plan.TotalCount)
                {
                    errors.Add($"Tổng số câu của các chủ đề ({sliceTotalSum}) không khớp với tổng số câu đề thi ({plan.TotalCount}).");
                }

                // Kiểm tra GlobalConstraints không mâu thuẫn với CategorySlices
                if (plan.GlobalConstraints != null)
                {
                    var gc = plan.GlobalConstraints;
                    int gDistSum = gc.GlobalExactDistribution.Values.Sum();
                    if (gc.GlobalExactDistribution.Values.Any(v => v < 0) || gDistSum > plan.TotalCount)
                    {
                        errors.Add($"Tổng phân bổ độ khó toàn đề ({gDistSum}) vượt quá tổng số câu ({plan.TotalCount}).");
                    }

                    if (gc.GlobalMinImageCount.HasValue && (gc.GlobalMinImageCount.Value < 0 || gc.GlobalMinImageCount.Value > plan.TotalCount))
                    {
                        errors.Add($"Số câu có hình ảnh tối thiểu toàn đề ({gc.GlobalMinImageCount.Value}) không hợp lệ.");
                    }

                    if (gc.GlobalImagePreference == ImagePreference.ExcludeImage && gc.GlobalMinImageCount.GetValueOrDefault() > 0)
                    {
                        errors.Add("Mâu thuẫn điều kiện hình ảnh toàn đề: không thể vừa loại bỏ ảnh vừa yêu cầu số câu có ảnh > 0.");
                    }

                    if (gc.GlobalMinImageCount.GetValueOrDefault() > 0 &&
                        plan.CategorySlices.All(s => s.ImagePreference == ImagePreference.ExcludeImage))
                    {
                        errors.Add("Mâu thuẫn điều kiện: toàn bộ các môn đều loại bỏ câu có ảnh nhưng toàn đề yêu cầu câu có ảnh.");
                    }

                    // Kiểm tra xung đột phân bổ độ khó toàn đề với các slice khóa cứng
                    foreach (var kv in gc.GlobalExactDistribution.Where(x => x.Value > 0))
                    {
                        int maxPossibleForLevel = 0;
                        foreach (var s in plan.CategorySlices)
                        {
                            if (s.FillPolicy == FillPolicy.Strict && s.ExactDistribution.Values.Sum() == s.TargetCount)
                            {
                                maxPossibleForLevel += s.ExactDistribution.GetValueOrDefault(kv.Key);
                            }
                            else
                            {
                                int lockedOtherLevels = s.FillPolicy == FillPolicy.Strict
                                    ? s.ExactDistribution.Where(x => x.Key != kv.Key).Sum(x => x.Value)
                                    : 0;
                                maxPossibleForLevel += Math.Max(0, s.TargetCount - lockedOtherLevels);
                            }
                        }

                        if (maxPossibleForLevel < kv.Value)
                        {
                            errors.Add($"Mâu thuẫn giữa ràng buộc từng môn và toàn đề: toàn đề yêu cầu {kv.Value} câu {kv.Key} nhưng các lát cắt đã khóa cứng chỉ còn tối đa {maxPossibleForLevel} slot cho mức này.");
                        }
                    }
                }
            }

            return new PlanValidationResult
            {
                IsValid = errors.Count == 0,
                FailedLayer = errors.Count == 0 ? 0 : 2,
                Errors = errors,
                ErrorMessage = errors.FirstOrDefault()
            };
        }

        /// <summary>
        /// Tầng 2: Validate Nghiệp vụ cho ExamModificationPlan.
        /// </summary>
        public static PlanValidationResult ValidateModificationBusinessRules(ExamModificationPlan mod)
        {
            var errors = new List<string>();

            if (mod.NewTimeLimitMinutes.HasValue &&
                (mod.NewTimeLimitMinutes.Value < MinExamTimeLimitMinutes || mod.NewTimeLimitMinutes.Value > MaxExamTimeLimitMinutes))
            {
                errors.Add($"Theo quy định tạo đề của hệ thống, thời gian làm bài phải từ {MinExamTimeLimitMinutes} đến {MaxExamTimeLimitMinutes} phút (bạn đang yêu cầu {mod.NewTimeLimitMinutes.Value} phút).");
            }

            if (mod.DeleteIndexes.Any(i => i < 1))
                errors.Add("Số thứ tự câu cần xóa phải >= 1.");
            if (mod.DeleteCount.HasValue && mod.DeleteCount.Value < 0)
                errors.Add("Số lượng câu cần xóa không được âm.");
            if (mod.TargetTotalAfterDelete.HasValue && mod.TargetTotalAfterDelete.Value < 0)
                errors.Add("Tổng số câu sau khi xóa không được âm.");

            var deleteIdxSet = mod.DeleteIndexes.ToHashSet();
            foreach (var rt in mod.ReplaceTargets)
            {
                if (rt.QuestionIndexes.Any(i => i < 1))
                    errors.Add("Số thứ tự câu cần thay thế phải >= 1.");
                if (rt.Count.HasValue && rt.Count.Value < 0)
                    errors.Add("Số lượng câu cần thay thế không được âm.");

                var overlap = rt.QuestionIndexes.Where(i => deleteIdxSet.Contains(i)).ToList();
                if (overlap.Count > 0)
                {
                    errors.Add($"Xung đột thao tác: câu {string.Join(", ", overlap)} vừa được yêu cầu xóa vừa được yêu cầu thay thế trong cùng một lượt.");
                }
            }

            foreach (var add in mod.AddSlices)
            {
                if (add.AddCount < 0)
                    errors.Add("Số lượng câu cần thêm không được âm.");
                if (add.TargetTotal.HasValue && add.TargetTotal.Value < 0)
                    errors.Add("Tổng số câu mục tiêu khi thêm không được âm.");
            }

            return new PlanValidationResult
            {
                IsValid = errors.Count == 0,
                FailedLayer = errors.Count == 0 ? 0 : 2,
                Errors = errors,
                ErrorMessage = errors.FirstOrDefault()
            };
        }

        /// <summary>
        /// Tầng 3: Đối chiếu bao phủ yêu cầu nguồn (SourceToPlanConsistencyValidator — kiểm tra đủ 13 chiều + cờ phức tạp).
        /// </summary>
        public static PlanValidationResult ValidateSourceToPlanConsistency(
            ConstraintSignalSet signals,
            ExamCreationPlan plan)
        {
            var mismatches = new List<string>();

            if (signals.HasUnsupportedComplexConstraint)
            {
                mismatches.Add($"Phát hiện ràng buộc phức tạp chưa hỗ trợ: '{signals.UnsupportedConstraintDetail}'.");
            }

            // 1. TotalCount
            if (signals.TotalCount.HasValue && plan.TotalCount != signals.TotalCount.Value)
            {
                mismatches.Add($"Lệch TotalCount: nguồn yêu cầu {signals.TotalCount.Value}, kế hoạch trả {plan.TotalCount}.");
            }

            // 2. TimeLimit
            if (signals.TimeLimitMinutes.HasValue && plan.TimeLimitMinutes != signals.TimeLimitMinutes.Value)
            {
                mismatches.Add($"Lệch TimeLimit: nguồn yêu cầu {signals.TimeLimitMinutes.Value} phút, kế hoạch trả {plan.TimeLimitMinutes?.ToString() ?? "null"}.");
            }

            // 3. CategorySlices
            if (signals.CategorySlices.Count > 0)
            {
                foreach (var (sigCat, sigCount) in signals.CategorySlices)
                {
                    var matchedSlice = plan.CategorySlices.FirstOrDefault(s =>
                        QuestionBankCandidateLoader.IsCategoryMatch(s.Category, sigCat));
                    if (matchedSlice == null)
                    {
                        mismatches.Add($"Thiếu chủ đề '{sigCat}' trong kế hoạch.");
                    }
                    else if (sigCount.HasValue && matchedSlice.TargetCount != sigCount.Value)
                    {
                        mismatches.Add($"Lệch số câu môn '{sigCat}': nguồn yêu cầu {sigCount.Value}, kế hoạch trả {matchedSlice.TargetCount}.");
                    }
                }
            }
            else if (!signals.IsAllCategoriesComposite)
            {
                if (plan.IsAllCategoriesComposite)
                {
                    mismatches.Add("Lệch chủ đề: yêu cầu nguồn không phải đề tổng hợp nhưng AI tự gán isAllCategoriesComposite.");
                }
                else if (plan.CategorySlices.Count > 0 &&
                         string.IsNullOrWhiteSpace(plan.UnknownRequestedCategory) &&
                         signals.Keywords.Count == 0)
                {
                    mismatches.Add("Lệch chủ đề: yêu cầu nguồn chưa nêu rõ môn học hoặc chủ đề nhưng AI tự gán chủ đề từ kho.");
                }
            }

            // 4. ExactDistribution (khi đơn chủ đề hoặc không xung đột)
            if (signals.ExactDistribution.Count > 0 && plan.CategorySlices.Count == 1)
            {
                var slice = plan.CategorySlices[0];
                foreach (var kv in signals.ExactDistribution)
                {
                    if (slice.ExactDistribution.GetValueOrDefault(kv.Key) != kv.Value)
                    {
                        mismatches.Add($"Lệch phân bổ mức {kv.Key}: nguồn yêu cầu {kv.Value}, kế hoạch trả {slice.ExactDistribution.GetValueOrDefault(kv.Key)}.");
                    }
                }
            }

            // 5. MaximizeLevel & chống AI tự gán độ khó khi nguồn không yêu cầu độ khó
            if (!string.IsNullOrWhiteSpace(signals.MaximizeLevel))
            {
                bool hasMax = plan.CategorySlices.Any(s => string.Equals(s.MaximizeLevel, signals.MaximizeLevel, StringComparison.Ordinal))
                              || string.Equals(plan.GlobalConstraints?.GlobalMaximizeLevel, signals.MaximizeLevel, StringComparison.Ordinal);
                if (!hasMax)
                {
                    mismatches.Add($"Thiếu MaximizeLevel '{signals.MaximizeLevel}' trong kế hoạch.");
                }
            }
            else if (!signals.HasAnyLevelConstraint)
            {
                bool inventedLevel = plan.CategorySlices.Any(s =>
                    s.ExactDistribution.Values.Any(v => v > 0) ||
                    !string.IsNullOrWhiteSpace(s.MaximizeLevel))
                    || (plan.GlobalConstraints != null &&
                        (plan.GlobalConstraints.GlobalExactDistribution.Values.Any(v => v > 0) ||
                         !string.IsNullOrWhiteSpace(plan.GlobalConstraints.GlobalMaximizeLevel)));

                if (inventedLevel)
                {
                    mismatches.Add("Lệch độ khó: yêu cầu nguồn không chỉ định độ khó nhưng AI tự gán exactDistribution/maximizeLevel.");
                }
            }

            // 6. FillPolicy (nếu nguồn yêu cầu Strict nhưng AI tự đổi sang Flexible)
            if (signals.ExpectedFillPolicy == FillPolicy.Strict && !signals.HasSoftFillCue)
            {
                bool downgraded = plan.CategorySlices.Any(s => s.FillPolicy == FillPolicy.Flexible && s.ExactDistribution.Count > 0);
                if (downgraded)
                {
                    mismatches.Add("Lệch FillPolicy: nguồn yêu cầu cứng (Strict) nhưng AI tự chuyển sang Flexible.");
                }
            }

            // 7. ImagePreference
            if (signals.ImagePreference.HasValue && signals.ImagePreference.Value != ImagePreference.Any)
            {
                bool hasImgPref = plan.CategorySlices.Any(s => s.ImagePreference == signals.ImagePreference.Value)
                                  || plan.GlobalConstraints?.GlobalImagePreference == signals.ImagePreference.Value;
                if (!hasImgPref)
                {
                    mismatches.Add($"Thiếu ImagePreference '{signals.ImagePreference.Value}' trong kế hoạch.");
                }
            }

            // 8 & 9. MinImageCount & MinImageFillPolicy
            if (signals.MinImageCount.HasValue && signals.MinImageCount.Value > 0)
            {
                int planMinImg = plan.GlobalConstraints?.GlobalMinImageCount
                                 ?? plan.CategorySlices.Sum(s => s.MinImageCount ?? 0);
                if (planMinImg != signals.MinImageCount.Value)
                {
                    mismatches.Add($"Lệch MinImageCount: nguồn yêu cầu {signals.MinImageCount.Value}, kế hoạch trả {planMinImg}.");
                }

                if (signals.MinImageFillPolicy == FillPolicy.Strict)
                {
                    bool keptStrict = (plan.GlobalConstraints?.GlobalMinImageCount > 0 && plan.GlobalConstraints.GlobalMinImageFillPolicy == FillPolicy.Strict)
                                      || plan.CategorySlices.Any(s => s.MinImageCount > 0 && s.MinImageFillPolicy == FillPolicy.Strict);
                    if (!keptStrict)
                    {
                        mismatches.Add("Lệch MinImageFillPolicy: nguồn yêu cầu ngưỡng ảnh cứng (Strict) nhưng AI tự hạ sang Flexible.");
                    }
                }
            }

            // 10, 11, 12. Keywords, KeywordOperator, KeywordMatchMode
            if (signals.Keywords.Count > 0)
            {
                var planKws = plan.CategorySlices.SelectMany(s => s.Keywords).ToList();
                foreach (var kw in signals.Keywords)
                {
                    if (!planKws.Any(pk => string.Equals(pk, kw, StringComparison.OrdinalIgnoreCase) ||
                                           QuestionBankCandidateLoader.NormalizeForMatch(pk) == QuestionBankCandidateLoader.NormalizeForMatch(kw)))
                    {
                        mismatches.Add($"Thiếu từ khóa '{kw}' trong kế hoạch.");
                    }
                }

                if (signals.KeywordOperator == KeywordOperator.And &&
                    !plan.CategorySlices.Any(s => s.KeywordOperator == KeywordOperator.And))
                {
                    mismatches.Add("Lệch KeywordOperator: nguồn yêu cầu AND nhưng AI trả OR.");
                }

                if (signals.KeywordMatchMode == KeywordMatchMode.Strict &&
                    !plan.CategorySlices.Any(s => s.KeywordMatchMode == KeywordMatchMode.Strict))
                {
                    mismatches.Add("Lệch KeywordMatchMode: nguồn yêu cầu Strict nhưng AI trả Prefer.");
                }
            }

            // 13. CrossCategoryFillPolicy
            if (signals.CategorySlices.Count >= 2 && signals.CrossCategoryFillPolicy == FillPolicy.Strict &&
                plan.CrossCategoryFillPolicy != FillPolicy.Strict)
            {
                mismatches.Add("Lệch CrossCategoryFillPolicy: nguồn nêu rõ số câu từng môn (Strict) nhưng AI tự chuyển sang Flexible.");
            }

            if (mismatches.Count > 0)
            {
                Console.WriteLine($"[GroqConsistencyMismatch] {string.Join(" | ", mismatches)}");
            }

            return new PlanValidationResult
            {
                IsValid = mismatches.Count == 0,
                FailedLayer = mismatches.Count == 0 ? 0 : 3,
                Errors = mismatches,
                ErrorMessage = mismatches.FirstOrDefault()
            };
        }

        /// <summary>
        /// Tầng 4: Kiểm tra khả năng thực thi bằng chính SlotAllocationSolver dùng chung với BankQuestionSelector.
        /// </summary>
        public static PlanValidationResult ValidateFeasibility(
            ExamCreationPlan plan,
            IReadOnlyList<BankQuestionCandidate> validCandidates,
            PriorUsageContext priorUsage,
            HashSet<int>? excludeIds = null,
            IReadOnlyList<(string Fingerprint, string OptionSig)>? excludeSignatures = null)
        {
            var alloc = SlotAllocationSolver.SolveAllocation(
                plan,
                validCandidates,
                priorUsage,
                excludeIds,
                excludeSignatures);

            return new PlanValidationResult
            {
                IsValid = alloc.IsFeasible,
                FailedLayer = alloc.IsFeasible ? 0 : 4,
                ErrorMessage = alloc.FailureMessage,
                FeasibilityResult = alloc
            };
        }

        public static string? MapCategoryToAllowed(string? rawCategory, IReadOnlyList<string> allowedCategories)
        {
            if (string.IsNullOrWhiteSpace(rawCategory)) return null;
            var trimmed = rawCategory.Trim();

            var exact = allowedCategories.FirstOrDefault(c => string.Equals(c, trimmed, StringComparison.OrdinalIgnoreCase));
            if (exact != null) return exact;

            var matched = allowedCategories.FirstOrDefault(c => QuestionBankCandidateLoader.IsCategoryMatch(c, trimmed));
            return matched;
        }

        private static bool TryGetStrictInt(JsonElement elem, out int value)
        {
            value = 0;
            // Tắt AllowReadingFromString: chỉ chấp nhận JsonValueKind.Number
            if (elem.ValueKind != JsonValueKind.Number) return false;
            return elem.TryGetInt32(out value);
        }

        private static bool TryParseStrictEnum<TEnum>(JsonElement elem, out TEnum value) where TEnum : struct, Enum
        {
            value = default;
            if (elem.ValueKind != JsonValueKind.String) return false;
            var s = elem.GetString();
            if (string.IsNullOrWhiteSpace(s)) return false;
            return Enum.TryParse<TEnum>(s.Trim(), ignoreCase: true, out value) && Enum.IsDefined(typeof(TEnum), value);
        }

        private static bool TryParseStringList(JsonElement elem, out List<string> list, out string? error)
        {
            list = new List<string>();
            error = null;
            if (elem.ValueKind != JsonValueKind.Array)
            {
                error = "Trường danh sách chuỗi phải là mảng.";
                return false;
            }
            foreach (var item in elem.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                {
                    error = "Mỗi phần tử trong danh sách phải là chuỗi.";
                    return false;
                }
                var s = item.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(s)) list.Add(s);
            }
            return true;
        }

        private static bool TryParseIntList(JsonElement elem, out List<int> list, out string? error)
        {
            list = new List<int>();
            error = null;
            if (elem.ValueKind != JsonValueKind.Array)
            {
                error = "Trường danh sách chỉ số phải là mảng.";
                return false;
            }
            foreach (var item in elem.EnumerateArray())
            {
                if (!TryGetStrictInt(item, out int val))
                {
                    error = "Mỗi phần tử trong danh sách chỉ số phải là số nguyên (không chấp nhận chuỗi).";
                    return false;
                }
                list.Add(val);
            }
            return true;
        }

        private static bool TryParseLevelDistributionObject(
            JsonElement elem,
            out Dictionary<string, int> dist,
            out string? error)
        {
            dist = new Dictionary<string, int>(StringComparer.Ordinal);
            error = null;
            if (elem.ValueKind != JsonValueKind.Object)
            {
                error = "Phân bổ độ khó phải là JSON object.";
                return false;
            }
            foreach (var prop in elem.EnumerateObject())
            {
                if (!QuestionBankCandidateLoader.TryCanonicalizeLevel(prop.Name, out var canonLvl))
                {
                    error = $"Cấp độ không hợp lệ '{prop.Name}' trong exactDistribution.";
                    return false;
                }
                if (!TryGetStrictInt(prop.Value, out int cnt))
                {
                    error = $"Số lượng của mức '{prop.Name}' phải là số nguyên (không chấp nhận chuỗi).";
                    return false;
                }
                dist[canonLvl] = dist.GetValueOrDefault(canonLvl) + cnt;
            }
            return true;
        }
    }
}
