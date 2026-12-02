/*
===============================================================================
Task 2A.4.3: Exam Snapshot Schema & Metadata Migration Script (Idempotent)
Target Database : QuizSystemDB (SQL Server)
Safety Rules    :
  - Idempotent: Kiem tra ton tai truoc khi tao bang, cot, index, constraint.
  - Structural Validation: Neu object cung ten da ton tai nhung sai cau truc
    (kieu du lieu, do dai, precision/scale, nullability, identity, PK, FK,
    bieu thuc check constraint, cot/thu tu/unique cua index), script bao loi
    va rollback; TUYET DOI khong tu y ALTER/DROP object cu de ep khop.
  - Khong DROP/DELETE du lieu hien co.
  - Khong thay doi diem lich su (ExamResults.Score), khong UPDATE hang loat.
  - Khong thay doi UQ_OneAttempt (giu nguyen quy tac thi 1 lan).
  - Khong xoa hoac sua view (vw_ExamResultSummary) va stored procedures.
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
        N'Vui long chay script tren database QuizSystemDB (hien tai: %s).',
        16, 1, @CurrentDb
    );
    RETURN;
END;

IF OBJECT_ID(N'dbo.ExamResults', N'U') IS NULL
   OR OBJECT_ID(N'dbo.Exams', N'U') IS NULL
   OR OBJECT_ID(N'dbo.QuestionBank', N'U') IS NULL
   OR OBJECT_ID(N'dbo.UserAnswers', N'U') IS NULL
BEGIN
    RAISERROR(N'Thieu bang cot loi (ExamResults/Exams/QuestionBank/UserAnswers). Dung script.', 16, 1);
    RETURN;
END;

BEGIN TRY
    BEGIN TRANSACTION;

    -- ========================================================================
    -- PHAN 1: BO SUNG METADATA SNAPSHOT & SCORING VAO BANG dbo.ExamResults
    -- Luu y: SnapshotVersion NOT NULL DEFAULT (0) tu dong gan 0 cho 5 ban ghi
    --        lich su hien co ma khong can chay cau lenh UPDATE hang loat.
    -- ========================================================================

    -- 1.1. SnapshotVersion (INT NOT NULL DEFAULT ((0)))
    IF NOT EXISTS (
        SELECT 1 FROM sys.columns
        WHERE object_id = OBJECT_ID(N'dbo.ExamResults') AND name = N'SnapshotVersion'
    )
    BEGIN
        ALTER TABLE dbo.ExamResults
        ADD [SnapshotVersion] INT NOT NULL
            CONSTRAINT [DF_ExamResults_SnapshotVersion] DEFAULT ((0));
    END
    ELSE IF NOT EXISTS (
        SELECT 1
        FROM sys.columns c
        LEFT JOIN sys.default_constraints dc
            ON c.default_object_id = dc.object_id
        WHERE c.object_id = OBJECT_ID(N'dbo.ExamResults')
          AND c.name = N'SnapshotVersion'
          AND TYPE_NAME(c.user_type_id) = N'int'
          AND c.is_nullable = 0
          AND dc.object_id IS NOT NULL
          AND REPLACE(REPLACE(dc.definition, N'(', N''), N')', N'') = N'0'
    )
    BEGIN
        RAISERROR(N'[Task 2A.2] Cot ExamResults.SnapshotVersion da ton tai nhung sai cau truc (yeu cau INT NOT NULL DEFAULT 0).', 16, 1);
    END;

    -- 1.2. ScoringVersion (VARCHAR(30) NULL)
    IF NOT EXISTS (
        SELECT 1 FROM sys.columns
        WHERE object_id = OBJECT_ID(N'dbo.ExamResults') AND name = N'ScoringVersion'
    )
    BEGIN
        ALTER TABLE dbo.ExamResults
        ADD [ScoringVersion] VARCHAR(30) NULL;
    END
    ELSE IF NOT EXISTS (
        SELECT 1 FROM sys.columns c
        WHERE c.object_id = OBJECT_ID(N'dbo.ExamResults')
          AND c.name = N'ScoringVersion'
          AND TYPE_NAME(c.user_type_id) = N'varchar'
          AND c.max_length = 30
          AND c.is_nullable = 1
    )
    BEGIN
        RAISERROR(N'[Task 2A.2] Cot ExamResults.ScoringVersion da ton tai nhung sai cau truc (yeu cau VARCHAR(30) NULL).', 16, 1);
    END;

    -- 1.3. TotalQuestions (INT NULL)
    IF NOT EXISTS (
        SELECT 1 FROM sys.columns
        WHERE object_id = OBJECT_ID(N'dbo.ExamResults') AND name = N'TotalQuestions'
    )
    BEGIN
        ALTER TABLE dbo.ExamResults
        ADD [TotalQuestions] INT NULL;
    END
    ELSE IF NOT EXISTS (
        SELECT 1 FROM sys.columns c
        WHERE c.object_id = OBJECT_ID(N'dbo.ExamResults')
          AND c.name = N'TotalQuestions'
          AND TYPE_NAME(c.user_type_id) = N'int'
          AND c.is_nullable = 1
    )
    BEGIN
        RAISERROR(N'[Task 2A.2] Cot ExamResults.TotalQuestions da ton tai nhung sai cau truc (yeu cau INT NULL).', 16, 1);
    END;

    -- 1.4. CorrectAnswers (INT NULL)
    IF NOT EXISTS (
        SELECT 1 FROM sys.columns
        WHERE object_id = OBJECT_ID(N'dbo.ExamResults') AND name = N'CorrectAnswers'
    )
    BEGIN
        ALTER TABLE dbo.ExamResults
        ADD [CorrectAnswers] INT NULL;
    END
    ELSE IF NOT EXISTS (
        SELECT 1 FROM sys.columns c
        WHERE c.object_id = OBJECT_ID(N'dbo.ExamResults')
          AND c.name = N'CorrectAnswers'
          AND TYPE_NAME(c.user_type_id) = N'int'
          AND c.is_nullable = 1
    )
    BEGIN
        RAISERROR(N'[Task 2A.2] Cot ExamResults.CorrectAnswers da ton tai nhung sai cau truc (yeu cau INT NULL).', 16, 1);
    END;

    -- 1.5. Percentage (DECIMAL(5,2) NULL)
    IF NOT EXISTS (
        SELECT 1 FROM sys.columns
        WHERE object_id = OBJECT_ID(N'dbo.ExamResults') AND name = N'Percentage'
    )
    BEGIN
        ALTER TABLE dbo.ExamResults
        ADD [Percentage] DECIMAL(5,2) NULL;
    END
    ELSE IF NOT EXISTS (
        SELECT 1 FROM sys.columns c
        WHERE c.object_id = OBJECT_ID(N'dbo.ExamResults')
          AND c.name = N'Percentage'
          AND TYPE_NAME(c.user_type_id) = N'decimal'
          AND c.precision = 5
          AND c.scale = 2
          AND c.is_nullable = 1
    )
    BEGIN
        RAISERROR(N'[Task 2A.2] Cot ExamResults.Percentage da ton tai nhung sai cau truc (yeu cau DECIMAL(5,2) NULL).', 16, 1);
    END;

    -- 1.6. TimeLimitMinutes (INT NULL)
    IF NOT EXISTS (
        SELECT 1 FROM sys.columns
        WHERE object_id = OBJECT_ID(N'dbo.ExamResults') AND name = N'TimeLimitMinutes'
    )
    BEGIN
        ALTER TABLE dbo.ExamResults
        ADD [TimeLimitMinutes] INT NULL;
    END
    ELSE IF NOT EXISTS (
        SELECT 1 FROM sys.columns c
        WHERE c.object_id = OBJECT_ID(N'dbo.ExamResults')
          AND c.name = N'TimeLimitMinutes'
          AND TYPE_NAME(c.user_type_id) = N'int'
          AND c.is_nullable = 1
    )
    BEGIN
        RAISERROR(N'[Task 2A.2] Cot ExamResults.TimeLimitMinutes da ton tai nhung sai cau truc (yeu cau INT NULL).', 16, 1);
    END;

    -- 1.7. Check Constraint CK_ExamResults_SnapshotVersion_Range
    --      (chi kiem tra gia tri cot tren ExamResults, khong thay the transaction kiem tra bang con)
    IF NOT EXISTS (
        SELECT 1 FROM sys.check_constraints
        WHERE parent_object_id = OBJECT_ID(N'dbo.ExamResults')
          AND name = N'CK_ExamResults_SnapshotVersion_Range'
    )
    BEGIN
        EXEC sys.sp_executesql N'
            ALTER TABLE dbo.ExamResults
            ADD CONSTRAINT [CK_ExamResults_SnapshotVersion_Range]
                CHECK ([SnapshotVersion] >= 0);
        ';
    END
    ELSE IF NOT EXISTS (
        SELECT 1 FROM sys.check_constraints cc
        WHERE cc.parent_object_id = OBJECT_ID(N'dbo.ExamResults')
          AND cc.name = N'CK_ExamResults_SnapshotVersion_Range'
          AND cc.is_disabled = 0
          AND cc.is_not_trusted = 0
          AND REPLACE(REPLACE(REPLACE(cc.definition, N' ', N''), N'(', N''), N')', N'') = N'[SnapshotVersion]>=0'
    )
    BEGIN
        RAISERROR(N'[Task 2A.3] Constraint CK_ExamResults_SnapshotVersion_Range da ton tai nhung sai bieu thuc hoac bi disable/untrusted (yeu cau [SnapshotVersion] >= 0).', 16, 1);
    END;

    -- ========================================================================
    -- PHAN 2: TAO VA XAC MINH CAU TRUC BANG dbo.ExamSnapshotQuestions
    -- Luu tru bat bien noi dung cau hoi, lua chon, dap an dung, anh va loi giai
    -- tai thoi diem nguoi dung bat dau thi.
    -- Khong dat FK tu QuestionId -> QuestionBank de giu lich su khi xoa cau hoi.
    -- ========================================================================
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
                CHECK ([CorrectOption] IN ('A', 'B', 'C', 'D')),
            CONSTRAINT [CK_ExamSnapshotQuestions_QuestionOrder]
                CHECK ([QuestionOrder] > 0)
        );
    END
    ELSE
    BEGIN
        -- Bang da ton tai: xac minh day du cot, kieu du lieu, nullability, identity, PK, FK, check constraint
        DECLARE @ExpectedSnapshotCols TABLE (
            ColName     SYSNAME NOT NULL,
            DataType    SYSNAME NOT NULL,
            MaxLen      SMALLINT NOT NULL,
            PrecVal     TINYINT NOT NULL,
            ScaleVal    TINYINT NOT NULL,
            IsNullable  BIT NOT NULL,
            IsIdentity  BIT NOT NULL
        );

        INSERT INTO @ExpectedSnapshotCols (ColName, DataType, MaxLen, PrecVal, ScaleVal, IsNullable, IsIdentity)
        VALUES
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
            SELECT 1
            FROM @ExpectedSnapshotCols e
            LEFT JOIN sys.columns c
                ON c.object_id = OBJECT_ID(N'dbo.ExamSnapshotQuestions')
               AND c.name = e.ColName
            WHERE c.column_id IS NULL
               OR TYPE_NAME(c.user_type_id) <> e.DataType
               OR c.max_length <> e.MaxLen
               OR c.precision <> e.PrecVal
               OR c.scale <> e.ScaleVal
               OR c.is_nullable <> e.IsNullable
               OR c.is_identity <> e.IsIdentity
        )
        BEGIN
            RAISERROR(N'[Task 2A.3] Bang dbo.ExamSnapshotQuestions da ton tai nhung thieu cot hoac sai kieu du lieu/nullability/identity.', 16, 1);
        END;

        -- Kiem tra DEFAULT cua SnapshotVersion (= 1) va CreatedAt (= GETDATE())
        IF NOT EXISTS (
            SELECT 1
            FROM sys.columns c
            JOIN sys.default_constraints dc ON c.default_object_id = dc.object_id
            WHERE c.object_id = OBJECT_ID(N'dbo.ExamSnapshotQuestions')
              AND c.name = N'SnapshotVersion'
              AND TYPE_NAME(c.user_type_id) = N'int'
              AND c.is_nullable = 0
              AND REPLACE(REPLACE(REPLACE(dc.definition, N' ', N''), N'(', N''), N')', N'') = N'1'
        )
        BEGIN
            RAISERROR(N'[Task 2A.3] Cot ExamSnapshotQuestions.SnapshotVersion thieu hoac sai DEFAULT (yeu cau INT NOT NULL DEFAULT 1).', 16, 1);
        END;

        IF NOT EXISTS (
            SELECT 1
            FROM sys.columns c
            JOIN sys.default_constraints dc ON c.default_object_id = dc.object_id
            WHERE c.object_id = OBJECT_ID(N'dbo.ExamSnapshotQuestions')
              AND c.name = N'CreatedAt'
              AND TYPE_NAME(c.user_type_id) = N'datetime2'
              AND c.is_nullable = 0
              AND LOWER(REPLACE(dc.definition, N' ', N'')) IN (N'(getdate())', N'getdate()')
        )
        BEGIN
            RAISERROR(N'[Task 2A.3] Cot ExamSnapshotQuestions.CreatedAt thieu hoac sai DEFAULT (yeu cau DATETIME2 NOT NULL DEFAULT GETDATE()).', 16, 1);
        END;

        -- Kiem tra PK_ExamSnapshotQuestions tren (SnapshotQuestionId)
        IF NOT EXISTS (
            SELECT 1
            FROM sys.key_constraints kc
            JOIN sys.indexes i
                ON kc.parent_object_id = i.object_id AND kc.unique_index_id = i.index_id
            WHERE kc.parent_object_id = OBJECT_ID(N'dbo.ExamSnapshotQuestions')
              AND kc.type = 'PK'
              AND kc.name = N'PK_ExamSnapshotQuestions'
              AND i.is_disabled = 0
              AND (
                  SELECT STRING_AGG(col.name, N',') WITHIN GROUP (ORDER BY ic.key_ordinal)
                  FROM sys.index_columns ic
                  JOIN sys.columns col ON ic.object_id = col.object_id AND ic.column_id = col.column_id
                  WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0
              ) = N'SnapshotQuestionId'
        )
        BEGIN
            RAISERROR(N'[Task 2A.3] Primary Key tren dbo.ExamSnapshotQuestions sai ten, bi disable hoac sai cot khoa.', 16, 1);
        END;

        -- Kiem tra FK_ExamSnapshotQuestions_ExamResults_ResultId (ON DELETE CASCADE, active & trusted)
        IF NOT EXISTS (
            SELECT 1
            FROM sys.foreign_keys fk
            JOIN sys.foreign_key_columns fkc ON fk.object_id = fkc.constraint_object_id
            JOIN sys.columns c1 ON fkc.parent_object_id = c1.object_id AND fkc.parent_column_id = c1.column_id
            JOIN sys.columns c2 ON fkc.referenced_object_id = c2.object_id AND fkc.referenced_column_id = c2.column_id
            WHERE fk.parent_object_id = OBJECT_ID(N'dbo.ExamSnapshotQuestions')
              AND fk.name = N'FK_ExamSnapshotQuestions_ExamResults_ResultId'
              AND fk.referenced_object_id = OBJECT_ID(N'dbo.ExamResults')
              AND fk.delete_referential_action = 1 -- CASCADE
              AND fk.is_disabled = 0
              AND fk.is_not_trusted = 0
              AND c1.name = N'ResultId'
              AND c2.name = N'ResultId'
              AND (SELECT COUNT(*) FROM sys.foreign_key_columns fkc2 WHERE fkc2.constraint_object_id = fk.object_id) = 1
        )
        BEGIN
            RAISERROR(N'[Task 2A.3] Foreign Key FK_ExamSnapshotQuestions_ExamResults_ResultId khong ton tai, sai ON DELETE CASCADE hoac bi disable/untrusted.', 16, 1);
        END;

        -- Kiem tra Check Constraints tren ExamSnapshotQuestions (active & trusted)
        IF NOT EXISTS (
            SELECT 1 FROM sys.check_constraints cc
            WHERE cc.parent_object_id = OBJECT_ID(N'dbo.ExamSnapshotQuestions')
              AND cc.name = N'CK_ExamSnapshotQuestions_CorrectOption'
              AND cc.is_disabled = 0
              AND cc.is_not_trusted = 0
              AND REPLACE(REPLACE(REPLACE(cc.definition, N' ', N''), N'(', N''), N')', N'')
                  IN (
                      N'[CorrectOption]=''D''OR[CorrectOption]=''C''OR[CorrectOption]=''B''OR[CorrectOption]=''A''',
                      N'[CorrectOption]=''A''OR[CorrectOption]=''B''OR[CorrectOption]=''C''OR[CorrectOption]=''D'''
                  )
        )
        BEGIN
            RAISERROR(N'[Task 2A.3] Check constraint CK_ExamSnapshotQuestions_CorrectOption thieu, sai bieu thuc hoac bi disable/untrusted.', 16, 1);
        END;

        IF NOT EXISTS (
            SELECT 1 FROM sys.check_constraints cc
            WHERE cc.parent_object_id = OBJECT_ID(N'dbo.ExamSnapshotQuestions')
              AND cc.name = N'CK_ExamSnapshotQuestions_QuestionOrder'
              AND cc.is_disabled = 0
              AND cc.is_not_trusted = 0
              AND REPLACE(REPLACE(REPLACE(cc.definition, N' ', N''), N'(', N''), N')', N'') = N'[QuestionOrder]>0'
        )
        BEGIN
            RAISERROR(N'[Task 2A.3] Check constraint CK_ExamSnapshotQuestions_QuestionOrder thieu, sai bieu thuc hoac bi disable/untrusted.', 16, 1);
        END;
    END;

    -- 2.1. UQ_ExamSnapshotQuestions_Result_Question (UNIQUE NONCLUSTERED: ResultId, QuestionId, khong included cols)
    IF NOT EXISTS (
        SELECT 1 FROM sys.indexes
        WHERE object_id = OBJECT_ID(N'dbo.ExamSnapshotQuestions')
          AND name = N'UQ_ExamSnapshotQuestions_Result_Question'
    )
    BEGIN
        EXEC sys.sp_executesql N'
            CREATE UNIQUE NONCLUSTERED INDEX [UQ_ExamSnapshotQuestions_Result_Question]
                ON dbo.ExamSnapshotQuestions ([ResultId] ASC, [QuestionId] ASC);
        ';
    END
    ELSE IF NOT EXISTS (
        SELECT 1 FROM sys.indexes i
        WHERE i.object_id = OBJECT_ID(N'dbo.ExamSnapshotQuestions')
          AND i.name = N'UQ_ExamSnapshotQuestions_Result_Question'
          AND i.type = 2 -- NONCLUSTERED
          AND i.is_unique = 1
          AND i.is_disabled = 0
          AND i.has_filter = 0
          AND (
              SELECT COUNT(*)
              FROM sys.index_columns ic_k
              WHERE ic_k.object_id = i.object_id AND ic_k.index_id = i.index_id AND ic_k.is_included_column = 0
          ) = 2
          AND NOT EXISTS (
              SELECT 1
              FROM sys.index_columns ic_inc
              WHERE ic_inc.object_id = i.object_id AND ic_inc.index_id = i.index_id AND ic_inc.is_included_column = 1
          )
          AND (
              SELECT STRING_AGG(col.name, N',') WITHIN GROUP (ORDER BY ic.key_ordinal)
              FROM sys.index_columns ic
              JOIN sys.columns col ON ic.object_id = col.object_id AND ic.column_id = col.column_id
              WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0
          ) = N'ResultId,QuestionId'
    )
    BEGIN
        RAISERROR(N'[Task 2A.3] Index UQ_ExamSnapshotQuestions_Result_Question da ton tai nhung sai cau truc (yeu cau UNIQUE NONCLUSTERED (ResultId, QuestionId), active, khong included cols).', 16, 1);
    END;

    -- 2.2. UQ_ExamSnapshotQuestions_Result_Order (UNIQUE NONCLUSTERED: ResultId, QuestionOrder, khong included cols)
    IF NOT EXISTS (
        SELECT 1 FROM sys.indexes
        WHERE object_id = OBJECT_ID(N'dbo.ExamSnapshotQuestions')
          AND name = N'UQ_ExamSnapshotQuestions_Result_Order'
    )
    BEGIN
        EXEC sys.sp_executesql N'
            CREATE UNIQUE NONCLUSTERED INDEX [UQ_ExamSnapshotQuestions_Result_Order]
                ON dbo.ExamSnapshotQuestions ([ResultId] ASC, [QuestionOrder] ASC);
        ';
    END
    ELSE IF NOT EXISTS (
        SELECT 1 FROM sys.indexes i
        WHERE i.object_id = OBJECT_ID(N'dbo.ExamSnapshotQuestions')
          AND i.name = N'UQ_ExamSnapshotQuestions_Result_Order'
          AND i.type = 2 -- NONCLUSTERED
          AND i.is_unique = 1
          AND i.is_disabled = 0
          AND i.has_filter = 0
          AND (
              SELECT COUNT(*)
              FROM sys.index_columns ic_k
              WHERE ic_k.object_id = i.object_id AND ic_k.index_id = i.index_id AND ic_k.is_included_column = 0
          ) = 2
          AND NOT EXISTS (
              SELECT 1
              FROM sys.index_columns ic_inc
              WHERE ic_inc.object_id = i.object_id AND ic_inc.index_id = i.index_id AND ic_inc.is_included_column = 1
          )
          AND (
              SELECT STRING_AGG(col.name, N',') WITHIN GROUP (ORDER BY ic.key_ordinal)
              FROM sys.index_columns ic
              JOIN sys.columns col ON ic.object_id = col.object_id AND ic.column_id = col.column_id
              WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0
          ) = N'ResultId,QuestionOrder'
    )
    BEGIN
        RAISERROR(N'[Task 2A.3] Index UQ_ExamSnapshotQuestions_Result_Order da ton tai nhung sai cau truc (yeu cau UNIQUE NONCLUSTERED (ResultId, QuestionOrder), active, khong included cols).', 16, 1);
    END;

    -- 2.3. IX_ExamSnapshotQuestions_ResultId (NON-UNIQUE NONCLUSTERED: ResultId, khong included cols)
    IF NOT EXISTS (
        SELECT 1 FROM sys.indexes
        WHERE object_id = OBJECT_ID(N'dbo.ExamSnapshotQuestions')
          AND name = N'IX_ExamSnapshotQuestions_ResultId'
    )
    BEGIN
        EXEC sys.sp_executesql N'
            CREATE NONCLUSTERED INDEX [IX_ExamSnapshotQuestions_ResultId]
                ON dbo.ExamSnapshotQuestions ([ResultId] ASC);
        ';
    END
    ELSE IF NOT EXISTS (
        SELECT 1 FROM sys.indexes i
        WHERE i.object_id = OBJECT_ID(N'dbo.ExamSnapshotQuestions')
          AND i.name = N'IX_ExamSnapshotQuestions_ResultId'
          AND i.type = 2 -- NONCLUSTERED
          AND i.is_unique = 0
          AND i.is_disabled = 0
          AND i.has_filter = 0
          AND (
              SELECT COUNT(*)
              FROM sys.index_columns ic_k
              WHERE ic_k.object_id = i.object_id AND ic_k.index_id = i.index_id AND ic_k.is_included_column = 0
          ) = 1
          AND NOT EXISTS (
              SELECT 1
              FROM sys.index_columns ic_inc
              WHERE ic_inc.object_id = i.object_id AND ic_inc.index_id = i.index_id AND ic_inc.is_included_column = 1
          )
          AND (
              SELECT STRING_AGG(col.name, N',') WITHIN GROUP (ORDER BY ic.key_ordinal)
              FROM sys.index_columns ic
              JOIN sys.columns col ON ic.object_id = col.object_id AND ic.column_id = col.column_id
              WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0
          ) = N'ResultId'
    )
    BEGIN
        RAISERROR(N'[Task 2A.3] Index IX_ExamSnapshotQuestions_ResultId da ton tai nhung sai cau truc (yeu cau NON-UNIQUE NONCLUSTERED (ResultId), active, khong included cols).', 16, 1);
    END;

    COMMIT TRANSACTION;
    PRINT N'[Task 2A.3] Hoan tat xac minh/tao schema ExamSnapshotQuestions va metadata ExamResults.';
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
-- PHAN 3: TRUY VAN XAC MINH SAU KHI CHAY (CHI DOC)
-- ============================================================================
SELECT
    c.TABLE_NAME,
    c.COLUMN_NAME,
    c.DATA_TYPE,
    c.CHARACTER_MAXIMUM_LENGTH,
    c.NUMERIC_PRECISION,
    c.NUMERIC_SCALE,
    c.IS_NULLABLE,
    c.COLUMN_DEFAULT
FROM INFORMATION_SCHEMA.COLUMNS c
WHERE (c.TABLE_NAME = 'ExamResults' AND c.COLUMN_NAME IN (
        'SnapshotVersion', 'ScoringVersion', 'TotalQuestions',
        'CorrectAnswers', 'Percentage', 'TimeLimitMinutes'
      ))
   OR c.TABLE_NAME = 'ExamSnapshotQuestions'
ORDER BY c.TABLE_NAME, c.ORDINAL_POSITION;

SELECT
    t.name AS TableName,
    i.name AS IndexName,
    i.type_desc AS IndexType,
    i.is_unique,
    i.is_primary_key,
    i.is_disabled,
    STRING_AGG(CASE WHEN ic.is_included_column = 0 THEN col.name END, ',')
        WITHIN GROUP (ORDER BY ic.key_ordinal) AS KeyColumns,
    SUM(CASE WHEN ic.is_included_column = 1 THEN 1 ELSE 0 END) AS IncludedColumnCount
FROM sys.indexes i
JOIN sys.tables t ON i.object_id = t.object_id
JOIN sys.index_columns ic ON i.object_id = ic.object_id AND i.index_id = ic.index_id
JOIN sys.columns col ON ic.object_id = col.object_id AND ic.column_id = col.column_id
WHERE t.name IN ('ExamSnapshotQuestions', 'ExamResults', 'UserAnswers')
  AND i.type > 0
GROUP BY t.name, i.name, i.type_desc, i.is_unique, i.is_primary_key, i.is_disabled
ORDER BY t.name, i.name;

SELECT
    fk.name AS FK_Name,
    OBJECT_NAME(fk.parent_object_id) AS ChildTable,
    OBJECT_NAME(fk.referenced_object_id) AS ParentTable,
    fk.delete_referential_action_desc AS OnDelete,
    fk.is_disabled,
    fk.is_not_trusted
FROM sys.foreign_keys fk
WHERE OBJECT_NAME(fk.parent_object_id) IN ('ExamSnapshotQuestions', 'ExamResults', 'UserAnswers')
ORDER BY ChildTable, FK_Name;

SELECT
    cc.name AS CheckConstraintName,
    OBJECT_NAME(cc.parent_object_id) AS TableName,
    cc.is_disabled,
    cc.is_not_trusted,
    cc.definition
FROM sys.check_constraints cc
WHERE OBJECT_NAME(cc.parent_object_id) IN ('ExamSnapshotQuestions', 'ExamResults', 'UserAnswers')
ORDER BY TableName, CheckConstraintName;

IF COL_LENGTH(N'dbo.ExamResults', N'SnapshotVersion') IS NOT NULL
   AND COL_LENGTH(N'dbo.ExamResults', N'ScoringVersion') IS NOT NULL
   AND COL_LENGTH(N'dbo.ExamResults', N'TotalQuestions') IS NOT NULL
   AND COL_LENGTH(N'dbo.ExamResults', N'CorrectAnswers') IS NOT NULL
   AND COL_LENGTH(N'dbo.ExamResults', N'Percentage') IS NOT NULL
   AND COL_LENGTH(N'dbo.ExamResults', N'TimeLimitMinutes') IS NOT NULL
BEGIN
    EXEC sys.sp_executesql N'
        SELECT
            ResultId,
            ExamId,
            UserId,
            Score,
            Status,
            SnapshotVersion,
            ScoringVersion,
            TotalQuestions,
            CorrectAnswers,
            Percentage,
            TimeLimitMinutes
        FROM dbo.ExamResults
        ORDER BY ResultId;
    ';
END
ELSE
BEGIN
    RAISERROR(N'[Verification] Bo qua SELECT ExamResults metadata vi cac cot moi chua ton tai (Batch 1 chua thanh cong).', 10, 1);
END;
GO
