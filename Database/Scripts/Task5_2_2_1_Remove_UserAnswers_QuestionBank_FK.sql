/*
===============================================================================
Task 5.2.2.1: Remove Legacy Foreign Key UserAnswers.QuestionId -> QuestionBank.QuestionId
Target Database : QuizSystemDB (SQL Server)
Purpose         :
  - Go bo rang buoc khoa ngoai (FK) tu dbo.UserAnswers(QuestionId) toi
    dbo.QuestionBank(QuestionId) de dong bo voi thiet ke Snapshot bat bien
    (ExamSnapshotQuestions).
  - Giu nguyen PK to hop PK_UserAnswers (ResultId, QuestionId).
  - Giu nguyen FK tu dbo.UserAnswers(ResultId) toi dbo.ExamResults(ResultId)
    (ON DELETE CASCADE).
  - Khong thay doi du lieu lich su, khong xoa bang/cot/index nao khac.

Safety & Warning:
  - Script co tinh idempotent: neu FK khong con ton tai thi thong bao va ket thuc an toan.
  - Khong hardcode ten FK (tra cuu dong qua sys.foreign_keys & sys.foreign_key_columns).
  - Neu phat hien nhieu hon 1 FK hoac FK bat thuong toi dbo.QuestionBank, script
    tu dong ROLLBACK va bao loi de kiem tra thu cong.
  - Khuyen nghi backup QuizSystemDB truoc khi thuc thi.
===============================================================================
*/

SET NOCOUNT ON;
SET XACT_ABORT ON;

-- ============================================================================
-- PHAN 0: KIEM TRA TIEN DIEU KIEN (PRE-FLIGHT CHECK)
-- ============================================================================
DECLARE @CurrentDb SYSNAME = DB_NAME();

IF @CurrentDb <> N'QuizSystemDB'
BEGIN
    RAISERROR(
        N'[Task 5.2.2.1] Vui long chay script tren database QuizSystemDB (hien tai: %s).',
        16, 1, @CurrentDb
    );
    RETURN;
END;

IF OBJECT_ID(N'dbo.UserAnswers', N'U') IS NULL
BEGIN
    RAISERROR(N'[Task 5.2.2.1] Khong tim thay bang dbo.UserAnswers. Dung script.', 16, 1);
    RETURN;
END;

IF OBJECT_ID(N'dbo.QuestionBank', N'U') IS NULL
BEGIN
    RAISERROR(N'[Task 5.2.2.1] Khong tim thay bang dbo.QuestionBank. Dung script.', 16, 1);
    RETURN;
END;

-- ============================================================================
-- PHAN 1: TIM VA GO BO FK dbo.UserAnswers(QuestionId) -> dbo.QuestionBank(QuestionId)
-- ============================================================================
BEGIN TRY
    BEGIN TRANSACTION;

    DECLARE @UserAnswersObjId INT = OBJECT_ID(N'dbo.UserAnswers', N'U');
    DECLARE @QuestionBankObjId INT = OBJECT_ID(N'dbo.QuestionBank', N'U');
    DECLARE @ExamResultsObjId INT = OBJECT_ID(N'dbo.ExamResults', N'U');

    -- Kiem tra bat thuong: co FK da cot hoac khong phai (QuestionId -> QuestionId) toi QuestionBank
    DECLARE @UnexpectedQbFkCount INT = 0;
    SELECT @UnexpectedQbFkCount = COUNT(*)
    FROM sys.foreign_keys fk
    WHERE fk.parent_object_id = @UserAnswersObjId
      AND fk.referenced_object_id = @QuestionBankObjId
      AND NOT (
          (SELECT COUNT(*) FROM sys.foreign_key_columns fkc_cnt WHERE fkc_cnt.constraint_object_id = fk.object_id) = 1
          AND EXISTS (
              SELECT 1
              FROM sys.foreign_key_columns fkc
              JOIN sys.columns pc ON fkc.parent_object_id = pc.object_id AND fkc.parent_column_id = pc.column_id
              JOIN sys.columns rc ON fkc.referenced_object_id = rc.object_id AND fkc.referenced_column_id = rc.column_id
              WHERE fkc.constraint_object_id = fk.object_id
                AND pc.name = N'QuestionId'
                AND rc.name = N'QuestionId'
          )
      );

    IF @UnexpectedQbFkCount > 0
    BEGIN
        RAISERROR(
            N'[Task 5.2.2.1] Phat hien %d FK bat thuong giua dbo.UserAnswers va dbo.QuestionBank (khong phai FK don cot QuestionId -> QuestionId). Dung script de kiem tra thu cong.',
            16, 1, @UnexpectedQbFkCount
        );
    END;

    DECLARE @MatchedFks TABLE (
        FkName SYSNAME NOT NULL
    );

    INSERT INTO @MatchedFks (FkName)
    SELECT fk.name
    FROM sys.foreign_keys fk
    JOIN sys.tables pt ON fk.parent_object_id = pt.object_id
    JOIN sys.schemas ps ON pt.schema_id = ps.schema_id
    JOIN sys.tables rt ON fk.referenced_object_id = rt.object_id
    JOIN sys.schemas rs ON rt.schema_id = rs.schema_id
    JOIN sys.foreign_key_columns fkc ON fk.object_id = fkc.constraint_object_id
    JOIN sys.columns pc ON fkc.parent_object_id = pc.object_id AND fkc.parent_column_id = pc.column_id
    JOIN sys.columns rc ON fkc.referenced_object_id = rc.object_id AND fkc.referenced_column_id = rc.column_id
    WHERE ps.name = N'dbo'
      AND pt.name = N'UserAnswers'
      AND rs.name = N'dbo'
      AND rt.name = N'QuestionBank'
      AND pc.name = N'QuestionId'
      AND rc.name = N'QuestionId'
      AND (
          SELECT COUNT(*)
          FROM sys.foreign_key_columns fkc_cnt
          WHERE fkc_cnt.constraint_object_id = fk.object_id
      ) = 1;

    DECLARE @FkCount INT = (SELECT COUNT(*) FROM @MatchedFks);

    IF @FkCount > 1
    BEGIN
        RAISERROR(
            N'[Task 5.2.2.1] Phat hien nhieu hon 1 FK (%d) tu dbo.UserAnswers(QuestionId) toi dbo.QuestionBank(QuestionId). Khong tu dong xoa hang loat. Dung script de kiem tra thu cong.',
            16, 1, @FkCount
        );
    END;

    IF @FkCount = 0
    BEGIN
        PRINT N'[Task 5.2.2.1] Khong tim thay FK tu dbo.UserAnswers(QuestionId) toi dbo.QuestionBank(QuestionId). Khong co thay doi nao duoc thuc hien (idempotent).';
    END
    ELSE
    BEGIN
        DECLARE @FkName SYSNAME;
        SELECT TOP (1) @FkName = FkName FROM @MatchedFks;

        IF @FkName IS NULL OR LTRIM(RTRIM(@FkName)) = N''
        BEGIN
            RAISERROR(N'[Task 5.2.2.1] Ten FK khong hop le.', 16, 1);
        END;

        DECLARE @DropSql NVARCHAR(MAX) =
            N'ALTER TABLE ' + QUOTENAME(N'dbo') + N'.' + QUOTENAME(N'UserAnswers') +
            N' DROP CONSTRAINT ' + QUOTENAME(@FkName) + N';';

        EXEC sys.sp_executesql @DropSql;

        PRINT N'[Task 5.2.2.1] Da go bo thanh cong FK: ' + @FkName + N' tren dbo.UserAnswers(QuestionId) -> dbo.QuestionBank(QuestionId).';
    END;

    -- Xac minh hau kiem (Post-check) bao ve cac rang buoc con lai
    IF EXISTS (
        SELECT 1
        FROM sys.foreign_keys fk
        WHERE fk.parent_object_id = @UserAnswersObjId
          AND fk.referenced_object_id = @QuestionBankObjId
    )
    BEGIN
        RAISERROR(N'[Task 5.2.2.1] Hau kiem that bai: FK toi dbo.QuestionBank van ton tai.', 16, 1);
    END;

    IF @ExamResultsObjId IS NOT NULL AND NOT EXISTS (
        SELECT 1
        FROM sys.foreign_keys fk
        JOIN sys.foreign_key_columns fkc ON fk.object_id = fkc.constraint_object_id
        JOIN sys.columns pc ON fkc.parent_object_id = pc.object_id AND fkc.parent_column_id = pc.column_id
        JOIN sys.columns rc ON fkc.referenced_object_id = rc.object_id AND fkc.referenced_column_id = rc.column_id
        WHERE fk.parent_object_id = @UserAnswersObjId
          AND fk.referenced_object_id = @ExamResultsObjId
          AND pc.name = N'ResultId'
          AND rc.name = N'ResultId'
    )
    BEGIN
        RAISERROR(N'[Task 5.2.2.1] Canh bao bao ve: Khong tim thay FK dbo.UserAnswers(ResultId) -> dbo.ExamResults(ResultId). Rollback.', 16, 1);
    END;

    COMMIT TRANSACTION;
    PRINT N'[Task 5.2.2.1] Hoan tat xu ly an toan.';
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0
        ROLLBACK TRANSACTION;

    DECLARE @ErrMsg NVARCHAR(4000) = ERROR_MESSAGE();
    DECLARE @ErrSeverity INT = ERROR_SEVERITY();
    DECLARE @ErrState INT = ERROR_STATE();
    RAISERROR(@ErrMsg, @ErrSeverity, @ErrState);
END CATCH;
GO

-- ============================================================================
-- PHAN 2: TRUY VAN XAC MINH SAU KHI THUC THI (CHI DOC)
-- ============================================================================
SELECT
    fk.name AS FK_Name,
    OBJECT_SCHEMA_NAME(fk.parent_object_id) + N'.' + OBJECT_NAME(fk.parent_object_id) AS ChildTable,
    pc.name AS ChildColumn,
    OBJECT_SCHEMA_NAME(fk.referenced_object_id) + N'.' + OBJECT_NAME(fk.referenced_object_id) AS ParentTable,
    rc.name AS ParentColumn,
    fk.delete_referential_action_desc AS OnDelete
FROM sys.foreign_keys fk
JOIN sys.foreign_key_columns fkc ON fk.object_id = fkc.constraint_object_id
JOIN sys.columns pc ON fkc.parent_object_id = pc.object_id AND fkc.parent_column_id = pc.column_id
JOIN sys.columns rc ON fkc.referenced_object_id = rc.object_id AND fkc.referenced_column_id = rc.column_id
WHERE fk.parent_object_id = OBJECT_ID(N'dbo.UserAnswers', N'U')
ORDER BY fk.name;

SELECT
    i.name AS IndexName,
    i.type_desc AS IndexType,
    i.is_primary_key,
    i.is_unique,
    STRING_AGG(c.name, N',') WITHIN GROUP (ORDER BY ic.key_ordinal) AS KeyColumns
FROM sys.indexes i
JOIN sys.index_columns ic ON i.object_id = ic.object_id AND i.index_id = ic.index_id
JOIN sys.columns c ON ic.object_id = c.object_id AND ic.column_id = c.column_id
WHERE i.object_id = OBJECT_ID(N'dbo.UserAnswers', N'U')
  AND i.type > 0
  AND ic.is_included_column = 0
GROUP BY i.name, i.type_desc, i.is_primary_key, i.is_unique
ORDER BY i.is_primary_key DESC, i.name;
GO
