using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using ClosedXML.Excel;
using QuizApi.Models;

namespace QuizApi.Services
{
    public class QuestionFieldValidationResult
    {
        public bool IsValid => Errors.Count == 0;
        public List<string> Errors { get; } = new();
        public string Content { get; set; } = string.Empty;
        public string OptionA { get; set; } = string.Empty;
        public string OptionB { get; set; } = string.Empty;
        public string? OptionC { get; set; }
        public string? OptionD { get; set; }
        public string CorrectOption { get; set; } = string.Empty;
        public string Category { get; set; } = string.Empty;
        public string Level { get; set; } = "Sơ cấp";
        public string? Explanation { get; set; }
        public string? ImageUrl { get; set; }
    }

    public class ExcelImportPreviewRowDto
    {
        public int RowNumber { get; set; }
        /// <summary>
        /// valid | invalid | duplicate_in_file | duplicate_in_db
        /// </summary>
        public string Status { get; set; } = "valid";
        public string Message { get; set; } = string.Empty;
        public int? DuplicateQuestionId { get; set; }
        public int? DuplicateRowNumber { get; set; }
        public string Content { get; set; } = string.Empty;
        public string OptionA { get; set; } = string.Empty;
        public string OptionB { get; set; } = string.Empty;
        public string? OptionC { get; set; }
        public string? OptionD { get; set; }
        public string CorrectOption { get; set; } = string.Empty;
        public string Category { get; set; } = string.Empty;
        public string Level { get; set; } = "Sơ cấp";
        public string? Explanation { get; set; }
        public string? ImageUrl { get; set; }
        public string? ImageBase64 { get; set; }
        public string? ImageMimeType { get; set; }
        public string? ImageExtension { get; set; }
        public string? ImageSha256 { get; set; }
    }

    public class ExcelImportParseResult
    {
        public string? HeaderError { get; set; }
        public List<ExcelImportPreviewRowDto> Rows { get; } = new();
    }

    public static class QuestionExcelHelper
    {
        public const int MaxImportRows = 1000;
        public const long MaxImportFileBytes = 20 * 1024 * 1024;
        public const int MaxImageBytes = 5 * 1024 * 1024;
        public const int MaxExamQuestionCount = 100;
        public const int MaxZipEntryCount = 2000;
        public const long MaxZipTotalUncompressedBytes = 100 * 1024 * 1024;
        public const long MaxZipSingleEntryBytes = 25 * 1024 * 1024;
        public const double MaxZipCompressionRatio = 100.0;
        private const long MinBytesForCompressionRatioCheck = 100 * 1024;
        private const int MaxExternalImageRedirects = 3;
        private static readonly TimeSpan ExternalImageTimeout = TimeSpan.FromSeconds(8);

        private static readonly Dictionary<string, string> CategoryCanonicalMap = new(StringComparer.OrdinalIgnoreCase)
        {
            { "Math", "Toán" },
            { "Địa lí", "Địa lý" },
            { "Dia ly", "Địa lý" },
            { "Dia li", "Địa lý" },
            { "Vật lí", "Vật lý" },
            { "Vat ly", "Vật lý" },
            { "Vat li", "Vật lý" }
        };

        private static readonly Dictionary<string, string> LevelCanonicalMap = new(StringComparer.OrdinalIgnoreCase)
        {
            { "Sơ cấp", "Sơ cấp" },
            { "So cap", "Sơ cấp" },
            { "Trung cấp", "Trung cấp" },
            { "Trung cap", "Trung cấp" },
            { "Cao cấp", "Cao cấp" },
            { "Cao cap", "Cao cấp" }
        };

        public static string NormalizeText(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return string.Empty;
            return Regex.Replace(value.Trim(), @"\s+", " ");
        }

        /// <summary>
        /// Chuẩn hóa nội dung câu hỏi / đáp án / giải thích có nhiều dòng:
        /// - Quy đổi CRLF/CR về LF (\n)
        /// - Cắt khoảng trắng/dòng trống thừa ở đầu và cuối
        /// - Bảo toàn hoàn toàn xuống dòng nội bộ và thụt lề (code block, danh sách, công thức khối)
        /// </summary>
        public static string NormalizeMultilineText(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return string.Empty;
            var normalized = value.Replace("\r\n", "\n").Replace("\r", "\n");
            return normalized.Trim();
        }

        public static string CanonicalizeCategory(string? category)
        {
            var normalized = NormalizeText(category);
            if (string.IsNullOrEmpty(normalized)) return string.Empty;
            return CategoryCanonicalMap.TryGetValue(normalized, out var mapped) ? mapped : normalized;
        }

        public static bool TryNormalizeLevel(string? level, out string canonical)
        {
            var normalized = NormalizeText(level);
            if (LevelCanonicalMap.TryGetValue(normalized, out var mapped))
            {
                canonical = mapped;
                return true;
            }
            canonical = string.Empty;
            return false;
        }

        public static string NormalizeCorrectOption(string? correctOption)
        {
            var trimmed = NormalizeText(correctOption).ToUpperInvariant();
            if (trimmed.Length == 2 && (trimmed[1] == '.' || trimmed[1] == ')'))
            {
                trimmed = trimmed[..1];
            }
            return trimmed;
        }

        private static readonly Regex DeterministicDocImageKeyRegex = new(
            @"(?:^|[/\\])(doc_img_[0-9a-f]{24})(?:\.[a-z0-9]+)?(?:\?.*)?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex CloudinaryVersionSegmentRegex = new(
            @"(/image/upload/)v\d+/",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static string BuildDeterministicDocumentImageKey(byte[] imageBytes)
        {
            var sha256 = ComputeSha256Hex(imageBytes);
            return $"doc_img_{sha256[..24].ToLowerInvariant()}";
        }

        public static string NormalizeImageIdentity(string? imageUrl)
        {
            var normalized = NormalizeText(imageUrl);
            if (string.IsNullOrEmpty(normalized)) return string.Empty;

            var docMatch = DeterministicDocImageKeyRegex.Match(normalized);
            if (docMatch.Success)
            {
                var hash = docMatch.Groups[1].Value.Substring("doc_img_".Length).ToLowerInvariant();
                return $"doc_img:{hash}";
            }

            if (normalized.Contains("/image/upload/", StringComparison.OrdinalIgnoreCase))
            {
                normalized = CloudinaryVersionSegmentRegex.Replace(normalized, "$1");
            }

            return normalized.ToLowerInvariant();
        }

        public static string BuildDuplicateSignature(
            string? content,
            string? optionA,
            string? optionB,
            string? optionC,
            string? optionD,
            string? imageUrl)
        {
            static string Norm(string? s) => NormalizeText(s).ToLowerInvariant();
            return string.Join(
                "\u001f",
                Norm(content),
                Norm(optionA),
                Norm(optionB),
                Norm(optionC),
                Norm(optionD),
                NormalizeImageIdentity(imageUrl));
        }

        public static string BuildDuplicateSignature(QuestionBank q)
        {
            return BuildDuplicateSignature(
                q.Content,
                q.OptionA,
                q.OptionB,
                q.OptionC,
                q.OptionD,
                q.ImageUrl);
        }

        public static bool IsValidImageUrlOrPath(string? imageUrl)
        {
            if (string.IsNullOrWhiteSpace(imageUrl)) return true;
            var trimmed = imageUrl.Trim();
            if (trimmed.StartsWith("/uploads/", StringComparison.OrdinalIgnoreCase)) return true;
            return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
        }

        public static bool TryDetectImageFormat(
            byte[] bytes,
            out string extension,
            out string mimeType)
        {
            extension = string.Empty;
            mimeType = string.Empty;
            if (bytes == null || bytes.Length < 8) return false;

            // PNG: 89 50 4E 47 0D 0A 1A 0A
            if (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
            {
                extension = ".png";
                mimeType = "image/png";
                return true;
            }

            // JPEG: FF D8 FF
            if (bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            {
                extension = ".jpg";
                mimeType = "image/jpeg";
                return true;
            }

            // GIF: GIF87a / GIF89a
            if (bytes[0] == 0x47 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x38)
            {
                extension = ".gif";
                mimeType = "image/gif";
                return true;
            }

            // WEBP: RIFF....WEBP
            if (bytes.Length >= 12 &&
                bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46 &&
                bytes[8] == 0x57 && bytes[9] == 0x45 && bytes[10] == 0x42 && bytes[11] == 0x50)
            {
                extension = ".webp";
                mimeType = "image/webp";
                return true;
            }

            return false;
        }

        public static string ComputeSha256Hex(byte[] bytes)
        {
            var hash = SHA256.HashData(bytes);
            return Convert.ToHexString(hash);
        }

        public static QuestionFieldValidationResult ValidateAndNormalize(
            string? content,
            string? optionA,
            string? optionB,
            string? optionC,
            string? optionD,
            string? correctOption,
            string? category,
            string? level,
            string? explanation,
            string? imageUrl)
        {
            var result = new QuestionFieldValidationResult
            {
                Content = NormalizeMultilineText(content),
                OptionA = NormalizeMultilineText(optionA),
                OptionB = NormalizeMultilineText(optionB),
                OptionC = string.IsNullOrWhiteSpace(optionC) ? null : NormalizeMultilineText(optionC),
                OptionD = string.IsNullOrWhiteSpace(optionD) ? null : NormalizeMultilineText(optionD),
                CorrectOption = NormalizeCorrectOption(correctOption),
                Category = CanonicalizeCategory(category),
                Explanation = string.IsNullOrWhiteSpace(explanation) ? null : NormalizeMultilineText(explanation),
                ImageUrl = string.IsNullOrWhiteSpace(imageUrl) ? null : imageUrl.Trim()
            };

            if (string.IsNullOrEmpty(result.Content))
                result.Errors.Add("Nội dung câu hỏi không được để trống.");

            if (string.IsNullOrEmpty(result.OptionA))
                result.Errors.Add("Đáp án A không được để trống.");
            else if (result.OptionA.Length > 500)
                result.Errors.Add("Đáp án A tối đa 500 ký tự.");

            if (string.IsNullOrEmpty(result.OptionB))
                result.Errors.Add("Đáp án B không được để trống.");
            else if (result.OptionB.Length > 500)
                result.Errors.Add("Đáp án B tối đa 500 ký tự.");

            if (result.OptionC != null && result.OptionC.Length > 500)
                result.Errors.Add("Đáp án C tối đa 500 ký tự.");

            if (result.OptionD != null && result.OptionD.Length > 500)
                result.Errors.Add("Đáp án D tối đa 500 ký tự.");

            if (result.ImageUrl != null)
            {
                if (result.ImageUrl.Length > 500)
                    result.Errors.Add("Đường dẫn ảnh tối đa 500 ký tự.");
                else if (!IsValidImageUrlOrPath(result.ImageUrl))
                    result.Errors.Add("Đường dẫn ảnh phải bắt đầu bằng /uploads/ hoặc http(s)://.");
            }

            if (result.CorrectOption is not ("A" or "B" or "C" or "D"))
            {
                result.Errors.Add("Đáp án đúng phải là A, B, C hoặc D.");
            }
            else if (result.CorrectOption == "C" && string.IsNullOrEmpty(result.OptionC))
            {
                result.Errors.Add("Đáp án đúng là C nhưng Đáp án C đang để trống.");
            }
            else if (result.CorrectOption == "D" && string.IsNullOrEmpty(result.OptionD))
            {
                result.Errors.Add("Đáp án đúng là D nhưng Đáp án D đang để trống.");
            }

            if (string.IsNullOrEmpty(result.Category))
                result.Errors.Add("Danh mục không được để trống.");
            else if (result.Category.Length > 50)
                result.Errors.Add("Danh mục tối đa 50 ký tự.");

            if (TryNormalizeLevel(level, out var normalizedLevel))
            {
                result.Level = normalizedLevel;
            }
            else
            {
                result.Level = NormalizeText(level);
                result.Errors.Add("Độ khó phải là 'Sơ cấp', 'Trung cấp' hoặc 'Cao cấp'.");
            }

            return result;
        }

        private static readonly string[] QuestionSheetHeaders =
        {
            "Nội dung câu hỏi (*)",
            "Đáp án A (*)",
            "Đáp án B (*)",
            "Đáp án C",
            "Đáp án D",
            "Đáp án đúng (*)",
            "Danh mục (*)",
            "Độ khó",
            "Giải thích",
            "Ảnh"
        };

        private static void InitializeQuestionSheet(IXLWorksheet ws)
        {
            for (int col = 1; col <= QuestionSheetHeaders.Length; col++)
            {
                var cell = ws.Cell(1, col);
                cell.Value = QuestionSheetHeaders[col - 1];
                cell.Style.Font.Bold = true;
                cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#E2E8F0");
                cell.Style.Font.FontColor = XLColor.FromHtml("#0F172A");
                cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
            }
            ws.Row(1).Height = 26;

            ws.Column(1).Width = 45;
            ws.Column(2).Width = 24;
            ws.Column(3).Width = 24;
            ws.Column(4).Width = 24;
            ws.Column(5).Width = 24;
            ws.Column(6).Width = 16;
            ws.Column(7).Width = 18;
            ws.Column(8).Width = 15;
            ws.Column(9).Width = 40;
            ws.Column(10).Width = 26;
        }

        private static void AddGuideSheet(XLWorkbook workbook)
        {
            var guide = workbook.Worksheets.Add("HuongDan");
            guide.Cell(1, 1).Value = "HƯỚNG DẪN IMPORT / EXPORT CÂU HỎI EXCEL";
            guide.Cell(1, 1).Style.Font.Bold = true;
            guide.Cell(1, 1).Style.Font.FontSize = 13;

            var notes = new[]
            {
                "1. Không đổi tên các cột bắt buộc có dấu (*) ở dòng 1 của sheet MauNhapCauHoi.",
                "2. Bắt buộc có giá trị: Nội dung câu hỏi, Đáp án A, Đáp án B, Đáp án đúng, Danh mục.",
                "3. Đáp án đúng chỉ nhận một trong các giá trị: A, B, C, D (và ô đáp án tương ứng không được trống).",
                "4. Danh mục (*): tối đa 50 ký tự. Nếu để trống trong Excel, bạn cần chọn Danh mục mặc định trên màn hình import.",
                "5. Độ khó: chỉ nhận 'Sơ cấp', 'Trung cấp' hoặc 'Cao cấp'. Nếu để trống, hệ thống sẽ áp dụng Độ khó mặc định chọn trên màn hình import.",
                "6. Mỗi đáp án tối đa 500 ký tự. Tối đa 1000 dòng mỗi lần import.",
                "7. Câu hỏi trùng hoàn toàn (cùng nội dung, các đáp án và ảnh) với câu khác trong file hoặc trong Ngân hàng sẽ được đánh dấu trùng và tự động bỏ qua.",
                "8. Cột 'Ảnh' (tùy chọn): bạn có thể chèn ảnh trực tiếp vào ô (Đặt trong ô / Place in Cell hoặc Đặt trên ô / Place over Cells; PNG/JPG/GIF/WEBP tối đa 5MB) HOẶC dán đường dẫn ảnh (/uploads/... hoặc https://...) vào ô. Không đặt cả ảnh nhúng và đường dẫn chữ khác nhau trong cùng một ô.",
                "9. Định dạng văn bản & công thức: hệ thống giữ nguyên xuống dòng trong ô (Alt+Enter trong Excel) và hỗ trợ Markdown (**đậm**, *nghiêng*, `code`, khối mã ```lang), chỉ số <sub>/<sup> và công thức LaTeX ($...$, $$...$$)."
            };
            for (int i = 0; i < notes.Length; i++)
            {
                guide.Cell(i + 3, 1).Value = notes[i];
            }
            guide.Column(1).Width = 115;
        }

        public static byte[] GenerateImportTemplate()
        {
            using var workbook = new XLWorkbook();

            var ws = workbook.Worksheets.Add("MauNhapCauHoi");
            InitializeQuestionSheet(ws);

            // Sample row 1
            ws.Cell(2, 1).Value = "Thủ đô của Việt Nam là thành phố nào?";
            ws.Cell(2, 2).Value = "Hà Nội";
            ws.Cell(2, 3).Value = "TP. Hồ Chí Minh";
            ws.Cell(2, 4).Value = "Đà Nẵng";
            ws.Cell(2, 5).Value = "Huế";
            ws.Cell(2, 6).Value = "A";
            ws.Cell(2, 7).Value = "Địa lý";
            ws.Cell(2, 8).Value = "Sơ cấp";
            ws.Cell(2, 9).Value = "Hà Nội là thủ đô của nước Cộng hòa Xã hội Chủ nghĩa Việt Nam.";
            ws.Cell(2, 10).Value = "";

            // Sample row 2 (shows optional C/D and fallback category/level)
            ws.Cell(3, 1).Value = "Kết quả của phép tính 2 + 2 bằng 4, đúng hay sai?";
            ws.Cell(3, 2).Value = "Đúng";
            ws.Cell(3, 3).Value = "Sai";
            ws.Cell(3, 4).Value = "";
            ws.Cell(3, 5).Value = "";
            ws.Cell(3, 6).Value = "A";
            ws.Cell(3, 7).Value = "";
            ws.Cell(3, 8).Value = "";
            ws.Cell(3, 9).Value = "Nếu để trống Danh mục hoặc Độ khó, hệ thống sẽ lấy giá trị mặc định bạn chọn khi import.";
            ws.Cell(3, 10).Value = "";
            ws.Rows(2, 3).Style.Alignment.WrapText = true;

            AddGuideSheet(workbook);

            using var stream = new MemoryStream();
            workbook.SaveAs(stream);
            return stream.ToArray();
        }

        public static Task<byte[]> GenerateQuestionsExportWorkbookAsync(
            IReadOnlyList<QuestionBank> questions,
            string? webRootPath = null,
            IHttpClientFactory? httpClientFactory = null)
        {
            return GenerateQuestionsExportWorkbookCoreAsync(
                questions,
                webRootPath,
                httpClientFactory,
                customHttpClient: null,
                dnsResolver: null);
        }

        internal static async Task<byte[]> GenerateQuestionsExportWorkbookCoreAsync(
            IReadOnlyList<QuestionBank> questions,
            string? webRootPath = null,
            IHttpClientFactory? httpClientFactory = null,
            HttpClient? customHttpClient = null,
            Func<string, CancellationToken, Task<IPAddress[]>>? dnsResolver = null)
        {
            using var workbook = new XLWorkbook();

            var ws = workbook.Worksheets.Add("MauNhapCauHoi");
            InitializeQuestionSheet(ws);

            var effectiveWebRoot = string.IsNullOrWhiteSpace(webRootPath)
                ? Path.Combine(Directory.GetCurrentDirectory(), "wwwroot")
                : webRootPath;

            HttpClient? ownedSafeHttp = null;
            try
            {
                int row = 2;
                foreach (var q in questions)
                {
                    ws.Cell(row, 1).Value = q.Content ?? string.Empty;
                    ws.Cell(row, 1).Style.Alignment.WrapText = true;
                    ws.Cell(row, 2).Value = q.OptionA ?? string.Empty;
                    ws.Cell(row, 2).Style.Alignment.WrapText = true;
                    ws.Cell(row, 3).Value = q.OptionB ?? string.Empty;
                    ws.Cell(row, 3).Style.Alignment.WrapText = true;
                    ws.Cell(row, 4).Value = q.OptionC ?? string.Empty;
                    ws.Cell(row, 4).Style.Alignment.WrapText = true;
                    ws.Cell(row, 5).Value = q.OptionD ?? string.Empty;
                    ws.Cell(row, 5).Style.Alignment.WrapText = true;
                    ws.Cell(row, 6).Value = NormalizeCorrectOption(q.CorrectOption);
                    ws.Cell(row, 7).Value = CanonicalizeCategory(q.Category);
                    ws.Cell(row, 8).Value = TryNormalizeLevel(q.Level, out var lvl) ? lvl : (q.Level ?? string.Empty);
                    ws.Cell(row, 9).Value = q.Explanation ?? string.Empty;
                    ws.Cell(row, 9).Style.Alignment.WrapText = true;

                    if (!string.IsNullOrWhiteSpace(q.ImageUrl))
                    {
                        bool isExternalUrl = Uri.TryCreate(q.ImageUrl, UriKind.Absolute, out var uri)
                            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
                        try
                        {
                            byte[]? imgBytes = null;
                            if (isExternalUrl && uri != null)
                            {
                                var httpClient = customHttpClient ?? (ownedSafeHttp ??= CreateSafeExternalImageHttpClient(dnsResolver));
                                imgBytes = await DownloadSafeExternalImageAsync(uri, httpClient, dnsResolver);
                            }
                            else
                            {
                                var relPath = q.ImageUrl.TrimStart('/', '\\');
                                var normalizedWebRoot = Path.GetFullPath(effectiveWebRoot)
                                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                                    + Path.DirectorySeparatorChar;
                                var pathComparison = OperatingSystem.IsWindows()
                                    ? StringComparison.OrdinalIgnoreCase
                                    : StringComparison.Ordinal;
                                var imgPath = Path.GetFullPath(Path.Combine(
                                    normalizedWebRoot,
                                    relPath.Replace('/', Path.DirectorySeparatorChar)
                                           .Replace('\\', Path.DirectorySeparatorChar)));
                                if (imgPath.StartsWith(normalizedWebRoot, pathComparison) &&
                                    File.Exists(imgPath))
                                {
                                    var fileInfo = new FileInfo(imgPath);
                                    var linkTarget = fileInfo.ResolveLinkTarget(returnFinalTarget: true);
                                    bool safeTarget = linkTarget == null ||
                                        Path.GetFullPath(linkTarget.FullName).StartsWith(normalizedWebRoot, pathComparison);
                                    if (safeTarget && fileInfo.Length > 0 && fileInfo.Length <= MaxImageBytes)
                                    {
                                        imgBytes = await File.ReadAllBytesAsync(imgPath);
                                    }
                                }
                            }

                            if (imgBytes != null && imgBytes.Length > 0 && TryDetectImageFormat(imgBytes, out _, out _))
                            {
                                using var imgStream = new MemoryStream(imgBytes);
                                ws.AddPicture(imgStream)
                                  .MoveTo(ws.Cell(row, 10))
                                  .WithSize(100, 100);
                                ws.Row(row).Height = 80;
                            }
                            else
                            {
                                ws.Cell(row, 10).Value = isExternalUrl ? q.ImageUrl : "Ảnh không tồn tại";
                            }
                        }
                        catch
                        {
                            ws.Cell(row, 10).Value = isExternalUrl ? q.ImageUrl : "Không nhúng được ảnh";
                        }
                    }

                    ws.Row(row).Style.Alignment.WrapText = true;
                    row++;
                }
            }
            finally
            {
                ownedSafeHttp?.Dispose();
            }

            AddGuideSheet(workbook);

            using var stream = new MemoryStream();
            workbook.SaveAs(stream);
            return stream.ToArray();
        }

        internal static HttpClient CreateSafeExternalImageHttpClient(
            Func<string, CancellationToken, Task<IPAddress[]>>? dnsResolver = null)
        {
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                ConnectTimeout = TimeSpan.FromSeconds(5),
                ConnectCallback = async (context, cancellationToken) =>
                {
                    var host = context.DnsEndPoint.Host;
                    var addresses = await ResolveAndValidateHostIpsAsync(host, dnsResolver, cancellationToken);

                    Exception? lastException = null;
                    foreach (var ip in addresses)
                    {
                        var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                        {
                            NoDelay = true
                        };
                        try
                        {
                            await socket.ConnectAsync(new IPEndPoint(ip, context.DnsEndPoint.Port), cancellationToken);
                            return new NetworkStream(socket, ownsSocket: true);
                        }
                        catch (Exception ex)
                        {
                            lastException = ex;
                            socket.Dispose();
                        }
                    }

                    throw lastException ?? new HttpRequestException($"Không thể kết nối tới host '{host}'.");
                }
            };

            return new HttpClient(handler)
            {
                Timeout = ExternalImageTimeout
            };
        }

        internal static bool IsBlockedIpAddress(IPAddress address)
        {
            if (address.IsIPv4MappedToIPv6)
            {
                address = address.MapToIPv4();
            }

            if (IPAddress.IsLoopback(address) ||
                address.Equals(IPAddress.Any) ||
                address.Equals(IPAddress.IPv6Any) ||
                address.Equals(IPAddress.None) ||
                address.Equals(IPAddress.Broadcast) ||
                address.Equals(IPAddress.IPv6None) ||
                address.Equals(IPAddress.IPv6Loopback))
            {
                return true;
            }

            if (address.AddressFamily == AddressFamily.InterNetwork)
            {
                var bytes = address.GetAddressBytes();
                byte b0 = bytes[0];
                byte b1 = bytes[1];
                byte b2 = bytes[2];

                if (b0 == 0) return true; // 0.0.0.0/8
                if (b0 == 10) return true; // 10.0.0.0/8 (RFC 1918)
                if (b0 == 100 && b1 >= 64 && b1 <= 127) return true; // 100.64.0.0/10 (CGNAT)
                if (b0 == 127) return true; // 127.0.0.0/8 (loopback)
                if (b0 == 169 && b1 == 254) return true; // 169.254.0.0/16 (link-local / cloud metadata)
                if (b0 == 172 && b1 >= 16 && b1 <= 31) return true; // 172.16.0.0/12 (RFC 1918)
                if (b0 == 192 && b1 == 0 && b2 == 0) return true; // 192.0.0.0/24
                if (b0 == 192 && b1 == 0 && b2 == 2) return true; // 192.0.2.0/24 (TEST-NET-1)
                if (b0 == 192 && b1 == 168) return true; // 192.168.0.0/16 (RFC 1918)
                if (b0 == 198 && (b1 == 18 || b1 == 19)) return true; // 198.18.0.0/15 (benchmarking)
                if (b0 == 198 && b1 == 51 && b2 == 100) return true; // 198.51.100.0/24 (TEST-NET-2)
                if (b0 == 203 && b1 == 0 && b2 == 113) return true; // 203.0.113.0/24 (TEST-NET-3)
                if (b0 >= 224) return true; // 224.0.0.0/4 multicast & 240.0.0.0/4 reserved
                return false;
            }

            if (address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (address.IsIPv6LinkLocal ||
                    address.IsIPv6Multicast ||
                    address.IsIPv6SiteLocal ||
                    address.IsIPv6Teredo ||
                    address.IsIPv6UniqueLocal)
                {
                    return true;
                }

                var bytes = address.GetAddressBytes();
                // fc00::/7 (Unique Local)
                if ((bytes[0] & 0xFE) == 0xFC) return true;
                // fe80::/10 (Link-local)
                if (bytes[0] == 0xFE && (bytes[1] & 0xC0) == 0x80) return true;
                // ff00::/8 (Multicast)
                if (bytes[0] == 0xFF) return true;
                // 2001:db8::/32 (Documentation)
                if (bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x0D && bytes[3] == 0xB8) return true;
                return false;
            }

            return true;
        }

        private static bool IsBlockedHostName(string host)
        {
            if (string.IsNullOrWhiteSpace(host)) return true;
            var trimmed = host.Trim().TrimEnd('.').ToLowerInvariant();
            if (trimmed == "localhost" ||
                trimmed.EndsWith(".localhost", StringComparison.Ordinal) ||
                trimmed.EndsWith(".local", StringComparison.Ordinal) ||
                trimmed.EndsWith(".internal", StringComparison.Ordinal) ||
                trimmed.EndsWith(".arpa", StringComparison.Ordinal))
            {
                return true;
            }

            // Single-label non-IP hostnames (e.g. "redis", "sqlserver", "metadata")
            if (!IPAddress.TryParse(trimmed, out _) && !trimmed.Contains('.', StringComparison.Ordinal))
            {
                return true;
            }

            return false;
        }

        internal static async Task<IPAddress[]> ResolveAndValidateHostIpsAsync(
            string host,
            Func<string, CancellationToken, Task<IPAddress[]>>? dnsResolver = null,
            CancellationToken cancellationToken = default)
        {
            if (IsBlockedHostName(host))
            {
                throw new InvalidOperationException($"Host '{host}' bị chặn vì thuộc phạm vi nội bộ.");
            }

            IPAddress[] addresses;
            if (IPAddress.TryParse(host, out var literalIp))
            {
                addresses = new[] { literalIp };
            }
            else
            {
                addresses = dnsResolver != null
                    ? await dnsResolver(host, cancellationToken)
                    : await Dns.GetHostAddressesAsync(host, cancellationToken);
            }

            if (addresses == null || addresses.Length == 0)
            {
                throw new InvalidOperationException($"Không thể phân giải địa chỉ IP cho '{host}'.");
            }

            foreach (var ip in addresses)
            {
                if (IsBlockedIpAddress(ip))
                {
                    throw new InvalidOperationException($"Địa chỉ IP '{ip}' của host '{host}' bị chặn để chống SSRF.");
                }
            }

            return addresses;
        }

        internal static async Task<byte[]?> DownloadSafeExternalImageAsync(
            Uri initialUri,
            HttpClient httpClient,
            Func<string, CancellationToken, Task<IPAddress[]>>? dnsResolver = null,
            CancellationToken cancellationToken = default)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(ExternalImageTimeout);

            var currentUri = initialUri;
            for (int hop = 0; hop <= MaxExternalImageRedirects; hop++)
            {
                if (currentUri == null ||
                    !currentUri.IsAbsoluteUri ||
                    (currentUri.Scheme != Uri.UriSchemeHttp && currentUri.Scheme != Uri.UriSchemeHttps) ||
                    !string.IsNullOrEmpty(currentUri.UserInfo))
                {
                    return null;
                }

                await ResolveAndValidateHostIpsAsync(currentUri.DnsSafeHost, dnsResolver, cts.Token);

                using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
                using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);

                int statusCode = (int)response.StatusCode;
                if (statusCode is 301 or 302 or 303 or 307 or 308)
                {
                    if (hop == MaxExternalImageRedirects) return null;
                    var location = response.Headers.Location;
                    if (location == null) return null;
                    currentUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                {
                    return null;
                }

                if (response.Content.Headers.ContentLength.HasValue &&
                    response.Content.Headers.ContentLength.Value > MaxImageBytes)
                {
                    return null;
                }

                await using var responseStream = await response.Content.ReadAsStreamAsync(cts.Token);
                var bytes = await ReadStreamBytesWithLimitAsync(responseStream, MaxImageBytes, cts.Token);
                if (bytes == null || bytes.Length == 0 || !TryDetectImageFormat(bytes, out _, out _))
                {
                    return null;
                }

                return bytes;
            }

            return null;
        }

        private static async Task<byte[]?> ReadStreamBytesWithLimitAsync(
            Stream stream,
            int maxBytes,
            CancellationToken cancellationToken)
        {
            var buffer = new byte[81920];
            using var ms = new MemoryStream();
            int totalRead = 0;
            while (true)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken);
                if (read == 0) break;

                totalRead += read;
                if (totalRead > maxBytes)
                {
                    return null;
                }
                ms.Write(buffer, 0, read);
            }
            return ms.ToArray();
        }

        private static string NormalizeHeaderKey(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            var cleaned = raw.Replace("(*)", "", StringComparison.Ordinal)
                             .Replace("*", "", StringComparison.Ordinal)
                             .Replace(":", "", StringComparison.Ordinal);
            return NormalizeText(cleaned).ToLowerInvariant();
        }

        private static string? ResolveFieldByHeader(string normalizedHeader)
        {
            return normalizedHeader switch
            {
                "nội dung câu hỏi" or "noi dung cau hoi" or "nội dung" or "noi dung" or "câu hỏi" or "cau hoi" or "content" or "question" => "content",
                "đáp án a" or "dap an a" or "phương án a" or "phuong an a" or "option a" or "optiona" or "a" => "optionA",
                "đáp án b" or "dap an b" or "phương án b" or "phuong an b" or "option b" or "optionb" or "b" => "optionB",
                "đáp án c" or "dap an c" or "phương án c" or "phuong an c" or "option c" or "optionc" or "c" => "optionC",
                "đáp án d" or "dap an d" or "phương án d" or "phuong an d" or "option d" or "optiond" or "d" => "optionD",
                "đáp án đúng" or "dap an dung" or "đáp án" or "dap an" or "correctoption" or "correct option" or "correct answer" or "answer" => "correctOption",
                "danh mục" or "danh muc" or "chủ đề" or "chu de" or "môn học" or "mon hoc" or "category" => "category",
                "độ khó" or "do kho" or "cấp độ" or "cap do" or "mức độ" or "muc do" or "level" => "level",
                "giải thích" or "giai thich" or "explanation" => "explanation",
                "ảnh" or "anh" or "hình ảnh" or "hinh anh" or "image"
                    or "đường dẫn ảnh" or "duong dan anh" or "link ảnh" or "link anh" or "imageurl" or "image url" => "image",
                _ => null
            };
        }

        private static ZipArchiveEntry? GetZipEntryIgnoreCase(ZipArchive archive, string path)
        {
            var normalized = path.Replace('\\', '/').TrimStart('/');
            return archive.Entries.FirstOrDefault(e =>
                string.Equals(e.FullName.Replace('\\', '/'), normalized, StringComparison.OrdinalIgnoreCase));
        }

        private static bool TryParseCellAddress(string cellRef, out int col, out int row)
        {
            col = 0;
            row = 0;
            if (string.IsNullOrWhiteSpace(cellRef)) return false;

            int i = 0;
            while (i < cellRef.Length && char.IsLetter(cellRef[i]))
            {
                col = col * 26 + (char.ToUpperInvariant(cellRef[i]) - 'A' + 1);
                i++;
            }

            if (col <= 0 || i >= cellRef.Length) return false;
            return int.TryParse(cellRef[i..], out row) && row > 0;
        }

        private static string NormalizeZipTarget(string baseDir, string target)
        {
            var cleaned = target.Replace('\\', '/');
            if (cleaned.StartsWith("/")) return cleaned.TrimStart('/');
            var parts = (baseDir.TrimEnd('/') + "/" + cleaned).Split('/', StringSplitOptions.RemoveEmptyEntries);
            var stack = new Stack<string>();
            foreach (var p in parts)
            {
                if (p == ".") continue;
                if (p == "..")
                {
                    if (stack.Count > 0) stack.Pop();
                }
                else
                {
                    stack.Push(p);
                }
            }
            return string.Join('/', stack.Reverse());
        }

        private static readonly XmlReaderSettings SafeXmlReaderSettings = new()
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersFromEntities = 0,
            MaxCharactersInDocument = 20_000_000
        };

        private static XDocument LoadSafeXmlDocument(Stream stream)
        {
            using var reader = XmlReader.Create(stream, SafeXmlReaderSettings);
            return XDocument.Load(reader);
        }

        internal static bool TryCopyStreamWithLimit(Stream source, Stream destination, long maxBytes)
        {
            var buffer = new byte[81920];
            long total = 0;
            while (true)
            {
                int read = source.Read(buffer, 0, buffer.Length);
                if (read == 0) break;
                total += read;
                if (total > maxBytes) return false;
                destination.Write(buffer, 0, read);
            }
            return true;
        }

        private static byte[] ReadBytesCapped(Stream source, int maxBytes)
        {
            var buffer = new byte[81920];
            using var ms = new MemoryStream();
            int total = 0;
            while (true)
            {
                int toRead = Math.Min(buffer.Length, maxBytes - total);
                if (toRead <= 0) break;
                int read = source.Read(buffer, 0, toRead);
                if (read == 0) break;
                ms.Write(buffer, 0, read);
                total += read;
            }
            return ms.ToArray();
        }

        internal static bool ValidateExcelZipArchive(Stream zipStream, out string? errorMessage)
        {
            errorMessage = null;
            try
            {
                zipStream.Position = 0;
                using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: true);

                if (archive.Entries.Count == 0)
                {
                    errorMessage = "File Excel không hợp lệ hoặc không chứa dữ liệu.";
                    return false;
                }

                if (archive.Entries.Count > MaxZipEntryCount)
                {
                    errorMessage = $"File Excel chứa quá nhiều thành phần nén ({archive.Entries.Count} > {MaxZipEntryCount}) và đã bị từ chối.";
                    return false;
                }

                long totalUncompressed = 0;
                bool hasAbnormalRatio = false;
                var scratch = new byte[81920];

                foreach (var entry in archive.Entries)
                {
                    if (entry.Length > MaxZipSingleEntryBytes)
                    {
                        errorMessage = "Một thành phần trong file Excel vượt quá dung lượng giải nén tối đa cho phép (25MB).";
                        return false;
                    }

                    // Stream-read actual decompressed bytes to defeat spoofed ZIP header sizes
                    long entryActual = 0;
                    using var entryStream = entry.Open();
                    while (true)
                    {
                        int read = entryStream.Read(scratch, 0, scratch.Length);
                        if (read == 0) break;
                        entryActual += read;
                        if (entryActual > MaxZipSingleEntryBytes)
                        {
                            errorMessage = "Một thành phần trong file Excel vượt quá dung lượng giải nén tối đa cho phép (25MB).";
                            return false;
                        }

                        totalUncompressed += read;
                        if (totalUncompressed > MaxZipTotalUncompressedBytes)
                        {
                            errorMessage = "Tổng dung lượng giải nén của file Excel vượt quá giới hạn an toàn (100MB).";
                            return false;
                        }
                    }

                    if (entryActual > 0 && entry.CompressedLength <= 0)
                    {
                        errorMessage = "Cấu trúc nén của file Excel không hợp lệ.";
                        return false;
                    }

                    if (entry.CompressedLength > 0 &&
                        entryActual > MinBytesForCompressionRatioCheck &&
                        ((double)entryActual / entry.CompressedLength) > MaxZipCompressionRatio)
                    {
                        hasAbnormalRatio = true;
                    }
                }

                if (hasAbnormalRatio)
                {
                    errorMessage = "Tỷ lệ nén của một thành phần trong file Excel vượt quá giới hạn an toàn.";
                    return false;
                }

                return true;
            }
            catch (InvalidDataException)
            {
                errorMessage = "File Excel không đúng định dạng nén .xlsx hoặc đã bị hỏng.";
                return false;
            }
            catch (Exception)
            {
                errorMessage = "Không thể kiểm tra cấu trúc nén của file Excel.";
                return false;
            }
            finally
            {
                if (zipStream.CanSeek) zipStream.Position = 0;
            }
        }

        /// <summary>
        /// Trích xuất ảnh chèn theo kiểu Excel 365 "Place in Cell" (xl/metadata.xml + xl/richData/*).
        /// </summary>
        private static Dictionary<int, byte[]> ExtractInCellImagesByRow(
            Stream zipStream,
            string targetSheetName,
            int? preferredImageCol)
        {
            var result = new Dictionary<int, byte[]>();
            try
            {
                zipStream.Position = 0;
                using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: true);

                var metadataEntry = GetZipEntryIgnoreCase(archive, "xl/metadata.xml");
                var richValueEntry = GetZipEntryIgnoreCase(archive, "xl/richData/rdrichvalue.xml");
                var richRelEntry = GetZipEntryIgnoreCase(archive, "xl/richData/richValueRel.xml");
                var richRelRelsEntry = GetZipEntryIgnoreCase(archive, "xl/richData/_rels/richValueRel.xml.rels");
                var workbookEntry = GetZipEntryIgnoreCase(archive, "xl/workbook.xml");
                var workbookRelsEntry = GetZipEntryIgnoreCase(archive, "xl/_rels/workbook.xml.rels");

                if (metadataEntry == null || richValueEntry == null ||
                    richRelEntry == null || richRelRelsEntry == null ||
                    workbookEntry == null || workbookRelsEntry == null)
                {
                    return result;
                }

                XDocument wbDoc, wbRelsDoc;
                using (var s = workbookEntry.Open()) wbDoc = LoadSafeXmlDocument(s);
                using (var s = workbookRelsEntry.Open()) wbRelsDoc = LoadSafeXmlDocument(s);

                var sheetElem = wbDoc.Descendants()
                    .FirstOrDefault(e => e.Name.LocalName == "sheet" &&
                                         string.Equals(e.Attribute("name")?.Value, targetSheetName, StringComparison.OrdinalIgnoreCase))
                    ?? wbDoc.Descendants().FirstOrDefault(e => e.Name.LocalName == "sheet");

                var sheetRid = sheetElem?.Attributes()
                    .FirstOrDefault(a => a.Name.LocalName == "id")?.Value;
                if (string.IsNullOrEmpty(sheetRid)) return result;

                var sheetTarget = wbRelsDoc.Descendants()
                    .FirstOrDefault(e => e.Name.LocalName == "Relationship" &&
                                         e.Attribute("Id")?.Value == sheetRid)
                    ?.Attribute("Target")?.Value;
                if (string.IsNullOrEmpty(sheetTarget)) return result;

                var sheetXmlPath = NormalizeZipTarget("xl", sheetTarget);
                var sheetEntry = GetZipEntryIgnoreCase(archive, sheetXmlPath);
                if (sheetEntry == null) return result;

                XDocument richRelRelsDoc;
                using (var s = richRelRelsEntry.Open()) richRelRelsDoc = LoadSafeXmlDocument(s);
                var relIdToTarget = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var rel in richRelRelsDoc.Descendants().Where(e => e.Name.LocalName == "Relationship"))
                {
                    var id = rel.Attribute("Id")?.Value;
                    var target = rel.Attribute("Target")?.Value;
                    if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(target))
                    {
                        relIdToTarget[id] = NormalizeZipTarget("xl/richData", target);
                    }
                }

                XDocument richRelDoc;
                using (var s = richRelEntry.Open()) richRelDoc = LoadSafeXmlDocument(s);
                var relIdxToRid = richRelDoc.Descendants()
                    .Where(e => e.Name.LocalName == "rel")
                    .Select(e => e.Attributes().FirstOrDefault(a => a.Name.LocalName == "id")?.Value ?? string.Empty)
                    .ToList();

                int? localImageStructIdx = null;
                int localImageValuePos = 0;
                var structEntry = GetZipEntryIgnoreCase(archive, "xl/richData/rdrichvaluestructure.xml");
                if (structEntry != null)
                {
                    XDocument structDoc;
                    using (var s = structEntry.Open()) structDoc = LoadSafeXmlDocument(s);
                    var structs = structDoc.Descendants().Where(e => e.Name.LocalName == "s").ToList();
                    for (int si = 0; si < structs.Count; si++)
                    {
                        if (string.Equals(structs[si].Attribute("t")?.Value, "_localImage", StringComparison.OrdinalIgnoreCase))
                        {
                            localImageStructIdx = si;
                            var keys = structs[si].Elements().Where(e => e.Name.LocalName == "k").ToList();
                            var keyIdx = keys.FindIndex(k =>
                                string.Equals(k.Attribute("n")?.Value, "_rvRel:LocalImageIdentifier", StringComparison.OrdinalIgnoreCase));
                            if (keyIdx >= 0) localImageValuePos = keyIdx;
                            break;
                        }
                    }
                }

                XDocument richValDoc;
                using (var s = richValueEntry.Open()) richValDoc = LoadSafeXmlDocument(s);
                var rvList = richValDoc.Descendants().Where(e => e.Name.LocalName == "rv").ToList();

                XDocument metaDoc;
                using (var s = metadataEntry.Open()) metaDoc = LoadSafeXmlDocument(s);

                var metaTypes = metaDoc.Descendants()
                    .FirstOrDefault(e => e.Name.LocalName == "metadataTypes")
                    ?.Elements().Where(e => e.Name.LocalName == "metadataType").ToList()
                    ?? new List<XElement>();
                int xlRichTypeIdx = metaTypes.FindIndex(e =>
                    string.Equals(e.Attribute("name")?.Value, "XLRICHVALUE", StringComparison.OrdinalIgnoreCase)) + 1;
                if (xlRichTypeIdx <= 0) xlRichTypeIdx = 1;

                var valueMetadataBlocks = metaDoc.Descendants()
                    .FirstOrDefault(e => e.Name.LocalName == "valueMetadata")
                    ?.Elements().Where(e => e.Name.LocalName == "bk").ToList()
                    ?? new List<XElement>();

                var futureMetaBlocks = metaDoc.Descendants()
                    .FirstOrDefault(e => e.Name.LocalName == "futureMetadata" &&
                                         string.Equals(e.Attribute("name")?.Value, "XLRICHVALUE", StringComparison.OrdinalIgnoreCase))
                    ?.Elements().Where(e => e.Name.LocalName == "bk").ToList()
                    ?? new List<XElement>();

                byte[]? ResolveBytesByVm(int vmOneBased)
                {
                    if (vmOneBased < 1 || vmOneBased > valueMetadataBlocks.Count) return null;
                    var bk = valueMetadataBlocks[vmOneBased - 1];
                    var rc = bk.Elements().FirstOrDefault(e =>
                        e.Name.LocalName == "rc" &&
                        int.TryParse(e.Attribute("t")?.Value, out int tVal) &&
                        tVal == xlRichTypeIdx);
                    if (rc == null || !int.TryParse(rc.Attribute("v")?.Value, out int futureIdx)) return null;
                    if (futureIdx < 0 || futureIdx >= futureMetaBlocks.Count) return null;

                    var rvb = futureMetaBlocks[futureIdx].Descendants()
                        .FirstOrDefault(e => e.Name.LocalName == "rvb");
                    if (rvb == null || !int.TryParse(rvb.Attribute("i")?.Value, out int rvIdx)) return null;
                    if (rvIdx < 0 || rvIdx >= rvList.Count) return null;

                    var rv = rvList[rvIdx];
                    if (localImageStructIdx.HasValue &&
                        int.TryParse(rv.Attribute("s")?.Value, out int sVal) &&
                        sVal != localImageStructIdx.Value)
                    {
                        return null;
                    }

                    var vals = rv.Elements().Where(e => e.Name.LocalName == "v").ToList();
                    if (localImageValuePos < 0 || localImageValuePos >= vals.Count) return null;
                    if (!int.TryParse(vals[localImageValuePos].Value, out int relIdx)) return null;
                    if (relIdx < 0 || relIdx >= relIdxToRid.Count) return null;

                    var rId = relIdxToRid[relIdx];
                    if (!relIdToTarget.TryGetValue(rId, out var mediaPath)) return null;

                    var mediaEntry = GetZipEntryIgnoreCase(archive, mediaPath);
                    if (mediaEntry == null) return null;

                    using var mediaStream = mediaEntry.Open();
                    return ReadBytesCapped(mediaStream, MaxImageBytes + 1);
                }

                XDocument sheetDoc;
                using (var s = sheetEntry.Open()) sheetDoc = LoadSafeXmlDocument(s);

                var bestColByRow = new Dictionary<int, int>();
                foreach (var c in sheetDoc.Descendants().Where(e => e.Name.LocalName == "c"))
                {
                    var vmStr = c.Attribute("vm")?.Value;
                    var cellRef = c.Attribute("r")?.Value;
                    if (string.IsNullOrEmpty(vmStr) || string.IsNullOrEmpty(cellRef)) continue;
                    if (!int.TryParse(vmStr, out int vmIdx)) continue;
                    if (!TryParseCellAddress(cellRef, out int col, out int row) || row < 2) continue;

                    bool hasBetterCol = preferredImageCol.HasValue && col == preferredImageCol.Value;
                    if (bestColByRow.TryGetValue(row, out int prevCol))
                    {
                        if (!hasBetterCol || prevCol == preferredImageCol!.Value) continue;
                    }

                    var imgBytes = ResolveBytesByVm(vmIdx);
                    if (imgBytes != null && imgBytes.Length > 0)
                    {
                        result[row] = imgBytes;
                        bestColByRow[row] = col;
                    }
                }
            }
            catch
            {
                // Bỏ qua nếu XML richData không khớp, tránh làm hỏng import các dòng text bình thường
            }
            return result;
        }

        public static ExcelImportParseResult ParseExcelWorkbook(
            Stream stream,
            string? defaultCategory,
            string? defaultLevel)
        {
            var parseResult = new ExcelImportParseResult();

            using var excelBuffer = new MemoryStream();
            if (stream.CanSeek) stream.Position = 0;
            if (!TryCopyStreamWithLimit(stream, excelBuffer, MaxImportFileBytes))
            {
                parseResult.HeaderError = "File Excel vượt quá dung lượng tối đa 20MB.";
                return parseResult;
            }
            excelBuffer.Position = 0;

            if (!ValidateExcelZipArchive(excelBuffer, out var zipError))
            {
                parseResult.HeaderError = zipError;
                return parseResult;
            }
            excelBuffer.Position = 0;

            using var workbook = new XLWorkbook(excelBuffer);
            var worksheet = workbook.Worksheets.FirstOrDefault(w =>
                string.Equals(w.Name, "MauNhapCauHoi", StringComparison.OrdinalIgnoreCase))
                ?? workbook.Worksheets.FirstOrDefault();

            if (worksheet == null)
            {
                parseResult.HeaderError = "File Excel không có sheet dữ liệu nào.";
                return parseResult;
            }

            var lastUsedRow = worksheet.LastRowUsed()?.RowNumber() ?? 0;
            var lastCol = worksheet.LastColumnUsed()?.ColumnNumber() ?? 0;

            if (lastUsedRow < 1 || lastCol < 1)
            {
                parseResult.HeaderError = "File Excel trống. Vui lòng tải file mẫu và nhập câu hỏi.";
                return parseResult;
            }

            var columnMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int col = 1; col <= lastCol; col++)
            {
                var headerText = NormalizeHeaderKey(worksheet.Cell(1, col).GetFormattedString());
                if (string.IsNullOrEmpty(headerText)) continue;

                var field = ResolveFieldByHeader(headerText);
                if (field != null && !columnMap.ContainsKey(field))
                {
                    columnMap[field] = col;
                }
            }

            var missingHeaders = new List<string>();
            if (!columnMap.ContainsKey("content")) missingHeaders.Add("Nội dung câu hỏi (*)");
            if (!columnMap.ContainsKey("optionA")) missingHeaders.Add("Đáp án A (*)");
            if (!columnMap.ContainsKey("optionB")) missingHeaders.Add("Đáp án B (*)");
            if (!columnMap.ContainsKey("correctOption")) missingHeaders.Add("Đáp án đúng (*)");

            if (missingHeaders.Count > 0)
            {
                parseResult.HeaderError = $"Thiếu cột bắt buộc ở dòng tiêu đề: {string.Join(", ", missingHeaders)}. Vui lòng dùng đúng file mẫu Excel.";
                return parseResult;
            }

            // 1) Ảnh nổi (Place over Cells) qua ClosedXML
            int? imageCol = columnMap.TryGetValue("image", out var ic) ? ic : null;
            var embeddedImagesByRow = new Dictionary<int, byte[]>();
            var floatingColByRow = new Dictionary<int, int>();
            foreach (var pic in worksheet.Pictures)
            {
                var cell = pic.TopLeftCell;
                if (cell == null) continue;
                int picRow = cell.Address.RowNumber;
                if (picRow < 2) continue;

                int picCol = cell.Address.ColumnNumber;
                bool isPreferredCol = imageCol.HasValue && picCol == imageCol.Value;
                if (floatingColByRow.TryGetValue(picRow, out int prevCol))
                {
                    if (!isPreferredCol || prevCol == imageCol!.Value) continue;
                }

                try
                {
                    using var picStream = pic.ImageStream;
                    if (picStream == null) continue;
                    if (picStream.CanSeek) picStream.Position = 0;
                    var bytes = ReadBytesCapped(picStream, MaxImageBytes + 1);
                    if (bytes.Length > 0)
                    {
                        embeddedImagesByRow[picRow] = bytes;
                        floatingColByRow[picRow] = picCol;
                    }
                }
                catch
                {
                    // Sẽ xử lý nếu ảnh lỗi ở bước đọc
                }
            }

            // 2) Ảnh trong ô (Place in Cell - Excel 365 / RichData)
            var inCellImages = ExtractInCellImagesByRow(excelBuffer, worksheet.Name, imageCol);
            foreach (var (picRow, bytes) in inCellImages)
            {
                if (!embeddedImagesByRow.ContainsKey(picRow))
                {
                    embeddedImagesByRow[picRow] = bytes;
                }
            }

            var lastPicRow = embeddedImagesByRow.Count > 0 ? embeddedImagesByRow.Keys.Max() : 0;
            var lastRow = Math.Max(lastUsedRow, lastPicRow);

            string ReadCell(int row, string key)
            {
                if (!columnMap.TryGetValue(key, out var col)) return string.Empty;
                return worksheet.Cell(row, col).GetFormattedString()?.Trim() ?? string.Empty;
            }

            var seenSignatures = new Dictionary<string, int>(StringComparer.Ordinal);
            var effectiveDefaultLevel = string.IsNullOrWhiteSpace(defaultLevel) ? "Sơ cấp" : defaultLevel;

            for (int row = 2; row <= lastRow; row++)
            {
                var rawContent = ReadCell(row, "content");
                var rawA = ReadCell(row, "optionA");
                var rawB = ReadCell(row, "optionB");
                var rawC = ReadCell(row, "optionC");
                var rawD = ReadCell(row, "optionD");
                var rawCorrect = ReadCell(row, "correctOption");
                var rawCategory = ReadCell(row, "category");
                var rawLevel = ReadCell(row, "level");
                var rawExplanation = ReadCell(row, "explanation");
                var rawImageCell = ReadCell(row, "image");
                bool hasPicture = embeddedImagesByRow.TryGetValue(row, out var rowImgBytes);

                // Bỏ qua các giá trị placeholder khi ô Ảnh chứa ảnh nhúng hoặc báo lỗi export
                string? cellImageUrl = rawImageCell;
                if (string.IsNullOrWhiteSpace(cellImageUrl) ||
                    string.Equals(cellImageUrl, "Ảnh không tồn tại", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(cellImageUrl, "Không nhúng được ảnh", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(cellImageUrl, "#VALUE!", StringComparison.OrdinalIgnoreCase) ||
                    (hasPicture && string.Equals(cellImageUrl, "0", StringComparison.Ordinal)))
                {
                    cellImageUrl = null;
                }

                bool isRowEmpty = string.IsNullOrWhiteSpace(rawContent)
                    && string.IsNullOrWhiteSpace(rawA)
                    && string.IsNullOrWhiteSpace(rawB)
                    && string.IsNullOrWhiteSpace(rawC)
                    && string.IsNullOrWhiteSpace(rawD)
                    && string.IsNullOrWhiteSpace(rawCorrect)
                    && string.IsNullOrWhiteSpace(rawCategory)
                    && string.IsNullOrWhiteSpace(rawLevel)
                    && string.IsNullOrWhiteSpace(rawExplanation)
                    && string.IsNullOrWhiteSpace(cellImageUrl)
                    && !hasPicture;

                if (isRowEmpty) continue;

                if (parseResult.Rows.Count >= MaxImportRows)
                {
                    parseResult.HeaderError = $"File Excel vượt quá giới hạn tối đa {MaxImportRows} câu hỏi mỗi lần import.";
                    return parseResult;
                }

                var effectiveCategory = string.IsNullOrWhiteSpace(rawCategory) ? defaultCategory : rawCategory;
                var effectiveLevel = string.IsNullOrWhiteSpace(rawLevel) ? effectiveDefaultLevel : rawLevel;

                var validated = ValidateAndNormalize(
                    rawContent,
                    rawA,
                    rawB,
                    rawC,
                    rawD,
                    rawCorrect,
                    effectiveCategory,
                    effectiveLevel,
                    rawExplanation,
                    cellImageUrl);

                string? imageBase64 = null;
                string? imageMimeType = null;
                string? imageExtension = null;
                string? imageSha256 = null;
                var imageErrors = new List<string>();

                if (hasPicture && !string.IsNullOrWhiteSpace(cellImageUrl))
                {
                    imageErrors.Add("Ô 'Ảnh' đang vừa có hình ảnh nhúng vừa có nội dung chữ/đường dẫn. Vui lòng chỉ giữ lại hình ảnh hoặc đường dẫn.");
                }
                else if (hasPicture && rowImgBytes != null)
                {
                    if (rowImgBytes.Length > MaxImageBytes)
                    {
                        imageErrors.Add("Ảnh nhúng trong Excel vượt quá dung lượng tối đa 5MB.");
                    }
                    else if (!TryDetectImageFormat(rowImgBytes, out var ext, out var mime))
                    {
                        imageErrors.Add("Ảnh nhúng trong Excel chỉ hỗ trợ định dạng PNG, JPG, GIF hoặc WEBP.");
                    }
                    else
                    {
                        imageBase64 = Convert.ToBase64String(rowImgBytes);
                        imageExtension = ext;
                        imageMimeType = mime;
                        imageSha256 = ComputeSha256Hex(rowImgBytes);
                    }
                }

                var previewRow = new ExcelImportPreviewRowDto
                {
                    RowNumber = row,
                    Content = validated.Content,
                    OptionA = validated.OptionA,
                    OptionB = validated.OptionB,
                    OptionC = validated.OptionC,
                    OptionD = validated.OptionD,
                    CorrectOption = validated.CorrectOption,
                    Category = validated.Category,
                    Level = validated.Level,
                    Explanation = validated.Explanation,
                    ImageUrl = validated.ImageUrl,
                    ImageBase64 = imageBase64,
                    ImageMimeType = imageMimeType,
                    ImageExtension = imageExtension,
                    ImageSha256 = imageSha256
                };

                var allErrors = new List<string>(validated.Errors);
                allErrors.AddRange(imageErrors);

                if (allErrors.Count > 0)
                {
                    previewRow.Status = "invalid";
                    previewRow.Message = string.Join(" ", allErrors);
                }
                else
                {
                    var imageToken = validated.ImageUrl
                        ?? (imageSha256 != null ? $"embedded:{imageSha256}" : null);

                    var sig = BuildDuplicateSignature(
                        validated.Content,
                        validated.OptionA,
                        validated.OptionB,
                        validated.OptionC,
                        validated.OptionD,
                        imageToken);

                    if (seenSignatures.TryGetValue(sig, out int firstRow))
                    {
                        previewRow.Status = "duplicate_in_file";
                        previewRow.DuplicateRowNumber = firstRow;
                        previewRow.Message = $"Trùng hoàn toàn với dòng {firstRow} trong file Excel.";
                    }
                    else
                    {
                        seenSignatures[sig] = row;
                        previewRow.Status = "valid";
                        previewRow.Message = "Hợp lệ";
                    }
                }

                parseResult.Rows.Add(previewRow);
            }

            if (parseResult.Rows.Count == 0)
            {
                parseResult.HeaderError = "Không tìm thấy dòng dữ liệu câu hỏi nào trong file Excel.";
            }

            return parseResult;
        }
    }
}
