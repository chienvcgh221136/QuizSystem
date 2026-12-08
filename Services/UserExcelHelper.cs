using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Mail;
using System.Text;
using System.Text.RegularExpressions;
using ClosedXML.Excel;

namespace QuizApi.Services
{
    public sealed class UserExcelImportPreviewRowDto
    {
        public int RowNumber { get; set; }
        /// <summary>
        /// valid | invalid | duplicate_in_file | duplicate_in_db
        /// </summary>
        public string Status { get; set; } = "valid";
        public string Message { get; set; } = string.Empty;
        public int? DuplicateRowNumber { get; set; }
        public string Username { get; set; } = string.Empty;
        public string FullName { get; set; } = string.Empty;
        public string? Email { get; set; }
        public string Role { get; set; } = "User";
        public bool HasCustomPassword { get; set; }
        /// <summary>
        /// custom | default
        /// </summary>
        public string PasswordSource { get; set; } = "default";
    }

    public sealed class UserExcelParseResult
    {
        public string? HeaderError { get; set; }
        public int TotalRows { get; set; }
        public List<UserExcelImportPreviewRowDto> Rows { get; } = new();
    }

    internal sealed class UserExcelCommitCandidate
    {
        public int RowNumber { get; init; }
        public string Username { get; init; } = string.Empty;
        public string FullName { get; init; } = string.Empty;
        public string? Email { get; init; }
        public string Role { get; init; } = "User";
        public string PlainPassword { get; init; } = string.Empty;
    }

    internal sealed class UserExcelCommitParseResult
    {
        public string? ErrorMessage { get; set; }
        public List<UserExcelCommitCandidate> Candidates { get; } = new();
    }

    public static class UserExcelHelper
    {
        public const int MaxImportRows = 1000;
        public const long MaxImportFileBytes = 5 * 1024 * 1024; // 5 MB
        public const int MinUsernameLength = 3;
        public const int MaxUsernameLength = 50;
        public const int MaxFullNameLength = 100;
        public const int MaxEmailLength = 150;
        public const int MinPasswordLength = 6;
        public const int MaxPasswordUtf8Bytes = 72;

        private static readonly Regex UsernamePattern = new(@"^[A-Za-z0-9._@-]+$", RegexOptions.Compiled);

        private static readonly Dictionary<string, string> HeaderAliasMap = new(StringComparer.OrdinalIgnoreCase)
        {
            ["username"] = "username",
            ["ten dang nhap"] = "username",
            ["ma hoc sinh"] = "username",
            ["mahocsinh"] = "username",
            ["tai khoan"] = "username",
            ["taikhoan"] = "username",

            ["fullname"] = "fullName",
            ["full name"] = "fullName",
            ["ho va ten"] = "fullName",
            ["ho ten"] = "fullName",
            ["hovaten"] = "fullName",
            ["hoten"] = "fullName",
            ["ten hoc sinh"] = "fullName",
            ["tenhocsinh"] = "fullName",

            ["email"] = "email",
            ["thu dien tu"] = "email",

            ["password"] = "password",
            ["mat khau"] = "password",
            ["matkhau"] = "password",

            ["role"] = "role",
            ["vai tro"] = "role",
            ["vaitro"] = "role",
            ["quyen"] = "role"
        };

        private static string GetFieldDisplayName(string field) => field switch
        {
            "username" => "Tên đăng nhập (Username)",
            "fullName" => "Họ và tên (FullName)",
            "email" => "Email",
            "password" => "Mật khẩu (Password)",
            "role" => "Vai trò (Role)",
            _ => field
        };

        public static string? ValidateDefaultPassword(string? defaultPassword)
        {
            if (string.IsNullOrWhiteSpace(defaultPassword))
            {
                return "Mật khẩu mặc định không được để trống.";
            }

            if (defaultPassword.Length < MinPasswordLength)
            {
                return $"Mật khẩu mặc định phải có ít nhất {MinPasswordLength} ký tự.";
            }

            if (Encoding.UTF8.GetByteCount(defaultPassword) > MaxPasswordUtf8Bytes)
            {
                return $"Mật khẩu mặc định không được vượt quá {MaxPasswordUtf8Bytes} byte UTF-8.";
            }

            return null;
        }

        public static bool IsValidPlainEmail(string? email)
        {
            if (string.IsNullOrWhiteSpace(email)) return false;
            if (email.Any(char.IsWhiteSpace)) return false;
            if (email.Contains('<') || email.Contains('>') || email.Contains('"')) return false;
            if (!MailAddress.TryCreate(email, out var addr)) return false;
            if (!string.Equals(addr.Address, email, StringComparison.OrdinalIgnoreCase)) return false;
            if (string.IsNullOrWhiteSpace(addr.Host) || !addr.Host.Contains('.') || addr.Host.StartsWith('.') || addr.Host.EndsWith('.'))
            {
                return false;
            }
            return true;
        }

        public static byte[] GenerateImportTemplate()
        {
            using var workbook = new XLWorkbook();

            var ws = workbook.Worksheets.Add("Users");
            var headers = new[]
            {
                "Tên đăng nhập (*)",
                "Họ và tên (*)",
                "Email",
                "Mật khẩu",
                "Vai trò"
            };

            for (int c = 0; c < headers.Length; c++)
            {
                var cell = ws.Cell(1, c + 1);
                cell.Value = headers[c];
                cell.Style.Font.Bold = true;
                cell.Style.Font.FontColor = XLColor.White;
                cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#0f766e");
                cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
            }
            ws.Row(1).Height = 24;

            // 2 sample student rows
            ws.Cell(2, 1).Value = "hs2026001";
            ws.Cell(2, 2).Value = "Nguyễn Văn An";
            ws.Cell(2, 3).Value = "an.nguyen@example.com";
            ws.Cell(2, 4).Value = "";
            ws.Cell(2, 5).Value = "User";

            ws.Cell(3, 1).Value = "hs2026002";
            ws.Cell(3, 2).Value = "Trần Thị Bình";
            ws.Cell(3, 3).Value = "binh.tran@example.com";
            ws.Cell(3, 4).Value = "HocSinh@2026";
            ws.Cell(3, 5).Value = "Học sinh";

            ws.Column(1).Width = 24;
            ws.Column(2).Width = 28;
            ws.Column(3).Width = 30;
            ws.Column(4).Width = 20;
            ws.Column(5).Width = 16;

            var guide = workbook.Worksheets.Add("HuongDan");
            guide.Cell(1, 1).Value = "HƯỚNG DẪN IMPORT DANH SÁCH HỌC SINH (.XLSX)";
            guide.Cell(1, 1).Style.Font.Bold = true;
            guide.Cell(1, 1).Style.Font.FontSize = 13;

            var guideLines = new[]
            {
                "1. Không sửa tên cột bắt buộc ở hàng tiêu đề của sheet 'Users'. Không dùng 2 cột trùng ý nghĩa.",
                "2. Tên đăng nhập (*): Bắt buộc, 3-50 ký tự ASCII không dấu và không khoảng trắng ([A-Za-z0-9._@-]), duy nhất không phân biệt hoa thường.",
                "3. Họ và tên (*): Bắt buộc, tối đa 100 ký tự.",
                "4. Email: Không bắt buộc; nếu nhập phải đúng định dạng email thuần (không dùng dạng 'Tên <email>').",
                "5. Mật khẩu: Không bắt buộc; nếu để trống hoặc toàn khoảng trắng sẽ dùng Mật khẩu mặc định Admin chọn. Nếu nhập riêng: tối thiểu 6 ký tự, tối đa 72 byte UTF-8.",
                "6. Vai trò: Mặc định 'User' (chấp nhận để trống, 'User', 'Học sinh', 'Thí sinh'). Không cho phép import vai trò 'Admin'.",
                "7. Không dùng công thức Excel (=...) trong các ô dữ liệu. Tối đa 1000 dòng dữ liệu mỗi lần import."
            };
            for (int i = 0; i < guideLines.Length; i++)
            {
                guide.Cell(i + 3, 1).Value = guideLines[i];
            }
            guide.Column(1).Width = 110;

            using var ms = new MemoryStream();
            workbook.SaveAs(ms);
            return ms.ToArray();
        }

        public static UserExcelParseResult ParseExcelWorkbook(Stream stream, string? defaultPassword)
        {
            var (result, _) = ParseCore(stream, defaultPassword);
            return result;
        }

        internal static UserExcelCommitParseResult ParseForCommit(
            Stream stream,
            string? defaultPassword,
            int[]? selectedRowNumbers)
        {
            var commitResult = new UserExcelCommitParseResult();

            var defaultPwdErr = ValidateDefaultPassword(defaultPassword);
            if (defaultPwdErr != null)
            {
                commitResult.ErrorMessage = defaultPwdErr;
                return commitResult;
            }

            if (selectedRowNumbers == null || selectedRowNumbers.Length == 0)
            {
                commitResult.ErrorMessage = "Vui lòng chọn ít nhất một dòng hợp lệ để tạo tài khoản.";
                return commitResult;
            }

            if (selectedRowNumbers.Length > MaxImportRows)
            {
                commitResult.ErrorMessage = $"Mỗi lần chỉ được lưu tối đa {MaxImportRows} tài khoản.";
                return commitResult;
            }

            if (selectedRowNumbers.Any(r => r <= 1))
            {
                commitResult.ErrorMessage = "Danh sách dòng được chọn chứa số dòng không hợp lệ (chỉ số dòng dữ liệu phải >= 2).";
                return commitResult;
            }

            if (selectedRowNumbers.Distinct().Count() != selectedRowNumbers.Length)
            {
                commitResult.ErrorMessage = "Danh sách dòng được chọn chứa số dòng bị trùng lặp.";
                return commitResult;
            }

            var (previewResult, candidatesByRow) = ParseCore(stream, defaultPassword);
            if (!string.IsNullOrWhiteSpace(previewResult.HeaderError))
            {
                commitResult.ErrorMessage = previewResult.HeaderError;
                return commitResult;
            }

            var rowsByNumber = previewResult.Rows.ToDictionary(r => r.RowNumber);
            foreach (var rowNum in selectedRowNumbers)
            {
                if (!rowsByNumber.TryGetValue(rowNum, out var rowDto))
                {
                    commitResult.ErrorMessage = $"Dòng số {rowNum} không tồn tại hoặc là dòng trống trong file Excel.";
                    return commitResult;
                }

                if (!string.Equals(rowDto.Status, "valid", StringComparison.Ordinal))
                {
                    commitResult.ErrorMessage = $"Dòng số {rowNum} không ở trạng thái hợp lệ ({rowDto.Status}): {rowDto.Message}";
                    return commitResult;
                }

                if (!candidatesByRow.TryGetValue(rowNum, out var candidate))
                {
                    commitResult.ErrorMessage = $"Không thể trích xuất dữ liệu hợp lệ tại dòng số {rowNum}.";
                    return commitResult;
                }

                commitResult.Candidates.Add(candidate);
            }

            return commitResult;
        }

        private static (UserExcelParseResult Preview, Dictionary<int, UserExcelCommitCandidate> Candidates) ParseCore(
            Stream stream,
            string? defaultPassword)
        {
            var parseResult = new UserExcelParseResult();
            var candidatesByRow = new Dictionary<int, UserExcelCommitCandidate>();

            var defaultPwdErr = ValidateDefaultPassword(defaultPassword);
            if (defaultPwdErr != null)
            {
                parseResult.HeaderError = defaultPwdErr;
                return (parseResult, candidatesByRow);
            }

            using var excelBuffer = new MemoryStream();
            if (stream.CanSeek) stream.Position = 0;
            if (!QuestionExcelHelper.TryCopyStreamWithLimit(stream, excelBuffer, MaxImportFileBytes))
            {
                parseResult.HeaderError = "File Excel vượt quá dung lượng tối đa 5MB.";
                return (parseResult, candidatesByRow);
            }
            excelBuffer.Position = 0;

            if (!QuestionExcelHelper.ValidateExcelZipArchive(excelBuffer, out var zipError))
            {
                parseResult.HeaderError = zipError;
                return (parseResult, candidatesByRow);
            }
            excelBuffer.Position = 0;

            try
            {
                using var workbook = new XLWorkbook(excelBuffer);
                var worksheet = workbook.Worksheets.FirstOrDefault(w =>
                    string.Equals(w.Name, "Users", StringComparison.OrdinalIgnoreCase))
                    ?? workbook.Worksheets.FirstOrDefault();

                if (worksheet == null)
                {
                    parseResult.HeaderError = "File Excel không có sheet dữ liệu nào.";
                    return (parseResult, candidatesByRow);
                }

                var lastUsedRow = worksheet.LastRowUsed()?.RowNumber() ?? 0;
                var lastCol = worksheet.LastColumnUsed()?.ColumnNumber() ?? 0;

                if (lastUsedRow < 1 || lastCol < 1)
                {
                    parseResult.HeaderError = "File Excel trống. Vui lòng tải file mẫu và nhập danh sách học sinh.";
                    return (parseResult, candidatesByRow);
                }

                var columnMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                for (int col = 1; col <= lastCol; col++)
                {
                    var rawHeader = worksheet.Cell(1, col).GetFormattedString();
                    var normalizedHeader = NormalizeHeaderKey(rawHeader);
                    if (string.IsNullOrEmpty(normalizedHeader)) continue;

                    if (HeaderAliasMap.TryGetValue(normalizedHeader, out var field))
                    {
                        if (columnMap.ContainsKey(field))
                        {
                            parseResult.HeaderError = $"Cấu trúc file không hợp lệ: có nhiều cột cùng ánh xạ tới trường '{GetFieldDisplayName(field)}'.";
                            return (parseResult, candidatesByRow);
                        }
                        columnMap[field] = col;
                    }
                }

                var missingHeaders = new List<string>();
                if (!columnMap.ContainsKey("username")) missingHeaders.Add("Tên đăng nhập (Username)");
                if (!columnMap.ContainsKey("fullName")) missingHeaders.Add("Họ và tên (FullName)");
                if (missingHeaders.Count > 0)
                {
                    parseResult.HeaderError = $"Thiếu cột bắt buộc ở dòng tiêu đề: {string.Join(", ", missingHeaders)}. Vui lòng dùng đúng file mẫu Excel.";
                    return (parseResult, candidatesByRow);
                }

                var seenUsernames = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

                for (int row = 2; row <= lastUsedRow; row++)
                {
                    if (IsRowCompletelyBlank(worksheet, row, lastCol))
                    {
                        continue;
                    }

                    parseResult.TotalRows++;
                    if (parseResult.TotalRows > MaxImportRows)
                    {
                        parseResult.Rows.Clear();
                        candidatesByRow.Clear();
                        parseResult.HeaderError = $"File Excel vượt quá giới hạn tối đa {MaxImportRows} dòng dữ liệu. Vui lòng chia nhỏ file và thử lại.";
                        return (parseResult, candidatesByRow);
                    }

                    var errors = new List<string>();

                    string ReadRawCell(string field, out bool hasFormula)
                    {
                        hasFormula = false;
                        if (!columnMap.TryGetValue(field, out var col)) return string.Empty;
                        var cell = worksheet.Cell(row, col);
                        if (cell.HasFormula)
                        {
                            hasFormula = true;
                            return string.Empty;
                        }
                        return cell.GetFormattedString() ?? string.Empty;
                    }

                    var rawUsername = ReadRawCell("username", out var usernameFormula);
                    if (usernameFormula) errors.Add("Không chấp nhận ô chứa công thức Excel ở cột Tên đăng nhập.");

                    var rawFullName = ReadRawCell("fullName", out var fullNameFormula);
                    if (fullNameFormula) errors.Add("Không chấp nhận ô chứa công thức Excel ở cột Họ và tên.");

                    var rawEmail = ReadRawCell("email", out var emailFormula);
                    if (emailFormula) errors.Add("Không chấp nhận ô chứa công thức Excel ở cột Email.");

                    var rawPassword = ReadRawCell("password", out var passwordFormula);
                    if (passwordFormula) errors.Add("Không chấp nhận ô chứa công thức Excel ở cột Mật khẩu.");

                    var rawRole = ReadRawCell("role", out var roleFormula);
                    if (roleFormula) errors.Add("Không chấp nhận ô chứa công thức Excel ở cột Vai trò.");

                    var username = rawUsername.Trim();
                    if (!usernameFormula)
                    {
                        if (string.IsNullOrEmpty(username))
                        {
                            errors.Add("Tên đăng nhập không được để trống.");
                        }
                        else if (username.Length < MinUsernameLength || username.Length > MaxUsernameLength)
                        {
                            errors.Add($"Tên đăng nhập phải từ {MinUsernameLength} đến {MaxUsernameLength} ký tự.");
                        }
                        else if (!UsernamePattern.IsMatch(username))
                        {
                            errors.Add("Tên đăng nhập chỉ được chứa ký tự ASCII không dấu và không khoảng trắng ([A-Za-z0-9._@-]).");
                        }
                    }

                    var fullName = CollapseSpaces(rawFullName);
                    if (!fullNameFormula)
                    {
                        if (string.IsNullOrEmpty(fullName))
                        {
                            errors.Add("Họ và tên không được để trống.");
                        }
                        else if (fullName.Length > MaxFullNameLength)
                        {
                            errors.Add($"Họ và tên không được vượt quá {MaxFullNameLength} ký tự.");
                        }
                    }

                    string? email = string.IsNullOrWhiteSpace(rawEmail) ? null : rawEmail.Trim();
                    if (!emailFormula && email != null)
                    {
                        if (email.Length > MaxEmailLength)
                        {
                            errors.Add($"Email không được vượt quá {MaxEmailLength} ký tự.");
                        }
                        else if (!IsValidPlainEmail(email))
                        {
                            errors.Add("Email không đúng định dạng (chỉ chấp nhận địa chỉ email thuần).");
                        }
                    }

                    // Không trim mật khẩu; ô trống hoặc chỉ có khoảng trắng dùng defaultPassword
                    bool hasCustomPassword = !passwordFormula && !string.IsNullOrWhiteSpace(rawPassword);
                    string effectivePassword = hasCustomPassword ? rawPassword : defaultPassword!;
                    if (!passwordFormula && hasCustomPassword)
                    {
                        if (effectivePassword.Length < MinPasswordLength)
                        {
                            errors.Add($"Mật khẩu phải có ít nhất {MinPasswordLength} ký tự.");
                        }
                        else if (Encoding.UTF8.GetByteCount(effectivePassword) > MaxPasswordUtf8Bytes)
                        {
                            errors.Add($"Mật khẩu không được vượt quá {MaxPasswordUtf8Bytes} byte UTF-8 (giới hạn BCrypt).");
                        }
                    }

                    string role = "User";
                    if (!roleFormula)
                    {
                        var normalizedRole = NormalizeToken(rawRole);
                        if (string.IsNullOrEmpty(normalizedRole) ||
                            normalizedRole is "user" or "hoc sinh" or "thi sinh")
                        {
                            role = "User";
                        }
                        else if (normalizedRole == "admin")
                        {
                            errors.Add("Chỉ hỗ trợ import tài khoản học sinh (vai trò User). Không cho phép import vai trò 'Admin'.");
                        }
                        else
                        {
                            errors.Add($"Vai trò '{rawRole.Trim()}' không hợp lệ. Chỉ cho phép tài khoản học sinh (User).");
                        }
                    }

                    var rowDto = new UserExcelImportPreviewRowDto
                    {
                        RowNumber = row,
                        Username = username,
                        FullName = fullName,
                        Email = email,
                        Role = role,
                        HasCustomPassword = hasCustomPassword,
                        PasswordSource = hasCustomPassword ? "custom" : "default"
                    };

                    if (errors.Count > 0)
                    {
                        rowDto.Status = "invalid";
                        rowDto.Message = string.Join(" ", errors);
                    }
                    else if (seenUsernames.TryGetValue(username, out var firstRow))
                    {
                        rowDto.Status = "duplicate_in_file";
                        rowDto.DuplicateRowNumber = firstRow;
                        rowDto.Message = $"Trùng tên đăng nhập với dòng {firstRow} trong file.";
                    }
                    else
                    {
                        seenUsernames[username] = row;
                        rowDto.Status = "valid";
                        rowDto.Message = "Hợp lệ";
                        candidatesByRow[row] = new UserExcelCommitCandidate
                        {
                            RowNumber = row,
                            Username = username,
                            FullName = fullName,
                            Email = email,
                            Role = role,
                            PlainPassword = effectivePassword
                        };
                    }

                    parseResult.Rows.Add(rowDto);
                }

                if (parseResult.TotalRows == 0)
                {
                    parseResult.HeaderError = "File Excel không có dòng dữ liệu học sinh nào.";
                }

                return (parseResult, candidatesByRow);
            }
            catch (Exception)
            {
                parseResult.Rows.Clear();
                candidatesByRow.Clear();
                parseResult.HeaderError = "Không thể đọc file Excel. Vui lòng kiểm tra file đúng định dạng .xlsx và không bị hỏng hoặc đặt mật khẩu.";
                return (parseResult, candidatesByRow);
            }
        }

        private static bool IsRowCompletelyBlank(IXLWorksheet worksheet, int row, int lastCol)
        {
            for (int col = 1; col <= lastCol; col++)
            {
                var cell = worksheet.Cell(row, col);
                if (cell.HasFormula) return false;
                if (!cell.IsEmpty() && !string.IsNullOrWhiteSpace(cell.GetFormattedString()))
                {
                    return false;
                }
            }
            return true;
        }

        private static string CollapseSpaces(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return string.Empty;
            return Regex.Replace(value.Trim(), @"\s+", " ");
        }

        private static string NormalizeHeaderKey(string? rawHeader)
        {
            if (string.IsNullOrWhiteSpace(rawHeader)) return string.Empty;
            var cleaned = rawHeader.Trim();
            cleaned = Regex.Replace(cleaned, @"\s*\(\*\)\s*$", "");
            cleaned = cleaned.TrimEnd('*', ' ');
            return NormalizeToken(cleaned);
        }

        private static string NormalizeToken(string? input)
        {
            if (string.IsNullOrWhiteSpace(input)) return string.Empty;
            var collapsed = CollapseSpaces(input)
                .Replace('đ', 'd')
                .Replace('Đ', 'D');
            var decomposed = collapsed.Normalize(NormalizationForm.FormD);
            var sb = new StringBuilder(decomposed.Length);
            foreach (var ch in decomposed)
            {
                if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
                {
                    sb.Append(char.ToLowerInvariant(ch));
                }
            }
            return sb.ToString().Normalize(NormalizationForm.FormC);
        }
    }
}
