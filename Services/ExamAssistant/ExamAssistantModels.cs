using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using QuizApi.Models;

namespace QuizApi.Services.ExamAssistant
{
    public enum AssistantIntent
    {
        CreateExam,
        ModifyDraft,
        CheckInventory,
        OutOfScope
    }

    public enum FillPolicy
    {
        Strict,
        Flexible
    }

    public enum ImagePreference
    {
        Any,
        PreferImage,
        OnlyImage,
        ExcludeImage
    }

    public enum KeywordMatchMode
    {
        Prefer,
        Strict
    }

    public enum KeywordOperator
    {
        Or,
        And
    }

    public enum ReorderMode
    {
        None,
        EasyToHard,
        HardToEasy,
        Random
    }

    public sealed class CategorySlicePlan
    {
        public string Category { get; set; } = string.Empty;
        public int TargetCount { get; set; }
        public bool IsExplicitCategoryCount { get; set; }
        public Dictionary<string, int> ExactDistribution { get; set; } = new(StringComparer.Ordinal);
        public string? MaximizeLevel { get; set; }
        public FillPolicy FillPolicy { get; set; } = FillPolicy.Strict;
        public List<string> Keywords { get; set; } = new();
        public KeywordMatchMode KeywordMatchMode { get; set; } = KeywordMatchMode.Prefer;
        public KeywordOperator KeywordOperator { get; set; } = KeywordOperator.Or;
        public ImagePreference ImagePreference { get; set; } = ImagePreference.Any;
        public int? MinImageCount { get; set; }
        public FillPolicy MinImageFillPolicy { get; set; } = FillPolicy.Strict;
        public bool IsExplicitMinImagePolicy { get; set; }
        public List<KeywordSubSlicePlan> KeywordSubSlices { get; set; } = new();
    }

    public sealed class KeywordSubSlicePlan
    {
        public string Keyword { get; set; } = string.Empty;
        public int TargetCount { get; set; }
        public KeywordMatchMode MatchMode { get; set; } = KeywordMatchMode.Prefer;
    }

    public sealed class GlobalConstraintsPlan
    {
        public Dictionary<string, int> GlobalExactDistribution { get; set; } = new(StringComparer.Ordinal);
        public string? GlobalMaximizeLevel { get; set; }
        public FillPolicy GlobalFillPolicy { get; set; } = FillPolicy.Strict;
        public ImagePreference GlobalImagePreference { get; set; } = ImagePreference.Any;
        public int? GlobalMinImageCount { get; set; }
        public FillPolicy GlobalMinImageFillPolicy { get; set; } = FillPolicy.Strict;
    }

    public sealed class ExamCreationPlan
    {
        public List<CategorySlicePlan> CategorySlices { get; set; } = new();
        public FillPolicy CrossCategoryFillPolicy { get; set; } = FillPolicy.Strict;
        public GlobalConstraintsPlan? GlobalConstraints { get; set; }
        public int TotalCount { get; set; } = 10;
        public int? TimeLimitMinutes { get; set; }
        public int? SelectionSeed { get; set; }
        public bool IsAllCategoriesComposite { get; set; }
        public bool MissingCategory { get; set; }
        public string? UnknownRequestedCategory { get; set; }
    }

    public sealed class ReplaceTargetPlan
    {
        public List<int> QuestionIndexes { get; set; } = new();
        public string? FromLevel { get; set; }
        public List<string> FromKeywords { get; set; } = new();
        public bool? FromHasImage { get; set; }
        public string? FromCategory { get; set; }
        public int? Count { get; set; }
        public bool SelectFromEnd { get; set; }
        public bool ReplaceAll { get; set; }
        public string? ToCategory { get; set; }
        public string? ToLevel { get; set; }
        public List<string> ToKeywords { get; set; } = new();
        public KeywordMatchMode ToKeywordMatchMode { get; set; } = KeywordMatchMode.Prefer;
        public KeywordOperator ToKeywordOperator { get; set; } = KeywordOperator.Or;
        public ImagePreference ToImagePreference { get; set; } = ImagePreference.Any;
        public FillPolicy FillPolicy { get; set; } = FillPolicy.Strict;
    }

    public sealed class AddSlicePlan
    {
        public string? Category { get; set; }
        public int AddCount { get; set; }
        public int? TargetTotal { get; set; }
        public Dictionary<string, int> Distribution { get; set; } = new(StringComparer.Ordinal);
        public string? MaximizeLevel { get; set; }
        public List<string> Keywords { get; set; } = new();
        public KeywordMatchMode KeywordMatchMode { get; set; } = KeywordMatchMode.Prefer;
        public KeywordOperator KeywordOperator { get; set; } = KeywordOperator.Or;
        public ImagePreference ImagePreference { get; set; } = ImagePreference.Any;
        public FillPolicy FillPolicy { get; set; } = FillPolicy.Strict;
    }

    public sealed class ExamModificationPlan
    {
        public int? NewTimeLimitMinutes { get; set; }
        public int? DeltaTimeMinutes { get; set; }
        public bool IsDeleteAll { get; set; }
        public List<int> DeleteIndexes { get; set; } = new();
        public string? DeleteByLevel { get; set; }
        public int? DeleteCount { get; set; }
        public List<string> DeleteKeywords { get; set; } = new();
        public int? TargetTotalAfterDelete { get; set; }
        public bool DeleteFromEnd { get; set; }
        public bool DeleteFromStart { get; set; }
        public List<ReplaceTargetPlan> ReplaceTargets { get; set; } = new();
        public List<AddSlicePlan> AddSlices { get; set; } = new();
        public ReorderMode ReorderMode { get; set; } = ReorderMode.None;
        public int? SelectionSeed { get; set; }
    }

    public sealed class CheckInventoryPlan
    {
        public string? Category { get; set; }
        public string? Level { get; set; }
        public bool? HasImageOnly { get; set; }
        public List<string> Keywords { get; set; } = new();
    }

    public sealed class RoutedIntentResult
    {
        public AssistantIntent Intent { get; set; } = AssistantIntent.OutOfScope;
        public bool UsedFastPath { get; set; }
        public bool UsedGroq { get; set; }
        public bool UsedLocalFallback { get; set; }
        public bool ServiceUnavailable { get; set; }
        public bool PayloadTooLarge { get; set; }
        public bool RateLimited { get; set; }
        public int? RetryAfterSeconds { get; set; }
        public string? RefusalMessage { get; set; }
        public ExamCreationPlan? CreationPlan { get; set; }
        public ExamModificationPlan? ModificationPlan { get; set; }
        public CheckInventoryPlan? InventoryPlan { get; set; }
        public ConstraintSignalSet? ExtractedSignals { get; set; }
    }

    public sealed class ConstraintSignalSet
    {
        public int? TotalCount { get; set; }
        public int? TimeLimitMinutes { get; set; }
        public bool HasInvalidTimeLimit { get; set; }
        public List<(string Category, int? Count)> CategorySlices { get; set; } = new();
        public Dictionary<string, int> ExactDistribution { get; set; } = new(StringComparer.Ordinal);
        public string? MaximizeLevel { get; set; }
        public string? ExplicitSingleLevel { get; set; }
        public bool HasAnyLevelConstraint =>
            ExactDistribution.Count > 0 ||
            !string.IsNullOrWhiteSpace(MaximizeLevel) ||
            !string.IsNullOrWhiteSpace(ExplicitSingleLevel);
        public bool HasSoftFillCue { get; set; }
        public bool HasStrictCue { get; set; }
        public FillPolicy? ExpectedFillPolicy { get; set; }
        public ImagePreference? ImagePreference { get; set; }
        public int? MinImageCount { get; set; }
        public FillPolicy? MinImageFillPolicy { get; set; }
        public List<string> Keywords { get; set; } = new();
        public KeywordOperator? KeywordOperator { get; set; }
        public KeywordMatchMode? KeywordMatchMode { get; set; }
        public FillPolicy? CrossCategoryFillPolicy { get; set; }
        public bool HasUnsupportedComplexConstraint { get; set; }
        public string? UnsupportedConstraintDetail { get; set; }
        public bool IsAllCategoriesComposite { get; set; }
    }

    public sealed class PlanValidationResult
    {
        public bool IsValid { get; set; }
        public int FailedLayer { get; set; } // 0 = none, 1 = Schema, 2 = BusinessRule, 3 = SourceConsistency, 4 = Feasibility
        public string? ErrorMessage { get; set; }
        public List<string> Errors { get; set; } = new();
        public SlotAllocationResult? FeasibilityResult { get; set; }
    }

    public sealed class BankQuestionCandidate
    {
        public required QuestionBank Entity { get; init; }
        public int QuestionId => Entity.QuestionId;
        public required string CanonicalCategory { get; init; }
        public required string CanonicalLevel { get; init; }
        public required string CorrectOption { get; init; }
        public bool HasImage { get; init; }
        public string ImageIdentity { get; init; } = string.Empty;
        public required string Fingerprint { get; init; }
        public required string OptionSig { get; init; }
        public string NormalizedContent { get; init; } = string.Empty;
        public string NormalizedExtraText { get; init; } = string.Empty;
    }

    public sealed class ShortfallReasonDto
    {
        [JsonPropertyName("criterion")]
        public string Criterion { get; set; } = string.Empty;

        [JsonPropertyName("requested")]
        public int Requested { get; set; }

        [JsonPropertyName("matched")]
        public int Matched { get; set; }

        [JsonPropertyName("autoFilled")]
        public int AutoFilled { get; set; }

        [JsonPropertyName("reason")]
        public string Reason { get; set; } = string.Empty;
    }

    public sealed class FillSummaryDto
    {
        [JsonPropertyName("requestedTotal")]
        public int RequestedTotal { get; set; }

        [JsonPropertyName("actualTotal")]
        public int ActualTotal { get; set; }

        [JsonPropertyName("autoFilledCount")]
        public int AutoFilledCount { get; set; }

        [JsonPropertyName("reusedFromPriorCount")]
        public int ReusedFromPriorCount { get; set; }

        [JsonPropertyName("byLevel")]
        public Dictionary<string, int> ByLevel { get; set; } = new(StringComparer.Ordinal);

        [JsonPropertyName("byCategory")]
        public Dictionary<string, int> ByCategory { get; set; } = new(StringComparer.Ordinal);

        [JsonPropertyName("withImageCount")]
        public int WithImageCount { get; set; }

        [JsonPropertyName("withoutImageCount")]
        public int WithoutImageCount { get; set; }

        [JsonPropertyName("keywordMatchedCount")]
        public int KeywordMatchedCount { get; set; }

        [JsonPropertyName("shortfallReasons")]
        public List<ShortfallReasonDto> ShortfallReasons { get; set; } = new();

        [JsonPropertyName("selectionSeed")]
        public int SelectionSeed { get; set; }

        [JsonPropertyName("notes")]
        public List<string> Notes { get; set; } = new();
    }

    public sealed class CategoryInventoryDto
    {
        [JsonPropertyName("category")]
        public string Category { get; set; } = string.Empty;

        [JsonPropertyName("total")]
        public int Total { get; set; }

        [JsonPropertyName("withImages")]
        public int WithImages { get; set; }

        [JsonPropertyName("byLevel")]
        public Dictionary<string, int> ByLevel { get; set; } = new(StringComparer.Ordinal);

        [JsonPropertyName("byLevelWithImages")]
        public Dictionary<string, int> ByLevelWithImages { get; set; } = new(StringComparer.Ordinal);

        [JsonPropertyName("duplicateCount")]
        public int DuplicateCount { get; set; }
    }

    public sealed class BankInventoryDto
    {
        [JsonPropertyName("totalValidQuestions")]
        public int TotalValidQuestions { get; set; }

        [JsonPropertyName("totalWithImages")]
        public int TotalWithImages { get; set; }

        [JsonPropertyName("totalDuplicateQuestions")]
        public int TotalDuplicateQuestions { get; set; }

        [JsonPropertyName("categories")]
        public List<CategoryInventoryDto> Categories { get; set; } = new();
    }

    public sealed class SuggestedActionDto
    {
        [JsonPropertyName("label")]
        public string Label { get; set; } = string.Empty;

        [JsonPropertyName("actionType")]
        public string ActionType { get; set; } = "send_prompt"; // send_prompt | open_inventory | restore_latest_draft | sync_draft | start_new_draft

        [JsonPropertyName("prompt")]
        public string? Prompt { get; set; }

        [JsonPropertyName("category")]
        public string? Category { get; set; }

        [JsonPropertyName("variant")]
        public string Variant { get; set; } = "secondary"; // primary | secondary
    }

    public sealed class BucketAllocation
    {
        public string Category { get; set; } = string.Empty;
        public string Level { get; set; } = string.Empty;
        public bool HasImage { get; set; }
        public int Tier { get; set; } // 1 = unused, 2 = reused
        public int Count { get; set; }
        public int SliceIndex { get; set; }
    }

    public sealed class SliceShortfallDetail
    {
        public string Category { get; set; } = string.Empty;
        public string Criterion { get; set; } = string.Empty;
        public int Requested { get; set; }
        public int Available { get; set; }
        public int Missing => Math.Max(0, Requested - Available);
        public string Message { get; set; } = string.Empty;
    }

    public sealed class SlotAllocationResult
    {
        public bool IsFeasible { get; set; }
        public List<BucketAllocation> Allocations { get; set; } = new();
        public List<SliceShortfallDetail> Failures { get; set; } = new();
        public List<ShortfallReasonDto> SoftAdjustments { get; set; } = new();
        public int AutoFilledCount { get; set; }
        public int ReusedFromPriorCount { get; set; }
        public Dictionary<string, int> EffectiveSliceTotals { get; set; } = new(StringComparer.Ordinal);
        public string? FailureMessage { get; set; }
    }

    public sealed class SelectionOutcome
    {
        public bool Success { get; set; }
        public List<BankQuestionCandidate> Selected { get; set; } = new();
        public FillSummaryDto FillSummary { get; set; } = new();
        public string? Warning { get; set; }
        public string? FailureMessage { get; set; }
        public List<SliceShortfallDetail> Failures { get; set; } = new();
        public BankInventoryDto? RelevantInventory { get; set; }
        public List<SuggestedActionDto> SuggestedActions { get; set; } = new();
    }

    public sealed class ClientDraftOverrides
    {
        public string? Title { get; set; }
        public string? Description { get; set; }
        public string? Category { get; set; }
        public string? Level { get; set; }
        public int? TimeLimit { get; set; }
    }

    public sealed class DraftQuestionItem
    {
        [JsonPropertyName("id")]
        public int? Id { get; set; }

        [JsonPropertyName("text")]
        public string Text { get; set; } = string.Empty;

        [JsonPropertyName("type")]
        public string Type { get; set; } = "Multiple Choice";

        [JsonPropertyName("level")]
        public string Level { get; set; } = "Trung cấp";

        [JsonPropertyName("category")]
        public string? Category { get; set; }

        [JsonPropertyName("options")]
        public List<string> Options { get; set; } = new();

        [JsonPropertyName("answer")]
        public string Answer { get; set; } = "A";

        [JsonPropertyName("imageUrl")]
        public string? ImageUrl { get; set; }

        [JsonPropertyName("bankStatus")]
        public string? BankStatus { get; set; }
    }

    public sealed class DraftMetadataV2
    {
        [JsonPropertyName("schemaVersion")]
        public int SchemaVersion { get; set; } = 2;

        [JsonPropertyName("draftId")]
        public string DraftId { get; set; } = string.Empty;

        [JsonPropertyName("revision")]
        public int Revision { get; set; } = 1;

        [JsonPropertyName("linkedExamId")]
        public int? LinkedExamId { get; set; }

        [JsonPropertyName("intent")]
        public string Intent { get; set; } = "create_exam";

        [JsonPropertyName("title")]
        public string Title { get; set; } = string.Empty;

        [JsonPropertyName("description")]
        public string? Description { get; set; }

        [JsonPropertyName("category")]
        public string Category { get; set; } = string.Empty;

        [JsonPropertyName("categories")]
        public List<string> Categories { get; set; } = new();

        [JsonPropertyName("level")]
        public string Level { get; set; } = "Trung cấp";

        [JsonPropertyName("levelDistribution")]
        public Dictionary<string, int> LevelDistribution { get; set; } = new(StringComparer.Ordinal);

        [JsonPropertyName("imageQuestionCount")]
        public int ImageQuestionCount { get; set; }

        [JsonPropertyName("timeLimit")]
        public int TimeLimit { get; set; } = 30;

        [JsonPropertyName("totalScore")]
        public double TotalScore { get; set; } = 10.0;

        [JsonPropertyName("createdByAI")]
        public bool CreatedByAI { get; set; } = true;

        [JsonPropertyName("fromFileImport")]
        public bool FromFileImport { get; set; } = false;

        [JsonPropertyName("questions")]
        public List<DraftQuestionItem> Questions { get; set; } = new();

        [JsonPropertyName("message")]
        public string? Message { get; set; }

        [JsonPropertyName("sessionKey")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? SessionKey { get; set; }
    }

    public sealed class DraftSnapshot
    {
        public int MessageId { get; set; }
        public string Username { get; set; } = string.Empty;
        public DateTime SentAt { get; set; }
        public bool IsLegacyV1 { get; set; }
        public required DraftMetadataV2 Metadata { get; set; }
    }

    public sealed class DraftModifyResult
    {
        public bool IsConflict { get; set; }
        public bool OperationSucceeded { get; set; }
        public bool HasDraft { get; set; }
        public bool DraftUnchanged { get; set; } = true;
        public string Message { get; set; } = string.Empty;
        public string? Warning { get; set; }
        public DraftMetadataV2? UpdatedDraft { get; set; }
        public DraftMetadataV2? LatestDraftOnConflict { get; set; }
        public FillSummaryDto? FillSummary { get; set; }
        public BankInventoryDto? Inventory { get; set; }
        public List<SuggestedActionDto> SuggestedActions { get; set; } = new();
    }

    public sealed class ApproveExamRequest
    {
        public string? DraftId { get; set; }
        public int? ExpectedRevision { get; set; }
        public string? AccessMode { get; set; }
    }
}
