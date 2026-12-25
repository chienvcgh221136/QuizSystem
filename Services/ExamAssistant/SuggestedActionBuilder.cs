using System;
using System.Collections.Generic;
using System.Linq;

namespace QuizApi.Services.ExamAssistant
{
    public static class SuggestedActionBuilder
    {
        public static List<SuggestedActionDto> BuildForCreationShortfall(
            ExamCreationPlan plan,
            SlotAllocationResult allocation,
            BankInventoryDto fullInventory)
        {
            var actions = new List<SuggestedActionDto>();
            var primarySlice = plan.CategorySlices.FirstOrDefault();

            // 1. Trường hợp không nêu chủ đề -> gợi ý chọn chủ đề khả dụng
            if (plan.MissingCategory)
            {
                foreach (var cat in fullInventory.Categories.Where(c => c.Total >= 10).Take(3))
                {
                    actions.Add(new SuggestedActionDto
                    {
                        Label = $"Tạo đề {cat.Category} ({Math.Min(plan.TotalCount, cat.Total)} câu)",
                        ActionType = "send_prompt",
                        Prompt = $"Tạo đề {cat.Category} {Math.Clamp(plan.TotalCount, 10, Math.Min(100, cat.Total))} câu",
                        Variant = actions.Count == 0 ? "primary" : "secondary"
                    });
                }

                actions.Add(new SuggestedActionDto
                {
                    Label = "Xem tồn kho các chủ đề",
                    ActionType = "open_inventory",
                    Variant = "secondary"
                });
                return actions.Take(4).ToList();
            }

            // 2. Trường hợp "Đề tổng hợp" có số môn hợp lệ > TotalCount (VD 25 môn, yêu cầu 20 câu)
            if (plan.IsAllCategoriesComposite && fullInventory.Categories.Count > plan.TotalCount)
            {
                int catCount = fullInventory.Categories.Count;
                if (catCount <= 100 && fullInventory.TotalValidQuestions >= catCount)
                {
                    actions.Add(new SuggestedActionDto
                    {
                        Label = $"Tạo đề tổng hợp {catCount} câu (đủ mỗi môn 1 câu)",
                        ActionType = "send_prompt",
                        Prompt = $"Tạo đề tổng hợp {catCount} câu",
                        Variant = "primary"
                    });
                }

                var topTwo = fullInventory.Categories.OrderByDescending(c => c.Total).Take(2).ToList();
                if (topTwo.Count == 2 && topTwo.Sum(c => c.Total) >= Math.Max(10, plan.TotalCount))
                {
                    actions.Add(new SuggestedActionDto
                    {
                        Label = $"Kết hợp {topTwo[0].Category} & {topTwo[1].Category} ({plan.TotalCount} câu)",
                        ActionType = "send_prompt",
                        Prompt = $"Tạo đề {plan.TotalCount} câu kết hợp {topTwo[0].Category} và {topTwo[1].Category}",
                        Variant = actions.Count == 0 ? "primary" : "secondary"
                    });
                }

                actions.Add(new SuggestedActionDto
                {
                    Label = "Xem tồn kho các chủ đề",
                    ActionType = "open_inventory",
                    Variant = "secondary"
                });
                return actions.Take(4).ToList();
            }

            // 3. Trường hợp đa chủ đề thiếu ở một slice (CrossCategoryFillPolicy = Strict)
            if (plan.CategorySlices.Count > 1)
            {
                var catTotals = plan.CategorySlices
                    .Select(s =>
                    {
                        var inv = fullInventory.Categories.FirstOrDefault(c =>
                            QuestionBankCandidateLoader.IsCategoryMatch(c.Category, s.Category));
                        return (Slice: s, Available: inv?.Total ?? 0);
                    })
                    .ToList();

                int combinedAvailable = catTotals.Sum(x => x.Available);
                if (combinedAvailable >= plan.TotalCount && plan.TotalCount >= 10)
                {
                    // Tính phương án bù chéo hợp lệ
                    int remaining = plan.TotalCount;
                    var balanced = new List<(string Cat, int Count)>();
                    var sorted = catTotals.OrderBy(x => x.Available).ToList();
                    foreach (var item in sorted)
                    {
                        int take = Math.Min(item.Slice.TargetCount, item.Available);
                        balanced.Add((item.Slice.Category, take));
                        remaining -= take;
                    }
                    // Phân bổ phần thiếu sang các môn còn dư
                    for (int i = 0; i < balanced.Count && remaining > 0; i++)
                    {
                        var inv = catTotals.First(x => x.Slice.Category == balanced[i].Cat);
                        int extra = Math.Min(remaining, inv.Available - balanced[i].Count);
                        if (extra > 0)
                        {
                            balanced[i] = (balanced[i].Cat, balanced[i].Count + extra);
                            remaining -= extra;
                        }
                    }

                    if (remaining == 0)
                    {
                        var labelParts = balanced.Where(b => b.Count > 0).Select(b => $"{b.Count} {b.Cat}");
                        var promptParts = balanced.Where(b => b.Count > 0).Select(b => $"{b.Count} câu {b.Cat}");
                        actions.Add(new SuggestedActionDto
                        {
                            Label = $"Tạo {plan.TotalCount} câu: {string.Join(" + ", labelParts)}",
                            ActionType = "send_prompt",
                            Prompt = $"Tạo đề {plan.TotalCount} câu gồm {string.Join(" và ", promptParts)}",
                            Variant = "primary"
                        });
                    }
                }

                int minCatAvail = catTotals.Min(x => x.Available);
                int equalTotal = minCatAvail * catTotals.Count;
                if (equalTotal >= 10 && equalTotal <= 100 && equalTotal != plan.TotalCount)
                {
                    var equalParts = catTotals.Select(x => $"{minCatAvail} câu {x.Slice.Category}");
                    actions.Add(new SuggestedActionDto
                    {
                        Label = $"Tạo {equalTotal} câu đều ({string.Join(" + ", catTotals.Select(x => $"{minCatAvail} {x.Slice.Category}"))})",
                        ActionType = "send_prompt",
                        Prompt = $"Tạo đề {equalTotal} câu gồm {string.Join(" và ", equalParts)}",
                        Variant = actions.Count == 0 ? "primary" : "secondary"
                    });
                }

                actions.Add(new SuggestedActionDto
                {
                    Label = "Xem tồn kho các chủ đề",
                    ActionType = "open_inventory",
                    Variant = "secondary"
                });
                return actions.Take(4).ToList();
            }

            // 4. Đơn chủ đề
            if (primarySlice != null)
            {
                var catInv = fullInventory.Categories.FirstOrDefault(c =>
                    QuestionBankCandidateLoader.IsCategoryMatch(c.Category, primarySlice.Category));

                if (catInv == null || catInv.Total < 10)
                {
                    actions.Add(new SuggestedActionDto
                    {
                        Label = "Xem tồn kho các chủ đề",
                        ActionType = "open_inventory",
                        Variant = "primary"
                    });
                    return actions;
                }

                int feasibleTotal = Math.Min(plan.TotalCount, catInv.Total);

                // Thiếu vì OnlyImage
                if (primarySlice.ImagePreference == ImagePreference.OnlyImage && catInv.Total >= 10)
                {
                    int imgAvail = Math.Min(feasibleTotal, catInv.WithImages);
                    int textFill = feasibleTotal - imgAvail;
                    actions.Add(new SuggestedActionDto
                    {
                        Label = $"Tạo đề ưu tiên hình ảnh ({imgAvail} câu ảnh + {textFill} câu chữ)",
                        ActionType = "send_prompt",
                        Prompt = $"Tạo đề {catInv.Category} {feasibleTotal} câu ưu tiên câu có hình ảnh",
                        Variant = "primary"
                    });
                }
                // Thiếu vì ExcludeImage
                else if (primarySlice.ImagePreference == ImagePreference.ExcludeImage && catInv.Total >= feasibleTotal)
                {
                    actions.Add(new SuggestedActionDto
                    {
                        Label = $"Bỏ lọc ảnh & tạo {feasibleTotal} câu {catInv.Category}",
                        ActionType = "send_prompt",
                        Prompt = $"Tạo đề {catInv.Category} {feasibleTotal} câu",
                        Variant = "primary"
                    });
                }
                // Thiếu vì MinImageCount Strict
                else if (primarySlice.MinImageCount.HasValue &&
                         primarySlice.MinImageFillPolicy == FillPolicy.Strict &&
                         allocation.Failures.Any(f => f.Criterion.StartsWith("image", StringComparison.OrdinalIgnoreCase)))
                {
                    int imgAvail = catInv.WithImages;
                    actions.Add(new SuggestedActionDto
                    {
                        Label = $"Tạo đề lấy tối đa {imgAvail} câu ảnh + bù câu chữ",
                        ActionType = "send_prompt",
                        Prompt = $"Tạo đề {catInv.Category} {feasibleTotal} câu ưu tiên câu có hình ảnh",
                        Variant = "primary"
                    });
                }
                // Thiếu vì Keyword Strict
                else if (primarySlice.Keywords.Count > 0 && primarySlice.KeywordMatchMode == KeywordMatchMode.Strict)
                {
                    var kwText = string.Join(", ", primarySlice.Keywords);
                    actions.Add(new SuggestedActionDto
                    {
                        Label = $"Ưu tiên từ khóa ({kwText}) và tự bù",
                        ActionType = "send_prompt",
                        Prompt = $"Tạo đề {catInv.Category} {feasibleTotal} câu về {kwText}",
                        Variant = "primary"
                    });
                }
                // Thiếu độ khó cứng nhưng tổng kho đủ (VD: yêu cầu 20 câu Cao cấp nhưng kho có 9 Cao cấp + 15 Trung cấp)
                else if (primarySlice.ExactDistribution.Count > 0 && catInv.Total >= plan.TotalCount)
                {
                    var shortLevel = primarySlice.ExactDistribution
                        .FirstOrDefault(kv => catInv.ByLevel.GetValueOrDefault(kv.Key) < kv.Value);
                    if (!string.IsNullOrEmpty(shortLevel.Key))
                    {
                        int have = catInv.ByLevel.GetValueOrDefault(shortLevel.Key);
                        var adjacentOrder = GetAdjacentLevels(shortLevel.Key);
                        var labelParts = new List<string>();
                        if (have > 0) labelParts.Add($"{have} {shortLevel.Key}");
                        int rem = plan.TotalCount - have;
                        foreach (var adj in adjacentOrder)
                        {
                            if (rem <= 0) break;
                            int availAdj = catInv.ByLevel.GetValueOrDefault(adj);
                            int take = Math.Min(rem, availAdj);
                            if (take > 0)
                            {
                                labelParts.Add($"{take} {adj}");
                                rem -= take;
                            }
                        }

                        actions.Add(new SuggestedActionDto
                        {
                            Label = $"Tạo {plan.TotalCount} câu: {string.Join(" + ", labelParts)}",
                            ActionType = "send_prompt",
                            Prompt = $"Tạo đề {catInv.Category} gồm {plan.TotalCount} câu có nhiều câu {shortLevel.Key.ToLowerInvariant()} nhất có thể",
                            Variant = "primary"
                        });
                    }
                }
                // Tổng kho của chủ đề ít hơn yêu cầu nhưng >= 10
                else
                {
                    var totalFailure = allocation.Failures.FirstOrDefault(f =>
                        string.Equals(f.Criterion, "category:total", StringComparison.OrdinalIgnoreCase) &&
                        QuestionBankCandidateLoader.IsCategoryMatch(f.Category, catInv.Category));
                    int maxCreatable = totalFailure != null ? Math.Min(catInv.Total, totalFailure.Available) : catInv.Total;

                    if (maxCreatable < plan.TotalCount && maxCreatable >= 10)
                    {
                        actions.Add(new SuggestedActionDto
                        {
                            Label = $"Tạo đề {catInv.Category} tối đa {maxCreatable} câu",
                            ActionType = "send_prompt",
                            Prompt = $"Tạo đề {catInv.Category} {maxCreatable} câu",
                            Variant = "primary"
                        });
                    }
                }

                // Thêm nút xem tồn kho cho chủ đề đó
                actions.Add(new SuggestedActionDto
                {
                    Label = $"Xem tồn kho {catInv.Category}",
                    ActionType = "open_inventory",
                    Category = catInv.Category,
                    Variant = actions.Count == 0 ? "primary" : "secondary"
                });
            }
            else
            {
                actions.Add(new SuggestedActionDto
                {
                    Label = "Xem tồn kho các chủ đề",
                    ActionType = "open_inventory",
                    Variant = "secondary"
                });
            }

            return actions.Take(4).ToList();
        }

        public static List<SuggestedActionDto> BuildForInventoryInquiry(BankInventoryDto inventory, string? requestedCategory)
        {
            var actions = new List<SuggestedActionDto>();
            var target = !string.IsNullOrWhiteSpace(requestedCategory)
                ? inventory.Categories.FirstOrDefault(c => QuestionBankCandidateLoader.IsCategoryMatch(c.Category, requestedCategory))
                : inventory.Categories.OrderByDescending(c => c.Total).FirstOrDefault();

            if (target != null && target.Total >= 10)
            {
                int defaultCount = Math.Min(20, target.Total);
                actions.Add(new SuggestedActionDto
                {
                    Label = $"Tạo đề {target.Category} {defaultCount} câu",
                    ActionType = "send_prompt",
                    Prompt = $"Tạo đề {target.Category} {defaultCount} câu",
                    Variant = "primary"
                });

                if (target.WithImages > 0)
                {
                    actions.Add(new SuggestedActionDto
                    {
                        Label = $"Tạo {Math.Min(10, target.Total)} câu {target.Category} ưu tiên ảnh",
                        ActionType = "send_prompt",
                        Prompt = $"Tạo đề {target.Category} {Math.Min(10, target.Total)} câu ưu tiên câu có hình ảnh",
                        Variant = "secondary"
                    });
                }
            }

            actions.Add(new SuggestedActionDto
            {
                Label = target != null && !string.IsNullOrWhiteSpace(requestedCategory)
                    ? $"Mở bảng tồn kho {target.Category}"
                    : "Mở bảng tồn kho đầy đủ",
                ActionType = "open_inventory",
                Category = !string.IsNullOrWhiteSpace(requestedCategory) ? target?.Category : null,
                Variant = "secondary"
            });

            return actions.Take(4).ToList();
        }

        public static List<SuggestedActionDto> BuildForNoOpenDraft(bool hasRestorableDraft)
        {
            var actions = new List<SuggestedActionDto>();
            if (hasRestorableDraft)
            {
                actions.Add(new SuggestedActionDto
                {
                    Label = "Khôi phục bản thảo gần nhất",
                    ActionType = "restore_latest_draft",
                    Variant = "primary"
                });
            }
            actions.Add(new SuggestedActionDto
            {
                Label = "Xem tồn kho các chủ đề",
                ActionType = "open_inventory",
                Variant = "secondary"
            });
            return actions;
        }

        public static List<SuggestedActionDto> BuildForPublishedOrArchivedDraft()
        {
            return new List<SuggestedActionDto>
            {
                new()
                {
                    Label = "Soạn đề mới",
                    ActionType = "start_new_draft",
                    Variant = "primary"
                },
                new()
                {
                    Label = "Xem tồn kho các chủ đề",
                    ActionType = "open_inventory",
                    Variant = "secondary"
                }
            };
        }

        public static List<SuggestedActionDto> BuildForConflict()
        {
            return new List<SuggestedActionDto>
            {
                new()
                {
                    Label = "Đồng bộ bản thảo mới nhất",
                    ActionType = "sync_draft",
                    Variant = "primary"
                }
            };
        }

        public static string[] GetAdjacentLevels(string level)
        {
            return level switch
            {
                "Cao cấp" => new[] { "Trung cấp", "Sơ cấp" },
                "Sơ cấp" => new[] { "Trung cấp", "Cao cấp" },
                _ => new[] { "Cao cấp", "Sơ cấp" }
            };
        }
    }
}
