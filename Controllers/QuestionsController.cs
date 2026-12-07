using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System;
using System.Linq;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using ClosedXML.Excel;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using QuizApi.Models;
using QuizApi.Services;

namespace QuizApi.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    [Authorize]
    public class QuestionsController : ControllerBase
    {
        private readonly QuizDbContext _context;
        private static readonly SemaphoreSlim _excelCommitLock = new(1, 1);

        public QuestionsController(QuizDbContext context)
        {
            _context = context;
        }

        [HttpGet]
        public async Task<IActionResult> GetAllQuestions()
        {
            try
            {
                var questions = await _context.QuestionBank
                    .Where(q => q.IsActive == true)
                    .AsNoTracking()
                    .ToListAsync();

                // Normalize certain category names for UI consistency
                var categoryMap = new System.Collections.Generic.Dictionary<string, string>(System.StringComparer.OrdinalIgnoreCase)
                {
                    { "Math", "Toán" }
                };

                var projected = questions.Select(q => new {
                    questionId = q.QuestionId,
                    content = q.Content,
                    category = categoryMap.ContainsKey(q.Category ?? "") ? categoryMap[q.Category ?? ""] : q.Category,
                    level = q.Level,
                    optionA = q.OptionA,
                    optionB = q.OptionB,
                    optionC = q.OptionC,
                    optionD = q.OptionD,
                    correctOption = q.CorrectOption,
                    explanation = q.Explanation,
                    scorePerQuestion = q.ScorePerQuestion,
                    isActive = q.IsActive,
                    imageUrl = q.ImageUrl
                }).ToList();

                return Ok(projected);
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "Lỗi hệ thống khi lấy danh sách câu hỏi.", error = ex.Message });
            }
        }

        [HttpGet("categories")]
        public async Task<IActionResult> GetCategories()
        {
            try
            {
                var categories = await _context.QuestionBank
                    .Where(q => !string.IsNullOrEmpty(q.Category))
                    .Select(q => q.Category)
                    .Distinct()
                    .ToListAsync();

                // Normalize known category names
                var categoryMap = new System.Collections.Generic.Dictionary<string, string>(System.StringComparer.OrdinalIgnoreCase)
                {
                    { "Math", "Toán" }
                };

                var normalized = categories.Select(c => categoryMap.ContainsKey(c) ? categoryMap[c] : c).ToList();

                return Ok(normalized);
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "Lỗi khi lấy danh sách danh mục.", error = ex.Message });
            }
        }

        [HttpGet("random")]
        public async Task<IActionResult> GetRandomQuestions([FromQuery] string category, [FromQuery] string level)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(category) || string.IsNullOrWhiteSpace(level))
                {
                    return BadRequest(new { message = "Yêu cầu cung cấp đầy đủ 'category' và 'level'." });
                }

                var randomQuestions = await _context.QuestionBank
                    .Where(q => q.Category == category && q.Level == level && q.IsActive == true)
                    .OrderBy(q => Guid.NewGuid())
                    .Take(10)
                    .AsNoTracking()
                    .ToListAsync();

                if (!randomQuestions.Any())
                {
                    return NotFound(new { message = $"Không tìm thấy câu hỏi phù hợp cho môn {category} ở mức độ {level}." });
                }

                return Ok(randomQuestions);
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "Lỗi hệ thống khi tạo bộ câu hỏi ngẫu nhiên.", error = ex.Message });
            }
        }

        private async Task<int?> FindDuplicateQuestionIdAsync(
            string signature,
            int? excludeQuestionId = null)
        {
            var query = _context.QuestionBank
                .AsNoTracking()
                .Where(q => q.IsActive);

            if (excludeQuestionId.HasValue)
            {
                query = query.Where(q => q.QuestionId != excludeQuestionId.Value);
            }

            var candidates = await query
                .Select(q => new
                {
                    q.QuestionId,
                    q.Content,
                    q.OptionA,
                    q.OptionB,
                    q.OptionC,
                    q.OptionD,
                    q.ImageUrl
                })
                .ToListAsync();

            var match = candidates.FirstOrDefault(q =>
                string.Equals(
                    QuestionExcelHelper.BuildDuplicateSignature(
                        q.Content, q.OptionA, q.OptionB, q.OptionC, q.OptionD, q.ImageUrl),
                    signature,
                    StringComparison.Ordinal));

            return match?.QuestionId;
        }

        [HttpPost]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> CreateQuestion([FromBody] QuestionBank newQuestion)
        {
            try
            {
                if (newQuestion == null)
                {
                    return BadRequest(new { message = "Dữ liệu câu hỏi không hợp lệ." });
                }

                var validated = QuestionExcelHelper.ValidateAndNormalize(
                    newQuestion.Content,
                    newQuestion.OptionA,
                    newQuestion.OptionB,
                    newQuestion.OptionC,
                    newQuestion.OptionD,
                    newQuestion.CorrectOption,
                    newQuestion.Category,
                    newQuestion.Level,
                    newQuestion.Explanation,
                    newQuestion.ImageUrl);

                if (!validated.IsValid)
                {
                    return BadRequest(new { message = string.Join(" ", validated.Errors) });
                }

                var signature = QuestionExcelHelper.BuildDuplicateSignature(
                    validated.Content,
                    validated.OptionA,
                    validated.OptionB,
                    validated.OptionC,
                    validated.OptionD,
                    validated.ImageUrl);

                var duplicateId = await FindDuplicateQuestionIdAsync(signature);
                if (duplicateId.HasValue)
                {
                    return Conflict(new
                    {
                        message = $"Câu hỏi đã tồn tại trong ngân hàng (ID: {duplicateId.Value}, trùng nội dung và các đáp án).",
                        duplicateQuestionId = duplicateId.Value
                    });
                }

                newQuestion.Content = validated.Content;
                newQuestion.OptionA = validated.OptionA;
                newQuestion.OptionB = validated.OptionB;
                newQuestion.OptionC = validated.OptionC;
                newQuestion.OptionD = validated.OptionD;
                newQuestion.CorrectOption = validated.CorrectOption;
                newQuestion.Category = validated.Category;
                newQuestion.Level = validated.Level;
                newQuestion.Explanation = validated.Explanation;
                newQuestion.ImageUrl = validated.ImageUrl;
                newQuestion.CreatedAt = DateTime.Now;

                await _context.QuestionBank.AddAsync(newQuestion);
                await _context.SaveChangesAsync();

                return Ok(new { message = "Thêm mới câu hỏi thành công.", data = newQuestion });
            }
            catch (Exception ex)
            {
                Console.WriteLine("ERROR CREATE QUESTION: " + ex.ToString());
                var innerMsg = ex.InnerException != null ? ex.InnerException.Message : "";
                return StatusCode(500, new { message = "Lỗi hệ thống khi thêm mới câu hỏi.", error = ex.Message, innerError = innerMsg });
            }
        }
        [HttpPut("{id}")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> UpdateQuestion(int id, [FromBody] QuestionBank updatedQuestion)
        {
            try
            {
                if (updatedQuestion == null)
                {
                    return BadRequest(new { message = "Dữ liệu câu hỏi không hợp lệ." });
                }

                if (id != updatedQuestion.QuestionId)
                {
                    return BadRequest(new { message = "ID trên URL và ID trong body không khớp." });
                }

                var existingQuestion = await _context.QuestionBank.FindAsync(id);
                if (existingQuestion == null)
                {
                    return NotFound(new { message = "Không tìm thấy câu hỏi để cập nhật." });
                }

                var oldImageUrl = existingQuestion.ImageUrl;

                // Chỉ cập nhật ImageUrl nếu được truyền lên (null = giữ nguyên, "" = xóa ảnh)
                var effectiveImageUrl = updatedQuestion.ImageUrl != null
                    ? (string.IsNullOrWhiteSpace(updatedQuestion.ImageUrl) ? null : updatedQuestion.ImageUrl)
                    : existingQuestion.ImageUrl;

                var validated = QuestionExcelHelper.ValidateAndNormalize(
                    updatedQuestion.Content,
                    updatedQuestion.OptionA,
                    updatedQuestion.OptionB,
                    updatedQuestion.OptionC,
                    updatedQuestion.OptionD,
                    updatedQuestion.CorrectOption,
                    updatedQuestion.Category,
                    updatedQuestion.Level,
                    updatedQuestion.Explanation,
                    effectiveImageUrl);

                if (!validated.IsValid)
                {
                    return BadRequest(new { message = string.Join(" ", validated.Errors) });
                }

                if (updatedQuestion.IsActive)
                {
                    var signature = QuestionExcelHelper.BuildDuplicateSignature(
                        validated.Content,
                        validated.OptionA,
                        validated.OptionB,
                        validated.OptionC,
                        validated.OptionD,
                        validated.ImageUrl);

                    var duplicateId = await FindDuplicateQuestionIdAsync(signature, excludeQuestionId: id);
                    if (duplicateId.HasValue)
                    {
                        return Conflict(new
                        {
                            message = $"Câu hỏi bị trùng với câu hỏi đã có trong ngân hàng (ID: {duplicateId.Value}).",
                            duplicateQuestionId = duplicateId.Value
                        });
                    }
                }

                existingQuestion.Category = validated.Category;
                existingQuestion.Level = validated.Level;
                existingQuestion.Content = validated.Content;
                existingQuestion.OptionA = validated.OptionA;
                existingQuestion.OptionB = validated.OptionB;
                existingQuestion.OptionC = validated.OptionC;
                existingQuestion.OptionD = validated.OptionD;
                existingQuestion.CorrectOption = validated.CorrectOption;
                existingQuestion.Explanation = validated.Explanation;
                existingQuestion.ScorePerQuestion = updatedQuestion.ScorePerQuestion;
                existingQuestion.IsActive = updatedQuestion.IsActive;
                existingQuestion.ImageUrl = validated.ImageUrl;

                _context.QuestionBank.Update(existingQuestion);
                await _context.SaveChangesAsync();

                if (!string.Equals(oldImageUrl, existingQuestion.ImageUrl, StringComparison.OrdinalIgnoreCase))
                {
                    await TryDeleteOrphanLocalImageAsync(oldImageUrl);
                }

                return Ok(new { message = "Cập nhật câu hỏi thành công.", data = existingQuestion });
            }
            catch (Exception ex)
            {
                Console.WriteLine("ERROR UPDATE QUESTION: " + ex.ToString());
                var innerMsg = ex.InnerException != null ? ex.InnerException.Message : "";
                return StatusCode(500, new { message = "Lỗi hệ thống khi cập nhật câu hỏi.", error = ex.Message, innerError = innerMsg });
            }
        }

        [HttpDelete("{id}")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> DeleteQuestion(int id)
        {
            try
            {
                var question = await _context.QuestionBank.FindAsync(id);
                if (question == null)
                {
                    return NotFound(new { message = "Không tìm thấy câu hỏi để xóa." });
                }

                bool isUsedInExam = await _context.ExamQuestions.AsNoTracking().AnyAsync(eq => eq.QuestionId == id);
                if (isUsedInExam)
                {
                    return BadRequest(new { message = "Không thể xóa câu hỏi đang được gắn trong đề thi. Vui lòng gỡ câu hỏi khỏi các đề thi trước." });
                }

                var oldImageUrl = question.ImageUrl;

                _context.QuestionBank.Remove(question);
                await _context.SaveChangesAsync();

                await TryDeleteOrphanLocalImageAsync(oldImageUrl);

                return Ok(new { message = "Xóa câu hỏi thành công." });
            }
            catch (DbUpdateException dbEx) when (
                dbEx.InnerException is SqlException sqlEx && sqlEx.Number == 547 ||
                (dbEx.InnerException?.Message.Contains("REFERENCE constraint", StringComparison.OrdinalIgnoreCase) ?? false))
            {
                return Conflict(new
                {
                    message = "Không thể xóa câu hỏi vì database vẫn còn ràng buộc khóa ngoại từ bảng lịch sử làm bài (UserAnswers). Vui lòng chạy script Task5_2_2_1_Remove_UserAnswers_QuestionBank_FK.sql trên QuizSystemDB rồi thử lại.",
                    error = dbEx.InnerException?.Message ?? dbEx.Message
                });
            }
            catch (Exception ex)
            {
                var innerMsg = ex.InnerException != null ? ex.InnerException.Message : "";
                return StatusCode(500, new { message = "Lỗi hệ thống khi xóa câu hỏi.", error = ex.Message, innerError = innerMsg });
            }
        }

        private async Task TryDeleteOrphanLocalImageAsync(string? imageUrl)
        {
            const string localPrefix = "/uploads/question-images/";
            if (string.IsNullOrWhiteSpace(imageUrl) ||
                !imageUrl.StartsWith(localPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            try
            {
                bool stillUsedInBank = await _context.QuestionBank
                    .AsNoTracking()
                    .AnyAsync(q => q.ImageUrl == imageUrl);
                if (stillUsedInBank) return;

                try
                {
                    bool stillUsedInSnapshot = await _context.ExamSnapshotQuestions
                        .AsNoTracking()
                        .AnyAsync(sq => sq.ImageUrl == imageUrl);
                    if (stillUsedInSnapshot) return;
                }
                catch
                {
                    // Bỏ qua nếu schema test tối giản không tạo bảng ExamSnapshotQuestions
                }

                var fileName = Path.GetFileName(imageUrl);
                if (string.IsNullOrWhiteSpace(fileName) ||
                    !string.Equals(localPrefix + fileName, imageUrl, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                var env = HttpContext?.RequestServices?.GetService<IWebHostEnvironment>();
                var webRoot = env?.WebRootPath ?? Path.Combine(Directory.GetCurrentDirectory(), "wwwroot");
                var filePath = Path.Combine(webRoot, "uploads", "question-images", fileName);
                if (System.IO.File.Exists(filePath))
                {
                    System.IO.File.Delete(filePath);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[ImageCleanup] Không thể xóa file ảnh cũ '{imageUrl}': {ex.Message}");
            }
        }

        [HttpGet("export")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> ExportQuestions([FromQuery] string? category, [FromQuery] string? level, [FromQuery] string? search)
        {
            try
            {
                var query = _context.QuestionBank.Where(q => q.IsActive == true).AsQueryable();

                if (!string.IsNullOrEmpty(search))
                {
                    query = query.Where(q => q.Content.Contains(search) || q.Category.Contains(search));
                }

                if (!string.IsNullOrEmpty(category) && category != "All")
                {
                    query = string.Equals(category, "Toán", StringComparison.OrdinalIgnoreCase)
                        ? query.Where(q => q.Category == "Toán" || q.Category == "Math")
                        : query.Where(q => q.Category == category);
                }

                if (!string.IsNullOrEmpty(level) && level != "All")
                {
                    query = query.Where(q => q.Level == level);
                }

                var questions = await query.OrderByDescending(q => q.CreatedAt).ToListAsync();
                var env = HttpContext?.RequestServices?.GetService<IWebHostEnvironment>();
                var httpClientFactory = HttpContext?.RequestServices?.GetService<IHttpClientFactory>();
                var webRoot = env?.WebRootPath ?? Path.Combine(Directory.GetCurrentDirectory(), "wwwroot");
                var content = await QuestionExcelHelper.GenerateQuestionsExportWorkbookAsync(
                    questions,
                    webRoot,
                    httpClientFactory);
                return File(
                    content,
                    "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                    "QuestionBank.xlsx");
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "Lỗi khi xuất dữ liệu ra Excel.", error = ex.Message });
            }
        }

        [HttpPost("upload-image")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> UploadQuestionImage(
            IFormFile file,
            [FromServices] IWebHostEnvironment env)
        {
            if (file == null || file.Length == 0)
                return BadRequest(new { message = "Vui lòng chọn một file ảnh." });

            var allowed = new[] { ".jpg", ".jpeg", ".png", ".gif", ".webp" };
            var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
            if (!allowed.Contains(ext))
                return BadRequest(new { message = "Chỉ hỗ trợ JPG, PNG, GIF, WEBP." });

            if (file.Length > 5 * 1024 * 1024)
                return BadRequest(new { message = "Ảnh tối đa 5MB." });

            try
            {
                var uploadsDir = Path.Combine(
                    env.WebRootPath ?? Path.Combine(Directory.GetCurrentDirectory(), "wwwroot"),
                    "uploads", "question-images");
                Directory.CreateDirectory(uploadsDir);

                var fileName = $"{Guid.NewGuid()}{ext}";
                var filePath = Path.Combine(uploadsDir, fileName);

                using (var stream = new FileStream(filePath, FileMode.Create))
                    await file.CopyToAsync(stream);

                var imageUrl = $"/uploads/question-images/{fileName}";
                return Ok(new { imageUrl });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "Lỗi khi lưu ảnh.", error = ex.Message });
            }
        }

        [HttpGet("import-template")]
        [Authorize(Roles = "Admin")]
        public IActionResult DownloadImportTemplate()
        {
            var bytes = QuestionExcelHelper.GenerateImportTemplate();
            return File(
                bytes,
                "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                "MauNhapCauHoi.xlsx");
        }

        [HttpPost("import-excel/preview")]
        [Authorize(Roles = "Admin")]
        [RequestFormLimits(MultipartBodyLengthLimit = 26_214_400)]
        [RequestSizeLimit(26_214_400)]
        public async Task<IActionResult> PreviewExcelImport(
            IFormFile file,
            [FromForm] string? defaultCategory = null,
            [FromForm] string? defaultLevel = null,
            [FromForm] int? examId = null)
        {
            if (file == null || file.Length == 0)
            {
                return BadRequest(new { message = "Vui lòng chọn một file Excel (.xlsx)." });
            }

            var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
            if (ext != ".xlsx")
            {
                return BadRequest(new { message = "Chỉ hỗ trợ định dạng Excel (.xlsx). Nếu bạn đang dùng file .xls cũ, vui lòng lưu lại dưới dạng .xlsx." });
            }

            if (file.Length > QuestionExcelHelper.MaxImportFileBytes)
            {
                return BadRequest(new { message = "File Excel tối đa 20MB." });
            }

            int? examCurrentQuestionCount = null;
            int? remainingExamCapacity = null;
            if (examId.HasValue)
            {
                var exam = await _context.Exams.AsNoTracking().FirstOrDefaultAsync(e => e.ExamId == examId.Value);
                if (exam == null)
                {
                    return NotFound(new { message = "Không tìm thấy đề thi đích." });
                }
                if (exam.Status == "Archived")
                {
                    return Conflict(new { message = "Đề thi đang ở trạng thái Lưu trữ. Vui lòng khôi phục về Bản nháp trước khi import câu hỏi." });
                }

                var currentCount = await _context.ExamQuestions.AsNoTracking().CountAsync(eq => eq.ExamId == examId.Value);
                examCurrentQuestionCount = currentCount;
                remainingExamCapacity = Math.Max(0, QuestionExcelHelper.MaxExamQuestionCount - currentCount);
            }

            try
            {
                ExcelImportParseResult parsed;
                using (var stream = file.OpenReadStream())
                {
                    parsed = QuestionExcelHelper.ParseExcelWorkbook(stream, defaultCategory, defaultLevel);
                }

                if (!string.IsNullOrEmpty(parsed.HeaderError))
                {
                    return BadRequest(new { message = parsed.HeaderError });
                }

                var existingQuestions = await _context.QuestionBank
                    .AsNoTracking()
                    .Where(q => q.IsActive)
                    .Select(q => new
                    {
                        q.QuestionId,
                        q.Content,
                        q.OptionA,
                        q.OptionB,
                        q.OptionC,
                        q.OptionD,
                        q.ImageUrl
                    })
                    .ToListAsync();

                var dbSignatures = new Dictionary<string, int>(StringComparer.Ordinal);
                var dbByTextSig = new Dictionary<string, List<(int QuestionId, string? ImageUrl)>>(StringComparer.Ordinal);
                foreach (var q in existingQuestions)
                {
                    var sig = QuestionExcelHelper.BuildDuplicateSignature(
                        q.Content, q.OptionA, q.OptionB, q.OptionC, q.OptionD, q.ImageUrl);
                    if (!dbSignatures.ContainsKey(sig))
                    {
                        dbSignatures[sig] = q.QuestionId;
                    }

                    var textSig = QuestionExcelHelper.BuildDuplicateSignature(
                        q.Content, q.OptionA, q.OptionB, q.OptionC, q.OptionD, imageUrl: null);
                    if (!dbByTextSig.TryGetValue(textSig, out var list))
                    {
                        list = new List<(int QuestionId, string? ImageUrl)>();
                        dbByTextSig[textSig] = list;
                    }
                    list.Add((q.QuestionId, q.ImageUrl));
                }

                var env = HttpContext?.RequestServices?.GetService<IWebHostEnvironment>();
                var webRoot = env?.WebRootPath ?? Path.Combine(Directory.GetCurrentDirectory(), "wwwroot");
                var localHashCache = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

                foreach (var row in parsed.Rows)
                {
                    if (row.Status != "valid") continue;

                    var imageToken = row.ImageUrl
                        ?? (row.ImageSha256 != null ? $"embedded:{row.ImageSha256}" : null);

                    var sig = QuestionExcelHelper.BuildDuplicateSignature(
                        row.Content, row.OptionA, row.OptionB, row.OptionC, row.OptionD, imageToken);

                    if (dbSignatures.TryGetValue(sig, out int existingId))
                    {
                        row.Status = "duplicate_in_db";
                        row.DuplicateQuestionId = existingId;
                        row.Message = $"Câu hỏi đã tồn tại trong ngân hàng (ID: {existingId}).";
                        continue;
                    }

                    if (string.IsNullOrWhiteSpace(row.ImageUrl) && row.ImageSha256 != null)
                    {
                        var textSig = QuestionExcelHelper.BuildDuplicateSignature(
                            row.Content, row.OptionA, row.OptionB, row.OptionC, row.OptionD, imageUrl: null);
                        if (dbByTextSig.TryGetValue(textSig, out var matchingTextRows))
                        {
                            var dupId = await FindMatchingLocalImageQuestionIdAsync(
                                matchingTextRows, row.ImageSha256, webRoot, localHashCache);
                            if (dupId.HasValue)
                            {
                                row.Status = "duplicate_in_db";
                                row.DuplicateQuestionId = dupId.Value;
                                row.Message = $"Câu hỏi đã tồn tại trong ngân hàng (ID: {dupId.Value}).";
                            }
                        }
                    }
                }

                int validCount = parsed.Rows.Count(r => r.Status == "valid");
                int duplicateCount = parsed.Rows.Count(r => r.Status is "duplicate_in_db" or "duplicate_in_file");
                int invalidCount = parsed.Rows.Count(r => r.Status == "invalid");

                return Ok(new
                {
                    totalRows = parsed.Rows.Count,
                    validCount,
                    duplicateCount,
                    invalidCount,
                    examCurrentQuestionCount,
                    remainingExamCapacity,
                    maxExamQuestionCount = QuestionExcelHelper.MaxExamQuestionCount,
                    rows = parsed.Rows
                });
            }
            catch (Exception ex)
            {
                return BadRequest(new { message = "Không thể đọc file Excel. Vui lòng kiểm tra file không bị hỏng hoặc khóa mật khẩu.", error = ex.Message });
            }
        }

        private static async Task<int?> FindMatchingLocalImageQuestionIdAsync(
            IEnumerable<(int QuestionId, string? ImageUrl)> candidates,
            string targetSha256,
            string webRoot,
            Dictionary<string, string?> hashCache)
        {
            const string localPrefix = "/uploads/question-images/";
            foreach (var (qId, imgUrl) in candidates)
            {
                if (string.IsNullOrWhiteSpace(imgUrl) ||
                    !imgUrl.StartsWith(localPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!hashCache.TryGetValue(imgUrl, out var hash))
                {
                    var fileName = Path.GetFileName(imgUrl);
                    if (string.IsNullOrWhiteSpace(fileName) ||
                        !string.Equals(localPrefix + fileName, imgUrl, StringComparison.OrdinalIgnoreCase))
                    {
                        hash = null;
                    }
                    else
                    {
                        var fullPath = Path.Combine(webRoot, "uploads", "question-images", fileName);
                        hash = System.IO.File.Exists(fullPath)
                            ? QuestionExcelHelper.ComputeSha256Hex(await System.IO.File.ReadAllBytesAsync(fullPath))
                            : null;
                    }
                    hashCache[imgUrl] = hash;
                }

                if (hash != null && string.Equals(hash, targetSha256, StringComparison.OrdinalIgnoreCase))
                {
                    return qId;
                }
            }
            return null;
        }

        [HttpPost("import-excel/commit")]
        [Authorize(Roles = "Admin")]
        [RequestSizeLimit(52_428_800)]
        public async Task<IActionResult> CommitExcelImport([FromBody] CommitExcelImportRequest request)
        {
            if (request == null || request.Items == null || request.Items.Count == 0)
            {
                return BadRequest(new { message = "Không có câu hỏi nào được gửi lên để lưu." });
            }

            if (request.Items.Count > QuestionExcelHelper.MaxImportRows)
            {
                return BadRequest(new { message = $"Mỗi lần chỉ được lưu tối đa {QuestionExcelHelper.MaxImportRows} câu hỏi." });
            }

            var createdImagePaths = new List<string>();
            bool semaphoreAcquired = false;
            try
            {
                semaphoreAcquired = await _excelCommitLock.WaitAsync(TimeSpan.FromSeconds(15), HttpContext?.RequestAborted ?? CancellationToken.None);
                if (!semaphoreAcquired)
                {
                    return Conflict(new { message = "Hệ thống đang xử lý một lượt import khác. Vui lòng thử lại sau giây lát." });
                }

                await using var transaction = await _context.Database.BeginTransactionAsync();

                if (_context.Database.IsSqlServer())
                {
                    var dbConn = _context.Database.GetDbConnection();
                    await using var lockCmd = dbConn.CreateCommand();
                    lockCmd.Transaction = transaction.GetDbTransaction();
                    lockCmd.CommandText = @"
                        DECLARE @res INT;
                        EXEC @res = sp_getapplock
                            @Resource = N'QuizApi_QuestionBank_ExcelImportCommit',
                            @LockMode = N'Exclusive',
                            @LockOwner = N'Transaction',
                            @LockTimeout = 15000;
                        SELECT @res;";
                    var lockResult = Convert.ToInt32(await lockCmd.ExecuteScalarAsync());
                    if (lockResult < 0)
                    {
                        await transaction.RollbackAsync();
                        return Conflict(new { message = "Hệ thống đang xử lý một lượt import khác. Vui lòng thử lại sau giây lát." });
                    }
                }

                var existingQuestions = await _context.QuestionBank
                    .AsNoTracking()
                    .Where(q => q.IsActive)
                    .Select(q => new
                    {
                        q.QuestionId,
                        q.Content,
                        q.OptionA,
                        q.OptionB,
                        q.OptionC,
                        q.OptionD,
                        q.ImageUrl
                    })
                    .ToListAsync();

                var knownSignatures = new HashSet<string>(
                    existingQuestions.Select(q => QuestionExcelHelper.BuildDuplicateSignature(
                        q.Content, q.OptionA, q.OptionB, q.OptionC, q.OptionD, q.ImageUrl)),
                    StringComparer.Ordinal);

                var dbByTextSig = new Dictionary<string, List<(int QuestionId, string? ImageUrl)>>(StringComparer.Ordinal);
                foreach (var q in existingQuestions)
                {
                    var textSig = QuestionExcelHelper.BuildDuplicateSignature(
                        q.Content, q.OptionA, q.OptionB, q.OptionC, q.OptionD, imageUrl: null);
                    if (!dbByTextSig.TryGetValue(textSig, out var list))
                    {
                        list = new List<(int QuestionId, string? ImageUrl)>();
                        dbByTextSig[textSig] = list;
                    }
                    list.Add((q.QuestionId, q.ImageUrl));
                }

                var env = HttpContext?.RequestServices?.GetService<IWebHostEnvironment>();
                var webRoot = env?.WebRootPath ?? Path.Combine(Directory.GetCurrentDirectory(), "wwwroot");
                var localHashCache = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

                var pendingItems = new List<(QuestionFieldValidationResult Validated, byte[]? EmbeddedImageBytes, string? EmbeddedExtension, string? EmbeddedSha256)>();
                int skippedDuplicateCount = 0;
                int skippedInvalidCount = 0;

                foreach (var item in request.Items)
                {
                    var validated = QuestionExcelHelper.ValidateAndNormalize(
                        item.Content,
                        item.OptionA,
                        item.OptionB,
                        item.OptionC,
                        item.OptionD,
                        item.CorrectOption,
                        item.Category,
                        item.Level,
                        item.Explanation,
                        item.ImageUrl);

                    if (!validated.IsValid)
                    {
                        skippedInvalidCount++;
                        continue;
                    }

                    byte[]? embeddedBytes = null;
                    string? embeddedExt = null;
                    string? embeddedSha = null;
                    string? imageToken = validated.ImageUrl;

                    if (string.IsNullOrWhiteSpace(validated.ImageUrl) &&
                        !string.IsNullOrWhiteSpace(item.ImageBase64))
                    {
                        try
                        {
                            embeddedBytes = Convert.FromBase64String(item.ImageBase64);
                        }
                        catch
                        {
                            skippedInvalidCount++;
                            continue;
                        }

                        if (embeddedBytes.Length == 0 ||
                            embeddedBytes.Length > QuestionExcelHelper.MaxImageBytes ||
                            !QuestionExcelHelper.TryDetectImageFormat(embeddedBytes, out var detectedExt, out _))
                        {
                            skippedInvalidCount++;
                            continue;
                        }

                        embeddedExt = detectedExt;
                        embeddedSha = QuestionExcelHelper.ComputeSha256Hex(embeddedBytes);
                        imageToken = $"embedded:{embeddedSha}";
                    }

                    if (embeddedSha != null)
                    {
                        var textSig = QuestionExcelHelper.BuildDuplicateSignature(
                            validated.Content,
                            validated.OptionA,
                            validated.OptionB,
                            validated.OptionC,
                            validated.OptionD,
                            imageUrl: null);
                        if (dbByTextSig.TryGetValue(textSig, out var matchingTextRows))
                        {
                            var dupId = await FindMatchingLocalImageQuestionIdAsync(
                                matchingTextRows, embeddedSha, webRoot, localHashCache);
                            if (dupId.HasValue)
                            {
                                skippedDuplicateCount++;
                                continue;
                            }
                        }
                    }

                    var sig = QuestionExcelHelper.BuildDuplicateSignature(
                        validated.Content,
                        validated.OptionA,
                        validated.OptionB,
                        validated.OptionC,
                        validated.OptionD,
                        imageToken);

                    if (!knownSignatures.Add(sig))
                    {
                        skippedDuplicateCount++;
                        continue;
                    }

                    pendingItems.Add((validated, embeddedBytes, embeddedExt, embeddedSha));
                }

                Exam? targetExam = null;
                List<ExamQuestion> existingExamLinks = new();

                if (request.ExamId.HasValue)
                {
                    targetExam = await _context.Exams.FirstOrDefaultAsync(e => e.ExamId == request.ExamId.Value);
                    if (targetExam == null)
                    {
                        return NotFound(new { message = "Không tìm thấy đề thi đích." });
                    }
                    if (targetExam.Status == "Archived")
                    {
                        return Conflict(new { message = "Đề thi đang ở trạng thái Lưu trữ. Vui lòng khôi phục về Bản nháp trước khi thêm câu hỏi." });
                    }

                    existingExamLinks = await _context.ExamQuestions
                        .Where(eq => eq.ExamId == request.ExamId.Value)
                        .ToListAsync();

                    int remainingSlots = QuestionExcelHelper.MaxExamQuestionCount - existingExamLinks.Count;
                    if (pendingItems.Count > remainingSlots)
                    {
                        return BadRequest(new
                        {
                            message = $"Đề thi hiện có {existingExamLinks.Count}/{QuestionExcelHelper.MaxExamQuestionCount} câu, chỉ có thể thêm tối đa {Math.Max(0, remainingSlots)} câu nữa. Vui lòng bỏ chọn bớt câu hỏi."
                        });
                    }
                }

                if (pendingItems.Count == 0)
                {
                    return Ok(new
                    {
                        message = "Không có câu hỏi mới nào được thêm (các câu đã chọn đều bị trùng hoặc không hợp lệ).",
                        insertedCount = 0,
                        skippedDuplicateCount,
                        skippedInvalidCount,
                        attachedToExamCount = 0,
                        insertedQuestionIds = Array.Empty<int>()
                    });
                }

                var now = DateTime.Now;
                var toInsert = new List<QuestionBank>(pendingItems.Count);
                var uploadsDir = Path.Combine(webRoot, "uploads", "question-images");

                Dictionary<string, string>? diskHashToUrl = null;
                if (pendingItems.Any(p => p.EmbeddedImageBytes != null))
                {
                    diskHashToUrl = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    if (Directory.Exists(uploadsDir))
                    {
                        foreach (var existingFile in Directory.EnumerateFiles(uploadsDir))
                        {
                            try
                            {
                                var existingBytes = await System.IO.File.ReadAllBytesAsync(existingFile);
                                var sha = QuestionExcelHelper.ComputeSha256Hex(existingBytes);
                                if (!diskHashToUrl.ContainsKey(sha))
                                {
                                    diskHashToUrl[sha] = $"/uploads/question-images/{Path.GetFileName(existingFile)}";
                                }
                            }
                            catch
                            {
                                // Bỏ qua file đang bị khóa nếu có
                            }
                        }
                    }
                }

                foreach (var (validated, embeddedBytes, embeddedExt, embeddedSha) in pendingItems)
                {
                    string? finalImageUrl = validated.ImageUrl;
                    if (embeddedBytes != null && !string.IsNullOrEmpty(embeddedExt))
                    {
                        if (embeddedSha != null && diskHashToUrl != null &&
                            diskHashToUrl.TryGetValue(embeddedSha, out var reusedUrl))
                        {
                            finalImageUrl = reusedUrl;
                        }
                        else
                        {
                            Directory.CreateDirectory(uploadsDir);
                            var fileName = $"{Guid.NewGuid()}{embeddedExt}";
                            var filePath = Path.Combine(uploadsDir, fileName);
                            await System.IO.File.WriteAllBytesAsync(filePath, embeddedBytes);
                            createdImagePaths.Add(filePath);
                            finalImageUrl = $"/uploads/question-images/{fileName}";
                            if (embeddedSha != null && diskHashToUrl != null)
                            {
                                diskHashToUrl[embeddedSha] = finalImageUrl;
                            }
                        }
                    }

                    toInsert.Add(new QuestionBank
                    {
                        Content = validated.Content,
                        OptionA = validated.OptionA,
                        OptionB = validated.OptionB,
                        OptionC = validated.OptionC,
                        OptionD = validated.OptionD,
                        CorrectOption = validated.CorrectOption,
                        Category = validated.Category,
                        Level = validated.Level,
                        Explanation = validated.Explanation,
                        ImageUrl = finalImageUrl,
                        ScorePerQuestion = 1.0,
                        IsActive = true,
                        CreatedAt = now
                    });
                }

                await _context.QuestionBank.AddRangeAsync(toInsert);
                await _context.SaveChangesAsync();

                int attachedToExamCount = 0;
                if (targetExam != null)
                {
                    int nextOrder = existingExamLinks.Count == 0
                        ? 1
                        : existingExamLinks.Max(eq => eq.OrderIndex ?? 0) + 1;

                    var examLinks = toInsert.Select((q, idx) => new ExamQuestion
                    {
                        ExamId = targetExam.ExamId,
                        QuestionId = q.QuestionId,
                        OrderIndex = nextOrder + idx
                    }).ToList();

                    await _context.ExamQuestions.AddRangeAsync(examLinks);
                    await _context.SaveChangesAsync();
                    attachedToExamCount = examLinks.Count;
                }

                await transaction.CommitAsync();

                return Ok(new
                {
                    message = targetExam != null
                        ? $"Đã thêm {toInsert.Count} câu hỏi vào Ngân hàng và gắn {attachedToExamCount} câu vào đề thi."
                        : $"Đã import thành công {toInsert.Count} câu hỏi vào Ngân hàng.",
                    insertedCount = toInsert.Count,
                    skippedDuplicateCount,
                    skippedInvalidCount,
                    attachedToExamCount,
                    insertedQuestionIds = toInsert.Select(q => q.QuestionId).ToList()
                });
            }
            catch (OperationCanceledException)
            {
                CleanupCreatedImages(createdImagePaths);
                return StatusCode(499, new { message = "Yêu cầu đã bị hủy." });
            }
            catch (Exception ex)
            {
                CleanupCreatedImages(createdImagePaths);
                return StatusCode(500, new { message = "Lỗi hệ thống khi lưu danh sách câu hỏi.", error = ex.Message });
            }
            finally
            {
                if (semaphoreAcquired)
                {
                    _excelCommitLock.Release();
                }
            }
        }

        private static void CleanupCreatedImages(IEnumerable<string> paths)
        {
            foreach (var path in paths)
            {
                try
                {
                    if (System.IO.File.Exists(path)) System.IO.File.Delete(path);
                }
                catch { /* ignore cleanup error */ }
            }
        }
    }

    public class ExcelImportCommitItem
    {
        public string? Content { get; set; }
        public string? OptionA { get; set; }
        public string? OptionB { get; set; }
        public string? OptionC { get; set; }
        public string? OptionD { get; set; }
        public string? CorrectOption { get; set; }
        public string? Category { get; set; }
        public string? Level { get; set; }
        public string? Explanation { get; set; }
        public string? ImageUrl { get; set; }
        public string? ImageBase64 { get; set; }
        public string? ImageExtension { get; set; }
    }

    public class CommitExcelImportRequest
    {
        public List<ExcelImportCommitItem> Items { get; set; } = new();
        public int? ExamId { get; set; }
    }
}
