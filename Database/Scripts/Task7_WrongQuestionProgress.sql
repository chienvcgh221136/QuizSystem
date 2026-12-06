/*
===============================================================================
Task 7: WrongQuestionProgress Schema & RCSI Script (Idempotent)
Target Database : QuizSystemDB (or isolated test copy)
Safety Rules    :
  - Bat READ_COMMITTED_SNAPSHOT ON bang WITH NO_WAIT ngoai transaction (tuyet doi khong WITH ROLLBACK IMMEDIATE).
  - Idempotent: Kiem tra ton tai truoc khi tao bang/index/constraint.
  - Structural Validation: Neu bang/index/constraint da ton tai nhung sai cau truc,
    bao loi va rollback ngay; khong tu y sua/xoa object sai lech.
  - Khong thay doi du lieu lich su (ExamResults, UserAnswers, ExamSnapshotQuestions).
===============================================================================
*/

SET NOCOUNT ON;
SET XACT_ABORT ON;

-- ============================================================================
-- PHAN 0: KIEM TRA TIEN DIEU KIEN & BAT RCSI NGOAI TRANSACTION
-- ============================================================================
IF OBJECT_ID(N'dbo.Users', N'U') IS NULL
BEGIN
    RAISERROR(N'[Task 7] Thieu bang dbo.Users. Dung script.', 16, 1);
    RETURN;
END;

IF EXISTS (
    SELECT 1
    FROM sys.databases
    WHERE database_id = DB_ID()
      AND is_read_committed_snapshot_on = 0
)
BEGIN
    ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT ON WITH NO_WAIT;
    PRINT N'[Task 7] Da bat READ_COMMITTED_SNAPSHOT ON.';
END;
GO

-- ============================================================================
-- PHAN 1: TAO VA XAC MINH CAU TRUC BANG dbo.WrongQuestionProgress
-- ============================================================================
SET NOCOUNT ON;
SET XACT_ABORT ON;

BEGIN TRY
    BEGIN TRANSACTION;

    IF OBJECT_ID(N'dbo.WrongQuestionProgress', N'U') IS NULL
    BEGIN
        CREATE TABLE [dbo].[WrongQuestionProgress] (
            [ProgressId]         INT IDENTITY(1,1) NOT NULL,
            [UserId]             INT NOT NULL,
            [QuestionId]         INT NOT NULL,
            [IsMastered]         BIT NOT NULL CONSTRAINT [DF_WrongQuestionProgress_IsMastered] DEFAULT ((0)),
            [IsDismissed]        BIT NOT NULL CONSTRAINT [DF_WrongQuestionProgress_IsDismissed] DEFAULT ((0)),
            [LastMissedResultId] INT NULL,
            [LastMissedAt]       DATETIME2 NULL,
            [MasteredAt]         DATETIME2 NULL,
            [DismissedAt]        DATETIME2 NULL,
            [LastAttemptAt]      DATETIME2 NULL,
            [AttemptCount]       INT NOT NULL CONSTRAINT [DF_WrongQuestionProgress_AttemptCount] DEFAULT ((0)),

            CONSTRAINT [PK_WrongQuestionProgress] PRIMARY KEY CLUSTERED ([ProgressId] ASC),
            CONSTRAINT [FK_WrongQuestionProgress_Users_UserId]
                FOREIGN KEY ([UserId]) REFERENCES [dbo].[Users]([UserId]) ON DELETE NO ACTION,
            CONSTRAINT [CK_WrongQuestionProgress_AttemptCount]
                CHECK ([AttemptCount] >= (0)),
            CONSTRAINT [CK_WrongQuestionProgress_DismissRequiresMastered]
                CHECK ([IsDismissed] = (0) OR [IsMastered] = (1))
        );
    END
    ELSE
    BEGIN
        DECLARE @ExpectedCols TABLE (
            ColName    SYSNAME NOT NULL,
            DataType   SYSNAME NOT NULL,
            MaxLen     SMALLINT NOT NULL,
            PrecVal    TINYINT NOT NULL,
            ScaleVal   TINYINT NOT NULL,
            IsNullable BIT NOT NULL,
            IsIdentity BIT NOT NULL
        );

        INSERT INTO @ExpectedCols (ColName, DataType, MaxLen, PrecVal, ScaleVal, IsNullable, IsIdentity)
        VALUES
            (N'ProgressId',         N'int',       4, 10, 0, 0, 1),
            (N'UserId',             N'int',       4, 10, 0, 0, 0),
            (N'QuestionId',         N'int',       4, 10, 0, 0, 0),
            (N'IsMastered',         N'bit',       1,  1, 0, 0, 0),
            (N'IsDismissed',        N'bit',       1,  1, 0, 0, 0),
            (N'LastMissedResultId', N'int',       4, 10, 0, 1, 0),
            (N'LastMissedAt',       N'datetime2', 8, 27, 7, 1, 0),
            (N'MasteredAt',         N'datetime2', 8, 27, 7, 1, 0),
            (N'DismissedAt',        N'datetime2', 8, 27, 7, 1, 0),
            (N'LastAttemptAt',      N'datetime2', 8, 27, 7, 1, 0),
            (N'AttemptCount',       N'int',       4, 10, 0, 0, 0);

        IF EXISTS (
            SELECT 1
            FROM @ExpectedCols e
            LEFT JOIN sys.columns c
                ON c.object_id = OBJECT_ID(N'dbo.WrongQuestionProgress')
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
            RAISERROR(N'[Task 7] Bang dbo.WrongQuestionProgress da ton tai nhung thieu cot hoac sai kieu du lieu/nullability/identity.', 16, 1);
        END;

        IF NOT EXISTS (
            SELECT 1 FROM sys.columns c
            JOIN sys.default_constraints dc ON c.default_object_id = dc.object_id
            WHERE c.object_id = OBJECT_ID(N'dbo.WrongQuestionProgress') AND c.name = N'IsMastered'
              AND REPLACE(REPLACE(REPLACE(dc.definition, N' ', N''), N'(', N''), N')', N'') = N'0'
        )
            RAISERROR(N'[Task 7] Cot WrongQuestionProgress.IsMastered thieu hoac sai DEFAULT 0.', 16, 1);

        IF NOT EXISTS (
            SELECT 1 FROM sys.columns c
            JOIN sys.default_constraints dc ON c.default_object_id = dc.object_id
            WHERE c.object_id = OBJECT_ID(N'dbo.WrongQuestionProgress') AND c.name = N'IsDismissed'
              AND REPLACE(REPLACE(REPLACE(dc.definition, N' ', N''), N'(', N''), N')', N'') = N'0'
        )
            RAISERROR(N'[Task 7] Cot WrongQuestionProgress.IsDismissed thieu hoac sai DEFAULT 0.', 16, 1);

        IF NOT EXISTS (
            SELECT 1 FROM sys.columns c
            JOIN sys.default_constraints dc ON c.default_object_id = dc.object_id
            WHERE c.object_id = OBJECT_ID(N'dbo.WrongQuestionProgress') AND c.name = N'AttemptCount'
              AND REPLACE(REPLACE(REPLACE(dc.definition, N' ', N''), N'(', N''), N')', N'') = N'0'
        )
            RAISERROR(N'[Task 7] Cot WrongQuestionProgress.AttemptCount thieu hoac sai DEFAULT 0.', 16, 1);

        IF NOT EXISTS (
            SELECT 1
            FROM sys.key_constraints kc
            JOIN sys.indexes i ON kc.parent_object_id = i.object_id AND kc.unique_index_id = i.index_id
            WHERE kc.parent_object_id = OBJECT_ID(N'dbo.WrongQuestionProgress')
              AND kc.type = 'PK'
              AND kc.name = N'PK_WrongQuestionProgress'
              AND i.type = 1
              AND i.is_disabled = 0
              AND (
                  SELECT STRING_AGG(col.name, N',') WITHIN GROUP (ORDER BY ic.key_ordinal)
                  FROM sys.index_columns ic
                  JOIN sys.columns col ON ic.object_id = col.object_id AND ic.column_id = col.column_id
                  WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0
              ) = N'ProgressId'
        )
            RAISERROR(N'[Task 7] Primary Key PK_WrongQuestionProgress sai ten, bi disable hoac sai cot khoa.', 16, 1);

        IF NOT EXISTS (
            SELECT 1
            FROM sys.foreign_keys fk
            JOIN sys.foreign_key_columns fkc ON fk.object_id = fkc.constraint_object_id
            JOIN sys.columns c1 ON fkc.parent_object_id = c1.object_id AND fkc.parent_column_id = c1.column_id
            JOIN sys.columns c2 ON fkc.referenced_object_id = c2.object_id AND fkc.referenced_column_id = c2.column_id
            WHERE fk.parent_object_id = OBJECT_ID(N'dbo.WrongQuestionProgress')
              AND fk.name = N'FK_WrongQuestionProgress_Users_UserId'
              AND fk.referenced_object_id = OBJECT_ID(N'dbo.Users')
              AND fk.delete_referential_action = 0
              AND fk.is_disabled = 0
              AND fk.is_not_trusted = 0
              AND c1.name = N'UserId' AND c2.name = N'UserId'
              AND (SELECT COUNT(*) FROM sys.foreign_key_columns fkc2 WHERE fkc2.constraint_object_id = fk.object_id) = 1
        )
            RAISERROR(N'[Task 7] Foreign Key FK_WrongQuestionProgress_Users_UserId thieu, sai ON DELETE NO ACTION hoac bi disable/untrusted.', 16, 1);

        IF NOT EXISTS (
            SELECT 1 FROM sys.check_constraints cc
            WHERE cc.parent_object_id = OBJECT_ID(N'dbo.WrongQuestionProgress')
              AND cc.name = N'CK_WrongQuestionProgress_AttemptCount'
              AND cc.is_disabled = 0 AND cc.is_not_trusted = 0
              AND REPLACE(REPLACE(REPLACE(cc.definition, N' ', N''), N'(', N''), N')', N'') = N'[AttemptCount]>=0'
        )
            RAISERROR(N'[Task 7] Check constraint CK_WrongQuestionProgress_AttemptCount thieu hoac sai.', 16, 1);

        IF NOT EXISTS (
            SELECT 1 FROM sys.check_constraints cc
            WHERE cc.parent_object_id = OBJECT_ID(N'dbo.WrongQuestionProgress')
              AND cc.name = N'CK_WrongQuestionProgress_DismissRequiresMastered'
              AND cc.is_disabled = 0 AND cc.is_not_trusted = 0
              AND REPLACE(REPLACE(REPLACE(cc.definition, N' ', N''), N'(', N''), N')', N'') IN (
                  N'[IsDismissed]=0OR[IsMastered]=1',
                  N'[IsMastered]=1OR[IsDismissed]=0'
              )
        )
            RAISERROR(N'[Task 7] Check constraint CK_WrongQuestionProgress_DismissRequiresMastered thieu hoac sai.', 16, 1);
    END;

    IF NOT EXISTS (
        SELECT 1 FROM sys.indexes
        WHERE object_id = OBJECT_ID(N'dbo.WrongQuestionProgress')
          AND name = N'UQ_WrongQuestionProgress_User_Question'
    )
    BEGIN
        EXEC sys.sp_executesql N'
            CREATE UNIQUE NONCLUSTERED INDEX [UQ_WrongQuestionProgress_User_Question]
                ON [dbo].[WrongQuestionProgress] ([UserId] ASC, [QuestionId] ASC);
        ';
    END
    ELSE IF NOT EXISTS (
        SELECT 1 FROM sys.indexes i
        WHERE i.object_id = OBJECT_ID(N'dbo.WrongQuestionProgress')
          AND i.name = N'UQ_WrongQuestionProgress_User_Question'
          AND i.type = 2
          AND i.is_unique = 1
          AND i.is_disabled = 0
          AND i.has_filter = 0
          AND NOT EXISTS (SELECT 1 FROM sys.index_columns ic_inc WHERE ic_inc.object_id = i.object_id AND ic_inc.index_id = i.index_id AND ic_inc.is_included_column = 1)
          AND (
              SELECT STRING_AGG(col.name, N',') WITHIN GROUP (ORDER BY ic.key_ordinal)
              FROM sys.index_columns ic
              JOIN sys.columns col ON ic.object_id = col.object_id AND ic.column_id = col.column_id
              WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0
          ) = N'UserId,QuestionId'
    )
        RAISERROR(N'[Task 7] Index UQ_WrongQuestionProgress_User_Question da ton tai nhung sai cau truc.', 16, 1);

    IF NOT EXISTS (
        SELECT 1 FROM sys.indexes
        WHERE object_id = OBJECT_ID(N'dbo.WrongQuestionProgress')
          AND name = N'IX_WrongQuestionProgress_User_Mastered_Dismissed'
    )
    BEGIN
        EXEC sys.sp_executesql N'
            CREATE NONCLUSTERED INDEX [IX_WrongQuestionProgress_User_Mastered_Dismissed]
                ON [dbo].[WrongQuestionProgress] ([UserId] ASC, [IsMastered] ASC, [IsDismissed] ASC);
        ';
    END
    ELSE IF NOT EXISTS (
        SELECT 1 FROM sys.indexes i
        WHERE i.object_id = OBJECT_ID(N'dbo.WrongQuestionProgress')
          AND i.name = N'IX_WrongQuestionProgress_User_Mastered_Dismissed'
          AND i.type = 2
          AND i.is_unique = 0
          AND i.is_disabled = 0
          AND i.has_filter = 0
          AND NOT EXISTS (SELECT 1 FROM sys.index_columns ic_inc WHERE ic_inc.object_id = i.object_id AND ic_inc.index_id = i.index_id AND ic_inc.is_included_column = 1)
          AND (
              SELECT STRING_AGG(col.name, N',') WITHIN GROUP (ORDER BY ic.key_ordinal)
              FROM sys.index_columns ic
              JOIN sys.columns col ON ic.object_id = col.object_id AND ic.column_id = col.column_id
              WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0
          ) = N'UserId,IsMastered,IsDismissed'
    )
        RAISERROR(N'[Task 7] Index IX_WrongQuestionProgress_User_Mastered_Dismissed da ton tai nhung sai cau truc.', 16, 1);

    COMMIT TRANSACTION;
    PRINT N'[Task 7] Hoan tat tao/xac minh schema dbo.WrongQuestionProgress.';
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
-- PHAN 2: XAC MINH CHI DOC (RCSI & CAU TRUC)
-- ============================================================================
SELECT name, is_read_committed_snapshot_on
FROM sys.databases
WHERE database_id = DB_ID();
GO
