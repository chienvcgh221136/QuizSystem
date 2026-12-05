/*
===============================================================================
Pre-EF Baseline Script for Legacy DBs: 20260603141832_SyncTeamCode
Purpose:
  - Chay TRUOC `dotnet ef database update` tren cac ban sao QuizSystemDB cu duoc tao
    truc tiep qua SSMS/script va chua co dong `20260603141832_SyncTeamCode` trong
    `dbo.__EFMigrationsHistory`.
  - Bat READ_COMMITTED_SNAPSHOT ON (WITH NO_WAIT, ngoai transaction).
  - Neu `20260603141832_SyncTeamCode` da ton tai trong `__EFMigrationsHistory` -> bo qua.
  - Chi duoc phep tao `__EFMigrationsHistory` (neu chua co) va chen baseline
    `20260603141832_SyncTeamCode` SAU KHI xac minh day du bang, cot va PK cua
    8 bang nen tuong ung hop le voi SyncTeamCode hoac schema nang cap hop le.
===============================================================================
*/

SET NOCOUNT ON;
SET XACT_ABORT ON;

IF EXISTS (
    SELECT 1
    FROM sys.databases
    WHERE database_id = DB_ID()
      AND is_read_committed_snapshot_on = 0
)
BEGIN
    ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT ON WITH NO_WAIT;
    PRINT N'[PreEF_Baseline] Da bat READ_COMMITTED_SNAPSHOT ON.';
END;
GO

SET NOCOUNT ON;
SET XACT_ABORT ON;

BEGIN TRY
    BEGIN TRANSACTION;

    IF OBJECT_ID(N'dbo.__EFMigrationsHistory', N'U') IS NOT NULL
       AND EXISTS (
           SELECT 1
           FROM [dbo].[__EFMigrationsHistory]
           WHERE [MigrationId] = N'20260603141832_SyncTeamCode'
       )
    BEGIN
        PRINT N'[PreEF_Baseline] Migration 20260603141832_SyncTeamCode da ton tai trong __EFMigrationsHistory. Bo qua.';
        COMMIT TRANSACTION;
        RETURN;
    END;

    -- 1) Xac minh du 8 bang nen
    IF OBJECT_ID(N'dbo.Users', N'U') IS NULL
       OR OBJECT_ID(N'dbo.QuestionBank', N'U') IS NULL
       OR OBJECT_ID(N'dbo.Exams', N'U') IS NULL
       OR OBJECT_ID(N'dbo.ExamQuestions', N'U') IS NULL
       OR OBJECT_ID(N'dbo.ExamResults', N'U') IS NULL
       OR OBJECT_ID(N'dbo.UserAnswers', N'U') IS NULL
       OR OBJECT_ID(N'dbo.ChatMessages', N'U') IS NULL
       OR OBJECT_ID(N'dbo.Notifications', N'U') IS NULL
    BEGIN
        RAISERROR(N'[PreEF_Baseline] Thieu 1 trong 8 bang nen (Users/QuestionBank/Exams/ExamQuestions/ExamResults/UserAnswers/ChatMessages/Notifications). Hay chay dotnet ef database update truc tiep.', 16, 1);
    END;

    -- 2) Xac minh day du cot va kieu du lieu cua 8 bang nen (chap nhan ca kieu SyncTeamCode lan kieu da chuan hoa)
    DECLARE @ExpectedCols TABLE (
        TableName SysName NOT NULL,
        ColName   SysName NOT NULL,
        ValidTypes NVARCHAR(100) NOT NULL
    );

    INSERT INTO @ExpectedCols (TableName, ColName, ValidTypes) VALUES
        -- Users
        (N'Users', N'UserId',       N'int'),
        (N'Users', N'Username',     N'varchar,nvarchar'),
        (N'Users', N'PasswordHash', N'varchar,nvarchar'),
        (N'Users', N'FullName',     N'nvarchar'),
        (N'Users', N'Email',        N'nvarchar'),
        (N'Users', N'Role',         N'varchar,nvarchar'),
        (N'Users', N'IsActive',     N'bit'),
        (N'Users', N'CreatedAt',    N'datetime,datetime2'),
        -- QuestionBank
        (N'QuestionBank', N'QuestionId',       N'int'),
        (N'QuestionBank', N'Category',         N'nvarchar'),
        (N'QuestionBank', N'Level',            N'nvarchar'),
        (N'QuestionBank', N'Content',          N'nvarchar'),
        (N'QuestionBank', N'OptionA',          N'nvarchar'),
        (N'QuestionBank', N'OptionB',          N'nvarchar'),
        (N'QuestionBank', N'OptionC',          N'nvarchar'),
        (N'QuestionBank', N'OptionD',          N'nvarchar'),
        (N'QuestionBank', N'CorrectOption',    N'char,nvarchar'),
        (N'QuestionBank', N'Explanation',      N'nvarchar'),
        (N'QuestionBank', N'ImageUrl',         N'nvarchar'),
        (N'QuestionBank', N'ScorePerQuestion', N'float'),
        (N'QuestionBank', N'IsActive',         N'bit'),
        (N'QuestionBank', N'CreatedAt',        N'datetime,datetime2'),
        -- Exams
        (N'Exams', N'ExamId',      N'int'),
        (N'Exams', N'Title',       N'nvarchar'),
        (N'Exams', N'Description', N'nvarchar'),
        (N'Exams', N'Category',    N'nvarchar'),
        (N'Exams', N'Level',       N'nvarchar'),
        (N'Exams', N'TimeLimit',   N'int'),
        (N'Exams', N'TotalScore',  N'float'),
        (N'Exams', N'Status',      N'varchar,nvarchar'),
        (N'Exams', N'CreatedBy',   N'varchar,nvarchar'),
        (N'Exams', N'CreatedAt',   N'datetime,datetime2'),
        (N'Exams', N'ApprovedBy',  N'int'),
        (N'Exams', N'ApprovedAt',  N'datetime,datetime2'),
        -- ExamQuestions
        (N'ExamQuestions', N'ExamId',     N'int'),
        (N'ExamQuestions', N'QuestionId', N'int'),
        (N'ExamQuestions', N'OrderIndex', N'int'),
        -- ExamResults
        (N'ExamResults', N'ResultId',   N'int'),
        (N'ExamResults', N'ExamId',     N'int'),
        (N'ExamResults', N'UserId',     N'int'),
        (N'ExamResults', N'StartTime',  N'datetime,datetime2'),
        (N'ExamResults', N'SubmitTime', N'datetime,datetime2'),
        (N'ExamResults', N'Score',      N'float'),
        (N'ExamResults', N'Status',     N'varchar,nvarchar'),
        -- UserAnswers
        (N'UserAnswers', N'AnswerId',       N'int'),
        (N'UserAnswers', N'ResultId',       N'int'),
        (N'UserAnswers', N'QuestionId',     N'int'),
        (N'UserAnswers', N'SelectedOption', N'char,nvarchar'),
        (N'UserAnswers', N'IsCorrect',      N'bit'),
        (N'UserAnswers', N'AnsweredAt',     N'datetime,datetime2'),
        -- ChatMessages
        (N'ChatMessages', N'MessageId',   N'int'),
        (N'ChatMessages', N'Username',    N'nvarchar'),
        (N'ChatMessages', N'UserMessage', N'nvarchar'),
        (N'ChatMessages', N'AiResponse',  N'nvarchar'),
        (N'ChatMessages', N'SentAt',      N'datetime2'),
        (N'ChatMessages', N'Metadata',    N'nvarchar'),
        -- Notifications
        (N'Notifications', N'NotificationId', N'int'),
        (N'Notifications', N'Title',          N'nvarchar'),
        (N'Notifications', N'Message',        N'nvarchar'),
        (N'Notifications', N'Type',           N'nvarchar'),
        (N'Notifications', N'TargetId',       N'int'),
        (N'Notifications', N'IsRead',         N'bit'),
        (N'Notifications', N'CreatedAt',      N'datetime2'),
        (N'Notifications', N'UserId',         N'int');

    IF EXISTS (
        SELECT 1
        FROM @ExpectedCols e
        LEFT JOIN sys.columns c
            ON c.object_id = OBJECT_ID(N'dbo.' + e.TableName)
           AND c.name = e.ColName
        WHERE c.column_id IS NULL
           OR CHARINDEX(N',' + TYPE_NAME(c.user_type_id) + N',', N',' + e.ValidTypes + N',') = 0
    )
    BEGIN
        RAISERROR(N'[PreEF_Baseline] Cau truc cot cua 8 bang nen khong khop voi SyncTeamCode hoac schema nang cap hop le.', 16, 1);
    END;

    -- 3) Xac minh Primary Key cua 8 bang nen
    DECLARE @ExpectedPks TABLE (
        TableName SYSNAME NOT NULL,
        ValidKeyCols NVARCHAR(100) NOT NULL
    );
    INSERT INTO @ExpectedPks (TableName, ValidKeyCols) VALUES
        (N'Users',         N'|UserId|'),
        (N'QuestionBank',  N'|QuestionId|'),
        (N'Exams',         N'|ExamId|'),
        (N'ExamQuestions', N'|ExamId,QuestionId|'),
        (N'ExamResults',   N'|ResultId|'),
        (N'UserAnswers',   N'|AnswerId|ResultId,QuestionId|'),
        (N'ChatMessages',  N'|MessageId|'),
        (N'Notifications', N'|NotificationId|');

    IF EXISTS (
        SELECT 1
        FROM @ExpectedPks ep
        WHERE NOT EXISTS (
            SELECT 1
            FROM sys.key_constraints kc
            JOIN sys.indexes i ON kc.parent_object_id = i.object_id AND kc.unique_index_id = i.index_id
            WHERE kc.parent_object_id = OBJECT_ID(N'dbo.' + ep.TableName)
              AND kc.type = 'PK'
              AND i.is_disabled = 0
              AND CHARINDEX(
                    N'|' + (
                        SELECT STRING_AGG(col.name, N',') WITHIN GROUP (ORDER BY ic.key_ordinal)
                        FROM sys.index_columns ic
                        JOIN sys.columns col ON ic.object_id = col.object_id AND ic.column_id = col.column_id
                        WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0
                    ) + N'|',
                    ep.ValidKeyCols
                  ) > 0
        )
    )
    BEGIN
        RAISERROR(N'[PreEF_Baseline] Primary Key cua 1 trong 8 bang nen khong khop voi SyncTeamCode hoac schema nang cap hop le.', 16, 1);
    END;

    -- 4) Tao __EFMigrationsHistory (neu chua co) va chen baseline 20260603141832_SyncTeamCode
    IF OBJECT_ID(N'dbo.__EFMigrationsHistory', N'U') IS NULL
    BEGIN
        CREATE TABLE [dbo].[__EFMigrationsHistory] (
            [MigrationId]    NVARCHAR(150) NOT NULL,
            [ProductVersion] NVARCHAR(32) NOT NULL,
            CONSTRAINT [PK___EFMigrationsHistory] PRIMARY KEY CLUSTERED ([MigrationId] ASC)
        );
    END;

    INSERT INTO [dbo].[__EFMigrationsHistory] ([MigrationId], [ProductVersion])
    VALUES (N'20260603141832_SyncTeamCode', N'9.0.0');

    COMMIT TRANSACTION;
    PRINT N'[PreEF_Baseline] Da xac minh cau truc 8 bang nen va chen baseline 20260603141832_SyncTeamCode thanh cong.';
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
