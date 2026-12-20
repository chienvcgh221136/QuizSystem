using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using QuizApi.Models;

namespace QuizApi.Services.ExamAssistant
{
    public sealed class ExamIntentRouter
    {
        private readonly IGroqChatClient _groqService;

        public const string ExamOnlyAssistantNotice =
            "Nhiệm vụ duy nhất của tôi là hỗ trợ tạo đề thi từ Ngân hàng câu hỏi. Vui lòng nhập yêu cầu tạo hoặc chỉnh sửa đề thi (ví dụ: \"Tạo đề C# 10 câu trung cấp\").";

        private static readonly Regex InventoryInquiryRegex = new(
            @"(?:tồn\s+kho|thống\s+kê\s+kho|kiểm\s+tra\s+kho|xem\s+kho|kho\s+(?:câu\s+hỏi\s+)?.*?(?:còn|có)\s+(?:bao\s+nhiêu|mấy)|(?:còn|có)\s+(?:bao\s+nhiêu|mấy)\s+câu(?:\s+hỏi)?)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex ComplexitySoftOrMaxRegex = new(
            @"(?:nhiều\s+.+?\s+nhất(?:\s+có\s+thể)?|tối\s+đa|ưu\s+tiên|chủ\s+yếu|nghiêng\s+về|hạn\s+chế|trong\s+đó\s+có|ít\s+nhất|tối\s+thiểu|khoảng|tránh\s+(?:các\s+|những\s+)?câu)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex ComplexityKeywordRegex = new(
            @"(?:(?<![\p{L}\d])về\s+(?!\d+\s*(?:phút|câu))|liên\s+quan\s+(?:đến|tới)|tập\s+trung\s+vào|chuyên\s+đề|chứa\s+từ\s+khóa)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex ComplexityImageRegex = new(
            @"(?:hình\s+ảnh|có\s+ảnh|kèm\s+ảnh|không\s+(?:có\s+)?ảnh|hình\s+vẽ|câu\s+ảnh|chỉ\s+(?:lấy\s+)?câu\s+(?:dạng\s+)?chữ)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex ComplexityMultiCategoryRegex = new(
            @"(?:kết\s+hợp|trộn\s+(?:nhiều|các|tất\s+cả)|đề\s+tổng\s+hợp|tổng\s+hợp\s+(?:tất\s+cả|các\s+môn|\d+\s*câu)|nhiều\s+chủ\s+đề)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex ComplexityModifyRegex = new(
            @"(?:sắp\s+xếp|đảo\s+(?:ngẫu\s+nhiên|thứ\s+tự)|xáo\s+trộn|câu\s+quá\s+(?:dễ|khó|dài|ngắn)|thay\s+\d+\s*câu\s+(?:dễ|khó|sơ\s+cấp|trung\s+cấp|cao\s+cấp)|đổi\s+\d+\s*câu\s+(?:dễ|khó|sơ\s+cấp|trung\s+cấp|cao\s+cấp)|thành\s+(?:câu\s+)?(?:khó|dễ|sơ\s+cấp|trung\s+cấp|cao\s+cấp))",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex ExplicitCreateNewExamRegex = new(
            @"(?:(?:tạo|soạn|lập)\s+(?:\d+\s+|một\s+)?(?:đề(?:\s+thi|\s+kiểm\s+tra)?|bài\s+(?:thi|kiểm\s+tra)|quiz)|(?:generate|create)\s+(?:an?\s+)?(?:exam|quiz))",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex StripCreateCountUnitRegex = new(
            @"(?<![\p{L}\d])(?:[-−]?\d+(?:[.,]\d+)?|âm\s+\d+)\s*(?:câu(?:\s+hỏi)?|cau(?:\s+hoi)?|questions?|phút|phut|mins?|minutes?|giờ|gio|tiếng|tieng|điểm|diem)(?![\p{L}\d])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex StripCreateMultiWordFillerRegex = new(
            @"(?<![\p{L}\d])(?:sơ\s+cấp|so\s+cap|trung\s+cấp|trung\s+cap|cao\s+cấp|cao\s+cap|cơ\s+bản|co\s+ban|trung\s+bình|trung\s+binh|nâng\s+cao|nang\s+cao|thời\s+gian(?:\s+làm\s+bài)?|thời\s+lượng|không\s+(?:có\s+)?(?:hình\s+)?ảnh|(?:có|kèm)\s+(?:hình\s+)?ảnh|ưu\s+tiên|chỉ\s+lấy|trong\s+đó|ít\s+nhất|tối\s+thiểu|tối\s+đa|nhiều\s+nhất(?:\s+có\s+thể)?|mức\s+độ|độ\s+khó|trình\s+độ|ngẫu\s+nhiên|bất\s+kỳ|kiểm\s+tra|chủ\s+đề|môn\s+học|bao\s+gồm|giúp\s+(?:tôi|mình)|cho\s+(?:tôi|mình)|làm\s+bài|đề\s+thi|bài\s+thi)(?![\p{L}\d])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex StripCreateSingleWordFillerRegex = new(
            @"(?<![\p{L}\d])(?:tạo|soạn|lập|đề|thi|quiz|exam|test|generate|create|môn|về|giúp|hộ|cho|tôi|mình|bạn|với|gồm|có|là|và|hoặc|khoảng|chung|nào|đó|này|mới|nhé|nha|ạ|đi|được|không|dễ|khó|câu|hỏi|một|[-−]?\d+)(?![\p{L}\d])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public ExamIntentRouter(IGroqChatClient groqService)
        {
            _groqService = groqService;
        }

        public static bool HasComplexitySignals(
            string rawUserMsg,
            IReadOnlyList<string> allowedCategories,
            out ConstraintSignalSet signals)
        {
            signals = ConstraintSignalExtractor.Extract(rawUserMsg, allowedCategories);
            if (string.IsNullOrWhiteSpace(rawUserMsg)) return false;

            string text = rawUserMsg.Trim().Normalize(NormalizationForm.FormC);

            if (signals.HasUnsupportedComplexConstraint) return true;
            if (InventoryInquiryRegex.IsMatch(text)) return true;
            if (ComplexitySoftOrMaxRegex.IsMatch(text)) return true;
            if (ComplexityKeywordRegex.IsMatch(text)) return true;
            if (ComplexityImageRegex.IsMatch(text)) return true;
            if (ComplexityMultiCategoryRegex.IsMatch(text)) return true;
            if (ComplexityModifyRegex.IsMatch(text)) return true;
            if (signals.CategorySlices.Count >= 2) return true;

            return false;
        }

        public static bool IsModificationCue(string rawUserMsg, bool isExplicitCreateNewExam)
        {
            if (string.IsNullOrWhiteSpace(rawUserMsg)) return false;
            string userMsg = rawUserMsg.Trim().Normalize(NormalizationForm.FormC).ToLowerInvariant();
            var deleteReq = ParseQuestionDeleteRequest(rawUserMsg);
            var timeReq = ConstraintSignalExtractor.ParseTimeLimit(rawUserMsg);
            var indexes = ParseRequestedQuestionIndexes(rawUserMsg);

            if (deleteReq.IsDeleteRequest) return true;
            if (!isExplicitCreateNewExam && timeReq.HasTimeRequest) return true;
            if (!isExplicitCreateNewExam && ComplexityModifyRegex.IsMatch(rawUserMsg)) return true;

            return userMsg.Contains("thay đổi câu") ||
                   userMsg.Contains("đổi câu") ||
                   userMsg.Contains("sửa câu") ||
                   userMsg.Contains("chỉnh sửa câu") ||
                   userMsg.Contains("thay câu") ||
                   userMsg.Contains("đổi đề") ||
                   userMsg.Contains("thay đổi đề") ||
                   userMsg.Contains("sửa đề") ||
                   userMsg.Contains("chỉnh sửa đề") ||
                   userMsg.Contains("thay đổi độ khó") ||
                   userMsg.Contains("giảm độ khó") ||
                   userMsg.Contains("tăng độ khó") ||
                   userMsg.Contains("thêm câu") ||
                   userMsg.Contains("bổ sung câu") ||
                   userMsg.Contains("cộng thêm câu") ||
                   ((userMsg.Contains("thêm") || userMsg.Contains("bổ sung") || userMsg.Contains("cộng thêm")) &&
                    (userMsg.Contains("câu") || userMsg.Contains("question") || userMsg.Contains("vào đề"))) ||
                   userMsg.Contains("tạo thêm") ||
                   userMsg.Contains("mở rộng đề") ||
                   userMsg.Contains("nâng lên") ||
                   userMsg.Contains("tăng lên") ||
                   (!isExplicitCreateNewExam && (userMsg.Contains("thay ") || userMsg.Contains("đổi ")) && userMsg.Contains("câu")) ||
                   (indexes.Count > 0 && (userMsg.Contains("sửa") || userMsg.Contains("đổi") || userMsg.Contains("thay")));
        }

        public async Task<RoutedIntentResult> RouteAsync(
            string rawUserMsg,
            BankInventoryDto inventory,
            DraftMetadataV2? openDraft,
            bool hasOpenDraftContext,
            List<ChatMessage> compactHistory,
            CancellationToken cancellationToken = default)
        {
            var allowedCategories = inventory.Categories.Select(c => c.Category).ToList();
            string text = (rawUserMsg ?? string.Empty).Trim().Normalize(NormalizationForm.FormC);
            bool isExplicitCreateNew = ExplicitCreateNewExamRegex.IsMatch(text);
            bool isInventoryInquiry = InventoryInquiryRegex.IsMatch(text) && !isExplicitCreateNew;
            bool isModCue = !isInventoryInquiry && IsModificationCue(text, isExplicitCreateNew);
            bool hasComplexSignals = HasComplexitySignals(text, allowedCategories, out var signals);

            // 1. FAST-PATH: Chỉnh sửa bản thảo cơ bản (0 lời gọi Groq)
            if (isModCue && !hasComplexSignals)
            {
                var simpleMod = TryParseSimpleModificationLocally(text);
                if (simpleMod != null)
                {
                    return new RoutedIntentResult
                    {
                        Intent = AssistantIntent.ModifyDraft,
                        UsedFastPath = true,
                        ModificationPlan = simpleMod,
                        ExtractedSignals = signals
                    };
                }
            }

            // 2. FAST-PATH: Tạo đề đơn giản (đơn chủ đề khớp DB hoặc CategoryAliases, không có tín hiệu phức tạp)
            bool isCreateCue = isExplicitCreateNew ||
                text.Contains("đề thi", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("quiz", StringComparison.OrdinalIgnoreCase);

            // 2a. FAST-PATH: Số câu ngoài khoảng 10–100 (bao gồm số câu âm hoặc 0, VD: "tạo đề thi -20 câu")
            if (!isModCue && !isInventoryInquiry && isCreateCue &&
                signals.TotalCount.HasValue &&
                (signals.TotalCount.Value < ExamPlanValidator.MinExamQuestionCount ||
                 signals.TotalCount.Value > ExamPlanValidator.MaxExamQuestionCount))
            {
                return new RoutedIntentResult
                {
                    Intent = AssistantIntent.CreateExam,
                    UsedFastPath = true,
                    CreationPlan = new ExamCreationPlan
                    {
                        TotalCount = signals.TotalCount.Value,
                        TimeLimitMinutes = signals.TimeLimitMinutes,
                        MissingCategory = signals.CategorySlices.Count == 0 && !signals.IsAllCategoriesComposite
                    },
                    ExtractedSignals = signals
                };
            }

            if (!isModCue && !isInventoryInquiry && !hasComplexSignals && isCreateCue)
            {
                var fastPlan = TryBuildSimpleCreationFastPath(text, allowedCategories, signals);
                if (fastPlan != null)
                {
                    return new RoutedIntentResult
                    {
                        Intent = AssistantIntent.CreateExam,
                        UsedFastPath = true,
                        CreationPlan = fastPlan,
                        ExtractedSignals = signals
                    };
                }
            }

            // 2b. FAST-PATH: Yêu cầu tạo đề nhưng chưa nêu môn học hoặc chủ đề nào (0 lời gọi Groq)
            if (!isModCue && !isInventoryInquiry && isCreateCue &&
                !signals.HasUnsupportedComplexConstraint &&
                signals.CategorySlices.Count == 0 &&
                !signals.IsAllCategoriesComposite &&
                signals.Keywords.Count == 0 &&
                string.IsNullOrWhiteSpace(ExtractRemainingTopicText(text)))
            {
                return new RoutedIntentResult
                {
                    Intent = AssistantIntent.CreateExam,
                    UsedFastPath = true,
                    CreationPlan = new ExamCreationPlan
                    {
                        TotalCount = signals.TotalCount ?? 10,
                        TimeLimitMinutes = signals.TimeLimitMinutes,
                        MissingCategory = true
                    },
                    ExtractedSignals = signals
                };
            }

            // 3. GROQ STRUCTURED PLANNER (Lệnh tự nhiên/phức tạp, hỏi kho, đa chủ đề, chưa nhận diện chủ đề, ngoài phạm vi)
            var systemPrompt = BuildGroqPlannerSystemPrompt(inventory, openDraft, hasOpenDraftContext);

            try
            {
                var completion = await _groqService.ChatDetailedAsync(
                    systemPrompt,
                    compactHistory,
                    text,
                    new GroqRequestOptions(MaxTokens: 800, ReasoningEffort: "low"),
                    cancellationToken);
                var aiRaw = completion.Content;
                var parsed = ExamPlanValidator.ParseAndValidateGroqJson(aiRaw, allowedCategories);

                if (parsed.Success)
                {
                    if (parsed.Intent == AssistantIntent.OutOfScope)
                    {
                        // Nếu prompt thực ra là tạo/sửa đề/hỏi kho rõ ràng nhưng Groq trả OutOfScope?
                        // Chỉ tin OutOfScope khi không có tín hiệu tạo/sửa/kho rõ ràng.
                        if (!isInventoryInquiry && !isExplicitCreateNew && !isModCue)
                        {
                            return new RoutedIntentResult
                            {
                                Intent = AssistantIntent.OutOfScope,
                                UsedGroq = true,
                                ExtractedSignals = signals
                            };
                        }
                    }
                    else if (parsed.Intent == AssistantIntent.CheckInventory)
                    {
                        return new RoutedIntentResult
                        {
                            Intent = AssistantIntent.CheckInventory,
                            UsedGroq = true,
                            InventoryPlan = parsed.InvPlan ?? new CheckInventoryPlan(),
                            ExtractedSignals = signals
                        };
                    }
                    else if (parsed.Intent == AssistantIntent.ModifyDraft && parsed.ModPlan != null)
                    {
                        return new RoutedIntentResult
                        {
                            Intent = AssistantIntent.ModifyDraft,
                            UsedGroq = true,
                            ModificationPlan = parsed.ModPlan,
                            ExtractedSignals = signals
                        };
                    }
                    else if (parsed.Intent == AssistantIntent.CreateExam && parsed.CreatePlan != null)
                    {
                        // Mở rộng đề tổng hợp nếu Groq đặt isAllCategoriesComposite = true và categorySlices rỗng
                        ExpandCompositePlanIfNeeded(parsed.CreatePlan, allowedCategories);

                        // Nếu Groq trả categorySlices rỗng (MissingCategory) nhưng user thực sự có nêu chủ đề ngoài kho (VD "Văn học")
                        if (parsed.CreatePlan.MissingCategory && !parsed.CreatePlan.IsAllCategoriesComposite)
                        {
                            var remainingTopic = ExtractRemainingTopicText(text);
                            if (!string.IsNullOrWhiteSpace(remainingTopic))
                            {
                                parsed.CreatePlan.MissingCategory = false;
                                parsed.CreatePlan.UnknownRequestedCategory = remainingTopic;
                                parsed.CreatePlan.CategorySlices.Add(new CategorySlicePlan
                                {
                                    Category = remainingTopic,
                                    TargetCount = parsed.CreatePlan.TotalCount,
                                    FillPolicy = signals.ExpectedFillPolicy ?? FillPolicy.Strict
                                });
                            }
                        }

                        // Nếu Legacy Adapter được dùng cho unknown category (VD "Quantum Computing"), bỏ qua Layer 3 category match
                        bool isUnknownTopicLegacy = parsed.UsedLegacyAdapter &&
                                                    !string.IsNullOrWhiteSpace(parsed.CreatePlan.UnknownRequestedCategory);

                        if (isUnknownTopicLegacy)
                        {
                            return new RoutedIntentResult
                            {
                                Intent = AssistantIntent.CreateExam,
                                UsedGroq = true,
                                CreationPlan = parsed.CreatePlan,
                                ExtractedSignals = signals
                            };
                        }

                        // Tầng 3: Đối chiếu bao phủ yêu cầu nguồn
                        var consistency = ExamPlanValidator.ValidateSourceToPlanConsistency(signals, parsed.CreatePlan);
                        if (consistency.IsValid)
                        {
                            return new RoutedIntentResult
                            {
                                Intent = AssistantIntent.CreateExam,
                                UsedGroq = true,
                                CreationPlan = parsed.CreatePlan,
                                ExtractedSignals = signals
                            };
                        }
                        // Mismatch Tầng 3 -> thử LocalFallbackParser an toàn bên dưới
                    }
                }
                else
                {
                    Console.WriteLine($"[GroqSchemaInvalid] {parsed.Error}");
                }

                // Nếu Groq trả text thuần không phải JSON cho câu hỏi ngoài phạm vi (VD "Paris là thủ đô của nước Pháp.")
                if (!isInventoryInquiry && !isExplicitCreateNew && !isModCue && signals.CategorySlices.Count == 0)
                {
                    return new RoutedIntentResult
                    {
                        Intent = AssistantIntent.OutOfScope,
                        UsedGroq = true,
                        ExtractedSignals = signals
                    };
                }

                // Fallback an toàn sau khi Groq trả JSON lỗi / lệch Tầng 3
                return TryRunSafeLocalFallback(text, allowedCategories, signals, isInventoryInquiry, isModCue, isExplicitCreateNew, groqFailedWithNetworkError: false);
            }
            catch (GroqApiException groqEx)
            {
                if (groqEx.FailureKind == GroqFailureKind.RateLimited)
                {
                    return new RoutedIntentResult
                    {
                        Intent = AssistantIntent.OutOfScope,
                        UsedGroq = true,
                        RateLimited = true,
                        RetryAfterSeconds = groqEx.RetryAfterSeconds,
                        RefusalMessage = groqEx.RetryAfterSeconds.HasValue
                            ? $"Dịch vụ AI đang chạm giới hạn tần suất. Vui lòng thử lại sau khoảng {groqEx.RetryAfterSeconds.Value} giây."
                            : "Dịch vụ AI đang chạm giới hạn tần suất. Vui lòng đợi ít giây rồi thử lại."
                    };
                }

                if (groqEx.FailureKind == GroqFailureKind.ContextTooLong)
                {
                    return new RoutedIntentResult
                    {
                        Intent = AssistantIntent.OutOfScope,
                        UsedGroq = true,
                        PayloadTooLarge = true,
                        RefusalMessage = "Tin nhắn hoặc ngữ cảnh trò chuyện quá dài để gửi tới AI. Hãy rút gọn yêu cầu hoặc bắt đầu một cuộc trò chuyện mới."
                    };
                }

                Console.Error.WriteLine($"[ExamIntentRouter Groq Error] {groqEx.FailureKind}: {groqEx.Message}");
                return TryRunSafeLocalFallback(text, allowedCategories, signals, isInventoryInquiry, isModCue, isExplicitCreateNew, groqFailedWithNetworkError: true);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                var errMsg = ex.Message ?? string.Empty;
                if (errMsg.Contains("429", StringComparison.OrdinalIgnoreCase) ||
                    errMsg.Contains("rate_limit", StringComparison.OrdinalIgnoreCase) ||
                    errMsg.Contains("tokens per minute", StringComparison.OrdinalIgnoreCase))
                {
                    return new RoutedIntentResult
                    {
                        Intent = AssistantIntent.OutOfScope,
                        UsedGroq = true,
                        RateLimited = true,
                        RefusalMessage = "Dịch vụ AI đang chạm giới hạn tần suất. Vui lòng đợi ít giây rồi thử lại."
                    };
                }

                if (errMsg.Contains("RequestEntityTooLarge", StringComparison.OrdinalIgnoreCase) ||
                    errMsg.Contains("context_length_exceeded", StringComparison.OrdinalIgnoreCase) ||
                    errMsg.Contains("413", StringComparison.OrdinalIgnoreCase))
                {
                    return new RoutedIntentResult
                    {
                        Intent = AssistantIntent.OutOfScope,
                        UsedGroq = true,
                        PayloadTooLarge = true,
                        RefusalMessage = "Tin nhắn hoặc ngữ cảnh trò chuyện quá dài để gửi tới AI. Hãy rút gọn yêu cầu hoặc bắt đầu một cuộc trò chuyện mới."
                    };
                }

                Console.Error.WriteLine($"[ExamIntentRouter Groq Error] {ex.GetType().Name}: {ex.Message}");
                return TryRunSafeLocalFallback(text, allowedCategories, signals, isInventoryInquiry, isModCue, isExplicitCreateNew, groqFailedWithNetworkError: true);
            }
        }

        private static RoutedIntentResult TryRunSafeLocalFallback(
            string text,
            IReadOnlyList<string> allowedCategories,
            ConstraintSignalSet signals,
            bool isInventoryInquiry,
            bool isModCue,
            bool isExplicitCreateNew,
            bool groqFailedWithNetworkError)
        {
            // Quy tắc an toàn bắt buộc (Spec mục 5.4 & 5.5):
            // Nếu chứa ràng buộc phức tạp chưa hỗ trợ -> TUYỆT ĐỐI không đoán bừa!
            if (signals.HasUnsupportedComplexConstraint)
            {
                return new RoutedIntentResult
                {
                    Intent = AssistantIntent.OutOfScope,
                    UsedLocalFallback = true,
                    ExtractedSignals = signals,
                    RefusalMessage = $"Hệ thống hiện chưa hỗ trợ tự động xử lý ràng buộc định tính/tỷ lệ \"{signals.UnsupportedConstraintDetail}\". Vui lòng diễn đạt lại bằng số lượng câu cụ thể theo độ khó (Sơ cấp / Trung cấp / Cao cấp), hình ảnh, hoặc từ khóa."
                };
            }

            if (isInventoryInquiry)
            {
                var invPlan = TryParseInventoryLocally(text, allowedCategories);
                return new RoutedIntentResult
                {
                    Intent = AssistantIntent.CheckInventory,
                    UsedLocalFallback = true,
                    InventoryPlan = invPlan,
                    ExtractedSignals = signals
                };
            }

            if (isModCue)
            {
                var modPlan = TryParseComplexModificationLocally(text, allowedCategories);
                if (modPlan != null)
                {
                    return new RoutedIntentResult
                    {
                        Intent = AssistantIntent.ModifyDraft,
                        UsedLocalFallback = true,
                        ModificationPlan = modPlan,
                        ExtractedSignals = signals
                    };
                }
            }

            bool isCreateFallbackCue = isExplicitCreateNew ||
                (!isModCue && !isInventoryInquiry &&
                 (text.Contains("đề thi", StringComparison.OrdinalIgnoreCase) ||
                  text.Contains("quiz", StringComparison.OrdinalIgnoreCase)));

            if (isCreateFallbackCue || signals.CategorySlices.Count > 0 || signals.IsAllCategoriesComposite)
            {
                var fallbackPlan = TryParseCreationLocally(text, allowedCategories, signals);
                if (fallbackPlan != null)
                {
                    var consistency = ExamPlanValidator.ValidateSourceToPlanConsistency(signals, fallbackPlan);
                    if (consistency.IsValid)
                    {
                        return new RoutedIntentResult
                        {
                            Intent = AssistantIntent.CreateExam,
                            UsedLocalFallback = true,
                            CreationPlan = fallbackPlan,
                            ExtractedSignals = signals
                        };
                    }
                }
            }

            return new RoutedIntentResult
            {
                Intent = AssistantIntent.OutOfScope,
                UsedLocalFallback = true,
                ServiceUnavailable = groqFailedWithNetworkError,
                ExtractedSignals = signals,
                RefusalMessage = groqFailedWithNetworkError
                    ? "Dịch vụ AI đang tạm thời gián đoạn nên chưa thể phân tích chính xác yêu cầu phức tạp này. Vui lòng thử lại sau giây lát hoặc diễn đạt ngắn gọn hơn (VD: \"Tạo đề C# 20 câu nhiều cao cấp nhất có thể\")."
                    : "Tôi chưa thể phân tích chắc chắn đầy đủ các điều kiện trong yêu cầu của bạn để đảm bảo không tạo sai đề. Vui lòng diễn đạt rõ hơn về chủ đề, số câu, độ khó hoặc tiêu chí lọc."
            };
        }

        private static string ExtractRemainingTopicText(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            var stripped = text.Normalize(NormalizationForm.FormC);
            stripped = ExplicitCreateNewExamRegex.Replace(stripped, " ");
            stripped = StripCreateCountUnitRegex.Replace(stripped, " ");
            stripped = StripCreateMultiWordFillerRegex.Replace(stripped, " ");
            stripped = StripCreateSingleWordFillerRegex.Replace(stripped, " ");
            stripped = Regex.Replace(stripped, @"[^\p{L}\d#\+/\.\-]+", " ");
            stripped = Regex.Replace(stripped, @"\s+", " ").Trim(' ', '-', '.', '/', '+', ',', ';', ':');
            return stripped;
        }

        private static ExamCreationPlan? TryBuildSimpleCreationFastPath(
            string text,
            IReadOnlyList<string> allowedCategories,
            ConstraintSignalSet signals)
        {
            if (signals.CategorySlices.Count != 1) return null;

            string cat = signals.CategorySlices[0].Category;
            var mappedDbCat = ExamPlanValidator.MapCategoryToAllowed(cat, allowedCategories);
            bool isKnownAlias = QuestionBankCandidateLoader.CategoryAliases.Keys
                .Any(k => QuestionBankCandidateLoader.IsCategoryMatch(k, cat));

            if (mappedDbCat == null && !isKnownAlias)
                return null;

            string effectiveCategory = mappedDbCat ?? cat;
            int total = signals.TotalCount ?? 10;

            var slice = new CategorySlicePlan
            {
                Category = effectiveCategory,
                TargetCount = total,
                FillPolicy = FillPolicy.Strict
            };

            if (signals.ExactDistribution.Count > 0)
            {
                foreach (var kv in signals.ExactDistribution)
                {
                    slice.ExactDistribution[kv.Key] = kv.Value;
                }
            }
            else if (QuestionBankCandidateLoader.TryResolveExplicitLevel(text, out var explicitLvl))
            {
                slice.ExactDistribution[explicitLvl] = total;
            }

            return new ExamCreationPlan
            {
                TotalCount = total,
                TimeLimitMinutes = signals.TimeLimitMinutes,
                CategorySlices = new List<CategorySlicePlan> { slice },
                CrossCategoryFillPolicy = FillPolicy.Strict,
                UnknownRequestedCategory = mappedDbCat == null ? effectiveCategory : null
            };
        }

        public static ExamCreationPlan? TryParseCreationLocally(
            string text,
            IReadOnlyList<string> allowedCategories,
            ConstraintSignalSet signals)
        {
            int total = signals.TotalCount ?? 10;

            // Trường hợp "Đề tổng hợp" tất cả các môn
            if (signals.IsAllCategoriesComposite && signals.CategorySlices.Count == 0)
            {
                var compositePlan = new ExamCreationPlan
                {
                    TotalCount = total,
                    TimeLimitMinutes = signals.TimeLimitMinutes,
                    IsAllCategoriesComposite = true,
                    CrossCategoryFillPolicy = FillPolicy.Flexible
                };
                ApplyGlobalOrSingleConstraintsToComposite(compositePlan, signals);
                ExpandCompositePlanIfNeeded(compositePlan, allowedCategories);
                return compositePlan;
            }

            // Trường hợp không khớp chủ đề nào trong DB/CategoryAliases:
            // - Nếu người dùng có nêu tên chủ đề/môn học ngoài kho (VD "Văn học", "Tiếng Anh") -> đánh dấu UnknownRequestedCategory
            // - Nếu hoàn toàn không nêu chủ đề/môn học nào (VD "tạo đề thi 10 câu") -> đánh dấu MissingCategory
            string? inferredUnknownTopic = null;
            if (signals.CategorySlices.Count == 0)
            {
                var remainingTopic = ExtractRemainingTopicText(text);
                if (!string.IsNullOrWhiteSpace(remainingTopic))
                {
                    inferredUnknownTopic = remainingTopic;
                }
                else
                {
                    return new ExamCreationPlan
                    {
                        TotalCount = total,
                        TimeLimitMinutes = signals.TimeLimitMinutes,
                        MissingCategory = true
                    };
                }
            }

            var plan = new ExamCreationPlan
            {
                TotalCount = total,
                TimeLimitMinutes = signals.TimeLimitMinutes,
                CrossCategoryFillPolicy = signals.CrossCategoryFillPolicy ?? (signals.CategorySlices.Count > 1 ? FillPolicy.Flexible : FillPolicy.Strict)
            };

            if (signals.CategorySlices.Count <= 1)
            {
                var rawCat = inferredUnknownTopic ?? signals.CategorySlices[0].Category;
                var mappedCat = inferredUnknownTopic != null ? null : ExamPlanValidator.MapCategoryToAllowed(rawCat, allowedCategories);
                var slice = new CategorySlicePlan
                {
                    Category = mappedCat ?? rawCat,
                    TargetCount = total,
                    MaximizeLevel = signals.MaximizeLevel,
                    FillPolicy = signals.ExpectedFillPolicy ?? (signals.MaximizeLevel != null ? FillPolicy.Flexible : FillPolicy.Strict),
                    ImagePreference = signals.ImagePreference ?? ImagePreference.Any,
                    MinImageCount = signals.MinImageCount,
                    MinImageFillPolicy = signals.MinImageFillPolicy ?? FillPolicy.Strict,
                    IsExplicitMinImagePolicy = signals.MinImageFillPolicy.HasValue,
                    Keywords = new List<string>(signals.Keywords),
                    KeywordMatchMode = signals.KeywordMatchMode ?? KeywordMatchMode.Prefer,
                    KeywordOperator = signals.KeywordOperator ?? KeywordOperator.Or
                };

                if (signals.ExactDistribution.Count > 0)
                {
                    foreach (var kv in signals.ExactDistribution)
                    {
                        slice.ExactDistribution[kv.Key] = kv.Value;
                    }
                }
                else if (slice.MaximizeLevel == null && QuestionBankCandidateLoader.TryResolveExplicitLevel(text, out var explicitLvl))
                {
                    slice.ExactDistribution[explicitLvl] = total;
                }

                plan.CategorySlices.Add(slice);
                plan.UnknownRequestedCategory = mappedCat == null ? rawCat : null;
                return plan;
            }

            // Đa chủ đề (2+ môn)
            int n = signals.CategorySlices.Count;
            bool allHaveExplicitCount = signals.CategorySlices.All(s => s.Count.HasValue);

            if (allHaveExplicitCount)
            {
                int sumExplicit = signals.CategorySlices.Sum(s => s.Count!.Value);
                if (!signals.TotalCount.HasValue)
                {
                    plan.TotalCount = sumExplicit;
                }
            }

            int baseQuota = plan.TotalCount / n;
            int remainder = plan.TotalCount % n;

            for (int i = 0; i < n; i++)
            {
                var (rawCat, explicitCnt) = signals.CategorySlices[i];
                var mappedCat = ExamPlanValidator.MapCategoryToAllowed(rawCat, allowedCategories);
                int sliceTarget = explicitCnt ?? (baseQuota + (i < remainder ? 1 : 0));

                var slice = new CategorySlicePlan
                {
                    Category = mappedCat ?? rawCat,
                    TargetCount = sliceTarget,
                    IsExplicitCategoryCount = explicitCnt.HasValue,
                    ImagePreference = signals.ImagePreference ?? ImagePreference.Any,
                    Keywords = new List<string>(signals.Keywords),
                    KeywordMatchMode = signals.KeywordMatchMode ?? KeywordMatchMode.Prefer,
                    KeywordOperator = signals.KeywordOperator ?? KeywordOperator.Or
                };

                if (mappedCat == null && string.IsNullOrEmpty(plan.UnknownRequestedCategory))
                {
                    plan.UnknownRequestedCategory = rawCat;
                }

                plan.CategorySlices.Add(slice);
            }

            // Ràng buộc mức độ / ảnh tối thiểu đặt ở GlobalConstraints cho đa chủ đề
            if (signals.MinImageCount.HasValue || signals.MaximizeLevel != null || signals.ExactDistribution.Count > 0 || signals.ImagePreference.HasValue)
            {
                plan.GlobalConstraints = new GlobalConstraintsPlan
                {
                    GlobalExactDistribution = new Dictionary<string, int>(signals.ExactDistribution, StringComparer.Ordinal),
                    GlobalMaximizeLevel = signals.MaximizeLevel,
                    GlobalFillPolicy = signals.ExpectedFillPolicy ?? (signals.MaximizeLevel != null ? FillPolicy.Flexible : FillPolicy.Strict),
                    GlobalImagePreference = signals.ImagePreference ?? ImagePreference.Any,
                    GlobalMinImageCount = signals.MinImageCount,
                    GlobalMinImageFillPolicy = signals.MinImageFillPolicy ?? FillPolicy.Strict
                };
            }

            return plan;
        }

        private static void ApplyGlobalOrSingleConstraintsToComposite(ExamCreationPlan plan, ConstraintSignalSet signals)
        {
            if (signals.MinImageCount.HasValue || signals.MaximizeLevel != null || signals.ExactDistribution.Count > 0 || signals.ImagePreference.HasValue)
            {
                plan.GlobalConstraints = new GlobalConstraintsPlan
                {
                    GlobalExactDistribution = new Dictionary<string, int>(signals.ExactDistribution, StringComparer.Ordinal),
                    GlobalMaximizeLevel = signals.MaximizeLevel,
                    GlobalFillPolicy = signals.ExpectedFillPolicy ?? (signals.MaximizeLevel != null ? FillPolicy.Flexible : FillPolicy.Strict),
                    GlobalImagePreference = signals.ImagePreference ?? ImagePreference.Any,
                    GlobalMinImageCount = signals.MinImageCount,
                    GlobalMinImageFillPolicy = signals.MinImageFillPolicy ?? FillPolicy.Strict
                };
            }
        }

        public static void ExpandCompositePlanIfNeeded(ExamCreationPlan plan, IReadOnlyList<string> allowedCategories)
        {
            if (!plan.IsAllCategoriesComposite || plan.CategorySlices.Count > 0) return;

            var sortedCats = allowedCategories
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(c => c, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (sortedCats.Count == 0 || sortedCats.Count > plan.TotalCount)
            {
                // Giữ CategorySlices rỗng để controller báo từ chối minh bạch kèm tồn kho (không tự cắt bỏ môn!)
                return;
            }

            plan.CrossCategoryFillPolicy = FillPolicy.Flexible;
            int baseQuota = plan.TotalCount / sortedCats.Count;
            int remainder = plan.TotalCount % sortedCats.Count;

            for (int i = 0; i < sortedCats.Count; i++)
            {
                plan.CategorySlices.Add(new CategorySlicePlan
                {
                    Category = sortedCats[i],
                    TargetCount = baseQuota + (i < remainder ? 1 : 0),
                    IsExplicitCategoryCount = false,
                    ImagePreference = plan.GlobalConstraints?.GlobalImagePreference ?? ImagePreference.Any
                });
            }
        }

        public static CheckInventoryPlan TryParseInventoryLocally(string text, IReadOnlyList<string> allowedCategories)
        {
            var plan = new CheckInventoryPlan();
            var cats = ConstraintSignalExtractor.FindCategoriesInOrder(text, allowedCategories);
            if (cats.Count == 1)
            {
                plan.Category = ExamPlanValidator.MapCategoryToAllowed(cats[0].Category, allowedCategories) ?? cats[0].Category;
            }
            if (QuestionBankCandidateLoader.TryResolveExplicitLevel(text, out var lvl))
            {
                plan.Level = lvl;
            }
            if (ComplexityImageRegex.IsMatch(text))
            {
                plan.HasImageOnly = true;
            }
            return plan;
        }

        public static ExamModificationPlan? TryParseSimpleModificationLocally(string rawMessage)
        {
            var mod = new ExamModificationPlan();
            bool hasAnyAction = false;

            var timeReq = ConstraintSignalExtractor.ParseTimeLimit(rawMessage);
            if (timeReq.HasTimeRequest)
            {
                if (timeReq.IsRelative) mod.DeltaTimeMinutes = timeReq.DeltaMinutes;
                else mod.NewTimeLimitMinutes = timeReq.TargetMinutes;
                hasAnyAction = true;
            }

            var deleteReq = ParseQuestionDeleteRequest(rawMessage);
            var indexes = ParseRequestedQuestionIndexes(rawMessage);
            var (dist, _) = ConstraintSignalExtractor.ParseLevelDistribution(rawMessage);
            bool hasExplicitLvl = QuestionBankCandidateLoader.TryResolveExplicitLevel(rawMessage, out var targetLvl);
            var (targetTotal, additionalCount, isIncreaseRequest) = ParseQuestionCountRequest(rawMessage);

            if (deleteReq.IsDeleteRequest)
            {
                hasAnyAction = true;
                if (deleteReq.IsDeleteAll)
                {
                    mod.IsDeleteAll = true;
                }
                else if (indexes.Count > 0)
                {
                    mod.DeleteIndexes = indexes;
                }
                else
                {
                    mod.TargetTotalAfterDelete = deleteReq.TargetTotal;
                    mod.DeleteCount = deleteReq.DeleteCount ?? (dist.Count > 0 ? dist.Values.Sum() : 1);
                    mod.DeleteFromEnd = deleteReq.DeleteFromEnd;
                    mod.DeleteFromStart = deleteReq.DeleteFromStart;
                    if (dist.Count == 1) mod.DeleteByLevel = dist.Keys.First();
                    else if (hasExplicitLvl) mod.DeleteByLevel = targetLvl;
                }
                return mod;
            }

            if (isIncreaseRequest)
            {
                hasAnyAction = true;
                var addSlice = new AddSlicePlan
                {
                    AddCount = additionalCount ?? (dist.Count > 0 ? dist.Values.Sum() : 0),
                    TargetTotal = targetTotal,
                    Distribution = new Dictionary<string, int>(dist, StringComparer.Ordinal),
                    FillPolicy = FillPolicy.Strict
                };
                if (addSlice.Distribution.Count == 0 && hasExplicitLvl && addSlice.AddCount > 0)
                {
                    addSlice.Distribution[targetLvl] = addSlice.AddCount;
                }
                mod.AddSlices.Add(addSlice);
                return mod;
            }

            if (indexes.Count > 0)
            {
                hasAnyAction = true;
                mod.ReplaceTargets.Add(new ReplaceTargetPlan
                {
                    QuestionIndexes = indexes,
                    ToLevel = hasExplicitLvl ? targetLvl : null,
                    FillPolicy = FillPolicy.Strict
                });
                return mod;
            }

            bool hasReplaceVerb = Regex.IsMatch(
                rawMessage,
                @"(?<![\p{L}\d])(?:đổi\s+(?:toàn\s+)?bộ|đổi\s+hết|làm\s+mới\s+đề|đổi\s+câu|sửa\s+câu|thay\s+câu|thay\s+đổi\s+câu|đổi\s+độ\s+khó|thay\s+đổi\s+độ\s+khó|giảm\s+độ\s+khó|tăng\s+độ\s+khó)(?![\p{L}\d])",
                RegexOptions.IgnoreCase);

            if (hasReplaceVerb || (!timeReq.HasTimeRequest && (hasExplicitLvl || dist.Count > 0)))
            {
                hasAnyAction = true;
                mod.ReplaceTargets.Add(new ReplaceTargetPlan
                {
                    ReplaceAll = true,
                    ToLevel = hasExplicitLvl ? targetLvl : null,
                    FillPolicy = FillPolicy.Strict
                });
                return mod;
            }

            return hasAnyAction ? mod : null;
        }

        public static ExamModificationPlan? TryParseComplexModificationLocally(
            string rawMessage,
            IReadOnlyList<string> allowedCategories)
        {
            var mod = new ExamModificationPlan();
            bool hasAny = false;

            // Tách theo mệnh đề (dấu phẩy, "và", "rồi", ";") để xử lý compound edit
            var clauses = Regex.Split(rawMessage, @"(?:,|;|\bvà\b|\brồi\b|\bsau đó\b)", RegexOptions.IgnoreCase)
                .Select(c => c.Trim())
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .ToList();

            foreach (var clause in clauses)
            {
                var lower = clause.ToLowerInvariant();

                // 1. Sắp xếp / Đảo thứ tự
                if (Regex.IsMatch(clause, @"sắp\s+xếp.*?(?:dễ\s+(?:đến|tới)\s+khó|tăng\s+dần)", RegexOptions.IgnoreCase))
                {
                    mod.ReorderMode = ReorderMode.EasyToHard;
                    hasAny = true;
                    continue;
                }
                if (Regex.IsMatch(clause, @"sắp\s+xếp.*?(?:khó\s+(?:đến|tới)\s+dễ|giảm\s+dần)", RegexOptions.IgnoreCase))
                {
                    mod.ReorderMode = ReorderMode.HardToEasy;
                    hasAny = true;
                    continue;
                }
                if (Regex.IsMatch(clause, @"(?:đảo\s+(?:ngẫu\s+nhiên|thứ\s+tự)|xáo\s+trộn)", RegexOptions.IgnoreCase))
                {
                    mod.ReorderMode = ReorderMode.Random;
                    hasAny = true;
                    continue;
                }

                // 2. Thời gian
                var timeReq = ConstraintSignalExtractor.ParseTimeLimit(clause);
                if (timeReq.HasTimeRequest)
                {
                    if (timeReq.IsRelative) mod.DeltaTimeMinutes = (mod.DeltaTimeMinutes ?? 0) + timeReq.DeltaMinutes;
                    else mod.NewTimeLimitMinutes = timeReq.TargetMinutes;
                    hasAny = true;
                    if (!Regex.IsMatch(clause, @"(?:xóa|xoá|thay|đổi\s+câu|thêm\s+\d+\s*câu|bổ\s+sung)", RegexOptions.IgnoreCase))
                        continue;
                }

                // 3. Xóa
                var delReq = ParseQuestionDeleteRequest(clause);
                if (delReq.IsDeleteRequest)
                {
                    hasAny = true;
                    if (delReq.IsDeleteAll) mod.IsDeleteAll = true;
                    var delIdxs = ParseRequestedQuestionIndexes(clause);
                    if (delIdxs.Count > 0) mod.DeleteIndexes.AddRange(delIdxs);
                    else
                    {
                        if (delReq.TargetTotal.HasValue) mod.TargetTotalAfterDelete = delReq.TargetTotal;
                        if (delReq.DeleteCount.HasValue) mod.DeleteCount = (mod.DeleteCount ?? 0) + delReq.DeleteCount.Value;
                        mod.DeleteFromEnd |= delReq.DeleteFromEnd;
                        mod.DeleteFromStart |= delReq.DeleteFromStart;
                        if (QuestionBankCandidateLoader.TryResolveExplicitLevel(clause, out var delLvl))
                            mod.DeleteByLevel = delLvl;
                    }
                    continue;
                }

                // 4. Thay thế theo tiêu chí (VD "thay 2 câu dễ thành khó", "thay 3 câu dễ cuối", "thay 3 câu bằng câu có hình ảnh", "đổi câu 2 sang câu có ảnh")
                if (Regex.IsMatch(clause, @"(?:thay|đổi|sửa)", RegexOptions.IgnoreCase))
                {
                    var rt = new ReplaceTargetPlan();
                    var idxs = ParseRequestedQuestionIndexes(clause);
                    if (idxs.Count > 0) rt.QuestionIndexes = idxs;

                    var cntMatch = Regex.Match(clause, @"(?:thay|đổi|sửa)\s+(\d+)\s*câu", RegexOptions.IgnoreCase);
                    if (cntMatch.Success && int.TryParse(cntMatch.Groups[1].Value, out int rCnt) && rCnt > 0)
                        rt.Count = rCnt;

                    rt.SelectFromEnd = Regex.IsMatch(clause, @"\bcuối\b", RegexOptions.IgnoreCase);

                    // Tách phần "from" và "to" bằng "thành" / "sang" / "bằng"
                    var splitParts = Regex.Split(clause, @"\b(?:thành|sang|bằng)\b", RegexOptions.IgnoreCase);
                    string fromPart = splitParts[0];
                    string toPart = splitParts.Length > 1 ? string.Join(" ", splitParts.Skip(1)) : string.Empty;

                    if (QuestionBankCandidateLoader.TryResolveExplicitLevel(fromPart, out var fromLvl))
                        rt.FromLevel = fromLvl;
                    if (Regex.IsMatch(fromPart, @"không\s+(?:có\s+)?(?:hình\s+ảnh|ảnh)", RegexOptions.IgnoreCase))
                        rt.FromHasImage = false;
                    else if (Regex.IsMatch(fromPart, @"(?:có|kèm)\s+(?:hình\s+ảnh|ảnh)", RegexOptions.IgnoreCase))
                        rt.FromHasImage = true;

                    if (!string.IsNullOrWhiteSpace(toPart))
                    {
                        if (QuestionBankCandidateLoader.TryResolveExplicitLevel(toPart, out var toLvl))
                            rt.ToLevel = toLvl;
                        if (Regex.IsMatch(toPart, @"(?:có|kèm)\s+(?:hình\s+ảnh|ảnh)", RegexOptions.IgnoreCase))
                            rt.ToImagePreference = ImagePreference.OnlyImage;
                        else if (Regex.IsMatch(toPart, @"không\s+(?:có\s+)?(?:hình\s+ảnh|ảnh)", RegexOptions.IgnoreCase))
                            rt.ToImagePreference = ImagePreference.ExcludeImage;

                        var toCats = ConstraintSignalExtractor.FindCategoriesInOrder(toPart, allowedCategories);
                        if (toCats.Count == 1)
                            rt.ToCategory = ExamPlanValidator.MapCategoryToAllowed(toCats[0].Category, allowedCategories) ?? toCats[0].Category;

                        var toSignals = ConstraintSignalExtractor.Extract(toPart, allowedCategories);
                        if (toSignals.Keywords.Count > 0)
                        {
                            rt.ToKeywords = toSignals.Keywords;
                            rt.ToKeywordMatchMode = toSignals.KeywordMatchMode ?? KeywordMatchMode.Prefer;
                        }
                    }

                    if (rt.QuestionIndexes.Count > 0 || rt.Count.HasValue || rt.FromLevel != null || rt.FromHasImage.HasValue || rt.ToLevel != null || rt.ToImagePreference != ImagePreference.Any)
                    {
                        if (rt.QuestionIndexes.Count == 0 && !rt.Count.HasValue && rt.FromLevel == null && rt.FromHasImage == null)
                            rt.ReplaceAll = true;
                        mod.ReplaceTargets.Add(rt);
                        hasAny = true;
                        continue;
                    }
                }

                // 5. Thêm câu (VD "thêm 5 câu LINQ", "thêm 5 câu C# ưu tiên có hình ảnh", "thêm 2 câu C#")
                var (targetTotal, addCnt, isAdd) = ParseQuestionCountRequest(clause);
                if (isAdd || lower.Contains("thêm") || lower.Contains("bổ sung"))
                {
                    int effectiveAdd = addCnt ?? 0;
                    if (effectiveAdd > 0 || targetTotal.HasValue)
                    {
                        var addSlice = new AddSlicePlan
                        {
                            AddCount = effectiveAdd,
                            TargetTotal = targetTotal
                        };

                        var addCats = ConstraintSignalExtractor.FindCategoriesInOrder(clause, allowedCategories);
                        if (addCats.Count == 1)
                            addSlice.Category = ExamPlanValidator.MapCategoryToAllowed(addCats[0].Category, allowedCategories) ?? addCats[0].Category;

                        var addSignals = ConstraintSignalExtractor.Extract(clause, allowedCategories);
                        addSlice.ImagePreference = addSignals.ImagePreference ?? ImagePreference.Any;
                        addSlice.Keywords = addSignals.Keywords;
                        addSlice.KeywordMatchMode = addSignals.KeywordMatchMode ?? KeywordMatchMode.Prefer;
                        addSlice.KeywordOperator = addSignals.KeywordOperator ?? KeywordOperator.Or;
                        addSlice.MaximizeLevel = addSignals.MaximizeLevel;

                        if (addSignals.Keywords.Count == 0)
                        {
                            // Bắt từ khóa ngắn ngay sau "câu" như "thêm 5 câu LINQ"
                            var inlineKw = Regex.Match(clause, @"\d+\s*câu\s+([A-Za-z0-9#\+/\.\-]+)", RegexOptions.IgnoreCase);
                            if (inlineKw.Success)
                            {
                                var tok = inlineKw.Groups[1].Value.Trim();
                                bool isNoise = QuestionBankCandidateLoader.NormalizeForMatch(tok) is "hoi" or "nua" or "moi" or "vao" or "de" or "kho" or "uu" or "co" or "khong";
                                bool isCat = addCats.Any(c => QuestionBankCandidateLoader.IsCategoryMatch(c.Category, tok));
                                if (!isNoise && !isCat && !QuestionBankCandidateLoader.TryCanonicalizeLevel(tok, out _))
                                {
                                    addSlice.Keywords.Add(tok);
                                }
                            }
                        }

                        if (addSignals.ExactDistribution.Count > 0)
                            addSlice.Distribution = addSignals.ExactDistribution;
                        else if (addSlice.MaximizeLevel == null && QuestionBankCandidateLoader.TryResolveExplicitLevel(clause, out var addLvl) && effectiveAdd > 0)
                            addSlice.Distribution[addLvl] = effectiveAdd;

                        mod.AddSlices.Add(addSlice);
                        hasAny = true;
                    }
                }
            }

            return hasAny ? mod : null;
        }

        private static string BuildGroqPlannerSystemPrompt(
            BankInventoryDto inventory,
            DraftMetadataV2? openDraft,
            bool hasOpenDraftContext)
        {
            string inventorySummary = BankInventoryService.BuildInventorySummaryForPrompt(inventory);
            string knownCats = inventory.Categories.Count > 0
                ? string.Join(", ", inventory.Categories.Select(c => $"\"{c.Category}\""))
                : "\"Chung\"";

            string draftSummary = "NONE";
            if (hasOpenDraftContext && openDraft != null)
            {
                string dist = QuestionBankCandidateLoader.BuildDistributionSummary(openDraft.LevelDistribution);
                string cats = openDraft.Categories.Count > 0 ? string.Join(", ", openDraft.Categories) : openDraft.Category;
                draftSummary = $"Title=\"{openDraft.Title}\", Categories=[{cats}], Total={openDraft.Questions.Count}, Distribution=({dist}), Images={openDraft.ImageQuestionCount}, TimeLimit={openDraft.TimeLimit}m";
            }

            return $@"You are the 'QuizChat AI Exam Planner' whose ONLY task is creating/editing exams and checking Question Bank inventory.
CURRENT QUESTION BANK INVENTORY: {inventorySummary}
KNOWN CATEGORIES IN QUESTION BANK: [{knownCats}]
CURRENT OPEN DRAFT: {draftSummary}

STRICT RULES:
1. CRITICAL RULE: You MUST NEVER invent, fabricate, or write exam questions. Do NOT include any ""questions"" or ""questionIds"" array in your JSON output.
2. SOLE PURPOSE: Your ONLY task is creating/editing exams (or answering Question Bank inventory counts). For ANY off-topic request (general chat, greetings, weather, coding Q&A, trivia), respond ONLY with {{""intent"":""OutOfScope""}}.
3. ALWAYS respond with raw valid JSON ONLY (no markdown, no ```json fence, no commentary).
4. ALL numeric fields MUST be JSON numbers (e.g., 20), NEVER strings (""20"").
5. Valid levels: ""Sơ cấp"", ""Trung cấp"", ""Cao cấp"".
6. Valid enums:
   - intent: ""CreateExam"" | ""ModifyDraft"" | ""CheckInventory"" | ""OutOfScope""
   - fillPolicy / crossCategoryFillPolicy / minImageFillPolicy: ""Strict"" | ""Flexible""
   - imagePreference: ""Any"" | ""PreferImage"" | ""OnlyImage"" | ""ExcludeImage""
   - keywordMatchMode: ""Prefer"" | ""Strict""
   - keywordOperator: ""Or"" | ""And""
   - reorderMode: ""None"" | ""EasyToHard"" | ""HardToEasy"" | ""Random""
7. NUANCE RULES:
   - REQUIRED SUBJECT/CATEGORY RULE: The user MUST explicitly specify a subject/category (or explicitly ask for a composite/all-subjects exam such as ""đề tổng hợp"", ""tổng hợp các môn"", ""trộn tất cả""). If the user does NOT name any subject or topic (for example: ""tạo đề thi 10 câu"", ""soạn đề 15 câu trung cấp 30 phút""), you MUST return ""categorySlices"": [] and ""isAllCategoriesComposite"": false. NEVER guess, infer, or default to any category from KNOWN CATEGORIES IN QUESTION BANK (such as ""C#"").
   - UNKNOWN SUBJECT/CATEGORY RULE: If the user explicitly names a subject or topic that is NOT in KNOWN CATEGORIES IN QUESTION BANK (for example: ""tạo đề thi Văn học 10 câu"", ""tạo đề về Lịch sử 15 câu"", ""tạo đề Rust 10 câu""), you MUST return intent=""CreateExam"" with categorySlices=[{{""category"":""<that_exact_subject_or_topic>"",""targetCount"":...}}]. NEVER map an unrelated subject/topic to a category in KNOWN CATEGORIES IN QUESTION BANK (such as ""C#""), NEVER return ""OutOfScope"", and NEVER return empty categorySlices when a subject/topic was named.
   - ""nhiều [mức] nhất có thể"" / ""ưu tiên [mức]"" -> maximizeLevel=""[mức]"", fillPolicy=""Flexible"".
   - If the user does NOT specify any difficulty level (Sơ cấp/Trung cấp/Cao cấp), keep exactDistribution={{}} and maximizeLevel=null (NEVER guess or default to ""Trung cấp"" or any other level).
   - ""10 câu trong đó có 9 câu cao cấp"" -> totalCount=10, exactDistribution={{""Cao cấp"":9}}, fillPolicy=""Strict"" (the remaining 1 slot auto-fills).
   - ""ít nhất X câu ảnh"" / ""tối thiểu X câu ảnh"" -> minImageCount=X, minImageFillPolicy=""Strict"".
   - ""trong đó có X câu ảnh"" / ""khoảng X câu ảnh"" -> minImageCount=X, minImageFillPolicy=""Flexible"".
   - ""chỉ lấy câu có hình ảnh"" -> imagePreference=""OnlyImage"".
   - ""ưu tiên câu có hình ảnh"" -> imagePreference=""PreferImage"".
   - ""không lấy câu có ảnh"" -> imagePreference=""ExcludeImage"".
   - Multi-category with explicit counts (""10 câu C# và 10 câu SQL"") -> crossCategoryFillPolicy=""Strict"".
   - Multi-category without explicit counts (""15 câu kết hợp C# và SQL"") -> split stably (first gets ceil) and crossCategoryFillPolicy=""Flexible"".

JSON SCHEMAS:
For CreateExam:
{{
  ""intent"": ""CreateExam"",
  ""totalCount"": 20,
  ""timeLimitMinutes"": null,
  ""crossCategoryFillPolicy"": ""Strict"",
  ""isAllCategoriesComposite"": false,
  ""categorySlices"": [
    {{
      ""category"": ""<explicitly_requested_category>"",
      ""targetCount"": 20,
      ""isExplicitCategoryCount"": false,
      ""exactDistribution"": {{}},
      ""maximizeLevel"": null,
      ""fillPolicy"": ""Strict"",
      ""keywords"": [],
      ""keywordMatchMode"": ""Prefer"",
      ""keywordOperator"": ""Or"",
      ""imagePreference"": ""Any"",
      ""minImageCount"": null,
      ""minImageFillPolicy"": ""Strict""
    }}
  ],
  ""globalConstraints"": null
}}

For ModifyDraft:
{{
  ""intent"": ""ModifyDraft"",
  ""modificationPlan"": {{
    ""newTimeLimitMinutes"": null,
    ""deltaTimeMinutes"": null,
    ""isDeleteAll"": false,
    ""deleteIndexes"": [],
    ""deleteByLevel"": null,
    ""deleteCount"": null,
    ""deleteKeywords"": [],
    ""targetTotalAfterDelete"": null,
    ""deleteFromEnd"": false,
    ""deleteFromStart"": false,
    ""replaceTargets"": [],
    ""addSlices"": [],
    ""reorderMode"": ""None""
  }}
}}

For CheckInventory:
{{
  ""intent"": ""CheckInventory"",
  ""inventoryPlan"": {{ ""category"": null, ""level"": null, ""hasImageOnly"": null, ""keywords"": [] }}
}}

For OutOfScope:
{{ ""intent"": ""OutOfScope"" }}";
        }

        public static List<int> ParseRequestedQuestionIndexes(string message)
        {
            var result = new List<int>();
            if (string.IsNullOrWhiteSpace(message)) return result;

            var regex = new Regex(@"câu(?:\s+hỏi)?(?:\s+(?:số|thứ))?\s+(\d+(?:\s*(?:,|và|and|&)\s*\d+)*)", RegexOptions.IgnoreCase);
            foreach (Match match in regex.Matches(message))
            {
                foreach (Match num in Regex.Matches(match.Groups[1].Value, @"\d+"))
                {
                    if (int.TryParse(num.Value, out var idx) && idx > 0)
                        result.Add(idx);
                }
            }

            if (result.Count == 0)
            {
                regex = new Regex(@"question\s+(\d+(?:\s*(?:,|and|&)\s*\d+)*)", RegexOptions.IgnoreCase);
                foreach (Match match in regex.Matches(message))
                {
                    foreach (Match num in Regex.Matches(match.Groups[1].Value, @"\d+"))
                    {
                        if (int.TryParse(num.Value, out var idx) && idx > 0)
                            result.Add(idx);
                    }
                }
            }

            if (result.Count == 0)
            {
                regex = new Regex(@"\b[qQ]\s*(\d+)\b");
                foreach (Match match in regex.Matches(message))
                {
                    if (int.TryParse(match.Groups[1].Value, out var idx) && idx > 0)
                        result.Add(idx);
                }
            }

            return result.Distinct().ToList();
        }

        public sealed class ParsedDeleteRequest
        {
            public bool IsDeleteRequest { get; init; }
            public bool IsDeleteAll { get; init; }
            public int? DeleteCount { get; init; }
            public int? TargetTotal { get; init; }
            public bool DeleteFromEnd { get; init; }
            public bool DeleteFromStart { get; init; }
        }

        public static ParsedDeleteRequest ParseQuestionDeleteRequest(string? message)
        {
            if (string.IsNullOrWhiteSpace(message))
                return new ParsedDeleteRequest();

            string normalized = message.Trim().Normalize(NormalizationForm.FormC);

            bool isDeleteAll = Regex.IsMatch(
                normalized,
                @"(?<![\p{L}\d])(?:(?:xóa|xoá|bỏ|gỡ|loại(?:\s+bỏ)?)\s+(?:hết|tất\s+cả|toàn\s+bộ)|(?:delete|remove)\s+all)(?![\p{L}\d])",
                RegexOptions.IgnoreCase);
            if (isDeleteAll)
            {
                return new ParsedDeleteRequest { IsDeleteRequest = true, IsDeleteAll = true };
            }

            bool hasDeleteVerb = Regex.IsMatch(
                normalized,
                @"(?<![\p{L}\d])(?:xóa|xoá|gỡ(?:\s+bỏ)?|loại\s+bỏ|delete|remove)(?![\p{L}\d])",
                RegexOptions.IgnoreCase);

            bool hasDropPhrase = Regex.IsMatch(
                normalized,
                @"(?<![\p{L}\d])bỏ\s+(?:bớt|đi|ra|câu|\d+)(?![\p{L}\d])",
                RegexOptions.IgnoreCase);

            bool hasShrinkCountPhrase = Regex.IsMatch(
                normalized,
                @"(?<![\p{L}\d])(?:(?:giảm|rút(?:\s+gọn)?|cắt(?:\s+bớt)?|bớt)\s+(?:bớt\s+)?\d+\s*(?:câu|cau|câu\s+hỏi|questions?)|bớt\s+(?:đi\s+)?(?:1\s+)?câu)(?![\p{L}\d])",
                RegexOptions.IgnoreCase);

            var targetRangeMatch = Regex.Match(
                normalized,
                @"từ\s+\d+\s*(?:câu|cau|câu\s+hỏi|questions?)?\s*(?:giảm\s+)?(?:xuống|còn|về|xuống\s+còn)\s*(\d+)\s*(?:câu|cau|câu\s+hỏi|questions?)?",
                RegexOptions.IgnoreCase);

            var targetReduceMatch = Regex.Match(
                normalized,
                @"(?<![\p{L}\d])(?:(?:giảm|rút(?:\s+gọn)?|xuống)\s*(?:bớt\s+)?(?:xuống\s+còn|xuống|còn|về)|chỉ\s+(?:lấy|giữ|còn))\s*(\d+)\s*(?:câu|cau|câu\s+hỏi|questions?)(?![\p{L}\d])",
                RegexOptions.IgnoreCase);

            bool isDeleteRequest = hasDeleteVerb || hasDropPhrase || hasShrinkCountPhrase || targetRangeMatch.Success || targetReduceMatch.Success;
            if (!isDeleteRequest)
                return new ParsedDeleteRequest();

            bool deleteFromEnd = Regex.IsMatch(
                normalized,
                @"(?<![\p{L}\d])(?:cuối(?:\s+cùng)?|mới\s+thêm|vừa\s+thêm|mới\s+nhất|vừa\s+rồi|last)(?![\p{L}\d])",
                RegexOptions.IgnoreCase);

            bool deleteFromStart = Regex.IsMatch(
                normalized,
                @"(?<![\p{L}\d])(?:đầu(?:\s+tiên)?|first)(?![\p{L}\d])",
                RegexOptions.IgnoreCase);

            int? targetTotal = null;
            if (targetRangeMatch.Success && int.TryParse(targetRangeMatch.Groups[1].Value, out int rangeTarget) && rangeTarget > 0)
                targetTotal = rangeTarget;
            else if (targetReduceMatch.Success && int.TryParse(targetReduceMatch.Groups[1].Value, out int reduceTarget) && reduceTarget > 0)
                targetTotal = reduceTarget;

            int? deleteCount = null;
            if (!targetTotal.HasValue)
            {
                var countAfterVerbMatch = Regex.Match(
                    normalized,
                    @"(?<![\p{L}\d])(?:xóa|xoá|bỏ|gỡ|cắt|bớt|giảm|loại(?:\s+bỏ)?|delete|remove)\s+(?:bớt\s+|đi\s+|ra\s+)?(\d+)(?!\d)(?!\s*(?:phút|phut|p(?![\p{L}\d])|mins?|minutes?|giờ|gio|tiếng|tieng|h(?![\p{L}\d])|điểm|diem))\s*(?:câu|cau|câu\s+hỏi|questions?)?(?![\p{L}\d])",
                    RegexOptions.IgnoreCase);
                if (countAfterVerbMatch.Success && int.TryParse(countAfterVerbMatch.Groups[1].Value, out int cnt1) && cnt1 > 0)
                {
                    deleteCount = cnt1;
                }
                else
                {
                    var countBeforePositionMatch = Regex.Match(
                        normalized,
                        @"(\d+)\s*(?:câu|cau|câu\s+hỏi|questions?)\s*(?:cuối|đầu|bất\s+kỳ|nào\s+đó|mới\s+thêm|vừa\s+thêm|last|first)",
                        RegexOptions.IgnoreCase);
                    if (countBeforePositionMatch.Success && int.TryParse(countBeforePositionMatch.Groups[1].Value, out int cnt2) && cnt2 > 0)
                    {
                        deleteCount = cnt2;
                    }
                }
            }

            return new ParsedDeleteRequest
            {
                IsDeleteRequest = true,
                DeleteCount = deleteCount,
                TargetTotal = targetTotal,
                DeleteFromEnd = deleteFromEnd,
                DeleteFromStart = deleteFromStart
            };
        }

        public static (int? TargetTotal, int? AdditionalCount, bool IsIncreaseRequest) ParseQuestionCountRequest(string message)
        {
            var lower = (message ?? string.Empty).ToLowerInvariant();

            var rangeMatch = Regex.Match(
                lower,
                @"từ\s+(\d+)\s*(?:câu|cau|câu hỏi|question|questions)?\s*(?:lên|đến|thành|tới)\s+(\d+)(?!\d)(?!\s*(?:phút|phut|p(?![\p{L}\d])|mins?|minutes?|giờ|gio|tiếng|tieng|h(?![\p{L}\d])|điểm|diem))\s*(?:câu|cau|câu hỏi|question|questions)?(?![\p{L}\d])",
                RegexOptions.IgnoreCase);
            if (rangeMatch.Success && int.TryParse(rangeMatch.Groups[2].Value, out var rangeTarget) && rangeTarget > 0)
            {
                return (rangeTarget, null, true);
            }

            var additionalMatch = Regex.Match(
                lower,
                @"(?:thêm|bổ sung|cộng thêm)\s+(\d+)(?!\d)(?!\s*(?:phút|phut|p(?![\p{L}\d])|mins?|minutes?|giờ|gio|tiếng|tieng|h(?![\p{L}\d])|điểm|diem))\s*(?:câu|cau|câu hỏi|question|questions)?(?![\p{L}\d])",
                RegexOptions.IgnoreCase);
            if (additionalMatch.Success && int.TryParse(additionalMatch.Groups[1].Value, out var additionalCount) && additionalCount > 0)
            {
                return (null, additionalCount, true);
            }

            var increaseMatch = Regex.Match(
                lower,
                @"(?:tăng|nâng|mở rộng)\s+(?:lên|đến|thành)?\s*(\d+)(?!\d)(?!\s*(?:phút|phut|p(?![\p{L}\d])|mins?|minutes?|giờ|gio|tiếng|tieng|h(?![\p{L}\d])|điểm|diem))\s*(?:câu|cau|câu hỏi|question|questions)?(?![\p{L}\d])",
                RegexOptions.IgnoreCase);
            if (increaseMatch.Success && int.TryParse(increaseMatch.Groups[1].Value, out var increaseTarget) && increaseTarget > 0)
            {
                return (increaseTarget, null, true);
            }

            return (null, null, false);
        }
    }
}
