using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using QuizApi.Models;

namespace QuizApi.Services.Tutor
{
    /// <summary>
    /// Che PII 2 chiều (EMAIL & SDT Việt Nam) theo từng lượt hỏi Gia sư AI,
    /// ưu tiên bảo toàn nội dung Toán/IT (domain ví dụ, số bài toán 10 chữ số không có ngữ cảnh SĐT).
    /// TUYỆT ĐỐI KHÔNG ghi bảng ánh xạ PII hoặc nội dung gốc ra log ứng dụng.
    /// </summary>
    public sealed class TutorPiiMasker
    {
        private const int PhoneContextWindowChars = 40;
        internal const int StreamUnmaskMaxHoldChars = 14;

        private static readonly HashSet<string> ExampleEmailDomains = new(StringComparer.OrdinalIgnoreCase)
        {
            "example.com",
            "example.org",
            "example.net",
            "example.edu",
            "localhost",
            "test.com"
        };

        private static readonly Regex EmailRegex = new(
            @"[\p{L}\d._%+-]+@([a-z\d-]+(?:\.[a-z\d-]+)+)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // Mẫu 1a: +84 (độ tin cậy rất cao -> luôn che)
        private static readonly Regex IntlVnPhoneRegex = new(
            @"(?<![\p{L}\d.,-])\+84[ .-]?[235789]\d(?:[ .-]?\d){7}(?!\d)",
            RegexOptions.Compiled);

        // Mẫu 1b & 2: đầu 0[235789] (10 chữ số). Có dấu phân cách -> luôn che; viết liền -> chỉ che khi có từ khóa ngữ cảnh SĐT.
        private static readonly Regex LocalVnPhoneRegex = new(
            @"(?<![\p{L}\d.,-])0[235789]\d(?:[ .-]?\d){7}(?!\d)",
            RegexOptions.Compiled);

        // Ngữ cảnh SĐT trong tối đa 40 ký tự đứng trước trên cùng dòng
        private static readonly Regex PhoneContextBeforeRegex = new(
            @"(?<![\p{L}\d])(?:sđt|sdt|số\s*điện\s*thoại|so\s*dien\s*thoai|điện\s*thoại|dien\s*thoai|hotline|zalo|liên\s*hệ|lien\s*he|phone|tel|call|gọi|goi)[\s:=,\-–—]*(?:(?:của\s+|cua\s+)?(?:mình|minh|tôi|toi|em)\s*)?(?:(?:là|la)\s*)?[\s:=,\-–—]*$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex PlaceholderRegex = new(
            @"\[(?:EMAIL|SDT)_\d+\]",
            RegexOptions.Compiled);

        private readonly Dictionary<string, string> _valueToPlaceholder = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _placeholderToValue = new(StringComparer.Ordinal);
        private int _emailCounter;
        private int _phoneCounter;

        public bool HasMappings => _placeholderToValue.Count > 0;

        public string Mask(string? input)
        {
            if (string.IsNullOrEmpty(input))
            {
                return input ?? string.Empty;
            }

            // Bước 1: Che email trước để số nằm trong local-part email không bị cắt nhầm thành SĐT
            var afterEmail = EmailRegex.Replace(input, match =>
            {
                var domain = match.Groups[1].Value;
                if (ExampleEmailDomains.Contains(domain))
                {
                    return match.Value;
                }

                return GetOrCreatePlaceholder(match.Value, isEmail: true);
            });

            // Bước 2: Che SĐT mã quốc gia +84 (luôn che)
            var afterIntlPhone = IntlVnPhoneRegex.Replace(afterEmail, match =>
                GetOrCreatePlaceholder(match.Value, isEmail: false));

            // Bước 3: Che SĐT nội địa 0[235789]...
            var afterLocalPhone = LocalVnPhoneRegex.Replace(afterIntlPhone, match =>
            {
                var value = match.Value;
                bool hasSeparator = value.IndexOfAny(new[] { ' ', '.', '-' }) >= 0;
                if (hasSeparator)
                {
                    return GetOrCreatePlaceholder(value, isEmail: false);
                }

                // Chuỗi 10 chữ số viết liền: che nếu đã được nhận diện là SĐT trước đó trong cùng phiên Masker,
                // hoặc có từ khóa ngữ cảnh SĐT trong cửa sổ tối đa 40 ký tự cùng dòng trước đó
                if (_valueToPlaceholder.ContainsKey(value) || HasPhoneContextBefore(afterIntlPhone, match.Index))
                {
                    return GetOrCreatePlaceholder(value, isEmail: false);
                }

                return value;
            });

            return afterLocalPhone;
        }

        /// <summary>
        /// Tạo bản sao danh sách lịch sử đã che PII để gửi lên LLM (không làm thay đổi các entity gốc).
        /// </summary>
        public List<ChatMessage> MaskHistory(IEnumerable<ChatMessage>? history)
        {
            if (history == null)
            {
                return new List<ChatMessage>();
            }

            var masked = new List<ChatMessage>();
            foreach (var item in history)
            {
                if (item == null) continue;
                masked.Add(new ChatMessage
                {
                    MessageId = item.MessageId,
                    Username = item.Username,
                    UserMessage = Mask(item.UserMessage),
                    AiResponse = Mask(item.AiResponse),
                    SentAt = item.SentAt,
                    Metadata = item.Metadata
                });
            }
            return masked;
        }

        public string Unmask(string? input)
        {
            if (string.IsNullOrEmpty(input) || !HasMappings)
            {
                return input ?? string.Empty;
            }

            return PlaceholderRegex.Replace(input, match =>
                _placeholderToValue.TryGetValue(match.Value, out var original)
                    ? original
                    : match.Value);
        }

        public TutorPiiStreamUnmasker CreateStreamUnmasker() => new(this);

        private string GetOrCreatePlaceholder(string rawValue, bool isEmail)
        {
            if (_valueToPlaceholder.TryGetValue(rawValue, out var existing))
            {
                return existing;
            }

            string placeholder = isEmail
                ? $"[EMAIL_{++_emailCounter}]"
                : $"[SDT_{++_phoneCounter}]";

            _valueToPlaceholder[rawValue] = placeholder;
            _placeholderToValue[placeholder] = rawValue;
            return placeholder;
        }

        private static bool HasPhoneContextBefore(string text, int matchIndex)
        {
            if (matchIndex <= 0)
            {
                return false;
            }

            int lineBreakIndex = text.LastIndexOfAny(new[] { '\n', '\r' }, matchIndex - 1);
            int lineStart = lineBreakIndex >= 0 ? lineBreakIndex + 1 : 0;
            int windowStart = Math.Max(lineStart, matchIndex - PhoneContextWindowChars);
            if (windowStart >= matchIndex)
            {
                return false;
            }

            var contextSlice = text.Substring(windowStart, matchIndex - windowStart);
            return PhoneContextBeforeRegex.IsMatch(contextSlice);
        }

        internal static bool CouldBePlaceholderPrefix(string tail)
        {
            if (string.IsNullOrEmpty(tail) || tail[0] != '[' || tail.Length > StreamUnmaskMaxHoldChars)
            {
                return false;
            }

            return MatchesTypedPrefix(tail, "[EMAIL_") || MatchesTypedPrefix(tail, "[SDT_");
        }

        private static bool MatchesTypedPrefix(string tail, string prefix)
        {
            if (tail.Length <= prefix.Length)
            {
                return prefix.StartsWith(tail, StringComparison.Ordinal);
            }

            if (!tail.StartsWith(prefix, StringComparison.Ordinal))
            {
                return false;
            }

            for (int i = prefix.Length; i < tail.Length; i++)
            {
                char ch = tail[i];
                if (ch < '0' || ch > '9')
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>
    /// Bộ giải mã PII theo luồng (streaming), giữ lại tối đa 14 ký tự tính từ dấu '[' cuối chưa đóng
    /// nếu khớp tiền tố [EMAIL_...] hoặc [SDT_...]. Gọi Flush() là idempotent.
    /// </summary>
    public sealed class TutorPiiStreamUnmasker
    {
        private readonly TutorPiiMasker _masker;
        private readonly StringBuilder _pending = new();
        private bool _flushed;

        internal TutorPiiStreamUnmasker(TutorPiiMasker masker)
        {
            _masker = masker;
        }

        public string Push(string? chunk)
        {
            if (_flushed || string.IsNullOrEmpty(chunk))
            {
                return string.Empty;
            }

            if (!_masker.HasMappings)
            {
                return chunk;
            }

            _pending.Append(chunk);
            var current = _pending.ToString();

            // Giải mã toàn bộ placeholder hoàn chỉnh trước khi xét phần đuôi có thể đang bị cắt ngang
            var unmasked = _masker.Unmask(current);
            int holdIndex = FindPotentialPlaceholderStart(unmasked);

            if (holdIndex < 0)
            {
                _pending.Clear();
                return unmasked;
            }

            var emit = holdIndex > 0 ? unmasked.Substring(0, holdIndex) : string.Empty;
            _pending.Clear();
            _pending.Append(unmasked.Substring(holdIndex));
            return emit;
        }

        public string Flush()
        {
            if (_flushed)
            {
                return string.Empty;
            }

            _flushed = true;
            if (_pending.Length == 0)
            {
                return string.Empty;
            }

            var remaining = _masker.Unmask(_pending.ToString());
            _pending.Clear();
            return remaining;
        }

        private static int FindPotentialPlaceholderStart(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return -1;
            }

            int searchFrom = Math.Max(0, text.Length - TutorPiiMasker.StreamUnmaskMaxHoldChars);
            for (int i = text.Length - 1; i >= searchFrom; i--)
            {
                char ch = text[i];
                if (ch == ']')
                {
                    return -1;
                }

                if (ch == '[')
                {
                    var tail = text.Substring(i);
                    return TutorPiiMasker.CouldBePlaceholderPrefix(tail) ? i : -1;
                }
            }

            return -1;
        }
    }
}
