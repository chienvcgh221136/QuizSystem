using System;
using QuizApi.Models;

namespace QuizApi.Services
{
    public static class ExamTimingHelper
    {
        public const int SubmitGracePeriodSeconds = 60;

        /// <summary>
        /// Tính thời điểm kết thúc làm bài thực tế (EffectiveEndTime) dùng chung cho Controller và Worker.
        /// 1. Nếu ExamResult.EffectiveDeadline có giá trị -> dùng trực tiếp.
        /// 2. Ngược lại (lượt cũ) -> dùng StartTime + (TimeLimitMinutes ?? exam?.TimeLimit).
        /// </summary>
        public static bool TryGetEffectiveEndTime(
            ExamResult result,
            Exam? exam,
            out DateTime effectiveEndTime)
        {
            effectiveEndTime = default;
            if (result == null)
            {
                return false;
            }

            if (result.EffectiveDeadline.HasValue)
            {
                effectiveEndTime = DateTime.SpecifyKind(result.EffectiveDeadline.Value, DateTimeKind.Unspecified);
                return true;
            }

            if (!result.StartTime.HasValue)
            {
                return false;
            }

            int? minutes = result.TimeLimitMinutes ?? exam?.TimeLimit;
            if (!minutes.HasValue || minutes.Value <= 0)
            {
                return false;
            }

            var startTime = DateTime.SpecifyKind(result.StartTime.Value, DateTimeKind.Unspecified);
            long limitTicks = (long)minutes.Value * TimeSpan.TicksPerMinute;
            if (limitTicks > DateTime.MaxValue.Ticks - startTime.Ticks)
            {
                return false;
            }

            try
            {
                effectiveEndTime = startTime.AddTicks(limitTicks);
                return true;
            }
            catch (ArgumentOutOfRangeException)
            {
                return false;
            }
        }

        public static bool TryGetEffectiveEndAndGraceTime(
            ExamResult result,
            Exam? exam,
            out DateTime effectiveEndTime,
            out DateTime graceEndTime)
        {
            graceEndTime = default;
            if (!TryGetEffectiveEndTime(result, exam, out effectiveEndTime))
            {
                return false;
            }

            long graceTicks = (long)SubmitGracePeriodSeconds * TimeSpan.TicksPerSecond;
            if (graceTicks > DateTime.MaxValue.Ticks - effectiveEndTime.Ticks)
            {
                return false;
            }

            try
            {
                graceEndTime = effectiveEndTime.AddTicks(graceTicks);
                return true;
            }
            catch (ArgumentOutOfRangeException)
            {
                return false;
            }
        }

        public static int CalculateRemainingSeconds(ExamResult result, Exam? exam, DateTime serverNow)
        {
            if (!TryGetEffectiveEndTime(result, exam, out var effectiveEndTime))
            {
                return 0;
            }

            return (int)Math.Max(0, Math.Floor((effectiveEndTime - serverNow).TotalSeconds));
        }
    }
}
