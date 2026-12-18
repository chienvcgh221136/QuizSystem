using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using QuizApi.Models;

namespace QuizApi.Services.ExamAssistant
{
    public sealed class ExamDraftModifier
    {
        private readonly QuizDbContext _context;
        private readonly BankQuestionSelector _selector;

        public ExamDraftModifier(QuizDbContext context, BankQuestionSelector selector)
        {
            _context = context;
            _selector = selector;
        }

        public async Task<DraftModifyResult> ModifyAsync(
            string currentAdmin,
            string rawUserMessage,
            ExamModificationPlan plan,
            string targetDraftId,
            int? expectedRevision,
            int? requestDbExamId,
            ClientDraftOverrides? overrides,
            CancellationToken cancellationToken = default)
        {
            // Kiểm tra sơ bộ nghiệp vụ Tầng 2 trên ModificationPlan
            var preValidation = ExamPlanValidator.ValidateModificationBusinessRules(plan);
            if (!preValidation.IsValid)
            {
                return new DraftModifyResult
                {
                    OperationSucceeded = false,
                    HasDraft = false,
                    DraftUnchanged = true,
                    Message = preValidation.ErrorMessage ?? "Yêu cầu chỉnh sửa bản thảo không hợp lệ."
                };
            }

            // Bước 1: Mở Transaction & Lấy khóa độc quyền NGAY TỪ ĐẦU theo targetDraftId
            await using var tx = await _context.Database.BeginTransactionAsync(cancellationToken);
            await using var lockHandle = await DraftLockAndLinkService.AcquireLockAsync(
                _context,
                tx,
                currentAdmin,
                targetDraftId,
                cancellationToken: cancellationToken);

            if (!lockHandle.Acquired)
            {
                await tx.RollbackAsync(CancellationToken.None);
                var currentLatest = await DraftLockAndLinkService.ResolveTargetDraftAsync(
                    _context, currentAdmin, targetDraftId, cancellationToken);
                return new DraftModifyResult
                {
                    IsConflict = true,
                    OperationSucceeded = false,
                    HasDraft = false,
                    DraftUnchanged = true,
                    Message = "Bản thảo đang được xử lý ở một thao tác khác. Vui lòng đồng bộ lại và thử lại sau giây lát.",
                    LatestDraftOnConflict = currentLatest?.Metadata,
                    SuggestedActions = SuggestedActionBuilder.BuildForConflict()
                };
            }

            try
            {
                // Bước 2: Đọc lại Snapshot mới nhất (AsNoTracking) SAU KHI ĐÃ GIỮ KHÓA
                var latestSnapshot = await DraftLockAndLinkService.ResolveTargetDraftAsync(
                    _context,
                    currentAdmin,
                    targetDraftId,
                    cancellationToken);

                if (latestSnapshot == null || !string.Equals(latestSnapshot.Username, currentAdmin, StringComparison.OrdinalIgnoreCase))
                {
                    await tx.RollbackAsync(CancellationToken.None);
                    return new DraftModifyResult
                    {
                        OperationSucceeded = false,
                        HasDraft = false,
                        DraftUnchanged = true,
                        Message = "Không tìm thấy bản thảo đề thi thuộc tài khoản của bạn để chỉnh sửa."
                    };
                }

                // Kiểm tra ExpectedRevision
                if (expectedRevision.HasValue && latestSnapshot.Metadata.Revision != expectedRevision.Value)
                {
                    await tx.RollbackAsync(CancellationToken.None);
                    return new DraftModifyResult
                    {
                        IsConflict = true,
                        OperationSucceeded = false,
                        HasDraft = false,
                        DraftUnchanged = true,
                        Message = $"Bản thảo đã thay đổi sang phiên bản {latestSnapshot.Metadata.Revision} (phiên bản bạn đang mở là {expectedRevision.Value}). Hãy bấm \"Đồng bộ bản thảo mới nhất\" để cập nhật rồi thử lại.",
                        LatestDraftOnConflict = latestSnapshot.Metadata,
                        SuggestedActions = SuggestedActionBuilder.BuildForConflict()
                    };
                }

                // Kiểm tra thẩm quyền LinkedExamId & Exams.Status TRONG transaction
                int? authoritativeExamId = latestSnapshot.Metadata.LinkedExamId;
                if (authoritativeExamId.HasValue && requestDbExamId.HasValue && requestDbExamId.Value != authoritativeExamId.Value)
                {
                    Console.WriteLine($"[DraftExamLinkMismatch] Admin={currentAdmin}, DraftId={targetDraftId}, SnapshotLinkedExamId={authoritativeExamId.Value}, RequestDbExamId={requestDbExamId.Value}");
                    await tx.RollbackAsync(CancellationToken.None);
                    return new DraftModifyResult
                    {
                        OperationSucceeded = false,
                        HasDraft = false,
                        DraftUnchanged = true,
                        Message = $"Liên kết đề thi không khớp (bản thảo gắn với đề #{authoritativeExamId.Value}, không phải #{requestDbExamId.Value}). Yêu cầu chỉnh sửa bị từ chối để bảo vệ dữ liệu."
                    };
                }

                if (!authoritativeExamId.HasValue && requestDbExamId.HasValue)
                {
                    if (!latestSnapshot.IsLegacyV1)
                    {
                        Console.WriteLine($"[DraftExamLinkMismatch] Admin={currentAdmin}, DraftId={targetDraftId}, UnverifiedRequestDbExamId={requestDbExamId.Value}");
                        await tx.RollbackAsync(CancellationToken.None);
                        return new DraftModifyResult
                        {
                            OperationSucceeded = false,
                            HasDraft = false,
                            DraftUnchanged = true,
                            Message = "Bản thảo này chưa có liên kết xác thực từ hệ thống với đề thi được chỉ định. Vui lòng đồng bộ hoặc lưu nháp lại."
                        };
                    }

                    // Tương thích v1 cũ: chỉ chấp nhận khi chứng minh được sở hữu + khớp toàn bộ QuestionId trong Exams
                    var v1Exam = await _context.Exams.AsNoTracking()
                        .FirstOrDefaultAsync(e => e.ExamId == requestDbExamId.Value, cancellationToken);
                    var v1ExamQIds = await _context.ExamQuestions.AsNoTracking()
                        .Where(eq => eq.ExamId == requestDbExamId.Value)
                        .Select(eq => eq.QuestionId)
                        .ToListAsync(cancellationToken);
                    var draftQIds = latestSnapshot.Metadata.Questions
                        .Where(q => q.Id.HasValue)
                        .Select(q => q.Id!.Value)
                        .ToHashSet();

                    bool verifiedV1 = v1Exam != null &&
                                      (string.Equals(v1Exam.CreatedBy, currentAdmin, StringComparison.OrdinalIgnoreCase) ||
                                       string.Equals(v1Exam.CreatedBy, "AI", StringComparison.OrdinalIgnoreCase)) &&
                                      draftQIds.Count > 0 &&
                                      draftQIds.SetEquals(v1ExamQIds);

                    if (!verifiedV1)
                    {
                        Console.WriteLine($"[DraftExamLinkMismatch] Legacy v1 verification failed for Admin={currentAdmin}, DraftId={targetDraftId}, RequestDbExamId={requestDbExamId.Value}");
                        await tx.RollbackAsync(CancellationToken.None);
                        return new DraftModifyResult
                        {
                            OperationSucceeded = false,
                            HasDraft = false,
                            DraftUnchanged = true,
                            Message = "Không thể xác minh liên kết giữa bản thảo cũ và đề thi được chỉ định."
                        };
                    }

                    authoritativeExamId = v1Exam!.ExamId;
                }

                if (authoritativeExamId.HasValue)
                {
                    var linkedExam = await _context.Exams
                        .AsNoTracking()
                        .FirstOrDefaultAsync(e => e.ExamId == authoritativeExamId.Value, cancellationToken);

                    if (linkedExam == null)
                    {
                        await tx.RollbackAsync(CancellationToken.None);
                        return new DraftModifyResult
                        {
                            OperationSucceeded = false,
                            HasDraft = false,
                            DraftUnchanged = true,
                            Message = $"Đề thi liên kết (#{authoritativeExamId.Value}) không còn tồn tại trong hệ thống.",
                            SuggestedActions = SuggestedActionBuilder.BuildForPublishedOrArchivedDraft()
                        };
                    }

                    bool isAuthorized = string.Equals(linkedExam.CreatedBy, currentAdmin, StringComparison.OrdinalIgnoreCase) ||
                                        (string.Equals(linkedExam.CreatedBy, "AI", StringComparison.OrdinalIgnoreCase) &&
                                         latestSnapshot.Metadata.LinkedExamId == linkedExam.ExamId);
                    if (!isAuthorized)
                    {
                        await tx.RollbackAsync(CancellationToken.None);
                        return new DraftModifyResult
                        {
                            OperationSucceeded = false,
                            HasDraft = false,
                            DraftUnchanged = true,
                            Message = "Bạn không có quyền chỉnh sửa bản thảo gắn với đề thi này."
                        };
                    }

                    if (string.Equals(linkedExam.Status, "Published", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(linkedExam.Status, "Archived", StringComparison.OrdinalIgnoreCase))
                    {
                        await tx.RollbackAsync(CancellationToken.None);
                        var statusLabel = linkedExam.Status == "Published" ? "đã xuất bản (Published)" : "đã lưu trữ (Archived)";
                        return new DraftModifyResult
                        {
                            OperationSucceeded = false,
                            HasDraft = false,
                            DraftUnchanged = true,
                            Message = $"Đề thi \"{linkedExam.Title}\" (#{linkedExam.ExamId}) {statusLabel}, không thể chỉnh sửa qua chat. Hãy bắt đầu soạn một đề thi mới.",
                            SuggestedActions = SuggestedActionBuilder.BuildForPublishedOrArchivedDraft()
                        };
                    }
                }

                // Áp dụng ClientDraftOverrides (Title, Description, Category, Level, TimeLimit — KHÔNG có Status)
                var meta = latestSnapshot.Metadata;
                string workingTitle = !string.IsNullOrWhiteSpace(overrides?.Title) ? overrides.Title.Trim() : meta.Title;
                string? workingDesc = !string.IsNullOrWhiteSpace(overrides?.Description) ? overrides.Description.Trim() : meta.Description;
                string workingCategoryLabel = !string.IsNullOrWhiteSpace(overrides?.Category) ? overrides.Category.Trim() : meta.Category;
                string workingFallbackLevel = !string.IsNullOrWhiteSpace(overrides?.Level) &&
                                              QuestionBankCandidateLoader.TryCanonicalizeLevel(overrides.Level, out var ovLvl)
                    ? ovLvl
                    : meta.Level;
                int previousTimeLimit = overrides?.TimeLimit is >= 15 and <= 120
                    ? overrides.TimeLimit.Value
                    : Math.Clamp(meta.TimeLimit, 15, 120);

                // Bước 3 & 4: Kiểm tra thời gian + phân giải mục tiêu trên latestSnapshot (thứ tự ổn định)
                int newTimeLimit = previousTimeLimit;
                bool timeChanged = false;
                if (plan.NewTimeLimitMinutes.HasValue || plan.DeltaTimeMinutes.HasValue)
                {
                    int candidateTime = plan.NewTimeLimitMinutes.HasValue
                        ? plan.NewTimeLimitMinutes.Value
                        : previousTimeLimit + plan.DeltaTimeMinutes!.Value;

                    if (candidateTime < ExamPlanValidator.MinExamTimeLimitMinutes ||
                        candidateTime > ExamPlanValidator.MaxExamTimeLimitMinutes)
                    {
                        await tx.RollbackAsync(CancellationToken.None);
                        return new DraftModifyResult
                        {
                            OperationSucceeded = false,
                            HasDraft = false,
                            DraftUnchanged = true,
                            Message = $"Theo quy định tạo đề của hệ thống, thời gian làm bài phải từ {ExamPlanValidator.MinExamTimeLimitMinutes} đến {ExamPlanValidator.MaxExamTimeLimitMinutes} phút (bản thảo hiện tại là {previousTimeLimit} phút, không thể chỉnh thành {candidateTime} phút)."
                        };
                    }

                    timeChanged = candidateTime != previousTimeLimit;
                    newTimeLimit = candidateTime;
                }

                if (plan.IsDeleteAll)
                {
                    await tx.RollbackAsync(CancellationToken.None);
                    return new DraftModifyResult
                    {
                        OperationSucceeded = false,
                        HasDraft = false,
                        DraftUnchanged = true,
                        Message = $"Theo quy định tạo đề, mỗi đề thi phải có tối thiểu {ExamPlanValidator.MinExamQuestionCount} câu hỏi nên không thể xóa toàn bộ câu hỏi. Nếu muốn làm mới bản thảo, bạn có thể bấm nút \"Làm mới\" hoặc yêu cầu tạo đề mới."
                    };
                }

                var originalQuestions = meta.Questions.ToList();
                int originalCount = originalQuestions.Count;

                // Nạp danh sách câu hợp lệ từ QuestionBank một lần duy nhất
                var allCandidates = await QuestionBankCandidateLoader.LoadValidCandidatesAsync(_context, cancellationToken: cancellationToken);
                var candidateById = allCandidates.ToDictionary(c => c.QuestionId);
                var fullInventory = BankInventoryService.BuildInventoryFromCandidates(allCandidates);

                // Đảm bảo mỗi câu trong bản thảo biết Category thật của nó
                foreach (var q in originalQuestions)
                {
                    if (string.IsNullOrWhiteSpace(q.Category) && q.Id.HasValue && candidateById.TryGetValue(q.Id.Value, out var cand))
                    {
                        q.Category = cand.CanonicalCategory;
                    }
                    else if (string.IsNullOrWhiteSpace(q.Category) && meta.Categories.Count == 1)
                    {
                        q.Category = meta.Categories[0];
                    }
                }

                // Phân giải tập vị trí (0-based index trên originalQuestions) cần XÓA
                var deletePositions = new HashSet<int>();
                bool hasDeleteOp = plan.DeleteIndexes.Count > 0 ||
                                   plan.DeleteCount.HasValue ||
                                   plan.TargetTotalAfterDelete.HasValue ||
                                   !string.IsNullOrWhiteSpace(plan.DeleteByLevel) ||
                                   plan.DeleteKeywords.Count > 0;

                if (hasDeleteOp)
                {
                    if (plan.DeleteIndexes.Count > 0)
                    {
                        var outOfRange = plan.DeleteIndexes.Where(i => i < 1 || i > originalCount).ToList();
                        if (outOfRange.Count > 0)
                        {
                            await tx.RollbackAsync(CancellationToken.None);
                            return new DraftModifyResult
                            {
                                OperationSucceeded = false,
                                HasDraft = false,
                                DraftUnchanged = true,
                                Message = $"Không tìm thấy số thứ tự câu hỏi hợp lệ để xóa (bản thảo hiện có từ câu 1 đến câu {originalCount})."
                            };
                        }
                        foreach (var idx in plan.DeleteIndexes) deletePositions.Add(idx - 1);
                    }
                    else
                    {
                        int toDelete;
                        if (plan.TargetTotalAfterDelete.HasValue)
                        {
                            if (plan.TargetTotalAfterDelete.Value < ExamPlanValidator.MinExamQuestionCount)
                            {
                                await tx.RollbackAsync(CancellationToken.None);
                                return new DraftModifyResult
                                {
                                    OperationSucceeded = false,
                                    HasDraft = false,
                                    DraftUnchanged = true,
                                    Message = $"Theo quy định tạo đề, mỗi đề thi phải có tối thiểu {ExamPlanValidator.MinExamQuestionCount} câu hỏi (bạn đang yêu cầu còn {plan.TargetTotalAfterDelete.Value} câu)."
                                };
                            }
                            toDelete = originalCount - plan.TargetTotalAfterDelete.Value;
                            if (toDelete <= 0)
                            {
                                await tx.RollbackAsync(CancellationToken.None);
                                return new DraftModifyResult
                                {
                                    OperationSucceeded = false,
                                    HasDraft = false,
                                    DraftUnchanged = true,
                                    Message = $"Bản thảo hiện đang có {originalCount} câu, không cần xóa thêm để còn {plan.TargetTotalAfterDelete.Value} câu."
                                };
                            }
                        }
                        else
                        {
                            toDelete = plan.DeleteCount ?? 1;
                        }

                        var candidatePositions = Enumerable.Range(0, originalCount).Where(pos =>
                        {
                            var q = originalQuestions[pos];
                            if (!string.IsNullOrWhiteSpace(plan.DeleteByLevel) &&
                                !string.Equals(q.Level, plan.DeleteByLevel, StringComparison.Ordinal))
                                return false;
                            if (plan.DeleteKeywords.Count > 0)
                            {
                                var normText = QuestionBankCandidateLoader.NormalizeForMatch(q.Text);
                                bool matched = plan.DeleteKeywords.Any(kw => KeywordMatcher.TextMatchesKeyword(q.Text, normText, kw));
                                if (!matched) return false;
                            }
                            return true;
                        });

                        // Nếu DeleteFromStart -> từ đầu (0..N-1); ngược lại xóa từ cuối (N-1..0) (tương thích hoàn toàn với test "Xóa 1 câu" / "Xóa 1 câu Sơ cấp")
                        var orderedPos = plan.DeleteFromStart
                            ? candidatePositions.OrderBy(p => p).ToList()
                            : candidatePositions.OrderByDescending(p => p).ToList();

                        if (orderedPos.Count < toDelete)
                        {
                            await tx.RollbackAsync(CancellationToken.None);
                            return new DraftModifyResult
                            {
                                OperationSucceeded = false,
                                HasDraft = false,
                                DraftUnchanged = true,
                                Message = $"Bản thảo hiện chỉ có {orderedPos.Count} câu khớp tiêu chí để xóa (yêu cầu xóa {toDelete} câu)."
                            };
                        }

                        foreach (var pos in orderedPos.Take(toDelete))
                        {
                            deletePositions.Add(pos);
                        }
                    }
                }

                // Phân giải tập vị trí (0-based trên originalQuestions) cần THAY THẾ
                var replaceAssignments = new List<(int OriginalPos, ReplaceTargetPlan Target)>();
                var replacePosSet = new HashSet<int>();

                foreach (var rt in plan.ReplaceTargets)
                {
                    List<int> matchedPositions;
                    if (rt.QuestionIndexes.Count > 0)
                    {
                        var outOfRange = rt.QuestionIndexes.Where(i => i < 1 || i > originalCount).ToList();
                        if (outOfRange.Count > 0)
                        {
                            await tx.RollbackAsync(CancellationToken.None);
                            return new DraftModifyResult
                            {
                                OperationSucceeded = false,
                                HasDraft = false,
                                DraftUnchanged = true,
                                Message = $"Không tìm thấy câu số {string.Join(", ", outOfRange)} trong bản thảo (bản thảo hiện có {originalCount} câu)."
                            };
                        }
                        matchedPositions = rt.QuestionIndexes.Distinct().Select(i => i - 1).ToList();
                    }
                    else if (rt.ReplaceAll)
                    {
                        matchedPositions = Enumerable.Range(0, originalCount)
                            .Where(p => !deletePositions.Contains(p) && !replacePosSet.Contains(p))
                            .ToList();
                    }
                    else
                    {
                        // Lọc theo tiêu chí trên bản thảo hiện tại (ổn định theo thứ tự 1..N, hoặc N..1 nếu SelectFromEnd)
                        var filtered = Enumerable.Range(0, originalCount).Where(pos =>
                        {
                            if (deletePositions.Contains(pos) || replacePosSet.Contains(pos)) return false;
                            var q = originalQuestions[pos];
                            if (!string.IsNullOrWhiteSpace(rt.FromLevel) &&
                                !string.Equals(q.Level, rt.FromLevel, StringComparison.Ordinal))
                                return false;
                            if (rt.FromHasImage.HasValue)
                            {
                                bool qHasImg = !string.IsNullOrWhiteSpace(q.ImageUrl);
                                if (qHasImg != rt.FromHasImage.Value) return false;
                            }
                            if (!string.IsNullOrWhiteSpace(rt.FromCategory) &&
                                !QuestionBankCandidateLoader.IsCategoryMatch(q.Category, rt.FromCategory))
                                return false;
                            if (rt.FromKeywords.Count > 0)
                            {
                                var normText = QuestionBankCandidateLoader.NormalizeForMatch(q.Text);
                                if (!rt.FromKeywords.Any(kw => KeywordMatcher.TextMatchesKeyword(q.Text, normText, kw)))
                                    return false;
                            }
                            return true;
                        });

                        var ordered = rt.SelectFromEnd
                            ? filtered.OrderByDescending(p => p).ToList()
                            : filtered.OrderBy(p => p).ToList();

                        int wanted = rt.Count ?? ordered.Count;
                        if (wanted <= 0 || ordered.Count < wanted)
                        {
                            await tx.RollbackAsync(CancellationToken.None);
                            return new DraftModifyResult
                            {
                                OperationSucceeded = false,
                                HasDraft = false,
                                DraftUnchanged = true,
                                Message = $"Bản thảo hiện chỉ có {ordered.Count} câu thỏa điều kiện để thay thế (yêu cầu thay {wanted} câu)."
                            };
                        }
                        matchedPositions = ordered.Take(wanted).ToList();
                    }

                    // Kiểm tra xung đột Delete vs Replace trên cùng vị trí
                    var conflictPos = matchedPositions.Where(p => deletePositions.Contains(p)).Select(p => p + 1).ToList();
                    if (conflictPos.Count > 0)
                    {
                        await tx.RollbackAsync(CancellationToken.None);
                        return new DraftModifyResult
                        {
                            OperationSucceeded = false,
                            HasDraft = false,
                            DraftUnchanged = true,
                            Message = $"Xung đột thao tác: câu {string.Join(", ", conflictPos)} vừa được yêu cầu xóa vừa được yêu cầu thay thế trong cùng lượt."
                        };
                    }

                    foreach (var pos in matchedPositions)
                    {
                        if (replacePosSet.Add(pos))
                        {
                            replaceAssignments.Add((pos, rt));
                        }
                    }
                }

                // Tải lịch sử sử dụng (loại trừ chính targetDraftId đang chỉnh sửa!)
                var priorUsage = await _selector.LoadPriorUsageAsync(
                    currentAdmin,
                    excludeDraftId: meta.DraftId,
                    cancellationToken: cancellationToken);

                int seed = plan.SelectionSeed ?? Random.Shared.Next(1, int.MaxValue);
                var actionSummaries = new List<string>();
                var allNotes = new List<string>();
                var allShortfalls = new List<ShortfallReasonDto>();
                int totalAutoFilled = 0;
                int totalReused = 0;

                // Bước 5: Thực hiện Xóa & Thay thế
                // Tập loại trừ cho Replace gồm: (a) toàn bộ câu còn lại của snapshot, (b) toàn bộ TargetIds đang bị thay thế, (c) câu mới vừa bốc
                var excludeIdsForReplace = new HashSet<int>();
                var excludeSigsForReplace = new List<(string Fingerprint, string OptionSig)>();
                foreach (var q in originalQuestions)
                {
                    if (q.Id.HasValue && q.Id.Value > 0) excludeIdsForReplace.Add(q.Id.Value);
                    excludeSigsForReplace.Add((
                        QuestionBankCandidateLoader.NormalizeQuestionFingerprint(q.Text),
                        QuestionBankCandidateLoader.BuildQuestionOptionSignature(q.Options)));
                }

                var workingQuestions = new List<DraftQuestionItem>(originalQuestions);
                var replacedDisplayNumbers = new List<int>();

                foreach (var (origPos, rt) in replaceAssignments.OrderBy(a => a.OriginalPos))
                {
                    var oldQ = originalQuestions[origPos];
                    // Mặc định giữ nguyên Category gốc của từng câu bị thay nếu ToCategory == null
                    string targetCat = !string.IsNullOrWhiteSpace(rt.ToCategory)
                        ? rt.ToCategory!
                        : (!string.IsNullOrWhiteSpace(oldQ.Category)
                            ? oldQ.Category!
                            : (meta.Categories.FirstOrDefault() ?? meta.Category));

                    var replaceSlice = new CategorySlicePlan
                    {
                        Category = targetCat,
                        TargetCount = 1,
                        FillPolicy = rt.FillPolicy,
                        ImagePreference = rt.ToImagePreference,
                        Keywords = new List<string>(rt.ToKeywords),
                        KeywordMatchMode = rt.ToKeywordMatchMode,
                        KeywordOperator = rt.ToKeywordOperator
                    };
                    if (!string.IsNullOrWhiteSpace(rt.ToLevel))
                    {
                        replaceSlice.ExactDistribution[rt.ToLevel] = 1;
                    }

                    var miniPlan = new ExamCreationPlan
                    {
                        TotalCount = 1,
                        SelectionSeed = seed + origPos + 1,
                        CategorySlices = new List<CategorySlicePlan> { replaceSlice },
                        CrossCategoryFillPolicy = FillPolicy.Strict
                    };

                    var selOutcome = await _selector.SelectQuestionsAsync(
                        miniPlan,
                        currentAdmin,
                        excludeDraftId: meta.DraftId,
                        excludeIds: excludeIdsForReplace,
                        excludeSignatures: excludeSigsForReplace,
                        preloadedCandidates: allCandidates,
                        preloadedPriorUsage: priorUsage,
                        cancellationToken: cancellationToken);

                    if (!selOutcome.Success || selOutcome.Selected.Count != 1)
                    {
                        await tx.RollbackAsync(CancellationToken.None);
                        var relInv = BankInventoryService.BuildInventoryFromCandidates(allCandidates, new[] { targetCat });
                        var actions = new List<SuggestedActionDto>();
                        if (meta.Categories.Count > 1 && string.IsNullOrWhiteSpace(rt.ToCategory))
                        {
                            var otherCat = meta.Categories.FirstOrDefault(c => !QuestionBankCandidateLoader.IsCategoryMatch(c, targetCat));
                            if (otherCat != null)
                            {
                                actions.Add(new SuggestedActionDto
                                {
                                    Label = $"Thay câu {origPos + 1} bằng môn {otherCat}",
                                    ActionType = "send_prompt",
                                    Prompt = $"Đổi câu {origPos + 1} sang câu {otherCat}",
                                    Variant = "primary"
                                });
                            }
                        }
                        actions.Add(new SuggestedActionDto
                        {
                            Label = $"Xem tồn kho {targetCat}",
                            ActionType = "open_inventory",
                            Category = targetCat,
                            Variant = "secondary"
                        });

                        return new DraftModifyResult
                        {
                            OperationSucceeded = false,
                            HasDraft = false,
                            DraftUnchanged = true,
                            Message = $"Không tìm được câu thay thế hợp lệ trong Ngân hàng câu hỏi cho câu số {origPos + 1} ({targetCat}): {selOutcome.FailureMessage}",
                            Inventory = relInv,
                            SuggestedActions = actions
                        };
                    }

                    var replacement = selOutcome.Selected[0];
                    workingQuestions[origPos] = QuestionBankCandidateLoader.ToDraftQuestionItem(replacement);
                    excludeIdsForReplace.Add(replacement.QuestionId);
                    excludeSigsForReplace.Add((replacement.Fingerprint, replacement.OptionSig));
                    replacedDisplayNumbers.Add(origPos + 1);
                    totalAutoFilled += selOutcome.FillSummary.AutoFilledCount;
                    totalReused += selOutcome.FillSummary.ReusedFromPriorCount;
                    allShortfalls.AddRange(selOutcome.FillSummary.ShortfallReasons);
                }

                // Loại bỏ các vị trí đã đánh dấu Xóa (duyệt giảm dần để không lệch index)
                if (deletePositions.Count > 0)
                {
                    foreach (var pos in deletePositions.OrderByDescending(p => p))
                    {
                        workingQuestions.RemoveAt(pos);
                    }
                    var deletedNums = deletePositions.OrderBy(p => p).Select(p => p + 1).ToList();
                    actionSummaries.Add($"đã xóa {deletedNums.Count} câu (câu {string.Join(", ", deletedNums)})");
                }

                if (replacedDisplayNumbers.Count > 0)
                {
                    actionSummaries.Add($"đã thay {replacedDisplayNumbers.Count} câu (vị trí {string.Join(", ", replacedDisplayNumbers)})");
                }

                // Bước 6: Thực hiện Thêm câu (AddSlices)
                if (plan.AddSlices.Count > 0)
                {
                    var currentExcludeIds = new HashSet<int>(
                        workingQuestions.Where(q => q.Id.HasValue && q.Id.Value > 0).Select(q => q.Id!.Value));
                    var currentExcludeSigs = workingQuestions
                        .Select(q => (
                            QuestionBankCandidateLoader.NormalizeQuestionFingerprint(q.Text),
                            QuestionBankCandidateLoader.BuildQuestionOptionSignature(q.Options)))
                        .ToList();

                    int addedTotal = 0;
                    foreach (var addSlice in plan.AddSlices)
                    {
                        int addCount = addSlice.AddCount;
                        if (addCount <= 0 && addSlice.TargetTotal.HasValue)
                        {
                            addCount = addSlice.TargetTotal.Value - workingQuestions.Count;
                            if (addCount <= 0)
                            {
                                await tx.RollbackAsync(CancellationToken.None);
                                return new DraftModifyResult
                                {
                                    OperationSucceeded = false,
                                    HasDraft = false,
                                    DraftUnchanged = true,
                                    Message = $"Bản thảo hiện đã có {workingQuestions.Count} câu, không thể tăng lên {addSlice.TargetTotal.Value} câu."
                                };
                            }
                        }

                        if (addCount <= 0) continue;

                        if (workingQuestions.Count + addCount > ExamPlanValidator.MaxExamQuestionCount)
                        {
                            await tx.RollbackAsync(CancellationToken.None);
                            return new DraftModifyResult
                            {
                                OperationSucceeded = false,
                                HasDraft = false,
                                DraftUnchanged = true,
                                Message = $"Mỗi đề thi chỉ được có tối đa {ExamPlanValidator.MaxExamQuestionCount} câu (hiện có {workingQuestions.Count} câu, không thể thêm {addCount} câu)."
                            };
                        }

                        var addPlan = new ExamCreationPlan
                        {
                            TotalCount = addCount,
                            SelectionSeed = seed + 100 + addedTotal
                        };

                        if (!string.IsNullOrWhiteSpace(addSlice.Category))
                        {
                            addPlan.CrossCategoryFillPolicy = FillPolicy.Strict;
                            addPlan.CategorySlices.Add(new CategorySlicePlan
                            {
                                Category = addSlice.Category!,
                                TargetCount = addCount,
                                ExactDistribution = new Dictionary<string, int>(addSlice.Distribution, StringComparer.Ordinal),
                                MaximizeLevel = addSlice.MaximizeLevel,
                                FillPolicy = addSlice.FillPolicy,
                                Keywords = new List<string>(addSlice.Keywords),
                                KeywordMatchMode = addSlice.KeywordMatchMode,
                                KeywordOperator = addSlice.KeywordOperator,
                                ImagePreference = addSlice.ImagePreference
                            });
                        }
                        else
                        {
                            // Nếu không nêu môn trên đề đa chủ đề -> chia đều theo draft.categories với CrossCategoryFillPolicy = Flexible
                            var draftCats = meta.Categories.Count > 0
                                ? meta.Categories
                                : new List<string> { meta.Category };
                            int nCats = draftCats.Count;
                            int baseQ = addCount / nCats;
                            int remQ = addCount % nCats;
                            addPlan.CrossCategoryFillPolicy = nCats > 1 ? FillPolicy.Flexible : FillPolicy.Strict;

                            for (int i = 0; i < nCats; i++)
                            {
                                int sliceCnt = baseQ + (i < remQ ? 1 : 0);
                                if (sliceCnt == 0 && nCats > 1) sliceCnt = 0; // chỉ thêm các slice > 0; nếu addCount < nCats vẫn giữ các môn đầu + mở pool?
                                if (sliceCnt > 0)
                                {
                                    addPlan.CategorySlices.Add(new CategorySlicePlan
                                    {
                                        Category = draftCats[i],
                                        TargetCount = sliceCnt,
                                        ExactDistribution = nCats == 1
                                            ? new Dictionary<string, int>(addSlice.Distribution, StringComparer.Ordinal)
                                            : new Dictionary<string, int>(StringComparer.Ordinal),
                                        MaximizeLevel = addSlice.MaximizeLevel,
                                        FillPolicy = addSlice.FillPolicy,
                                        Keywords = new List<string>(addSlice.Keywords),
                                        KeywordMatchMode = addSlice.KeywordMatchMode,
                                        KeywordOperator = addSlice.KeywordOperator,
                                        ImagePreference = addSlice.ImagePreference
                                    });
                                }
                            }

                            if (nCats > 1 && addSlice.Distribution.Count > 0)
                            {
                                addPlan.GlobalConstraints = new GlobalConstraintsPlan
                                {
                                    GlobalExactDistribution = new Dictionary<string, int>(addSlice.Distribution, StringComparer.Ordinal),
                                    GlobalFillPolicy = addSlice.FillPolicy,
                                    GlobalImagePreference = addSlice.ImagePreference
                                };
                            }
                        }

                        var addOutcome = await _selector.SelectQuestionsAsync(
                            addPlan,
                            currentAdmin,
                            excludeDraftId: meta.DraftId,
                            excludeIds: currentExcludeIds,
                            excludeSignatures: currentExcludeSigs,
                            preloadedCandidates: allCandidates,
                            preloadedPriorUsage: priorUsage,
                            cancellationToken: cancellationToken);

                        if (!addOutcome.Success)
                        {
                            await tx.RollbackAsync(CancellationToken.None);
                            int availExtra = addOutcome.Failures.FirstOrDefault()?.Available ?? 0;
                            int missing = Math.Max(1, addCount - availExtra);
                            return new DraftModifyResult
                            {
                                OperationSucceeded = false,
                                HasDraft = false,
                                DraftUnchanged = true,
                                Message = $"Không đủ câu hỏi mới trong Ngân hàng câu hỏi để bổ sung (yêu cầu thêm {addCount} câu, thiếu {missing} câu). {addOutcome.FailureMessage}",
                                Inventory = addOutcome.RelevantInventory ?? fullInventory,
                                SuggestedActions = addOutcome.SuggestedActions
                            };
                        }

                        foreach (var cand in addOutcome.Selected)
                        {
                            workingQuestions.Add(QuestionBankCandidateLoader.ToDraftQuestionItem(cand));
                            currentExcludeIds.Add(cand.QuestionId);
                            currentExcludeSigs.Add((cand.Fingerprint, cand.OptionSig));
                        }

                        addedTotal += addOutcome.Selected.Count;
                        totalAutoFilled += addOutcome.FillSummary.AutoFilledCount;
                        totalReused += addOutcome.FillSummary.ReusedFromPriorCount;
                        allShortfalls.AddRange(addOutcome.FillSummary.ShortfallReasons);
                    }

                    if (addedTotal > 0)
                    {
                        actionSummaries.Add($"đã thêm {addedTotal} câu mới từ Ngân hàng câu hỏi");
                    }
                }

                // Bước 6b: Sắp xếp lại (Reorder)
                if (plan.ReorderMode != ReorderMode.None)
                {
                    int LevelRank(string? lvl) => lvl switch
                    {
                        "Sơ cấp" => 1,
                        "Trung cấp" => 2,
                        "Cao cấp" => 3,
                        _ => 2
                    };

                    if (plan.ReorderMode == ReorderMode.EasyToHard)
                    {
                        workingQuestions = workingQuestions.OrderBy(q => LevelRank(q.Level)).ToList();
                        actionSummaries.Add("đã sắp xếp câu hỏi từ dễ đến khó");
                    }
                    else if (plan.ReorderMode == ReorderMode.HardToEasy)
                    {
                        workingQuestions = workingQuestions.OrderByDescending(q => LevelRank(q.Level)).ToList();
                        actionSummaries.Add("đã sắp xếp câu hỏi từ khó đến dễ");
                    }
                    else if (plan.ReorderMode == ReorderMode.Random)
                    {
                        var rng = new Random(seed + 777);
                        workingQuestions = workingQuestions.OrderBy(_ => rng.Next()).ToList();
                        actionSummaries.Add("đã đảo ngẫu nhiên thứ tự câu hỏi");
                    }
                }

                if (timeChanged)
                {
                    actionSummaries.Add($"đã cập nhật thời gian làm bài từ {previousTimeLimit} phút thành {newTimeLimit} phút");
                }
                else if (plan.NewTimeLimitMinutes.HasValue || plan.DeltaTimeMinutes.HasValue)
                {
                    actionSummaries.Add($"thời gian làm bài hiện đã là {newTimeLimit} phút");
                }

                // Bước 7: Xác thực hậu điều kiện trên tập câu hỏi cuối cùng
                bool allowLegacySubTen = originalCount < ExamPlanValidator.MinExamQuestionCount &&
                                         deletePositions.Count == 0 &&
                                         workingQuestions.Count >= originalCount;

                if ((!allowLegacySubTen && workingQuestions.Count < ExamPlanValidator.MinExamQuestionCount) ||
                    workingQuestions.Count > ExamPlanValidator.MaxExamQuestionCount)
                {
                    await tx.RollbackAsync(CancellationToken.None);
                    return new DraftModifyResult
                    {
                        OperationSucceeded = false,
                        HasDraft = false,
                        DraftUnchanged = true,
                        Message = $"Theo quy định tạo đề, mỗi đề thi phải có từ {ExamPlanValidator.MinExamQuestionCount} đến {ExamPlanValidator.MaxExamQuestionCount} câu hỏi (kết quả sau chỉnh sửa là {workingQuestions.Count} câu nên thao tác đã bị hủy, giữ nguyên bản thảo cũ)."
                    };
                }

                // Kiểm tra 100% QuestionId hợp lệ & không trùng lặp
                var finalIdSet = new HashSet<int>();
                var finalSigs = new List<(string Fingerprint, string OptionSig)>();
                var finalExactFps = new HashSet<string>(StringComparer.Ordinal);

                foreach (var q in workingQuestions)
                {
                    if (!q.Id.HasValue || q.Id.Value <= 0 || !candidateById.ContainsKey(q.Id.Value))
                    {
                        await tx.RollbackAsync(CancellationToken.None);
                        return new DraftModifyResult
                        {
                            OperationSucceeded = false,
                            HasDraft = false,
                            DraftUnchanged = true,
                            Message = "Phát hiện câu hỏi không còn hợp lệ trong Ngân hàng câu hỏi. Thao tác đã bị hủy và giữ nguyên bản thảo cũ."
                        };
                    }

                    if (!finalIdSet.Add(q.Id.Value))
                    {
                        await tx.RollbackAsync(CancellationToken.None);
                        return new DraftModifyResult
                        {
                            OperationSucceeded = false,
                            HasDraft = false,
                            DraftUnchanged = true,
                            Message = "Phát hiện trùng lặp câu hỏi trong kết quả chỉnh sửa. Thao tác đã bị hủy và giữ nguyên bản thảo cũ."
                        };
                    }

                    var sig = (
                        QuestionBankCandidateLoader.NormalizeQuestionFingerprint(q.Text),
                        QuestionBankCandidateLoader.BuildQuestionOptionSignature(q.Options));
                    if (QuestionBankCandidateLoader.IsDuplicateAgainstSignatures(sig, finalSigs, finalExactFps))
                    {
                        await tx.RollbackAsync(CancellationToken.None);
                        return new DraftModifyResult
                        {
                            OperationSucceeded = false,
                            HasDraft = false,
                            DraftUnchanged = true,
                            Message = "Phát hiện câu hỏi gần trùng lặp trong kết quả chỉnh sửa. Thao tác đã bị hủy và giữ nguyên bản thảo cũ."
                        };
                    }

                    finalSigs.Add(sig);
                    finalExactFps.Add(sig.Item1);
                }

                // Tính lại metadata thống kê từ danh sách câu hỏi cuối cùng
                var finalLevelDist = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var lvl in QuestionBankCandidateLoader.CanonicalLevelsOrder)
                {
                    finalLevelDist[lvl] = workingQuestions.Count(q => q.Level == lvl);
                }

                var finalCategories = workingQuestions
                    .Select(q => q.Category ?? (q.Id.HasValue && candidateById.TryGetValue(q.Id.Value, out var c) ? c.CanonicalCategory : null))
                    .Where(c => !string.IsNullOrWhiteSpace(c))
                    .Select(c => c!.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var finalDisplayCategory = !string.IsNullOrWhiteSpace(overrides?.Category)
                    ? workingCategoryLabel
                    : (finalCategories.Count > 0
                        ? QuestionBankCandidateLoader.BuildDisplayCategoryLabel(finalCategories)
                        : workingCategoryLabel);

                int finalImgCount = workingQuestions.Count(q => !string.IsNullOrWhiteSpace(q.ImageUrl));
                string finalMajorityLevel = QuestionBankCandidateLoader.ResolveMajorityLevel(finalLevelDist, workingFallbackLevel);

                string summaryMsg = actionSummaries.Count > 0
                    ? $"Đã cập nhật bản thảo đề thi ({finalDisplayCategory}): {string.Join("; ", actionSummaries)}. Đề hiện có {workingQuestions.Count} câu ({QuestionBankCandidateLoader.BuildDistributionSummary(finalLevelDist)}), thời gian {newTimeLimit} phút."
                    : $"Đã kiểm tra bản thảo đề thi ({finalDisplayCategory}, {workingQuestions.Count} câu, {newTimeLimit} phút).";

                var nextDraft = new DraftMetadataV2
                {
                    SchemaVersion = 2,
                    DraftId = meta.DraftId,
                    Revision = meta.Revision + 1,
                    LinkedExamId = authoritativeExamId,
                    Intent = "create_exam",
                    Title = workingTitle,
                    Description = workingDesc,
                    Category = finalDisplayCategory,
                    Categories = finalCategories,
                    Level = finalMajorityLevel,
                    LevelDistribution = finalLevelDist,
                    ImageQuestionCount = finalImgCount,
                    TimeLimit = newTimeLimit,
                    TotalScore = 10.0,
                    CreatedByAI = meta.CreatedByAI,
                    FromFileImport = false,
                    Questions = workingQuestions,
                    Message = summaryMsg,
                    SessionKey = meta.SessionKey
                };

                // Bước 8: Ghi phiên bản mới (latestRevision + 1) & Commit Transaction
                var newChatMsg = new ChatMessage
                {
                    Username = currentAdmin,
                    UserMessage = rawUserMessage,
                    AiResponse = summaryMsg,
                    Metadata = JsonSerializer.Serialize(nextDraft, DraftLockAndLinkService.MetadataJsonOptions),
                    SentAt = DateTime.UtcNow
                };

                _context.ChatMessages.Add(newChatMsg);
                await _context.SaveChangesAsync(cancellationToken);
                await tx.CommitAsync(cancellationToken);

                foreach (var sf in allShortfalls)
                {
                    if (!string.IsNullOrWhiteSpace(sf.Reason)) allNotes.Add(sf.Reason);
                }

                var byCatFinal = workingQuestions
                    .Where(q => !string.IsNullOrWhiteSpace(q.Category))
                    .GroupBy(q => q.Category!, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.First().Category!, g => g.Count(), StringComparer.Ordinal);

                var fillSummary = new FillSummaryDto
                {
                    RequestedTotal = workingQuestions.Count,
                    ActualTotal = workingQuestions.Count,
                    AutoFilledCount = totalAutoFilled,
                    ReusedFromPriorCount = totalReused,
                    ByLevel = finalLevelDist,
                    ByCategory = byCatFinal,
                    WithImageCount = finalImgCount,
                    WithoutImageCount = workingQuestions.Count - finalImgCount,
                    ShortfallReasons = allShortfalls,
                    SelectionSeed = seed,
                    Notes = allNotes
                };

                string? warning = allNotes.Count > 0 ? string.Join(" ", allNotes) : null;

                return new DraftModifyResult
                {
                    OperationSucceeded = true,
                    HasDraft = true,
                    DraftUnchanged = false,
                    Message = summaryMsg,
                    Warning = warning,
                    UpdatedDraft = nextDraft,
                    FillSummary = fillSummary
                };
            }
            catch (Exception ex)
            {
                await tx.RollbackAsync(CancellationToken.None);
                Console.Error.WriteLine($"[ExamDraftModifier Error] {ex.GetType().Name}: {ex.Message}");
                return new DraftModifyResult
                {
                    OperationSucceeded = false,
                    HasDraft = false,
                    DraftUnchanged = true,
                    Message = "Đã xảy ra lỗi khi cập nhật bản thảo đề thi. Bản thảo cũ vẫn được giữ nguyên."
                };
            }
        }
    }
}
