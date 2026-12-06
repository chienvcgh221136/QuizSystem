using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace QuizApi.Migrations
{
    /// <inheritdoc />
    public partial class ReconcilePreWrongQuestionSchema : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Bước 1: Bật READ_COMMITTED_SNAPSHOT ON ngoài transaction nếu chưa bật (tuyệt đối không dùng WITH ROLLBACK IMMEDIATE).
            migrationBuilder.Sql(@"
IF EXISTS (
    SELECT 1
    FROM sys.databases
    WHERE database_id = DB_ID()
      AND is_read_committed_snapshot_on = 0
)
BEGIN
    ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT ON WITH NO_WAIT;
END;", suppressTransaction: true);

            // Bước 2: Đồng bộ nền idempotent 8 bảng cơ sở từ SyncTeamCode + Task 2A/5 (loại trừ hoàn toàn Task 6).
            migrationBuilder.Sql(@"
SET NOCOUNT ON;
SET XACT_ABORT ON;

IF OBJECT_ID(N'dbo.Users', N'U') IS NULL
   OR OBJECT_ID(N'dbo.QuestionBank', N'U') IS NULL
   OR OBJECT_ID(N'dbo.Exams', N'U') IS NULL
   OR OBJECT_ID(N'dbo.ExamQuestions', N'U') IS NULL
   OR OBJECT_ID(N'dbo.ExamResults', N'U') IS NULL
   OR OBJECT_ID(N'dbo.UserAnswers', N'U') IS NULL
   OR OBJECT_ID(N'dbo.ChatMessages', N'U') IS NULL
   OR OBJECT_ID(N'dbo.Notifications', N'U') IS NULL
BEGIN
    RAISERROR(N'[Reconcile] Thieu bang co so (Users/QuestionBank/Exams/ExamQuestions/ExamResults/UserAnswers/ChatMessages/Notifications). Dung migration.', 16, 1);
END;

DECLARE @TargetCollation SYSNAME = CAST(DATABASEPROPERTYEX(DB_NAME(), 'Collation') AS SYSNAME);
IF @TargetCollation IS NULL OR LTRIM(RTRIM(@TargetCollation)) = N'' OR PATINDEX(N'%[^A-Za-z0-9_]%', @TargetCollation) > 0
BEGIN
    RAISERROR(N'[Reconcile] Khong xac dinh duoc target collation hop le cua database.', 16, 1);
END;

DECLARE @Sql NVARCHAR(MAX);
DECLARE @DropSql NVARCHAR(MAX);
DECLARE @DfName SYSNAME;
DECLARE @ViolationCount INT;

-- ============================================================================
-- Helper pattern cho dong bo cot:
-- 1) Kiem tra xem cot da khop hoan toan kieu + do dai + nullability + default hay chua.
-- 2) Neu chua khop, xac minh cot dang o trang thai co the nang cap tu SyncTeamCode/SSMS/Program.cs.
-- 3) Pre-flight data validation (NULL, DATALENGTH/2, DATALENGTH(CAST(col COLLATE TargetCollation AS VARCHAR(MAX))),
--    Unicode round-trip bang CONVERT(VARBINARY(MAX), ...), datetime range >= 1753-01-01).
-- 4) Go bo default cu (neu co), ALTER COLUMN, gan default chuan (neu can).
-- ============================================================================

-- ============================ 1. dbo.Users ==================================
-- Users.UserId: INT NOT NULL IDENTITY(1,1)
IF NOT EXISTS (
    SELECT 1 FROM sys.columns c
    WHERE c.object_id = OBJECT_ID(N'dbo.Users') AND c.name = N'UserId'
      AND TYPE_NAME(c.user_type_id) = N'int' AND c.is_nullable = 0 AND c.is_identity = 1
)
BEGIN
    RAISERROR(N'[Reconcile] Cot dbo.Users.UserId sai cau truc (yeu cau INT NOT NULL IDENTITY).', 16, 1);
END;

-- Users.Username: VARCHAR(50) NOT NULL
IF NOT EXISTS (
    SELECT 1 FROM sys.columns c
    WHERE c.object_id = OBJECT_ID(N'dbo.Users') AND c.name = N'Username'
      AND TYPE_NAME(c.user_type_id) = N'varchar' AND c.max_length = 50 AND c.is_nullable = 0
)
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM sys.columns c
        WHERE c.object_id = OBJECT_ID(N'dbo.Users') AND c.name = N'Username'
          AND TYPE_NAME(c.user_type_id) = N'nvarchar' AND c.max_length = -1
    )
    BEGIN
        RAISERROR(N'[Reconcile] Cot dbo.Users.Username co kieu du lieu khong tuong thich de dong bo.', 16, 1);
    END;

    SET @Sql = N'
        SELECT @cnt = COUNT(*) FROM dbo.Users WHERE [Username] IS NULL;
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.Users.Username co %d dong NULL, khong the chuyen sang NOT NULL.'', 16, 1, @cnt);

        SELECT @cnt = COUNT(*) FROM dbo.Users
        WHERE DATALENGTH(CAST([Username] COLLATE ' + @TargetCollation + N' AS VARCHAR(MAX))) > 50;
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.Users.Username co %d dong vuot qua 50 bytes khi chuyen sang VARCHAR(50).'', 16, 1, @cnt);

        SELECT @cnt = COUNT(*) FROM dbo.Users
        WHERE CONVERT(VARBINARY(MAX), CAST(CAST([Username] COLLATE ' + @TargetCollation + N' AS VARCHAR(MAX)) AS NVARCHAR(MAX)))
              <> CONVERT(VARBINARY(MAX), [Username]);
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.Users.Username co %d dong chua ky tu Unicode khong bao toan duoc khi chuyen sang VARCHAR(50).'', 16, 1, @cnt);
    ';
    EXEC sys.sp_executesql @Sql, N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    SET @DfName = NULL;
    SELECT @DfName = dc.name
    FROM sys.default_constraints dc
    JOIN sys.columns c ON dc.parent_object_id = c.object_id AND dc.parent_column_id = c.column_id
    WHERE c.object_id = OBJECT_ID(N'dbo.Users') AND c.name = N'Username';
    IF @DfName IS NOT NULL
    BEGIN
        SET @DropSql = N'ALTER TABLE dbo.Users DROP CONSTRAINT ' + QUOTENAME(@DfName) + N';';
        EXEC sys.sp_executesql @DropSql;
    END;

    ALTER TABLE dbo.Users ALTER COLUMN [Username] VARCHAR(50) NOT NULL;
END;

-- Users.PasswordHash: VARCHAR(255) NOT NULL
IF NOT EXISTS (
    SELECT 1 FROM sys.columns c
    WHERE c.object_id = OBJECT_ID(N'dbo.Users') AND c.name = N'PasswordHash'
      AND TYPE_NAME(c.user_type_id) = N'varchar' AND c.max_length = 255 AND c.is_nullable = 0
)
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM sys.columns c
        WHERE c.object_id = OBJECT_ID(N'dbo.Users') AND c.name = N'PasswordHash'
          AND TYPE_NAME(c.user_type_id) = N'nvarchar' AND c.max_length = -1
    )
    BEGIN
        RAISERROR(N'[Reconcile] Cot dbo.Users.PasswordHash co kieu du lieu khong tuong thich de dong bo.', 16, 1);
    END;

    SET @Sql = N'
        SELECT @cnt = COUNT(*) FROM dbo.Users WHERE [PasswordHash] IS NULL;
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.Users.PasswordHash co %d dong NULL, khong the chuyen sang NOT NULL.'', 16, 1, @cnt);

        SELECT @cnt = COUNT(*) FROM dbo.Users
        WHERE DATALENGTH(CAST([PasswordHash] COLLATE ' + @TargetCollation + N' AS VARCHAR(MAX))) > 255;
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.Users.PasswordHash co %d dong vuot qua 255 bytes khi chuyen sang VARCHAR(255).'', 16, 1, @cnt);

        SELECT @cnt = COUNT(*) FROM dbo.Users
        WHERE CONVERT(VARBINARY(MAX), CAST(CAST([PasswordHash] COLLATE ' + @TargetCollation + N' AS VARCHAR(MAX)) AS NVARCHAR(MAX)))
              <> CONVERT(VARBINARY(MAX), [PasswordHash]);
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.Users.PasswordHash co %d dong chua ky tu Unicode khong bao toan duoc khi chuyen sang VARCHAR(255).'', 16, 1, @cnt);
    ';
    EXEC sys.sp_executesql @Sql, N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    SET @DfName = NULL;
    SELECT @DfName = dc.name FROM sys.default_constraints dc JOIN sys.columns c ON dc.parent_object_id = c.object_id AND dc.parent_column_id = c.column_id WHERE c.object_id = OBJECT_ID(N'dbo.Users') AND c.name = N'PasswordHash';
    IF @DfName IS NOT NULL BEGIN SET @DropSql = N'ALTER TABLE dbo.Users DROP CONSTRAINT ' + QUOTENAME(@DfName) + N';'; EXEC sys.sp_executesql @DropSql; END;

    ALTER TABLE dbo.Users ALTER COLUMN [PasswordHash] VARCHAR(255) NOT NULL;
END;

-- Users.FullName: NVARCHAR(100) NOT NULL
IF NOT EXISTS (
    SELECT 1 FROM sys.columns c
    WHERE c.object_id = OBJECT_ID(N'dbo.Users') AND c.name = N'FullName'
      AND TYPE_NAME(c.user_type_id) = N'nvarchar' AND c.max_length = 200 AND c.is_nullable = 0
)
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM sys.columns c
        WHERE c.object_id = OBJECT_ID(N'dbo.Users') AND c.name = N'FullName'
          AND TYPE_NAME(c.user_type_id) = N'nvarchar' AND c.max_length = -1
    )
    BEGIN
        RAISERROR(N'[Reconcile] Cot dbo.Users.FullName co kieu du lieu khong tuong thich de dong bo.', 16, 1);
    END;

    EXEC sys.sp_executesql N'
        SELECT @cnt = COUNT(*) FROM dbo.Users WHERE [FullName] IS NULL;
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.Users.FullName co %d dong NULL, khong the chuyen sang NOT NULL.'', 16, 1, @cnt);

        SELECT @cnt = COUNT(*) FROM dbo.Users WHERE DATALENGTH([FullName]) / 2 > 100;
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.Users.FullName co %d dong vuot qua 100 ky tu (bao gom khoang trang cuoi).'', 16, 1, @cnt);
    ', N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    SET @DfName = NULL;
    SELECT @DfName = dc.name FROM sys.default_constraints dc JOIN sys.columns c ON dc.parent_object_id = c.object_id AND dc.parent_column_id = c.column_id WHERE c.object_id = OBJECT_ID(N'dbo.Users') AND c.name = N'FullName';
    IF @DfName IS NOT NULL BEGIN SET @DropSql = N'ALTER TABLE dbo.Users DROP CONSTRAINT ' + QUOTENAME(@DfName) + N';'; EXEC sys.sp_executesql @DropSql; END;

    ALTER TABLE dbo.Users ALTER COLUMN [FullName] NVARCHAR(100) NOT NULL;
END;

-- Users.Email: NVARCHAR(150) NULL
IF NOT EXISTS (
    SELECT 1 FROM sys.columns c
    WHERE c.object_id = OBJECT_ID(N'dbo.Users') AND c.name = N'Email'
      AND TYPE_NAME(c.user_type_id) = N'nvarchar' AND c.max_length = 300 AND c.is_nullable = 1
)
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM sys.columns c
        WHERE c.object_id = OBJECT_ID(N'dbo.Users') AND c.name = N'Email'
          AND TYPE_NAME(c.user_type_id) = N'nvarchar' AND c.max_length = -1 AND c.is_nullable = 1
    )
    BEGIN
        RAISERROR(N'[Reconcile] Cot dbo.Users.Email co kieu du lieu khong tuong thich de dong bo.', 16, 1);
    END;

    EXEC sys.sp_executesql N'
        SELECT @cnt = COUNT(*) FROM dbo.Users WHERE [Email] IS NOT NULL AND DATALENGTH([Email]) / 2 > 150;
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.Users.Email co %d dong vuot qua 150 ky tu (bao gom khoang trang cuoi).'', 16, 1, @cnt);
    ', N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    ALTER TABLE dbo.Users ALTER COLUMN [Email] NVARCHAR(150) NULL;
END;

-- Users.Role: VARCHAR(20) NOT NULL
IF NOT EXISTS (
    SELECT 1 FROM sys.columns c
    WHERE c.object_id = OBJECT_ID(N'dbo.Users') AND c.name = N'Role'
      AND TYPE_NAME(c.user_type_id) = N'varchar' AND c.max_length = 20 AND c.is_nullable = 0
)
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM sys.columns c
        WHERE c.object_id = OBJECT_ID(N'dbo.Users') AND c.name = N'Role'
          AND TYPE_NAME(c.user_type_id) = N'nvarchar' AND c.max_length = -1
    )
    BEGIN
        RAISERROR(N'[Reconcile] Cot dbo.Users.Role co kieu du lieu khong tuong thich de dong bo.', 16, 1);
    END;

    SET @Sql = N'
        SELECT @cnt = COUNT(*) FROM dbo.Users WHERE [Role] IS NULL;
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.Users.Role co %d dong NULL, khong the chuyen sang NOT NULL.'', 16, 1, @cnt);

        SELECT @cnt = COUNT(*) FROM dbo.Users
        WHERE DATALENGTH(CAST([Role] COLLATE ' + @TargetCollation + N' AS VARCHAR(MAX))) > 20;
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.Users.Role co %d dong vuot qua 20 bytes khi chuyen sang VARCHAR(20).'', 16, 1, @cnt);

        SELECT @cnt = COUNT(*) FROM dbo.Users
        WHERE CONVERT(VARBINARY(MAX), CAST(CAST([Role] COLLATE ' + @TargetCollation + N' AS VARCHAR(MAX)) AS NVARCHAR(MAX)))
              <> CONVERT(VARBINARY(MAX), [Role]);
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.Users.Role co %d dong chua ky tu Unicode khong bao toan duoc khi chuyen sang VARCHAR(20).'', 16, 1, @cnt);
    ';
    EXEC sys.sp_executesql @Sql, N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    SET @DfName = NULL;
    SELECT @DfName = dc.name FROM sys.default_constraints dc JOIN sys.columns c ON dc.parent_object_id = c.object_id AND dc.parent_column_id = c.column_id WHERE c.object_id = OBJECT_ID(N'dbo.Users') AND c.name = N'Role';
    IF @DfName IS NOT NULL BEGIN SET @DropSql = N'ALTER TABLE dbo.Users DROP CONSTRAINT ' + QUOTENAME(@DfName) + N';'; EXEC sys.sp_executesql @DropSql; END;

    ALTER TABLE dbo.Users ALTER COLUMN [Role] VARCHAR(20) NOT NULL;
END;

-- Users.IsActive: BIT NOT NULL DEFAULT ((1))
IF NOT EXISTS (
    SELECT 1 FROM sys.columns c
    JOIN sys.default_constraints dc ON c.default_object_id = dc.object_id
    WHERE c.object_id = OBJECT_ID(N'dbo.Users') AND c.name = N'IsActive'
      AND TYPE_NAME(c.user_type_id) = N'bit' AND c.is_nullable = 0
      AND REPLACE(REPLACE(REPLACE(dc.definition, N' ', N''), N'(', N''), N')', N'') = N'1'
)
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM sys.columns c
        WHERE c.object_id = OBJECT_ID(N'dbo.Users') AND c.name = N'IsActive'
          AND TYPE_NAME(c.user_type_id) = N'bit'
    )
    BEGIN
        RAISERROR(N'[Reconcile] Cot dbo.Users.IsActive co kieu du lieu khong tuong thich.', 16, 1);
    END;

    EXEC sys.sp_executesql N'
        SELECT @cnt = COUNT(*) FROM dbo.Users WHERE [IsActive] IS NULL;
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.Users.IsActive co %d dong NULL, khong the chuyen sang NOT NULL.'', 16, 1, @cnt);
    ', N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    SET @DfName = NULL;
    SELECT @DfName = dc.name FROM sys.default_constraints dc JOIN sys.columns c ON dc.parent_object_id = c.object_id AND dc.parent_column_id = c.column_id WHERE c.object_id = OBJECT_ID(N'dbo.Users') AND c.name = N'IsActive';
    IF @DfName IS NOT NULL
        RAISERROR(N'[Reconcile] Cot dbo.Users.IsActive da co default constraint khong khop ((1)).', 16, 1);

    ALTER TABLE dbo.Users ALTER COLUMN [IsActive] BIT NOT NULL;
    ALTER TABLE dbo.Users ADD CONSTRAINT [DF_Users_IsActive] DEFAULT ((1)) FOR [IsActive];
END;

-- Users.CreatedAt: DATETIME NOT NULL DEFAULT (getdate())
IF NOT EXISTS (
    SELECT 1 FROM sys.columns c
    JOIN sys.default_constraints dc ON c.default_object_id = dc.object_id
    WHERE c.object_id = OBJECT_ID(N'dbo.Users') AND c.name = N'CreatedAt'
      AND TYPE_NAME(c.user_type_id) = N'datetime' AND c.is_nullable = 0
      AND LOWER(REPLACE(dc.definition, N' ', N'')) IN (N'(getdate())', N'getdate()')
)
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM sys.columns c
        WHERE c.object_id = OBJECT_ID(N'dbo.Users') AND c.name = N'CreatedAt'
          AND TYPE_NAME(c.user_type_id) IN (N'datetime', N'datetime2')
    )
    BEGIN
        RAISERROR(N'[Reconcile] Cot dbo.Users.CreatedAt co kieu du lieu khong tuong thich.', 16, 1);
    END;

    EXEC sys.sp_executesql N'
        SELECT @cnt = COUNT(*) FROM dbo.Users WHERE [CreatedAt] IS NULL;
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.Users.CreatedAt co %d dong NULL, khong the chuyen sang NOT NULL.'', 16, 1, @cnt);

        SELECT @cnt = COUNT(*) FROM dbo.Users WHERE [CreatedAt] < ''1753-01-01'';
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.Users.CreatedAt co %d dong nam ngoai pham vi DATETIME (>= 1753-01-01).'', 16, 1, @cnt);
    ', N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    IF EXISTS (SELECT 1 FROM sys.default_constraints dc JOIN sys.columns c ON dc.parent_object_id = c.object_id AND dc.parent_column_id = c.column_id WHERE c.object_id = OBJECT_ID(N'dbo.Users') AND c.name = N'CreatedAt')
        RAISERROR(N'[Reconcile] Cot dbo.Users.CreatedAt da co default constraint khong khop (getdate()).', 16, 1);

    ALTER TABLE dbo.Users ALTER COLUMN [CreatedAt] DATETIME NOT NULL;
    ALTER TABLE dbo.Users ADD CONSTRAINT [DF_Users_CreatedAt] DEFAULT (GETDATE()) FOR [CreatedAt];
END;

-- Users PK, Check CK_Users_Role, Unique UQ_Users_Username
IF NOT EXISTS (
    SELECT 1 FROM sys.key_constraints kc
    JOIN sys.indexes i ON kc.parent_object_id = i.object_id AND kc.unique_index_id = i.index_id
    WHERE kc.parent_object_id = OBJECT_ID(N'dbo.Users') AND kc.type = 'PK' AND i.is_disabled = 0
      AND (SELECT STRING_AGG(col.name, N',') WITHIN GROUP (ORDER BY ic.key_ordinal) FROM sys.index_columns ic JOIN sys.columns col ON ic.object_id = col.object_id AND ic.column_id = col.column_id WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0) = N'UserId'
)
BEGIN
    RAISERROR(N'[Reconcile] dbo.Users thieu hoac sai Primary Key tren UserId.', 16, 1);
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.check_constraints cc
    WHERE cc.parent_object_id = OBJECT_ID(N'dbo.Users') AND cc.is_disabled = 0 AND cc.is_not_trusted = 0
      AND REPLACE(REPLACE(REPLACE(cc.definition, N' ', N''), N'(', N''), N')', N'') IN (
          N'[Role]=''User''OR[Role]=''Admin''',
          N'[Role]=''Admin''OR[Role]=''User'''
      )
)
BEGIN
    EXEC sys.sp_executesql N'
        SELECT @cnt = COUNT(*) FROM dbo.Users WHERE [Role] NOT IN (''User'', ''Admin'');
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.Users co %d dong vi pham CK_Users_Role (Role phai la User hoac Admin).'', 16, 1, @cnt);
    ', N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    ALTER TABLE dbo.Users WITH CHECK ADD CONSTRAINT [CK_Users_Role] CHECK ([Role]='User' OR [Role]='Admin');
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes i
    WHERE i.object_id = OBJECT_ID(N'dbo.Users') AND i.is_unique = 1 AND i.is_disabled = 0 AND i.has_filter = 0
      AND NOT EXISTS (SELECT 1 FROM sys.index_columns ic_inc WHERE ic_inc.object_id = i.object_id AND ic_inc.index_id = i.index_id AND ic_inc.is_included_column = 1)
      AND (SELECT STRING_AGG(col.name, N',') WITHIN GROUP (ORDER BY ic.key_ordinal) FROM sys.index_columns ic JOIN sys.columns col ON ic.object_id = col.object_id AND ic.column_id = col.column_id WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0) = N'Username'
)
BEGIN
    EXEC sys.sp_executesql N'
        SELECT @cnt = COUNT(*) FROM (SELECT [Username] FROM dbo.Users GROUP BY [Username] HAVING COUNT(*) > 1) d;
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.Users co %d gia tri Username bi trung, khong the tao UQ_Users_Username.'', 16, 1, @cnt);
    ', N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    CREATE UNIQUE NONCLUSTERED INDEX [UQ_Users_Username] ON dbo.Users ([Username] ASC);
END;

-- ======================== 2. dbo.QuestionBank ===============================
IF NOT EXISTS (
    SELECT 1 FROM sys.columns c
    WHERE c.object_id = OBJECT_ID(N'dbo.QuestionBank') AND c.name = N'QuestionId'
      AND TYPE_NAME(c.user_type_id) = N'int' AND c.is_nullable = 0 AND c.is_identity = 1
)
BEGIN
    RAISERROR(N'[Reconcile] Cot dbo.QuestionBank.QuestionId sai cau truc.', 16, 1);
END;

-- QuestionBank.Category: NVARCHAR(50) NOT NULL
IF NOT EXISTS (
    SELECT 1 FROM sys.columns c
    WHERE c.object_id = OBJECT_ID(N'dbo.QuestionBank') AND c.name = N'Category'
      AND TYPE_NAME(c.user_type_id) = N'nvarchar' AND c.max_length = 100 AND c.is_nullable = 0
)
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.QuestionBank') AND c.name = N'Category'
          AND TYPE_NAME(c.user_type_id) = N'nvarchar' AND c.max_length = -1 AND c.is_nullable = 0
    )
        RAISERROR(N'[Reconcile] Cot dbo.QuestionBank.Category co cau truc khong tuong thich.', 16, 1);

    EXEC sys.sp_executesql N'
        SELECT @cnt = COUNT(*) FROM dbo.QuestionBank WHERE DATALENGTH([Category]) / 2 > 50;
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.QuestionBank.Category co %d dong vuot qua 50 ky tu (bao gom khoang trang cuoi).'', 16, 1, @cnt);
    ', N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    ALTER TABLE dbo.QuestionBank ALTER COLUMN [Category] NVARCHAR(50) NOT NULL;
END;

-- QuestionBank.Level: NVARCHAR(20) NOT NULL
IF NOT EXISTS (
    SELECT 1 FROM sys.columns c
    WHERE c.object_id = OBJECT_ID(N'dbo.QuestionBank') AND c.name = N'Level'
      AND TYPE_NAME(c.user_type_id) = N'nvarchar' AND c.max_length = 40 AND c.is_nullable = 0
)
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.QuestionBank') AND c.name = N'Level'
          AND TYPE_NAME(c.user_type_id) = N'nvarchar' AND c.max_length = -1 AND c.is_nullable = 0
    )
        RAISERROR(N'[Reconcile] Cot dbo.QuestionBank.Level co cau truc khong tuong thich.', 16, 1);

    EXEC sys.sp_executesql N'
        SELECT @cnt = COUNT(*) FROM dbo.QuestionBank WHERE DATALENGTH([Level]) / 2 > 20;
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.QuestionBank.Level co %d dong vuot qua 20 ky tu (bao gom khoang trang cuoi).'', 16, 1, @cnt);
    ', N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    ALTER TABLE dbo.QuestionBank ALTER COLUMN [Level] NVARCHAR(20) NOT NULL;
END;

-- QuestionBank.Content: NVARCHAR(MAX) NOT NULL
IF NOT EXISTS (
    SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.QuestionBank') AND c.name = N'Content'
      AND TYPE_NAME(c.user_type_id) = N'nvarchar' AND c.max_length = -1 AND c.is_nullable = 0
)
    RAISERROR(N'[Reconcile] Cot dbo.QuestionBank.Content sai cau truc.', 16, 1);

-- QuestionBank.OptionA: NVARCHAR(500) NOT NULL
IF NOT EXISTS (
    SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.QuestionBank') AND c.name = N'OptionA'
      AND TYPE_NAME(c.user_type_id) = N'nvarchar' AND c.max_length = 1000 AND c.is_nullable = 0
)
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.QuestionBank') AND c.name = N'OptionA'
          AND TYPE_NAME(c.user_type_id) = N'nvarchar' AND c.max_length = -1 AND c.is_nullable = 0
    )
        RAISERROR(N'[Reconcile] Cot dbo.QuestionBank.OptionA co cau truc khong tuong thich.', 16, 1);

    EXEC sys.sp_executesql N'
        SELECT @cnt = COUNT(*) FROM dbo.QuestionBank WHERE DATALENGTH([OptionA]) / 2 > 500;
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.QuestionBank.OptionA co %d dong vuot qua 500 ky tu.'', 16, 1, @cnt);
    ', N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    ALTER TABLE dbo.QuestionBank ALTER COLUMN [OptionA] NVARCHAR(500) NOT NULL;
END;

-- QuestionBank.OptionB: NVARCHAR(500) NOT NULL
IF NOT EXISTS (
    SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.QuestionBank') AND c.name = N'OptionB'
      AND TYPE_NAME(c.user_type_id) = N'nvarchar' AND c.max_length = 1000 AND c.is_nullable = 0
)
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.QuestionBank') AND c.name = N'OptionB'
          AND TYPE_NAME(c.user_type_id) = N'nvarchar' AND c.max_length = -1 AND c.is_nullable = 0
    )
        RAISERROR(N'[Reconcile] Cot dbo.QuestionBank.OptionB co cau truc khong tuong thich.', 16, 1);

    EXEC sys.sp_executesql N'
        SELECT @cnt = COUNT(*) FROM dbo.QuestionBank WHERE DATALENGTH([OptionB]) / 2 > 500;
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.QuestionBank.OptionB co %d dong vuot qua 500 ky tu.'', 16, 1, @cnt);
    ', N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    ALTER TABLE dbo.QuestionBank ALTER COLUMN [OptionB] NVARCHAR(500) NOT NULL;
END;

-- QuestionBank.OptionC: NVARCHAR(500) NULL
IF NOT EXISTS (
    SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.QuestionBank') AND c.name = N'OptionC'
      AND TYPE_NAME(c.user_type_id) = N'nvarchar' AND c.max_length = 1000 AND c.is_nullable = 1
)
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.QuestionBank') AND c.name = N'OptionC'
          AND TYPE_NAME(c.user_type_id) = N'nvarchar' AND c.max_length = -1 AND c.is_nullable = 1
    )
        RAISERROR(N'[Reconcile] Cot dbo.QuestionBank.OptionC co cau truc khong tuong thich.', 16, 1);

    EXEC sys.sp_executesql N'
        SELECT @cnt = COUNT(*) FROM dbo.QuestionBank WHERE [OptionC] IS NOT NULL AND DATALENGTH([OptionC]) / 2 > 500;
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.QuestionBank.OptionC co %d dong vuot qua 500 ky tu.'', 16, 1, @cnt);
    ', N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    ALTER TABLE dbo.QuestionBank ALTER COLUMN [OptionC] NVARCHAR(500) NULL;
END;

-- QuestionBank.OptionD: NVARCHAR(500) NULL
IF NOT EXISTS (
    SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.QuestionBank') AND c.name = N'OptionD'
      AND TYPE_NAME(c.user_type_id) = N'nvarchar' AND c.max_length = 1000 AND c.is_nullable = 1
)
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.QuestionBank') AND c.name = N'OptionD'
          AND TYPE_NAME(c.user_type_id) = N'nvarchar' AND c.max_length = -1 AND c.is_nullable = 1
    )
        RAISERROR(N'[Reconcile] Cot dbo.QuestionBank.OptionD co cau truc khong tuong thich.', 16, 1);

    EXEC sys.sp_executesql N'
        SELECT @cnt = COUNT(*) FROM dbo.QuestionBank WHERE [OptionD] IS NOT NULL AND DATALENGTH([OptionD]) / 2 > 500;
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.QuestionBank.OptionD co %d dong vuot qua 500 ky tu.'', 16, 1, @cnt);
    ', N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    ALTER TABLE dbo.QuestionBank ALTER COLUMN [OptionD] NVARCHAR(500) NULL;
END;

-- QuestionBank.CorrectOption: CHAR(1) NOT NULL
IF NOT EXISTS (
    SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.QuestionBank') AND c.name = N'CorrectOption'
      AND TYPE_NAME(c.user_type_id) = N'char' AND c.max_length = 1 AND c.is_nullable = 0
)
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.QuestionBank') AND c.name = N'CorrectOption'
          AND TYPE_NAME(c.user_type_id) = N'nvarchar' AND c.max_length = -1 AND c.is_nullable = 0
    )
        RAISERROR(N'[Reconcile] Cot dbo.QuestionBank.CorrectOption co cau truc khong tuong thich.', 16, 1);

    SET @Sql = N'
        SELECT @cnt = COUNT(*) FROM dbo.QuestionBank
        WHERE DATALENGTH(CAST([CorrectOption] COLLATE ' + @TargetCollation + N' AS VARCHAR(MAX))) > 1;
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.QuestionBank.CorrectOption co %d dong vuot qua 1 byte khi chuyen sang CHAR(1).'', 16, 1, @cnt);

        SELECT @cnt = COUNT(*) FROM dbo.QuestionBank
        WHERE CONVERT(VARBINARY(MAX), CAST(CAST([CorrectOption] COLLATE ' + @TargetCollation + N' AS VARCHAR(MAX)) AS NVARCHAR(MAX)))
              <> CONVERT(VARBINARY(MAX), [CorrectOption]);
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.QuestionBank.CorrectOption co %d dong chua ky tu Unicode khong bao toan duoc.'', 16, 1, @cnt);
    ';
    EXEC sys.sp_executesql @Sql, N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    ALTER TABLE dbo.QuestionBank ALTER COLUMN [CorrectOption] CHAR(1) NOT NULL;
END;

-- QuestionBank.ImageUrl: NVARCHAR(500) NULL
IF NOT EXISTS (
    SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.QuestionBank') AND c.name = N'ImageUrl'
      AND TYPE_NAME(c.user_type_id) = N'nvarchar' AND c.max_length = 1000 AND c.is_nullable = 1
)
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.QuestionBank') AND c.name = N'ImageUrl'
          AND TYPE_NAME(c.user_type_id) = N'nvarchar' AND c.max_length = -1 AND c.is_nullable = 1
    )
        RAISERROR(N'[Reconcile] Cot dbo.QuestionBank.ImageUrl co cau truc khong tuong thich.', 16, 1);

    EXEC sys.sp_executesql N'
        SELECT @cnt = COUNT(*) FROM dbo.QuestionBank WHERE [ImageUrl] IS NOT NULL AND DATALENGTH([ImageUrl]) / 2 > 500;
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.QuestionBank.ImageUrl co %d dong vuot qua 500 ky tu.'', 16, 1, @cnt);
    ', N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    ALTER TABLE dbo.QuestionBank ALTER COLUMN [ImageUrl] NVARCHAR(500) NULL;
END;

-- QuestionBank.ScorePerQuestion: FLOAT NOT NULL DEFAULT ((1.0))
IF NOT EXISTS (
    SELECT 1 FROM sys.columns c
    JOIN sys.default_constraints dc ON c.default_object_id = dc.object_id
    WHERE c.object_id = OBJECT_ID(N'dbo.QuestionBank') AND c.name = N'ScorePerQuestion'
      AND TYPE_NAME(c.user_type_id) = N'float' AND c.is_nullable = 0
      AND REPLACE(REPLACE(REPLACE(dc.definition, N' ', N''), N'(', N''), N')', N'') IN (N'1.0', N'1', N'1.')
)
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.QuestionBank') AND c.name = N'ScorePerQuestion'
          AND TYPE_NAME(c.user_type_id) = N'float' AND c.is_nullable = 0 AND c.default_object_id = 0
    )
        RAISERROR(N'[Reconcile] Cot dbo.QuestionBank.ScorePerQuestion sai cau truc hoac sai default.', 16, 1);

    ALTER TABLE dbo.QuestionBank ADD CONSTRAINT [DF_QuestionBank_ScorePerQuestion] DEFAULT ((1.0)) FOR [ScorePerQuestion];
END;

-- QuestionBank.IsActive: BIT NOT NULL DEFAULT ((1))
IF NOT EXISTS (
    SELECT 1 FROM sys.columns c
    JOIN sys.default_constraints dc ON c.default_object_id = dc.object_id
    WHERE c.object_id = OBJECT_ID(N'dbo.QuestionBank') AND c.name = N'IsActive'
      AND TYPE_NAME(c.user_type_id) = N'bit' AND c.is_nullable = 0
      AND REPLACE(REPLACE(REPLACE(dc.definition, N' ', N''), N'(', N''), N')', N'') = N'1'
)
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.QuestionBank') AND c.name = N'IsActive'
          AND TYPE_NAME(c.user_type_id) = N'bit' AND c.is_nullable = 0 AND c.default_object_id = 0
    )
        RAISERROR(N'[Reconcile] Cot dbo.QuestionBank.IsActive sai cau truc hoac sai default.', 16, 1);

    ALTER TABLE dbo.QuestionBank ADD CONSTRAINT [DF_QuestionBank_IsActive] DEFAULT ((1)) FOR [IsActive];
END;

-- QuestionBank.CreatedAt: DATETIME NOT NULL DEFAULT (getdate())
IF NOT EXISTS (
    SELECT 1 FROM sys.columns c
    JOIN sys.default_constraints dc ON c.default_object_id = dc.object_id
    WHERE c.object_id = OBJECT_ID(N'dbo.QuestionBank') AND c.name = N'CreatedAt'
      AND TYPE_NAME(c.user_type_id) = N'datetime' AND c.is_nullable = 0
      AND LOWER(REPLACE(dc.definition, N' ', N'')) IN (N'(getdate())', N'getdate()')
)
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.QuestionBank') AND c.name = N'CreatedAt'
          AND TYPE_NAME(c.user_type_id) IN (N'datetime', N'datetime2') AND c.is_nullable = 0 AND c.default_object_id = 0
    )
        RAISERROR(N'[Reconcile] Cot dbo.QuestionBank.CreatedAt sai cau truc hoac sai default.', 16, 1);

    EXEC sys.sp_executesql N'
        SELECT @cnt = COUNT(*) FROM dbo.QuestionBank WHERE [CreatedAt] < ''1753-01-01'';
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.QuestionBank.CreatedAt co %d dong nam ngoai pham vi DATETIME.'', 16, 1, @cnt);
    ', N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    ALTER TABLE dbo.QuestionBank ALTER COLUMN [CreatedAt] DATETIME NOT NULL;
    ALTER TABLE dbo.QuestionBank ADD CONSTRAINT [DF_QuestionBank_CreatedAt] DEFAULT (GETDATE()) FOR [CreatedAt];
END;

-- QuestionBank PK, Checks, Index
IF NOT EXISTS (
    SELECT 1 FROM sys.key_constraints kc
    JOIN sys.indexes i ON kc.parent_object_id = i.object_id AND kc.unique_index_id = i.index_id
    WHERE kc.parent_object_id = OBJECT_ID(N'dbo.QuestionBank') AND kc.type = 'PK' AND i.is_disabled = 0
      AND (SELECT STRING_AGG(col.name, N',') WITHIN GROUP (ORDER BY ic.key_ordinal) FROM sys.index_columns ic JOIN sys.columns col ON ic.object_id = col.object_id AND ic.column_id = col.column_id WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0) = N'QuestionId'
)
    RAISERROR(N'[Reconcile] dbo.QuestionBank thieu hoac sai Primary Key tren QuestionId.', 16, 1);

IF NOT EXISTS (
    SELECT 1 FROM sys.check_constraints cc
    WHERE cc.parent_object_id = OBJECT_ID(N'dbo.QuestionBank') AND cc.is_disabled = 0 AND cc.is_not_trusted = 0
      AND cc.definition LIKE N'%Level%'
      AND cc.definition LIKE N'%Cao c%' AND cc.definition LIKE N'%Trung c%' AND cc.definition LIKE N'%S_ c%'
)
BEGIN
    EXEC sys.sp_executesql N'
        SELECT @cnt = COUNT(*) FROM dbo.QuestionBank WHERE [Level] NOT IN (N''Cao cấp'', N''Trung cấp'', N''Sơ cấp'');
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.QuestionBank co %d dong vi pham CK_QuestionBank_Level.'', 16, 1, @cnt);
    ', N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    ALTER TABLE dbo.QuestionBank WITH CHECK ADD CONSTRAINT [CK_QuestionBank_Level] CHECK ([Level]=N'Cao cấp' OR [Level]=N'Trung cấp' OR [Level]=N'Sơ cấp');
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.check_constraints cc
    WHERE cc.parent_object_id = OBJECT_ID(N'dbo.QuestionBank') AND cc.is_disabled = 0 AND cc.is_not_trusted = 0
      AND REPLACE(REPLACE(REPLACE(cc.definition, N' ', N''), N'(', N''), N')', N'') IN (
          N'[CorrectOption]=''D''OR[CorrectOption]=''C''OR[CorrectOption]=''B''OR[CorrectOption]=''A''',
          N'[CorrectOption]=''A''OR[CorrectOption]=''B''OR[CorrectOption]=''C''OR[CorrectOption]=''D'''
      )
)
BEGIN
    EXEC sys.sp_executesql N'
        SELECT @cnt = COUNT(*) FROM dbo.QuestionBank WHERE [CorrectOption] NOT IN (''A'', ''B'', ''C'', ''D'');
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.QuestionBank co %d dong vi pham CK_QuestionBank_CorrectOption.'', 16, 1, @cnt);
    ', N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    ALTER TABLE dbo.QuestionBank WITH CHECK ADD CONSTRAINT [CK_QuestionBank_CorrectOption] CHECK ([CorrectOption]='D' OR [CorrectOption]='C' OR [CorrectOption]='B' OR [CorrectOption]='A');
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes i
    WHERE i.object_id = OBJECT_ID(N'dbo.QuestionBank') AND i.is_disabled = 0
      AND (SELECT STRING_AGG(col.name, N',') WITHIN GROUP (ORDER BY ic.key_ordinal) FROM sys.index_columns ic JOIN sys.columns col ON ic.object_id = col.object_id AND ic.column_id = col.column_id WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0) = N'Category,Level'
)
BEGIN
    CREATE NONCLUSTERED INDEX [IX_QuestionBank_Category_Level] ON dbo.QuestionBank ([Category] ASC, [Level] ASC);
END;

-- ============================ 3. dbo.Exams ==================================
IF NOT EXISTS (
    SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.Exams') AND c.name = N'ExamId'
      AND TYPE_NAME(c.user_type_id) = N'int' AND c.is_nullable = 0 AND c.is_identity = 1
)
    RAISERROR(N'[Reconcile] Cot dbo.Exams.ExamId sai cau truc.', 16, 1);

-- Exams.Title: NVARCHAR(255) NOT NULL
IF NOT EXISTS (
    SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.Exams') AND c.name = N'Title'
      AND TYPE_NAME(c.user_type_id) = N'nvarchar' AND c.max_length = 510 AND c.is_nullable = 0
)
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.Exams') AND c.name = N'Title'
          AND TYPE_NAME(c.user_type_id) = N'nvarchar' AND c.max_length = -1
    )
        RAISERROR(N'[Reconcile] Cot dbo.Exams.Title co cau truc khong tuong thich.', 16, 1);

    EXEC sys.sp_executesql N'
        SELECT @cnt = COUNT(*) FROM dbo.Exams WHERE [Title] IS NULL;
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.Exams.Title co %d dong NULL, khong the chuyen sang NOT NULL.'', 16, 1, @cnt);

        SELECT @cnt = COUNT(*) FROM dbo.Exams WHERE DATALENGTH([Title]) / 2 > 255;
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.Exams.Title co %d dong vuot qua 255 ky tu.'', 16, 1, @cnt);
    ', N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    ALTER TABLE dbo.Exams ALTER COLUMN [Title] NVARCHAR(255) NOT NULL;
END;

-- Exams.Category: NVARCHAR(50) NULL
IF NOT EXISTS (
    SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.Exams') AND c.name = N'Category'
      AND TYPE_NAME(c.user_type_id) = N'nvarchar' AND c.max_length = 100 AND c.is_nullable = 1
)
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.Exams') AND c.name = N'Category'
          AND TYPE_NAME(c.user_type_id) = N'nvarchar' AND c.max_length = -1 AND c.is_nullable = 1
    )
        RAISERROR(N'[Reconcile] Cot dbo.Exams.Category co cau truc khong tuong thich.', 16, 1);

    EXEC sys.sp_executesql N'
        SELECT @cnt = COUNT(*) FROM dbo.Exams WHERE [Category] IS NOT NULL AND DATALENGTH([Category]) / 2 > 50;
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.Exams.Category co %d dong vuot qua 50 ky tu.'', 16, 1, @cnt);
    ', N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    ALTER TABLE dbo.Exams ALTER COLUMN [Category] NVARCHAR(50) NULL;
END;

-- Exams.Level: NVARCHAR(20) NULL
IF NOT EXISTS (
    SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.Exams') AND c.name = N'Level'
      AND TYPE_NAME(c.user_type_id) = N'nvarchar' AND c.max_length = 40 AND c.is_nullable = 1
)
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.Exams') AND c.name = N'Level'
          AND TYPE_NAME(c.user_type_id) = N'nvarchar' AND c.max_length = -1 AND c.is_nullable = 1
    )
        RAISERROR(N'[Reconcile] Cot dbo.Exams.Level co cau truc khong tuong thich.', 16, 1);

    EXEC sys.sp_executesql N'
        SELECT @cnt = COUNT(*) FROM dbo.Exams WHERE [Level] IS NOT NULL AND DATALENGTH([Level]) / 2 > 20;
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.Exams.Level co %d dong vuot qua 20 ky tu.'', 16, 1, @cnt);
    ', N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    ALTER TABLE dbo.Exams ALTER COLUMN [Level] NVARCHAR(20) NULL;
END;

-- Exams.TimeLimit: INT NOT NULL
IF NOT EXISTS (
    SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.Exams') AND c.name = N'TimeLimit'
      AND TYPE_NAME(c.user_type_id) = N'int' AND c.is_nullable = 0
)
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.Exams') AND c.name = N'TimeLimit'
          AND TYPE_NAME(c.user_type_id) = N'int'
    )
        RAISERROR(N'[Reconcile] Cot dbo.Exams.TimeLimit co cau truc khong tuong thich.', 16, 1);

    EXEC sys.sp_executesql N'
        SELECT @cnt = COUNT(*) FROM dbo.Exams WHERE [TimeLimit] IS NULL;
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.Exams.TimeLimit co %d dong NULL, khong the chuyen sang NOT NULL.'', 16, 1, @cnt);
    ', N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    ALTER TABLE dbo.Exams ALTER COLUMN [TimeLimit] INT NOT NULL;
END;

-- Exams.TotalScore: FLOAT NOT NULL
IF NOT EXISTS (
    SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.Exams') AND c.name = N'TotalScore'
      AND TYPE_NAME(c.user_type_id) = N'float' AND c.is_nullable = 0
)
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.Exams') AND c.name = N'TotalScore'
          AND TYPE_NAME(c.user_type_id) = N'float'
    )
        RAISERROR(N'[Reconcile] Cot dbo.Exams.TotalScore co cau truc khong tuong thich.', 16, 1);

    EXEC sys.sp_executesql N'
        SELECT @cnt = COUNT(*) FROM dbo.Exams WHERE [TotalScore] IS NULL;
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.Exams.TotalScore co %d dong NULL, khong the chuyen sang NOT NULL.'', 16, 1, @cnt);
    ', N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    ALTER TABLE dbo.Exams ALTER COLUMN [TotalScore] FLOAT NOT NULL;
END;

-- Exams.Status: VARCHAR(20) NOT NULL DEFAULT ('Draft')
IF NOT EXISTS (
    SELECT 1 FROM sys.columns c
    JOIN sys.default_constraints dc ON c.default_object_id = dc.object_id
    WHERE c.object_id = OBJECT_ID(N'dbo.Exams') AND c.name = N'Status'
      AND TYPE_NAME(c.user_type_id) = N'varchar' AND c.max_length = 20 AND c.is_nullable = 0
      AND REPLACE(REPLACE(dc.definition, N'(', N''), N')', N'') IN (N'''Draft''', N'N''Draft''')
)
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.Exams') AND c.name = N'Status'
          AND TYPE_NAME(c.user_type_id) = N'nvarchar' AND c.max_length = -1 AND c.default_object_id = 0
    )
        RAISERROR(N'[Reconcile] Cot dbo.Exams.Status co cau truc hoac default khong tuong thich.', 16, 1);

    SET @Sql = N'
        SELECT @cnt = COUNT(*) FROM dbo.Exams WHERE [Status] IS NULL;
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.Exams.Status co %d dong NULL.'', 16, 1, @cnt);

        SELECT @cnt = COUNT(*) FROM dbo.Exams
        WHERE DATALENGTH(CAST([Status] COLLATE ' + @TargetCollation + N' AS VARCHAR(MAX))) > 20;
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.Exams.Status co %d dong vuot qua 20 bytes.'', 16, 1, @cnt);

        SELECT @cnt = COUNT(*) FROM dbo.Exams
        WHERE CONVERT(VARBINARY(MAX), CAST(CAST([Status] COLLATE ' + @TargetCollation + N' AS VARCHAR(MAX)) AS NVARCHAR(MAX)))
              <> CONVERT(VARBINARY(MAX), [Status]);
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.Exams.Status co %d dong chua Unicode khong bao toan duoc.'', 16, 1, @cnt);
    ';
    EXEC sys.sp_executesql @Sql, N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    ALTER TABLE dbo.Exams ALTER COLUMN [Status] VARCHAR(20) NOT NULL;
    ALTER TABLE dbo.Exams ADD CONSTRAINT [DF_Exams_Status] DEFAULT ('Draft') FOR [Status];
END;

-- Exams.CreatedBy: VARCHAR(50) NOT NULL
IF NOT EXISTS (
    SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.Exams') AND c.name = N'CreatedBy'
      AND TYPE_NAME(c.user_type_id) = N'varchar' AND c.max_length = 50 AND c.is_nullable = 0
)
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.Exams') AND c.name = N'CreatedBy'
          AND TYPE_NAME(c.user_type_id) = N'nvarchar' AND c.max_length = -1
    )
        RAISERROR(N'[Reconcile] Cot dbo.Exams.CreatedBy co cau truc khong tuong thich.', 16, 1);

    SET @Sql = N'
        SELECT @cnt = COUNT(*) FROM dbo.Exams WHERE [CreatedBy] IS NULL;
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.Exams.CreatedBy co %d dong NULL.'', 16, 1, @cnt);

        SELECT @cnt = COUNT(*) FROM dbo.Exams
        WHERE DATALENGTH(CAST([CreatedBy] COLLATE ' + @TargetCollation + N' AS VARCHAR(MAX))) > 50;
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.Exams.CreatedBy co %d dong vuot qua 50 bytes.'', 16, 1, @cnt);

        SELECT @cnt = COUNT(*) FROM dbo.Exams
        WHERE CONVERT(VARBINARY(MAX), CAST(CAST([CreatedBy] COLLATE ' + @TargetCollation + N' AS VARCHAR(MAX)) AS NVARCHAR(MAX)))
              <> CONVERT(VARBINARY(MAX), [CreatedBy]);
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.Exams.CreatedBy co %d dong chua Unicode khong bao toan duoc.'', 16, 1, @cnt);
    ';
    EXEC sys.sp_executesql @Sql, N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    ALTER TABLE dbo.Exams ALTER COLUMN [CreatedBy] VARCHAR(50) NOT NULL;
END;

-- Exams.CreatedAt: DATETIME NOT NULL DEFAULT (getdate())
IF NOT EXISTS (
    SELECT 1 FROM sys.columns c
    JOIN sys.default_constraints dc ON c.default_object_id = dc.object_id
    WHERE c.object_id = OBJECT_ID(N'dbo.Exams') AND c.name = N'CreatedAt'
      AND TYPE_NAME(c.user_type_id) = N'datetime' AND c.is_nullable = 0
      AND LOWER(REPLACE(dc.definition, N' ', N'')) IN (N'(getdate())', N'getdate()')
)
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.Exams') AND c.name = N'CreatedAt'
          AND TYPE_NAME(c.user_type_id) IN (N'datetime', N'datetime2') AND c.default_object_id = 0
    )
        RAISERROR(N'[Reconcile] Cot dbo.Exams.CreatedAt co cau truc hoac default khong tuong thich.', 16, 1);

    EXEC sys.sp_executesql N'
        SELECT @cnt = COUNT(*) FROM dbo.Exams WHERE [CreatedAt] IS NULL;
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.Exams.CreatedAt co %d dong NULL.'', 16, 1, @cnt);

        SELECT @cnt = COUNT(*) FROM dbo.Exams WHERE [CreatedAt] < ''1753-01-01'';
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.Exams.CreatedAt co %d dong nam ngoai pham vi DATETIME.'', 16, 1, @cnt);
    ', N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    ALTER TABLE dbo.Exams ALTER COLUMN [CreatedAt] DATETIME NOT NULL;
    ALTER TABLE dbo.Exams ADD CONSTRAINT [DF_Exams_CreatedAt] DEFAULT (GETDATE()) FOR [CreatedAt];
END;

-- Exams.ApprovedAt: DATETIME NULL
IF NOT EXISTS (
    SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.Exams') AND c.name = N'ApprovedAt'
      AND TYPE_NAME(c.user_type_id) = N'datetime' AND c.is_nullable = 1
)
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.Exams') AND c.name = N'ApprovedAt'
          AND TYPE_NAME(c.user_type_id) IN (N'datetime', N'datetime2') AND c.is_nullable = 1
    )
        RAISERROR(N'[Reconcile] Cot dbo.Exams.ApprovedAt co cau truc khong tuong thich.', 16, 1);

    EXEC sys.sp_executesql N'
        SELECT @cnt = COUNT(*) FROM dbo.Exams WHERE [ApprovedAt] IS NOT NULL AND [ApprovedAt] < ''1753-01-01'';
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.Exams.ApprovedAt co %d dong nam ngoai pham vi DATETIME.'', 16, 1, @cnt);
    ', N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    ALTER TABLE dbo.Exams ALTER COLUMN [ApprovedAt] DATETIME NULL;
END;

-- Exams PK, FK ApprovedBy -> Users, Check CK_Exams_Status, Index IX_Exams_Status
IF NOT EXISTS (
    SELECT 1 FROM sys.key_constraints kc
    JOIN sys.indexes i ON kc.parent_object_id = i.object_id AND kc.unique_index_id = i.index_id
    WHERE kc.parent_object_id = OBJECT_ID(N'dbo.Exams') AND kc.type = 'PK' AND i.is_disabled = 0
      AND (SELECT STRING_AGG(col.name, N',') WITHIN GROUP (ORDER BY ic.key_ordinal) FROM sys.index_columns ic JOIN sys.columns col ON ic.object_id = col.object_id AND ic.column_id = col.column_id WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0) = N'ExamId'
)
    RAISERROR(N'[Reconcile] dbo.Exams thieu hoac sai Primary Key tren ExamId.', 16, 1);

IF NOT EXISTS (
    SELECT 1 FROM sys.foreign_keys fk
    JOIN sys.foreign_key_columns fkc ON fk.object_id = fkc.constraint_object_id
    JOIN sys.columns pc ON fkc.parent_object_id = pc.object_id AND fkc.parent_column_id = pc.column_id
    JOIN sys.columns rc ON fkc.referenced_object_id = rc.object_id AND fkc.referenced_column_id = rc.column_id
    WHERE fk.parent_object_id = OBJECT_ID(N'dbo.Exams') AND fk.referenced_object_id = OBJECT_ID(N'dbo.Users')
      AND fk.delete_referential_action = 0 AND fk.is_disabled = 0 AND fk.is_not_trusted = 0
      AND pc.name = N'ApprovedBy' AND rc.name = N'UserId'
      AND (SELECT COUNT(*) FROM sys.foreign_key_columns fkc2 WHERE fkc2.constraint_object_id = fk.object_id) = 1
)
BEGIN
    EXEC sys.sp_executesql N'
        SELECT @cnt = COUNT(*) FROM dbo.Exams e LEFT JOIN dbo.Users u ON e.ApprovedBy = u.UserId
        WHERE e.ApprovedBy IS NOT NULL AND u.UserId IS NULL;
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.Exams co %d ban ghi ApprovedBy mo coi.'', 16, 1, @cnt);
    ', N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    ALTER TABLE dbo.Exams WITH CHECK ADD CONSTRAINT [FK_Exams_Users_ApprovedBy]
        FOREIGN KEY ([ApprovedBy]) REFERENCES dbo.Users([UserId]) ON DELETE NO ACTION;
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.check_constraints cc
    WHERE cc.parent_object_id = OBJECT_ID(N'dbo.Exams') AND cc.is_disabled = 0 AND cc.is_not_trusted = 0
      AND REPLACE(REPLACE(REPLACE(cc.definition, N' ', N''), N'(', N''), N')', N'') IN (
          N'[Status]=''Archived''OR[Status]=''Published''OR[Status]=''Draft''',
          N'[Status]=''Draft''OR[Status]=''Published''OR[Status]=''Archived'''
      )
)
BEGIN
    EXEC sys.sp_executesql N'
        SELECT @cnt = COUNT(*) FROM dbo.Exams WHERE [Status] NOT IN (''Archived'', ''Published'', ''Draft'');
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.Exams co %d dong vi pham CK_Exams_Status.'', 16, 1, @cnt);
    ', N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    ALTER TABLE dbo.Exams WITH CHECK ADD CONSTRAINT [CK_Exams_Status] CHECK ([Status]='Archived' OR [Status]='Published' OR [Status]='Draft');
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes i
    WHERE i.object_id = OBJECT_ID(N'dbo.Exams') AND i.is_disabled = 0
      AND (SELECT STRING_AGG(col.name, N',') WITHIN GROUP (ORDER BY ic.key_ordinal) FROM sys.index_columns ic JOIN sys.columns col ON ic.object_id = col.object_id AND ic.column_id = col.column_id WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0) = N'Status'
)
BEGIN
    CREATE NONCLUSTERED INDEX [IX_Exams_Status] ON dbo.Exams ([Status] ASC);
END;

-- ======================= 4. dbo.ExamQuestions ===============================
-- ExamQuestions.OrderIndex: INT NOT NULL DEFAULT ((0))
IF NOT EXISTS (
    SELECT 1 FROM sys.columns c
    JOIN sys.default_constraints dc ON c.default_object_id = dc.object_id
    WHERE c.object_id = OBJECT_ID(N'dbo.ExamQuestions') AND c.name = N'OrderIndex'
      AND TYPE_NAME(c.user_type_id) = N'int' AND c.is_nullable = 0
      AND REPLACE(REPLACE(REPLACE(dc.definition, N' ', N''), N'(', N''), N')', N'') = N'0'
)
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.ExamQuestions') AND c.name = N'OrderIndex'
          AND TYPE_NAME(c.user_type_id) = N'int' AND c.default_object_id = 0
    )
        RAISERROR(N'[Reconcile] Cot dbo.ExamQuestions.OrderIndex co cau truc hoac default khong tuong thich.', 16, 1);

    EXEC sys.sp_executesql N'
        SELECT @cnt = COUNT(*) FROM dbo.ExamQuestions WHERE [OrderIndex] IS NULL;
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.ExamQuestions.OrderIndex co %d dong NULL.'', 16, 1, @cnt);
    ', N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    ALTER TABLE dbo.ExamQuestions ALTER COLUMN [OrderIndex] INT NOT NULL;
    ALTER TABLE dbo.ExamQuestions ADD CONSTRAINT [DF_ExamQuestions_OrderIndex] DEFAULT ((0)) FOR [OrderIndex];
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.key_constraints kc
    JOIN sys.indexes i ON kc.parent_object_id = i.object_id AND kc.unique_index_id = i.index_id
    WHERE kc.parent_object_id = OBJECT_ID(N'dbo.ExamQuestions') AND kc.type = 'PK' AND i.is_disabled = 0
      AND (SELECT STRING_AGG(col.name, N',') WITHIN GROUP (ORDER BY ic.key_ordinal) FROM sys.index_columns ic JOIN sys.columns col ON ic.object_id = col.object_id AND ic.column_id = col.column_id WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0) = N'ExamId,QuestionId'
)
    RAISERROR(N'[Reconcile] dbo.ExamQuestions thieu hoac sai Primary Key (ExamId, QuestionId).', 16, 1);

IF NOT EXISTS (
    SELECT 1 FROM sys.foreign_keys fk
    JOIN sys.foreign_key_columns fkc ON fk.object_id = fkc.constraint_object_id
    JOIN sys.columns pc ON fkc.parent_object_id = pc.object_id AND fkc.parent_column_id = pc.column_id
    JOIN sys.columns rc ON fkc.referenced_object_id = rc.object_id AND fkc.referenced_column_id = rc.column_id
    WHERE fk.parent_object_id = OBJECT_ID(N'dbo.ExamQuestions') AND fk.referenced_object_id = OBJECT_ID(N'dbo.Exams')
      AND fk.delete_referential_action = 1 AND fk.is_disabled = 0 AND fk.is_not_trusted = 0
      AND pc.name = N'ExamId' AND rc.name = N'ExamId'
      AND (SELECT COUNT(*) FROM sys.foreign_key_columns fkc2 WHERE fkc2.constraint_object_id = fk.object_id) = 1
)
BEGIN
    EXEC sys.sp_executesql N'
        SELECT @cnt = COUNT(*) FROM dbo.ExamQuestions eq LEFT JOIN dbo.Exams e ON eq.ExamId = e.ExamId WHERE e.ExamId IS NULL;
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.ExamQuestions co %d ban ghi ExamId mo coi.'', 16, 1, @cnt);
    ', N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    ALTER TABLE dbo.ExamQuestions WITH CHECK ADD CONSTRAINT [FK_ExamQuestions_Exams_ExamId]
        FOREIGN KEY ([ExamId]) REFERENCES dbo.Exams([ExamId]) ON DELETE CASCADE;
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.foreign_keys fk
    JOIN sys.foreign_key_columns fkc ON fk.object_id = fkc.constraint_object_id
    JOIN sys.columns pc ON fkc.parent_object_id = pc.object_id AND fkc.parent_column_id = pc.column_id
    JOIN sys.columns rc ON fkc.referenced_object_id = rc.object_id AND fkc.referenced_column_id = rc.column_id
    WHERE fk.parent_object_id = OBJECT_ID(N'dbo.ExamQuestions') AND fk.referenced_object_id = OBJECT_ID(N'dbo.QuestionBank')
      AND fk.delete_referential_action = 0 AND fk.is_disabled = 0 AND fk.is_not_trusted = 0
      AND pc.name = N'QuestionId' AND rc.name = N'QuestionId'
      AND (SELECT COUNT(*) FROM sys.foreign_key_columns fkc2 WHERE fkc2.constraint_object_id = fk.object_id) = 1
)
BEGIN
    EXEC sys.sp_executesql N'
        SELECT @cnt = COUNT(*) FROM dbo.ExamQuestions eq LEFT JOIN dbo.QuestionBank q ON eq.QuestionId = q.QuestionId WHERE q.QuestionId IS NULL;
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.ExamQuestions co %d ban ghi QuestionId mo coi.'', 16, 1, @cnt);
    ', N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    ALTER TABLE dbo.ExamQuestions WITH CHECK ADD CONSTRAINT [FK_ExamQuestions_QuestionBank_QuestionId]
        FOREIGN KEY ([QuestionId]) REFERENCES dbo.QuestionBank([QuestionId]) ON DELETE NO ACTION;
END;

-- ======================== 5. dbo.ExamResults ================================
IF NOT EXISTS (
    SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.ExamResults') AND c.name = N'ResultId'
      AND TYPE_NAME(c.user_type_id) = N'int' AND c.is_nullable = 0 AND c.is_identity = 1
)
    RAISERROR(N'[Reconcile] Cot dbo.ExamResults.ResultId sai cau truc.', 16, 1);

-- ExamResults.StartTime: DATETIME NOT NULL DEFAULT (getdate())
IF NOT EXISTS (
    SELECT 1 FROM sys.columns c
    JOIN sys.default_constraints dc ON c.default_object_id = dc.object_id
    WHERE c.object_id = OBJECT_ID(N'dbo.ExamResults') AND c.name = N'StartTime'
      AND TYPE_NAME(c.user_type_id) = N'datetime' AND c.is_nullable = 0
      AND LOWER(REPLACE(dc.definition, N' ', N'')) IN (N'(getdate())', N'getdate()')
)
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.ExamResults') AND c.name = N'StartTime'
          AND TYPE_NAME(c.user_type_id) IN (N'datetime', N'datetime2') AND c.default_object_id = 0
    )
        RAISERROR(N'[Reconcile] Cot dbo.ExamResults.StartTime co cau truc hoac default khong tuong thich.', 16, 1);

    EXEC sys.sp_executesql N'
        SELECT @cnt = COUNT(*) FROM dbo.ExamResults WHERE [StartTime] IS NULL;
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.ExamResults.StartTime co %d dong NULL.'', 16, 1, @cnt);

        SELECT @cnt = COUNT(*) FROM dbo.ExamResults WHERE [StartTime] < ''1753-01-01'';
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.ExamResults.StartTime co %d dong nam ngoai pham vi DATETIME.'', 16, 1, @cnt);
    ', N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    ALTER TABLE dbo.ExamResults ALTER COLUMN [StartTime] DATETIME NOT NULL;
    ALTER TABLE dbo.ExamResults ADD CONSTRAINT [DF_ExamResults_StartTime] DEFAULT (GETDATE()) FOR [StartTime];
END;

-- ExamResults.SubmitTime: DATETIME NULL
IF NOT EXISTS (
    SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.ExamResults') AND c.name = N'SubmitTime'
      AND TYPE_NAME(c.user_type_id) = N'datetime' AND c.is_nullable = 1
)
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.ExamResults') AND c.name = N'SubmitTime'
          AND TYPE_NAME(c.user_type_id) IN (N'datetime', N'datetime2') AND c.is_nullable = 1
    )
        RAISERROR(N'[Reconcile] Cot dbo.ExamResults.SubmitTime co cau truc khong tuong thich.', 16, 1);

    EXEC sys.sp_executesql N'
        SELECT @cnt = COUNT(*) FROM dbo.ExamResults WHERE [SubmitTime] IS NOT NULL AND [SubmitTime] < ''1753-01-01'';
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.ExamResults.SubmitTime co %d dong nam ngoai pham vi DATETIME.'', 16, 1, @cnt);
    ', N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    ALTER TABLE dbo.ExamResults ALTER COLUMN [SubmitTime] DATETIME NULL;
END;

-- ExamResults.Status: VARCHAR(20) NOT NULL DEFAULT ('In_Progress')
IF NOT EXISTS (
    SELECT 1 FROM sys.columns c
    JOIN sys.default_constraints dc ON c.default_object_id = dc.object_id
    WHERE c.object_id = OBJECT_ID(N'dbo.ExamResults') AND c.name = N'Status'
      AND TYPE_NAME(c.user_type_id) = N'varchar' AND c.max_length = 20 AND c.is_nullable = 0
      AND REPLACE(REPLACE(dc.definition, N'(', N''), N')', N'') IN (N'''In_Progress''', N'N''In_Progress''')
)
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.ExamResults') AND c.name = N'Status'
          AND TYPE_NAME(c.user_type_id) = N'nvarchar' AND c.max_length = -1 AND c.default_object_id = 0
    )
        RAISERROR(N'[Reconcile] Cot dbo.ExamResults.Status co cau truc hoac default khong tuong thich.', 16, 1);

    SET @Sql = N'
        SELECT @cnt = COUNT(*) FROM dbo.ExamResults WHERE [Status] IS NULL;
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.ExamResults.Status co %d dong NULL.'', 16, 1, @cnt);

        SELECT @cnt = COUNT(*) FROM dbo.ExamResults
        WHERE DATALENGTH(CAST([Status] COLLATE ' + @TargetCollation + N' AS VARCHAR(MAX))) > 20;
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.ExamResults.Status co %d dong vuot qua 20 bytes.'', 16, 1, @cnt);

        SELECT @cnt = COUNT(*) FROM dbo.ExamResults
        WHERE CONVERT(VARBINARY(MAX), CAST(CAST([Status] COLLATE ' + @TargetCollation + N' AS VARCHAR(MAX)) AS NVARCHAR(MAX)))
              <> CONVERT(VARBINARY(MAX), [Status]);
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.ExamResults.Status co %d dong chua Unicode khong bao toan duoc.'', 16, 1, @cnt);
    ';
    EXEC sys.sp_executesql @Sql, N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    ALTER TABLE dbo.ExamResults ALTER COLUMN [Status] VARCHAR(20) NOT NULL;
    ALTER TABLE dbo.ExamResults ADD CONSTRAINT [DF_ExamResults_Status] DEFAULT ('In_Progress') FOR [Status];
END;

-- ExamResults PK, FKs, Check CK_ExamResults_Status, Indexes
IF NOT EXISTS (
    SELECT 1 FROM sys.key_constraints kc
    JOIN sys.indexes i ON kc.parent_object_id = i.object_id AND kc.unique_index_id = i.index_id
    WHERE kc.parent_object_id = OBJECT_ID(N'dbo.ExamResults') AND kc.type = 'PK' AND i.is_disabled = 0
      AND (SELECT STRING_AGG(col.name, N',') WITHIN GROUP (ORDER BY ic.key_ordinal) FROM sys.index_columns ic JOIN sys.columns col ON ic.object_id = col.object_id AND ic.column_id = col.column_id WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0) = N'ResultId'
)
    RAISERROR(N'[Reconcile] dbo.ExamResults thieu hoac sai Primary Key tren ResultId.', 16, 1);

IF NOT EXISTS (
    SELECT 1 FROM sys.foreign_keys fk
    JOIN sys.foreign_key_columns fkc ON fk.object_id = fkc.constraint_object_id
    JOIN sys.columns pc ON fkc.parent_object_id = pc.object_id AND fkc.parent_column_id = pc.column_id
    JOIN sys.columns rc ON fkc.referenced_object_id = rc.object_id AND fkc.referenced_column_id = rc.column_id
    WHERE fk.parent_object_id = OBJECT_ID(N'dbo.ExamResults') AND fk.referenced_object_id = OBJECT_ID(N'dbo.Exams')
      AND fk.delete_referential_action = 0 AND fk.is_disabled = 0 AND fk.is_not_trusted = 0
      AND pc.name = N'ExamId' AND rc.name = N'ExamId'
      AND (SELECT COUNT(*) FROM sys.foreign_key_columns fkc2 WHERE fkc2.constraint_object_id = fk.object_id) = 1
)
BEGIN
    EXEC sys.sp_executesql N'
        SELECT @cnt = COUNT(*) FROM dbo.ExamResults r LEFT JOIN dbo.Exams e ON r.ExamId = e.ExamId WHERE e.ExamId IS NULL;
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.ExamResults co %d ban ghi ExamId mo coi.'', 16, 1, @cnt);
    ', N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    ALTER TABLE dbo.ExamResults WITH CHECK ADD CONSTRAINT [FK_ExamResults_Exams_ExamId]
        FOREIGN KEY ([ExamId]) REFERENCES dbo.Exams([ExamId]) ON DELETE NO ACTION;
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.foreign_keys fk
    JOIN sys.foreign_key_columns fkc ON fk.object_id = fkc.constraint_object_id
    JOIN sys.columns pc ON fkc.parent_object_id = pc.object_id AND fkc.parent_column_id = pc.column_id
    JOIN sys.columns rc ON fkc.referenced_object_id = rc.object_id AND fkc.referenced_column_id = rc.column_id
    WHERE fk.parent_object_id = OBJECT_ID(N'dbo.ExamResults') AND fk.referenced_object_id = OBJECT_ID(N'dbo.Users')
      AND fk.delete_referential_action = 0 AND fk.is_disabled = 0 AND fk.is_not_trusted = 0
      AND pc.name = N'UserId' AND rc.name = N'UserId'
      AND (SELECT COUNT(*) FROM sys.foreign_key_columns fkc2 WHERE fkc2.constraint_object_id = fk.object_id) = 1
)
BEGIN
    EXEC sys.sp_executesql N'
        SELECT @cnt = COUNT(*) FROM dbo.ExamResults r LEFT JOIN dbo.Users u ON r.UserId = u.UserId WHERE u.UserId IS NULL;
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.ExamResults co %d ban ghi UserId mo coi.'', 16, 1, @cnt);
    ', N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    ALTER TABLE dbo.ExamResults WITH CHECK ADD CONSTRAINT [FK_ExamResults_Users_UserId]
        FOREIGN KEY ([UserId]) REFERENCES dbo.Users([UserId]) ON DELETE NO ACTION;
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.check_constraints cc
    WHERE cc.parent_object_id = OBJECT_ID(N'dbo.ExamResults') AND cc.is_disabled = 0 AND cc.is_not_trusted = 0
      AND REPLACE(REPLACE(REPLACE(cc.definition, N' ', N''), N'(', N''), N')', N'') IN (
          N'[Status]=''Expired''OR[Status]=''Submitted''OR[Status]=''In_Progress''',
          N'[Status]=''In_Progress''OR[Status]=''Submitted''OR[Status]=''Expired'''
      )
)
BEGIN
    EXEC sys.sp_executesql N'
        SELECT @cnt = COUNT(*) FROM dbo.ExamResults WHERE [Status] NOT IN (''Expired'', ''Submitted'', ''In_Progress'');
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.ExamResults co %d dong vi pham CK_ExamResults_Status.'', 16, 1, @cnt);
    ', N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    ALTER TABLE dbo.ExamResults WITH CHECK ADD CONSTRAINT [CK_ExamResults_Status] CHECK ([Status]='Expired' OR [Status]='Submitted' OR [Status]='In_Progress');
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes i
    WHERE i.object_id = OBJECT_ID(N'dbo.ExamResults') AND i.is_unique = 1 AND i.is_disabled = 0 AND i.has_filter = 0
      AND NOT EXISTS (SELECT 1 FROM sys.index_columns ic_inc WHERE ic_inc.object_id = i.object_id AND ic_inc.index_id = i.index_id AND ic_inc.is_included_column = 1)
      AND (SELECT STRING_AGG(col.name, N',') WITHIN GROUP (ORDER BY ic.key_ordinal) FROM sys.index_columns ic JOIN sys.columns col ON ic.object_id = col.object_id AND ic.column_id = col.column_id WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0) = N'UserId,ExamId'
)
BEGIN
    EXEC sys.sp_executesql N'
        SELECT @cnt = COUNT(*) FROM (SELECT [UserId], [ExamId] FROM dbo.ExamResults GROUP BY [UserId], [ExamId] HAVING COUNT(*) > 1) d;
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.ExamResults co %d cap (UserId, ExamId) bi trung, khong the tao UQ_OneAttempt.'', 16, 1, @cnt);
    ', N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    CREATE UNIQUE NONCLUSTERED INDEX [UQ_OneAttempt] ON dbo.ExamResults ([UserId] ASC, [ExamId] ASC);
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes i
    WHERE i.object_id = OBJECT_ID(N'dbo.ExamResults') AND i.is_unique = 0 AND i.is_disabled = 0
      AND (SELECT STRING_AGG(col.name, N',') WITHIN GROUP (ORDER BY ic.key_ordinal) FROM sys.index_columns ic JOIN sys.columns col ON ic.object_id = col.object_id AND ic.column_id = col.column_id WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0) = N'UserId,ExamId'
)
BEGIN
    CREATE NONCLUSTERED INDEX [IX_ExamResults_UserId_ExamId] ON dbo.ExamResults ([UserId] ASC, [ExamId] ASC);
END;

-- ======================== 6. dbo.UserAnswers ================================
IF NOT EXISTS (
    SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.UserAnswers') AND c.name = N'AnswerId'
      AND TYPE_NAME(c.user_type_id) = N'int' AND c.is_nullable = 0 AND c.is_identity = 1
)
    RAISERROR(N'[Reconcile] Cot dbo.UserAnswers.AnswerId sai cau truc.', 16, 1);

-- UserAnswers.SelectedOption: CHAR(1) NULL
IF NOT EXISTS (
    SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.UserAnswers') AND c.name = N'SelectedOption'
      AND TYPE_NAME(c.user_type_id) = N'char' AND c.max_length = 1 AND c.is_nullable = 1
)
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.UserAnswers') AND c.name = N'SelectedOption'
          AND TYPE_NAME(c.user_type_id) = N'nvarchar' AND c.max_length = -1 AND c.is_nullable = 1
    )
        RAISERROR(N'[Reconcile] Cot dbo.UserAnswers.SelectedOption co cau truc khong tuong thich.', 16, 1);

    SET @Sql = N'
        SELECT @cnt = COUNT(*) FROM dbo.UserAnswers
        WHERE [SelectedOption] IS NOT NULL
          AND DATALENGTH(CAST([SelectedOption] COLLATE ' + @TargetCollation + N' AS VARCHAR(MAX))) > 1;
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.UserAnswers.SelectedOption co %d dong vuot qua 1 byte khi chuyen sang CHAR(1).'', 16, 1, @cnt);

        SELECT @cnt = COUNT(*) FROM dbo.UserAnswers
        WHERE [SelectedOption] IS NOT NULL
          AND CONVERT(VARBINARY(MAX), CAST(CAST([SelectedOption] COLLATE ' + @TargetCollation + N' AS VARCHAR(MAX)) AS NVARCHAR(MAX)))
              <> CONVERT(VARBINARY(MAX), [SelectedOption]);
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.UserAnswers.SelectedOption co %d dong chua Unicode khong bao toan duoc.'', 16, 1, @cnt);
    ';
    EXEC sys.sp_executesql @Sql, N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    ALTER TABLE dbo.UserAnswers ALTER COLUMN [SelectedOption] CHAR(1) NULL;
END;

-- UserAnswers.IsCorrect: BIT NOT NULL DEFAULT ((0))
IF NOT EXISTS (
    SELECT 1 FROM sys.columns c
    JOIN sys.default_constraints dc ON c.default_object_id = dc.object_id
    WHERE c.object_id = OBJECT_ID(N'dbo.UserAnswers') AND c.name = N'IsCorrect'
      AND TYPE_NAME(c.user_type_id) = N'bit' AND c.is_nullable = 0
      AND REPLACE(REPLACE(REPLACE(dc.definition, N' ', N''), N'(', N''), N')', N'') = N'0'
)
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.UserAnswers') AND c.name = N'IsCorrect'
          AND TYPE_NAME(c.user_type_id) = N'bit' AND c.default_object_id = 0
    )
        RAISERROR(N'[Reconcile] Cot dbo.UserAnswers.IsCorrect co cau truc hoac default khong tuong thich.', 16, 1);

    EXEC sys.sp_executesql N'
        SELECT @cnt = COUNT(*) FROM dbo.UserAnswers WHERE [IsCorrect] IS NULL;
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.UserAnswers.IsCorrect co %d dong NULL.'', 16, 1, @cnt);
    ', N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    ALTER TABLE dbo.UserAnswers ALTER COLUMN [IsCorrect] BIT NOT NULL;
    ALTER TABLE dbo.UserAnswers ADD CONSTRAINT [DF_UserAnswers_IsCorrect] DEFAULT ((0)) FOR [IsCorrect];
END;

-- UserAnswers.AnsweredAt: DATETIME NULL
IF NOT EXISTS (
    SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.UserAnswers') AND c.name = N'AnsweredAt'
      AND TYPE_NAME(c.user_type_id) = N'datetime' AND c.is_nullable = 1
)
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.UserAnswers') AND c.name = N'AnsweredAt'
          AND TYPE_NAME(c.user_type_id) IN (N'datetime', N'datetime2') AND c.is_nullable = 1
    )
        RAISERROR(N'[Reconcile] Cot dbo.UserAnswers.AnsweredAt co cau truc khong tuong thich.', 16, 1);

    EXEC sys.sp_executesql N'
        SELECT @cnt = COUNT(*) FROM dbo.UserAnswers WHERE [AnsweredAt] IS NOT NULL AND [AnsweredAt] < ''1753-01-01'';
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.UserAnswers.AnsweredAt co %d dong nam ngoai pham vi DATETIME.'', 16, 1, @cnt);
    ', N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    ALTER TABLE dbo.UserAnswers ALTER COLUMN [AnsweredAt] DATETIME NULL;
END;

-- UserAnswers PK (ResultId, QuestionId)
IF NOT EXISTS (
    SELECT 1 FROM sys.key_constraints kc
    JOIN sys.indexes i ON kc.parent_object_id = i.object_id AND kc.unique_index_id = i.index_id
    WHERE kc.parent_object_id = OBJECT_ID(N'dbo.UserAnswers') AND kc.type = 'PK' AND i.is_disabled = 0
      AND (SELECT STRING_AGG(col.name, N',') WITHIN GROUP (ORDER BY ic.key_ordinal) FROM sys.index_columns ic JOIN sys.columns col ON ic.object_id = col.object_id AND ic.column_id = col.column_id WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0) = N'ResultId,QuestionId'
)
BEGIN
    DECLARE @OldUaPkName SYSNAME = NULL;
    DECLARE @OldUaPkCols NVARCHAR(200) = NULL;
    SELECT TOP (1)
        @OldUaPkName = kc.name,
        @OldUaPkCols = (SELECT STRING_AGG(col.name, N',') WITHIN GROUP (ORDER BY ic.key_ordinal) FROM sys.index_columns ic JOIN sys.columns col ON ic.object_id = col.object_id AND ic.column_id = col.column_id WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0)
    FROM sys.key_constraints kc
    JOIN sys.indexes i ON kc.parent_object_id = i.object_id AND kc.unique_index_id = i.index_id
    WHERE kc.parent_object_id = OBJECT_ID(N'dbo.UserAnswers') AND kc.type = 'PK';

    IF @OldUaPkName IS NOT NULL AND @OldUaPkCols <> N'AnswerId'
        RAISERROR(N'[Reconcile] PK hien tai cua dbo.UserAnswers khong phai AnswerId va khong phai (ResultId, QuestionId).', 16, 1);

    EXEC sys.sp_executesql N'
        SELECT @cnt = COUNT(*) FROM (SELECT [ResultId], [QuestionId] FROM dbo.UserAnswers GROUP BY [ResultId], [QuestionId] HAVING COUNT(*) > 1) d;
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.UserAnswers co %d cap (ResultId, QuestionId) bi trung, khong the tao PK_UserAnswers.'', 16, 1, @cnt);
    ', N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    IF @OldUaPkName IS NOT NULL
    BEGIN
        SET @DropSql = N'ALTER TABLE dbo.UserAnswers DROP CONSTRAINT ' + QUOTENAME(@OldUaPkName) + N';';
        EXEC sys.sp_executesql @DropSql;
    END;

    ALTER TABLE dbo.UserAnswers ADD CONSTRAINT [PK_UserAnswers] PRIMARY KEY CLUSTERED ([ResultId] ASC, [QuestionId] ASC);
END;

-- UserAnswers FK -> ExamResults (ON DELETE CASCADE) va loai bo FK -> QuestionBank neu con (Task 5.2.2.1)
IF NOT EXISTS (
    SELECT 1 FROM sys.foreign_keys fk
    JOIN sys.foreign_key_columns fkc ON fk.object_id = fkc.constraint_object_id
    JOIN sys.columns pc ON fkc.parent_object_id = pc.object_id AND fkc.parent_column_id = pc.column_id
    JOIN sys.columns rc ON fkc.referenced_object_id = rc.object_id AND fkc.referenced_column_id = rc.column_id
    WHERE fk.parent_object_id = OBJECT_ID(N'dbo.UserAnswers') AND fk.referenced_object_id = OBJECT_ID(N'dbo.ExamResults')
      AND fk.delete_referential_action = 1 AND fk.is_disabled = 0 AND fk.is_not_trusted = 0
      AND pc.name = N'ResultId' AND rc.name = N'ResultId'
      AND (SELECT COUNT(*) FROM sys.foreign_key_columns fkc2 WHERE fkc2.constraint_object_id = fk.object_id) = 1
)
BEGIN
    EXEC sys.sp_executesql N'
        SELECT @cnt = COUNT(*) FROM dbo.UserAnswers ua LEFT JOIN dbo.ExamResults r ON ua.ResultId = r.ResultId WHERE r.ResultId IS NULL;
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.UserAnswers co %d ban ghi ResultId mo coi.'', 16, 1, @cnt);
    ', N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    ALTER TABLE dbo.UserAnswers WITH CHECK ADD CONSTRAINT [FK_UserAnswers_ExamResults_ResultId]
        FOREIGN KEY ([ResultId]) REFERENCES dbo.ExamResults([ResultId]) ON DELETE CASCADE;
END;

IF EXISTS (
    SELECT 1 FROM sys.foreign_keys fk
    WHERE fk.parent_object_id = OBJECT_ID(N'dbo.UserAnswers')
      AND fk.referenced_object_id = OBJECT_ID(N'dbo.QuestionBank')
)
BEGIN
    DECLARE @UaQbFkCount INT = 0;
    SELECT @UaQbFkCount = COUNT(*) FROM sys.foreign_keys
    WHERE parent_object_id = OBJECT_ID(N'dbo.UserAnswers') AND referenced_object_id = OBJECT_ID(N'dbo.QuestionBank');

    IF @UaQbFkCount > 1
        RAISERROR(N'[Reconcile] Phat hien nhieu hon 1 FK tu dbo.UserAnswers toi dbo.QuestionBank.', 16, 1);

    DECLARE @UaQbFkName SYSNAME = NULL;
    SELECT TOP (1) @UaQbFkName = fk.name
    FROM sys.foreign_keys fk
    JOIN sys.foreign_key_columns fkc ON fk.object_id = fkc.constraint_object_id
    JOIN sys.columns pc ON fkc.parent_object_id = pc.object_id AND fkc.parent_column_id = pc.column_id
    JOIN sys.columns rc ON fkc.referenced_object_id = rc.object_id AND fkc.referenced_column_id = rc.column_id
    WHERE fk.parent_object_id = OBJECT_ID(N'dbo.UserAnswers')
      AND fk.referenced_object_id = OBJECT_ID(N'dbo.QuestionBank')
      AND pc.name = N'QuestionId' AND rc.name = N'QuestionId'
      AND (SELECT COUNT(*) FROM sys.foreign_key_columns fkc2 WHERE fkc2.constraint_object_id = fk.object_id) = 1;

    IF @UaQbFkName IS NULL
        RAISERROR(N'[Reconcile] Phat hien FK bat thuong tu dbo.UserAnswers toi dbo.QuestionBank.', 16, 1);

    SET @DropSql = N'ALTER TABLE dbo.UserAnswers DROP CONSTRAINT ' + QUOTENAME(@UaQbFkName) + N';';
    EXEC sys.sp_executesql @DropSql;
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.check_constraints cc
    WHERE cc.parent_object_id = OBJECT_ID(N'dbo.UserAnswers') AND cc.is_disabled = 0 AND cc.is_not_trusted = 0
      AND (
          REPLACE(REPLACE(REPLACE(cc.definition, N' ', N''), N'(', N''), N')', N'') IN (
              N'[SelectedOption]=''D''OR[SelectedOption]=''C''OR[SelectedOption]=''B''OR[SelectedOption]=''A''OR[SelectedOption]ISNULL',
              N'[SelectedOption]=''A''OR[SelectedOption]=''B''OR[SelectedOption]=''C''OR[SelectedOption]=''D''OR[SelectedOption]ISNULL',
              N'[SelectedOption]ISNULLOR[SelectedOption]=''D''OR[SelectedOption]=''C''OR[SelectedOption]=''B''OR[SelectedOption]=''A''',
              N'[SelectedOption]ISNULLOR[SelectedOption]=''A''OR[SelectedOption]=''B''OR[SelectedOption]=''C''OR[SelectedOption]=''D'''
          )
      )
)
BEGIN
    EXEC sys.sp_executesql N'
        SELECT @cnt = COUNT(*) FROM dbo.UserAnswers WHERE [SelectedOption] IS NOT NULL AND [SelectedOption] NOT IN (''A'', ''B'', ''C'', ''D'');
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.UserAnswers co %d dong vi pham CK_UserAnswers_SelectedOption.'', 16, 1, @cnt);
    ', N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    ALTER TABLE dbo.UserAnswers WITH CHECK ADD CONSTRAINT [CK_UserAnswers_SelectedOption]
        CHECK ([SelectedOption]='D' OR [SelectedOption]='C' OR [SelectedOption]='B' OR [SelectedOption]='A' OR [SelectedOption] IS NULL);
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes i
    WHERE i.object_id = OBJECT_ID(N'dbo.UserAnswers') AND i.is_disabled = 0
      AND (SELECT STRING_AGG(col.name, N',') WITHIN GROUP (ORDER BY ic.key_ordinal) FROM sys.index_columns ic JOIN sys.columns col ON ic.object_id = col.object_id AND ic.column_id = col.column_id WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0) = N'ResultId'
)
BEGIN
    CREATE NONCLUSTERED INDEX [IX_UserAnswers_ResultId] ON dbo.UserAnswers ([ResultId] ASC);
END;

-- ======================= 7. dbo.ChatMessages ================================
IF NOT EXISTS (
    SELECT 1 FROM sys.columns c
    JOIN sys.default_constraints dc ON c.default_object_id = dc.object_id
    WHERE c.object_id = OBJECT_ID(N'dbo.ChatMessages') AND c.name = N'SentAt'
      AND TYPE_NAME(c.user_type_id) = N'datetime2' AND c.is_nullable = 0
      AND LOWER(REPLACE(dc.definition, N' ', N'')) IN (N'(getdate())', N'getdate()')
)
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.ChatMessages') AND c.name = N'SentAt'
          AND TYPE_NAME(c.user_type_id) = N'datetime2' AND c.is_nullable = 0 AND c.default_object_id = 0
    )
        RAISERROR(N'[Reconcile] Cot dbo.ChatMessages.SentAt sai cau truc hoac default.', 16, 1);

    ALTER TABLE dbo.ChatMessages ADD CONSTRAINT [DF_ChatMessages_SentAt] DEFAULT (GETDATE()) FOR [SentAt];
END;

-- ======================= 8. dbo.Notifications ===============================
-- Notifications.Type: NVARCHAR(50) NOT NULL DEFAULT ('Exam')
IF NOT EXISTS (
    SELECT 1 FROM sys.columns c
    JOIN sys.default_constraints dc ON c.default_object_id = dc.object_id
    WHERE c.object_id = OBJECT_ID(N'dbo.Notifications') AND c.name = N'Type'
      AND TYPE_NAME(c.user_type_id) = N'nvarchar' AND c.max_length = 100 AND c.is_nullable = 0
      AND REPLACE(REPLACE(dc.definition, N'(', N''), N')', N'') IN (N'''Exam''', N'N''Exam''')
)
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.Notifications') AND c.name = N'Type'
          AND TYPE_NAME(c.user_type_id) = N'nvarchar' AND c.max_length = -1 AND c.is_nullable = 0 AND c.default_object_id = 0
    )
        RAISERROR(N'[Reconcile] Cot dbo.Notifications.Type sai cau truc hoac default.', 16, 1);

    EXEC sys.sp_executesql N'
        SELECT @cnt = COUNT(*) FROM dbo.Notifications WHERE DATALENGTH([Type]) / 2 > 50;
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.Notifications.Type co %d dong vuot qua 50 ky tu.'', 16, 1, @cnt);
    ', N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    ALTER TABLE dbo.Notifications ALTER COLUMN [Type] NVARCHAR(50) NOT NULL;
    ALTER TABLE dbo.Notifications ADD CONSTRAINT [DF_Notifications_Type] DEFAULT ('Exam') FOR [Type];
END;

-- Notifications.IsRead: BIT NOT NULL DEFAULT ((0))
IF NOT EXISTS (
    SELECT 1 FROM sys.columns c
    JOIN sys.default_constraints dc ON c.default_object_id = dc.object_id
    WHERE c.object_id = OBJECT_ID(N'dbo.Notifications') AND c.name = N'IsRead'
      AND TYPE_NAME(c.user_type_id) = N'bit' AND c.is_nullable = 0
      AND REPLACE(REPLACE(REPLACE(dc.definition, N' ', N''), N'(', N''), N')', N'') = N'0'
)
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.Notifications') AND c.name = N'IsRead'
          AND TYPE_NAME(c.user_type_id) = N'bit' AND c.is_nullable = 0 AND c.default_object_id = 0
    )
        RAISERROR(N'[Reconcile] Cot dbo.Notifications.IsRead sai cau truc hoac default.', 16, 1);

    ALTER TABLE dbo.Notifications ADD CONSTRAINT [DF_Notifications_IsRead] DEFAULT ((0)) FOR [IsRead];
END;

-- Notifications.CreatedAt: DATETIME2 NOT NULL DEFAULT (getdate())
IF NOT EXISTS (
    SELECT 1 FROM sys.columns c
    JOIN sys.default_constraints dc ON c.default_object_id = dc.object_id
    WHERE c.object_id = OBJECT_ID(N'dbo.Notifications') AND c.name = N'CreatedAt'
      AND TYPE_NAME(c.user_type_id) = N'datetime2' AND c.is_nullable = 0
      AND LOWER(REPLACE(dc.definition, N' ', N'')) IN (N'(getdate())', N'getdate()')
)
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.Notifications') AND c.name = N'CreatedAt'
          AND TYPE_NAME(c.user_type_id) = N'datetime2' AND c.is_nullable = 0 AND c.default_object_id = 0
    )
        RAISERROR(N'[Reconcile] Cot dbo.Notifications.CreatedAt sai cau truc hoac default.', 16, 1);

    ALTER TABLE dbo.Notifications ADD CONSTRAINT [DF_Notifications_CreatedAt] DEFAULT (GETDATE()) FOR [CreatedAt];
END;

-- ================== 9. Task 2A: ExamResults metadata & ExamSnapshotQuestions ==================
-- 9.1. ExamResults.SnapshotVersion (INT NOT NULL DEFAULT ((0)))
IF NOT EXISTS (
    SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.ExamResults') AND name = N'SnapshotVersion'
)
BEGIN
    ALTER TABLE dbo.ExamResults ADD [SnapshotVersion] INT NOT NULL CONSTRAINT [DF_ExamResults_SnapshotVersion] DEFAULT ((0));
END
ELSE IF NOT EXISTS (
    SELECT 1 FROM sys.columns c
    LEFT JOIN sys.default_constraints dc ON c.default_object_id = dc.object_id
    WHERE c.object_id = OBJECT_ID(N'dbo.ExamResults') AND c.name = N'SnapshotVersion'
      AND TYPE_NAME(c.user_type_id) = N'int' AND c.is_nullable = 0 AND dc.object_id IS NOT NULL
      AND REPLACE(REPLACE(dc.definition, N'(', N''), N')', N'') = N'0'
)
    RAISERROR(N'[Reconcile] Cot ExamResults.SnapshotVersion da ton tai nhung sai cau truc (yeu cau INT NOT NULL DEFAULT 0).', 16, 1);

-- 9.2. ScoringVersion (VARCHAR(30) NULL)
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.ExamResults') AND name = N'ScoringVersion')
    ALTER TABLE dbo.ExamResults ADD [ScoringVersion] VARCHAR(30) NULL;
ELSE IF NOT EXISTS (
    SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.ExamResults') AND c.name = N'ScoringVersion'
      AND TYPE_NAME(c.user_type_id) = N'varchar' AND c.max_length = 30 AND c.is_nullable = 1
)
    RAISERROR(N'[Reconcile] Cot ExamResults.ScoringVersion sai cau truc (yeu cau VARCHAR(30) NULL).', 16, 1);

-- 9.3. TotalQuestions (INT NULL)
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.ExamResults') AND name = N'TotalQuestions')
    ALTER TABLE dbo.ExamResults ADD [TotalQuestions] INT NULL;
ELSE IF NOT EXISTS (
    SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.ExamResults') AND c.name = N'TotalQuestions'
      AND TYPE_NAME(c.user_type_id) = N'int' AND c.is_nullable = 1
)
    RAISERROR(N'[Reconcile] Cot ExamResults.TotalQuestions sai cau truc (yeu cau INT NULL).', 16, 1);

-- 9.4. CorrectAnswers (INT NULL)
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.ExamResults') AND name = N'CorrectAnswers')
    ALTER TABLE dbo.ExamResults ADD [CorrectAnswers] INT NULL;
ELSE IF NOT EXISTS (
    SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.ExamResults') AND c.name = N'CorrectAnswers'
      AND TYPE_NAME(c.user_type_id) = N'int' AND c.is_nullable = 1
)
    RAISERROR(N'[Reconcile] Cot ExamResults.CorrectAnswers sai cau truc (yeu cau INT NULL).', 16, 1);

-- 9.5. Percentage (DECIMAL(5,2) NULL)
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.ExamResults') AND name = N'Percentage')
    ALTER TABLE dbo.ExamResults ADD [Percentage] DECIMAL(5,2) NULL;
ELSE IF NOT EXISTS (
    SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.ExamResults') AND c.name = N'Percentage'
      AND TYPE_NAME(c.user_type_id) = N'decimal' AND c.precision = 5 AND c.scale = 2 AND c.is_nullable = 1
)
    RAISERROR(N'[Reconcile] Cot ExamResults.Percentage sai cau truc (yeu cau DECIMAL(5,2) NULL).', 16, 1);

-- 9.6. TimeLimitMinutes (INT NULL)
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.ExamResults') AND name = N'TimeLimitMinutes')
    ALTER TABLE dbo.ExamResults ADD [TimeLimitMinutes] INT NULL;
ELSE IF NOT EXISTS (
    SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dbo.ExamResults') AND c.name = N'TimeLimitMinutes'
      AND TYPE_NAME(c.user_type_id) = N'int' AND c.is_nullable = 1
)
    RAISERROR(N'[Reconcile] Cot ExamResults.TimeLimitMinutes sai cau truc (yeu cau INT NULL).', 16, 1);

-- 9.7. CK_ExamResults_SnapshotVersion_Range
IF NOT EXISTS (
    SELECT 1 FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'dbo.ExamResults') AND name = N'CK_ExamResults_SnapshotVersion_Range'
)
BEGIN
    EXEC sys.sp_executesql N'
        SELECT @cnt = COUNT(*) FROM dbo.ExamResults WHERE [SnapshotVersion] < 0;
        IF @cnt > 0 RAISERROR(N''[Reconcile] dbo.ExamResults co %d dong SnapshotVersion < 0.'', 16, 1, @cnt);
    ', N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    EXEC sys.sp_executesql N'
        ALTER TABLE dbo.ExamResults WITH CHECK ADD CONSTRAINT [CK_ExamResults_SnapshotVersion_Range] CHECK ([SnapshotVersion] >= 0);
    ';
END
ELSE IF NOT EXISTS (
    SELECT 1 FROM sys.check_constraints cc
    WHERE cc.parent_object_id = OBJECT_ID(N'dbo.ExamResults')
      AND cc.name = N'CK_ExamResults_SnapshotVersion_Range'
      AND cc.is_disabled = 0 AND cc.is_not_trusted = 0
      AND REPLACE(REPLACE(REPLACE(cc.definition, N' ', N''), N'(', N''), N')', N'') = N'[SnapshotVersion]>=0'
)
    RAISERROR(N'[Reconcile] Constraint CK_ExamResults_SnapshotVersion_Range sai bieu thuc hoac bi disable/untrusted.', 16, 1);

-- 9.8. dbo.ExamSnapshotQuestions
IF OBJECT_ID(N'dbo.ExamSnapshotQuestions', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.ExamSnapshotQuestions (
        [SnapshotQuestionId] INT IDENTITY(1,1) NOT NULL,
        [ResultId]           INT NOT NULL,
        [ExamId]             INT NOT NULL,
        [QuestionId]         INT NOT NULL,
        [QuestionContent]    NVARCHAR(MAX) NOT NULL,
        [OptionA]            NVARCHAR(500) NOT NULL,
        [OptionB]            NVARCHAR(500) NOT NULL,
        [OptionC]            NVARCHAR(500) NULL,
        [OptionD]            NVARCHAR(500) NULL,
        [CorrectOption]      CHAR(1) NOT NULL,
        [QuestionOrder]      INT NOT NULL,
        [ImageUrl]           NVARCHAR(500) NULL,
        [Explanation]        NVARCHAR(MAX) NULL,
        [SnapshotVersion]    INT NOT NULL CONSTRAINT [DF_ExamSnapshotQuestions_SnapshotVersion] DEFAULT ((1)),
        [CreatedAt]          DATETIME2 NOT NULL CONSTRAINT [DF_ExamSnapshotQuestions_CreatedAt] DEFAULT (GETDATE()),

        CONSTRAINT [PK_ExamSnapshotQuestions] PRIMARY KEY CLUSTERED ([SnapshotQuestionId] ASC),
        CONSTRAINT [FK_ExamSnapshotQuestions_ExamResults_ResultId]
            FOREIGN KEY ([ResultId]) REFERENCES dbo.ExamResults([ResultId]) ON DELETE CASCADE,
        CONSTRAINT [CK_ExamSnapshotQuestions_CorrectOption]
            CHECK ([CorrectOption]='D' OR [CorrectOption]='C' OR [CorrectOption]='B' OR [CorrectOption]='A'),
        CONSTRAINT [CK_ExamSnapshotQuestions_QuestionOrder]
            CHECK ([QuestionOrder] > 0)
    );
END
ELSE
BEGIN
    DECLARE @ExpectedSnapshotCols TABLE (
        ColName SYSNAME NOT NULL, DataType SYSNAME NOT NULL, MaxLen SMALLINT NOT NULL,
        PrecVal TINYINT NOT NULL, ScaleVal TINYINT NOT NULL, IsNullable BIT NOT NULL, IsIdentity BIT NOT NULL
    );
    INSERT INTO @ExpectedSnapshotCols (ColName, DataType, MaxLen, PrecVal, ScaleVal, IsNullable, IsIdentity) VALUES
        (N'SnapshotQuestionId', N'int',       4,    10, 0, 0, 1),
        (N'ResultId',           N'int',       4,    10, 0, 0, 0),
        (N'ExamId',             N'int',       4,    10, 0, 0, 0),
        (N'QuestionId',         N'int',       4,    10, 0, 0, 0),
        (N'QuestionContent',    N'nvarchar', -1,     0, 0, 0, 0),
        (N'OptionA',            N'nvarchar', 1000,   0, 0, 0, 0),
        (N'OptionB',            N'nvarchar', 1000,   0, 0, 0, 0),
        (N'OptionC',            N'nvarchar', 1000,   0, 0, 1, 0),
        (N'OptionD',            N'nvarchar', 1000,   0, 0, 1, 0),
        (N'CorrectOption',      N'char',      1,     0, 0, 0, 0),
        (N'QuestionOrder',      N'int',       4,    10, 0, 0, 0),
        (N'ImageUrl',           N'nvarchar', 1000,   0, 0, 1, 0),
        (N'Explanation',        N'nvarchar', -1,     0, 0, 1, 0),
        (N'SnapshotVersion',    N'int',       4,    10, 0, 0, 0),
        (N'CreatedAt',          N'datetime2', 8,    27, 7, 0, 0);

    IF EXISTS (
        SELECT 1 FROM @ExpectedSnapshotCols e
        LEFT JOIN sys.columns c ON c.object_id = OBJECT_ID(N'dbo.ExamSnapshotQuestions') AND c.name = e.ColName
        WHERE c.column_id IS NULL OR TYPE_NAME(c.user_type_id) <> e.DataType OR c.max_length <> e.MaxLen
           OR c.precision <> e.PrecVal OR c.scale <> e.ScaleVal OR c.is_nullable <> e.IsNullable OR c.is_identity <> e.IsIdentity
    )
        RAISERROR(N'[Reconcile] Bang dbo.ExamSnapshotQuestions thieu cot hoac sai kieu du lieu/nullability/identity.', 16, 1);

    IF NOT EXISTS (
        SELECT 1 FROM sys.columns c JOIN sys.default_constraints dc ON c.default_object_id = dc.object_id
        WHERE c.object_id = OBJECT_ID(N'dbo.ExamSnapshotQuestions') AND c.name = N'SnapshotVersion'
          AND TYPE_NAME(c.user_type_id) = N'int' AND c.is_nullable = 0
          AND REPLACE(REPLACE(REPLACE(dc.definition, N' ', N''), N'(', N''), N')', N'') = N'1'
    )
        RAISERROR(N'[Reconcile] Cot ExamSnapshotQuestions.SnapshotVersion thieu hoac sai DEFAULT 1.', 16, 1);

    IF NOT EXISTS (
        SELECT 1 FROM sys.columns c JOIN sys.default_constraints dc ON c.default_object_id = dc.object_id
        WHERE c.object_id = OBJECT_ID(N'dbo.ExamSnapshotQuestions') AND c.name = N'CreatedAt'
          AND TYPE_NAME(c.user_type_id) = N'datetime2' AND c.is_nullable = 0
          AND LOWER(REPLACE(dc.definition, N' ', N'')) IN (N'(getdate())', N'getdate()')
    )
        RAISERROR(N'[Reconcile] Cot ExamSnapshotQuestions.CreatedAt thieu hoac sai DEFAULT GETDATE().', 16, 1);

    IF NOT EXISTS (
        SELECT 1 FROM sys.key_constraints kc JOIN sys.indexes i ON kc.parent_object_id = i.object_id AND kc.unique_index_id = i.index_id
        WHERE kc.parent_object_id = OBJECT_ID(N'dbo.ExamSnapshotQuestions') AND kc.type = 'PK' AND kc.name = N'PK_ExamSnapshotQuestions' AND i.is_disabled = 0
          AND (SELECT STRING_AGG(col.name, N',') WITHIN GROUP (ORDER BY ic.key_ordinal) FROM sys.index_columns ic JOIN sys.columns col ON ic.object_id = col.object_id AND ic.column_id = col.column_id WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0) = N'SnapshotQuestionId'
    )
        RAISERROR(N'[Reconcile] PK_ExamSnapshotQuestions sai ten, bi disable hoac sai cot khoa.', 16, 1);

    IF NOT EXISTS (
        SELECT 1 FROM sys.foreign_keys fk
        JOIN sys.foreign_key_columns fkc ON fk.object_id = fkc.constraint_object_id
        JOIN sys.columns c1 ON fkc.parent_object_id = c1.object_id AND fkc.parent_column_id = c1.column_id
        JOIN sys.columns c2 ON fkc.referenced_object_id = c2.object_id AND fkc.referenced_column_id = c2.column_id
        WHERE fk.parent_object_id = OBJECT_ID(N'dbo.ExamSnapshotQuestions') AND fk.name = N'FK_ExamSnapshotQuestions_ExamResults_ResultId'
          AND fk.referenced_object_id = OBJECT_ID(N'dbo.ExamResults') AND fk.delete_referential_action = 1 AND fk.is_disabled = 0 AND fk.is_not_trusted = 0
          AND c1.name = N'ResultId' AND c2.name = N'ResultId'
          AND (SELECT COUNT(*) FROM sys.foreign_key_columns fkc2 WHERE fkc2.constraint_object_id = fk.object_id) = 1
    )
        RAISERROR(N'[Reconcile] FK_ExamSnapshotQuestions_ExamResults_ResultId thieu hoac sai cau truc.', 16, 1);

    IF NOT EXISTS (
        SELECT 1 FROM sys.check_constraints cc
        WHERE cc.parent_object_id = OBJECT_ID(N'dbo.ExamSnapshotQuestions') AND cc.name = N'CK_ExamSnapshotQuestions_CorrectOption'
          AND cc.is_disabled = 0 AND cc.is_not_trusted = 0
          AND REPLACE(REPLACE(REPLACE(cc.definition, N' ', N''), N'(', N''), N')', N'') IN (
              N'[CorrectOption]=''D''OR[CorrectOption]=''C''OR[CorrectOption]=''B''OR[CorrectOption]=''A''',
              N'[CorrectOption]=''A''OR[CorrectOption]=''B''OR[CorrectOption]=''C''OR[CorrectOption]=''D'''
          )
    )
        RAISERROR(N'[Reconcile] Check constraint CK_ExamSnapshotQuestions_CorrectOption thieu hoac sai.', 16, 1);

    IF NOT EXISTS (
        SELECT 1 FROM sys.check_constraints cc
        WHERE cc.parent_object_id = OBJECT_ID(N'dbo.ExamSnapshotQuestions') AND cc.name = N'CK_ExamSnapshotQuestions_QuestionOrder'
          AND cc.is_disabled = 0 AND cc.is_not_trusted = 0
          AND REPLACE(REPLACE(REPLACE(cc.definition, N' ', N''), N'(', N''), N')', N'') = N'[QuestionOrder]>0'
    )
        RAISERROR(N'[Reconcile] Check constraint CK_ExamSnapshotQuestions_QuestionOrder thieu hoac sai.', 16, 1);
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.ExamSnapshotQuestions') AND name = N'UQ_ExamSnapshotQuestions_Result_Question'
)
BEGIN
    EXEC sys.sp_executesql N'
        SELECT @cnt = COUNT(*) FROM (SELECT [ResultId], [QuestionId] FROM dbo.ExamSnapshotQuestions GROUP BY [ResultId], [QuestionId] HAVING COUNT(*) > 1) d;
        IF @cnt > 0 RAISERROR(N''[Reconcile] ExamSnapshotQuestions co %d cap (ResultId, QuestionId) bi trung.'', 16, 1, @cnt);
    ', N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    EXEC sys.sp_executesql N'CREATE UNIQUE NONCLUSTERED INDEX [UQ_ExamSnapshotQuestions_Result_Question] ON dbo.ExamSnapshotQuestions ([ResultId] ASC, [QuestionId] ASC);';
END
ELSE IF NOT EXISTS (
    SELECT 1 FROM sys.indexes i
    WHERE i.object_id = OBJECT_ID(N'dbo.ExamSnapshotQuestions') AND i.name = N'UQ_ExamSnapshotQuestions_Result_Question'
      AND i.type = 2 AND i.is_unique = 1 AND i.is_disabled = 0 AND i.has_filter = 0
      AND NOT EXISTS (SELECT 1 FROM sys.index_columns ic_inc WHERE ic_inc.object_id = i.object_id AND ic_inc.index_id = i.index_id AND ic_inc.is_included_column = 1)
      AND (SELECT STRING_AGG(col.name, N',') WITHIN GROUP (ORDER BY ic.key_ordinal) FROM sys.index_columns ic JOIN sys.columns col ON ic.object_id = col.object_id AND ic.column_id = col.column_id WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0) = N'ResultId,QuestionId'
)
    RAISERROR(N'[Reconcile] Index UQ_ExamSnapshotQuestions_Result_Question sai cau truc.', 16, 1);

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.ExamSnapshotQuestions') AND name = N'UQ_ExamSnapshotQuestions_Result_Order'
)
BEGIN
    EXEC sys.sp_executesql N'
        SELECT @cnt = COUNT(*) FROM (SELECT [ResultId], [QuestionOrder] FROM dbo.ExamSnapshotQuestions GROUP BY [ResultId], [QuestionOrder] HAVING COUNT(*) > 1) d;
        IF @cnt > 0 RAISERROR(N''[Reconcile] ExamSnapshotQuestions co %d cap (ResultId, QuestionOrder) bi trung.'', 16, 1, @cnt);
    ', N'@cnt INT OUTPUT', @cnt = @ViolationCount OUTPUT;

    EXEC sys.sp_executesql N'CREATE UNIQUE NONCLUSTERED INDEX [UQ_ExamSnapshotQuestions_Result_Order] ON dbo.ExamSnapshotQuestions ([ResultId] ASC, [QuestionOrder] ASC);';
END
ELSE IF NOT EXISTS (
    SELECT 1 FROM sys.indexes i
    WHERE i.object_id = OBJECT_ID(N'dbo.ExamSnapshotQuestions') AND i.name = N'UQ_ExamSnapshotQuestions_Result_Order'
      AND i.type = 2 AND i.is_unique = 1 AND i.is_disabled = 0 AND i.has_filter = 0
      AND NOT EXISTS (SELECT 1 FROM sys.index_columns ic_inc WHERE ic_inc.object_id = i.object_id AND ic_inc.index_id = i.index_id AND ic_inc.is_included_column = 1)
      AND (SELECT STRING_AGG(col.name, N',') WITHIN GROUP (ORDER BY ic.key_ordinal) FROM sys.index_columns ic JOIN sys.columns col ON ic.object_id = col.object_id AND ic.column_id = col.column_id WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0) = N'ResultId,QuestionOrder'
)
    RAISERROR(N'[Reconcile] Index UQ_ExamSnapshotQuestions_Result_Order sai cau truc.', 16, 1);

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.ExamSnapshotQuestions') AND name = N'IX_ExamSnapshotQuestions_ResultId'
)
BEGIN
    EXEC sys.sp_executesql N'CREATE NONCLUSTERED INDEX [IX_ExamSnapshotQuestions_ResultId] ON dbo.ExamSnapshotQuestions ([ResultId] ASC);';
END
ELSE IF NOT EXISTS (
    SELECT 1 FROM sys.indexes i
    WHERE i.object_id = OBJECT_ID(N'dbo.ExamSnapshotQuestions') AND i.name = N'IX_ExamSnapshotQuestions_ResultId'
      AND i.type = 2 AND i.is_unique = 0 AND i.is_disabled = 0 AND i.has_filter = 0
      AND NOT EXISTS (SELECT 1 FROM sys.index_columns ic_inc WHERE ic_inc.object_id = i.object_id AND ic_inc.index_id = i.index_id AND ic_inc.is_included_column = 1)
      AND (SELECT STRING_AGG(col.name, N',') WITHIN GROUP (ORDER BY ic.key_ordinal) FROM sys.index_columns ic JOIN sys.columns col ON ic.object_id = col.object_id AND ic.column_id = col.column_id WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0) = N'ResultId'
)
    RAISERROR(N'[Reconcile] Index IX_ExamSnapshotQuestions_ResultId sai cau truc.', 16, 1);
");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            throw new NotSupportedException(
                "ReconcilePreWrongQuestionSchema là migration đồng bộ nền một chiều nhằm bảo vệ dữ liệu lịch sử; không hỗ trợ rollback tự động xuống SyncTeamCode.");
        }
    }
}
