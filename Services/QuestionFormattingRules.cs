using System;
using System.Text;
using System.Text.RegularExpressions;

namespace QuizApi.Services
{
    /// <summary>
    /// Quy chuẩn định dạng văn bản, công thức LaTeX và mã nguồn cho câu hỏi trắc nghiệm
    /// do AI sinh ra hoặc trích xuất từ PDF/DOCX/Vision, đồng bộ với QuestionContentRenderer ở Frontend.
    /// </summary>
    public static class QuestionFormattingRules
    {
        public const string VietnameseExtractionRules =
            "- ĐỊNH DẠNG CÔNG THỨC, MÃ NGUỒN VÀ VĂN BẢN (đồng bộ bộ hiển thị câu hỏi):\n" +
            "  + Công thức toán/lý/hóa cùng dòng dùng LaTeX $...$ (ví dụ: $x^2 + y^2 = r^2$, $\\frac{a}{b}$); công thức khối độc lập chỉ dùng $$...$$ trong trường Text (KHÔNG dùng $$...$$ trong Options).\n" +
            "  + Chỉ số hóa học/vật lý đơn giản có thể dùng <sub>/<sup> (ví dụ: H<sub>2</sub>O, m<sup>2</sup>) hoặc LaTeX. KHÔNG dùng thẻ HTML tùy ý khác.\n" +
            "  + Mã nguồn ngắn dùng backtick `code`; đoạn mã nhiều dòng chỉ đặt trong Text bằng khối ```ngonngu\\n...\\n``` và giữ nguyên thụt lề bằng \\n.\n" +
            "  + Chỉ dùng Markdown chuẩn (**đậm**, *nghiêng*, danh sách, bảng khi đề gốc có bảng). Giữ nguyên chỗ trống điền khuyết (____) và ký hiệu tiền tệ ($50, 10$ — không đổi thành LaTeX).\n" +
            "  + Mỗi phương án trong Options phải ở dạng inline ngắn gọn (KHÔNG dùng tiêu đề #, bảng, khối mã nhiều dòng hay công thức khối $$...$$; không lặp tiền tố 'A. ', 'B. ').\n" +
            "  + AN TOÀN JSON: mọi dấu gạch chéo ngược \\ trong LaTeX bên trong chuỗi JSON PHẢI escape thành \\\\ (ví dụ: \"\\\\frac{a}{b}\", \"\\\\sqrt{x}\", \"\\\\text{mol}\") và dùng \\n cho xuống dòng.";

        public const string EnglishDocumentPromptRules =
            "TEXT, MATH & CODE FORMATTING RULES (must match the frontend QuestionContentRenderer):\n" +
            "- Inline math/science expressions: use LaTeX $...$ (e.g., $x^2 + 1$, $\\\\frac{a}{b}$). Standalone display math $$...$$ is allowed ONLY inside \"text\", NEVER inside \"options\".\n" +
            "- Simple chemical/unit subscripts/superscripts may use <sub>/<sup> (e.g., H<sub>2</sub>O, m<sup>2</sup>) or LaTeX. NEVER emit arbitrary raw HTML tags.\n" +
            "- Inline code: use single backticks (`code`). Multi-line code snippets are allowed ONLY inside \"text\" using fenced blocks (```lang\\n...\\n```) with indentation preserved via \\n.\n" +
            "- Standard Markdown (**bold**, *italic*, lists, GFM tables when present in source) is allowed inside \"text\". Preserve fill-in-the-blank underscores (____) and literal currency ($50, 10$) without turning them into math.\n" +
            "- Keep every item in \"options\" concise inline text only (NO headings #, NO tables, NO multi-line code blocks, NO display math $$...$$, NO redundant 'A. '/'B. ' prefixes).\n" +
            "- JSON ESCAPING: double-escape all LaTeX backslashes inside JSON strings (e.g., \"\\\\frac{a}{b}\", \"\\\\sqrt{x}\", \"\\\\text{mol}\") and use \\n for line breaks.";

        /// <summary>
        /// Gỡ bỏ lớp Markdown code fence (```json ... ```) bọc NGOÀI CÙNG của phản hồi JSON
        /// mà KHÔNG xóa các dấu ``` của khối mã nguồn nằm bên trong nội dung câu hỏi.
        /// </summary>
        public static string StripOuterJsonCodeFence(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;

            var trimmed = Regex.Replace(
                raw.Trim(),
                @"<think>[\s\S]*?(?:</think>|$)",
                string.Empty,
                RegexOptions.IgnoreCase).Trim();

            // Trường hợp phổ biến nhất: toàn bộ chuỗi bắt đầu bằng ``` hoặc ```json
            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                var firstNewLine = trimmed.IndexOf('\n');
                if (firstNewLine >= 0)
                {
                    trimmed = trimmed.Substring(firstNewLine + 1).Trim();
                }
                else
                {
                    // Fence mở trên 1 dòng duy nhất kiểu ```json{...}```
                    trimmed = Regex.Replace(trimmed, @"^```(?:json)?\s*", string.Empty, RegexOptions.IgnoreCase).Trim();
                }

                if (trimmed.EndsWith("```", StringComparison.Ordinal))
                {
                    trimmed = trimmed.Substring(0, trimmed.Length - 3).Trim();
                }

                return trimmed;
            }

            // Trường hợp AI có lời dẫn trước khối ```json ... ``` (dùng greedy để lấy dấu ``` đóng cuối cùng)
            var outerFenceMatch = Regex.Match(
                trimmed,
                @"```(?:json)?\s*\r?\n([\s\S]*)\r?\n[ \t]*```",
                RegexOptions.IgnoreCase);
            if (outerFenceMatch.Success)
            {
                return outerFenceMatch.Groups[1].Value.Trim();
            }

            // Trường hợp AI có lời dẫn + mở ```json nhưng bị cắt ngang trước closing ```
            var unclosedFenceMatch = Regex.Match(
                trimmed,
                @"```(?:json)?\s*\r?\n([\s\S]*)$",
                RegexOptions.IgnoreCase);
            if (unclosedFenceMatch.Success)
            {
                return unclosedFenceMatch.Groups[1].Value.Trim();
            }

            return trimmed;
        }

        private static bool IsHexDigit(char c) =>
            (c >= '0' && c <= '9') ||
            (c >= 'a' && c <= 'f') ||
            (c >= 'A' && c <= 'F');

        /// <summary>
        /// Sửa các dấu gạch chéo ngược '\' không hợp lệ theo chuẩn JSON bên trong string literal
        /// (ví dụ AI quên escape LaTeX thành "\\sqrt", "\\alpha", "\\("...) thành "\\"
        /// trong khi vẫn giữ nguyên tuyệt đối các escape JSON hợp lệ (\", \\, \/, \b, \f, \n, \r, \t, \uXXXX).
        /// </summary>
        public static string SanitizeInvalidJsonEscapes(string? json)
        {
            if (string.IsNullOrEmpty(json) || !json.Contains('\\'))
                return json ?? string.Empty;

            var sb = new StringBuilder(json.Length + 16);
            bool inString = false;

            for (int i = 0; i < json.Length; i++)
            {
                char c = json[i];

                if (!inString)
                {
                    sb.Append(c);
                    if (c == '"')
                    {
                        inString = true;
                    }
                    continue;
                }

                if (c == '"')
                {
                    sb.Append(c);
                    inString = false;
                    continue;
                }

                if (c == '\\')
                {
                    if (i + 1 >= json.Length)
                    {
                        sb.Append(@"\\");
                        continue;
                    }

                    char next = json[i + 1];
                    if (next is '"' or '\\' or '/' or 'b' or 'f' or 'n' or 'r' or 't')
                    {
                        sb.Append('\\');
                        sb.Append(next);
                        i++;
                        continue;
                    }

                    if (next == 'u' &&
                        i + 5 < json.Length &&
                        IsHexDigit(json[i + 2]) &&
                        IsHexDigit(json[i + 3]) &&
                        IsHexDigit(json[i + 4]) &&
                        IsHexDigit(json[i + 5]))
                    {
                        sb.Append(json, i, 6);
                        i += 5;
                        continue;
                    }

                    // Escape không hợp lệ theo chuẩn JSON (thường là lệnh LaTeX đơn như \sqrt, \alpha, \()
                    sb.Append(@"\\");
                    continue;
                }

                sb.Append(c);
            }

            return sb.ToString();
        }
    }
}
