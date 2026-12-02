/*
===============================================================================
Task 6.2: Normalize Historical ExamResults (Idempotent)
Target Database : QuizSystemDB (SQL Server)
Approved Scope  : ONLY ResultId IN (1, 3, 4, 32)
  - ResultId = 1  -> Score = 3.00, Percentage = 30.00, ScoringVersion = 'SCALE10_RETROACTIVE_APPROVED'
  - ResultId = 3  -> Score = 3.16, Percentage = 31.58, ScoringVersion = 'SCALE10_RETROACTIVE'
  - ResultId = 4  -> Score = 0.00, Percentage = 0.00,  ScoringVersion = 'SCALE10_RETROACTIVE'
  - ResultId = 32 -> Score = 5.00, Percentage = 50.00, ScoringVersion = 'SCALE10_RETROACTIVE'

Safety Rules:
  - ResultId = 10 khong ton tai, khong tao hoac thay the.
  - Giu nguyen TotalQuestions = NULL, CorrectAnswers = NULL.
  - Giu nguyen SnapshotVersion = 0, Status = 'Submitted'.
  - Khong thay doi ExamId, UserId, UserAnswers, UQ_OneAttempt.
  - Khong chuan hoa bat ky ResultId nao khac (bao gom 33, 35, 36, 37, 38, 39, 40).
  - Idempotent: cho phep chay lai an toan neu 4 ban ghi da o trang thai dich.
  - Neu du lieu thuc te khac trang thai goc/dich du kien -> THROW va ROLLBACK.
===============================================================================
*/

SET NOCOUNT ON;
SET XACT_ABORT ON;

-- ============================================================================
-- PHAN 0: KIEM TRA TIEN DIEU KIEN DATABASE & SCHEMA
-- ============================================================================
DECLARE @CurrentDb SYSNAME = DB_NAME();
IF @CurrentDb <> N'QuizSystemDB'
BEGIN
    THROW 50001, N'[Task 6.2] Vui long chay script tren database QuizSystemDB.', 1;
END;

IF OBJECT_ID(N'dbo.ExamResults', N'U') IS NULL
BEGIN
    THROW 50002, N'[Task 6.2] Khong tim thay bang dbo.ExamResults.', 1;
END;

-- Kiem tra kieu du lieu va nullability cua cac cot lien quan tren dbo.ExamResults
IF NOT EXISTS (
    SELECT 1 FROM sys.columns
    WHERE object_id = OBJECT_ID(N'dbo.ExamResults') AND name = N'ResultId'
      AND TYPE_NAME(user_type_id) = N'int' AND is_nullable = 0
)
OR NOT EXISTS (
    SELECT 1 FROM sys.columns
    WHERE object_id = OBJECT_ID(N'dbo.ExamResults') AND name = N'Score'
      AND TYPE_NAME(user_type_id) = N'float' AND is_nullable = 1
)
OR NOT EXISTS (
    SELECT 1 FROM sys.columns
    WHERE object_id = OBJECT_ID(N'dbo.ExamResults') AND name = N'Percentage'
      AND TYPE_NAME(user_type_id) = N'decimal' AND precision = 5 AND scale = 2 AND is_nullable = 1
)
OR NOT EXISTS (
    SELECT 1 FROM sys.columns
    WHERE object_id = OBJECT_ID(N'dbo.ExamResults') AND name = N'ScoringVersion'
      AND TYPE_NAME(user_type_id) = N'varchar' AND max_length = 30 AND is_nullable = 1
)
OR NOT EXISTS (
    SELECT 1 FROM sys.columns
    WHERE object_id = OBJECT_ID(N'dbo.ExamResults') AND name = N'SnapshotVersion'
      AND TYPE_NAME(user_type_id) = N'int' AND is_nullable = 0
)
OR NOT EXISTS (
    SELECT 1 FROM sys.columns
    WHERE object_id = OBJECT_ID(N'dbo.ExamResults') AND name = N'Status'
      AND TYPE_NAME(user_type_id) = N'varchar' AND max_length = 20 AND is_nullable = 0
)
OR NOT EXISTS (
    SELECT 1 FROM sys.columns
    WHERE object_id = OBJECT_ID(N'dbo.ExamResults') AND name = N'TotalQuestions'
      AND TYPE_NAME(user_type_id) = N'int' AND is_nullable = 1
)
OR NOT EXISTS (
    SELECT 1 FROM sys.columns
    WHERE object_id = OBJECT_ID(N'dbo.ExamResults') AND name = N'CorrectAnswers'
      AND TYPE_NAME(user_type_id) = N'int' AND is_nullable = 1
)
BEGIN
    THROW 50003, N'[Task 6.2] Cau truc cot tren dbo.ExamResults khong khop schema mong doi.', 1;
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.ExamResults')
      AND name = N'UQ_OneAttempt'
      AND is_unique = 1
      AND is_disabled = 0
)
BEGIN
    THROW 50004, N'[Task 6.2] Thieu hoac vo hieu hoa unique index UQ_OneAttempt tren dbo.ExamResults.', 1;
END;

IF EXISTS (SELECT 1 FROM dbo.ExamResults WHERE ResultId = 10)
BEGIN
    THROW 50005, N'[Task 6.2] Phat hien ResultId = 10 ton tai ngoai du kien. Dung script de kiem tra.', 1;
END;

-- ============================================================================
-- PHAN 1: DOI CHIEU DU LIEU TRUOC KHI CAP NHAT (CHI DOC)
-- ============================================================================
SELECT
    N'BEFORE' AS AuditPhase,
    ResultId,
    ExamId,
    UserId,
    Score,
    Percentage,
    ScoringVersion,
    SnapshotVersion,
    Status,
    TotalQuestions,
    CorrectAnswers
FROM dbo.ExamResults
WHERE ResultId IN (1, 3, 4, 32)
ORDER BY ResultId;

DECLARE @Targets TABLE (
    ResultId              INT           NOT NULL PRIMARY KEY,
    ExpectedExamId        INT           NOT NULL,
    ExpectedUserId        INT           NOT NULL,
    ExpectedOriginalScore DECIMAL(10,2) NOT NULL,
    TargetScore           DECIMAL(10,2) NOT NULL,
    TargetPercentage      DECIMAL(5,2)  NOT NULL,
    TargetScoringVersion  VARCHAR(30)   NOT NULL
);

INSERT INTO @Targets (
    ResultId, ExpectedExamId, ExpectedUserId,
    ExpectedOriginalScore, TargetScore, TargetPercentage, TargetScoringVersion
)
VALUES
    (1,  2003, 2, 1.66, 3.00, 30.00, 'SCALE10_RETROACTIVE_APPROVED'),
    (3,  1006, 2, 8.00, 3.16, 31.58, 'SCALE10_RETROACTIVE'),
    (4,  1008, 2, 0.00, 0.00,  0.00, 'SCALE10_RETROACTIVE'),
    (32, 3007, 3, 4.00, 5.00, 50.00, 'SCALE10_RETROACTIVE');

DECLARE @BeforeSnapshot TABLE (
    ResultId        INT          NOT NULL PRIMARY KEY,
    ExamId          INT          NOT NULL,
    UserId          INT          NOT NULL,
    OldScore        FLOAT        NULL,
    OldPercentage   DECIMAL(5,2) NULL,
    OldScoringVer   VARCHAR(30)  NULL,
    SnapshotVersion INT          NOT NULL,
    Status          VARCHAR(20)  NOT NULL,
    TotalQuestions  INT          NULL,
    CorrectAnswers  INT          NULL,
    IsOriginalState BIT          NOT NULL,
    IsTargetState   BIT          NOT NULL
);

-- ============================================================================
-- PHAN 2: XAC MINH TOAN VEN VA CAP NHAT TRONG TRANSACTION
-- ============================================================================
BEGIN TRY
    BEGIN TRANSACTION;

    INSERT INTO @BeforeSnapshot (
        ResultId, ExamId, UserId, OldScore, OldPercentage, OldScoringVer,
        SnapshotVersion, Status, TotalQuestions, CorrectAnswers,
        IsOriginalState, IsTargetState
    )
    SELECT
        er.ResultId,
        er.ExamId,
        er.UserId,
        er.Score,
        er.Percentage,
        er.ScoringVersion,
        er.SnapshotVersion,
        er.Status,
        er.TotalQuestions,
        er.CorrectAnswers,
        CASE
            WHEN er.ExamId = t.ExpectedExamId
             AND er.UserId = t.ExpectedUserId
             AND er.SnapshotVersion = 0
             AND er.Status = 'Submitted'
             AND er.TotalQuestions IS NULL
             AND er.CorrectAnswers IS NULL
             AND er.ScoringVersion IS NULL
             AND er.Percentage IS NULL
             AND er.Score IS NOT NULL
             AND ABS(er.Score - CAST(t.ExpectedOriginalScore AS FLOAT)) <= 0.000001
            THEN 1 ELSE 0
        END AS IsOriginalState,
        CASE
            WHEN er.ExamId = t.ExpectedExamId
             AND er.UserId = t.ExpectedUserId
             AND er.SnapshotVersion = 0
             AND er.Status = 'Submitted'
             AND er.TotalQuestions IS NULL
             AND er.CorrectAnswers IS NULL
             AND er.ScoringVersion = t.TargetScoringVersion
             AND er.Percentage = t.TargetPercentage
             AND er.Score IS NOT NULL
             AND CAST(ROUND(er.Score, 2) AS DECIMAL(10,2)) = t.TargetScore
            THEN 1 ELSE 0
        END AS IsTargetState
    FROM dbo.ExamResults er WITH (UPDLOCK, HOLDLOCK)
    INNER JOIN @Targets t ON er.ResultId = t.ResultId;

    -- 2.1. Phai tim thay du 4 ban ghi muc tieu
    IF (SELECT COUNT(*) FROM @BeforeSnapshot) <> 4
    BEGIN
        THROW 50010, N'[Task 6.2] Thieu mot hoac nhieu ban ghi trong danh sach ResultId (1, 3, 4, 32). Rollback.', 1;
    END;

    -- 2.2. Moi ban ghi bat buoc phai o dung trang thai goc hoac dung trang thai dich (idempotent)
    IF EXISTS (
        SELECT 1
        FROM @BeforeSnapshot
        WHERE SnapshotVersion <> 0
           OR Status <> 'Submitted'
           OR TotalQuestions IS NOT NULL
           OR CorrectAnswers IS NOT NULL
           OR (IsOriginalState = 0 AND IsTargetState = 0)
    )
    BEGIN
        THROW 50011, N'[Task 6.2] Du lieu hien tai khong khop trang thai goc hoac trang thai dich duoc phe duyet. Rollback.', 1;
    END;

    DECLARE @PendingUpdateCount INT = (
        SELECT COUNT(*) FROM @BeforeSnapshot WHERE IsOriginalState = 1
    );

    IF @PendingUpdateCount > 0
    BEGIN
        UPDATE er
        SET
            er.Score = CAST(t.TargetScore AS FLOAT),
            er.Percentage = t.TargetPercentage,
            er.ScoringVersion = t.TargetScoringVersion
        FROM dbo.ExamResults er
        INNER JOIN @Targets t ON er.ResultId = t.ResultId
        INNER JOIN @BeforeSnapshot b ON er.ResultId = b.ResultId
        WHERE b.IsOriginalState = 1
          AND er.SnapshotVersion = 0
          AND er.Status = 'Submitted'
          AND er.ScoringVersion IS NULL;

        IF @@ROWCOUNT <> @PendingUpdateCount
        BEGIN
            THROW 50012, N'[Task 6.2] So dong UPDATE khong khop so ban ghi du kien. Rollback.', 1;
        END;
    END;

    -- 2.3. Hau kiem sau UPDATE truoc khi COMMIT
    IF (
        SELECT COUNT(*)
        FROM dbo.ExamResults er
        INNER JOIN @Targets t ON er.ResultId = t.ResultId
        WHERE er.ExamId = t.ExpectedExamId
          AND er.UserId = t.ExpectedUserId
          AND er.SnapshotVersion = 0
          AND er.Status = 'Submitted'
          AND er.TotalQuestions IS NULL
          AND er.CorrectAnswers IS NULL
          AND er.ScoringVersion = t.TargetScoringVersion
          AND er.Percentage = t.TargetPercentage
          AND er.Score IS NOT NULL
          AND CAST(ROUND(er.Score, 2) AS DECIMAL(10,2)) = t.TargetScore
    ) <> 4
    BEGIN
        THROW 50013, N'[Task 6.2] Hau kiem that bai: du lieu sau UPDATE khong khop gia tri muc tieu. Rollback.', 1;
    END;

    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0
        ROLLBACK TRANSACTION;

    THROW;
END CATCH;

-- ============================================================================
-- PHAN 3: DOI CHIEU SAU KHI CAP NHAT (CHI DOC)
-- ============================================================================
SELECT
    N'AFTER_COMPARE' AS AuditPhase,
    b.ResultId,
    er.ExamId,
    er.UserId,
    b.OldScore,
    er.Score AS NewScore,
    b.OldPercentage,
    er.Percentage AS NewPercentage,
    b.OldScoringVer,
    er.ScoringVersion AS NewScoringVersion,
    er.SnapshotVersion,
    er.Status,
    er.TotalQuestions,
    er.CorrectAnswers
FROM dbo.ExamResults er
INNER JOIN @BeforeSnapshot b ON er.ResultId = b.ResultId
ORDER BY er.ResultId;
GO
