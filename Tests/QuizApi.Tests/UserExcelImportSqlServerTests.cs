using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ClosedXML.Excel;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using QuizApi.Controllers;
using QuizApi.Models;
using Xunit;

namespace QuizApi.Tests
{
    public class UserExcelImportSqlServerTests
    {
        private const string ConnectionEnvVar = "QUIZ_TEST_SQLSERVER_CONNECTION";
        private const string ExpectedDbEnvVar = "QUIZ_TEST_SQLSERVER_EXPECTED_DATABASE";
        private const string ProductionDbName = "QuizSystemDB";

        private static async Task<string> EnsureSafeIsolatedTestSqlServerAsync()
        {
            string? connectionString = Environment.GetEnvironmentVariable(ConnectionEnvVar);
            string? expectedDb = Environment.GetEnvironmentVariable(ExpectedDbEnvVar);

            Skip.If(
                string.IsNullOrWhiteSpace(connectionString) || string.IsNullOrWhiteSpace(expectedDb),
                $"Bỏ qua SQL Server integration test: Cần thiết lập {ConnectionEnvVar} và {ExpectedDbEnvVar} trỏ tới database test riêng.");

            var builder = new SqlConnectionStringBuilder(connectionString);
            string catalog = builder.InitialCatalog?.Trim() ?? string.Empty;
            string expected = expectedDb!.Trim();

            Assert.False(string.IsNullOrWhiteSpace(catalog));
            Assert.False(string.Equals(catalog, ProductionDbName, StringComparison.OrdinalIgnoreCase),
                $"TUYỆT ĐỐI CẤM chạy test trên {ProductionDbName}.");
            Assert.Equal(expected, catalog, ignoreCase: true);
            Assert.True(
                catalog.StartsWith("QuizApiAskAiTest_", StringComparison.OrdinalIgnoreCase) ||
                catalog.StartsWith("QuizApiTest_", StringComparison.OrdinalIgnoreCase),
                "Database test phải dùng tiền tố QuizApiAskAiTest_ hoặc QuizApiTest_.");

            await using var conn = new SqlConnection(connectionString);
            await conn.OpenAsync();

            await using var dbNameCmd = new SqlCommand("SELECT DB_NAME()", conn);
            var actualDb = Convert.ToString(await dbNameCmd.ExecuteScalarAsync())?.Trim();
            Assert.False(string.Equals(actualDb, ProductionDbName, StringComparison.OrdinalIgnoreCase));
            Assert.Equal(expected, actualDb, ignoreCase: true);

            return connectionString!;
        }

        private static QuizDbContext CreateSqlServerContext(string connectionString)
        {
            var options = new DbContextOptionsBuilder<QuizDbContext>()
                .UseSqlServer(connectionString)
                .Options;
            return new QuizDbContext(options);
        }

        private static IFormFile BuildUsersFormFile(params (string Username, string FullName)[] rows)
        {
            using var wb = new XLWorkbook();
            var ws = wb.Worksheets.Add("Users");
            ws.Cell(1, 1).Value = "Username";
            ws.Cell(1, 2).Value = "FullName";
            for (int i = 0; i < rows.Length; i++)
            {
                ws.Cell(i + 2, 1).Value = rows[i].Username;
                ws.Cell(i + 2, 2).Value = rows[i].FullName;
            }
            var ms = new MemoryStream();
            wb.SaveAs(ms);
            ms.Position = 0;
            return new FormFile(ms, 0, ms.Length, "file", "sqlserver_users.xlsx")
            {
                Headers = new HeaderDictionary(),
                ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"
            };
        }

        [SkippableFact]
        [Trait("Category", "SqlServer")]
        public async Task SqlServer_CommitExcelImport_SavepointSkipsConcurrentDuplicateAndCommitsRemaining()
        {
            var connStr = await EnsureSafeIsolatedTestSqlServerAsync();
            var suffix = Guid.NewGuid().ToString("N")[..8];
            var u1 = $"ss_u1_{suffix}";
            var uDup = $"ss_dup_{suffix}";
            var u2 = $"ss_u2_{suffix}";

            await using var db = CreateSqlServerContext(connStr);

            // Seed uDup via separate connection AFTER controller reads pre-check? Here we verify real SQL Server UQ_Users_Username + Savepoint via a trigger/concurrent insert:
            // First verify dbo.Users.Username collation and UQ_Users_Username exist on test DB.
            await using (var checkConn = new SqlConnection(connStr))
            {
                await checkConn.OpenAsync();
                await using var checkCmd = new SqlCommand(@"
                    SELECT COUNT(*) FROM sys.indexes
                    WHERE object_id = OBJECT_ID('dbo.Users') AND name = 'UQ_Users_Username' AND is_unique = 1 AND is_disabled = 0;", checkConn);
                Assert.Equal(1, Convert.ToInt32(await checkCmd.ExecuteScalarAsync()));
            }

            // Insert uDup concurrently during SaveChanges of u1 using raw connection
            var conn2 = new SqlConnection(connStr);
            await conn2.OpenAsync();
            try
            {
                var options = new DbContextOptionsBuilder<QuizDbContext>()
                    .UseSqlServer(connStr)
                    .AddInterceptors(new SqlServerConcurrentRaceInterceptor(u1, async () =>
                    {
                        await using var insCmd = new SqlCommand(@"
                            INSERT INTO dbo.Users (Username, PasswordHash, FullName, Email, Role, IsActive, CreatedAt)
                            VALUES (@u, 'seed_hash', 'Concurrent Winner', NULL, 'User', 1, GETDATE());", conn2);
                        insCmd.Parameters.AddWithValue("@u", uDup.ToUpperInvariant());
                        await insCmd.ExecuteNonQueryAsync();
                    }))
                    .Options;

                await using var racedDb = new QuizDbContext(options);
                var controller = new UsersController(racedDb, NullLogger<UsersController>.Instance);

                var formFile = BuildUsersFormFile((u1, "Before"), (uDup, "Dup"), (u2, "After"));
                var result = await controller.CommitExcelImport(formFile, "123456", new[] { 2, 3, 4 }, CancellationToken.None);

                var ok = Assert.IsType<OkObjectResult>(result);
                using var doc = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value));
                Assert.Equal(2, doc.RootElement.GetProperty("CreatedCount").GetInt32());
                Assert.Equal(1, doc.RootElement.GetProperty("SkippedDuplicates").GetInt32());
            }
            finally
            {
                await using var cleanup = new SqlCommand("DELETE FROM dbo.Users WHERE Username IN (@a, @b, @c);", conn2);
                cleanup.Parameters.AddWithValue("@a", u1);
                cleanup.Parameters.AddWithValue("@b", uDup);
                cleanup.Parameters.AddWithValue("@c", u2);
                await cleanup.ExecuteNonQueryAsync();
                await conn2.DisposeAsync();
            }
        }

        [SkippableFact]
        [Trait("Category", "SqlServer")]
        public async Task SqlServer_CommitExcelImport_WhenSpGetAppLockTimesOut_Returns409Conflict()
        {
            var connStr = await EnsureSafeIsolatedTestSqlServerAsync();
            var suffix = Guid.NewGuid().ToString("N")[..8];
            var u1 = $"ss_lock_{suffix}";

            await using var holderConn = new SqlConnection(connStr);
            await holderConn.OpenAsync();
            await using var holderTx = await holderConn.BeginTransactionAsync();

            await using (var lockCmd = new SqlCommand(@"
                DECLARE @res INT;
                EXEC @res = sp_getapplock
                    @Resource = N'QuizApi_Users_ExcelImportCommit',
                    @LockMode = N'Exclusive',
                    @LockOwner = N'Transaction',
                    @LockTimeout = 5000;
                SELECT @res;", holderConn, (SqlTransaction)holderTx))
            {
                var res = Convert.ToInt32(await lockCmd.ExecuteScalarAsync());
                Assert.True(res >= 0);
            }

            var originalSqlTimeout = UsersController.SqlAppLockTimeout;
            try
            {
                UsersController.SqlAppLockTimeout = TimeSpan.FromMilliseconds(100);
                await using var db = CreateSqlServerContext(connStr);
                var controller = new UsersController(db, NullLogger<UsersController>.Instance);

                var formFile = BuildUsersFormFile((u1, "Locked User"));
                var action = await controller.CommitExcelImport(formFile, "123456", new[] { 2 }, CancellationToken.None);
                Assert.IsType<ConflictObjectResult>(action);
                Assert.False(await db.Users.AsNoTracking().AnyAsync(u => u.Username == u1));
            }
            finally
            {
                UsersController.SqlAppLockTimeout = originalSqlTimeout;
                await holderTx.RollbackAsync();
            }
        }

        private sealed class SqlServerConcurrentRaceInterceptor : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
        {
            private readonly string _triggerUsername;
            private readonly Func<Task> _onTriggerAsync;
            private bool _fired;

            public SqlServerConcurrentRaceInterceptor(string triggerUsername, Func<Task> onTriggerAsync)
            {
                _triggerUsername = triggerUsername;
                _onTriggerAsync = onTriggerAsync;
            }

            public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
                Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
                Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result,
                CancellationToken cancellationToken = default)
            {
                if (!_fired && eventData.Context != null)
                {
                    var match = eventData.Context.ChangeTracker.Entries<User>()
                        .Any(e => e.State == EntityState.Added &&
                                  string.Equals(e.Entity.Username, _triggerUsername, StringComparison.OrdinalIgnoreCase));
                    if (match)
                    {
                        _fired = true;
                        await _onTriggerAsync();
                    }
                }
                return await base.SavingChangesAsync(eventData, result, cancellationToken);
            }
        }
    }
}
