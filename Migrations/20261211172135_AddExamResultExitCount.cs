using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace QuizApi.Migrations
{
    /// <inheritdoc />
    public partial class AddExamResultExitCount : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
IF EXISTS (SELECT * FROM sys.objects WHERE object_id = OBJECT_ID(N'[dbo].[ExamResults]') AND type in (N'U'))
BEGIN
    IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID(N'[dbo].[ExamResults]') AND name = 'ExitCount')
    BEGIN
        EXEC sys.sp_executesql N'ALTER TABLE [dbo].[ExamResults] ADD [ExitCount] INT NOT NULL CONSTRAINT [DF_ExamResults_ExitCount] DEFAULT ((0));';
    END;

    IF NOT EXISTS (SELECT * FROM sys.check_constraints WHERE parent_object_id = OBJECT_ID(N'[dbo].[ExamResults]') AND name = N'CK_ExamResults_ExitCount')
    BEGIN
        EXEC sys.sp_executesql N'ALTER TABLE [dbo].[ExamResults] ADD CONSTRAINT [CK_ExamResults_ExitCount] CHECK ([ExitCount] >= 0);';
    END;
END;
");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
IF EXISTS (SELECT * FROM sys.check_constraints WHERE parent_object_id = OBJECT_ID(N'[dbo].[ExamResults]') AND name = N'CK_ExamResults_ExitCount')
BEGIN
    ALTER TABLE [dbo].[ExamResults] DROP CONSTRAINT [CK_ExamResults_ExitCount];
END;

IF EXISTS (SELECT * FROM sys.default_constraints WHERE parent_object_id = OBJECT_ID(N'[dbo].[ExamResults]') AND name = N'DF_ExamResults_ExitCount')
BEGIN
    ALTER TABLE [dbo].[ExamResults] DROP CONSTRAINT [DF_ExamResults_ExitCount];
END;

IF EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID(N'[dbo].[ExamResults]') AND name = 'ExitCount')
BEGIN
    ALTER TABLE [dbo].[ExamResults] DROP COLUMN [ExitCount];
END;
");
        }
    }
}
