using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ClosedXML.Excel;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using QuizApi.Controllers;
using QuizApi.Models;
using QuizApi.Services;
using Xunit;

namespace QuizApi.Tests
{
    public class UserExcelImportTests
    {
        private static MemoryStream BuildWorkbookStream(Action<IXLWorkbook> configure)
        {
            using var wb = new XLWorkbook();
            configure(wb);
            var ms = new MemoryStream();
            wb.SaveAs(ms);
            ms.Position = 0;
            return ms;
        }

        [Fact]
        [Trait("Category", "Unit")]
        public void GenerateImportTemplate_ProducesReadableWorkbookWithRequiredHeaders()
        {
            var bytes = UserExcelHelper.GenerateImportTemplate();
            Assert.NotEmpty(bytes);

            using var ms = new MemoryStream(bytes);
            using var wb = new XLWorkbook(ms);
            var ws = wb.Worksheets.FirstOrDefault(w =>
                string.Equals(w.Name, "Users", StringComparison.OrdinalIgnoreCase));
            Assert.NotNull(ws);
            Assert.NotNull(wb.Worksheets.FirstOrDefault(w =>
                string.Equals(w.Name, "HuongDan", StringComparison.OrdinalIgnoreCase)));

            var parseResult = UserExcelHelper.ParseExcelWorkbook(new MemoryStream(bytes), "123456");
            Assert.Null(parseResult.HeaderError);
            Assert.Equal(2, parseResult.TotalRows);
            Assert.All(parseResult.Rows, r =>
            {
                Assert.Equal("valid", r.Status);
                Assert.Equal("User", r.Role);
            });
        }

        [Fact]
        [Trait("Category", "Unit")]
        public void ParseExcelWorkbook_SupportsVietnameseHeadersAndRejectsDuplicateColumnMappings()
        {
            using var validStream = BuildWorkbookStream(wb =>
            {
                var ws = wb.Worksheets.Add("Sheet1");
                ws.Cell(1, 1).Value = "  Mã   học sinh  ";
                ws.Cell(1, 2).Value = "Họ   và tên";
                ws.Cell(1, 3).Value = "Thư điện tử";
                ws.Cell(1, 4).Value = "Mật khẩu";
                ws.Cell(1, 5).Value = "Vai trò";

                ws.Cell(2, 1).Value = "hs001";
                ws.Cell(2, 2).Value = "Nguyễn   Văn A";
                ws.Cell(2, 3).Value = "hs001@example.com";
                ws.Cell(2, 4).Value = "  Pass  123 ";
                ws.Cell(2, 5).Value = "Học sinh";
            });

            var ok = UserExcelHelper.ParseExcelWorkbook(validStream, "123456");
            Assert.Null(ok.HeaderError);
            Assert.Single(ok.Rows);
            Assert.Equal("valid", ok.Rows[0].Status);
            Assert.Equal("hs001", ok.Rows[0].Username);
            Assert.Equal("Nguyễn Văn A", ok.Rows[0].FullName);
            Assert.Equal("User", ok.Rows[0].Role);
            Assert.True(ok.Rows[0].HasCustomPassword);
            Assert.Equal("custom", ok.Rows[0].PasswordSource);

            // Preview DTO must never expose Password or PasswordHash
            var propNames = typeof(UserExcelImportPreviewRowDto).GetProperties().Select(p => p.Name).ToList();
            Assert.DoesNotContain("Password", propNames, StringComparer.OrdinalIgnoreCase);
            Assert.DoesNotContain("PasswordHash", propNames, StringComparer.OrdinalIgnoreCase);
            Assert.DoesNotContain("PlainPassword", propNames, StringComparer.OrdinalIgnoreCase);

            // Duplicate column mapping ("Username" + "Tên đăng nhập")
            using var dupColStream = BuildWorkbookStream(wb =>
            {
                var ws = wb.Worksheets.Add("Users");
                ws.Cell(1, 1).Value = "Username";
                ws.Cell(1, 2).Value = "Tên đăng nhập";
                ws.Cell(1, 3).Value = "FullName";
                ws.Cell(2, 1).Value = "hs001";
                ws.Cell(2, 2).Value = "hs002";
                ws.Cell(2, 3).Value = "Nguyen Van A";
            });

            var dupHeaderResult = UserExcelHelper.ParseExcelWorkbook(dupColStream, "123456");
            Assert.False(string.IsNullOrWhiteSpace(dupHeaderResult.HeaderError));
        }

        [Fact]
        [Trait("Category", "Unit")]
        public void ParseExcelWorkbook_PreservesPhysicalRowNumbersWithBlankRowsAndFlagsTrailingNoteRow()
        {
            using var ms = BuildWorkbookStream(wb =>
            {
                var ws = wb.Worksheets.Add("Users");
                ws.Cell(1, 1).Value = "Username";
                ws.Cell(1, 2).Value = "FullName";
                ws.Cell(1, 3).Value = "Email";

                ws.Cell(2, 1).Value = "hs001";
                ws.Cell(2, 2).Value = "Nguyen Van A";

                // Rows 3 and 4 are completely blank

                ws.Cell(5, 1).Value = "hs002";
                ws.Cell(5, 2).Value = "Tran Thi B";

                // Row 6 is a trailing note without Username/FullName
                ws.Cell(6, 3).Value = "Ghi chú cuối bảng";
            });

            var result = UserExcelHelper.ParseExcelWorkbook(ms, "123456");
            Assert.Null(result.HeaderError);
            Assert.Equal(3, result.TotalRows);
            Assert.Equal(new[] { 2, 5, 6 }, result.Rows.Select(r => r.RowNumber).ToArray());
            Assert.Equal("valid", result.Rows[0].Status);
            Assert.Equal("valid", result.Rows[1].Status);
            Assert.Equal("invalid", result.Rows[2].Status);
        }

        [Fact]
        [Trait("Category", "Unit")]
        public void ParseExcelWorkbook_RejectsFormulasAdminRoleDisplayEmailAndOver72BytePassword()
        {
            var over72ByteVietnamesePwd = new string('ắ', 25); // 25 * 3 UTF-8 bytes = 75 bytes (> 72), even though Length == 25

            using var ms = BuildWorkbookStream(wb =>
            {
                var ws = wb.Worksheets.Add("Users");
                ws.Cell(1, 1).Value = "Username";
                ws.Cell(1, 2).Value = "FullName";
                ws.Cell(1, 3).Value = "Email";
                ws.Cell(1, 4).Value = "Password";
                ws.Cell(1, 5).Value = "Role";

                // Row 2: formula in FullName
                ws.Cell(2, 1).Value = "hs001";
                ws.Cell(2, 2).FormulaA1 = "=CONCATENATE(\"A\",\"B\")";

                // Row 3: Admin role rejected
                ws.Cell(3, 1).Value = "hs002";
                ws.Cell(3, 2).Value = "Admin Attempt";
                ws.Cell(3, 5).Value = "Admin";

                // Row 4: display-name email rejected
                ws.Cell(4, 1).Value = "hs003";
                ws.Cell(4, 2).Value = "Display Email";
                ws.Cell(4, 3).Value = "Student <student@example.com>";

                // Row 5: > 72 UTF-8 bytes Vietnamese password rejected
                ws.Cell(5, 1).Value = "hs004";
                ws.Cell(5, 2).Value = "Long Pass";
                ws.Cell(5, 4).Value = over72ByteVietnamesePwd;

                // Row 6: whitespace-only password uses defaultPassword; case-insensitive duplicate of row 7
                ws.Cell(6, 1).Value = "HS005";
                ws.Cell(6, 2).Value = "Valid Student";
                ws.Cell(6, 4).Value = "   ";

                // Row 7: case-insensitive duplicate in file
                ws.Cell(7, 1).Value = "hs005";
                ws.Cell(7, 2).Value = "Duplicate Student";
            });

            var result = UserExcelHelper.ParseExcelWorkbook(ms, "123456");
            Assert.Null(result.HeaderError);
            Assert.Equal(6, result.TotalRows);

            Assert.Equal("invalid", result.Rows[0].Status); // formula
            Assert.Contains("công thức", result.Rows[0].Message, StringComparison.OrdinalIgnoreCase);

            Assert.Equal("invalid", result.Rows[1].Status); // Admin role
            Assert.Contains("Admin", result.Rows[1].Message, StringComparison.OrdinalIgnoreCase);

            Assert.Equal("invalid", result.Rows[2].Status); // display email
            Assert.Contains("Email", result.Rows[2].Message, StringComparison.OrdinalIgnoreCase);

            Assert.Equal("invalid", result.Rows[3].Status); // > 72 UTF-8 bytes
            Assert.Contains("72 byte", result.Rows[3].Message, StringComparison.OrdinalIgnoreCase);

            Assert.Equal("valid", result.Rows[4].Status);
            Assert.False(result.Rows[4].HasCustomPassword);
            Assert.Equal("default", result.Rows[4].PasswordSource);

            Assert.Equal("duplicate_in_file", result.Rows[5].Status);
            Assert.Equal(6, result.Rows[5].DuplicateRowNumber);
        }

        [Fact]
        [Trait("Category", "Unit")]
        public void ParseForCommit_PreservesUntrimmedCustomPasswordAndRejectsInvalidSelections()
        {
            using var ms = BuildWorkbookStream(wb =>
            {
                var ws = wb.Worksheets.Add("Users");
                ws.Cell(1, 1).Value = "Username";
                ws.Cell(1, 2).Value = "FullName";
                ws.Cell(1, 3).Value = "Password";

                ws.Cell(2, 1).Value = "hs001";
                ws.Cell(2, 2).Value = "Student One";
                ws.Cell(2, 3).Value = "  keep-spaces  ";

                // Row 3 blank

                ws.Cell(4, 1).Value = "hs002";
                ws.Cell(4, 2).Value = ""; // invalid

                ws.Cell(5, 1).Value = "HS001"; // duplicate_in_file
                ws.Cell(5, 2).Value = "Dup One";
            });

            // Valid selection preserves exact password without trimming
            var ok = UserExcelHelper.ParseForCommit(ms, "123456", new[] { 2 });
            Assert.Null(ok.ErrorMessage);
            Assert.Single(ok.Candidates);
            Assert.Equal("  keep-spaces  ", ok.Candidates[0].PlainPassword);

            // Reject 0, negative, header row 1, blank row 3, nonexistent row 99, duplicate [2, 2], invalid row 4, duplicate_in_file row 5
            foreach (var badSelection in new[]
            {
                Array.Empty<int>(),
                new[] { 0 },
                new[] { -1 },
                new[] { 1 },
                new[] { 3 },
                new[] { 99 },
                new[] { 2, 2 },
                new[] { 2, 4 },
                new[] { 2, 5 }
            })
            {
                ms.Position = 0;
                var bad = UserExcelHelper.ParseForCommit(ms, "123456", badSelection);
                Assert.False(string.IsNullOrWhiteSpace(bad.ErrorMessage));
            }

            // Reject > 1000 selectedRowNumbers
            ms.Position = 0;
            var tooMany = Enumerable.Range(2, 1001).ToArray();
            var overLimit = UserExcelHelper.ParseForCommit(ms, "123456", tooMany);
            Assert.False(string.IsNullOrWhiteSpace(overLimit.ErrorMessage));
        }

        [Fact]
        [Trait("Category", "Unit")]
        public void ValidateExcelZipArchive_RejectsSpoofedNonZipAndAbnormalCompressionRatio()
        {
            // Spoofed executable bytes renamed to .xlsx
            using var exeStream = new MemoryStream(Encoding.ASCII.GetBytes("MZ\x90\x00ThisIsNotAnExcelFile"));
            Assert.False(QuestionExcelHelper.ValidateExcelZipArchive(exeStream, out var exeError));
            Assert.False(string.IsNullOrWhiteSpace(exeError));

            // Highly compressible >100KB payload (12MB zeros compresses to ~12KB -> ratio ~1000x > 100x)
            using var bombStream = new MemoryStream();
            using (var zip = new ZipArchive(bombStream, ZipArchiveMode.Create, leaveOpen: true))
            {
                var entry = zip.CreateEntry("xl/worksheets/sheet1.xml", CompressionLevel.SmallestSize);
                using var entryStream = entry.Open();
                var chunk = new byte[1024 * 1024]; // 1MB of 0x20 spaces
                Array.Fill(chunk, (byte)' ');
                for (int i = 0; i < 12; i++)
                {
                    entryStream.Write(chunk, 0, chunk.Length);
                }
            }
            bombStream.Position = 0;

            Assert.False(QuestionExcelHelper.ValidateExcelZipArchive(bombStream, out var ratioError));
            Assert.Contains("Tỷ lệ nén", ratioError, StringComparison.OrdinalIgnoreCase);
        }

        private static SqliteConnection CreateCaseInsensitiveUsersConnection()
        {
            var connection = new SqliteConnection("DataSource=:memory:");
            connection.Open();

            using var cmd = connection.CreateCommand();
            cmd.CommandText = @"
                PRAGMA foreign_keys = ON;
                CREATE TABLE Users (
                    UserId INTEGER PRIMARY KEY AUTOINCREMENT,
                    Username TEXT NOT NULL UNIQUE COLLATE NOCASE,
                    PasswordHash TEXT NOT NULL,
                    FullName TEXT NOT NULL,
                    Email TEXT NULL,
                    Role TEXT NOT NULL CHECK (Role = 'User' OR Role = 'Admin'),
                    IsActive INTEGER NOT NULL DEFAULT 1,
                    CreatedAt TEXT NOT NULL
                );
            ";
            cmd.ExecuteNonQuery();
            return connection;
        }

        private static QuizDbContext CreateContext(SqliteConnection connection, params IInterceptor[] interceptors)
        {
            var builder = new DbContextOptionsBuilder<QuizDbContext>().UseSqlite(connection);
            if (interceptors.Length > 0)
            {
                builder.AddInterceptors(interceptors);
            }
            return new QuizDbContext(builder.Options);
        }

        private static IFormFile ToFormFile(MemoryStream stream, string fileName = "students.xlsx", string contentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet")
        {
            stream.Position = 0;
            return new FormFile(stream, 0, stream.Length, "file", fileName)
            {
                Headers = new HeaderDictionary(),
                ContentType = contentType
            };
        }

        private sealed class ConcurrentInsertSaveChangesInterceptor : SaveChangesInterceptor
        {
            private readonly string _targetUsername;
            private readonly Action _onBeforeInsertTarget;
            private bool _triggered;

            public ConcurrentInsertSaveChangesInterceptor(string targetUsername, Action onBeforeInsertTarget)
            {
                _targetUsername = targetUsername;
                _onBeforeInsertTarget = onBeforeInsertTarget;
            }

            public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
                DbContextEventData eventData,
                InterceptionResult<int> result,
                CancellationToken cancellationToken = default)
            {
                if (!_triggered && eventData.Context != null)
                {
                    var addingTarget = eventData.Context.ChangeTracker
                        .Entries<User>()
                        .Any(e => e.State == EntityState.Added &&
                                  string.Equals(e.Entity.Username, _targetUsername, StringComparison.OrdinalIgnoreCase));
                    if (addingTarget)
                    {
                        _triggered = true;
                        _onBeforeInsertTarget();
                    }
                }
                return base.SavingChangesAsync(eventData, result, cancellationToken);
            }
        }

        [Fact]
        [Trait("Category", "Unit")]
        public async Task PreviewExcelImport_DetectsCaseInsensitiveDbDuplicatesAndOmitsPasswords()
        {
            await using var conn = CreateCaseInsensitiveUsersConnection();
            await using var db = CreateContext(conn);

            db.Users.Add(new User
            {
                Username = "Alice01",
                PasswordHash = BCrypt.Net.BCrypt.HashPassword("Pass123"),
                FullName = "Existing Alice",
                Role = "User",
                IsActive = true,
                CreatedAt = DateTime.Now
            });
            await db.SaveChangesAsync();

            using var ms = BuildWorkbookStream(wb =>
            {
                var ws = wb.Worksheets.Add("Users");
                ws.Cell(1, 1).Value = "Username";
                ws.Cell(1, 2).Value = "FullName";
                ws.Cell(1, 3).Value = "Password";

                ws.Cell(2, 1).Value = "alice01"; // case-insensitive DB duplicate
                ws.Cell(2, 2).Value = "Duplicate Alice";
                ws.Cell(2, 3).Value = "SecretCustom@99";

                ws.Cell(3, 1).Value = "bob02";
                ws.Cell(3, 2).Value = "Valid Bob";
            });

            var controller = new UsersController(db, NullLogger<UsersController>.Instance);
            var action = await controller.PreviewExcelImport(ToFormFile(ms), "123456", CancellationToken.None);

            var ok = Assert.IsType<OkObjectResult>(action);
            var json = JsonSerializer.Serialize(ok.Value);
            Assert.DoesNotContain("SecretCustom@99", json);

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            Assert.Equal(2, root.GetProperty("TotalRows").GetInt32());
            Assert.Equal(1, root.GetProperty("DuplicateInDbCount").GetInt32());
            Assert.Equal(1, root.GetProperty("ValidCount").GetInt32());
            var rows = root.GetProperty("Rows");
            Assert.Equal("duplicate_in_db", rows[0].GetProperty("Status").GetString());
            Assert.Equal("valid", rows[1].GetProperty("Status").GetString());
        }

        [Fact]
        [Trait("Category", "Unit")]
        public async Task CommitExcelImport_ValidatesSelectedRowsAndCreatesUsersWithBCryptAndDateTimeNow()
        {
            await using var conn = CreateCaseInsensitiveUsersConnection();
            await using var db = CreateContext(conn);
            var controller = new UsersController(db, NullLogger<UsersController>.Instance);

            using var ms = BuildWorkbookStream(wb =>
            {
                var ws = wb.Worksheets.Add("Users");
                ws.Cell(1, 1).Value = "Username";
                ws.Cell(1, 2).Value = "FullName";
                ws.Cell(1, 3).Value = "Email";
                ws.Cell(1, 4).Value = "Password";

                ws.Cell(2, 1).Value = "hs001";
                ws.Cell(2, 2).Value = "Hoc Sinh 1";
                ws.Cell(2, 3).Value = "hs001@example.com";
                ws.Cell(2, 4).Value = "Custom@123";

                // Row 3 blank

                ws.Cell(4, 1).Value = "hs002";
                ws.Cell(4, 2).Value = "Hoc Sinh 2";
                ws.Cell(4, 4).Value = ""; // uses defaultPassword

                ws.Cell(5, 1).Value = "hs_bad";
                ws.Cell(5, 2).Value = ""; // invalid
            });

            // Reject invalid selection (e.g. pointing to invalid row 5, blank row 3, duplicate [2, 2])
            foreach (var badRows in new[] { new[] { 5 }, new[] { 3 }, new[] { 2, 2 }, new[] { 0 } })
            {
                ms.Position = 0;
                var bad = await controller.CommitExcelImport(ToFormFile(ms), "Default@123", badRows, CancellationToken.None);
                Assert.IsType<BadRequestObjectResult>(bad);
            }

            // Valid physical row selection [2, 4]
            ms.Position = 0;
            var before = DateTime.Now.AddSeconds(-2);
            var okResult = await controller.CommitExcelImport(ToFormFile(ms), "Default@123", new[] { 2, 4 }, CancellationToken.None);
            var ok = Assert.IsType<OkObjectResult>(okResult);

            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value));
            Assert.Equal(2, doc.RootElement.GetProperty("CreatedCount").GetInt32());
            Assert.Equal(0, doc.RootElement.GetProperty("SkippedDuplicates").GetInt32());

            var users = await db.Users.OrderBy(u => u.Username).ToListAsync();
            Assert.Equal(2, users.Count);
            Assert.All(users, u =>
            {
                Assert.Equal("User", u.Role);
                Assert.True(u.IsActive);
                Assert.NotNull(u.CreatedAt);
                Assert.True(u.CreatedAt >= before);
            });
            Assert.True(BCrypt.Net.BCrypt.Verify("Custom@123", users[0].PasswordHash));
            Assert.True(BCrypt.Net.BCrypt.Verify("Default@123", users[1].PasswordHash));
        }

        [Fact]
        [Trait("Category", "Unit")]
        public async Task CommitExcelImport_SavepointRollbackSkipsConcurrentDuplicateBetweenValidRows()
        {
            await using var conn = CreateCaseInsensitiveUsersConnection();

            // Inject a real SQLite unique-constraint violation on "hs_race" via a BEFORE INSERT trigger
            // that inserts "hs_race" right before SaveChanges? No, even cleaner: a trigger can't insert into same table cleanly without firing itself,
            // so we use a 2nd table or pre-insert right before Savepoint? Wait: Savepoint is BEFORE SaveChangesAsync, so if an interceptor
            // uses a different savepoint? No! In SQLite, if we throw DbUpdateException? No, we want REAL SQLite error 19!
            // Real SQLite error 19 happens when "hs_race" is already in Users BEFORE sp_user_import_3 is created!
            // If row 2 ("hs_before") succeeds, and right when row 2 finishes (or on row 3's SaveChanges after releasing/before savepoint),
            // Wait: if row 3 already exists in Users ONLY when row 2's savepoint runs? No, we can inject "hs_race" AFTER the pre-check query
            // and BEFORE row 3's savepoint by inserting it inside row 2's SaveChangesAsync?
            // Wait: row 2 runs inside sp_user_import_2, so anything inserted during row 2's SavingChangesAsync stays in DB after row 2 commits its savepoint!
            await using var db = CreateContext(conn, new ConcurrentInsertSaveChangesInterceptor("hs_before", () =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    INSERT INTO Users (Username, PasswordHash, FullName, Role, IsActive, CreatedAt)
                    VALUES ('HS_RACE', 'existing_hash', 'Concurrent Winner', 'User', 1, '2026-12-08T00:00:00');
                ";
                cmd.ExecuteNonQuery();
            }));

            using var ms = BuildWorkbookStream(wb =>
            {
                var ws = wb.Worksheets.Add("Users");
                ws.Cell(1, 1).Value = "Username";
                ws.Cell(1, 2).Value = "FullName";

                ws.Cell(2, 1).Value = "hs_before";
                ws.Cell(2, 2).Value = "Valid Before";

                ws.Cell(3, 1).Value = "hs_race"; // case-insensitive duplicate of HS_RACE inserted concurrently
                ws.Cell(3, 2).Value = "Race Duplicate";

                ws.Cell(4, 1).Value = "hs_after";
                ws.Cell(4, 2).Value = "Valid After";
            });

            var controller = new UsersController(db, NullLogger<UsersController>.Instance);
            var action = await controller.CommitExcelImport(ToFormFile(ms), "123456", new[] { 2, 3, 4 }, CancellationToken.None);

            var ok = Assert.IsType<OkObjectResult>(action);
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value));
            Assert.Equal(2, doc.RootElement.GetProperty("CreatedCount").GetInt32());
            Assert.Equal(1, doc.RootElement.GetProperty("SkippedDuplicates").GetInt32());

            var createdUsernames = doc.RootElement.GetProperty("CreatedUsers")
                .EnumerateArray()
                .Select(e => e.GetProperty("Username").GetString())
                .ToList();
            Assert.Equal(new[] { "hs_before", "hs_after" }, createdUsernames);

            var skipped = doc.RootElement.GetProperty("SkippedUsers").EnumerateArray().ToList();
            Assert.Single(skipped);
            Assert.Equal(3, skipped[0].GetProperty("RowNumber").GetInt32());
            Assert.Equal("hs_race", skipped[0].GetProperty("Username").GetString());

            // Verify DB contains hs_before, HS_RACE, and hs_after (ChangeTracker did not retry hs_race)
            var allUsernames = (await db.Users.AsNoTracking().Select(u => u.Username!).ToListAsync())
                .OrderBy(u => u, StringComparer.Ordinal)
                .ToList();
            Assert.Equal(new[] { "HS_RACE", "hs_after", "hs_before" }, allUsernames);
        }

        [Fact]
        [Trait("Category", "Unit")]
        public async Task CommitExcelImport_NonDuplicateDbError_RollsBackEntireTransaction()
        {
            await using var conn = CreateCaseInsensitiveUsersConnection();
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"
                    CREATE TRIGGER trg_fail_non_unique
                    BEFORE INSERT ON Users
                    WHEN NEW.Username = 'hs_trigger_fail'
                    BEGIN
                        SELECT RAISE(ABORT, 'Simulated non-unique DB error');
                    END;
                ";
                cmd.ExecuteNonQuery();
            }

            await using var db = CreateContext(conn);
            using var ms = BuildWorkbookStream(wb =>
            {
                var ws = wb.Worksheets.Add("Users");
                ws.Cell(1, 1).Value = "Username";
                ws.Cell(1, 2).Value = "FullName";

                ws.Cell(2, 1).Value = "hs_first_valid";
                ws.Cell(2, 2).Value = "First Valid";

                ws.Cell(3, 1).Value = "hs_trigger_fail";
                ws.Cell(3, 2).Value = "Trigger Fail";
            });

            var controller = new UsersController(db, NullLogger<UsersController>.Instance);
            var action = await controller.CommitExcelImport(ToFormFile(ms), "123456", new[] { 2, 3 }, CancellationToken.None);

            var statusResult = Assert.IsType<ObjectResult>(action);
            Assert.Equal(StatusCodes.Status500InternalServerError, statusResult.StatusCode);

            // Entire transaction rolled back: row 2 ("hs_first_valid") MUST NOT persist
            Assert.Equal(0, await db.Users.AsNoTracking().CountAsync());
        }

        [Fact]
        [Trait("Category", "Unit")]
        public async Task CommitExcelImport_WhenApplicationLockTimesOut_Returns409ConflictWithoutInserting()
        {
            await using var conn = CreateCaseInsensitiveUsersConnection();
            await using var db = CreateContext(conn);

            using var ms = BuildWorkbookStream(wb =>
            {
                var ws = wb.Worksheets.Add("Users");
                ws.Cell(1, 1).Value = "Username";
                ws.Cell(1, 2).Value = "FullName";
                ws.Cell(2, 1).Value = "hs_locked";
                ws.Cell(2, 2).Value = "Locked User";
            });

            var controller = new UsersController(db, NullLogger<UsersController>.Instance);
            var originalTimeout = UsersController.CommitLockTimeout;
            await UsersController.ExcelCommitLockForTesting.WaitAsync();
            try
            {
                UsersController.CommitLockTimeout = TimeSpan.FromMilliseconds(50);
                var action = await controller.CommitExcelImport(ToFormFile(ms), "123456", new[] { 2 }, CancellationToken.None);
                Assert.IsType<ConflictObjectResult>(action);
                Assert.Equal(0, await db.Users.AsNoTracking().CountAsync());
            }
            finally
            {
                UsersController.CommitLockTimeout = originalTimeout;
                UsersController.ExcelCommitLockForTesting.Release();
            }
        }
    }
}
