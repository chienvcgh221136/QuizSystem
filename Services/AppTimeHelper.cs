using System;
using System.Threading;

namespace QuizApi.Services
{
    public static class AppTimeHelper
    {
        public static readonly TimeSpan VietnamOffset = TimeSpan.FromHours(7);

        private static readonly TimeZoneInfo VietnamTimeZone = ResolveVietnamTimeZone();
        private static readonly AsyncLocal<Func<DateTime>?> _nowProvider = new();

        private static TimeZoneInfo ResolveVietnamTimeZone()
        {
            foreach (var id in new[] { "Asia/Ho_Chi_Minh", "SE Asia Standard Time" })
            {
                try
                {
                    return TimeZoneInfo.FindSystemTimeZoneById(id);
                }
                catch (TimeZoneNotFoundException)
                {
                }
                catch (InvalidTimeZoneException)
                {
                }
            }

            return TimeZoneInfo.CreateCustomTimeZone(
                "Asia/Ho_Chi_Minh",
                VietnamOffset,
                "Indochina Time",
                "Indochina Time");
        }

        /// <summary>
        /// Trả về thời gian hiện tại theo múi giờ nghiệp vụ Asia/Ho_Chi_Minh (UTC+7), DateTimeKind.Unspecified.
        /// </summary>
        public static DateTime NowVietnam()
        {
            var provider = _nowProvider.Value;
            if (provider != null)
            {
                return DateTime.SpecifyKind(provider(), DateTimeKind.Unspecified);
            }

            var vnNow = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, VietnamTimeZone);
            return DateTime.SpecifyKind(vnNow, DateTimeKind.Unspecified);
        }

        /// <summary>
        /// Chuyển DateTime lưu theo giờ Asia/Ho_Chi_Minh sang DateTimeOffset gắn offset +07:00 để trả API.
        /// </summary>
        public static DateTimeOffset ToVietnamOffset(DateTime vietnamLocalTime)
        {
            return new DateTimeOffset(
                DateTime.SpecifyKind(vietnamLocalTime, DateTimeKind.Unspecified),
                VietnamOffset);
        }

        public static DateTimeOffset? ToVietnamOffset(DateTime? vietnamLocalTime)
        {
            return vietnamLocalTime.HasValue ? ToVietnamOffset(vietnamLocalTime.Value) : null;
        }

        /// <summary>
        /// Chuyển DateTimeOffset từ Request DTO về giờ địa phương Asia/Ho_Chi_Minh (DateTimeKind.Unspecified) để lưu datetime2.
        /// </summary>
        public static DateTime ToVietnamLocal(DateTimeOffset value)
        {
            return DateTime.SpecifyKind(value.ToOffset(VietnamOffset).DateTime, DateTimeKind.Unspecified);
        }

        public static DateTime? ToVietnamLocal(DateTimeOffset? value)
        {
            return value.HasValue ? ToVietnamLocal(value.Value) : null;
        }

        /// <summary>
        /// Hỗ trợ kiểm thử đơn vị/tích hợp cố định thời gian theo Asia/Ho_Chi_Minh trong phạm vi async flow.
        /// </summary>
        internal static IDisposable OverrideNow(DateTime vietnamLocalTime)
        {
            var previous = _nowProvider.Value;
            var fixedTime = DateTime.SpecifyKind(vietnamLocalTime, DateTimeKind.Unspecified);
            _nowProvider.Value = () => fixedTime;
            return new TimeOverrideScope(previous);
        }

        internal static IDisposable OverrideNow(Func<DateTime> provider)
        {
            var previous = _nowProvider.Value;
            _nowProvider.Value = provider;
            return new TimeOverrideScope(previous);
        }

        private sealed class TimeOverrideScope : IDisposable
        {
            private readonly Func<DateTime>? _previous;
            private bool _disposed;

            public TimeOverrideScope(Func<DateTime>? previous)
            {
                _previous = previous;
            }

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                _nowProvider.Value = _previous;
            }
        }
    }
}
