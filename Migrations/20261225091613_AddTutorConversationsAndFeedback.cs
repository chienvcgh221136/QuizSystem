using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace QuizApi.Migrations
{
    /// <inheritdoc />
    public partial class AddTutorConversationsAndFeedback : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "ConversationId",
                table: "ChatMessages",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<short>(
                name: "Feedback",
                table: "ChatMessages",
                type: "smallint",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "TutorConversations",
                columns: table => new
                {
                    ConversationId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    UserId = table.Column<int>(type: "int", nullable: false),
                    Title = table.Column<string>(type: "nvarchar(160)", maxLength: 160, nullable: false, defaultValueSql: "(N'Hội thoại mới')"),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false, defaultValueSql: "(getdate())"),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2", nullable: false, defaultValueSql: "(getdate())")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TutorConversations", x => x.ConversationId);
                    table.ForeignKey(
                        name: "FK_TutorConversations_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "UserId");
                });

            migrationBuilder.CreateIndex(
                name: "IX_ChatMessages_ConversationId_SentAt",
                table: "ChatMessages",
                columns: new[] { "ConversationId", "SentAt", "MessageId" },
                filter: "[ConversationId] IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ChatMessages_Feedback",
                table: "ChatMessages",
                sql: "[Feedback] IS NULL OR [Feedback] = 1 OR [Feedback] = -1");

            migrationBuilder.CreateIndex(
                name: "IX_TutorConversations_UserId_UpdatedAt",
                table: "TutorConversations",
                columns: new[] { "UserId", "UpdatedAt" });

            migrationBuilder.AddForeignKey(
                name: "FK_ChatMessages_TutorConversations_ConversationId",
                table: "ChatMessages",
                column: "ConversationId",
                principalTable: "TutorConversations",
                principalColumn: "ConversationId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_ChatMessages_TutorConversations_ConversationId",
                table: "ChatMessages");

            migrationBuilder.DropTable(
                name: "TutorConversations");

            migrationBuilder.DropIndex(
                name: "IX_ChatMessages_ConversationId_SentAt",
                table: "ChatMessages");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ChatMessages_Feedback",
                table: "ChatMessages");

            migrationBuilder.DropColumn(
                name: "ConversationId",
                table: "ChatMessages");

            migrationBuilder.DropColumn(
                name: "Feedback",
                table: "ChatMessages");
        }
    }
}
