using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using QuizApi.Models;

namespace QuizApi.Services.ExamAssistant
{
    public sealed class PriorUsageContext
    {
        public HashSet<int> UsedQuestionIds { get; } = new();
        public List<(string Fingerprint, string OptionSig)> UsedSignatures { get; } = new();
        public HashSet<string> FastExactFingerprints { get; } = new(StringComparer.Ordinal);

        public void Add(int? questionId, string fingerprint, string optionSig)
        {
            if (questionId.HasValue && questionId.Value > 0)
            {
                UsedQuestionIds.Add(questionId.Value);
            }
            if (!string.IsNullOrEmpty(fingerprint))
            {
                FastExactFingerprints.Add(fingerprint);
                UsedSignatures.Add((fingerprint, optionSig ?? string.Empty));
            }
        }

        public bool IsPriorUsed(BankQuestionCandidate c)
        {
            if (UsedQuestionIds.Contains(c.QuestionId)) return true;
            return QuestionBankCandidateLoader.IsDuplicateAgainstSignatures(
                (c.Fingerprint, c.OptionSig),
                UsedSignatures,
                FastExactFingerprints);
        }
    }

    public static class KeywordMatcher
    {
        public sealed class KeywordEval
        {
            public int DistinctMatchedCount { get; init; }
            public int TotalKeywords { get; init; }
            public bool MatchesAll => TotalKeywords > 0 && DistinctMatchedCount == TotalKeywords;
            public bool MatchesAny => DistinctMatchedCount > 0;
            public int Score { get; init; }
        }

        private static bool HasSpecialProgrammingSymbol(string kw)
        {
            return kw.Any(ch => ch is '#' or '+' or '.' or '/' or '-');
        }

        public static bool TextMatchesKeyword(string rawText, string normalizedText, string keyword)
        {
            if (string.IsNullOrWhiteSpace(keyword)) return false;
            var trimmedKw = keyword.Trim();

            if (HasSpecialProgrammingSymbol(trimmedKw))
            {
                if (string.IsNullOrWhiteSpace(rawText)) return false;
                var escaped = Regex.Escape(trimmedKw);
                string trailingBoundary = trimmedKw.EndsWith("#", StringComparison.Ordinal)
                    ? "(?![a-zA-Z0-9#])"
                    : trimmedKw.EndsWith("+", StringComparison.Ordinal)
                        ? "(?![a-zA-Z0-9+])"
                        : "(?![a-zA-Z0-9])";

                string pattern = $@"(?<![a-zA-Z0-9]){escaped}{trailingBoundary}";
                return Regex.IsMatch(rawText, pattern, RegexOptions.IgnoreCase);
            }

            var normKw = QuestionBankCandidateLoader.NormalizeForMatch(trimmedKw);
            if (string.IsNullOrEmpty(normKw) || string.IsNullOrEmpty(normalizedText))
                return false;

            if (normKw.Length <= 4 && !normKw.Contains(' ', StringComparison.Ordinal))
            {
                return Regex.IsMatch(
                    normalizedText,
                    $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(normKw)}(?![\p{{L}}\p{{N}}])");
            }

            return Regex.IsMatch(
                normalizedText,
                $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(normKw)}(?![\p{{L}}\p{{N}}])");
        }

        public static KeywordEval Evaluate(BankQuestionCandidate candidate, IReadOnlyList<string> keywords)
        {
            if (keywords == null || keywords.Count == 0)
            {
                return new KeywordEval { DistinctMatchedCount = 0, TotalKeywords = 0, Score = 0 };
            }

            var distinctKws = keywords
                .Where(k => !string.IsNullOrWhiteSpace(k))
                .Select(k => k.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (distinctKws.Count == 0)
            {
                return new KeywordEval { DistinctMatchedCount = 0, TotalKeywords = 0, Score = 0 };
            }

            var rawExtra = string.Join(" ", new[]
            {
                candidate.Entity.Explanation,
                candidate.Entity.OptionA,
                candidate.Entity.OptionB,
                candidate.Entity.OptionC,
                candidate.Entity.OptionD
            }.Where(s => !string.IsNullOrWhiteSpace(s)));

            int distinctMatched = 0;
            int score = 0;

            foreach (var kw in distinctKws)
            {
                bool inContent = TextMatchesKeyword(candidate.Entity.Content, candidate.NormalizedContent, kw);
                bool inExtra = TextMatchesKeyword(rawExtra, candidate.NormalizedExtraText, kw);

                if (inContent || inExtra)
                {
                    distinctMatched++;
                    if (inContent) score += 3;
                    if (inExtra) score += 1;
                }
            }

            if (distinctMatched > 0)
            {
                score += distinctMatched * 2;
            }

            return new KeywordEval
            {
                DistinctMatchedCount = distinctMatched,
                TotalKeywords = distinctKws.Count,
                Score = score
            };
        }

        public static bool PassesStrictFilter(KeywordEval eval, KeywordOperator op)
        {
            if (eval.TotalKeywords == 0) return true;
            return op == KeywordOperator.And ? eval.MatchesAll : eval.MatchesAny;
        }

        public static int GetKeywordTier(KeywordEval eval, KeywordOperator op)
        {
            if (eval.TotalKeywords == 0) return 0;
            if (op == KeywordOperator.And)
            {
                if (eval.MatchesAll) return 2;
                if (eval.MatchesAny) return 1;
                return 0;
            }
            return eval.MatchesAny ? 1 : 0;
        }
    }

    public static class SlotAllocationSolver
    {
        private sealed class SliceWorkingState
        {
            public int SliceIndex { get; init; }
            public required CategorySlicePlan Slice { get; init; }
            public List<BankQuestionCandidate> EligiblePool { get; init; } = new();
            public Dictionary<(string Level, bool HasImage, int Tier), int> Capacities { get; } = new();
            public Dictionary<(string Level, bool HasImage, int Tier), int> Allocated { get; } = new();
            public Dictionary<string, int> LockedLevelMinimums { get; } = new(StringComparer.Ordinal);
            public int TargetCount { get; set; }

            public int TotalAllocated => Allocated.Values.Sum();
            public int TotalAvailable => Capacities.Values.Sum();
            public int RemainingCapacity((string Level, bool HasImage, int Tier) key)
                => Math.Max(0, Capacities.GetValueOrDefault(key) - Allocated.GetValueOrDefault(key));
            public int TotalRemainingCapacity => Capacities.Sum(kv => Math.Max(0, kv.Value - Allocated.GetValueOrDefault(kv.Key)));
        }

        private static string[] GetFillLevelsOrder(
            string? maximizeLevel,
            IReadOnlyDictionary<string, int> exactDistribution)
        {
            if (!string.IsNullOrWhiteSpace(maximizeLevel) &&
                QuestionBankCandidateLoader.TryCanonicalizeLevel(maximizeLevel, out var maxCanon))
            {
                return maxCanon switch
                {
                    "Cao cấp" => new[] { "Cao cấp", "Trung cấp", "Sơ cấp" },
                    "Sơ cấp" => new[] { "Sơ cấp", "Trung cấp", "Cao cấp" },
                    _ => new[] { "Trung cấp", "Cao cấp", "Sơ cấp" }
                };
            }

            if (exactDistribution != null && exactDistribution.Count == 1)
            {
                var single = exactDistribution.Keys.First();
                return single switch
                {
                    "Cao cấp" => new[] { "Trung cấp", "Sơ cấp", "Cao cấp" },
                    "Sơ cấp" => new[] { "Trung cấp", "Cao cấp", "Sơ cấp" },
                    _ => new[] { "Cao cấp", "Sơ cấp", "Trung cấp" }
                };
            }

            if (exactDistribution != null && exactDistribution.Count > 1)
            {
                var unlisted = QuestionBankCandidateLoader.CanonicalLevelsOrder
                    .Where(l => !exactDistribution.ContainsKey(l) || exactDistribution[l] <= 0)
                    .ToList();
                var listed = QuestionBankCandidateLoader.CanonicalLevelsOrder
                    .Where(l => exactDistribution.TryGetValue(l, out var c) && c > 0)
                    .ToList();
                return unlisted.Concat(listed).ToArray();
            }

            return new[] { "Trung cấp", "Sơ cấp", "Cao cấp" };
        }

        private static bool ShouldAlternateAroundMedium(
            string? maximizeLevel,
            IReadOnlyDictionary<string, int> exactDistribution)
        {
            if (!string.IsNullOrWhiteSpace(maximizeLevel) &&
                QuestionBankCandidateLoader.TryCanonicalizeLevel(maximizeLevel, out var canon) &&
                canon == "Trung cấp")
            {
                return true;
            }
            if (exactDistribution != null && exactDistribution.Count == 1 && exactDistribution.ContainsKey("Trung cấp"))
            {
                return true;
            }
            return false;
        }

        /// <summary>
        /// Bộ giải phân bổ bucket dùng chung giữa Tầng 4 (FeasibilityChecker) và BankQuestionSelector.
        /// Đảm bảo Tier 1 luôn được ưu tiên tuyệt đối trước Tier 2.
        /// </summary>
        public static SlotAllocationResult SolveAllocation(
            ExamCreationPlan plan,
            IReadOnlyList<BankQuestionCandidate> allValidCandidates,
            PriorUsageContext priorUsage,
            HashSet<int>? excludeIds = null,
            IReadOnlyList<(string Fingerprint, string OptionSig)>? excludeSignatures = null)
        {
            var result = new SlotAllocationResult();

            if (plan.MissingCategory || plan.CategorySlices.Count == 0)
            {
                result.IsFeasible = false;
                result.FailureMessage = "Chưa xác định chủ đề hợp lệ cho đề thi.";
                return result;
            }

            var excludeExactFps = new HashSet<string>(StringComparer.Ordinal);
            if (excludeSignatures != null)
            {
                foreach (var s in excludeSignatures)
                {
                    if (!string.IsNullOrEmpty(s.Fingerprint)) excludeExactFps.Add(s.Fingerprint);
                }
            }

            // Bước 1: Lọc điều kiện cứng cho từng slice & khử trùng trong nội bộ kho
            var sliceStates = new List<SliceWorkingState>();
            var globalClaimedIds = new HashSet<int>();
            var globalClaimedSigs = new List<(string Fingerprint, string OptionSig, string ImageIdentity)>();
            var globalClaimedFps = new HashSet<(string Fingerprint, string ImageIdentity)>();

            for (int i = 0; i < plan.CategorySlices.Count; i++)
            {
                var slice = plan.CategorySlices[i];
                var state = new SliceWorkingState
                {
                    SliceIndex = i,
                    Slice = slice,
                    TargetCount = slice.TargetCount
                };

                var effectiveImgPref = slice.ImagePreference != ImagePreference.Any
                    ? slice.ImagePreference
                    : (plan.GlobalConstraints?.GlobalImagePreference ?? ImagePreference.Any);

                var catCandidates = allValidCandidates
                    .Where(c => QuestionBankCandidateLoader.IsCategoryMatch(c.CanonicalCategory, slice.Category))
                    .OrderBy(c => c.QuestionId)
                    .ToList();

                foreach (var c in catCandidates)
                {
                    if (excludeIds != null && excludeIds.Contains(c.QuestionId)) continue;
                    if (excludeSignatures != null &&
                        QuestionBankCandidateLoader.IsDuplicateAgainstSignatures((c.Fingerprint, c.OptionSig), excludeSignatures, excludeExactFps))
                    {
                        continue;
                    }

                    // Không để 1 câu hỏi (hoặc bản gần trùng) thuộc đồng thời 2 slice
                    if (globalClaimedIds.Contains(c.QuestionId) ||
                        QuestionBankCandidateLoader.IsDuplicateAgainstSignatures((c.Fingerprint, c.OptionSig, c.ImageIdentity), globalClaimedSigs, globalClaimedFps))
                    {
                        continue;
                    }

                    if (effectiveImgPref == ImagePreference.OnlyImage && !c.HasImage) continue;
                    if (effectiveImgPref == ImagePreference.ExcludeImage && c.HasImage) continue;

                    if (slice.Keywords.Count > 0 && slice.KeywordMatchMode == KeywordMatchMode.Strict)
                    {
                        var eval = KeywordMatcher.Evaluate(c, slice.Keywords);
                        if (!KeywordMatcher.PassesStrictFilter(eval, slice.KeywordOperator))
                            continue;
                    }

                    globalClaimedIds.Add(c.QuestionId);
                    globalClaimedSigs.Add((c.Fingerprint, c.OptionSig, c.ImageIdentity));
                    globalClaimedFps.Add((c.Fingerprint, c.ImageIdentity));

                    state.EligiblePool.Add(c);
                    int tier = priorUsage.IsPriorUsed(c) ? 2 : 1;
                    var key = (c.CanonicalLevel, c.HasImage, tier);
                    state.Capacities[key] = state.Capacities.GetValueOrDefault(key) + 1;
                }

                sliceStates.Add(state);
            }

            // Helper: rút slot từ một danh sách mức độ cho một cặp (img, tier)
            int TakeFromLevelsForImage(
                SliceWorkingState st,
                int countNeeded,
                IReadOnlyList<string> levelOrder,
                bool img,
                int tier,
                bool alternateLastTwo)
            {
                if (countNeeded <= 0) return 0;
                int taken = 0;

                if (alternateLastTwo && levelOrder.Count == 2)
                {
                    int idx = 0;
                    bool progressed = true;
                    while (taken < countNeeded && progressed)
                    {
                        progressed = false;
                        for (int attempt = 0; attempt < 2 && taken < countNeeded; attempt++)
                        {
                            var lvl = levelOrder[(idx + attempt) % 2];
                            var key = (lvl, img, tier);
                            if (st.RemainingCapacity(key) > 0)
                            {
                                st.Allocated[key] = st.Allocated.GetValueOrDefault(key) + 1;
                                taken++;
                                progressed = true;
                                idx = (idx + attempt + 1) % 2;
                                break;
                            }
                        }
                    }
                }
                else
                {
                    foreach (var lvl in levelOrder)
                    {
                        if (taken >= countNeeded) break;
                        var key = (lvl, img, tier);
                        int avail = st.RemainingCapacity(key);
                        if (avail <= 0) continue;
                        int take = Math.Min(avail, countNeeded - taken);
                        st.Allocated[key] = st.Allocated.GetValueOrDefault(key) + take;
                        taken += take;
                    }
                }

                return taken;
            }

            // Helper: rút slot từ một state theo danh sách khóa ưu tiên (luôn Tier 1 trước Tier 2)
            int TakeFromState(
                SliceWorkingState st,
                int countNeeded,
                IReadOnlyList<string> levelOrder,
                bool? requireImage,
                bool preferImage,
                bool alternateLastTwo = false)
            {
                if (countNeeded <= 0) return 0;
                int taken = 0;

                // Chính sách A: Tier 1 tuyệt đối trước Tier 2
                foreach (int tier in new[] { 1, 2 })
                {
                    if (taken >= countNeeded) break;

                    bool[] imgOrder = requireImage.HasValue
                        ? new[] { requireImage.Value }
                        : preferImage
                            ? new[] { true, false }
                            : new[] { false, true };

                    if (preferImage && !requireImage.HasValue)
                    {
                        // Khi ưu tiên ảnh trên nhiều mức độ cho phép, lấy câu có ảnh trước trên tất cả các mức rồi mới lấy câu chữ
                        foreach (var img in imgOrder)
                        {
                            if (taken >= countNeeded) break;
                            taken += TakeFromLevelsForImage(st, countNeeded - taken, levelOrder, img, tier, alternateLastTwo);
                        }
                    }
                    else if (alternateLastTwo && levelOrder.Count == 2)
                    {
                        // Luân phiên giữa 2 mức (VD Cao cấp <-> Sơ cấp khi bù cho Trung cấp)
                        int idx = 0;
                        bool progressed = true;
                        while (taken < countNeeded && progressed)
                        {
                            progressed = false;
                            for (int attempt = 0; attempt < 2 && taken < countNeeded; attempt++)
                            {
                                var lvl = levelOrder[(idx + attempt) % 2];
                                foreach (var img in imgOrder)
                                {
                                    var key = (lvl, img, tier);
                                    if (st.RemainingCapacity(key) > 0)
                                    {
                                        st.Allocated[key] = st.Allocated.GetValueOrDefault(key) + 1;
                                        taken++;
                                        progressed = true;
                                        idx = (idx + attempt + 1) % 2;
                                        break;
                                    }
                                }
                            }
                        }
                    }
                    else
                    {
                        foreach (var lvl in levelOrder)
                        {
                            if (taken >= countNeeded) break;
                            foreach (var img in imgOrder)
                            {
                                if (taken >= countNeeded) break;
                                var key = (lvl, img, tier);
                                int avail = st.RemainingCapacity(key);
                                if (avail <= 0) continue;
                                int take = Math.Min(avail, countNeeded - taken);
                                st.Allocated[key] = st.Allocated.GetValueOrDefault(key) + take;
                                taken += take;
                            }
                        }
                    }
                }

                return taken;
            }

            // Bước 2.1: Bảo toàn và phân bổ các ràng buộc CỨNG cấp Slice trước
            foreach (var st in sliceStates)
            {
                var slice = st.Slice;
                var effectiveImgPref = slice.ImagePreference != ImagePreference.Any
                    ? slice.ImagePreference
                    : (plan.GlobalConstraints?.GlobalImagePreference ?? ImagePreference.Any);
                bool preferImg = effectiveImgPref == ImagePreference.PreferImage || (slice.MinImageCount ?? 0) > 0;

                // Nếu slice có ExactDistribution
                if (slice.ExactDistribution.Count > 0)
                {
                    foreach (var lvl in QuestionBankCandidateLoader.CanonicalLevelsOrder)
                    {
                        if (!slice.ExactDistribution.TryGetValue(lvl, out int reqCount) || reqCount <= 0)
                            continue;

                        int got = TakeFromState(st, reqCount, new[] { lvl }, requireImage: null, preferImage: preferImg);

                        if (slice.FillPolicy == FillPolicy.Strict)
                        {
                            st.LockedLevelMinimums[lvl] = reqCount;
                            if (got < reqCount)
                            {
                                result.Failures.Add(new SliceShortfallDetail
                                {
                                    Category = slice.Category,
                                    Criterion = $"level:{lvl}",
                                    Requested = reqCount,
                                    Available = got,
                                    Message = $"Kho \"{slice.Category}\" mức {lvl} chỉ có {got} câu hợp lệ (yêu cầu {reqCount} câu, thiếu {reqCount - got} câu)."
                                });
                            }
                        }
                        else if (got < reqCount)
                        {
                            // Flexible ExactDistribution -> ghi nhận tự bù sau
                            int missing = reqCount - got;
                            result.SoftAdjustments.Add(new ShortfallReasonDto
                            {
                                Criterion = $"level:{lvl}",
                                Requested = reqCount,
                                Matched = got,
                                AutoFilled = missing,
                                Reason = $"Kho {slice.Category} chỉ có {got}/{reqCount} câu {lvl} hợp lệ, hệ thống tự bù {missing} câu từ mức kế cận."
                            });
                        }
                    }
                }

                // Kiểm tra MinImageCount cấp slice:
                // - Nếu có ExactDistribution (Strict) toàn phần (sum == TargetCount): chỉ kiểm tra trong các mức đã khóa, KHÔNG tràn sang mức chưa nêu!
                // - Nếu có MaximizeLevel hoặc Flexible hoặc slot tự do: giữ trước số slot ảnh tối thiểu từ mức mục tiêu -> mức kế cận
                if (slice.MinImageCount.HasValue && slice.MinImageCount.Value > 0)
                {
                    int targetImgs = slice.MinImageCount.Value;
                    int currentImgs = st.Allocated.Where(kv => kv.Key.HasImage).Sum(kv => kv.Value);
                    int neededImgs = Math.Max(0, targetImgs - currentImgs);

                    int freeSlotsInSlice = Math.Max(0, st.TargetCount - st.TotalAllocated);
                    if (neededImgs > 0 && freeSlotsInSlice > 0)
                    {
                        var imgLevelOrder = GetFillLevelsOrder(slice.MaximizeLevel, slice.ExactDistribution);
                        int toReserve = Math.Min(neededImgs, freeSlotsInSlice);
                        int gotImgs = TakeFromState(st, toReserve, imgLevelOrder, requireImage: true, preferImage: true);
                        currentImgs += gotImgs;
                        neededImgs = Math.Max(0, targetImgs - currentImgs);
                    }

                    if (neededImgs > 0)
                    {
                        if (slice.MinImageFillPolicy == FillPolicy.Strict)
                        {
                            result.Failures.Add(new SliceShortfallDetail
                            {
                                Category = slice.Category,
                                Criterion = "image:min",
                                Requested = targetImgs,
                                Available = currentImgs,
                                Message = $"Kho \"{slice.Category}\" chỉ có tối đa {currentImgs}/{targetImgs} câu có hình ảnh thỏa mãn các ràng buộc đã chọn (thiếu {neededImgs} câu có ảnh)."
                            });
                        }
                        else
                        {
                            result.SoftAdjustments.Add(new ShortfallReasonDto
                            {
                                Criterion = "image:min",
                                Requested = targetImgs,
                                Matched = currentImgs,
                                AutoFilled = neededImgs,
                                Reason = $"Kho {slice.Category} chỉ có {currentImgs}/{targetImgs} câu có hình ảnh trong các mức hợp lệ, phần còn lại được bù bằng câu dạng chữ."
                            });
                        }
                    }
                }
            }

            if (result.Failures.Count > 0)
            {
                result.IsFeasible = false;
                result.FailureMessage = string.Join(" ", result.Failures.Select(f => f.Message));
                return result;
            }

            // Bước 2.2: Giải ràng buộc Toàn đề (GlobalConstraints) trên slot tự do còn lại & hoán đổi ảnh không phá Slice
            var global = plan.GlobalConstraints;
            if (global != null)
            {
                // 2.2a: GlobalExactDistribution trên phần slot tự do còn lại của các slice
                if (global.GlobalExactDistribution.Count > 0)
                {
                    foreach (var lvl in QuestionBankCandidateLoader.CanonicalLevelsOrder)
                    {
                        if (!global.GlobalExactDistribution.TryGetValue(lvl, out int reqGlobal) || reqGlobal <= 0)
                            continue;

                        int alreadyLvl = sliceStates.Sum(st => st.Allocated.Where(kv => kv.Key.Level == lvl).Sum(kv => kv.Value));
                        int stillNeed = Math.Max(0, reqGlobal - alreadyLvl);

                        if (stillNeed > 0)
                        {
                            // Rút từ các slice còn slot tự do, Tier 1 trước Tier 2
                            foreach (int tier in new[] { 1, 2 })
                            {
                                if (stillNeed <= 0) break;
                                bool preferImgGlobal = global.GlobalImagePreference == ImagePreference.PreferImage || (global.GlobalMinImageCount ?? 0) > 0;
                                foreach (var img in preferImgGlobal ? new[] { true, false } : new[] { false, true })
                                {
                                    foreach (var st in sliceStates.OrderByDescending(s => s.TargetCount - s.TotalAllocated))
                                    {
                                        if (stillNeed <= 0) break;
                                        int freeInSlice = Math.Max(0, st.TargetCount - st.TotalAllocated);
                                        if (freeInSlice <= 0) continue;
                                        var key = (lvl, img, tier);
                                        int avail = Math.Min(freeInSlice, st.RemainingCapacity(key));
                                        if (avail <= 0) continue;
                                        int take = Math.Min(avail, stillNeed);
                                        st.Allocated[key] = st.Allocated.GetValueOrDefault(key) + take;
                                        stillNeed -= take;
                                    }
                                }
                            }
                        }

                        if (stillNeed > 0)
                        {
                            if (global.GlobalFillPolicy == FillPolicy.Strict)
                            {
                                result.Failures.Add(new SliceShortfallDetail
                                {
                                    Category = "Toàn đề",
                                    Criterion = $"global_level:{lvl}",
                                    Requested = reqGlobal,
                                    Available = reqGlobal - stillNeed,
                                    Message = $"Không đủ câu mức {lvl} trên các phần slot tự do (yêu cầu {reqGlobal}, chỉ đáp ứng được {reqGlobal - stillNeed})."
                                });
                            }
                            else
                            {
                                result.SoftAdjustments.Add(new ShortfallReasonDto
                                {
                                    Criterion = $"global_level:{lvl}",
                                    Requested = reqGlobal,
                                    Matched = reqGlobal - stillNeed,
                                    AutoFilled = stillNeed,
                                    Reason = $"Toàn đề chỉ đáp ứng được {reqGlobal - stillNeed}/{reqGlobal} câu {lvl}, phần còn lại được tự bù."
                                });
                            }
                        }
                    }
                }

                // 2.2b: GlobalMinImageCount (hoán đổi trong cùng Category × Level × Tier trước, sau đó giữ slot ảnh ở các slot tự do còn lại)
                if (global.GlobalMinImageCount.HasValue && global.GlobalMinImageCount.Value > 0)
                {
                    int targetGlobalImgs = global.GlobalMinImageCount.Value;
                    int currentGlobalImgs = sliceStates.Sum(st => st.Allocated.Where(kv => kv.Key.HasImage).Sum(kv => kv.Value));
                    int needImgs = Math.Max(0, targetGlobalImgs - currentGlobalImgs);

                    // Thử hoán đổi slot chữ -> slot ảnh trong cùng (Slice, Level, Tier) để không phá ràng buộc slice và không vi phạm Tier 1 trước Tier 2
                    if (needImgs > 0)
                    {
                        foreach (var st in sliceStates)
                        {
                            foreach (int tier in new[] { 1, 2 })
                            {
                                foreach (var lvl in QuestionBankCandidateLoader.CanonicalLevelsOrder)
                                {
                                    if (needImgs <= 0) break;
                                    var textKey = (lvl, false, tier);
                                    var imgKey = (lvl, true, tier);
                                    int allocatedText = st.Allocated.GetValueOrDefault(textKey);
                                    int availImg = st.RemainingCapacity(imgKey);
                                    int swap = Math.Min(needImgs, Math.Min(allocatedText, availImg));
                                    if (swap > 0)
                                    {
                                        st.Allocated[textKey] -= swap;
                                        st.Allocated[imgKey] = st.Allocated.GetValueOrDefault(imgKey) + swap;
                                        needImgs -= swap;
                                        currentGlobalImgs += swap;
                                    }
                                }
                            }
                        }
                    }

                    // Sau đó giữ slot ảnh trong các slot tự do còn lại của các slice (Tier 1 trước Tier 2)
                    if (needImgs > 0)
                    {
                        var globalOrder = GetFillLevelsOrder(global.GlobalMaximizeLevel, global.GlobalExactDistribution);
                        foreach (int tier in new[] { 1, 2 })
                        {
                            if (needImgs <= 0) break;
                            foreach (var lvl in globalOrder)
                            {
                                if (needImgs <= 0) break;
                                foreach (var st in sliceStates.OrderByDescending(s => s.TargetCount - s.TotalAllocated))
                                {
                                    if (needImgs <= 0) break;
                                    int freeInSlice = Math.Max(0, st.TargetCount - st.TotalAllocated);
                                    if (freeInSlice <= 0) continue;
                                    var imgKey = (lvl, true, tier);
                                    int avail = Math.Min(freeInSlice, st.RemainingCapacity(imgKey));
                                    if (avail <= 0) continue;
                                    int take = Math.Min(avail, needImgs);
                                    st.Allocated[imgKey] = st.Allocated.GetValueOrDefault(imgKey) + take;
                                    needImgs -= take;
                                    currentGlobalImgs += take;
                                }
                            }
                        }
                    }

                    if (needImgs > 0)
                    {
                        if (global.GlobalMinImageFillPolicy == FillPolicy.Strict)
                        {
                            result.Failures.Add(new SliceShortfallDetail
                            {
                                Category = "Toàn đề",
                                Criterion = "global_image:min",
                                Requested = targetGlobalImgs,
                                Available = currentGlobalImgs,
                                Message = $"Toàn đề chỉ đáp ứng được tối đa {currentGlobalImgs}/{targetGlobalImgs} câu có hình ảnh mà không phá vỡ ràng buộc từng môn (thiếu {needImgs} câu có ảnh)."
                            });
                        }
                        else
                        {
                            result.SoftAdjustments.Add(new ShortfallReasonDto
                            {
                                Criterion = "global_image:min",
                                Requested = targetGlobalImgs,
                                Matched = currentGlobalImgs,
                                AutoFilled = needImgs,
                                Reason = $"Toàn đề lấy được {currentGlobalImgs}/{targetGlobalImgs} câu có hình ảnh, phần còn lại bù bằng câu dạng chữ."
                            });
                        }
                    }
                }
            }

            if (result.Failures.Count > 0)
            {
                result.IsFeasible = false;
                result.FailureMessage = string.Join(" ", result.Failures.Select(f => f.Message));
                return result;
            }

            // Bước 2.3: Lấp đầy các slot tự do còn lại của từng Slice (tôn trọng MaximizeLevel, Partial fill order, PreferImage, Tier 1 -> Tier 2)
            int crossCategoryDeficit = 0;
            var originalSliceTargets = sliceStates.ToDictionary(s => s.SliceIndex, s => s.TargetCount);

            foreach (var st in sliceStates)
            {
                int remaining = st.TargetCount - st.TotalAllocated;
                if (remaining <= 0) continue;

                var slice = st.Slice;
                var effectiveImgPref = slice.ImagePreference != ImagePreference.Any
                    ? slice.ImagePreference
                    : (plan.GlobalConstraints?.GlobalImagePreference ?? ImagePreference.Any);
                bool preferImg = effectiveImgPref == ImagePreference.PreferImage || (slice.MinImageCount ?? 0) > 0;

                var effectiveMaximize = !string.IsNullOrWhiteSpace(slice.MaximizeLevel)
                    ? slice.MaximizeLevel
                    : plan.GlobalConstraints?.GlobalMaximizeLevel;

                var levelOrder = GetFillLevelsOrder(effectiveMaximize, slice.ExactDistribution);
                bool altMedium = ShouldAlternateAroundMedium(effectiveMaximize, slice.ExactDistribution);

                int filledPrimary = 0;
                int filledAdjacent = 0;

                if (!string.IsNullOrWhiteSpace(effectiveMaximize) &&
                    QuestionBankCandidateLoader.TryCanonicalizeLevel(effectiveMaximize, out var maxLvl))
                {
                    int gotMax = TakeFromState(st, remaining, new[] { maxLvl }, requireImage: null, preferImage: preferImg);
                    filledPrimary = gotMax;
                    remaining -= gotMax;

                    if (remaining > 0)
                    {
                        var adjLevels = SuggestedActionBuilder.GetAdjacentLevels(maxLvl);
                        int gotAdj = TakeFromState(st, remaining, adjLevels, requireImage: null, preferImage: preferImg, alternateLastTwo: altMedium);
                        filledAdjacent = gotAdj;
                        remaining -= gotAdj;

                        if (gotAdj > 0)
                        {
                            int totalMaxNow = st.Allocated.Where(kv => kv.Key.Level == maxLvl).Sum(kv => kv.Value);
                            var adjSummary = string.Join(", ",
                                adjLevels
                                    .Select(l => (Level: l, Count: st.Allocated.Where(kv => kv.Key.Level == l).Sum(kv => kv.Value)))
                                    .Where(x => x.Count > 0)
                                    .Select(x => $"{x.Count} {x.Level}"));

                            result.AutoFilledCount += gotAdj;
                            result.SoftAdjustments.Add(new ShortfallReasonDto
                            {
                                Criterion = $"level:{maxLvl}",
                                Requested = st.TargetCount,
                                Matched = totalMaxNow,
                                AutoFilled = gotAdj,
                                Reason = $"Kho {slice.Category} chỉ có tối đa {totalMaxNow} câu {maxLvl} hợp lệ, đã tự bù {gotAdj} câu ({adjSummary})."
                            });
                        }
                    }
                }
                else
                {
                    int got = TakeFromState(st, remaining, levelOrder, requireImage: null, preferImage: preferImg, alternateLastTwo: altMedium);
                    remaining -= got;

                    if (slice.ExactDistribution.Count > 0 && got > 0)
                    {
                        int exactSum = slice.ExactDistribution.Values.Sum();
                        if (exactSum < st.TargetCount)
                        {
                            result.AutoFilledCount += got;
                            result.SoftAdjustments.Add(new ShortfallReasonDto
                            {
                                Criterion = "partial_distribution",
                                Requested = st.TargetCount,
                                Matched = exactSum,
                                AutoFilled = got,
                                Reason = $"Bạn đã chỉ định {exactSum}/{st.TargetCount} câu theo độ khó cho môn {slice.Category}; hệ thống đã tự bù {got} câu còn lại từ các mức kế cận."
                            });
                        }
                    }
                }

                if (remaining > 0)
                {
                    if (plan.CrossCategoryFillPolicy == FillPolicy.Strict || sliceStates.Count == 1)
                    {
                        string reasonSuffix = effectiveImgPref == ImagePreference.OnlyImage
                            ? " (chỉ tính câu có hình ảnh)"
                            : effectiveImgPref == ImagePreference.ExcludeImage
                                ? " (chỉ tính câu không có hình ảnh)"
                                : slice.Keywords.Count > 0 && slice.KeywordMatchMode == KeywordMatchMode.Strict
                                    ? $" (chỉ tính câu khớp từ khóa: {string.Join(", ", slice.Keywords)})"
                                    : string.Empty;

                        result.Failures.Add(new SliceShortfallDetail
                        {
                            Category = slice.Category,
                            Criterion = "category:total",
                            Requested = st.TargetCount,
                            Available = st.TotalAllocated,
                            Message = $"Kho \"{slice.Category}\"{reasonSuffix} chỉ có {st.TotalAllocated} câu hợp lệ (yêu cầu {st.TargetCount} câu, thiếu {remaining} câu)."
                        });
                    }
                    else
                    {
                        crossCategoryDeficit += remaining;
                    }
                }
            }

            // Bước 2.4: Bù chéo mềm (CrossCategoryFillPolicy == Flexible) sang các slice còn dư capacity
            if (crossCategoryDeficit > 0 && plan.CrossCategoryFillPolicy == FillPolicy.Flexible && sliceStates.Count > 1)
            {
                int stillNeedCross = crossCategoryDeficit;
                var donorStates = sliceStates
                    .Where(s => s.TotalRemainingCapacity > 0)
                    .OrderByDescending(s => s.TotalRemainingCapacity)
                    .ToList();

                foreach (var donor in donorStates)
                {
                    if (stillNeedCross <= 0) break;
                    var effectiveImgPref = donor.Slice.ImagePreference != ImagePreference.Any
                        ? donor.Slice.ImagePreference
                        : (plan.GlobalConstraints?.GlobalImagePreference ?? ImagePreference.Any);
                    bool preferImg = effectiveImgPref == ImagePreference.PreferImage || (donor.Slice.MinImageCount ?? 0) > 0;
                    var lvlOrder = GetFillLevelsOrder(donor.Slice.MaximizeLevel ?? plan.GlobalConstraints?.GlobalMaximizeLevel, donor.Slice.ExactDistribution);

                    int took = TakeFromState(donor, stillNeedCross, lvlOrder, requireImage: null, preferImage: preferImg);
                    stillNeedCross -= took;
                }

                if (stillNeedCross > 0)
                {
                    int totalPossible = sliceStates.Sum(s => s.TotalAllocated);
                    result.Failures.Add(new SliceShortfallDetail
                    {
                        Category = string.Join(", ", sliceStates.Select(s => s.Slice.Category)),
                        Criterion = "cross_category:total",
                        Requested = plan.TotalCount,
                        Available = totalPossible,
                        Message = $"Tổng kho hợp lệ của các chủ đề đã chọn chỉ có {totalPossible} câu (yêu cầu {plan.TotalCount} câu, thiếu {stillNeedCross} câu)."
                    });
                }
                else
                {
                    var origParts = sliceStates.Select(s => $"{originalSliceTargets[s.SliceIndex]} {s.Slice.Category}");
                    var actualParts = sliceStates.Select(s => $"{s.TotalAllocated} {s.Slice.Category}");
                    result.AutoFilledCount += crossCategoryDeficit;
                    result.SoftAdjustments.Add(new ShortfallReasonDto
                    {
                        Criterion = "cross_category",
                        Requested = plan.TotalCount,
                        Matched = plan.TotalCount - crossCategoryDeficit,
                        AutoFilled = crossCategoryDeficit,
                        Reason = $"Đã tự cân bằng phân bổ giữa các chủ đề từ ({string.Join(" / ", origParts)}) sang ({string.Join(" / ", actualParts)}) do một số môn không đủ số câu dự kiến."
                    });
                }
            }

            if (result.Failures.Count > 0)
            {
                result.IsFeasible = false;
                result.FailureMessage = string.Join(" ", result.Failures.Select(f => f.Message));
                return result;
            }

            // Kiểm tra tổng số câu đạt đúng TotalCount
            int grandTotal = sliceStates.Sum(s => s.TotalAllocated);
            if (grandTotal != plan.TotalCount)
            {
                result.IsFeasible = false;
                result.FailureMessage = $"Không đủ câu hỏi hợp lệ trong Ngân hàng câu hỏi (chỉ đáp ứng được {grandTotal}/{plan.TotalCount} câu, thiếu {Math.Max(0, plan.TotalCount - grandTotal)} câu).";
                return result;
            }

            // Thu kết quả phân bổ bucket
            int reusedCount = 0;
            foreach (var st in sliceStates)
            {
                result.EffectiveSliceTotals[st.Slice.Category] = st.TotalAllocated;
                foreach (var kv in st.Allocated.Where(x => x.Value > 0))
                {
                    if (kv.Key.Tier == 2) reusedCount += kv.Value;
                    result.Allocations.Add(new BucketAllocation
                    {
                        SliceIndex = st.SliceIndex,
                        Category = st.Slice.Category,
                        Level = kv.Key.Level,
                        HasImage = kv.Key.HasImage,
                        Tier = kv.Key.Tier,
                        Count = kv.Value
                    });
                }
            }

            result.ReusedFromPriorCount = reusedCount;
            result.IsFeasible = true;
            return result;
        }
    }

    public sealed class BankQuestionSelector
    {
        private const string TutorChatMetadataPrefix = "tutor_chat_v6";
        private readonly QuizDbContext _context;

        public BankQuestionSelector(QuizDbContext context)
        {
            _context = context;
        }

        /// <summary>
        /// Tải tập câu hỏi đã dùng theo đúng định nghĩa Tier 1 / Tier 2 (Spec mục 5.6):
        /// 1. Tối đa 30 đề thi gần nhất toàn hệ thống (Status == Published || Draft; LOẠI Archived).
        /// 2. Tối đa 25 draftId gần nhất của Admin hiện tại (mỗi draftId chỉ lấy Max(revision), loại trừ excludeDraftId đang mở và các draftId liên kết đề Archived).
        /// </summary>
        public async Task<PriorUsageContext> LoadPriorUsageAsync(
            string currentAdmin,
            string? excludeDraftId = null,
            CancellationToken cancellationToken = default)
        {
            var ctx = new PriorUsageContext();

            // Nguồn 1: Tối đa 30 đề thi gần nhất toàn hệ thống (Published hoặc Draft, bỏ Archived)
            var recentExamIds = await _context.Exams
                .AsNoTracking()
                .Where(e => e.Status == "Published" || e.Status == "Draft")
                .OrderByDescending(e => e.CreatedAt)
                .ThenByDescending(e => e.ExamId)
                .Take(30)
                .Select(e => e.ExamId)
                .ToListAsync(cancellationToken);

            if (recentExamIds.Count > 0)
            {
                var usedQuestions = await (from eq in _context.ExamQuestions.AsNoTracking()
                                           join qb in _context.QuestionBank.AsNoTracking() on eq.QuestionId equals qb.QuestionId
                                           where recentExamIds.Contains(eq.ExamId)
                                           select qb)
                    .ToListAsync(cancellationToken);

                foreach (var q in usedQuestions)
                {
                    var fp = QuestionBankCandidateLoader.NormalizeQuestionFingerprint(q.Content);
                    var optSig = QuestionBankCandidateLoader.BuildQuestionOptionSignature(new[] { q.OptionA, q.OptionB, q.OptionC, q.OptionD });
                    ctx.Add(q.QuestionId, fp, optSig);
                }
            }

            // Nguồn 2: Tối đa 25 draftId gần nhất của chính Admin hiện tại
            if (!string.IsNullOrWhiteSpace(currentAdmin))
            {
                var rawDraftMsgs = await _context.ChatMessages
                    .AsNoTracking()
                    .Where(m => m.Username == currentAdmin &&
                                !string.IsNullOrEmpty(m.Metadata) &&
                                !m.Metadata.StartsWith(TutorChatMetadataPrefix))
                    .OrderByDescending(m => m.SentAt)
                    .ThenByDescending(m => m.MessageId)
                    .Take(250)
                    .ToListAsync(cancellationToken);

                var parsedDrafts = new List<DraftSnapshot>();
                foreach (var msg in rawDraftMsgs)
                {
                    var snap = DraftLockAndLinkService.TryParseDraftMessage(msg);
                    if (snap != null) parsedDrafts.Add(snap);
                }

                // Lấy trạng thái các exam liên kết để loại bỏ draftId liên kết đề Archived
                var linkedIds = parsedDrafts
                    .Where(s => s.Metadata.LinkedExamId.HasValue)
                    .Select(s => s.Metadata.LinkedExamId!.Value)
                    .Distinct()
                    .ToList();

                var archivedExamIds = linkedIds.Count > 0
                    ? (await _context.Exams
                        .AsNoTracking()
                        .Where(e => linkedIds.Contains(e.ExamId) && e.Status == "Archived")
                        .Select(e => e.ExamId)
                        .ToListAsync(cancellationToken))
                        .ToHashSet()
                    : new HashSet<int>();

                var latestByDraftId = parsedDrafts
                    .GroupBy(s => s.Metadata.DraftId, StringComparer.OrdinalIgnoreCase)
                    .Select(g => g
                        .OrderByDescending(s => s.Metadata.Revision)
                        .ThenByDescending(s => s.MessageId)
                        .First())
                    .Where(s =>
                        (string.IsNullOrWhiteSpace(excludeDraftId) ||
                         !string.Equals(s.Metadata.DraftId, excludeDraftId.Trim(), StringComparison.OrdinalIgnoreCase)) &&
                        (!s.Metadata.LinkedExamId.HasValue || !archivedExamIds.Contains(s.Metadata.LinkedExamId.Value)))
                    .OrderByDescending(s => s.SentAt)
                    .ThenByDescending(s => s.MessageId)
                    .Take(25)
                    .ToList();

                foreach (var snap in latestByDraftId)
                {
                    foreach (var q in snap.Metadata.Questions)
                    {
                        var fp = QuestionBankCandidateLoader.NormalizeQuestionFingerprint(q.Text);
                        var optSig = QuestionBankCandidateLoader.BuildQuestionOptionSignature(q.Options);
                        ctx.Add(q.Id, fp, optSig);
                    }
                }
            }

            return ctx;
        }

        public async Task<SelectionOutcome> SelectQuestionsAsync(
            ExamCreationPlan plan,
            string currentAdmin,
            string? excludeDraftId = null,
            HashSet<int>? excludeIds = null,
            IReadOnlyList<(string Fingerprint, string OptionSig)>? excludeSignatures = null,
            IReadOnlyList<BankQuestionCandidate>? preloadedCandidates = null,
            PriorUsageContext? preloadedPriorUsage = null,
            CancellationToken cancellationToken = default)
        {
            int seed = plan.SelectionSeed ?? Random.Shared.Next(1, int.MaxValue);
            var candidates = preloadedCandidates?.ToList()
                ?? await QuestionBankCandidateLoader.LoadValidCandidatesAsync(_context, cancellationToken: cancellationToken);
            var priorUsage = preloadedPriorUsage
                ?? await LoadPriorUsageAsync(currentAdmin, excludeDraftId, cancellationToken);

            var allocation = SlotAllocationSolver.SolveAllocation(
                plan,
                candidates,
                priorUsage,
                excludeIds,
                excludeSignatures);

            var fullInventory = BankInventoryService.BuildInventoryFromCandidates(candidates);
            var relevantCategories = plan.CategorySlices.Select(s => s.Category).ToList();
            var relevantInventory = relevantCategories.Count > 0 && !plan.MissingCategory && !plan.IsAllCategoriesComposite
                ? BankInventoryService.BuildInventoryFromCandidates(candidates, relevantCategories)
                : fullInventory;

            if (!allocation.IsFeasible)
            {
                return new SelectionOutcome
                {
                    Success = false,
                    FailureMessage = allocation.FailureMessage ?? "Không đủ câu hỏi hợp lệ trong Ngân hàng câu hỏi.",
                    Failures = allocation.Failures,
                    RelevantInventory = relevantInventory,
                    SuggestedActions = SuggestedActionBuilder.BuildForCreationShortfall(plan, allocation, fullInventory)
                };
            }

            // Bước 5 & 6: Rút QuestionId cụ thể theo bucket đã giải với Random(seed) + xếp hạng từ khóa bên trong bucket
            var rng = new Random(seed);
            var selected = new List<BankQuestionCandidate>();
            var pickedIds = new HashSet<int>(excludeIds ?? Enumerable.Empty<int>());
            var hardExcludeSigs = excludeSignatures ?? Array.Empty<(string Fingerprint, string OptionSig)>();
            var hardExcludeExactFps = new HashSet<string>(hardExcludeSigs.Where(s => !string.IsNullOrEmpty(s.Fingerprint)).Select(s => s.Fingerprint), StringComparer.Ordinal);
            var pickedSigs = new List<(string Fingerprint, string OptionSig, string ImageIdentity)>();
            var pickedExactFps = new HashSet<(string Fingerprint, string ImageIdentity)>();

            int keywordMatchedTotal = 0;
            var keywordShortfalls = new List<ShortfallReasonDto>();

            foreach (var sliceGroup in allocation.Allocations.GroupBy(a => a.SliceIndex).OrderBy(g => g.Key))
            {
                var slice = plan.CategorySlices[sliceGroup.Key];
                var effectiveImgPref = slice.ImagePreference != ImagePreference.Any
                    ? slice.ImagePreference
                    : (plan.GlobalConstraints?.GlobalImagePreference ?? ImagePreference.Any);

                var sliceBasePool = candidates
                    .Where(c => QuestionBankCandidateLoader.IsCategoryMatch(c.CanonicalCategory, slice.Category))
                    .Where(c => effectiveImgPref != ImagePreference.OnlyImage || c.HasImage)
                    .Where(c => effectiveImgPref != ImagePreference.ExcludeImage || !c.HasImage)
                    .Where(c =>
                    {
                        if (slice.Keywords.Count == 0 || slice.KeywordMatchMode != KeywordMatchMode.Strict)
                            return true;
                        var eval = KeywordMatcher.Evaluate(c, slice.Keywords);
                        return KeywordMatcher.PassesStrictFilter(eval, slice.KeywordOperator);
                    })
                    .OrderBy(c => c.QuestionId)
                    .ToList();

                int sliceKeywordMatched = 0;
                int slicePickedCount = 0;

                // Nếu slice có KeywordSubSlices (VD "5 câu LINQ và 5 câu Async"), ưu tiên bốc theo từng sub-slice
                var remainingSubQuotas = slice.KeywordSubSlices
                    .Where(ss => ss.TargetCount > 0 && !string.IsNullOrWhiteSpace(ss.Keyword))
                    .ToDictionary(ss => ss.Keyword, ss => ss.TargetCount, StringComparer.OrdinalIgnoreCase);

                foreach (var bucket in sliceGroup
                    .OrderBy(b => b.Tier)
                    .ThenByDescending(b => b.HasImage)
                    .ThenBy(b => Array.IndexOf(QuestionBankCandidateLoader.CanonicalLevelsOrder, b.Level)))
                {
                    var bucketCandidates = sliceBasePool
                        .Where(c =>
                            c.CanonicalLevel == bucket.Level &&
                            c.HasImage == bucket.HasImage &&
                            (priorUsage.IsPriorUsed(c) ? 2 : 1) == bucket.Tier &&
                            !pickedIds.Contains(c.QuestionId))
                        .OrderBy(c => c.QuestionId)
                        .ToList();

                    // Gán key random cố định theo seed trước khi xếp hạng theo từ khóa
                    var withRandomOrder = bucketCandidates
                        .Select(c =>
                        {
                            var kwEval = KeywordMatcher.Evaluate(c, slice.Keywords);
                            int kwTier = slice.Keywords.Count > 0
                                ? KeywordMatcher.GetKeywordTier(kwEval, slice.KeywordOperator)
                                : 0;

                            // Bonus nếu khớp sub-slice vẫn còn quota
                            int subBonus = 0;
                            foreach (var sq in remainingSubQuotas)
                            {
                                if (sq.Value > 0 && KeywordMatcher.Evaluate(c, new[] { sq.Key }).MatchesAny)
                                {
                                    subBonus = 1;
                                    break;
                                }
                            }

                            return (Candidate: c, KwEval: kwEval, KwTier: kwTier, SubBonus: subBonus, TieBreak: rng.Next());
                        })
                        .OrderByDescending(x => x.SubBonus)
                        .ThenByDescending(x => x.KwTier)
                        .ThenByDescending(x => x.KwEval.Score)
                        .ThenBy(x => x.TieBreak)
                        .ToList();

                    int takenInBucket = 0;
                    foreach (var entry in withRandomOrder)
                    {
                        if (takenInBucket >= bucket.Count) break;
                        if (pickedIds.Contains(entry.Candidate.QuestionId)) continue;
                        if (hardExcludeSigs.Count > 0 &&
                            QuestionBankCandidateLoader.IsDuplicateAgainstSignatures(
                                (entry.Candidate.Fingerprint, entry.Candidate.OptionSig),
                                hardExcludeSigs,
                                hardExcludeExactFps))
                        {
                            continue;
                        }
                        if (QuestionBankCandidateLoader.IsDuplicateAgainstSignatures(
                            (entry.Candidate.Fingerprint, entry.Candidate.OptionSig, entry.Candidate.ImageIdentity),
                            pickedSigs,
                            pickedExactFps))
                        {
                            continue;
                        }

                        selected.Add(entry.Candidate);
                        pickedIds.Add(entry.Candidate.QuestionId);
                        pickedSigs.Add((entry.Candidate.Fingerprint, entry.Candidate.OptionSig, entry.Candidate.ImageIdentity));
                        pickedExactFps.Add((entry.Candidate.Fingerprint, entry.Candidate.ImageIdentity));
                        takenInBucket++;
                        slicePickedCount++;

                        if (slice.Keywords.Count > 0 && entry.KwEval.MatchesAny)
                        {
                            sliceKeywordMatched++;
                            keywordMatchedTotal++;
                        }

                        // Giảm quota sub-slice nếu khớp
                        foreach (var key in remainingSubQuotas.Keys.ToList())
                        {
                            if (remainingSubQuotas[key] > 0 && KeywordMatcher.Evaluate(entry.Candidate, new[] { key }).MatchesAny)
                            {
                                remainingSubQuotas[key]--;
                                break;
                            }
                        }
                    }
                }

                if (slice.Keywords.Count > 0 && slice.KeywordMatchMode == KeywordMatchMode.Prefer && sliceKeywordMatched < slicePickedCount)
                {
                    int kwMissing = slicePickedCount - sliceKeywordMatched;
                    var kwLabel = string.Join(", ", slice.Keywords);
                    keywordShortfalls.Add(new ShortfallReasonDto
                    {
                        Criterion = $"keyword:{kwLabel}",
                        Requested = slicePickedCount,
                        Matched = sliceKeywordMatched,
                        AutoFilled = kwMissing,
                        Reason = $"Kho {slice.Category} có {sliceKeywordMatched}/{slicePickedCount} câu khớp từ khóa ({kwLabel}), đã tự bù {kwMissing} câu cùng chủ đề."
                    });
                }
            }

            if (selected.Count != plan.TotalCount)
            {
                return new SelectionOutcome
                {
                    Success = false,
                    FailureMessage = $"Không đủ câu hỏi không trùng lặp trong Ngân hàng câu hỏi (chỉ chọn được {selected.Count}/{plan.TotalCount} câu).",
                    RelevantInventory = relevantInventory,
                    SuggestedActions = SuggestedActionBuilder.BuildForCreationShortfall(plan, allocation, fullInventory)
                };
            }

            // Tạo FillSummaryDto chi tiết
            var byLevel = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var lvl in QuestionBankCandidateLoader.CanonicalLevelsOrder)
            {
                byLevel[lvl] = selected.Count(c => c.CanonicalLevel == lvl);
            }

            var byCategory = selected
                .GroupBy(c => c.CanonicalCategory, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.First().CanonicalCategory, g => g.Count(), StringComparer.Ordinal);

            int withImg = selected.Count(c => c.HasImage);
            int withoutImg = selected.Count - withImg;

            var allReasons = new List<ShortfallReasonDto>();
            allReasons.AddRange(allocation.SoftAdjustments);
            allReasons.AddRange(keywordShortfalls);

            // Kiểm tra PreferImage: nếu yêu cầu PreferImage mà có câu không ảnh -> thêm ghi chú minh bạch
            bool anyPreferImage = plan.CategorySlices.Any(s => s.ImagePreference == ImagePreference.PreferImage) ||
                                  plan.GlobalConstraints?.GlobalImagePreference == ImagePreference.PreferImage;
            if (anyPreferImage && withoutImg > 0)
            {
                allReasons.Add(new ShortfallReasonDto
                {
                    Criterion = "image:prefer",
                    Requested = plan.TotalCount,
                    Matched = withImg,
                    AutoFilled = withoutImg,
                    Reason = $"Đã ưu tiên lấy tối đa {withImg} câu có hình ảnh hiện có trong các mức đã chọn, {withoutImg} câu còn lại là câu dạng chữ."
                });
            }

            var notes = new List<string>();
            foreach (var r in allReasons)
            {
                if (!string.IsNullOrWhiteSpace(r.Reason)) notes.Add(r.Reason);
            }

            if (allocation.ReusedFromPriorCount > 0)
            {
                int freshCount = selected.Count - allocation.ReusedFromPriorCount;
                notes.Add($"Kho câu chưa dùng gần đây đã cạn nên đề có {freshCount} câu mới và {allocation.ReusedFromPriorCount} câu lấy lại từ kho (không trùng lặp trong cùng đề).");
            }

            var fillSummary = new FillSummaryDto
            {
                RequestedTotal = plan.TotalCount,
                ActualTotal = selected.Count,
                AutoFilledCount = allocation.AutoFilledCount,
                ReusedFromPriorCount = allocation.ReusedFromPriorCount,
                ByLevel = byLevel,
                ByCategory = byCategory,
                WithImageCount = withImg,
                WithoutImageCount = withoutImg,
                KeywordMatchedCount = keywordMatchedTotal,
                ShortfallReasons = allReasons,
                SelectionSeed = seed,
                Notes = notes
            };

            string? warning = notes.Count > 0 ? string.Join(" ", notes) : null;

            return new SelectionOutcome
            {
                Success = true,
                Selected = selected,
                FillSummary = fillSummary,
                Warning = warning
            };
        }
    }
}
