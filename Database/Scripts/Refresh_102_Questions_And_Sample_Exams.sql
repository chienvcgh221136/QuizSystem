/*
===============================================================================
Refresh 102 Questions & 5 Sample Published Exams (Atomic Single-Batch Script)
Target Databases : QuizSystemDB_RefreshTest (dry-run) OR QuizSystemDB (gated)
Safety Rules     :
  - Single batch (NO GO separators).
  - First executable gate checks DB_NAME() and SESSION_CONTEXT('AllowProductionRefresh')
    with IF (...) BEGIN ;THROW ... END; before any metadata or data access.
  - Pre-flight metadata checks outside transaction: table existence, bidirectional
    column-level FK verification (sys.foreign_keys + sys.foreign_key_columns),
    AgentLogs.CreatedExamId nullability, table DML + database DDL triggers,
    and sys.identity_columns (seed=1, increment=1).
  - Locked transaction (SET LOCK_TIMEOUT 5000 + TABLOCKX, HOLDLOCK) checks
    ExamResults.Status = 'In_Progress' and active Admin, performs FK-safe cleanup,
    natural IDENTITY allocation (NO SET IDENTITY_INSERT), inserts 102 curated
    questions and 5 topic-diverse Published sample exams, and asserts all
    invariants before COMMIT.
  - NEVER touches dbo.Users or dbo.ChatMessages.
===============================================================================
*/

SET NOCOUNT ON;
SET XACT_ABORT ON;

-- ============================================================================
-- 1. PRODUCTION GUARD (MUST EXECUTE FIRST)
-- ============================================================================
IF DB_NAME() NOT IN (N'QuizSystemDB_RefreshTest', N'QuizSystemDB')
BEGIN
    ;THROW 50001, N'[Refresh] Script chi duoc phep chay tren QuizSystemDB_RefreshTest hoac QuizSystemDB.', 1;
END;

IF DB_NAME() = N'QuizSystemDB'
   AND ISNULL(TRY_CAST(SESSION_CONTEXT(N'AllowProductionRefresh') AS NVARCHAR(10)), N'') <> N'1'
BEGIN
    ;THROW 50002, N'[Refresh] Bi chan boi Production Guard: hay bat SESSION_CONTEXT AllowProductionRefresh=1 sau khi xac nhan.', 1;
END;

-- ============================================================================
-- 2. PRE-FLIGHT METADATA CHECKS (OUTSIDE TRANSACTION)
-- ============================================================================
IF OBJECT_ID(N'dbo.Users', N'U') IS NULL
   OR OBJECT_ID(N'dbo.QuestionBank', N'U') IS NULL
   OR OBJECT_ID(N'dbo.Exams', N'U') IS NULL
   OR OBJECT_ID(N'dbo.ExamQuestions', N'U') IS NULL
   OR OBJECT_ID(N'dbo.ExamResults', N'U') IS NULL
   OR OBJECT_ID(N'dbo.ExamSnapshotQuestions', N'U') IS NULL
   OR OBJECT_ID(N'dbo.UserAnswers', N'U') IS NULL
   OR OBJECT_ID(N'dbo.WrongQuestionProgress', N'U') IS NULL
   OR OBJECT_ID(N'dbo.Notifications', N'U') IS NULL
   OR OBJECT_ID(N'dbo.ChatMessages', N'U') IS NULL
BEGIN
    ;THROW 50003, N'[Refresh] Thieu mot hoac nhieu bang bat buoc trong database muc tieu.', 1;
END;

DECLARE @ClearedTables TABLE (SchemaName SYSNAME NOT NULL, TableName SYSNAME NOT NULL, ObjId INT NOT NULL PRIMARY KEY);
INSERT INTO @ClearedTables (SchemaName, TableName, ObjId)
SELECT s.name, t.name, t.object_id
FROM sys.tables t
JOIN sys.schemas s ON t.schema_id = s.schema_id
WHERE s.name = N'dbo'
  AND t.name IN (
      N'WrongQuestionProgress',
      N'UserAnswers',
      N'ExamSnapshotQuestions',
      N'ExamResults',
      N'ExamQuestions',
      N'Exams',
      N'QuestionBank',
      N'Notifications'
  );

IF (SELECT COUNT(*) FROM @ClearedTables) <> 8
BEGIN
    ;THROW 50003, N'[Refresh] Khong the anh xa du 8 bang muc tieu trong dbo.', 1;
END;

-- 2a. Reject any multi-column FK touching cleared tables
IF EXISTS (
    SELECT 1
    FROM sys.foreign_keys fk
    WHERE (
        fk.parent_object_id IN (SELECT ObjId FROM @ClearedTables)
        OR fk.referenced_object_id IN (SELECT ObjId FROM @ClearedTables)
    )
    AND (SELECT COUNT(*) FROM sys.foreign_key_columns fkc WHERE fkc.constraint_object_id = fk.object_id) <> 1
)
BEGIN
    ;THROW 50003, N'[Refresh] Phat hien FK da cot lien quan den bang muc tieu. Huy thuc thi.', 1;
END;

-- 2b. Inbound FKs from outside cleared tables -> cleared tables (column-level check)
IF EXISTS (
    SELECT 1
    FROM sys.foreign_keys fk
    JOIN sys.foreign_key_columns fkc ON fk.object_id = fkc.constraint_object_id
    JOIN sys.tables pt ON fk.parent_object_id = pt.object_id
    JOIN sys.schemas ps ON pt.schema_id = ps.schema_id
    JOIN sys.columns pc ON fkc.parent_object_id = pc.object_id AND fkc.parent_column_id = pc.column_id
    JOIN sys.tables rt ON fk.referenced_object_id = rt.object_id
    JOIN sys.schemas rs ON rt.schema_id = rs.schema_id
    JOIN sys.columns rc ON fkc.referenced_object_id = rc.object_id AND fkc.referenced_column_id = rc.column_id
    WHERE fk.referenced_object_id IN (SELECT ObjId FROM @ClearedTables)
      AND fk.parent_object_id NOT IN (SELECT ObjId FROM @ClearedTables)
      AND NOT (
          ps.name = N'dbo' AND pt.name = N'AgentLogs' AND pc.name = N'CreatedExamId'
          AND rs.name = N'dbo' AND rt.name = N'Exams' AND rc.name = N'ExamId'
          AND fk.delete_referential_action_desc = N'NO_ACTION'
      )
)
BEGIN
    ;THROW 50003, N'[Refresh] Phat hien inbound FK khong nam trong danh sach cho phep toi bang muc tieu.', 1;
END;

-- 2c. Outbound FKs from cleared tables -> external tables (column-level check)
IF EXISTS (
    SELECT 1
    FROM sys.foreign_keys fk
    JOIN sys.foreign_key_columns fkc ON fk.object_id = fkc.constraint_object_id
    JOIN sys.tables pt ON fk.parent_object_id = pt.object_id
    JOIN sys.schemas ps ON pt.schema_id = ps.schema_id
    JOIN sys.columns pc ON fkc.parent_object_id = pc.object_id AND fkc.parent_column_id = pc.column_id
    JOIN sys.tables rt ON fk.referenced_object_id = rt.object_id
    JOIN sys.schemas rs ON rt.schema_id = rs.schema_id
    JOIN sys.columns rc ON fkc.referenced_object_id = rc.object_id AND fkc.referenced_column_id = rc.column_id
    WHERE fk.parent_object_id IN (SELECT ObjId FROM @ClearedTables)
      AND fk.referenced_object_id NOT IN (SELECT ObjId FROM @ClearedTables)
      AND NOT (
          fk.delete_referential_action_desc = N'NO_ACTION'
          AND rs.name = N'dbo' AND rt.name = N'Users' AND rc.name = N'UserId'
          AND ps.name = N'dbo'
          AND (
              (pt.name = N'Exams' AND pc.name = N'ApprovedBy')
              OR (pt.name = N'ExamResults' AND pc.name = N'UserId')
              OR (pt.name = N'WrongQuestionProgress' AND pc.name = N'UserId')
          )
      )
)
BEGIN
    ;THROW 50004, N'[Refresh] Phat hien outbound FK ngoai danh sach an toan duoc duyet.', 1;
END;

-- 2d. Verify dbo.AgentLogs.CreatedExamId nullability & FK structure if table exists
IF OBJECT_ID(N'dbo.AgentLogs', N'U') IS NOT NULL
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM sys.columns c
        WHERE c.object_id = OBJECT_ID(N'dbo.AgentLogs', N'U')
          AND c.name = N'CreatedExamId'
          AND c.is_nullable = 1
    )
    BEGIN
        ;THROW 50009, N'[Refresh] Cot dbo.AgentLogs.CreatedExamId khong ton tai hoac khong cho phep NULL.', 1;
    END;

    IF NOT EXISTS (
        SELECT 1
        FROM sys.foreign_keys fk
        JOIN sys.foreign_key_columns fkc ON fk.object_id = fkc.constraint_object_id
        JOIN sys.columns pc ON fkc.parent_object_id = pc.object_id AND fkc.parent_column_id = pc.column_id
        JOIN sys.columns rc ON fkc.referenced_object_id = rc.object_id AND fkc.referenced_column_id = rc.column_id
        WHERE fk.parent_object_id = OBJECT_ID(N'dbo.AgentLogs', N'U')
          AND fk.referenced_object_id = OBJECT_ID(N'dbo.Exams', N'U')
          AND pc.name = N'CreatedExamId'
          AND rc.name = N'ExamId'
          AND fk.delete_referential_action_desc = N'NO_ACTION'
    )
    BEGIN
        ;THROW 50009, N'[Refresh] Cau truc FK dbo.AgentLogs(CreatedExamId) -> dbo.Exams(ExamId) khong khop quy chuan NO_ACTION.', 1;
    END;
END;

-- 2e. Audit table-level DML triggers on cleared tables, AgentLogs, Users, ChatMessages
IF EXISTS (
    SELECT 1
    FROM sys.triggers tr
    WHERE tr.parent_class = 1
      AND (
          tr.parent_id IN (SELECT ObjId FROM @ClearedTables)
          OR tr.parent_id IN (
              OBJECT_ID(N'dbo.AgentLogs', N'U'),
              OBJECT_ID(N'dbo.Users', N'U'),
              OBJECT_ID(N'dbo.ChatMessages', N'U')
          )
      )
)
BEGIN
    ;THROW 50005, N'[Refresh] Phat hien DML trigger chua duoc danh gia tren bang muc tieu hoac bang duoc bao toan.', 1;
END;

-- 2f. Audit database-level DDL triggers
IF EXISTS (
    SELECT 1
    FROM sys.triggers tr
    WHERE tr.parent_class = 0
      AND tr.is_disabled = 0
)
BEGIN
    ;THROW 50006, N'[Refresh] Phat hien database-level DDL trigger dang bat trong database.', 1;
END;

-- 2g. Verify IDENTITY seed=1, increment=1 on QuestionBank.QuestionId & Exams.ExamId
IF NOT EXISTS (
    SELECT 1
    FROM sys.identity_columns ic
    WHERE ic.object_id = OBJECT_ID(N'dbo.QuestionBank', N'U')
      AND ic.name = N'QuestionId'
      AND TRY_CAST(ic.seed_value AS BIGINT) = 1
      AND TRY_CAST(ic.increment_value AS BIGINT) = 1
)
BEGIN
    ;THROW 50010, N'[Refresh] Identity dbo.QuestionBank.QuestionId khong co seed=1, increment=1.', 1;
END;

IF NOT EXISTS (
    SELECT 1
    FROM sys.identity_columns ic
    WHERE ic.object_id = OBJECT_ID(N'dbo.Exams', N'U')
      AND ic.name = N'ExamId'
      AND TRY_CAST(ic.seed_value AS BIGINT) = 1
      AND TRY_CAST(ic.increment_value AS BIGINT) = 1
)
BEGIN
    ;THROW 50010, N'[Refresh] Identity dbo.Exams.ExamId khong co seed=1, increment=1.', 1;
END;

-- ============================================================================
-- 3. STAGING SEED DATA (102 CURATED QUESTIONS ACROSS 5 CATEGORIES)
-- ============================================================================
DECLARE @SeedQuestions TABLE (
    SeedKey INT NOT NULL PRIMARY KEY,
    Category NVARCHAR(50) NOT NULL,
    [Level] NVARCHAR(20) NOT NULL,
    Topic NVARCHAR(60) NOT NULL,
    SampleExamOrder INT NULL,
    Content NVARCHAR(MAX) NOT NULL,
    OptionA NVARCHAR(500) NOT NULL,
    OptionB NVARCHAR(500) NOT NULL,
    OptionC NVARCHAR(500) NOT NULL,
    OptionD NVARCHAR(500) NOT NULL,
    CorrectOption CHAR(1) NOT NULL,
    Explanation NVARCHAR(MAX) NOT NULL
);

-- ------------------------- C# (24 cau: 8 So cap, 8 Trung cap, 8 Cao cap) -------------------------
INSERT INTO @SeedQuestions (SeedKey, Category, [Level], Topic, SampleExamOrder, Content, OptionA, OptionB, OptionC, OptionD, CorrectOption, Explanation)
VALUES
(1, N'C#', N'Sơ cấp', N'Kiểu dữ liệu & Phép toán', 1,
 N'Kết quả của biểu thức `7 / 2` trong C# khi cả hai toán hạng đều là kiểu `int` là bao nhiêu?',
 N'3.5', N'3', N'4', N'3.0', 'B',
 N'Trong C#, phép chia giữa hai số nguyên `int` thực hiện chia lấy phần nguyên và bỏ phần thập phân, nên `7 / 2` cho kết quả là `3`.'),

(2, N'C#', N'Sơ cấp', N'Biến & Hằng số', 2,
 N'Từ khóa nào trong C# khai báo một hằng số mà giá trị phải được xác định ngay tại thời điểm biên dịch (compile-time)?',
 N'const', N'readonly', N'static', N'sealed', 'A',
 N'`const` là hằng số compile-time bắt buộc gán giá trị ngay khi khai báo; `readonly` có thể gán trong constructor lúc runtime.'),

(3, N'C#', N'Sơ cấp', N'Chuỗi & Kiểu giá trị', 3,
 N'Trong các kiểu dữ liệu sau của C#, kiểu nào là kiểu tham chiếu (reference type)?',
 N'int', N'bool', N'string', N'struct', 'C',
 N'`string` là kiểu tham chiếu (dù có ngữ nghĩa bất biến), còn `int`, `bool` và `struct` đều là kiểu giá trị (value type).'),

(4, N'C#', N'Sơ cấp', N'Vòng lặp', 4,
 N'Vòng lặp nào trong C# đảm bảo khối lệnh bên trong được thực thi ít nhất một lần trước khi kiểm tra điều kiện?',
 N'for', N'while', N'foreach', N'do-while', 'D',
 N'`do-while` kiểm tra điều kiện ở cuối vòng lặp nên thân vòng lặp luôn chạy tối thiểu 1 lần ngay cả khi điều kiện ban đầu sai.'),

(5, N'C#', N'Sơ cấp', N'OOP Cơ bản', 5,
 N'Phạm vi truy cập (access modifier) nào cho phép thành viên chỉ được truy cập bên trong chính lớp khai báo nó hoặc các lớp kế thừa từ nó?',
 N'private', N'protected', N'internal', N'public', 'B',
 N'`protected` giới hạn quyền truy cập trong lớp hiện tại và các lớp con kế thừa; `internal` giới hạn theo assembly.'),

(6, N'C#', N'Sơ cấp', N'Console & Nhập xuất', NULL,
 N'Phương thức nào của lớp `Console` đọc toàn bộ một dòng văn bản người dùng nhập vào cho tới khi nhấn Enter?',
 N'Console.Read()', N'Console.ReadKey()', N'Console.ReadLine()', N'Console.WriteLine()', 'C',
 N'`Console.ReadLine()` trả về `string?` chứa toàn bộ dòng vừa nhập, khác với `Read()` chỉ đọc mã ký tự đơn hoặc `ReadKey()` đọc phím bấm.'),

(7, N'C#', N'Sơ cấp', N'Kế thừa', NULL,
 N'Toán tử/ký hiệu nào được dùng để một lớp `Dog` kế thừa lớp `Animal` trong C#?',
 N'class Dog : Animal', N'class Dog extends Animal', N'class Dog inherits Animal', N'class Dog -> Animal', 'A',
 N'C# sử dụng dấu hai chấm `:` để khai báo kế thừa lớp hoặc triển khai interface, không dùng từ khóa `extends` như Java.'),

(8, N'C#', N'Sơ cấp', N'Chuỗi nội suy', NULL,
 N'Ký tự tiền tố nào cho phép chèn trực tiếp biểu thức C# vào trong dấu ngoặc nhọn `{...}` của một chuỗi (string interpolation)?',
 N'@', N'#', N'&', N'$', 'D',
 N'Tiền tố `$` bật tính năng string interpolation (ví dụ `$"Xin chào {name}"`), còn `@` là verbatim string giữ nguyên ký tự escape.'),

(9, N'C#', N'Trung cấp', N'OOP & Đa hình', 6,
 N'Để một phương thức ở lớp con có thể ghi đè (`override`) phương thức cùng chữ ký của lớp cha, phương thức ở lớp cha (không phải `abstract`) cần gắn từ khóa nào?',
 N'static', N'virtual', N'sealed', N'const', 'B',
 N'Trong C#, lớp cha phải đánh dấu `virtual` (hoặc `abstract`/`override`) để cho phép lớp dẫn xuất dùng `override` thực hiện đa hình runtime.'),

(10, N'C#', N'Trung cấp', N'Tham số ref & out', 7,
 N'Điểm khác biệt bắt buộc giữa từ khóa `ref` và `out` khi truyền tham số vào phương thức C# là gì?',
 N'`ref` chỉ dùng cho kiểu giá trị còn `out` chỉ dùng cho kiểu tham chiếu',
 N'`out` chỉ hoạt động với kiểu nguyên thủy như `int` và `double`',
 N'`ref` sao chép giá trị mới còn `out` không thay đổi biến gốc',
 N'`out` không bắt buộc khởi tạo biến trước khi truyền nhưng phương thức được gọi phải gán giá trị trước khi thoát', 'D',
 N'Với `ref`, biến truyền vào phải được khởi tạo trước khi gọi; với `out`, biến không cần khởi tạo trước nhưng bên trong hàm bắt buộc phải gán giá trị trước khi return.'),

(11, N'C#', N'Trung cấp', N'LINQ', 8,
 N'Trong LINQ, sự khác biệt chính giữa `FirstOrDefault()` và `SingleOrDefault()` khi tập dữ liệu có từ 2 phần tử thỏa điều kiện trở lên là gì?',
 N'`FirstOrDefault()` trả về phần tử đầu tiên, còn `SingleOrDefault()` ném ra `InvalidOperationException`',
 N'`FirstOrDefault()` ném ngoại lệ, còn `SingleOrDefault()` trả về phần tử cuối cùng',
 N'Cả hai đều trả về `null` khi có nhiều hơn 1 phần tử khớp',
 N'`SingleOrDefault()` chỉ dùng được cho mảng tĩnh `T[]`', 'A',
 N'`FirstOrDefault()` lấy ngay phần tử đầu tiên khớp điều kiện; `SingleOrDefault()` yêu cầu tối đa chỉ 1 phần tử khớp và sẽ ném `InvalidOperationException` nếu có >= 2 phần tử.'),

(12, N'C#', N'Trung cấp', N'Xử lý ngoại lệ & Null', 9,
 N'Toán tử `??` (null-coalescing operator) trong biểu thức `string name = input ?? "Khách";` thực hiện hành vi gì?',
 N'Ném `ArgumentNullException` nếu `input` bằng `null`',
 N'Gán `"Khách"` vào `input` ngay cả khi `input` là chuỗi rỗng `""`',
 N'Trả về `input` nếu `input` khác `null`, ngược lại trả về `"Khách"`',
 N'So sánh bằng theo giá trị giữa `input` và `"Khách"`', 'C',
 N'Toán tử `a ?? b` trả về `a` khi `a != null` và trả về giá trị dự phòng `b` khi `a == null` (chuỗi rỗng `""` không phải `null`).'),

(13, N'C#', N'Trung cấp', N'Collections & Generic', 10,
 N'Cấu trúc dữ liệu nào trong `System.Collections.Generic` lưu trữ các phần tử duy nhất (không trùng lặp) với tốc độ tra cứu trung bình $O(1)$?',
 N'List<T>', N'LinkedList<T>', N'Queue<T>', N'HashSet<T>', 'D',
 N'`HashSet<T>` dùng bảng băm nội bộ nên tự loại bỏ phần tử trùng lặp và hỗ trợ kiểm tra `Contains` với độ phức tạp trung bình O(1).'),

(14, N'C#', N'Trung cấp', N'Interface & Abstract Class', NULL,
 N'Trong C#, một lớp (class) thông thường có thể kế thừa trực tiếp tối đa bao nhiêu lớp cha và triển khai bao nhiêu interface?',
 N'1 lớp cha và nhiều interface', N'Nhiều lớp cha và 1 interface', N'Chỉ 1 lớp cha và 1 interface', N'Nhiều lớp cha và nhiều interface', 'A',
 N'C# chỉ hỗ trợ đơn kế thừa cho class (tối đa 1 lớp cơ sở) để tránh xung đột kim cương, nhưng cho phép một class triển khai nhiều interface.'),

(15, N'C#', N'Trung cấp', N'Delegate & Lambda', NULL,
 N'Delegate dựng sẵn `Func<int, string, bool>` trong .NET mô tả phương thức có chữ ký như thế nào?',
 N'Nhận 3 tham số `int`, `string`, `bool` và trả về `void`',
 N'Nhận 2 tham số `int`, `string` và trả về kiểu `bool`',
 N'Nhận 1 tham số `int` và trả về cặp `(string, bool)`',
 N'Không nhận tham số nào và trả về `int`', 'B',
 N'Trong họ `Func<T1, ..., TResult>`, các tham số đầu là kiểu đầu vào và kiểu cuối cùng luôn là kiểu trả về; phương thức trả về `void` dùng `Action<...>`.'),

(16, N'C#', N'Trung cấp', N'StringBuilder', NULL,
 N'Vì sao nên dùng `StringBuilder` thay cho toán tử `+` khi ghép hàng nghìn chuỗi trong vòng lặp C#?',
 N'`StringBuilder` tự động mã hóa UTF-8 sang ASCII để giảm một nửa RAM',
 N'`StringBuilder` biến `string` thành value type nằm hoàn toàn trên stack',
 N'Vì `string` là bất biến (immutable), mỗi phép `+` cấp phát chuỗi mới trên heap còn `StringBuilder` thao tác trên bộ đệm có thể thay đổi',
 N'`StringBuilder` bỏ qua kiểm tra null nên chạy nhanh hơn', 'C',
 N'Do `string` là bất biến, ghép chuỗi liên tục trong vòng lặp tạo ra rất nhiều đối tượng rác trên heap; `StringBuilder` ghi nối vào buffer nội bộ giúp giảm áp lực GC.'),

(17, N'C#', N'Cao cấp', N'Bất đồng bộ (Async/Await)', 11,
 N'Trong thư viện hoặc mã không cần đồng bộ lại ngữ cảnh giao diện (UI context), gọi `.ConfigureAwait(false)` trên một `Task` có tác dụng gì?',
 N'Ép `Task` chạy đồng bộ trên luồng hiện tại bằng cách chặn luồng',
 N'Cho phép phần tiếp theo sau `await` chạy trên bất kỳ luồng ThreadPool nào mà không cần quay lại `SynchronizationContext` ban đầu',
 N'Hủy bỏ `Task` tự động nếu thời gian chạy vượt quá timeout mặc định',
 N'Chuyển ngoại lệ bên trong `Task` thành giá trị `null`', 'B',
 N'`ConfigureAwait(false)` không ép quay lại `SynchronizationContext` ban đầu sau khi `await` hoàn tất, giúp giảm nguy cơ deadlock và chi phí chuyển ngữ cảnh trong thư viện.'),

(18, N'C#', N'Cao cấp', N'Garbage Collector', 12,
 N'Trong .NET Garbage Collector (GC), đối tượng có kích thước lớn (thường từ 85.000 bytes trở lên) được cấp phát trực tiếp vào vùng nhớ nào?',
 N'Generation 0 (Gen 0)', N'Stack của luồng gọi', N'Large Object Heap (LOH)', N'Unmanaged Code Segment', 'C',
 N'Các đối tượng >= 85.000 bytes được cấp phát thẳng vào Large Object Heap (LOH, thu gom cùng Gen 2) để tránh chi phí sao chép bộ nhớ lớn ở Gen 0/Gen 1.'),

(19, N'C#', N'Cao cấp', N'Hiệu năng & Bộ nhớ (Span)', 13,
 N'`Span<T>` trong C# được định nghĩa là `ref struct` nhằm mục đích cốt lõi nào?',
 N'Cho phép lưu `Span<T>` vào biến tĩnh `static` toàn cục để chia sẻ giữa các luồng',
 N'Thay thế hoàn toàn `Task<T>` trong lập trình bất đồng bộ',
 N'Tự động tuần tự hóa dữ liệu sang JSON khi truyền qua HTTP',
 N'Đảm bảo `Span<T>` chỉ tồn tại trên stack và không bị boxing lên heap, giúp cắt/truy cập vùng nhớ liên tiếp mà không cấp phát thêm', 'D',
 N'Vì là `ref struct`, `Span<T>` không thể bị box lên managed heap hoặc làm field của class thường/async state machine, bảo toàn an toàn bộ nhớ khi thao tác vùng nhớ liên tiếp zero-allocation.'),

(20, N'C#', N'Cao cấp', N'IEnumerable vs IQueryable', 14,
 N'Sự khác biệt bản chất khi dùng `IQueryable<T>` so với `IEnumerable<T>` để truy vấn EF Core tới SQL Server là gì?',
 N'`IQueryable<T>` lưu cây biểu thức (`Expression Tree`) để provider dịch sang SQL và lọc ngay trên database, còn `IEnumerable<T>` lọc trên bộ nhớ ứng dụng sau khi tải dữ liệu',
 N'`IEnumerable<T>` luôn sinh câu lệnh SQL tối ưu hơn `IQueryable<T>`',
 N'`IQueryable<T>` thực thi truy vấn ngay lập tức tại thời điểm gọi `.Where()`',
 N'`IEnumerable<T>` chỉ đọc được một bảng còn `IQueryable<T>` bắt buộc phải JOIN', 'A',
 N'`IQueryable<T>` biểu diễn truy vấn dưới dạng `Expression<Func<...>>` để EF Core biên dịch thành SQL chạy phía DB; chuyển sang `IEnumerable<T>` quá sớm sẽ kéo toàn bộ bảng về RAM rồi mới lọc.'),

(21, N'C#', N'Cao cấp', N'Đa luồng & Đồng bộ hóa', 15,
 N'Cơ chế nào giúp ngăn ngừa deadlock cổ điển khi nhiều luồng cần chiếm giữ đồng thời hai tài nguyên khóa `lockA` và `lockB`?',
 N'Dùng `Thread.Sleep(10)` trước mỗi lệnh `lock`',
 N'Chuyển toàn bộ biến chia sẻ sang từ khóa `volatile`',
 N'Luôn khóa các tài nguyên theo một thứ tự cố định thống nhất ở mọi luồng (lock ordering)',
 N'Gọi `GC.Collect()` ngay trước khi vào khối `lock`', 'C',
 N'Deadlock do chờ vòng (circular wait) xảy ra khi luồng 1 giữ A đợi B và luồng 2 giữ B đợi A; thống nhất thứ tự khóa (luôn khóa A trước B) phá vỡ điều kiện chờ vòng.'),

(22, N'C#', N'Cao cấp', N'Record & Immutability', NULL,
 N'Điểm khác biệt mặc định khi so sánh hai thực thể `record class` bằng toán tử `==` so với hai `class` thông thường trong C# là gì?',
 N'`record class` so sánh theo từng giá trị thuộc tính (value-based equality), còn `class` mặc định so sánh địa chỉ tham chiếu',
 N'`record class` không thể có phương thức hay kế thừa lẫn nhau',
 N'`record class` luôn được cấp phát trên stack giống `struct`',
 N'Toán tử `==` trên `record class` chỉ so sánh thuộc tính đầu tiên', 'A',
 N'`record class` tự sinh `Equals`, `GetHashCode` và toán tử `==`/`!=` dựa trên giá trị của toàn bộ các thuộc tính, trong khi `class` mặc định so sánh reference equality.'),

(23, N'C#', N'Cao cấp', N'Yield Return & Deferred Execution', NULL,
 N'Khi một phương thức trả về `IEnumerable<int>` sử dụng từ khóa `yield return`, điều gì xảy ra ngay tại thời điểm gọi phương thức đó (chưa lặp `foreach` hay `.ToList()`)?',
 N'Toàn bộ phần tử được tính toán ngay và lưu trong một `List<int>` ẩn',
 N'Trình biên dịch chỉ khởi tạo state machine iterator và chưa thực thi thân hàm cho đến khi bắt đầu duyệt phần tử',
 N'Phương thức chạy song song trên một luồng nền tách biệt',
 N'Các phần tử được sắp xếp tăng dần tự động trước khi trả về', 'B',
 N'`yield return` tạo ra một iterator state machine thực thi trễ (deferred execution): code trong thân hàm chỉ chạy từng bước mỗi khi `MoveNext()` được gọi.'),

(24, N'C#', N'Cao cấp', N'CancellationToken', NULL,
 N'Cách đúng chuẩn để hủy một tác vụ bất đồng bộ dài hạn khi người dùng hủy request HTTP hoặc hết thời gian chờ là gì?',
 N'Gọi `Thread.Abort()` lên luồng đang chạy',
 N'Bọc lệnh `await` trong vòng lặp `while(true)`',
 N'Đặt biến `Task` bằng `null` và chờ Garbage Collector thu hồi',
 N'Truyền `CancellationToken` xuyên suốt các lời gọi async và kiểm tra/truyền tiếp để dừng tác vụ hợp tác (cooperative cancellation)', 'D',
 N'.NET sử dụng cơ chế hủy hợp tác qua `CancellationToken` (và `OperationCanceledException`) để giải phóng tài nguyên sạch sẽ; `Thread.Abort()` không được hỗ trợ trên .NET Core/.NET 5+.'),

-- ------------------------- ASP.NET Core (21 cau: 7 So cap, 7 Trung cap, 7 Cao cap) -------------------------
(25, N'ASP.NET Core', N'Sơ cấp', N'Cấu hình & DI Khởi tạo', 1,
 N'Trong mô hình Minimal Hosting (`Program.cs`) của ASP.NET Core hiện đại, đối tượng nào dùng để đăng ký các dịch vụ vào Dependency Injection container trước khi gọi `Build()`?',
 N'app.Services', N'builder.Services', N'builder.Configuration', N'app.Environment', 'B',
 N'`WebApplication.CreateBuilder(args)` tạo `builder`, trong đó `builder.Services` (`IServiceCollection`) dùng để đăng ký dịch vụ trước khi gọi `builder.Build()`.'),

(26, N'ASP.NET Core', N'Sơ cấp', N'Web Server (Kestrel)', 2,
 N'Vai trò mặc định của Kestrel trong một ứng dụng ASP.NET Core là gì?',
 N'Thư viện ORM ánh xạ bảng SQL Server sang lớp C#',
 N'Công cụ quản lý gói NuGet nội bộ',
 N'Web server đa nền tảng (cross-platform) chịu trách nhiệm lắng nghe và xử lý kết nối HTTP cho ASP.NET Core',
 N'Bộ biên dịch Razor View sang JavaScript phía trình duyệt', 'C',
 N'Kestrel là web server mặc định đi kèm ASP.NET Core, chạy được trên Windows, Linux và macOS (có thể đứng độc lập hoặc sau reverse proxy như Nginx/IIS).'),

(27, N'ASP.NET Core', N'Sơ cấp', N'File cấu hình', 3,
 N'Tập tin JSON mặc định trong ASP.NET Core thường dùng để lưu cấu hình ứng dụng và chuỗi kết nối (`ConnectionStrings`) là tập tin nào?',
 N'appsettings.json', N'web.config', N'package.json', N'launch.json', 'A',
 N'ASP.NET Core nạp mặc định `appsettings.json` và `appsettings.{Environment}.json` thông qua `IConfiguration`, thay thế cho `web.config` của ASP.NET cũ.'),

(28, N'ASP.NET Core', N'Sơ cấp', N'Routing & Attribute', 4,
 N'Trong một Web API Controller kế thừa `ControllerBase`, attribute `[HttpGet("{id}")]` khai báo điều gì?',
 N'Endpoint chỉ nhận yêu cầu HTTP POST với `id` nằm trong JSON body',
 N'Endpoint trả về file HTML tĩnh có tên `id`',
 N'Endpoint tự động yêu cầu quyền Admin trước khi chạy',
 N'Endpoint nhận yêu cầu HTTP GET và ánh xạ tham số tuyến đường `id` từ URL', 'D',
 N'`[HttpGet("{id}")]` ánh xạ HTTP GET cùng route parameter `{id}` trong URL vào tham số tương ứng của action method.'),

(29, N'ASP.NET Core', N'Sơ cấp', N'Model Binding', 5,
 N'Khi viết một action API nhận dữ liệu JSON phức tạp từ thân yêu cầu POST, attribute nào chỉ định rõ tham số được đọc từ HTTP request body?',
 N'[FromQuery]', N'[FromRoute]', N'[FromHeader]', N'[FromBody]', 'D',
 N'`[FromBody]` đọc và deserialize dữ liệu từ HTTP request body (thường là JSON), trong khi `[FromQuery]` và `[FromRoute]` lấy từ query string và URL path.'),

(30, N'ASP.NET Core', N'Sơ cấp', N'Status Code Helper', NULL,
 N'Trong một action của `ControllerBase`, phương thức trả về nào sinh ra mã trạng thái HTTP `404 Not Found`?',
 N'BadRequest()', N'Unauthorized()', N'NotFound()', N'NoContent()', 'C',
 N'`NotFound()` trả về `NotFoundResult` / `NotFoundObjectResult` với status 404; `BadRequest()` là 400, `Unauthorized()` là 401 và `NoContent()` là 204.'),

(31, N'ASP.NET Core', N'Sơ cấp', N'API Controller Convention', NULL,
 N'Attribute `[ApiController]` gắn trên class Controller trong ASP.NET Core tự động kích hoạt hành vi tiện ích nào sau đây?',
 N'Tự động kiểm tra `ModelState.IsValid` và trả về HTTP 400 khi dữ liệu đầu vào không hợp lệ',
 N'Tự động tạo bảng trong SQL Server theo tên Controller',
 N'Tự động mã hóa toàn bộ response bằng AES-256',
 N'Bỏ qua toàn bộ kiểm tra xác thực `[Authorize]`', 'A',
 N'`[ApiController]` bật kiểm tra validation tự động (trả về 400 Bad Request khi `ModelState` lỗi), yêu cầu attribute routing và suy luận nguồn binding mặc định.'),

(32, N'ASP.NET Core', N'Trung cấp', N'Dependency Injection Lifetimes', 6,
 N'Trong Dependency Injection của ASP.NET Core, vòng đời (lifetime) nào tạo ra đúng một instance dùng chung cho mỗi HTTP request nhưng khác nhau giữa các request riêng biệt?',
 N'Transient', N'Static', N'Singleton', N'Scoped', 'D',
 N'`Scoped` tạo một instance cho mỗi scope/HTTP request (phù hợp với `DbContext`); `Transient` tạo mới mỗi lần inject còn `Singleton` dùng chung suốt vòng đời ứng dụng.'),

(33, N'ASP.NET Core', N'Trung cấp', N'Middleware Pipeline', 7,
 N'Khi đăng ký `app.UseAuthentication()` và `app.UseAuthorization()` trong middleware pipeline của `Program.cs`, thứ tự đúng là gì và vì sao?',
 N'`UseAuthorization()` trước `UseAuthentication()` để lọc quyền sớm hơn',
 N'Thứ tự không ảnh hưởng vì cả hai chạy song song',
 N'`UseAuthentication()` phải đứng trước `UseAuthorization()` để `HttpContext.User` được giải mã trước khi kiểm tra quyền',
 N'Chỉ cần gọi `UseAuthorization()`, ASP.NET Core tự động gọi `UseAuthentication()`', 'C',
 N'Middleware chạy tuần tự theo thứ tự đăng ký: `UseAuthentication()` xác thực danh tính và gán `HttpContext.User`, sau đó `UseAuthorization()` mới kiểm tra vai trò/policy trên danh tính đó.'),

(34, N'ASP.NET Core', N'Trung cấp', N'Entity Framework Core', 8,
 N'Khi truy vấn dữ liệu chỉ để đọc (read-only) trong EF Core API, thêm `.AsNoTracking()` mang lại lợi ích gì?',
 N'Cho phép EF Core tự động `SaveChanges()` mà không cần gọi `Update()`',
 N'Không đưa các entity vào `ChangeTracker`, giúp giảm bộ nhớ tiêu thụ và tăng tốc độ truy vấn',
 N'Tự động tạo index mới trên SQL Server cho các cột được `SELECT`',
 N'Bỏ qua toàn bộ khóa ngoại khi thực hiện `Include()`', 'B',
 N'`.AsNoTracking()` tắt theo dõi thay đổi của `DbContext` đối với kết quả trả về, rất phù hợp cho các endpoint GET chỉ đọc vì giảm chi phí cấp phát và snapshot.'),

(35, N'ASP.NET Core', N'Trung cấp', N'Xác thực & Phân quyền', 9,
 N'Nếu một Controller gắn `[Authorize(Roles = "Admin")]` ở mức class nhưng có một action đăng nhập công khai bên trong cần ai cũng gọi được, ta gắn attribute nào lên action đó?',
 N'[AllowAnonymous]', N'[IgnoreAntiforgeryToken]', N'[DisableCors]', N'[NonAction]', 'A',
 N'`[AllowAnonymous]` bỏ qua yêu cầu xác thực/phân quyền của `[Authorize]` cho riêng endpoint đó (thường dùng cho `/login` hoặc `/register`).'),

(36, N'ASP.NET Core', N'Trung cấp', N'Bảo mật CORS', 10,
 N'Lỗi CORS (Cross-Origin Resource Sharing) xảy ra ở đâu và vai trò của `app.UseCors(...)` trong ASP.NET Core là gì?',
 N'Xảy ra ở SQL Server khi hai database kết nối nhau; `UseCors` mở cổng TCP 1433',
 N'Xảy ra khi file JSON vượt quá 1MB; `UseCors` nén response bằng Gzip',
 N'Xảy ra khi mật khẩu người dùng chưa băm BCrypt; `UseCors` tự động mã hóa mật khẩu',
 N'Trình duyệt chặn request từ origin khác nếu server không trả header cho phép; `UseCors` bổ sung các HTTP header `Access-Control-*` hợp lệ', 'D',
 N'CORS là cơ chế bảo mật của trình duyệt; middleware `UseCors` trên ASP.NET Core trả về các header cho phép các origin/method/header hợp lệ được trình duyệt chấp nhận.'),

(37, N'ASP.NET Core', N'Trung cấp', N'JWT Bearer', NULL,
 N'Trong xác thực JWT Bearer với ASP.NET Core, phần dữ liệu nào của JWT token chứa thông tin định danh người dùng (như `UserId`, `Role`) mà server đọc vào `User.Claims`?',
 N'Header', N'Payload (Claims)', N'Signature', N'Authorization Scheme', 'B',
 N'Một JWT gồm 3 phần `Header.Payload.Signature`: Payload chứa các claims định danh, còn Signature dùng khóa bí mật/khóa công khai để kiểm chứng payload không bị sửa đổi.'),

(38, N'ASP.NET Core', N'Trung cấp', N'Middleware Ngắn Mạch', NULL,
 N'Sự khác biệt giữa `app.Use(...)` và `app.Run(...)` khi tự viết inline middleware trong ASP.NET Core là gì?',
 N'`app.Use` có thể gọi `await next()` để chuyển tiếp sang middleware kế tiếp, còn `app.Run` là terminal middleware kết thúc pipeline',
 N'`app.Run` chạy trước khi ứng dụng khởi động, còn `app.Use` chỉ chạy khi tắt server',
 N'`app.Use` chỉ dùng cho GET, còn `app.Run` chỉ dùng cho POST',
 N'Không có sự khác biệt nào về hành vi', 'A',
 N'`app.Use` nhận `(context, next)` nên có thể xử lý trước/sau và chuyển tiếp chuỗi middleware; `app.Run` không nhận `next` nên luôn ngắn mạch pipeline tại điểm đó.'),

(39, N'ASP.NET Core', N'Cao cấp', N'DI Captive Dependency', 11,
 N'Điều gì xảy ra nếu bạn inject trực tiếp một dịch vụ `Scoped` (như `QuizDbContext`) vào constructor của một dịch vụ đăng ký `Singleton`?',
 N'ASP.NET Core tự động chuyển dịch vụ `Singleton` thành `Scoped`',
 N'Xảy ra lỗi thiết kế Captive Dependency: `DbContext` bị giữ sống suốt vòng đời app, gây lỗi đa luồng/stale data và thường bị Scope Validation chặn lúc khởi động',
 N'`DbContext` tự tạo một bản sao mới sau mỗi câu lệnh SQL',
 N'Hệ thống chạy bình thường và nhanh hơn do giảm số lần tạo `DbContext`', 'B',
 N'Service sống lâu hơn (`Singleton`) giữ chặt service ngắn hơn (`Scoped`), khiến `DbContext` không bao giờ được dispose theo request. Trong môi trường Development, DI validation sẽ ném `InvalidOperationException`.'),

(40, N'ASP.NET Core', N'Cao cấp', N'Filter Pipeline', 12,
 N'Trong ASP.NET Core MVC/API Filter Pipeline, nhóm filter nào chạy sớm nhất (ngay sau routing, trước Model Binding và Action Filter)?',
 N'Result Filter', N'Action Filter', N'Authorization Filter', N'Exception Filter', 'C',
 N'Thứ tự thực thi trong Filter Pipeline là: Authorization Filter -> Resource Filter -> Model Binding -> Action Filter -> Action Execution -> Exception Filter -> Result Filter.'),

(41, N'ASP.NET Core', N'Cao cấp', N'EF Core Concurrency & Lock', 13,
 N'Khi sử dụng EF Core với SQL Server để tránh race condition đọc-rồi-ghi (read-modify-write) trên một bản ghi, cơ chế nào xử lý an toàn trực tiếp ở tầng dữ liệu?',
 N'Chỉ đặt `try-catch` quanh `ToListAsync()`',
 N'Dùng Optimistic Concurrency (`[Timestamp]` / `rowversion` + bắt `DbUpdateConcurrencyException`) hoặc khóa hàng bi quan trong transaction (như `UPDLOCK, HOLDLOCK`)',
 N'Dùng `.AsNoTracking()` trước khi gọi `SaveChangesAsync()`',
 N'Tăng `CommandTimeout` lên 300 giây', 'B',
 N'`rowversion` (concurrency token) phát hiện xung đột ghi đồng thời qua `DbUpdateConcurrencyException`, còn `WITH (UPDLOCK, HOLDLOCK)` trong transaction khóa hàng ngay từ bước đọc để tránh mất cập nhật.'),

(42, N'ASP.NET Core', N'Cao cấp', N'SignalR Real-time', 14,
 N'Trong ASP.NET Core SignalR, giao thức vận chuyển ưu tiên hàng đầu được dùng khi cả trình duyệt và server đều hỗ trợ để giao tiếp hai chiều độ trễ thấp là gì?',
 N'Long Polling', N'SMTP', N'FTP', N'WebSockets', 'D',
 N'SignalR tự động thương lượng transport theo thứ tự ưu tiên: `WebSockets` trước, sau đó mới fallback xuống `Server-Sent Events` rồi `Long Polling` nếu môi trường không hỗ trợ.'),

(43, N'ASP.NET Core', N'Cao cấp', N'Rate Limiting & Chống quá tải', 15,
 N'Khi dùng middleware Rate Limiting tích hợp sẵn từ .NET 7+ (`AddRateLimiter` / `UseRateLimiter`), việc đặt `UseRateLimiter()` ở vị trí nào cho phép giới hạn theo `User` đã xác thực hoặc theo từng Endpoint?',
 N'Trước `UseRouting()`',
 N'Sau `UseRouting()` và `UseAuthentication()` (nếu partition theo User), trước `MapControllers()`',
 N'Sau `app.Run()`',
 N'Bên trong `DbContext.OnModelCreating()`', 'B',
 N'Đặt `UseRateLimiter()` sau `UseRouting()` (và sau `UseAuthentication()` nếu cần đọc `HttpContext.User`) giúp middleware đọc được endpoint metadata `[EnableRateLimiting]` và định danh user.'),

(44, N'ASP.NET Core', N'Cao cấp', N'Global Exception Handling', NULL,
 N'Từ .NET 8+, interface chuẩn nào được ASP.NET Core cung cấp để xử lý ngoại lệ tập trung qua `UseExceptionHandler()` thay cho việc viết `try-catch` lặp lại ở mọi Controller?',
 N'IExceptionHandler', N'IHostedService', N'IActionConstraint', N'IModelBinder', 'A',
 N'Triển khai `IExceptionHandler` (`TryHandleAsync`) và đăng ký bằng `AddExceptionHandler<T>()` kết hợp `app.UseExceptionHandler()` là mẫu chuẩn hiện đại để trả về `ProblemDetails` nhất quán.'),

(45, N'ASP.NET Core', N'Cao cấp', N'Options Pattern', NULL,
 N'Trong Options Pattern của ASP.NET Core, sự khác biệt giữa `IOptions<T>` và `IOptionsSnapshot<T>` là gì?',
 N'Cả hai đều là `Transient` và hành xử giống hệt nhau',
 N'`IOptionsSnapshot<T>` chỉ đọc được biến môi trường, không đọc `appsettings.json`',
 N'`IOptions<T>` đọc một lần ở dạng Singleton, còn `IOptionsSnapshot<T>` là Scoped nên cập nhật lại giá trị mới khi file cấu hình thay đổi cho các request mới',
 N'`IOptions<T>` không thể bind vào class C# có nested property', 'C',
 N'`IOptions<T>` là Singleton giữ cấu hình suốt vòng đời app; `IOptionsSnapshot<T>` là Scoped tự tính lại giá trị theo mỗi request khi cấu hình reload (còn `IOptionsMonitor<T>` dùng cho Singleton có `OnChange`).'),

-- ------------------------- SQL (21 cau: 7 So cap, 7 Trung cap, 7 Cao cap) -------------------------
(46, N'SQL', N'Sơ cấp', N'Chèn dữ liệu (INSERT)', 1,
 N'Câu lệnh SQL chuẩn nào dùng để thêm một hoặc nhiều bản ghi mới vào bảng?',
 N'ADD INTO', N'INSERT INTO', N'APPEND TO', N'CREATE ROW', 'B',
 N'`INSERT INTO TenBang (Cot1, Cot2) VALUES (...)` là cú pháp DML chuẩn để thêm dòng mới vào bảng.'),

(47, N'SQL', N'Sơ cấp', N'Lọc dữ liệu (WHERE)', 2,
 N'Trong câu lệnh `SELECT`, mệnh đề nào dùng để lọc các dòng thỏa mãn điều kiện trước khi sắp xếp hoặc gom nhóm?',
 N'ORDER BY', N'GROUP BY', N'WHERE', N'DISTINCT', 'C',
 N'`WHERE` lọc từng dòng dữ liệu nguồn trước khi thực hiện gom nhóm (`GROUP BY`) hay sắp xếp (`ORDER BY`).'),

(48, N'SQL', N'Sơ cấp', N'Hàm tổng hợp (COUNT)', 3,
 N'Sự khác nhau giữa `COUNT(*)` và `COUNT(TenCot)` trong SQL là gì?',
 N'`COUNT(*)` đếm tất cả các dòng kể cả dòng có giá trị `NULL`, còn `COUNT(TenCot)` bỏ qua các dòng mà `TenCot` là `NULL`',
 N'`COUNT(TenCot)` đếm cả giá trị `NULL`, còn `COUNT(*)` bỏ qua `NULL`',
 N'`COUNT(*)` chỉ đếm các giá trị không trùng lặp',
 N'Hai biểu thức luôn luôn trả về cùng một con số trong mọi trường hợp', 'A',
 N'`COUNT(*)` đếm số lượng bản ghi trong tập kết quả (bao gồm dòng chứa `NULL`), trong khi `COUNT(TenCot)` chỉ đếm các dòng có `TenCot IS NOT NULL`.'),

(49, N'SQL', N'Sơ cấp', N'Loại bỏ trùng lặp', 4,
 N'Từ khóa nào đặt ngay sau `SELECT` để kết quả truy vấn chỉ giữ lại các giá trị/bộ giá trị duy nhất không trùng lặp?',
 N'UNIQUE', N'ONLY', N'SINGLE', N'DISTINCT', 'D',
 N'`SELECT DISTINCT ...` loại bỏ các dòng trùng lặp hoàn toàn khỏi tập kết quả trả về.'),

(50, N'SQL', N'Sơ cấp', N'Kiểm tra giá trị NULL', 5,
 N'Biểu thức điều kiện nào trong SQL dùng đúng chuẩn để tìm các bản ghi có cột `Explanation` chưa có giá trị (`NULL`)?',
 N'Explanation = NULL', N'Explanation IN (NULL)', N'Explanation == NULL', N'Explanation IS NULL', 'D',
 N'Trong SQL logic 3 giá trị, `NULL = NULL` cho kết quả `UNKNOWN` (không phải `TRUE`); phải dùng toán tử `IS NULL` hoặc `IS NOT NULL`.'),

(51, N'SQL', N'Sơ cấp', N'Sắp xếp kết quả', NULL,
 N'Khi dùng `ORDER BY Score DESC, CreatedAt ASC`, dữ liệu được sắp xếp theo thứ tự nào?',
 N'Tăng dần theo `Score`, nếu trùng `Score` thì giảm dần theo `CreatedAt`',
 N'Giảm dần theo `Score`, nếu trùng `Score` thì tăng dần theo `CreatedAt`',
 N'Chỉ sắp xếp theo `CreatedAt`, bỏ qua `Score`',
 N'Sắp xếp ngẫu nhiên các dòng có cùng `Score`', 'B',
 N'`DESC` sắp xếp giảm dần còn `ASC` sắp xếp tăng dần; cột đứng trước (`Score`) là tiêu chí ưu tiên chính, cột sau (`CreatedAt`) phân định khi bằng nhau.'),

(52, N'SQL', N'Sơ cấp', N'Tìm kiếm mẫu (LIKE)', NULL,
 N'Trong mệnh đề `WHERE Content LIKE N''%SQL%''`, ký tự đại diện `%` có ý nghĩa gì?',
 N'Đại diện cho đúng một ký tự bất kỳ',
 N'Đại diện cho một chữ số từ 0 đến 9',
 N'Đại diện cho chuỗi có từ 0 ký tự trở lên bất kỳ',
 N'Ký hiệu kết thúc mẫu tìm kiếm chính xác', 'C',
 N'Trong SQL `LIKE`, `%` khớp chuỗi có độ dài bất kỳ (kể cả 0 ký tự), còn dấu gạch dưới `_` đại diện cho đúng 1 ký tự.'),

(53, N'SQL', N'Trung cấp', N'JOIN bảng', 6,
 N'Sự khác biệt cốt lõi giữa `INNER JOIN` và `LEFT JOIN` giữa bảng `Exams` (trái) và `ExamResults` (phải) là gì?',
 N'`INNER JOIN` chỉ giữ các cặp khớp ở cả hai bảng; `LEFT JOIN` giữ toàn bộ dòng của `Exams` và điền `NULL` cho cột của `ExamResults` nếu chưa có lượt thi',
 N'`LEFT JOIN` chỉ trả về các đề thi chưa có lượt thi nào',
 N'`INNER JOIN` giữ mọi dòng của bảng bên phải dù không khớp',
 N'Cả hai trả về kết quả giống nhau nếu hai bảng có khóa ngoại', 'A',
 N'`INNER JOIN` loại bỏ các đề thi chưa từng có `ExamResults`; `LEFT JOIN` bảo toàn toàn bộ bảng bên trái (`Exams`) với các cột bên phải là `NULL` khi không khớp.'),

(54, N'SQL', N'Trung cấp', N'GROUP BY & HAVING', 7,
 N'Vì sao điều kiện lọc trên hàm tổng hợp như `COUNT(*) >= 10` phải đặt ở `HAVING` thay vì `WHERE`?',
 N'Vì `WHERE` không hỗ trợ toán tử `>=`',
 N'Vì `WHERE` chỉ lọc được các cột kiểu chuỗi `NVARCHAR`',
 N'Vì `HAVING` chạy nhanh hơn `WHERE` trên mọi bảng không có index',
 N'Vì `WHERE` thực thi trước khi gom nhóm (`GROUP BY`), nên chưa có kết quả của `COUNT(*)`; `HAVING` chạy sau `GROUP BY` để lọc theo từng nhóm', 'D',
 N'Thứ tự logic của SQL là `FROM -> WHERE -> GROUP BY -> HAVING -> SELECT -> ORDER BY`, nên `WHERE` lọc dòng thô trước khi gom nhóm còn `HAVING` lọc trên kết quả nhóm.'),

(55, N'SQL', N'Trung cấp', N'DELETE vs TRUNCATE', 8,
 N'Khác biệt cơ bản giữa `TRUNCATE TABLE` và `DELETE FROM` (không có `WHERE`) trong SQL Server là gì?',
 N'`TRUNCATE` có thể dùng kèm `WHERE`, còn `DELETE` thì không',
 N'`TRUNCATE` là lệnh DDL giải phóng cả trang dữ liệu, reset giá trị `IDENTITY` về seed ban đầu và không bị chặn bởi `WHERE`, còn `DELETE` xóa từng dòng và giữ nguyên counter `IDENTITY`',
 N'`DELETE` tự động xóa luôn định nghĩa cấu trúc bảng khỏi database',
 N'`TRUNCATE` không cần quyền sửa bảng và bỏ qua kiểm tra khóa ngoại ngay cả khi có dữ liệu tham chiếu', 'B',
 N'`TRUNCATE TABLE` deallocate các data page (ít ghi log hơn), reset `IDENTITY` về seed, không dùng được `WHERE` và bị SQL Server từ chối nếu bảng đang là đích của FK (kể cả khi bảng con rỗng).'),

(56, N'SQL', N'Trung cấp', N'Khóa ngoại (Foreign Key)', 9,
 N'Tác dụng chính của ràng buộc khóa ngoại (Foreign Key) giữa `ExamQuestions(QuestionId)` và `QuestionBank(QuestionId)` là gì?',
 N'Tự động tạo Clustered Index cho cột `QuestionId` ở bảng con',
 N'Đảm bảo tính toàn vẹn tham chiếu (referential integrity): không thể gắn một `QuestionId` không tồn tại trong `QuestionBank` vào đề thi',
 N'Mã hóa giá trị `QuestionId` khi lưu xuống ổ đĩa',
 N'Tự động sao chép nội dung câu hỏi sang bảng con', 'B',
 N'Foreign Key ép giá trị cột tham chiếu ở bảng con phải tồn tại ở khóa chính/khóa duy nhất bảng cha (hoặc `NULL` nếu cho phép), bảo vệ toàn vẹn dữ liệu quan hệ.'),

(57, N'SQL', N'Trung cấp', N'UNION vs UNION ALL', 10,
 N'Khi gộp kết quả của hai truy vấn có cùng cấu trúc cột, điểm khác biệt giữa `UNION` và `UNION ALL` là gì?',
 N'`UNION` giữ lại cả các dòng trùng nhau, còn `UNION ALL` tự động loại bỏ dòng trùng',
 N'`UNION` sắp xếp ngược thứ tự các cột kết quả',
 N'`UNION ALL` chỉ hoạt động khi hai truy vấn đọc từ cùng một bảng',
 N'`UNION` tự động loại bỏ các dòng trùng lặp (tốn thêm bước sort/hash), còn `UNION ALL` giữ nguyên toàn bộ dòng từ cả hai truy vấn', 'D',
 N'`UNION ALL` nối thẳng hai tập kết quả nên nhanh hơn khi bạn biết chắc không trùng hoặc cần giữ đủ số dòng; `UNION` thực hiện distinct để khử trùng lặp.'),

(58, N'SQL', N'Trung cấp', N'CTE (Common Table Expression)', NULL,
 N'Biểu thức bảng chung CTE (`WITH TenCTE AS (...)`) khác với bảng tạm `#TempTable` ở điểm cơ bản nào trong SQL Server?',
 N'CTE chỉ tồn tại trong phạm vi đúng một câu lệnh SQL ngay sau nó, còn `#TempTable` tồn tại suốt phiên kết nối (hoặc đến khi `DROP`) và có thể đánh index riêng',
 N'CTE lưu dữ liệu cố định xuống ổ đĩa ngay cả khi tắt server',
 N'`#TempTable` không thể dùng trong câu lệnh `JOIN`',
 N'CTE bắt buộc phải tạo bằng quyền `sysadmin`', 'A',
 N'CTE là biểu thức truy vấn có tên chỉ sống trong đúng một statement tiếp theo (`SELECT`/`INSERT`/`UPDATE`/`DELETE`), không tự materialize thành bảng vật lý như `#TempTable`.'),

(59, N'SQL', N'Trung cấp', N'Ràng buộc CHECK & UNIQUE', NULL,
 N'Trong SQL Server, nếu một cột `Email NVARCHAR(150) NULL` được gắn ràng buộc `UNIQUE` chuẩn (không có filter `WHERE Email IS NOT NULL`), điều gì xảy ra khi có 2 người dùng đều để `Email = NULL`?',
 N'Cả hai dòng đều được lưu hợp lệ vì `NULL` không bằng `NULL`',
 N'SQL Server tự động đổi `NULL` thứ hai thành chuỗi rỗng `""`',
 N'SQL Server báo lỗi vi phạm ràng buộc `UNIQUE` ở dòng thứ hai vì trong index `UNIQUE` chuẩn của SQL Server, `NULL` được coi là trùng nhau',
 N'Ràng buộc `UNIQUE` tự động bị vô hiệu hóa với cột cho phép `NULL`', 'C',
 N'Trong SQL Server, một `UNIQUE` constraint/index chuẩn chỉ cho phép tối đa một giá trị `NULL`; muốn cho phép nhiều `NULL` nhưng duy nhất các giá trị khác `NULL`, phải dùng filtered unique index `WHERE Email IS NOT NULL`.'),

(60, N'SQL', N'Cao cấp', N'ACID trong Giao dịch', 11,
 N'Trong bốn thuộc tính ACID của giao dịch cơ sở dữ liệu, thuộc tính **Atomicity** (Tính nguyên tử) đảm bảo điều gì?',
 N'Các giao dịch chạy đồng thời không nhìn thấy dữ liệu rác chưa commit của nhau',
 N'Toàn bộ các thao tác trong giao dịch phải thành công trọn vẹn hoặc hủy bỏ (rollback) hoàn toàn, không tồn tại trạng thái thành công nửa vời',
 N'Dữ liệu sau khi commit sẽ không bị mất ngay cả khi máy chủ mất điện',
 N'Mọi cột số nguyên phải lớn hơn 0', 'B',
 N'Atomicity ("all or nothing") đảm bảo nếu một bước trong transaction lỗi thì toàn bộ thay đổi trước đó của transaction được rollback sạch.'),

(61, N'SQL', N'Cao cấp', N'Window Functions', 12,
 N'Khi hai dòng có giá trị sắp xếp bằng nhau trong mệnh đề `ORDER BY` của Window Function, sự khác biệt giữa `RANK()` và `DENSE_RANK()` là gì?',
 N'`RANK()` nhảy cóc (bỏ qua) thứ hạng tiếp theo sau nhóm đồng hạng (ví dụ 1, 1, 3), còn `DENSE_RANK()` đánh số liên tiếp không nhảy cóc (1, 1, 2)',
 N'`DENSE_RANK()` nhảy cóc thứ hạng, còn `RANK()` luôn đánh số liên tiếp 1, 2, 3 không phân biệt đồng hạng',
 N'Cả hai trả về giá trị giống hệt `ROW_NUMBER()`',
 N'`DENSE_RANK()` chỉ chạy được khi có `GROUP BY` ở ngoài', 'A',
 N'`ROW_NUMBER()` luôn gán số duy nhất (1, 2, 3); `RANK()` gán cùng hạng và bỏ trống khoảng hạng bị trùng (1, 1, 3); `DENSE_RANK()` gán cùng hạng nhưng giữ liền mạch thứ hạng (1, 1, 2).'),

(62, N'SQL', N'Cao cấp', N'Clustered vs Non-Clustered Index', 13,
 N'Theo cấu trúc lưu trữ trong SQL Server, một bảng thông thường có thể có tối đa bao nhiêu Clustered Index và vì sao?',
 N'Không giới hạn số lượng Clustered Index trên một bảng',
 N'Tối đa 1 Non-Clustered Index và không giới hạn Clustered Index',
 N'Tối đa 2 Clustered Index (một tăng dần, một giảm dần)',
 N'Tối đa 1 Clustered Index, vì Clustered Index quy định trực tiếp thứ tự sắp xếp vật lý của chính các trang dữ liệu bảng đó', 'D',
 N'Dữ liệu của một bảng chỉ có thể được sắp xếp vật lý theo một trật tự duy nhất, do đó mỗi bảng chỉ có tối đa 1 Clustered Index nhưng có thể có nhiều Non-Clustered Index trỏ về nó.'),

(63, N'SQL', N'Cao cấp', N'Tối ưu truy vấn (SARGable)', 14,
 N'Vì sao điều kiện `WHERE YEAR(CreatedAt) = 2026` thường làm SQL Server không tận dụng được Index Seek trên cột `CreatedAt`, và cách viết lại chuẩn là gì?',
 N'Vì hàm `YEAR()` bọc quanh cột khiến biểu thức mất tính SARGable (phải quét cả bảng/index); nên viết lại thành `CreatedAt >= ''2026-01-01'' AND CreatedAt < ''2027-01-01''`',
 N'Vì kiểu `DATETIME` không thể đánh index trong SQL Server; phải đổi sang `VARCHAR`',
 N'Vì toán tử `=` chậm hơn `LIKE` khi so sánh năm',
 N'Vì `YEAR()` luôn trả về kiểu `FLOAT` gây lỗi tràn số', 'A',
 N'Áp dụng hàm lên cột được đánh index phá vỡ tính SARGable khiến optimizer phải thực hiện Index/Table Scan; chuyển sang khoảng so sánh trực tiếp trên cột cho phép thực hiện Index Seek.'),

(64, N'SQL', N'Cao cấp', N'Isolation Levels & RCSI', 15,
 N'Khi bật `READ_COMMITTED_SNAPSHOT ON` (RCSI) trong SQL Server, hành vi mặc định của mức cô lập `READ COMMITTED` thay đổi như thế nào?',
 N'Cho phép đọc dữ liệu chưa commit (dirty read) để tăng tốc độ',
 N'Thao tác đọc dùng row versioning trong `tempdb` để đọc bản đã commit gần nhất trước khi câu lệnh bắt đầu, không bị chặn bởi writer và không chặn writer',
 N'Khóa toàn bộ database ở chế độ `SERIALIZABLE` cho mọi câu lệnh `SELECT`',
 N'Tự động vô hiệu hóa toàn bộ Transaction Log', 'B',
 N'Với RCSI, reader không xin shared lock (S) chờ writer nhả exclusive lock (X) mà đọc snapshot đã commit từ version store, giảm hẳn deadlock giữa đọc và ghi.'),

(65, N'SQL', N'Cao cấp', N'Key Lookup & Covering Index', NULL,
 N'Trong Execution Plan của SQL Server, hiện tượng Key Lookup xảy ra khi nào và cách tối ưu phổ biến nhất bằng index là gì?',
 N'Xảy ra khi câu lệnh dùng `ORDER BY`; tối ưu bằng `SELECT *`',
 N'Xảy ra khi bảng có quá nhiều khóa ngoại; tối ưu bằng cách xóa hết khóa chính',
 N'Xảy ra khi Non-Clustered Index tìm được khóa dòng nhưng thiếu vài cột ở mệnh đề `SELECT`, buộc SQL Server phải nhảy về Clustered Index để lấy thêm; tối ưu bằng mệnh đề `INCLUDE (...)` trên Non-Clustered Index',
 N'Xảy ra khi bảng không có dòng dữ liệu nào', 'C',
 N'Thêm các cột cần lấy vào danh sách `INCLUDE (...)` tạo thành Covering Index, giúp Non-Clustered Index phục vụ trọn vẹn truy vấn mà không cần Key Lookup về bảng gốc.'),

(66, N'SQL', N'Cao cấp', N'Deadlock & Hint khóa', NULL,
 N'Khi một giao dịch cần đọc một dòng để kiểm tra rồi cập nhật ngay dòng đó trong cùng transaction (read-then-write), vì sao dùng `WITH (UPDLOCK, HOLDLOCK)` an toàn hơn `READ COMMITTED` thông thường?',
 N'Vì `UPDLOCK` chuyển đổi thẳng sang khóa đọc không chặn nhau giữa nhiều writer',
 N'Vì `HOLDLOCK` bỏ qua hoàn toàn mọi ràng buộc khóa chính và khóa ngoại',
 N'Vì `UPDLOCK` giữ khóa cập nhật ngay lúc đọc, ngăn giao dịch thứ hai cùng đọc rồi cùng chờ nâng cấp từ Shared lock sang Exclusive lock gây deadlock chuyển đổi khóa',
 N'Vì hai hint này tự động ghi lại câu lệnh lỗi vào `tempdb`', 'C',
 N'Hai phiên cùng giữ Shared lock (S) rồi cùng xin nâng cấp lên Exclusive lock (X) là nguyên nhân kinh điển gây conversion deadlock; `UPDLOCK` chỉ cho phép 1 phiên giữ khóa cập nhật từ đầu nên tránh được vòng chờ này.'),

-- ------------------------- IT (18 cau: 6 So cap, 6 Trung cap, 6 Cao cap) -------------------------
(67, N'IT', N'Sơ cấp', N'Phần cứng & Bộ nhớ', 1,
 N'Đặc điểm chính của bộ nhớ RAM (Random Access Memory) trong máy tính là gì?',
 N'Lưu trữ dữ liệu vĩnh viễn ngay cả khi mất nguồn điện',
 N'Là bộ nhớ truy xuất nhanh dùng lưu chương trình và dữ liệu đang chạy, dữ liệu bị mất khi tắt nguồn',
 N'Là thiết bị chỉ dùng để xuất hình ảnh ra màn hình',
 N'Có dung lượng lớn hơn nhiều và tốc độ chậm hơn ổ cứng HDD', 'B',
 N'RAM là bộ nhớ khả biến (volatile) tốc độ cao giúp CPU truy cập nhanh dữ liệu đang xử lý; khi mất điện dữ liệu trong RAM sẽ bị xóa sạch.'),

(68, N'IT', N'Sơ cấp', N'Giao thức & Cổng mạng', 2,
 N'Cổng (port) mặc định của giao thức HTTP và HTTPS lần lượt là cặp số nào?',
 N'21 và 22', N'25 và 110', N'80 và 443', N'8080 và 3306', 'C',
 N'Theo chuẩn IANA, HTTP dùng cổng mặc định `80` và HTTPS (HTTP qua TLS/SSL) dùng cổng mặc định `443`.'),

(69, N'IT', N'Sơ cấp', N'Hệ điều hành & Tiến trình', 3,
 N'Sự khác biệt cơ bản giữa một chương trình (Program) và một tiến trình (Process) trong hệ điều hành là gì?',
 N'Program là tập tin thực thi tĩnh nằm trên đĩa, còn Process là một thực thể của chương trình đang được nạp vào bộ nhớ và thực thi',
 N'Process nằm cố định trên ổ cứng còn Program chỉ nằm trong CPU cache',
 N'Mỗi Program chỉ có thể tạo ra duy nhất 1 Process trong suốt vòng đời máy tính',
 N'Hai khái niệm hoàn toàn giống nhau và không có điểm khác biệt', 'A',
 N'Program là mã lệnh thụ động trên đĩa; khi hệ điều hành nạp nó vào RAM, cấp phát PID và tài nguyên để chạy thì đó là một Process.'),

(70, N'IT', N'Sơ cấp', N'Web Cơ bản (HTML/CSS/JS)', 4,
 N'Trong phát triển Web Frontend, vai trò chính của CSS (Cascading Style Sheets) là gì?',
 N'Truy vấn và lưu trữ dữ liệu trực tiếp vào SQL Server',
 N'Cấp phát địa chỉ IP động cho trình duyệt người dùng',
 N'Biên dịch mã C# thành tập tin `.exe` chạy trên Windows',
 N'Định nghĩa bố cục, màu sắc, kiểu chữ và phong cách trình bày giao diện cho các phần tử HTML', 'D',
 N'HTML tạo cấu trúc nội dung tài liệu, CSS định kiểu hiển thị/bố cục, còn JavaScript đảm nhiệm tương tác logic phía client.'),

(71, N'IT', N'Sơ cấp', N'Hệ thống tên miền (DNS)', 5,
 N'Chức năng chính của hệ thống DNS (Domain Name System) trên Internet là gì?',
 N'Mã hóa toàn bộ mật khẩu người dùng trước khi gửi qua mạng',
 N'Nén dung lượng hình ảnh trên trang web để tải nhanh hơn',
 N'Phân giải tên miền dễ đọc (như `example.com`) thành địa chỉ IP số để định tuyến mạng',
 N'Chặn tự động toàn bộ mã độc trong email đến', 'C',
 N'DNS đóng vai trò danh bạ Internet, ánh xạ tên miền thân thiện con người sang địa chỉ IPv4/IPv6 mà thiết bị mạng sử dụng để kết nối.'),

(72, N'IT', N'Sơ cấp', N'Phím tắt & Định dạng tệp', NULL,
 N'Định dạng tệp nào sau đây là chuẩn trao đổi dữ liệu dạng văn bản có cấu trúc cặp khóa-giá trị (key-value) rất phổ biến trong REST API hiện đại?',
 N'.png', N'.exe', N'.mp3', N'.json', 'D',
 N'JSON (JavaScript Object Notation) gọn nhẹ, dễ đọc với cả người và máy nên được dùng rộng rãi trong cấu hình và trao đổi dữ liệu REST API.'),

(73, N'IT', N'Trung cấp', N'Mạng máy tính (TCP vs UDP)', 6,
 N'Điểm khác biệt cốt lõi giữa giao thức TCP và UDP ở tầng Transport là gì?',
 N'TCP đảm bảo truyền tin cậy có thiết lập kết nối (3-way handshake), thứ tự và truyền lại gói mất; UDP truyền không kết nối, nhanh hơn nhưng không đảm bảo thứ tự hay mất gói',
 N'UDP chậm hơn TCP vì phải kiểm tra xác nhận ACK cho từng gói tin',
 N'TCP chỉ hoạt động trong mạng LAN nội bộ, còn UDP chỉ chạy trên Internet',
 N'UDP tự động mã hóa dữ liệu bằng chứng chỉ SSL còn TCP thì không', 'A',
 N'TCP phù hợp cho HTTP, email, truyền file cần toàn vẹn dữ liệu; UDP tối ưu độ trễ cho video streaming, game online, DNS lookup.'),

(74, N'IT', N'Trung cấp', N'Quản lý mã nguồn (Git)', 7,
 N'Trong Git, sự khác biệt chính giữa `git merge` và `git rebase` khi tích hợp thay đổi từ nhánh `main` vào nhánh tính năng là gì?',
 N'`git merge` chỉ dùng được khi làm việc ngoại tuyến không có remote',
 N'`git rebase` xóa toàn bộ commit cũ trên nhánh `main`',
 N'`git merge` giữ nguyên lịch sử rẽ nhánh bằng cách tạo một merge commit, còn `git rebase` viết lại chuỗi commit của nhánh tính năng nối tiếp lên đỉnh mới nhất của `main`',
 N'Cả hai lệnh đều tạo ra cây lịch sử Git giống hệt nhau', 'C',
 N'`git merge` bảo toàn lịch sử phân nhánh thực tế qua merge commit; `git rebase` tạo lịch sử tuyến tính sạch hơn nhưng làm thay đổi hash commit (không nên rebase nhánh đã đẩy dùng chung).'),

(75, N'IT', N'Trung cấp', N'Container & Docker', 8,
 N'Trong Docker, mối quan hệ chính xác giữa một **Docker Image** và một **Docker Container** là gì?',
 N'Container là bản thiết kế tĩnh chỉ đọc, còn Image là tiến trình đang chạy',
 N'Image là khuôn mẫu bất biến (read-only template) chứa mã và môi trường; Container là một thực thể đang chạy (hoặc đã tạo) từ Image kèm lớp ghi tạm phía trên',
 N'Mỗi Docker Image chỉ có thể chạy tối đa 1 Container tại một thời điểm',
 N'Docker Container là một máy ảo VM đầy đủ bắt buộc cài thêm hệ điều hành Windows riêng', 'B',
 N'Tương tự quan hệ Class và Object trong OOP: một Image bất biến có thể khởi chạy thành nhiều Container cô lập chia sẻ chung kernel hệ điều hành host.'),

(76, N'IT', N'Trung cấp', N'HTTP Methods & Idempotency', 9,
 N'Trong đặc tả HTTP/REST, tính chất **Idempotent** (lũy đẳng) của phương thức `PUT` và `DELETE` có nghĩa là gì?',
 N'Yêu cầu không bao giờ cần gửi kèm header xác thực',
 N'Không được phép thay đổi bất kỳ dòng nào trong cơ sở dữ liệu',
 N'Server luôn trả về dữ liệu giống nhau ở tầng trình duyệt thông qua bộ nhớ đệm `GET`',
 N'Gửi lặp lại cùng một yêu cầu hợp lệ nhiều lần liên tiếp cho ra trạng thái tài nguyên cuối cùng trên server giống như gửi một lần (trừ mã phản hồi có thể khác)', 'D',
 N'`GET`, `PUT` và `DELETE` có tính idempotent về mặt trạng thái tài nguyên, trong khi `POST` không idempotent (gửi 2 lần có thể tạo ra 2 bản ghi mới).'),

(77, N'IT', N'Trung cấp', N'Cấu trúc dữ liệu & Thuật toán', 10,
 N'Thuật toán tìm kiếm nhị phân (Binary Search) trên một mảng đã sắp xếp gồm $n$ phần tử có điều kiện tiên quyết và độ phức tạp thời gian trường hợp xấu nhất là bao nhiêu?',
 N'Mảng bất kỳ chưa cần sắp xếp; độ phức tạp $O(n)$',
 N'Mảng đã sắp xếp (và hỗ trợ truy cập ngẫu nhiên); độ phức tạp $O(\\log n)$',
 N'Mảng chỉ chứa số nguyên dương; độ phức tạp $O(n \\log n)$',
 N'Danh sách liên kết đơn; độ phức tạp $O(1)$', 'B',
 N'Binary Search chia đôi khoảng tìm kiếm sau mỗi bước so sánh trên dữ liệu đã sắp xếp có chỉ số truy cập trực tiếp $O(1)$, đạt độ phức tạp $O(\\log n)$.'),

(78, N'IT', N'Trung cấp', N'Băm mật khẩu (Password Hashing)', NULL,
 N'Vì sao khi lưu mật khẩu người dùng vào cơ sở dữ liệu phải dùng thuật toán băm chuyên dụng có muối (salt) như BCrypt/Argon2 thay vì mã hóa đối xứng AES hay MD5 không salt?',
 N'Vì BCrypt/Argon2 một chiều, có salt ngẫu nhiên chống bảng cầu vồng (rainbow table) và tốn chi phí tính toán giúp làm chậm tấn công dò mật khẩu brute-force',
 N'Vì BCrypt cho phép quản trị viên giải mã ngược lại để xem mật khẩu gốc của người dùng khi quên',
 N'Vì AES không thể mã hóa chuỗi có độ dài dưới 16 ký tự',
 N'Vì MD5 là thuật toán mã hóa hai chiều nên bị lộ khóa bí mật', 'A',
 N'Băm một chiều có salt và work factor (BCrypt/Argon2) đảm bảo hai người cùng mật khẩu vẫn có chuỗi hash khác nhau và rất khó bị bẻ khóa ngay cả khi lộ bảng `Users`.'),

(79, N'IT', N'Cao cấp', N'Bảo mật Web (SQL Injection)', 11,
 N'Biện pháp phòng chống lỗ hổng SQL Injection triệt để và chuẩn mực nhất khi thực thi câu lệnh SQL từ mã ứng dụng là gì?',
 N'Thay thế dấu nháy đơn bằng khoảng trắng trước khi nối chuỗi SQL',
 N'Sử dụng truy vấn tham số hóa (Parameterized Queries / Prepared Statements) hoặc ORM truyền tham số tách biệt hoàn toàn dữ liệu khỏi cấu trúc câu lệnh SQL',
 N'Ẩn tên bảng cơ sở dữ liệu bằng cách đặt tên viết tắt khó đoán',
 N'Chỉ kiểm tra độ dài chuỗi ở phía giao diện JavaScript', 'B',
 N'Truy vấn tham số hóa buộc bộ máy DB coi giá trị đầu vào thuần túy là dữ liệu (literal value), không bao giờ biên dịch nó thành cú pháp SQL thực thi.'),

(80, N'IT', N'Cao cấp', N'Bảo mật Web (XSS vs CSRF)', 12,
 N'Điểm khác nhau bản chất giữa hai kiểu tấn công Web là XSS (Cross-Site Scripting) và CSRF (Cross-Site Request Forgery)?',
 N'Cả hai đều được khắc phục hoàn toàn chỉ bằng cách bật HTTPS',
 N'XSS chỉ tấn công cơ sở dữ liệu SQL, còn CSRF chỉ tấn công máy chủ DNS',
 N'XSS chèn mã script độc hại chạy trong trình duyệt nạn nhân trên domain tin cậy; CSRF lợi dụng việc trình duyệt tự gửi cookie/phiên đăng nhập để kích hoạt hành động trái phép từ trang ngoài',
 N'CSRF đánh cắp mã nguồn C# trên server, còn XSS làm sập ổ cứng client', 'C',
 N'XSS khai thác sự tin tưởng của trình duyệt vào nội dung trang web (phòng bằng output encoding/CSP); CSRF khai thác sự tin tưởng của server vào cookie tự gửi từ trình duyệt (phòng bằng Anti-CSRF token/SameSite cookie hoặc Bearer token header).'),

(81, N'IT', N'Cao cấp', N'Kiến trúc Cache (Cache-Aside)', 13,
 N'Trong mô hình Cache-Aside (Lazy Loading) kết hợp Redis và Database, luồng đọc dữ liệu chuẩn khi xảy ra **Cache Miss** diễn ra như thế nào?',
 N'Trả ngay lỗi 404 về client mà không truy vấn Database',
 N'Ứng dụng đọc dữ liệu từ Database, ghi dữ liệu đó vào Cache (kèm TTL) rồi trả kết quả về cho client',
 N'Redis tự động kết nối vào Database để kéo dữ liệu không cần qua ứng dụng',
 N'Ứng dụng xóa toàn bộ dữ liệu cũ trong Database để đồng bộ với Redis', 'B',
 N'Ở mẫu Cache-Aside, ứng dụng kiểm tra Cache trước; khi miss thì đọc từ DB, nạp vào Cache với TTL phù hợp (và xóa/invalidate cache khi dữ liệu DB thay đổi).'),

(82, N'IT', N'Cao cấp', N'TLS/HTTPS Handshake', 14,
 N'Trong kết nối HTTPS (TLS), vì sao giai đoạn thiết lập kết nối dùng mã hóa bất đối xứng (asymmetric) nhưng truyền tải dữ liệu chính sau đó lại chuyển sang mã hóa đối xứng (symmetric)?',
 N'Vì mã hóa bất đối xứng chỉ dùng để trao đổi/thỏa thuận khóa phiên an toàn, còn mã hóa đối xứng nhanh hơn rất nhiều cho lượng lớn dữ liệu truyền tải',
 N'Vì mã hóa đối xứng không bảo mật nên chỉ dùng khi truyền dữ liệu nhỏ',
 N'Vì trình duyệt hiện đại không hỗ trợ giải mã đối xứng',
 N'Vì chứng chỉ SSL hết hạn sau mỗi gói tin TCP', 'A',
 N'TLS kết hợp ưu điểm cả hai: asymmetric crypto (RSA/ECDHE) giải quyết bài toán trao đổi khóa & xác thực chứng chỉ, sau đó symmetric crypto (AES-GCM/ChaCha20) mã hóa dữ liệu tốc độ cao.'),

(83, N'IT', N'Cao cấp', N'Hệ phân tán (CAP Theorem)', 15,
 N'Theo định lý CAP trong hệ thống lưu trữ phân tán, khi xảy ra phân mảnh mạng (**Partition Tolerance - P**), hệ thống buộc phải đánh đổi giữa hai yếu tố nào?',
 N'Tính nhất quán (**Consistency - C**) và tính sẵn sàng (**Availability - A**)',
 N'Dung lượng ổ cứng và băng thông RAM',
 N'Số lượng bảng SQL và số lượng người dùng',
 N'Tốc độ CPU và độ phân giải màn hình', 'A',
 N'Khi mạng bị chia cắt (P), một node hoặc từ chối trả lời để đảm bảo dữ liệu nhất quán mới nhất (CP), hoặc vẫn trả lời bằng dữ liệu có thể hơi cũ để giữ tính sẵn sàng (AP).'),

(84, N'IT', N'Cao cấp', N'Container Security & CI/CD', NULL,
 N'Nguyên tắc bảo mật "Least Privilege" (đặc quyền tối thiểu) khi đóng gói ứng dụng backend chạy trong Docker container khuyến nghị thực hành nào sau đây?',
 N'Luôn chạy tiến trình chính trong container bằng tài khoản `root` để tránh lỗi quyền',
 N'Mở toàn bộ các cổng từ 1 đến 65535 bằng lệnh `EXPOSE`',
 N'Nhúng thẳng mật khẩu Production Database và API Key vào trong biến `ENV` của Dockerfile công khai',
 N'Tạo và cấu hình `USER` không phải `root` (non-root user) trong `Dockerfile` và chỉ cấp quyền tối thiểu cần thiết cho thư mục ứng dụng', 'D',
 N'Chạy container bằng non-root user (cùng multi-stage build bỏ công cụ build và không bake secret vào image) giúp giảm thiểu rủi ro leo thang đặc quyền nếu ứng dụng bị khai thác.'),

-- ------------------------- Toán (18 cau: 6 So cap, 6 Trung cap, 6 Cao cap) -------------------------
(85, N'Toán', N'Sơ cấp', N'Số học & Tỉ lệ', 1,
 N'Một lớp học có 45 học sinh, trong đó số học sinh nữ chiếm 40%. Hỏi lớp đó có bao nhiêu học sinh nam?',
 N'18', N'25', N'27', N'30', 'C',
 N'Số học sinh nữ là 45 × 40% = 18 học sinh. Vậy số học sinh nam là 45 - 18 = 27 học sinh (tương ứng 60% của 45).'),

(86, N'Toán', N'Sơ cấp', N'Phần trăm', 2,
 N'Giá gốc một chiếc áo là 250.000 đồng. Cửa hàng giảm giá 20% thì giá bán mới của chiếc áo là bao nhiêu?',
 N'200.000 đồng', N'210.000 đồng', N'220.000 đồng', N'230.000 đồng', 'A',
 N'Số tiền được giảm là 250.000 × 20% = 50.000 đồng. Giá bán mới là 250.000 - 50.000 = 200.000 đồng.'),

(87, N'Toán', N'Sơ cấp', N'Hình học cơ bản', 3,
 N'Một hình chữ nhật có chu vi 36 cm và chiều dài bằng 11 cm. Diện tích hình chữ nhật đó là bao nhiêu?',
 N'66 cm²', N'77 cm²', N'88 cm²', N'99 cm²', 'B',
 N'Nửa chu vi (tổng chiều dài và chiều rộng) là 36 / 2 = 18 cm. Chiều rộng là 18 - 11 = 7 cm. Diện tích = 11 × 7 = 77 cm².'),

(88, N'Toán', N'Sơ cấp', N'Phương trình bậc nhất', 4,
 N'Nghiệm của phương trình 3x - 7 = 14 là giá trị nào?',
 N'x = 5', N'x = 6', N'x = 8', N'x = 7', 'D',
 N'Chuyển vế ta có 3x = 14 + 7 = 21, suy ra x = 21 / 3 = 7.'),

(89, N'Toán', N'Sơ cấp', N'Bội chung nhỏ nhất', 5,
 N'Bội chung nhỏ nhất (BCNN) của hai số 12 và 18 là bao nhiêu?',
 N'6', N'24', N'36', N'72', 'C',
 N'Phân tích thừa số nguyên tố: 12 = 2² × 3 và 18 = 2 × 3². Lấy lũy thừa lớn nhất của mỗi thừa số nguyên tố ta được BCNN(12, 18) = 2² × 3² = 36.'),

(90, N'Toán', N'Sơ cấp', N'Lũy thừa cơ bản', NULL,
 N'Giá trị của biểu thức 2⁵ + 3² bằng bao nhiêu?',
 N'38', N'41', N'43', N'25', 'B',
 N'Ta có 2⁵ = 32 và 3² = 9, do đó 32 + 9 = 41.'),

(91, N'Toán', N'Trung cấp', N'Hệ phương trình', 6,
 N'Cho hệ phương trình: x + y = 12 và x - y = 4. Giá trị của tích x · y bằng bao nhiêu?',
 N'32', N'24', N'28', N'36', 'A',
 N'Cộng hai phương trình được 2x = 16 => x = 8, suy ra y = 12 - 8 = 4. Vậy tích x · y = 8 × 4 = 32.'),

(92, N'Toán', N'Trung cấp', N'Cấp số cộng', 7,
 N'Cho một cấp số cộng có số hạng đầu u₁ = 3 và công sai d = 4. Số hạng thứ 6 (u₆) bằng bao nhiêu?',
 N'19', N'27', N'24', N'23', 'D',
 N'Công thức số hạng tổng quát là uₙ = u₁ + (n - 1)d. Với n = 6: u₆ = 3 + (6 - 1) × 4 = 3 + 20 = 23.'),

(93, N'Toán', N'Trung cấp', N'Tổ hợp', 8,
 N'Có bao nhiêu cách chọn ra một nhóm 3 học sinh từ 6 học sinh để trực nhật (không phân biệt thứ tự)?',
 N'15', N'18', N'20', N'120', 'C',
 N'Số cách chọn không phân biệt thứ tự là tổ hợp C(6, 3) = 6! / (3! × 3!) = (6 × 5 × 4) / (3 × 2 × 1) = 20 cách.'),

(94, N'Toán', N'Trung cấp', N'Xác suất cơ bản', 9,
 N'Gieo một con xúc xắc cân đối đồng chất 6 mặt một lần. Xác suất để mặt xuất hiện có số chấm là số nguyên tố bằng bao nhiêu?',
 N'1/6', N'1/3', N'2/3', N'1/2', 'D',
 N'Không gian mẫu gồm 6 kết quả {1, 2, 3, 4, 5, 6}. Các số nguyên tố trong tập này là {2, 3, 5} (lưu ý số 1 không phải số nguyên tố), nên xác suất là 3/6 = 1/2.'),

(95, N'Toán', N'Trung cấp', N'Hệ nhị phân', 10,
 N'Số thập phân 25 khi biểu diễn sang hệ nhị phân (cơ số 2) là giá trị nào?',
 N'11001', N'10101', N'11010', N'10011', 'A',
 N'25 = 16 + 8 + 1 = 1×2⁴ + 1×2³ + 0×2² + 0×2¹ + 1×2⁰, tương ứng chuỗi nhị phân `11001`.'),

(96, N'Toán', N'Trung cấp', N'Logarit cơ bản', NULL,
 N'Giá trị của biểu thức log₂(64) + log₁₀(100) bằng bao nhiêu?',
 N'7', N'8', N'9', N'10', 'B',
 N'Vì 2⁶ = 64 nên log₂(64) = 6, và 10² = 100 nên log₁₀(100) = 2. Tổng là 6 + 2 = 8.'),

(97, N'Toán', N'Cao cấp', N'Số học đồng dư', 11,
 N'Số dư của phép chia 2¹⁰ cho 7 là bao nhiêu?',
 N'1', N'2', N'4', N'6', 'B',
 N'Ta có 2³ = 8 ≡ 1 (mod 7). Do đó 2¹⁰ = (2³)³ × 2 ≡ 1³ × 2 = 2 (mod 7). Số dư cần tìm là 2.'),

(98, N'Toán', N'Cao cấp', N'Logic mệnh đề (De Morgan)', 12,
 N'Theo định luật De Morgan trong logic mệnh đề, biểu thức phủ định ¬(P ∧ Q) tương đương logic với biểu thức nào sau đây?',
 N'¬P ∧ ¬Q', N'P ∨ ¬Q', N'¬P ∨ ¬Q', N'¬P → Q', 'C',
 N'Định luật De Morgan phát biểu: phủ định của phép hội là tuyển các phủ định, tức ¬(P ∧ Q) ≡ (¬P) ∨ (¬Q).'),

(99, N'Toán', N'Cao cấp', N'Xác suất tổ hợp', 13,
 N'Một hộp có 4 bi đỏ và 6 bi xanh. Lấy ngẫu nhiên đồng thời 2 viên bi. Xác suất để cả 2 viên bi lấy được đều là bi đỏ bằng bao nhiêu?',
 N'2/15', N'4/25', N'1/5', N'6/25', 'A',
 N'Số cách lấy 2 bi bất kỳ là C(10, 2) = 45. Số cách lấy 2 bi đỏ là C(4, 2) = 6. Xác suất là 6/45 = 2/15.'),

(100, N'Toán', N'Cao cấp', N'Lý thuyết đồ thị', 14,
 N'Một đồ thị vô hướng đơn gồm 8 đỉnh và mọi đỉnh đều có bậc bằng 3. Đồ thị này có bao nhiêu cạnh?',
 N'10', N'11', N'14', N'12', 'D',
 N'Theo bổ đề bắt tay (Handshaking Lemma), tổng bậc của tất cả các đỉnh bằng 2 lần số cạnh: 2|E| = 8 × 3 = 24, suy ra |E| = 12 cạnh.'),

(101, N'Toán', N'Cao cấp', N'Phương trình bậc hai & Vi-ét', 15,
 N'Cho phương trình bậc hai x² - 7x + 10 = 0 có hai nghiệm x₁, x₂. Giá trị của x₁² + x₂² bằng bao nhiêu?',
 N'25', N'27', N'29', N'39', 'C',
 N'Theo định lý Vi-ét: x₁ + x₂ = 7 và x₁x₂ = 10. Khi đó x₁² + x₂² = (x₁ + x₂)² - 2x₁x₂ = 7² - 2×10 = 49 - 20 = 29.'),

(102, N'Toán', N'Cao cấp', N'Hệ thập lục phân (Hex)', NULL,
 N'Tổng của hai số viết ở hệ thập lục phân (Hexadecimal) 1A₁₆ + 2F₁₆ có giá trị bằng bao nhiêu ở hệ thập phân (Decimal)?',
 N'71', N'73', N'75', N'69', 'B',
 N'Quy đổi sang hệ thập phân: 1A₁₆ = 1×16 + 10 = 26; 2F₁₆ = 2×16 + 15 = 47. Tổng 26 + 47 = 73 (tức 49₁₆).');

-- Verify staging sanity before opening locked transaction
IF (SELECT COUNT(*) FROM @SeedQuestions) <> 102
   OR (SELECT COUNT(DISTINCT SeedKey) FROM @SeedQuestions) <> 102
   OR (SELECT MIN(SeedKey) FROM @SeedQuestions) <> 1
   OR (SELECT MAX(SeedKey) FROM @SeedQuestions) <> 102
BEGIN
    ;THROW 50011, N'[Refresh] Staging @SeedQuestions khong du 102 SeedKey lien tuc 1..102.', 1;
END;

-- ============================================================================
-- 4. LOCKED TRANSACTION: CONCURRENCY CHECK, CLEANUP, SEED & ASSERTIONS
-- ============================================================================
DECLARE @Now DATETIME = GETDATE();
DECLARE @AdminId INT = NULL;
DECLARE @AdminUsername VARCHAR(50) = NULL;
DECLARE @QuestionMap TABLE (SeedKey INT NOT NULL PRIMARY KEY, QuestionId INT NOT NULL UNIQUE);
DECLARE @ExamMap TABLE (Category NVARCHAR(50) NOT NULL PRIMARY KEY, ExamId INT NOT NULL UNIQUE);

SET LOCK_TIMEOUT 5000;

BEGIN TRY
    BEGIN TRANSACTION;

    -- Acquire exclusive table locks held until COMMIT/ROLLBACK to block StartExam/attempt/snapshot writes
    SELECT TOP 1 1 FROM dbo.Exams WITH (TABLOCKX, HOLDLOCK);
    SELECT TOP 1 1 FROM dbo.ExamQuestions WITH (TABLOCKX, HOLDLOCK);
    SELECT TOP 1 1 FROM dbo.QuestionBank WITH (TABLOCKX, HOLDLOCK);
    SELECT TOP 1 1 FROM dbo.ExamResults WITH (TABLOCKX, HOLDLOCK);
    SELECT TOP 1 1 FROM dbo.ExamSnapshotQuestions WITH (TABLOCKX, HOLDLOCK);
    SELECT TOP 1 1 FROM dbo.UserAnswers WITH (TABLOCKX, HOLDLOCK);
    SELECT TOP 1 1 FROM dbo.WrongQuestionProgress WITH (TABLOCKX, HOLDLOCK);

    -- In-transaction data check: abort if any active In_Progress session exists
    IF EXISTS (SELECT 1 FROM dbo.ExamResults WHERE Status = 'In_Progress')
    BEGIN
        ;THROW 50007, N'[Refresh] Phat hien phien thi dang In_Progress trong ExamResults. Huy refresh.', 1;
    END;

    -- Resolve active Admin inside locked transaction
    SELECT TOP 1
        @AdminId = u.UserId,
        @AdminUsername = u.Username
    FROM dbo.Users u
    WHERE u.Role = 'Admin'
      AND u.IsActive = 1
    ORDER BY u.UserId ASC;

    IF @AdminId IS NULL OR @AdminUsername IS NULL
    BEGIN
        ;THROW 50008, N'[Refresh] Khong tim thay tai khoan Admin dang hoat dong trong dbo.Users.', 1;
    END;

    -- FK-safe cleanup (preserves dbo.Users & dbo.ChatMessages completely untouched)
    DELETE FROM dbo.WrongQuestionProgress;
    DELETE FROM dbo.UserAnswers;
    DELETE FROM dbo.ExamSnapshotQuestions;
    DELETE FROM dbo.ExamResults;
    DELETE FROM dbo.ExamQuestions;

    IF OBJECT_ID(N'dbo.AgentLogs', N'U') IS NOT NULL
    BEGIN
        UPDATE dbo.AgentLogs
        SET CreatedExamId = NULL
        WHERE CreatedExamId IS NOT NULL;
    END;

    DELETE FROM dbo.Exams;
    DELETE FROM dbo.QuestionBank;
    DELETE FROM dbo.Notifications WHERE [Type] = N'Exam';

    DBCC CHECKIDENT ('dbo.QuestionBank', RESEED, 0) WITH NO_INFOMSGS;
    DBCC CHECKIDENT ('dbo.Exams', RESEED, 0) WITH NO_INFOMSGS;

    -- Insert 102 questions naturally (NO SET IDENTITY_INSERT) via MERGE to capture exact SeedKey -> QuestionId map
    MERGE INTO dbo.QuestionBank AS tgt
    USING (
        SELECT TOP (100) PERCENT
            SeedKey, Category, [Level], Content, OptionA, OptionB, OptionC, OptionD, CorrectOption, Explanation
        FROM @SeedQuestions
        ORDER BY SeedKey ASC
    ) AS src
    ON 1 = 0
    WHEN NOT MATCHED THEN
        INSERT (Category, [Level], Content, OptionA, OptionB, OptionC, OptionD, CorrectOption, Explanation, ImageUrl, ScorePerQuestion, IsActive, CreatedAt)
        VALUES (src.Category, src.[Level], src.Content, src.OptionA, src.OptionB, src.OptionC, src.OptionD, src.CorrectOption, src.Explanation, NULL, 1.0, 1, @Now)
    OUTPUT src.SeedKey, inserted.QuestionId
    INTO @QuestionMap (SeedKey, QuestionId);

    -- Create 5 curated Published sample exams (1 per category)
    DECLARE @SampleExams TABLE (
        SortOrder INT NOT NULL PRIMARY KEY,
        Title NVARCHAR(255) NOT NULL,
        [Description] NVARCHAR(MAX) NOT NULL,
        Category NVARCHAR(50) NOT NULL
    );

    INSERT INTO @SampleExams (SortOrder, Title, [Description], Category)
    VALUES
    (1, N'Đề thi tổng hợp C#',
        N'Bộ đề thi chuẩn hóa gồm 15 câu hỏi C# trải đều 3 cấp độ (5 Sơ cấp, 5 Trung cấp, 5 Cao cấp), bao phủ kiểu dữ liệu, OOP, LINQ, xử lý ngoại lệ, bất đồng bộ và quản lý bộ nhớ.',
        N'C#'),
    (2, N'Đề thi tổng hợp ASP.NET Core',
        N'Bộ đề thi chuẩn hóa gồm 15 câu hỏi ASP.NET Core (5 Sơ cấp, 5 Trung cấp, 5 Cao cấp), bao phủ Dependency Injection, Middleware, Routing, EF Core, bảo mật API và SignalR.',
        N'ASP.NET Core'),
    (3, N'Đề thi tổng hợp SQL',
        N'Bộ đề thi chuẩn hóa gồm 15 câu hỏi SQL (5 Sơ cấp, 5 Trung cấp, 5 Cao cấp), bao phủ truy vấn cơ bản, JOIN, GROUP BY/HAVING, Index, Window Functions và giao dịch ACID.',
        N'SQL'),
    (4, N'Đề thi Kiến thức CNTT (IT)',
        N'Bộ đề thi chuẩn hóa gồm 15 câu hỏi nền tảng CNTT (5 Sơ cấp, 5 Trung cấp, 5 Cao cấp), bao phủ phần cứng/HĐH, mạng TCP/UDP/DNS, Git, Docker, cấu trúc dữ liệu và bảo mật Web.',
        N'IT'),
    (5, N'Đề thi Toán học & Tư duy Logic',
        N'Bộ đề thi chuẩn hóa gồm 15 câu hỏi Toán & Logic (5 Sơ cấp, 5 Trung cấp, 5 Cao cấp), bao phủ số học, phương trình, tổ hợp, xác suất, hệ cơ số và toán rời rạc.',
        N'Toán');

    MERGE INTO dbo.Exams AS tgt
    USING (
        SELECT TOP (100) PERCENT SortOrder, Title, [Description], Category
        FROM @SampleExams
        ORDER BY SortOrder ASC
    ) AS src
    ON 1 = 0
    WHEN NOT MATCHED THEN
        INSERT (Title, [Description], Category, [Level], TimeLimit, TotalScore, Status, CreatedBy, CreatedAt, ApprovedBy, ApprovedAt)
        VALUES (src.Title, src.[Description], src.Category, N'Trung cấp', 20, 10.0, 'Published', @AdminUsername, @Now, @AdminId, @Now)
    OUTPUT inserted.Category, inserted.ExamId
    INTO @ExamMap (Category, ExamId);

    -- Link 15 curated questions per exam (strict same-category, exact OrderIndex 1..15)
    INSERT INTO dbo.ExamQuestions (ExamId, QuestionId, OrderIndex)
    SELECT
        em.ExamId,
        qm.QuestionId,
        sq.SampleExamOrder
    FROM @SeedQuestions sq
    JOIN @QuestionMap qm ON sq.SeedKey = qm.SeedKey
    JOIN @ExamMap em ON sq.Category = em.Category
    WHERE sq.SampleExamOrder IS NOT NULL
    ORDER BY em.ExamId ASC, sq.SampleExamOrder ASC;

    -- ========================================================================
    -- 5. POST-INSERT INVARIANT ASSERTIONS (INSIDE TRANSACTION BEFORE COMMIT)
    -- ========================================================================
    IF (SELECT COUNT(*) FROM dbo.QuestionBank) <> 102
       OR (SELECT COUNT(*) FROM @QuestionMap) <> 102
    BEGIN
        ;THROW 50012, N'[Refresh] Tong so cau hoi sau khi nap khong dat dung 102.', 1;
    END;

    IF EXISTS (
        SELECT 1
        FROM (
            VALUES
            (N'C#', N'Sơ cấp', 8), (N'C#', N'Trung cấp', 8), (N'C#', N'Cao cấp', 8),
            (N'ASP.NET Core', N'Sơ cấp', 7), (N'ASP.NET Core', N'Trung cấp', 7), (N'ASP.NET Core', N'Cao cấp', 7),
            (N'SQL', N'Sơ cấp', 7), (N'SQL', N'Trung cấp', 7), (N'SQL', N'Cao cấp', 7),
            (N'IT', N'Sơ cấp', 6), (N'IT', N'Trung cấp', 6), (N'IT', N'Cao cấp', 6),
            (N'Toán', N'Sơ cấp', 6), (N'Toán', N'Trung cấp', 6), (N'Toán', N'Cao cấp', 6)
        ) AS exp(Category, [Level], ExpectedCount)
        LEFT JOIN (
            SELECT Category, [Level], COUNT(*) AS ActualCount
            FROM dbo.QuestionBank
            GROUP BY Category, [Level]
        ) act ON exp.Category = act.Category AND exp.[Level] = act.[Level]
        WHERE ISNULL(act.ActualCount, 0) <> exp.ExpectedCount
    )
    BEGIN
        ;THROW 50013, N'[Refresh] Phan bo Category x Level trong QuestionBank khong khop dung quy chuan 102 cau.', 1;
    END;

    IF EXISTS (
        SELECT 1
        FROM dbo.QuestionBank
        GROUP BY Content
        HAVING COUNT(*) > 1
    )
    BEGIN
        ;THROW 50014, N'[Refresh] Phat hien Content bi trung lap trong QuestionBank.', 1;
    END;

    IF EXISTS (
        SELECT 1
        FROM dbo.QuestionBank
        WHERE IsActive <> 1
           OR NULLIF(LTRIM(RTRIM(Content)), N'') IS NULL
           OR NULLIF(LTRIM(RTRIM(OptionA)), N'') IS NULL
           OR NULLIF(LTRIM(RTRIM(OptionB)), N'') IS NULL
           OR NULLIF(LTRIM(RTRIM(OptionC)), N'') IS NULL
           OR NULLIF(LTRIM(RTRIM(OptionD)), N'') IS NULL
           OR NULLIF(LTRIM(RTRIM(Explanation)), N'') IS NULL
           OR LEN(OptionA) > 500 OR LEN(OptionB) > 500 OR LEN(OptionC) > 500 OR LEN(OptionD) > 500
           OR CorrectOption NOT IN ('A', 'B', 'C', 'D')
           OR Content LIKE N'Câu hỏi số%'
           OR OptionA LIKE N'Đáp án A%'
    )
    BEGIN
        ;THROW 50015, N'[Refresh] Phat hien cau hoi vi pham rang buoc noi dung, do dai option, giai thich hoac placeholder.', 1;
    END;

    -- Verify natural identity results post-insert (never assumed without checking)
    IF IDENT_CURRENT('dbo.QuestionBank') <> 102
       OR (SELECT MIN(QuestionId) FROM dbo.QuestionBank) <> 1
       OR (SELECT MAX(QuestionId) FROM dbo.QuestionBank) <> 102
       OR IDENT_CURRENT('dbo.Exams') <> 5
       OR (SELECT MIN(ExamId) FROM dbo.Exams) <> 1
       OR (SELECT MAX(ExamId) FROM dbo.Exams) <> 5
    BEGIN
        ;THROW 50016, N'[Refresh] Ket qua IDENTITY thuc te sau khi insert khong khop 1..102 va 1..5.', 1;
    END;

    -- Verify 5 Published sample exams & 15 curated questions per exam (no cross-category leakage)
    IF (SELECT COUNT(*) FROM dbo.Exams WHERE Status = 'Published' AND TotalScore = 10.0 AND TimeLimit = 20 AND ApprovedBy = @AdminId) <> 5
       OR (SELECT COUNT(*) FROM dbo.ExamQuestions) <> 75
    BEGIN
        ;THROW 50017, N'[Refresh] So luong de thi mau hoac tong so lien ket ExamQuestions khong khop 5 va 75.', 1;
    END;

    IF EXISTS (
        SELECT 1
        FROM dbo.ExamQuestions eq
        JOIN dbo.Exams e ON eq.ExamId = e.ExamId
        JOIN dbo.QuestionBank qb ON eq.QuestionId = qb.QuestionId
        WHERE qb.Category <> e.Category
    )
    BEGIN
        ;THROW 50018, N'[Refresh] Phat hien cau hoi gan nham Category trong de thi mau.', 1;
    END;

    IF EXISTS (
        SELECT 1
        FROM dbo.Exams e
        LEFT JOIN dbo.ExamQuestions eq ON e.ExamId = eq.ExamId
        LEFT JOIN dbo.QuestionBank qb ON eq.QuestionId = qb.QuestionId
        LEFT JOIN @QuestionMap qm ON qb.QuestionId = qm.QuestionId
        LEFT JOIN @SeedQuestions sq ON qm.SeedKey = sq.SeedKey
        GROUP BY e.ExamId
        HAVING COUNT(eq.QuestionId) <> 15
            OR COUNT(DISTINCT eq.OrderIndex) <> 15
            OR MIN(eq.OrderIndex) <> 1
            OR MAX(eq.OrderIndex) <> 15
            OR SUM(CASE WHEN qb.[Level] = N'Sơ cấp' THEN 1 ELSE 0 END) <> 5
            OR SUM(CASE WHEN qb.[Level] = N'Trung cấp' THEN 1 ELSE 0 END) <> 5
            OR SUM(CASE WHEN qb.[Level] = N'Cao cấp' THEN 1 ELSE 0 END) <> 5
            OR COUNT(DISTINCT sq.Topic) < 5
    )
    BEGIN
        ;THROW 50019, N'[Refresh] De thi mau khong dat dung 15 cau (5/5/5), OrderIndex 1..15 hoac >= 5 Topic.', 1;
    END;

    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0
    BEGIN
        ROLLBACK TRANSACTION;
    END;
    ;THROW;
END CATCH;

IF @@TRANCOUNT <> 0
BEGIN
    ;THROW 50020, N'[Refresh] Giao dich khong dong sach (@@TRANCOUNT <> 0).', 1;
END;

PRINT N'[Refresh] Hoan tat lam moi 102 cau hoi va 5 de thi mau thanh cong.';
