using System;
using System.Text;
using System.Text.RegularExpressions;

namespace QuizApi.Services.Tutor
{
    public enum OpenSyntaxState
    {
        ProseOrOther,
        InFencedCodeBlock,
        InMarkdownTableRow,
        InDisplayMath
    }

    public sealed record OpenSyntaxInfo(OpenSyntaxState State, string? CodeLanguage = null);

    public sealed record StitchHeadResult(
        string EmitSegment,
        int TrimmedOverlapChars,
        bool StrippedDuplicateFence,
        bool InsertedBoundarySeparator);

    public static class TutorContinuationHelper
    {
        public const int MaxOverlapMatchChars = 200;
        public const int ContinuationHeadBufferChars = 240;
        public const int AnchorTailChars = 250;

        private static readonly Regex LeadingOpeningFenceRegex = new(
            @"^[ \t]*(`{3,}|~{3,})[ \t]*([a-zA-Z0-9_+#.-]*)[ \t]*\r?\n",
            RegexOptions.Compiled);

        /// <summary>
        /// Chỉ đọc trạng thái cú pháp đang mở ở cuối existingText để đưa vào prompt hướng dẫn Groq
        /// và phục vụ 4 quy tắc nối bảo thủ. Không tự đếm/bù ký hiệu vào văn bản gốc.
        /// </summary>
        public static OpenSyntaxInfo DetectOpenSyntaxState(string? existingText)
        {
            if (string.IsNullOrEmpty(existingText))
                return new OpenSyntaxInfo(OpenSyntaxState.ProseOrOther);

            bool inCodeBlock = false;
            char fenceChar = '\0';
            int fenceLen = 0;
            string? codeLang = null;
            int displayMathDelimiterCount = 0;

            var lines = existingText.Split('\n');
            foreach (var rawLine in lines)
            {
                var line = rawLine.EndsWith('\r') ? rawLine[..^1] : rawLine;
                int leadingSpaces = 0;
                while (leadingSpaces < line.Length && leadingSpaces < 3 && line[leadingSpaces] == ' ')
                {
                    leadingSpaces++;
                }

                var trimmedStart = line[leadingSpaces..];
                if (!inCodeBlock)
                {
                    if (TryParseFenceOpening(trimmedStart, out char ch, out int len, out string? lang))
                    {
                        inCodeBlock = true;
                        fenceChar = ch;
                        fenceLen = len;
                        codeLang = lang;
                        continue;
                    }

                    displayMathDelimiterCount += CountUnescapedDoubleDollars(line);
                }
                else
                {
                    if (IsMatchingFenceClose(trimmedStart, fenceChar, fenceLen))
                    {
                        inCodeBlock = false;
                        fenceChar = '\0';
                        fenceLen = 0;
                        codeLang = null;
                    }
                }
            }

            if (inCodeBlock)
                return new OpenSyntaxInfo(OpenSyntaxState.InFencedCodeBlock, codeLang);

            if (displayMathDelimiterCount % 2 == 1)
                return new OpenSyntaxInfo(OpenSyntaxState.InDisplayMath);

            if (!existingText.EndsWith('\n') && !existingText.EndsWith('\r'))
            {
                int lastNl = existingText.LastIndexOf('\n');
                var lastLine = lastNl >= 0 ? existingText[(lastNl + 1)..] : existingText;
                var trimmedLine = lastLine.Trim();
                if (trimmedLine.StartsWith('|') && !trimmedLine.EndsWith('|'))
                {
                    return new OpenSyntaxInfo(OpenSyntaxState.InMarkdownTableRow);
                }
            }

            return new OpenSyntaxInfo(OpenSyntaxState.ProseOrOther);
        }

        public static string BuildUserContinuationPrompt(string existingText, bool imageUnavailableFallback = false)
        {
            var anchor = existingText.Length > AnchorTailChars
                ? existingText[^AnchorTailChars..]
                : existingText;

            var syntax = DetectOpenSyntaxState(existingText);
            string syntaxHint = syntax.State switch
            {
                OpenSyntaxState.InFencedCodeBlock =>
                    string.IsNullOrWhiteSpace(syntax.CodeLanguage)
                        ? "Lưu ý cú pháp: Đoạn trước đang ở GIỮA một khối code Markdown chưa đóng (```). Hãy viết tiếp code bên trong khối đó rồi đóng bằng ``` — KHÔNG mở lại ``` mới ở đầu."
                        : $"Lưu ý cú pháp: Đoạn trước đang ở GIỮA một khối code ```{syntax.CodeLanguage} chưa đóng. Hãy viết tiếp code bên trong khối đó rồi đóng bằng ``` — KHÔNG mở lại ```{syntax.CodeLanguage} mới ở đầu.",
                OpenSyntaxState.InMarkdownTableRow =>
                    "Lưu ý cú pháp: Đoạn trước đang bị cắt GIỮA một dòng bảng Markdown chưa kết thúc bằng '|'. Hãy hoàn thiện nốt ô và đóng dòng bảng đó bằng '|' rồi mới viết các dòng tiếp theo.",
                OpenSyntaxState.InDisplayMath =>
                    "Lưu ý cú pháp: Đoạn trước đang bị cắt GIỮA một công thức khối LaTeX ($$...$$) chưa đóng. Hãy viết tiếp phần còn thiếu của công thức và đóng bằng $$, KHÔNG mở thêm dấu $ thừa.",
                _ =>
                    "Lưu ý cú pháp: Hãy viết tiếp tự nhiên từ đúng vị trí câu/đoạn bị cắt dở."
            };

            var sb = new StringBuilder();
            sb.AppendLine("Câu trả lời trước của bạn vừa bị dừng giữa chừng do chạm giới hạn độ dài hoặc gián đoạn luồng.");
            sb.AppendLine("Hãy viết TIẾP NGAY từ đúng ký tự cuối cùng của đoạn neo dưới đây để hoàn thành trọn vẹn câu trả lời:");
            sb.AppendLine("---ĐOẠN NEO CUỐI---");
            sb.AppendLine(anchor);
            sb.AppendLine("---HẾT ĐOẠN NEO---");
            sb.AppendLine(syntaxHint);
            sb.AppendLine("Quy tắc bắt buộc:");
            sb.AppendLine("1. KHÔNG lặp lại bất kỳ nội dung nào đã có trong đoạn neo.");
            sb.AppendLine("2. KHÔNG thêm câu dẫn như 'Tiếp theo...', 'Dưới đây là phần tiếp theo...'.");
            sb.AppendLine("3. Giữ nguyên phong cách xưng 'Mình'/'Bạn', định dạng Markdown và LaTeX đang dùng.");

            if (imageUnavailableFallback)
            {
                sb.AppendLine("[HÌNH_ẢNH_KHÔNG_CÒN_KHẢ_DỤNG]: Ảnh minh họa của câu hỏi này không thể khôi phục khi tiếp tục. Tuyệt đối không tự suy diễn thêm chi tiết hình ảnh mới; chỉ hoàn thiện nốt mạch giải thích từ nội dung văn bản đã có hoặc thông báo rõ cho học viên nếu phần còn lại phụ thuộc trực tiếp vào hình ảnh không còn truy cập được.");
            }

            return sb.ToString();
        }

        /// <summary>
        /// Bộ ghép nối bảo thủ (Boundary Stitcher) cho đoạn đầu (tối đa 240 ký tự đã buffer).
        /// Chỉ thực hiện đúng 4 quy tắc đã được chứng minh từ Task 0; không tự ý sửa nội dung hay cân bằng $, {}, |, ```.
        /// </summary>
        public static StitchHeadResult StitchHead(string existing, string head)
        {
            if (string.IsNullOrEmpty(head))
                return new StitchHeadResult(string.Empty, 0, false, false);

            if (string.IsNullOrEmpty(existing))
                return new StitchHeadResult(head, 0, false, false);

            var syntax = DetectOpenSyntaxState(existing);
            string working = head;
            bool strippedFence = false;

            // Quy tắc 1: Gỡ đúng 1 dòng fence mở trùng lặp ở đầu head nếu existing đang ở trong fenced code block
            if (syntax.State == OpenSyntaxState.InFencedCodeBlock)
            {
                var fenceMatch = LeadingOpeningFenceRegex.Match(working);
                if (fenceMatch.Success)
                {
                    working = working.Substring(fenceMatch.Length);
                    strippedFence = true;
                }
            }

            if (working.Length == 0)
                return new StitchHeadResult(string.Empty, 0, strippedFence, false);

            // Quy tắc 2: Khử exact suffix-prefix overlap (tối đa MaxOverlapMatchChars = 200 ký tự)
            int overlap = FindSafeBoundaryOverlap(existing, working, MaxOverlapMatchChars);
            if (overlap > 0)
            {
                working = working.Substring(overlap);
            }

            if (working.Length == 0)
                return new StitchHeadResult(string.Empty, overlap, strippedFence, false);

            bool insertedSeparator = false;

            // Quy tắc 3: Nối dòng bảng Markdown nếu existing đang ở giữa dòng bảng chưa đóng và head bắt đầu bằng '|'
            if (syntax.State == OpenSyntaxState.InMarkdownTableRow &&
                !existing.EndsWith('\n') &&
                !existing.EndsWith('\r'))
            {
                var trimmedHeadStart = working.TrimStart(' ', '\t');
                if (trimmedHeadStart.StartsWith('|'))
                {
                    string prefix = existing.TrimEnd(' ', '\t').EndsWith('|') ? "\n" : " |\n";
                    working = prefix + trimmedHeadStart;
                    insertedSeparator = true;
                    return new StitchHeadResult(working, overlap, strippedFence, insertedSeparator);
                }
            }

            // Quy tắc 4: Chèn 1 dấu cách giữa 2 từ chữ/số tiếng Việt ở ranh giới văn xuôi (không chèn vào lệnh LaTeX \... hoặc identifier _)
            if (syntax.State == OpenSyntaxState.ProseOrOther &&
                char.IsLetterOrDigit(existing[^1]) &&
                char.IsLetterOrDigit(working[0]) &&
                !EndsWithLatexOrIdentifierToken(existing))
            {
                working = " " + working;
                insertedSeparator = true;
            }

            return new StitchHeadResult(working, overlap, strippedFence, insertedSeparator);
        }

        private static int FindSafeBoundaryOverlap(string existing, string head, int maxCheck)
        {
            int limit = Math.Min(maxCheck, Math.Min(existing.Length, head.Length));
            for (int k = limit; k >= 1; k--)
            {
                if (string.CompareOrdinal(existing, existing.Length - k, head, 0, k) != 0)
                    continue;

                if (k >= 3)
                    return k;

                // Với k = 1..2: chỉ cắt khi trùng đúng toán tử/dấu biên rõ ràng (=, :, ,) để tránh cắt nhầm chữ cái đơn lẻ
                var overlapSlice = head.AsSpan(0, k);
                if (IsClearBoundaryOperator(overlapSlice))
                    return k;
            }
            return 0;
        }

        private static bool IsClearBoundaryOperator(ReadOnlySpan<char> span)
        {
            if (span.Length == 0) return false;
            foreach (var c in span)
            {
                if (c != '=' && c != ':' && c != ',')
                    return false;
            }
            return true;
        }

        private static bool EndsWithLatexOrIdentifierToken(string existing)
        {
            int i = existing.Length - 1;
            while (i >= 0 && char.IsLetterOrDigit(existing[i]))
            {
                i--;
            }
            if (i < 0) return false;
            return existing[i] == '\\' || existing[i] == '_';
        }

        private static bool TryParseFenceOpening(string trimmedStart, out char fenceChar, out int fenceLen, out string? lang)
        {
            fenceChar = '\0';
            fenceLen = 0;
            lang = null;

            if (trimmedStart.Length < 3) return false;
            char first = trimmedStart[0];
            if (first != '`' && first != '~') return false;

            int count = 0;
            while (count < trimmedStart.Length && trimmedStart[count] == first)
                count++;

            if (count < 3) return false;

            var info = trimmedStart[count..].Trim();
            // Theo CommonMark, info string của backtick fence không được chứa backtick
            if (first == '`' && info.Contains('`')) return false;

            fenceChar = first;
            fenceLen = count;
            lang = string.IsNullOrEmpty(info) ? null : info.Split(' ', '\t')[0];
            return true;
        }

        private static bool IsMatchingFenceClose(string trimmedStart, char fenceChar, int minLen)
        {
            if (trimmedStart.Length < minLen || trimmedStart[0] != fenceChar)
                return false;

            int count = 0;
            while (count < trimmedStart.Length && trimmedStart[count] == fenceChar)
                count++;

            if (count < minLen) return false;

            for (int i = count; i < trimmedStart.Length; i++)
            {
                if (trimmedStart[i] != ' ' && trimmedStart[i] != '\t')
                    return false;
            }
            return true;
        }

        private static int CountUnescapedDoubleDollars(string line)
        {
            int count = 0;
            for (int i = 0; i < line.Length - 1; i++)
            {
                if (line[i] == '$' && line[i + 1] == '$' && !IsEscaped(line, i))
                {
                    count++;
                    i++; // nhảy qua cặp $$
                }
            }
            return count;
        }

        private static bool IsEscaped(string text, int index)
        {
            int backslashes = 0;
            int i = index - 1;
            while (i >= 0 && text[i] == '\\')
            {
                backslashes++;
                i--;
            }
            return backslashes % 2 == 1;
        }
    }
}
