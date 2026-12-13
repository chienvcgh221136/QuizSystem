using System;
using System.Collections.Generic;
using System.Linq;
using QuizApi.Models;

namespace QuizApi.Services
{
    public sealed class AssignmentScheduleSummaryDto
    {
        public int AssignmentId { get; set; }
        public string? Title { get; set; }
        public DateTimeOffset? OpenAt { get; set; }
        public DateTimeOffset? DueAt { get; set; }
    }

    public sealed class AggregatedAssignmentWindow
    {
        /// <summary>
        /// "Open", "Upcoming", "Overdue", hoặc "None" (khi không có đợt giao active nào)
        /// </summary>
        public string AvailabilityStatus { get; set; } = "None";

        /// <summary>
        /// Toàn bộ các đợt đang mở (Open) tại thời điểm now, sắp xếp theo quy tắc chọn đại diện (DueAt IS NULL DESC, DueAt DESC, AssignmentId ASC)
        /// </summary>
        public List<ExamAssignment> EffectiveAssignments { get; set; } = new();

        /// <summary>
        /// Toàn bộ các đợt sắp mở (Upcoming), sắp xếp theo OpenAt ASC, AssignmentId ASC
        /// </summary>
        public List<ExamAssignment> UpcomingAssignments { get; set; } = new();

        /// <summary>
        /// Đợt đại diện được chọn theo thứ tự tất định (Section 4.5.C)
        /// </summary>
        public ExamAssignment? RepresentativeAssignment { get; set; }

        /// <summary>
        /// Mốc hạn nộp thực tế áp dụng (min DueAt != null trong các đợt áp dụng, hoặc null nếu không giới hạn)
        /// </summary>
        public DateTime? EffectiveDueAt { get; set; }

        /// <summary>
        /// Mốc mở đề thực tế áp dụng (OpenAt sớm nhất khi Upcoming, hoặc OpenAt của representative)
        /// </summary>
        public DateTime? DisplayOpenAt { get; set; }

        /// <summary>
        /// Mốc hạn nộp hiển thị trên thẻ đề (EffectiveDueAt nếu Open/Upcoming, hoặc Representative.DueAt nếu Overdue)
        /// </summary>
        public DateTime? DisplayDueAt { get; set; }

        /// <summary>
        /// Thời lượng tối đa (tính bằng giây) bị chặn trên bởi TimeLimit * 60
        /// </summary>
        public int EffectiveMaxDurationSeconds { get; set; }

        /// <summary>
        /// Thời lượng tối đa (tính bằng phút, làm tròn xuống)
        /// </summary>
        public int EffectiveMaxDurationMinutes { get; set; }
    }

    public static class ExamAssignmentQueryHelper
    {
        /// <summary>
        /// Kiểm tra một đợt giao có đang mở (Open) tại thời điểm now theo quy tắc ranh giới chuẩn (Section 4.4.B):
        /// (OpenAt == null || now >= OpenAt) && (DueAt == null || now < DueAt)
        /// </summary>
        public static bool IsAssignmentOpen(ExamAssignment assignment, DateTime now)
        {
            if (!assignment.IsActive) return false;
            bool opened = !assignment.OpenAt.HasValue || now >= assignment.OpenAt.Value;
            bool beforeDue = !assignment.DueAt.HasValue || now < assignment.DueAt.Value;
            return opened && beforeDue;
        }

        /// <summary>
        /// Kiểm tra đợt giao đang ở trạng thái Sắp mở (Upcoming): OpenAt != null && now < OpenAt && (DueAt == null || DueAt > OpenAt)
        /// </summary>
        public static bool IsAssignmentUpcoming(ExamAssignment assignment, DateTime now)
        {
            if (!assignment.IsActive) return false;
            if (!assignment.OpenAt.HasValue || now >= assignment.OpenAt.Value) return false;
            return !assignment.DueAt.HasValue || assignment.DueAt.Value > assignment.OpenAt.Value;
        }

        /// <summary>
        /// Kiểm tra đợt giao đã quá hạn (Overdue): DueAt != null && now >= DueAt
        /// </summary>
        public static bool IsAssignmentOverdue(ExamAssignment assignment, DateTime now)
        {
            if (!assignment.IsActive) return false;
            return assignment.DueAt.HasValue && now >= assignment.DueAt.Value;
        }

        /// <summary>
        /// Tổng hợp lịch làm bài cho (ExamId, UserId) từ danh sách các ExamAssignment active mà học viên có Recipient active.
        /// Tuân thủ đúng quy tắc thứ tự tất định trong Section 4.5.C.
        /// </summary>
        public static AggregatedAssignmentWindow AggregateForUser(
            IReadOnlyCollection<ExamAssignment> activeRecipientAssignments,
            int? examTimeLimitMinutes,
            DateTime now)
        {
            int maxDurationSeconds = Math.Max(0, (examTimeLimitMinutes ?? 0) * 60);

            if (activeRecipientAssignments.Count == 0)
            {
                return new AggregatedAssignmentWindow
                {
                    AvailabilityStatus = "None",
                    EffectiveMaxDurationSeconds = 0,
                    EffectiveMaxDurationMinutes = 0
                };
            }

            // 1. Nhóm đang mở (Open)
            var openAssignments = activeRecipientAssignments
                .Where(a => IsAssignmentOpen(a, now))
                .OrderByDescending(a => a.DueAt == null)
                .ThenByDescending(a => a.DueAt)
                .ThenBy(a => a.AssignmentId)
                .ToList();

            var upcomingAssignments = activeRecipientAssignments
                .Where(a => IsAssignmentUpcoming(a, now))
                .OrderBy(a => a.OpenAt)
                .ThenBy(a => a.AssignmentId)
                .ToList();

            if (openAssignments.Count > 0)
            {
                var representative = openAssignments[0];
                var dueDates = openAssignments
                    .Where(a => a.DueAt.HasValue)
                    .Select(a => a.DueAt!.Value)
                    .ToList();

                DateTime? effectiveDueAt = dueDates.Count > 0 ? dueDates.Min() : null;

                int effectiveMaxSeconds = maxDurationSeconds;
                if (effectiveDueAt.HasValue)
                {
                    int secondsUntilDue = (int)Math.Max(0, Math.Floor((effectiveDueAt.Value - now).TotalSeconds));
                    effectiveMaxSeconds = Math.Min(maxDurationSeconds, secondsUntilDue);
                }

                return new AggregatedAssignmentWindow
                {
                    AvailabilityStatus = "Open",
                    EffectiveAssignments = openAssignments,
                    UpcomingAssignments = upcomingAssignments,
                    RepresentativeAssignment = representative,
                    EffectiveDueAt = effectiveDueAt,
                    DisplayOpenAt = representative.OpenAt,
                    DisplayDueAt = effectiveDueAt,
                    EffectiveMaxDurationSeconds = effectiveMaxSeconds,
                    EffectiveMaxDurationMinutes = effectiveMaxSeconds / 60
                };
            }

            // 2. Nhóm sắp mở (Upcoming)
            if (upcomingAssignments.Count > 0)
            {
                var earliest = upcomingAssignments[0];
                var effectiveStart = earliest.OpenAt!.Value;

                // Các đợt sẽ cùng mở tại thời điểm sớm nhất effectiveStart
                var openingAtEarliest = upcomingAssignments
                    .Where(a => a.OpenAt!.Value <= effectiveStart && (!a.DueAt.HasValue || a.DueAt.Value > effectiveStart))
                    .ToList();

                var earliestDueDates = openingAtEarliest
                    .Where(a => a.DueAt.HasValue)
                    .Select(a => a.DueAt!.Value)
                    .ToList();

                DateTime? effectiveDueAt = earliestDueDates.Count > 0 ? earliestDueDates.Min() : null;

                int effectiveMaxSeconds = maxDurationSeconds;
                if (effectiveDueAt.HasValue)
                {
                    int secondsBetweenOpenAndDue = (int)Math.Max(0, Math.Floor((effectiveDueAt.Value - effectiveStart).TotalSeconds));
                    effectiveMaxSeconds = Math.Min(maxDurationSeconds, secondsBetweenOpenAndDue);
                }

                return new AggregatedAssignmentWindow
                {
                    AvailabilityStatus = "Upcoming",
                    EffectiveAssignments = new List<ExamAssignment>(),
                    UpcomingAssignments = upcomingAssignments,
                    RepresentativeAssignment = earliest,
                    EffectiveDueAt = effectiveDueAt,
                    DisplayOpenAt = effectiveStart,
                    DisplayDueAt = effectiveDueAt,
                    EffectiveMaxDurationSeconds = effectiveMaxSeconds,
                    EffectiveMaxDurationMinutes = effectiveMaxSeconds / 60
                };
            }

            // 3. Toàn bộ đã quá hạn (Overdue)
            var overdueAssignments = activeRecipientAssignments
                .Where(a => IsAssignmentOverdue(a, now))
                .OrderByDescending(a => a.DueAt)
                .ThenBy(a => a.AssignmentId)
                .ToList();

            var latestOverdue = overdueAssignments.FirstOrDefault();

            return new AggregatedAssignmentWindow
            {
                AvailabilityStatus = "Overdue",
                EffectiveAssignments = new List<ExamAssignment>(),
                UpcomingAssignments = new List<ExamAssignment>(),
                RepresentativeAssignment = latestOverdue,
                EffectiveDueAt = latestOverdue?.DueAt,
                DisplayOpenAt = latestOverdue?.OpenAt,
                DisplayDueAt = latestOverdue?.DueAt,
                EffectiveMaxDurationSeconds = 0,
                EffectiveMaxDurationMinutes = 0
            };
        }

        public static AssignmentScheduleSummaryDto ToSummaryDto(ExamAssignment a)
        {
            return new AssignmentScheduleSummaryDto
            {
                AssignmentId = a.AssignmentId,
                Title = a.Title,
                OpenAt = AppTimeHelper.ToVietnamOffset(a.OpenAt),
                DueAt = AppTimeHelper.ToVietnamOffset(a.DueAt)
            };
        }
    }
}
