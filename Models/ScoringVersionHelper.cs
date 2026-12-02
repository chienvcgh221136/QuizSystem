using System;

namespace QuizApi.Models
{
    public readonly record struct ResolvedResultMetrics(
        double? MaxScore,
        decimal? Percentage,
        bool? Passed);

    public static class ScoringVersionHelper
    {
        public const string Scale10V1 = "SCALE10_V1";
        public const string Scale10Retroactive = "SCALE10_RETROACTIVE";
        public const string Scale10RetroactiveApproved = "SCALE10_RETROACTIVE_APPROVED";
        public const string Legacy = "LEGACY";

        public const decimal Scale10MaxScore = 10m;
        public const decimal PassPercentageThreshold = 50m;

        // Dùng mảng hằng số để EF Core dịch trực tiếp thành SQL IN (...)
        public static readonly string[] Scale10Versions =
        {
            Scale10V1,
            Scale10Retroactive,
            Scale10RetroactiveApproved
        };

        public static bool IsScale10(string? scoringVersion)
        {
            if (string.IsNullOrEmpty(scoringVersion))
                return false;

            return string.Equals(scoringVersion, Scale10V1, StringComparison.Ordinal)
                || string.Equals(scoringVersion, Scale10Retroactive, StringComparison.Ordinal)
                || string.Equals(scoringVersion, Scale10RetroactiveApproved, StringComparison.Ordinal);
        }

        public static ResolvedResultMetrics ResolveResultMetrics(
            string? status,
            string? scoringVersion,
            double? score,
            decimal? storedPercentage,
            double? examTotalScore,
            bool legacyNullPassedWhenMissing = false)
        {
            bool isCompleted = status == "Submitted" || status == "Expired";

            if (IsScale10(scoringVersion))
            {
                double maxScore = (double)Scale10MaxScore;
                decimal? percentage = storedPercentage;
                bool? passed = percentage.HasValue
                    ? percentage.Value >= PassPercentageThreshold
                    : null;

                return new ResolvedResultMetrics(maxScore, percentage, passed);
            }

            decimal? legacyPercentage = storedPercentage.HasValue
                ? storedPercentage.Value
                : isCompleted && score.HasValue && examTotalScore.HasValue && examTotalScore.Value > 0
                    ? Math.Round((decimal)(score.Value / examTotalScore.Value * 100.0), 2, MidpointRounding.AwayFromZero)
                    : null;

            bool? legacyPassed = legacyNullPassedWhenMissing
                ? (legacyPercentage.HasValue ? legacyPercentage.Value >= PassPercentageThreshold : null)
                : (isCompleted && legacyPercentage.HasValue && legacyPercentage.Value >= PassPercentageThreshold);

            return new ResolvedResultMetrics(examTotalScore, legacyPercentage, legacyPassed);
        }
    }
}
