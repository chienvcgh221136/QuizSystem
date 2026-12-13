using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace QuizApi.Migrations
{
    /// <inheritdoc />
    public partial class AddExamAssignmentsAndStudentGroups : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "AssignmentId",
                table: "Notifications",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AccessMode",
                table: "Exams",
                type: "varchar(20)",
                maxLength: 20,
                nullable: false,
                defaultValueSql: "('Public')");

            migrationBuilder.AddColumn<int>(
                name: "AssignmentId",
                table: "ExamResults",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "EffectiveDeadline",
                table: "ExamResults",
                type: "datetime2",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ExamAssignments",
                columns: table => new
                {
                    AssignmentId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    ExamId = table.Column<int>(type: "int", nullable: false),
                    Title = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    OpenAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    DueAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    IsActive = table.Column<bool>(type: "bit", nullable: false, defaultValueSql: "((1))"),
                    CreatedBy = table.Column<int>(type: "int", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    CancelledBy = table.Column<int>(type: "int", nullable: true),
                    CancelledAt = table.Column<DateTime>(type: "datetime2", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ExamAssignments", x => x.AssignmentId);
                    table.CheckConstraint("CK_ExamAssignments_ActiveCancelledState", "([IsActive] = 1 AND [CancelledAt] IS NULL) OR ([IsActive] = 0 AND [CancelledAt] IS NOT NULL)");
                    table.CheckConstraint("CK_ExamAssignments_DueAfterOpen", "[OpenAt] IS NULL OR [DueAt] IS NULL OR [DueAt] > [OpenAt]");
                    table.ForeignKey(
                        name: "FK_ExamAssignments_Exams_ExamId",
                        column: x => x.ExamId,
                        principalTable: "Exams",
                        principalColumn: "ExamId");
                    table.ForeignKey(
                        name: "FK_ExamAssignments_Users_CancelledBy",
                        column: x => x.CancelledBy,
                        principalTable: "Users",
                        principalColumn: "UserId");
                    table.ForeignKey(
                        name: "FK_ExamAssignments_Users_CreatedBy",
                        column: x => x.CreatedBy,
                        principalTable: "Users",
                        principalColumn: "UserId");
                });

            // Bảng RevokedTokens có thể đã được khởi tạo trước đó qua Program.cs
            migrationBuilder.Sql(@"
IF OBJECT_ID(N'[dbo].[RevokedTokens]', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[RevokedTokens] (
        [Id] int NOT NULL IDENTITY,
        [Jti] nvarchar(128) NOT NULL,
        [UserId] int NULL,
        [RevokedAtUtc] datetime2 NOT NULL DEFAULT ((sysutcdatetime())),
        [ExpiresAtUtc] datetime2 NOT NULL,
        CONSTRAINT [PK_RevokedTokens] PRIMARY KEY ([Id])
    );
END;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'[dbo].[RevokedTokens]') AND name = N'IX_RevokedTokens_ExpiresAtUtc')
BEGIN
    CREATE INDEX [IX_RevokedTokens_ExpiresAtUtc] ON [dbo].[RevokedTokens] ([ExpiresAtUtc]);
END;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'[dbo].[RevokedTokens]') AND name = N'UQ_RevokedTokens_Jti')
BEGIN
    CREATE UNIQUE INDEX [UQ_RevokedTokens_Jti] ON [dbo].[RevokedTokens] ([Jti]);
END;");

            migrationBuilder.CreateTable(
                name: "StudentGroups",
                columns: table => new
                {
                    GroupId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    Name = table.Column<string>(type: "nvarchar(120)", maxLength: 120, nullable: false),
                    NormalizedName = table.Column<string>(type: "nvarchar(120)", maxLength: 120, nullable: false),
                    Description = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    IsActive = table.Column<bool>(type: "bit", nullable: false, defaultValueSql: "((1))"),
                    CreatedBy = table.Column<int>(type: "int", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    DeletedBy = table.Column<int>(type: "int", nullable: true),
                    DeletedAt = table.Column<DateTime>(type: "datetime2", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StudentGroups", x => x.GroupId);
                    table.CheckConstraint("CK_StudentGroups_ActiveDeletedState", "([IsActive] = 1 AND [DeletedAt] IS NULL) OR ([IsActive] = 0 AND [DeletedAt] IS NOT NULL)");
                    table.ForeignKey(
                        name: "FK_StudentGroups_Users_CreatedBy",
                        column: x => x.CreatedBy,
                        principalTable: "Users",
                        principalColumn: "UserId");
                    table.ForeignKey(
                        name: "FK_StudentGroups_Users_DeletedBy",
                        column: x => x.DeletedBy,
                        principalTable: "Users",
                        principalColumn: "UserId");
                });

            migrationBuilder.CreateTable(
                name: "ExamAssignmentRecipients",
                columns: table => new
                {
                    RecipientId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    AssignmentId = table.Column<int>(type: "int", nullable: false),
                    UserId = table.Column<int>(type: "int", nullable: false),
                    SourceType = table.Column<string>(type: "varchar(20)", maxLength: 20, nullable: false),
                    IsActive = table.Column<bool>(type: "bit", nullable: false, defaultValueSql: "((1))"),
                    GrantedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    RevokedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    RevokedReason = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ExamAssignmentRecipients", x => x.RecipientId);
                    table.CheckConstraint("CK_ExamAssignmentRecipients_ActiveRevokedState", "([IsActive] = 1 AND [RevokedAt] IS NULL) OR ([IsActive] = 0 AND [RevokedAt] IS NOT NULL)");
                    table.CheckConstraint("CK_ExamAssignmentRecipients_SourceType", "[SourceType] IN ('Group', 'Direct', 'Both')");
                    table.ForeignKey(
                        name: "FK_ExamAssignmentRecipients_ExamAssignments_AssignmentId",
                        column: x => x.AssignmentId,
                        principalTable: "ExamAssignments",
                        principalColumn: "AssignmentId");
                    table.ForeignKey(
                        name: "FK_ExamAssignmentRecipients_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "UserId");
                });

            migrationBuilder.CreateTable(
                name: "ExamResultAssignmentLinks",
                columns: table => new
                {
                    LinkId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    ResultId = table.Column<int>(type: "int", nullable: false),
                    AssignmentId = table.Column<int>(type: "int", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ExamResultAssignmentLinks", x => x.LinkId);
                    table.ForeignKey(
                        name: "FK_ExamResultAssignmentLinks_ExamAssignments_AssignmentId",
                        column: x => x.AssignmentId,
                        principalTable: "ExamAssignments",
                        principalColumn: "AssignmentId");
                    table.ForeignKey(
                        name: "FK_ExamResultAssignmentLinks_ExamResults_ResultId",
                        column: x => x.ResultId,
                        principalTable: "ExamResults",
                        principalColumn: "ResultId");
                });

            migrationBuilder.CreateTable(
                name: "ExamAssignmentTargets",
                columns: table => new
                {
                    TargetId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    AssignmentId = table.Column<int>(type: "int", nullable: false),
                    TargetType = table.Column<string>(type: "varchar(20)", maxLength: 20, nullable: false),
                    GroupId = table.Column<int>(type: "int", nullable: true),
                    UserId = table.Column<int>(type: "int", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ExamAssignmentTargets", x => x.TargetId);
                    table.CheckConstraint("CK_ExamAssignmentTargets_TargetRef", "([TargetType] = 'Group' AND [GroupId] IS NOT NULL AND [UserId] IS NULL) OR ([TargetType] = 'User' AND [UserId] IS NOT NULL AND [GroupId] IS NULL)");
                    table.CheckConstraint("CK_ExamAssignmentTargets_TargetType", "[TargetType] IN ('Group', 'User')");
                    table.ForeignKey(
                        name: "FK_ExamAssignmentTargets_ExamAssignments_AssignmentId",
                        column: x => x.AssignmentId,
                        principalTable: "ExamAssignments",
                        principalColumn: "AssignmentId",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_ExamAssignmentTargets_StudentGroups_GroupId",
                        column: x => x.GroupId,
                        principalTable: "StudentGroups",
                        principalColumn: "GroupId");
                    table.ForeignKey(
                        name: "FK_ExamAssignmentTargets_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "UserId");
                });

            migrationBuilder.CreateTable(
                name: "StudentGroupMembers",
                columns: table => new
                {
                    MemberId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    GroupId = table.Column<int>(type: "int", nullable: false),
                    UserId = table.Column<int>(type: "int", nullable: false),
                    IsActive = table.Column<bool>(type: "bit", nullable: false, defaultValueSql: "((1))"),
                    AddedBy = table.Column<int>(type: "int", nullable: true),
                    AddedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    RemovedBy = table.Column<int>(type: "int", nullable: true),
                    RemovedAt = table.Column<DateTime>(type: "datetime2", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StudentGroupMembers", x => x.MemberId);
                    table.CheckConstraint("CK_StudentGroupMembers_ActiveRemovedState", "([IsActive] = 1 AND [RemovedAt] IS NULL) OR ([IsActive] = 0 AND [RemovedAt] IS NOT NULL)");
                    table.ForeignKey(
                        name: "FK_StudentGroupMembers_StudentGroups_GroupId",
                        column: x => x.GroupId,
                        principalTable: "StudentGroups",
                        principalColumn: "GroupId");
                    table.ForeignKey(
                        name: "FK_StudentGroupMembers_Users_AddedBy",
                        column: x => x.AddedBy,
                        principalTable: "Users",
                        principalColumn: "UserId");
                    table.ForeignKey(
                        name: "FK_StudentGroupMembers_Users_RemovedBy",
                        column: x => x.RemovedBy,
                        principalTable: "Users",
                        principalColumn: "UserId");
                    table.ForeignKey(
                        name: "FK_StudentGroupMembers_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "UserId");
                });

            migrationBuilder.CreateTable(
                name: "ExamAssignmentRecipientHistory",
                columns: table => new
                {
                    HistoryId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    RecipientId = table.Column<int>(type: "int", nullable: false),
                    Action = table.Column<string>(type: "varchar(20)", maxLength: 20, nullable: false),
                    PreviousSourceType = table.Column<string>(type: "varchar(20)", maxLength: 20, nullable: true),
                    NewSourceType = table.Column<string>(type: "varchar(20)", maxLength: 20, nullable: true),
                    Reason = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    ChangedBy = table.Column<int>(type: "int", nullable: true),
                    ChangedAt = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ExamAssignmentRecipientHistory", x => x.HistoryId);
                    table.CheckConstraint("CK_ExamAssignmentRecipientHistory_Action", "[Action] IN ('Granted', 'Revoked', 'SourceChanged')");
                    table.CheckConstraint("CK_ExamAssignmentRecipientHistory_NewSourceType", "[NewSourceType] IS NULL OR [NewSourceType] IN ('Group', 'Direct', 'Both')");
                    table.CheckConstraint("CK_ExamAssignmentRecipientHistory_PreviousSourceType", "[PreviousSourceType] IS NULL OR [PreviousSourceType] IN ('Group', 'Direct', 'Both')");
                    table.ForeignKey(
                        name: "FK_ExamAssignmentRecipientHistory_Recipients_RecipientId",
                        column: x => x.RecipientId,
                        principalTable: "ExamAssignmentRecipients",
                        principalColumn: "RecipientId");
                    table.ForeignKey(
                        name: "FK_ExamAssignmentRecipientHistory_Users_ChangedBy",
                        column: x => x.ChangedBy,
                        principalTable: "Users",
                        principalColumn: "UserId");
                });

            migrationBuilder.CreateIndex(
                name: "IX_Notifications_AssignmentId",
                table: "Notifications",
                column: "AssignmentId");

            migrationBuilder.CreateIndex(
                name: "IX_Notifications_UserId_AssignmentId",
                table: "Notifications",
                columns: new[] { "UserId", "AssignmentId" },
                filter: "[AssignmentId] IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Exams_AccessMode",
                table: "Exams",
                sql: "[AccessMode] IN ('Public', 'Assigned')");

            migrationBuilder.CreateIndex(
                name: "IX_ExamResults_AssignmentId",
                table: "ExamResults",
                column: "AssignmentId");

            migrationBuilder.CreateIndex(
                name: "IX_ExamResults_Status_EffectiveDeadline",
                table: "ExamResults",
                columns: new[] { "Status", "EffectiveDeadline" },
                filter: "[Status] = 'In_Progress' AND [EffectiveDeadline] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ExamResults_Status_StartTime",
                table: "ExamResults",
                columns: new[] { "Status", "StartTime" },
                filter: "[Status] = 'In_Progress' AND [EffectiveDeadline] IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ExamAssignmentRecipientHistory_ChangedBy",
                table: "ExamAssignmentRecipientHistory",
                column: "ChangedBy");

            migrationBuilder.CreateIndex(
                name: "IX_ExamAssignmentRecipientHistory_RecipientId_ChangedAt",
                table: "ExamAssignmentRecipientHistory",
                columns: new[] { "RecipientId", "ChangedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_ExamAssignmentRecipients_AssignmentId_IsActive",
                table: "ExamAssignmentRecipients",
                columns: new[] { "AssignmentId", "IsActive" });

            migrationBuilder.CreateIndex(
                name: "IX_ExamAssignmentRecipients_UserId_IsActive_AssignmentId",
                table: "ExamAssignmentRecipients",
                columns: new[] { "UserId", "IsActive", "AssignmentId" });

            migrationBuilder.CreateIndex(
                name: "UQ_ExamAssignmentRecipients_Assignment_User",
                table: "ExamAssignmentRecipients",
                columns: new[] { "AssignmentId", "UserId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ExamAssignments_CancelledBy",
                table: "ExamAssignments",
                column: "CancelledBy");

            migrationBuilder.CreateIndex(
                name: "IX_ExamAssignments_CreatedBy",
                table: "ExamAssignments",
                column: "CreatedBy");

            migrationBuilder.CreateIndex(
                name: "IX_ExamAssignments_ExamId_IsActive",
                table: "ExamAssignments",
                columns: new[] { "ExamId", "IsActive" });

            migrationBuilder.CreateIndex(
                name: "IX_ExamAssignmentTargets_AssignmentId_TargetType",
                table: "ExamAssignmentTargets",
                columns: new[] { "AssignmentId", "TargetType" });

            migrationBuilder.CreateIndex(
                name: "IX_ExamAssignmentTargets_GroupId_AssignmentId",
                table: "ExamAssignmentTargets",
                columns: new[] { "GroupId", "AssignmentId" },
                filter: "[GroupId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ExamAssignmentTargets_UserId_AssignmentId",
                table: "ExamAssignmentTargets",
                columns: new[] { "UserId", "AssignmentId" },
                filter: "[UserId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "UQ_ExamAssignmentTargets_Assignment_Group",
                table: "ExamAssignmentTargets",
                columns: new[] { "AssignmentId", "GroupId" },
                unique: true,
                filter: "[GroupId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "UQ_ExamAssignmentTargets_Assignment_User",
                table: "ExamAssignmentTargets",
                columns: new[] { "AssignmentId", "UserId" },
                unique: true,
                filter: "[UserId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ExamResultAssignmentLinks_AssignmentId_ResultId",
                table: "ExamResultAssignmentLinks",
                columns: new[] { "AssignmentId", "ResultId" });

            migrationBuilder.CreateIndex(
                name: "UQ_ExamResultAssignmentLinks_Result_Assignment",
                table: "ExamResultAssignmentLinks",
                columns: new[] { "ResultId", "AssignmentId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_StudentGroupMembers_AddedBy",
                table: "StudentGroupMembers",
                column: "AddedBy");

            migrationBuilder.CreateIndex(
                name: "IX_StudentGroupMembers_GroupId_IsActive",
                table: "StudentGroupMembers",
                columns: new[] { "GroupId", "IsActive" });

            migrationBuilder.CreateIndex(
                name: "IX_StudentGroupMembers_RemovedBy",
                table: "StudentGroupMembers",
                column: "RemovedBy");

            migrationBuilder.CreateIndex(
                name: "IX_StudentGroupMembers_UserId_IsActive",
                table: "StudentGroupMembers",
                columns: new[] { "UserId", "IsActive" });

            migrationBuilder.CreateIndex(
                name: "UQ_StudentGroupMembers_Group_User_Active",
                table: "StudentGroupMembers",
                columns: new[] { "GroupId", "UserId" },
                unique: true,
                filter: "[IsActive] = 1");

            migrationBuilder.CreateIndex(
                name: "IX_StudentGroups_CreatedBy",
                table: "StudentGroups",
                column: "CreatedBy");

            migrationBuilder.CreateIndex(
                name: "IX_StudentGroups_DeletedBy",
                table: "StudentGroups",
                column: "DeletedBy");

            migrationBuilder.CreateIndex(
                name: "UQ_StudentGroups_NormalizedName_Active",
                table: "StudentGroups",
                column: "NormalizedName",
                unique: true,
                filter: "[IsActive] = 1");

            migrationBuilder.AddForeignKey(
                name: "FK_ExamResults_ExamAssignments_AssignmentId",
                table: "ExamResults",
                column: "AssignmentId",
                principalTable: "ExamAssignments",
                principalColumn: "AssignmentId");

            migrationBuilder.AddForeignKey(
                name: "FK_Notifications_ExamAssignments_AssignmentId",
                table: "Notifications",
                column: "AssignmentId",
                principalTable: "ExamAssignments",
                principalColumn: "AssignmentId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_ExamResults_ExamAssignments_AssignmentId",
                table: "ExamResults");

            migrationBuilder.DropForeignKey(
                name: "FK_Notifications_ExamAssignments_AssignmentId",
                table: "Notifications");

            migrationBuilder.DropTable(
                name: "ExamAssignmentRecipientHistory");

            migrationBuilder.DropTable(
                name: "ExamAssignmentTargets");

            migrationBuilder.DropTable(
                name: "ExamResultAssignmentLinks");

            migrationBuilder.DropTable(
                name: "StudentGroupMembers");

            migrationBuilder.DropTable(
                name: "ExamAssignmentRecipients");

            migrationBuilder.DropTable(
                name: "StudentGroups");

            migrationBuilder.DropTable(
                name: "ExamAssignments");

            migrationBuilder.DropIndex(
                name: "IX_Notifications_AssignmentId",
                table: "Notifications");

            migrationBuilder.DropIndex(
                name: "IX_Notifications_UserId_AssignmentId",
                table: "Notifications");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Exams_AccessMode",
                table: "Exams");

            migrationBuilder.DropIndex(
                name: "IX_ExamResults_AssignmentId",
                table: "ExamResults");

            migrationBuilder.DropIndex(
                name: "IX_ExamResults_Status_EffectiveDeadline",
                table: "ExamResults");

            migrationBuilder.DropIndex(
                name: "IX_ExamResults_Status_StartTime",
                table: "ExamResults");

            migrationBuilder.DropColumn(
                name: "AssignmentId",
                table: "Notifications");

            migrationBuilder.DropColumn(
                name: "AccessMode",
                table: "Exams");

            migrationBuilder.DropColumn(
                name: "AssignmentId",
                table: "ExamResults");

            migrationBuilder.DropColumn(
                name: "EffectiveDeadline",
                table: "ExamResults");
        }
    }
}
