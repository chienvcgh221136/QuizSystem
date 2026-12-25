using System;
using System.Collections.Generic;
using Microsoft.Data.Sqlite;

namespace QuizApi.Tests
{
    internal static class TestSqliteSchemaHelper
    {
        public static SqliteConnection CreateFullConnection()
        {
            var connection = new SqliteConnection("DataSource=:memory:");
            connection.Open();

            using var cmd = connection.CreateCommand();
            cmd.CommandText = @"
                PRAGMA foreign_keys = ON;

                CREATE TABLE Users (
                    UserId INTEGER PRIMARY KEY AUTOINCREMENT,
                    Username TEXT NOT NULL UNIQUE,
                    PasswordHash TEXT NOT NULL,
                    FullName TEXT NOT NULL,
                    Email TEXT NULL,
                    Role TEXT NOT NULL CHECK (Role IN ('User', 'Admin')),
                    IsActive INTEGER NOT NULL DEFAULT 1,
                    CreatedAt TEXT NOT NULL
                );

                CREATE TABLE QuestionBank (
                    QuestionId INTEGER PRIMARY KEY AUTOINCREMENT,
                    Category TEXT NOT NULL,
                    Level TEXT NOT NULL,
                    Content TEXT NOT NULL,
                    OptionA TEXT NOT NULL,
                    OptionB TEXT NOT NULL,
                    OptionC TEXT NULL,
                    OptionD TEXT NULL,
                    CorrectOption TEXT NOT NULL,
                    Explanation TEXT NULL,
                    ImageUrl TEXT NULL,
                    ScorePerQuestion REAL NOT NULL DEFAULT 1.0,
                    IsActive INTEGER NOT NULL DEFAULT 1,
                    CreatedAt TEXT NOT NULL
                );

                CREATE TABLE Exams (
                    ExamId INTEGER PRIMARY KEY AUTOINCREMENT,
                    Title TEXT NOT NULL,
                    Description TEXT NULL,
                    Category TEXT NULL,
                    Level TEXT NULL,
                    TimeLimit INTEGER NOT NULL,
                    TotalScore REAL NOT NULL,
                    Status TEXT NOT NULL CHECK (Status IN ('Draft', 'Published', 'Archived')),
                    AccessMode TEXT NOT NULL DEFAULT 'Public' CHECK (AccessMode IN ('Public', 'Assigned')),
                    CreatedBy TEXT NOT NULL,
                    CreatedAt TEXT NOT NULL,
                    ApprovedBy INTEGER NULL,
                    ApprovedAt TEXT NULL,
                    FOREIGN KEY (ApprovedBy) REFERENCES Users(UserId) ON DELETE NO ACTION
                );

                CREATE TABLE ExamQuestions (
                    ExamId INTEGER NOT NULL,
                    QuestionId INTEGER NOT NULL,
                    OrderIndex INTEGER NOT NULL DEFAULT 0,
                    PRIMARY KEY (ExamId, QuestionId),
                    FOREIGN KEY (ExamId) REFERENCES Exams(ExamId) ON DELETE CASCADE,
                    FOREIGN KEY (QuestionId) REFERENCES QuestionBank(QuestionId) ON DELETE NO ACTION
                );

                CREATE TABLE ExamResults (
                    ResultId INTEGER PRIMARY KEY AUTOINCREMENT,
                    ExamId INTEGER NOT NULL,
                    UserId INTEGER NOT NULL,
                    StartTime TEXT NOT NULL,
                    SubmitTime TEXT NULL,
                    Score REAL NULL,
                    Status TEXT NOT NULL CHECK (Status IN ('In_Progress', 'Submitted', 'Expired')),
                    SnapshotVersion INTEGER NOT NULL DEFAULT 0,
                    ScoringVersion TEXT NULL,
                    TotalQuestions INTEGER NULL,
                    CorrectAnswers INTEGER NULL,
                    Percentage TEXT NULL,
                    TimeLimitMinutes INTEGER NULL,
                    ExitCount INTEGER NOT NULL DEFAULT 0,
                    AssignmentId INTEGER NULL,
                    EffectiveDeadline TEXT NULL,
                    UNIQUE (UserId, ExamId),
                    FOREIGN KEY (ExamId) REFERENCES Exams(ExamId) ON DELETE NO ACTION,
                    FOREIGN KEY (UserId) REFERENCES Users(UserId) ON DELETE NO ACTION
                );

                CREATE TABLE UserAnswers (
                    AnswerId INTEGER NOT NULL DEFAULT 0,
                    ResultId INTEGER NOT NULL,
                    QuestionId INTEGER NOT NULL,
                    SelectedOption TEXT NULL,
                    IsCorrect INTEGER NOT NULL DEFAULT 0,
                    AnsweredAt TEXT NULL,
                    PRIMARY KEY (ResultId, QuestionId),
                    FOREIGN KEY (ResultId) REFERENCES ExamResults(ResultId) ON DELETE CASCADE
                );

                CREATE TABLE ExamSnapshotQuestions (
                    SnapshotQuestionId INTEGER PRIMARY KEY AUTOINCREMENT,
                    ResultId INTEGER NOT NULL,
                    ExamId INTEGER NOT NULL,
                    QuestionId INTEGER NOT NULL,
                    QuestionContent TEXT NOT NULL,
                    OptionA TEXT NOT NULL,
                    OptionB TEXT NOT NULL,
                    OptionC TEXT NULL,
                    OptionD TEXT NULL,
                    CorrectOption TEXT NOT NULL,
                    QuestionOrder INTEGER NOT NULL,
                    ImageUrl TEXT NULL,
                    Explanation TEXT NULL,
                    SnapshotVersion INTEGER NOT NULL DEFAULT 1,
                    CreatedAt TEXT NOT NULL,
                    FOREIGN KEY (ResultId) REFERENCES ExamResults(ResultId) ON DELETE CASCADE
                );

                CREATE TABLE TutorConversations (
                    ConversationId INTEGER PRIMARY KEY AUTOINCREMENT,
                    UserId INTEGER NOT NULL,
                    Title TEXT NOT NULL DEFAULT 'Hội thoại mới',
                    CreatedAt TEXT NOT NULL,
                    UpdatedAt TEXT NOT NULL,
                    FOREIGN KEY (UserId) REFERENCES Users(UserId) ON DELETE NO ACTION
                );
                CREATE INDEX IX_TutorConversations_UserId_UpdatedAt
                    ON TutorConversations(UserId, UpdatedAt);

                CREATE TABLE ChatMessages (
                    MessageId INTEGER PRIMARY KEY AUTOINCREMENT,
                    Username TEXT NOT NULL,
                    UserMessage TEXT NOT NULL,
                    AiResponse TEXT NOT NULL,
                    SentAt TEXT NOT NULL,
                    Metadata TEXT NULL,
                    ConversationId INTEGER NULL,
                    Feedback INTEGER NULL CHECK (Feedback IS NULL OR Feedback IN (-1, 1)),
                    FOREIGN KEY (ConversationId) REFERENCES TutorConversations(ConversationId) ON DELETE NO ACTION
                );
                CREATE INDEX IX_ChatMessages_ConversationId_SentAt
                    ON ChatMessages(ConversationId, SentAt, MessageId);

                CREATE TABLE Notifications (
                    NotificationId INTEGER PRIMARY KEY AUTOINCREMENT,
                    Title TEXT NOT NULL,
                    Message TEXT NOT NULL,
                    Type TEXT NOT NULL DEFAULT 'Exam',
                    TargetId INTEGER NULL,
                    AssignmentId INTEGER NULL,
                    IsRead INTEGER NOT NULL DEFAULT 0,
                    CreatedAt TEXT NOT NULL,
                    UserId INTEGER NULL
                );

                CREATE TABLE WrongQuestionProgress (
                    ProgressId INTEGER PRIMARY KEY AUTOINCREMENT,
                    UserId INTEGER NOT NULL,
                    QuestionId INTEGER NOT NULL,
                    IsMastered INTEGER NOT NULL DEFAULT 0,
                    IsDismissed INTEGER NOT NULL DEFAULT 0,
                    LastMissedResultId INTEGER NULL,
                    LastMissedAt TEXT NULL,
                    MasteredAt TEXT NULL,
                    DismissedAt TEXT NULL,
                    LastAttemptAt TEXT NULL,
                    AttemptCount INTEGER NOT NULL DEFAULT 0,
                    UNIQUE (UserId, QuestionId),
                    FOREIGN KEY (UserId) REFERENCES Users(UserId) ON DELETE NO ACTION
                );
            ";
            cmd.ExecuteNonQuery();

            EnsureAssignmentSchema(connection);
            return connection;
        }

        public static void EnsureAssignmentSchema(SqliteConnection connection)
        {
            if (TableExists(connection, "Exams") && !ColumnExists(connection, "Exams", "AccessMode"))
            {
                Exec(connection, "ALTER TABLE Exams ADD COLUMN AccessMode TEXT NOT NULL DEFAULT 'Public';");
            }

            if (TableExists(connection, "ExamResults"))
            {
                if (!ColumnExists(connection, "ExamResults", "AssignmentId"))
                {
                    Exec(connection, "ALTER TABLE ExamResults ADD COLUMN AssignmentId INTEGER NULL;");
                }
                if (!ColumnExists(connection, "ExamResults", "EffectiveDeadline"))
                {
                    Exec(connection, "ALTER TABLE ExamResults ADD COLUMN EffectiveDeadline TEXT NULL;");
                }
            }

            if (TableExists(connection, "Notifications") && !ColumnExists(connection, "Notifications", "AssignmentId"))
            {
                Exec(connection, "ALTER TABLE Notifications ADD COLUMN AssignmentId INTEGER NULL;");
            }

            Exec(connection, @"
                CREATE TABLE IF NOT EXISTS TutorConversations (
                    ConversationId INTEGER PRIMARY KEY AUTOINCREMENT,
                    UserId INTEGER NOT NULL,
                    Title TEXT NOT NULL DEFAULT 'Hội thoại mới',
                    CreatedAt TEXT NOT NULL,
                    UpdatedAt TEXT NOT NULL,
                    FOREIGN KEY (UserId) REFERENCES Users(UserId) ON DELETE NO ACTION
                );
                CREATE INDEX IF NOT EXISTS IX_TutorConversations_UserId_UpdatedAt
                    ON TutorConversations(UserId, UpdatedAt);
            ");

            if (TableExists(connection, "ChatMessages"))
            {
                if (!ColumnExists(connection, "ChatMessages", "ConversationId"))
                {
                    Exec(connection, "ALTER TABLE ChatMessages ADD COLUMN ConversationId INTEGER NULL;");
                }
                if (!ColumnExists(connection, "ChatMessages", "Feedback"))
                {
                    Exec(connection, "ALTER TABLE ChatMessages ADD COLUMN Feedback INTEGER NULL;");
                }
            }

            Exec(connection, @"
                CREATE TABLE IF NOT EXISTS StudentGroups (
                    GroupId INTEGER PRIMARY KEY AUTOINCREMENT,
                    Name TEXT NOT NULL,
                    NormalizedName TEXT NOT NULL,
                    Description TEXT NULL,
                    IsActive INTEGER NOT NULL DEFAULT 1,
                    CreatedBy INTEGER NOT NULL,
                    CreatedAt TEXT NOT NULL,
                    UpdatedAt TEXT NULL,
                    DeletedBy INTEGER NULL,
                    DeletedAt TEXT NULL,
                    CHECK ((IsActive = 1 AND DeletedAt IS NULL) OR (IsActive = 0 AND DeletedAt IS NOT NULL)),
                    FOREIGN KEY (CreatedBy) REFERENCES Users(UserId) ON DELETE NO ACTION,
                    FOREIGN KEY (DeletedBy) REFERENCES Users(UserId) ON DELETE NO ACTION
                );
                CREATE UNIQUE INDEX IF NOT EXISTS UQ_StudentGroups_NormalizedName_Active
                    ON StudentGroups(NormalizedName) WHERE IsActive = 1;

                CREATE TABLE IF NOT EXISTS StudentGroupMembers (
                    MemberId INTEGER PRIMARY KEY AUTOINCREMENT,
                    GroupId INTEGER NOT NULL,
                    UserId INTEGER NOT NULL,
                    IsActive INTEGER NOT NULL DEFAULT 1,
                    AddedBy INTEGER NULL,
                    AddedAt TEXT NOT NULL,
                    RemovedBy INTEGER NULL,
                    RemovedAt TEXT NULL,
                    CHECK ((IsActive = 1 AND RemovedAt IS NULL) OR (IsActive = 0 AND RemovedAt IS NOT NULL)),
                    FOREIGN KEY (GroupId) REFERENCES StudentGroups(GroupId) ON DELETE NO ACTION,
                    FOREIGN KEY (UserId) REFERENCES Users(UserId) ON DELETE NO ACTION,
                    FOREIGN KEY (AddedBy) REFERENCES Users(UserId) ON DELETE NO ACTION,
                    FOREIGN KEY (RemovedBy) REFERENCES Users(UserId) ON DELETE NO ACTION
                );
                CREATE UNIQUE INDEX IF NOT EXISTS UQ_StudentGroupMembers_Group_User_Active
                    ON StudentGroupMembers(GroupId, UserId) WHERE IsActive = 1;

                CREATE TABLE IF NOT EXISTS ExamAssignments (
                    AssignmentId INTEGER PRIMARY KEY AUTOINCREMENT,
                    ExamId INTEGER NOT NULL,
                    Title TEXT NULL,
                    OpenAt TEXT NULL,
                    DueAt TEXT NULL,
                    IsActive INTEGER NOT NULL DEFAULT 1,
                    CreatedBy INTEGER NOT NULL,
                    CreatedAt TEXT NOT NULL,
                    UpdatedAt TEXT NULL,
                    CancelledBy INTEGER NULL,
                    CancelledAt TEXT NULL,
                    CHECK (OpenAt IS NULL OR DueAt IS NULL OR DueAt > OpenAt),
                    CHECK ((IsActive = 1 AND CancelledAt IS NULL) OR (IsActive = 0 AND CancelledAt IS NOT NULL)),
                    FOREIGN KEY (ExamId) REFERENCES Exams(ExamId) ON DELETE NO ACTION,
                    FOREIGN KEY (CreatedBy) REFERENCES Users(UserId) ON DELETE NO ACTION,
                    FOREIGN KEY (CancelledBy) REFERENCES Users(UserId) ON DELETE NO ACTION
                );

                CREATE TABLE IF NOT EXISTS ExamAssignmentTargets (
                    TargetId INTEGER PRIMARY KEY AUTOINCREMENT,
                    AssignmentId INTEGER NOT NULL,
                    TargetType TEXT NOT NULL CHECK (TargetType IN ('Group', 'User')),
                    GroupId INTEGER NULL,
                    UserId INTEGER NULL,
                    CHECK ((TargetType = 'Group' AND GroupId IS NOT NULL AND UserId IS NULL)
                        OR (TargetType = 'User' AND UserId IS NOT NULL AND GroupId IS NULL)),
                    FOREIGN KEY (AssignmentId) REFERENCES ExamAssignments(AssignmentId) ON DELETE CASCADE,
                    FOREIGN KEY (GroupId) REFERENCES StudentGroups(GroupId) ON DELETE NO ACTION,
                    FOREIGN KEY (UserId) REFERENCES Users(UserId) ON DELETE NO ACTION
                );
                CREATE UNIQUE INDEX IF NOT EXISTS UQ_ExamAssignmentTargets_Assignment_Group
                    ON ExamAssignmentTargets(AssignmentId, GroupId) WHERE GroupId IS NOT NULL;
                CREATE UNIQUE INDEX IF NOT EXISTS UQ_ExamAssignmentTargets_Assignment_User
                    ON ExamAssignmentTargets(AssignmentId, UserId) WHERE UserId IS NOT NULL;

                CREATE TABLE IF NOT EXISTS ExamAssignmentRecipients (
                    RecipientId INTEGER PRIMARY KEY AUTOINCREMENT,
                    AssignmentId INTEGER NOT NULL,
                    UserId INTEGER NOT NULL,
                    SourceType TEXT NOT NULL CHECK (SourceType IN ('Group', 'Direct', 'Both')),
                    IsActive INTEGER NOT NULL DEFAULT 1,
                    GrantedAt TEXT NOT NULL,
                    RevokedAt TEXT NULL,
                    RevokedReason TEXT NULL,
                    CHECK ((IsActive = 1 AND RevokedAt IS NULL) OR (IsActive = 0 AND RevokedAt IS NOT NULL)),
                    UNIQUE (AssignmentId, UserId),
                    FOREIGN KEY (AssignmentId) REFERENCES ExamAssignments(AssignmentId) ON DELETE NO ACTION,
                    FOREIGN KEY (UserId) REFERENCES Users(UserId) ON DELETE NO ACTION
                );

                CREATE TABLE IF NOT EXISTS ExamAssignmentRecipientHistory (
                    HistoryId INTEGER PRIMARY KEY AUTOINCREMENT,
                    RecipientId INTEGER NOT NULL,
                    Action TEXT NOT NULL CHECK (Action IN ('Granted', 'Revoked', 'SourceChanged')),
                    PreviousSourceType TEXT NULL CHECK (PreviousSourceType IS NULL OR PreviousSourceType IN ('Group', 'Direct', 'Both')),
                    NewSourceType TEXT NULL CHECK (NewSourceType IS NULL OR NewSourceType IN ('Group', 'Direct', 'Both')),
                    Reason TEXT NULL,
                    ChangedBy INTEGER NULL,
                    ChangedAt TEXT NOT NULL,
                    FOREIGN KEY (RecipientId) REFERENCES ExamAssignmentRecipients(RecipientId) ON DELETE NO ACTION,
                    FOREIGN KEY (ChangedBy) REFERENCES Users(UserId) ON DELETE NO ACTION
                );

                CREATE TABLE IF NOT EXISTS ExamResultAssignmentLinks (
                    LinkId INTEGER PRIMARY KEY AUTOINCREMENT,
                    ResultId INTEGER NOT NULL,
                    AssignmentId INTEGER NOT NULL,
                    CreatedAt TEXT NOT NULL,
                    UNIQUE (ResultId, AssignmentId),
                    FOREIGN KEY (ResultId) REFERENCES ExamResults(ResultId) ON DELETE NO ACTION,
                    FOREIGN KEY (AssignmentId) REFERENCES ExamAssignments(AssignmentId) ON DELETE NO ACTION
                );
            ");
        }

        private static void Exec(SqliteConnection connection, string sql)
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }

        private static bool TableExists(SqliteConnection connection, string tableName)
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $name;";
            cmd.Parameters.AddWithValue("$name", tableName);
            return Convert.ToInt32(cmd.ExecuteScalar()) > 0;
        }

        private static bool ColumnExists(SqliteConnection connection, string tableName, string columnName)
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = $"PRAGMA table_info({tableName});";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (string.Equals(reader.GetString(1), columnName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }
    }
}
