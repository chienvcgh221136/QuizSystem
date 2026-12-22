using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using QuizApi.Controllers;
using QuizApi.Models;

namespace QuizApi.Services
{
    /// <summary>
    /// Nhận diện chủ đề (Category) của tệp PDF/Word tải lên bằng kết hợp:
    /// 1) Đối chiếu danh mục đã có trong QuestionBank
    /// 2) Phân loại ngữ nghĩa bằng AI (Groq) từ tên tệp & câu hỏi trích xuất
    /// 3) Bộ chấm điểm từ khóa đa môn học nội bộ làm fallback tức thời
    /// </summary>
    public static class DocumentTopicDetector
    {
        private sealed record SubjectProfile(string CanonicalName, string[] StrongKeywords, string[] SupportingKeywords);

        private static readonly HashSet<string> GenericCategoryNormalized = new(StringComparer.Ordinal)
        {
            "chung",
            "general",
            "topic category",
            "topic",
            "category",
            "chu de",
            "danh muc",
            "khac",
            "other",
            "others",
            "misc",
            "miscellaneous",
            "tai lieu",
            "document",
            "de thi",
            "exam",
            "quiz",
            "trac nghiem",
            "unknown",
            "khong ro",
            "khong xac dinh",
            "n a",
            "na",
            "none",
            "null",
            "default",
            "mac dinh"
        };

        private static readonly SubjectProfile[] SubjectProfiles =
        {
            new("ASP.NET Core",
                new[] { "asp.net core", "aspnet core", "asp net core", "asp.net", "aspnet", "blazor", "razor pages", "ef core", "entity framework" },
                new[] { "controllerbase", "iactionresult", "middleware", "dependency injection", "web api", "minimal api", "kestrel" }),

            new("C#",
                new[] { "c#", "csharp", "c sharp" },
                new[] { "linq", "console.writeline", "ienumerable", "iqueryable", "async/await", "sealed", "readonly", "namespace", "delegate" }),

            new(".NET Core",
                new[] { ".net core", "dotnet core", ".net", "dotnet" },
                new[] { "clr", "nuget", "msbuild", "ilasm", "garbage collector" }),

            new("SQL",
                new[] { "sql", "sql server", "t-sql", "tsql", "mysql", "postgresql", "oracle sql", "co so du lieu", "csdl", "database" },
                new[] { "select *", "select distinct", "inner join", "left join", "right join", "group by", "order by", "primary key", "foreign key", "stored procedure", "trigger", "having" }),

            new("Python",
                new[] { "python", "pandas", "numpy", "django", "flask", "fastapi", "pytorch" },
                new[] { "elif", "list comprehension", "tuple", "dictionary", "pip install", "virtualenv", "lambda", "__init__" }),

            new("Java",
                new[] { "java", "spring boot", "jvm", "jdk", "jre" },
                new[] { "system.out.println", "arraylist", "hashmap", "public static void main", "maven", "gradle", "hibernate" }),

            new("TypeScript",
                new[] { "typescript", "tsconfig" },
                new[] { "type alias", "interface", "generics", "readonly", "unknown", "never", "keyof" }),

            new("React",
                new[] { "reactjs", "react", "next.js", "nextjs", "react router" },
                new[] { "usestate", "useeffect", "usememo", "usecallback", "jsx", "tsx", "virtual dom", "props", "redux" }),

            new("JavaScript",
                new[] { "javascript", "ecmascript", "node.js", "nodejs", "es6" },
                new[] { "console.log", "document.queryselector", "event loop", "promise", "closure", "arrow function", "hoisting" }),

            new("HTML/CSS",
                new[] { "html", "css", "html5", "css3", "tailwind", "bootstrap" },
                new[] { "flexbox", "css grid", "semantic html", "box model", "media query", "selector", "z-index" }),

            new("C/C++",
                new[] { "c++", "cpp", "ngon ngu c", "lap trinh c" },
                new[] { "std::", "cout", "cin", "iostream", "stdio.h", "malloc", "con tro", "pointer", "printf", "scanf" }),

            new("Mạng máy tính",
                new[] { "mang may tinh", "computer network", "computer networks", "tcp/ip", "mo hinh osi" },
                new[] { "subnet", "router", "switch", "ipv4", "ipv6", "dns", "dhcp", "http", "https", "udp", "firewall", "mac address", "vlan" }),

            new("Hệ điều hành",
                new[] { "he dieu hanh", "operating system", "operating systems" },
                new[] { "deadlock", "semaphore", "mutex", "paging", "virtual memory", "cpu scheduling", "round robin", "kernel", "tien trinh", "da luong" }),

            new("Cấu trúc dữ liệu & Giải thuật",
                new[] { "cau truc du lieu", "giai thuat", "thuat toan", "data structure", "data structures", "algorithm" },
                new[] { "big-o", "linked list", "danh sach lien ket", "cay nhi phan", "binary tree", "hash table", "quicksort", "mergesort", "dijkstra", "stack", "queue", "bfs", "dfs" }),

            new("Toán",
                new[] { "toán", "toan hoc", "math", "mathematics", "giai tich", "dai so", "hinh hoc" },
                new[] { "dao ham", "tich phan", "nguyen ham", "phuong trinh", "bat phuong trinh", "ham so", "logarit", "ma tran", "xac suat", "luong giac", "so phuc", "vecto", "vector", "tam giac", "cuc dai", "cuc tieu", "tiem can" }),

            new("Vật lý",
                new[] { "vat ly", "vat li", "physics" },
                new[] { "dao dong dieu hoa", "song co", "dien xoay chieu", "quang hoc", "hat nhan", "dinh luat ohm", "dinh luat newton", "gia toc", "van toc", "tu truong", "dien truong", "cuong do dong dien", "dien tro", "cong suat", "buoc song", "tan so" }),

            new("Hóa học",
                new[] { "hoa hoc", "chemistry" },
                new[] { "este", "lipit", "cacbohidrat", "amino axit", "polime", "kim loai kiem", "phan ung oxi hoa", "dung dich", "h2so4", "naoh", "hcl", "ch3cooh", "bang tuan hoan", "hidrocacbon", "mol", "axit", "bazo" }),

            new("Sinh học",
                new[] { "sinh hoc", "biology" },
                new[] { "nhiem sac the", "dot bien gen", "di truyen", "tien hoa", "sinh thai", "te bao", "quang hop", "ho hap te bao", "nguyen phan", "giam phan", "riboxom", "adn", "arn", "protein", "gen" }),

            new("Tiếng Anh",
                new[] { "tieng anh", "english", "ielts", "toeic", "anh van" },
                new[] { "choose the correct answer", "choose the best answer", "mark the letter", "closest in meaning", "opposite in meaning", "pronunciation", "stressed differently", "reading comprehension", "fill in the blank", "underlined part", "grammar", "vocabulary" }),

            new("Ngữ văn",
                new[] { "ngu van", "van hoc", "literature" },
                new[] { "tac pham", "tac gia", "nhan vat", "bien phap tu tu", "truyen ngan", "nghi luan", "doan trich", "tho ca", "phong cach nghe thuat" }),

            new("Lịch sử",
                new[] { "lich su", "history", "su hoc" },
                new[]
                {
                    "cach mang thang tam", "dien bien phu", "khang chien", "trieu dai",
                    "hiep dinh gio-ne-vo", "hiep dinh pa-ri", "chien tranh the gioi", "chien tranh lanh",
                    "phong trao yeu nuoc", "thuc dan phap", "de quoc my", "nha nguyen", "nha tran",
                    "nha ly", "nha le", "van lang", "au lac", "hai ba trung", "ngo quyen", "bach dang",
                    "quang trung", "nguyen ai quoc", "viet minh", "tong khoi nghia", "lien xo",
                    "lien hop quoc", "cach mang cong nghiep", "phong kien", "thuoc dia"
                }),

            new("Địa lý",
                new[] { "dia ly", "dia li", "geography" },
                new[] { "dong bang song hong", "dong bang song cuu long", "khi hau nhiet doi", "vung kinh te", "do thi hoa", "tai nguyen thien nhien", "atlat", "gio mua", "dia hinh", "khoang san" }),

            new("GDCD",
                new[] { "gdcd", "giao duc cong dan", "kinh te va phap luat" },
                new[] { "vi pham phap luat", "quyen binh dang", "quyen cong dan", "hien phap", "trach nhiem phap ly", "vi pham hanh chinh", "vi pham dan su", "vi pham hinh su" }),

            new("Tin học",
                new[] { "tin hoc", "tin hoc van phong", "ic3", "mos" },
                new[] { "microsoft word", "microsoft excel", "powerpoint", "he nhi phan", "phan cung", "phan mem", "bang tinh", "vlookup", "sumif" }),

            new("IT",
                new[] { "cong nghe thong tin", "cntt", "information technology" },
                Array.Empty<string>())
        };

        private static readonly Regex NonAlphaNumSpaceRegex = new(
            @"[^\p{L}\p{N}\s\+\#\.\/\-]+",
            RegexOptions.Compiled);

        private static readonly Regex MultiSpaceRegex = new(
            @"\s+",
            RegexOptions.Compiled);

        public static bool IsGenericOrPlaceholderCategory(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return true;
            var norm = NormalizeSimple(value);
            return string.IsNullOrEmpty(norm) || GenericCategoryNormalized.Contains(norm);
        }

        public static string CleanAndClampCategory(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return string.Empty;
            var trimmed = value.Trim().Trim('"', '\'', '`', '*', '.', ':', ';', '-', '–', '—');
            trimmed = MultiSpaceRegex.Replace(trimmed, " ").Trim();
            if (trimmed.Length > 50)
            {
                trimmed = trimmed.Substring(0, 50).Trim();
            }
            return trimmed;
        }

        /// <summary>
        /// Đối chiếu tên chủ đề ứng viên với danh sách danh mục đang có trong QuestionBank
        /// (tránh phân mảnh kiểu "Toán học" vs "Toán", "Lập trình C#" vs "C#").
        /// </summary>
        public static string ReconcileWithAllowedCategories(string? rawCategory, IReadOnlyList<string> allowedCategories)
        {
            var cleaned = CleanAndClampCategory(rawCategory);
            if (string.IsNullOrEmpty(cleaned)) return string.Empty;

            var canonical = QuestionExcelHelper.CanonicalizeCategory(
                ChatbotController.ResolveCanonicalCategory(cleaned) ?? cleaned);
            if (string.IsNullOrWhiteSpace(canonical))
            {
                canonical = cleaned;
            }

            if (allowedCategories != null && allowedCategories.Count > 0)
            {
                var nonGenericAllowed = allowedCategories
                    .Where(c => !IsGenericOrPlaceholderCategory(c))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var exact = nonGenericAllowed.FirstOrDefault(c =>
                    string.Equals(c, canonical, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(c, cleaned, StringComparison.OrdinalIgnoreCase));
                if (exact != null) return exact;

                var canonicalMatch = nonGenericAllowed.FirstOrDefault(c =>
                    ChatbotController.IsCategoryMatch(c, canonical) ||
                    ChatbotController.IsCategoryMatch(c, cleaned));
                if (canonicalMatch != null) return canonicalMatch;

                // Nếu tên AI trả về chứa rõ tên 1 danh mục đã có trong kho (VD: "Lập trình C# cơ bản" -> "C#")
                var orderedBySpecificity = nonGenericAllowed
                    .OrderByDescending(c => c.Length)
                    .ToList();
                foreach (var allowed in orderedBySpecificity)
                {
                    if (string.Equals(allowed, "IT", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (ContainsTermWithBoundary(cleaned, allowed))
                        return allowed;
                }
            }

            return CleanAndClampCategory(canonical);
        }

        public sealed record LocalTopicEvidence(
            string? BestCategory,
            int BestScore,
            IReadOnlyDictionary<string, int> Scores);

        /// <summary>
        /// Nhận diện chủ đề nội bộ (nhanh, không gọi AI) từ tên tệp, tiêu đề và nội dung/câu hỏi trích xuất.
        /// Trả về null nếu không đủ tín hiệu rõ ràng.
        /// </summary>
        public static string? InferCategoryLocally(
            string? fileName,
            string? title,
            string? documentTextOrQuestionSample,
            IReadOnlyList<string>? allowedCategories = null)
        {
            return InferCategoryWithEvidence(fileName, title, documentTextOrQuestionSample, allowedCategories).BestCategory;
        }

        public static LocalTopicEvidence InferCategoryWithEvidence(
            string? fileName,
            string? title,
            string? documentTextOrQuestionSample,
            IReadOnlyList<string>? allowedCategories = null)
        {
            var fileStem = !string.IsNullOrWhiteSpace(fileName)
                ? Path.GetFileNameWithoutExtension(fileName)
                : string.Empty;
            var headerText = string.Join(" ", new[] { fileStem, title ?? string.Empty }).Trim();
            var bodyText = documentTextOrQuestionSample ?? string.Empty;
            if (bodyText.Length > 12000)
            {
                bodyText = bodyText.Substring(0, 12000);
            }

            var scores = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            void AddScore(string categoryName, int points)
            {
                if (points <= 0 || IsGenericOrPlaceholderCategory(categoryName)) return;
                scores[categoryName] = scores.TryGetValue(categoryName, out var existing)
                    ? existing + points
                    : points;
            }

            // 1. Chấm điểm trực tiếp theo các danh mục đang tồn tại trong QuestionBank
            if (allowedCategories != null)
            {
                foreach (var dbCat in allowedCategories.Where(c => !IsGenericOrPlaceholderCategory(c)))
                {
                    if (string.Equals(dbCat, "IT", StringComparison.OrdinalIgnoreCase))
                    {
                        if (ContainsUppercaseStandaloneIt(headerText))
                            AddScore(dbCat, 6);
                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(headerText) && ContainsTermWithBoundary(headerText, dbCat))
                    {
                        AddScore(dbCat, 8);
                    }
                    if (!string.IsNullOrWhiteSpace(bodyText))
                    {
                        int bodyHits = CountTermHits(bodyText, dbCat, maxHits: 4);
                        if (bodyHits > 0)
                        {
                            AddScore(dbCat, bodyHits * 2);
                        }
                    }
                }
            }

            // 2. Chấm điểm theo từ điển môn học / chủ đề phổ biến
            foreach (var profile in SubjectProfiles)
            {
                var targetName = ReconcileWithAllowedCategories(profile.CanonicalName, allowedCategories ?? Array.Empty<string>());
                if (string.IsNullOrWhiteSpace(targetName))
                {
                    targetName = profile.CanonicalName;
                }

                foreach (var kw in profile.StrongKeywords)
                {
                    if (!string.IsNullOrWhiteSpace(headerText) && ContainsTermWithBoundary(headerText, kw))
                    {
                        AddScore(targetName, 8);
                    }
                    if (!string.IsNullOrWhiteSpace(bodyText))
                    {
                        int hits = CountTermHits(bodyText, kw, maxHits: 4);
                        if (hits > 0)
                        {
                            AddScore(targetName, hits * 3);
                        }
                    }
                }

                foreach (var kw in profile.SupportingKeywords)
                {
                    if (!string.IsNullOrWhiteSpace(headerText) && ContainsTermWithBoundary(headerText, kw))
                    {
                        AddScore(targetName, 4);
                    }
                    if (!string.IsNullOrWhiteSpace(bodyText))
                    {
                        int hits = CountTermHits(bodyText, kw, maxHits: 3);
                        if (hits > 0)
                        {
                            AddScore(targetName, hits * 2);
                        }
                    }
                }
            }

            if (scores.Count == 0)
                return new LocalTopicEvidence(null, 0, scores);

            var best = scores
                .OrderByDescending(kv => kv.Value)
                .ThenByDescending(kv => kv.Key.Length)
                .First();

            // Yêu cầu ngưỡng tối thiểu >= 4 điểm để tránh gán nhầm chủ đề từ 1 từ ngẫu nhiên
            if (best.Value < 4)
                return new LocalTopicEvidence(null, best.Value, scores);

            var reconciledBest = ReconcileWithAllowedCategories(best.Key, allowedCategories ?? Array.Empty<string>());
            return new LocalTopicEvidence(reconciledBest, best.Value, scores);
        }

        /// <summary>
        /// Kết hợp và kiểm chứng chéo giữa nhãn AI trả về, bằng chứng nội dung cục bộ (tên file + tiêu đề + câu hỏi),
        /// và danh mục câu hỏi trùng trong kho để chống trường hợp AI ép chủ đề sang một danh mục sẵn có không liên quan (VD: ép "Lịch sử" thành "IT").
        /// </summary>
        public static string ResolveFinalCategory(
            string? aiCategory,
            string? fileName,
            string? title,
            string? documentTextOrQuestionSample,
            string? matchedBankCategory,
            IReadOnlyList<string> allowedCategories)
        {
            var evidence = InferCategoryWithEvidence(fileName, title, documentTextOrQuestionSample, allowedCategories);

            string reconciledAi = !IsGenericOrPlaceholderCategory(aiCategory)
                ? ReconcileWithAllowedCategories(aiCategory, allowedCategories)
                : string.Empty;

            if (!string.IsNullOrWhiteSpace(reconciledAi) && !IsGenericOrPlaceholderCategory(reconciledAi))
            {
                if (!string.IsNullOrWhiteSpace(evidence.BestCategory) &&
                    evidence.BestScore >= 6 &&
                    !AreEquivalentCategoryNames(reconciledAi, evidence.BestCategory))
                {
                    int aiScore = GetScoreForCategory(evidence.Scores, reconciledAi);
                    if (aiScore == 0 || (evidence.BestScore >= 8 && evidence.BestScore >= aiScore * 3))
                    {
                        return evidence.BestCategory;
                    }
                }

                return reconciledAi;
            }

            if (!string.IsNullOrWhiteSpace(evidence.BestCategory))
            {
                return evidence.BestCategory;
            }

            if (!IsGenericOrPlaceholderCategory(matchedBankCategory))
            {
                var reconciledBank = ReconcileWithAllowedCategories(matchedBankCategory, allowedCategories);
                if (!string.IsNullOrWhiteSpace(reconciledBank) && !IsGenericOrPlaceholderCategory(reconciledBank))
                {
                    return reconciledBank;
                }
            }

            return "Chung";
        }

        private static bool AreEquivalentCategoryNames(string a, string b)
        {
            if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return true;
            return ChatbotController.IsCategoryMatch(a, b) ||
                   string.Equals(NormalizeSimple(a), NormalizeSimple(b), StringComparison.Ordinal);
        }

        private static int GetScoreForCategory(IReadOnlyDictionary<string, int> scores, string category)
        {
            if (scores.TryGetValue(category, out var exact))
                return exact;

            foreach (var kv in scores)
            {
                if (AreEquivalentCategoryNames(kv.Key, category))
                    return kv.Value;
            }
            return 0;
        }

        /// <summary>
        /// Dùng AI (Groq) đọc tên tệp + mẫu câu hỏi trích xuất để xác định chính xác chủ đề của tệp
        /// (kể cả những chủ đề hoàn toàn mới chưa có trong QuestionBank hay từ điển từ khóa).
        /// Luôn trả về null một cách an toàn nếu AI lỗi/bận/trả kết quả chung chung.
        /// </summary>
        public static async Task<string?> ClassifyCategoryWithAiAsync(
            IGroqChatClient? groqClient,
            string? fileName,
            string? title,
            IReadOnlyList<Dictionary<string, object>> sampleQuestions,
            IReadOnlyList<string> allowedCategories,
            CancellationToken cancellationToken = default)
        {
            if (groqClient == null || sampleQuestions == null || sampleQuestions.Count == 0)
                return null;

            var knownCategories = (allowedCategories ?? Array.Empty<string>())
                .Where(c => !IsGenericOrPlaceholderCategory(c))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(30)
                .ToList();

            var knownListStr = knownCategories.Count > 0
                ? string.Join(", ", knownCategories.Select(c => $"\"{c}\""))
                : "(chưa có)";

            var sb = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(fileName))
                sb.AppendLine($"Tên tệp: {fileName.Trim()}");
            if (!string.IsNullOrWhiteSpace(title))
                sb.AppendLine($"Tiêu đề dự kiến: {title.Trim()}");
            sb.AppendLine("Mẫu câu hỏi trích xuất:");

            int added = 0;
            foreach (var q in sampleQuestions)
            {
                if (added >= 8 || sb.Length >= 1800) break;
                var qText = q.TryGetValue("text", out var t) ? t?.ToString()?.Trim() : null;
                if (string.IsNullOrWhiteSpace(qText)) continue;
                if (qText.Length > 200) qText = qText.Substring(0, 200) + "...";
                sb.AppendLine($"- {qText}");

                if (q.TryGetValue("options", out var optObj) && optObj is IEnumerable<object> objOpts)
                {
                    var optPreview = string.Join(" | ", objOpts.Select(o => o?.ToString()?.Trim()).Where(o => !string.IsNullOrEmpty(o)).Take(4));
                    if (!string.IsNullOrWhiteSpace(optPreview))
                    {
                        if (optPreview.Length > 140) optPreview = optPreview.Substring(0, 140) + "...";
                        sb.AppendLine($"  Đáp án: {optPreview}");
                    }
                }
                else if (optObj is IEnumerable<string> strOpts)
                {
                    var optPreview = string.Join(" | ", strOpts.Where(o => !string.IsNullOrWhiteSpace(o)).Select(o => o.Trim()).Take(4));
                    if (!string.IsNullOrWhiteSpace(optPreview))
                    {
                        if (optPreview.Length > 140) optPreview = optPreview.Substring(0, 140) + "...";
                        sb.AppendLine($"  Đáp án: {optPreview}");
                    }
                }
                added++;
            }

            if (added == 0) return null;

            string systemPrompt = $@"Bạn là bộ phân loại chủ đề môn học/lĩnh vực cho ngân hàng câu hỏi trắc nghiệm.
DANH MỤC THAM KHẢO ĐÃ CÓ TRONG KHO (CHỈ dùng nếu nội dung THỰC SỰ thuộc cùng môn học đó): [{knownListStr}]

Quy tắc BẮT BUỘC:
1. Đọc tên tệp và các câu hỏi mẫu để xác định ĐÚNG 1 chủ đề/môn học thật sự của tài liệu (1-4 từ, tối đa 50 ký tự).
2. CHỈ dùng tên trong danh mục tham khảo khi tài liệu thực sự thuộc cùng môn học/lĩnh vực đó.
3. TUYỆT ĐỐI KHÔNG ép một môn học khác sang danh mục không liên quan có sẵn trong kho (VD: tuyệt đối KHÔNG gán ""IT"", ""C#"", ""SQL"" cho tài liệu Lịch sử, Địa lý, Vật lý, Hóa học, Tiếng Anh... chỉ vì môn đó chưa có trong kho). Nếu là môn mới, hãy đặt tên môn học mới ngắn gọn, chính xác (VD: ""Lịch sử"", ""Vật lý"", ""Hóa học"", ""Tiếng Anh"", ""Python"", ""Kế toán"", ""An toàn lao động"").
4. KHÔNG trả về từ chung chung như ""Chung"", ""General"", ""Đề thi"", ""Tài liệu"" nếu có thể nhận ra chủ đề.
5. CHỈ trả về JSON thuần: {{""category"": ""Tên chủ đề""}} (không markdown, không giải thích).";

            try
            {
                var completion = await groqClient.ChatDetailedAsync(
                    systemPrompt,
                    new List<ChatMessage>(),
                    sb.ToString(),
                    new GroqRequestOptions(MaxTokens: 64),
                    cancellationToken);

                var raw = QuestionFormattingRules.StripOuterJsonCodeFence(completion.Content ?? string.Empty).Trim();
                if (string.IsNullOrWhiteSpace(raw)) return null;

                string? extracted = null;
                int jsonStart = raw.IndexOf('{');
                int jsonEnd = raw.LastIndexOf('}');
                if (jsonStart >= 0 && jsonEnd > jsonStart)
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(
                            QuestionFormattingRules.SanitizeInvalidJsonEscapes(raw.Substring(jsonStart, jsonEnd - jsonStart + 1)));
                        if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                            (doc.RootElement.TryGetProperty("category", out var catProp) ||
                             doc.RootElement.TryGetProperty("Category", out catProp) ||
                             doc.RootElement.TryGetProperty("topic", out catProp)) &&
                            catProp.ValueKind == JsonValueKind.String)
                        {
                            extracted = catProp.GetString();
                        }
                    }
                    catch
                    {
                        // Ignore malformed JSON from AI classifier and fall back safely
                    }
                }

                var cleaned = CleanAndClampCategory(extracted);
                if (IsGenericOrPlaceholderCategory(cleaned))
                    return null;

                return ReconcileWithAllowedCategories(cleaned, allowedCategories ?? Array.Empty<string>());
            }
            catch
            {
                return null;
            }
        }

        public static string BuildQuestionSampleText(IEnumerable<Dictionary<string, object>> questions, int maxChars = 6000)
        {
            var sb = new StringBuilder();
            foreach (var q in questions)
            {
                if (sb.Length >= maxChars) break;
                if (q.TryGetValue("text", out var t) && t != null)
                {
                    sb.AppendLine(t.ToString());
                }
                if (q.TryGetValue("options", out var optObj))
                {
                    if (optObj is IEnumerable<string> strOpts)
                    {
                        foreach (var o in strOpts) sb.Append(o).Append(' ');
                        sb.AppendLine();
                    }
                    else if (optObj is IEnumerable<object> objOpts)
                    {
                        foreach (var o in objOpts) sb.Append(o?.ToString()).Append(' ');
                        sb.AppendLine();
                    }
                }
            }
            return sb.ToString();
        }

        private static bool ContainsUppercaseStandaloneIt(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            return Regex.IsMatch(text, @"(?<![\p{L}\p{N}])IT(?![\p{L}\p{N}])");
        }

        private static bool ContainsTermWithBoundary(string source, string term)
        {
            return CountTermHits(source, term, maxHits: 1) > 0;
        }

        private static int CountTermHits(string source, string term, int maxHits)
        {
            if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(term)) return 0;

            var rawTerm = term.Trim().ToLowerInvariant();
            if (rawTerm is "c#" or "csharp" or "c sharp")
            {
                return Math.Min(maxHits, Regex.Matches(
                    source,
                    @"(?<![\p{L}\p{N}])(?:c#|csharp|c\s+sharp)(?![\p{L}\p{N}#])",
                    RegexOptions.IgnoreCase).Count);
            }
            if (rawTerm is "c++" or "cpp")
            {
                return Math.Min(maxHits, Regex.Matches(
                    source,
                    @"(?<![\p{L}\p{N}])(?:c\+\+|cpp)(?![\p{L}\p{N}\+])",
                    RegexOptions.IgnoreCase).Count);
            }
            if (rawTerm.StartsWith(".net", StringComparison.Ordinal))
            {
                var pattern = rawTerm == ".net core"
                    ? @"(?<![\p{L}\p{N}])(?:\.net\s*core|dotnet\s*core)(?![\p{L}\p{N}])"
                    : @"(?<![\p{L}\p{N}])(?:\.net|dotnet)(?![\p{L}\p{N}])";
                return Math.Min(maxHits, Regex.Matches(source, pattern, RegexOptions.IgnoreCase).Count);
            }

            if (rawTerm == "toán")
            {
                // Phân biệt rõ "toán" (môn Toán) với "toàn" ("an toàn", "hoàn toàn", "toàn bộ", "toàn quốc"...)
                var lowerSource = source.Normalize(NormalizationForm.FormC).ToLowerInvariant();
                int exactVietnameseHits = Regex.Matches(
                    lowerSource,
                    @"(?<![\p{L}\p{N}])toán(?![\p{L}\p{N}])",
                    RegexOptions.CultureInvariant).Count;
                if (exactVietnameseHits > 0)
                    return Math.Min(maxHits, exactVietnameseHits);

                // Chỉ chấp nhận "toan" không dấu khi đi cùng bối cảnh tên file/đề thi rõ ràng (tránh "an toan", "toan bo"...)
                var folded = NormalizeForKeywordSearch(source);
                int contextualHits = Regex.Matches(
                    folded,
                    @"(?<![\p{L}\p{N}])(?:de\s+thi|bai\s+tap|on\s+tap|kiem\s+tra|mon|chu\s+de)\s+toan(?![\p{L}\p{N}])|(?<![\p{L}\p{N}])toan\s*(?:10|11|12|9|8|7|6|cao\s+cap|roi\s+rac)(?![\p{L}\p{N}])",
                    RegexOptions.CultureInvariant).Count;
                return Math.Min(maxHits, contextualHits);
            }

            var normSource = NormalizeForKeywordSearch(source);
            var normTerm = NormalizeForKeywordSearch(term);
            if (string.IsNullOrEmpty(normTerm)) return 0;

            var escaped = Regex.Escape(normTerm);
            var regexPattern = $@"(?<![\p{{L}}\p{{N}}]){escaped}(?![\p{{L}}\p{{N}}])";
            var matches = Regex.Matches(normSource, regexPattern, RegexOptions.CultureInvariant);
            return Math.Min(maxHits, matches.Count);
        }

        private static string NormalizeSimple(string value)
        {
            var folded = RemoveDiacritics(value.Trim().ToLowerInvariant());
            folded = Regex.Replace(folded, @"[^\p{L}\p{N}\s]+", " ");
            return MultiSpaceRegex.Replace(folded, " ").Trim();
        }

        private static string NormalizeForKeywordSearch(string value)
        {
            var folded = RemoveDiacritics(value.ToLowerInvariant());
            folded = NonAlphaNumSpaceRegex.Replace(folded, " ");
            return MultiSpaceRegex.Replace(folded, " ").Trim();
        }

        private static string RemoveDiacritics(string value)
        {
            var decomposed = value.Replace('đ', 'd').Replace('Đ', 'D').Normalize(NormalizationForm.FormD);
            var sb = new StringBuilder(decomposed.Length);
            foreach (var ch in decomposed)
            {
                if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
                {
                    sb.Append(ch);
                }
            }
            return sb.ToString().Normalize(NormalizationForm.FormC);
        }
    }
}
