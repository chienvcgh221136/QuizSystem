using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.Tokens;
using QuizApi.Controllers;
using QuizApi.Models;
using Xunit;

namespace QuizApi.Tests
{
    public class ChangePasswordTests
    {
        private const string TestJwtSecret = "ChangePasswordUnitTestJwtSecretKey_32Bytes!";
        private const string TestJwtIssuer = "QuizApiChangePwdTest";
        private const string TestJwtAudience = "QuizAppChangePwdUsers";

        private static SqliteConnection CreateUsersConnection()
        {
            var connection = new SqliteConnection("DataSource=:memory:");
            connection.Open();

            using var cmd = connection.CreateCommand();
            cmd.CommandText = @"
                CREATE TABLE Users (
                    UserId INTEGER PRIMARY KEY AUTOINCREMENT,
                    Username TEXT NOT NULL UNIQUE COLLATE NOCASE,
                    PasswordHash TEXT NOT NULL,
                    FullName TEXT NOT NULL,
                    Email TEXT NULL,
                    Role TEXT NOT NULL,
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

        private static IConfiguration BuildJwtConfig() =>
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["JwtSettings:SecretKey"] = TestJwtSecret,
                    ["JwtSettings:Issuer"] = TestJwtIssuer,
                    ["JwtSettings:Audience"] = TestJwtAudience,
                    ["JwtSettings:ExpirationInMinutes"] = "60"
                })
                .Build();

        private static string MintJwt(IEnumerable<Claim> claims, DateTime? expiresUtc = null)
        {
            var handler = new JwtSecurityTokenHandler();
            var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(TestJwtSecret));
            var descriptor = new SecurityTokenDescriptor
            {
                Subject = new ClaimsIdentity(claims),
                Expires = expiresUtc ?? DateTime.UtcNow.AddMinutes(30),
                NotBefore = (expiresUtc ?? DateTime.UtcNow).AddMinutes(-60),
                Issuer = TestJwtIssuer,
                Audience = TestJwtAudience,
                SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256Signature)
            };
            return handler.WriteToken(handler.CreateToken(descriptor));
        }

        private static async Task<WebApplication> BuildTestAppAsync(SqliteConnection conn, bool enableRateLimiter = true)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = "Testing"
            });
            builder.WebHost.UseTestServer();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["JwtSettings:SecretKey"] = TestJwtSecret,
                ["JwtSettings:Issuer"] = TestJwtIssuer,
                ["JwtSettings:Audience"] = TestJwtAudience,
                ["JwtSettings:ExpirationInMinutes"] = "60"
            });

            builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
                .AddJwtBearer(options =>
                {
                    options.TokenValidationParameters = new TokenValidationParameters
                    {
                        ValidateIssuer = true,
                        ValidIssuer = TestJwtIssuer,
                        ValidateAudience = true,
                        ValidAudience = TestJwtAudience,
                        ValidateLifetime = true,
                        ClockSkew = TimeSpan.Zero,
                        ValidateIssuerSigningKey = true,
                        IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(TestJwtSecret))
                    };
                });
            builder.Services.AddAuthorization();
            if (enableRateLimiter)
            {
                builder.Services.AddRateLimiter(Program.ConfigureAuthChangePasswordRateLimiter);
            }
            builder.Services.AddDbContext<QuizDbContext>(options => options.UseSqlite(conn));
            builder.Services.AddControllers().AddApplicationPart(typeof(AuthController).Assembly);

            var app = builder.Build();
            app.UseAuthentication();
            app.UseAuthorization();
            if (enableRateLimiter)
            {
                app.UseRateLimiter();
            }
            app.MapControllers();
            await app.StartAsync();
            return app;
        }

        private static AuthController CreateControllerWithUser(QuizDbContext db, params Claim[] claims)
        {
            var controller = new AuthController(db, BuildJwtConfig(), NullLogger<AuthController>.Instance);
            controller.ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"))
                }
            };
            return controller;
        }

        [Fact]
        [Trait("Category", "Unit")]
        public async Task ChangePassword_EndpointAuthAndJwtClaims_Enforces401()
        {
            await using var conn = CreateUsersConnection();
            await using (var seedDb = CreateContext(conn))
            {
                seedDb.Users.Add(new User
                {
                    UserId = 1,
                    Username = "active_user",
                    PasswordHash = BCrypt.Net.BCrypt.HashPassword("Current@123"),
                    FullName = "Active",
                    Role = "User",
                    IsActive = true,
                    CreatedAt = DateTime.Now
                });
                seedDb.Users.Add(new User
                {
                    UserId = 2,
                    Username = "locked_user",
                    PasswordHash = BCrypt.Net.BCrypt.HashPassword("Current@123"),
                    FullName = "Locked",
                    Role = "User",
                    IsActive = false,
                    CreatedAt = DateTime.Now
                });
                await seedDb.SaveChangesAsync();
            }

            await using var app = await BuildTestAppAsync(conn, enableRateLimiter: true);
            var client = app.GetTestClient();
            var payload = new ChangePasswordRequest
            {
                CurrentPassword = "Current@123",
                NewPassword = "NewPass@123",
                ConfirmPassword = "NewPass@123"
            };

            // 1) No Authorization header -> 401
            var noAuthResp = await client.PostAsJsonAsync("/api/Auth/change-password", payload);
            Assert.Equal(HttpStatusCode.Unauthorized, noAuthResp.StatusCode);

            // 2) Invalid JWT -> 401
            using (var invalidReq = new HttpRequestMessage(HttpMethod.Post, "/api/Auth/change-password"))
            {
                invalidReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "not.a.valid.jwt");
                invalidReq.Content = JsonContent.Create(payload);
                var resp = await client.SendAsync(invalidReq);
                Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
            }

            // 3) Expired JWT -> 401
            var expiredToken = MintJwt(new[] { new Claim(ClaimTypes.NameIdentifier, "1") }, DateTime.UtcNow.AddMinutes(-5));
            using (var expiredReq = new HttpRequestMessage(HttpMethod.Post, "/api/Auth/change-password"))
            {
                expiredReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", expiredToken);
                expiredReq.Content = JsonContent.Create(payload);
                var resp = await client.SendAsync(expiredReq);
                Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
            }

            // 4) Valid JWT missing NameIdentifier -> 401
            var noIdToken = MintJwt(new[] { new Claim(ClaimTypes.Name, "active_user") });
            using (var noIdReq = new HttpRequestMessage(HttpMethod.Post, "/api/Auth/change-password"))
            {
                noIdReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", noIdToken);
                noIdReq.Content = JsonContent.Create(payload);
                var resp = await client.SendAsync(noIdReq);
                Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
            }

            // 5) Valid JWT with non-numeric NameIdentifier -> 401
            var badIdToken = MintJwt(new[] { new Claim(ClaimTypes.NameIdentifier, "abc") });
            using (var badIdReq = new HttpRequestMessage(HttpMethod.Post, "/api/Auth/change-password"))
            {
                badIdReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", badIdToken);
                badIdReq.Content = JsonContent.Create(payload);
                var resp = await client.SendAsync(badIdReq);
                Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
            }

            // 6) Nonexistent user in DB -> 401
            var ghostToken = MintJwt(new[] { new Claim(ClaimTypes.NameIdentifier, "999") });
            using (var ghostReq = new HttpRequestMessage(HttpMethod.Post, "/api/Auth/change-password"))
            {
                ghostReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ghostToken);
                ghostReq.Content = JsonContent.Create(payload);
                var resp = await client.SendAsync(ghostReq);
                Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
            }

            // 7) Inactive user (IsActive = false) -> 401
            var lockedToken = MintJwt(new[] { new Claim(ClaimTypes.NameIdentifier, "2") });
            using (var lockedReq = new HttpRequestMessage(HttpMethod.Post, "/api/Auth/change-password"))
            {
                lockedReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", lockedToken);
                lockedReq.Content = JsonContent.Create(payload);
                var resp = await client.SendAsync(lockedReq);
                Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
            }
        }

        [Fact]
        [Trait("Category", "Unit")]
        public async Task ChangePassword_RequestModelDataAnnotations_Returns400ForMissingOrOver200Chars()
        {
            await using var conn = CreateUsersConnection();
            await using (var seedDb = CreateContext(conn))
            {
                seedDb.Users.Add(new User
                {
                    UserId = 1,
                    Username = "user1",
                    PasswordHash = BCrypt.Net.BCrypt.HashPassword("Current@123"),
                    FullName = "User 1",
                    Role = "User",
                    IsActive = true,
                    CreatedAt = DateTime.Now
                });
                await seedDb.SaveChangesAsync();
            }

            await using var app = await BuildTestAppAsync(conn, enableRateLimiter: false);
            var client = app.GetTestClient();
            var token = MintJwt(new[] { new Claim(ClaimTypes.NameIdentifier, "1") });

            var over200 = new string('a', 201);
            var invalidPayloads = new[]
            {
                new ChangePasswordRequest { CurrentPassword = "", NewPassword = "NewPass@1", ConfirmPassword = "NewPass@1" },
                new ChangePasswordRequest { CurrentPassword = "Current@123", NewPassword = "", ConfirmPassword = "NewPass@1" },
                new ChangePasswordRequest { CurrentPassword = "Current@123", NewPassword = "NewPass@1", ConfirmPassword = "" },
                new ChangePasswordRequest { CurrentPassword = over200, NewPassword = "NewPass@1", ConfirmPassword = "NewPass@1" },
                new ChangePasswordRequest { CurrentPassword = "Current@123", NewPassword = over200, ConfirmPassword = over200 },
                new ChangePasswordRequest { CurrentPassword = "Current@123", NewPassword = "NewPass@1", ConfirmPassword = over200 },
            };

            foreach (var invalid in invalidPayloads)
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, "/api/Auth/change-password");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                req.Content = JsonContent.Create(invalid);
                var resp = await client.SendAsync(req);
                Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
            }
        }

        [Fact]
        [Trait("Category", "Unit")]
        public async Task ChangePassword_PreservesSpacesSupports72ByteUtf8AndAllowsReloginWithNewPassword()
        {
            await using var conn = CreateUsersConnection();
            await using var db = CreateContext(conn);

            db.Users.Add(new User
            {
                UserId = 1,
                Username = "student1",
                PasswordHash = BCrypt.Net.BCrypt.HashPassword("123456"),
                FullName = "Student One",
                Role = "User",
                IsActive = true,
                CreatedAt = DateTime.Now
            });
            await db.SaveChangesAsync();

            var controller = CreateControllerWithUser(db, new Claim(ClaimTypes.NameIdentifier, "1"));

            // 1) Password with leading and trailing spaces preserved (no .Trim())
            const string spacedPassword = "  Pass 123  ";
            var res1 = await controller.ChangePassword(new ChangePasswordRequest
            {
                CurrentPassword = "123456",
                NewPassword = spacedPassword,
                ConfirmPassword = spacedPassword
            });
            Assert.IsType<OkObjectResult>(res1);

            // Old password no longer works on Login; trimmed version does NOT work; exact spaced password works
            Assert.IsType<UnauthorizedObjectResult>(await controller.Login(new LoginRequest { Username = "student1", Password = "123456" }));
            Assert.IsType<UnauthorizedObjectResult>(await controller.Login(new LoginRequest { Username = "student1", Password = "Pass 123" }));
            Assert.IsType<OkObjectResult>(await controller.Login(new LoginRequest { Username = "student1", Password = spacedPassword }));

            // Sending old password as CurrentPassword fails with 400
            var oldAsCurrent = await controller.ChangePassword(new ChangePasswordRequest
            {
                CurrentPassword = "123456",
                NewPassword = "AnotherPassword1",
                ConfirmPassword = "AnotherPassword1"
            });
            Assert.IsType<BadRequestObjectResult>(oldAsCurrent);

            // 2) Exact 72 UTF-8 bytes Vietnamese password (24 * 'ắ' = 72 UTF-8 bytes)
            var exact72ByteVietnamese = new string('ắ', 24);
            Assert.Equal(72, Encoding.UTF8.GetByteCount(exact72ByteVietnamese));

            var res2 = await controller.ChangePassword(new ChangePasswordRequest
            {
                CurrentPassword = spacedPassword,
                NewPassword = exact72ByteVietnamese,
                ConfirmPassword = exact72ByteVietnamese
            });
            Assert.IsType<OkObjectResult>(res2);
            Assert.IsType<OkObjectResult>(await controller.Login(new LoginRequest { Username = "student1", Password = exact72ByteVietnamese }));
        }

        [Fact]
        [Trait("Category", "Unit")]
        public async Task ChangePassword_RejectsBoundaryAndInvalidBusinessRulesWith400()
        {
            await using var conn = CreateUsersConnection();
            await using var db = CreateContext(conn);

            db.Users.Add(new User
            {
                UserId = 1,
                Username = "student_rules",
                PasswordHash = BCrypt.Net.BCrypt.HashPassword("Current@123"),
                FullName = "Rules User",
                Role = "User",
                IsActive = true,
                CreatedAt = DateTime.Now
            });
            await db.SaveChangesAsync();

            var controller = CreateControllerWithUser(db, new Claim(ClaimTypes.NameIdentifier, "1"));

            var vietnamese73Bytes = new string('ắ', 24) + "a"; // 73 UTF-8 bytes
            var emoji73Bytes = string.Concat(System.Linq.Enumerable.Repeat("😀", 18)) + "a"; // 18*4 + 1 = 73 UTF-8 bytes
            var emojiTooShortUtf16 = "😀😀"; // 4 UTF-16 code units (< 6)

            var badRequests = new[]
            {
                // 73 bytes Vietnamese
                new ChangePasswordRequest { CurrentPassword = "Current@123", NewPassword = vietnamese73Bytes, ConfirmPassword = vietnamese73Bytes },
                // 73 bytes Emoji
                new ChangePasswordRequest { CurrentPassword = "Current@123", NewPassword = emoji73Bytes, ConfirmPassword = emoji73Bytes },
                // < 6 UTF-16 code units
                new ChangePasswordRequest { CurrentPassword = "Current@123", NewPassword = "12345", ConfirmPassword = "12345" },
                new ChangePasswordRequest { CurrentPassword = "Current@123", NewPassword = emojiTooShortUtf16, ConfirmPassword = emojiTooShortUtf16 },
                // Whitespace-only
                new ChangePasswordRequest { CurrentPassword = "Current@123", NewPassword = "      ", ConfirmPassword = "      " },
                // ConfirmPassword case mismatch
                new ChangePasswordRequest { CurrentPassword = "Current@123", NewPassword = "NewPassword1", ConfirmPassword = "newpassword1" },
                // Wrong CurrentPassword with valid NewPassword
                new ChangePasswordRequest { CurrentPassword = "WrongPassword", NewPassword = "NewPassword1", ConfirmPassword = "NewPassword1" },
                // Same as current password
                new ChangePasswordRequest { CurrentPassword = "Current@123", NewPassword = "Current@123", ConfirmPassword = "Current@123" }
            };

            foreach (var req in badRequests)
            {
                var result = await controller.ChangePassword(req);
                Assert.IsType<BadRequestObjectResult>(result);
            }
        }

        private sealed class ThrowingSaveChangesInterceptor : SaveChangesInterceptor
        {
            public bool Invoked { get; private set; }

            public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
                DbContextEventData eventData,
                InterceptionResult<int> result,
                CancellationToken cancellationToken = default)
            {
                Invoked = true;
                throw new DbUpdateException("Simulated persistence failure during SaveChangesAsync.");
            }
        }

        [Fact]
        [Trait("Category", "Unit")]
        public async Task ChangePassword_WhenSaveChangesFails_Returns500AndDatabaseRetainsOriginalPasswordHash()
        {
            await using var conn = CreateUsersConnection();
            var originalHash = BCrypt.Net.BCrypt.HashPassword("Current@123");

            await using (var seedDb = CreateContext(conn))
            {
                seedDb.Users.Add(new User
                {
                    UserId = 1,
                    Username = "dbfail_user",
                    PasswordHash = originalHash,
                    FullName = "DB Fail",
                    Role = "User",
                    IsActive = true,
                    CreatedAt = DateTime.Now
                });
                await seedDb.SaveChangesAsync();
            }

            var interceptor = new ThrowingSaveChangesInterceptor();
            await using var controllerDb = CreateContext(conn, interceptor);
            var controller = CreateControllerWithUser(controllerDb, new Claim(ClaimTypes.NameIdentifier, "1"));

            var action = await controller.ChangePassword(new ChangePasswordRequest
            {
                CurrentPassword = "Current@123",
                NewPassword = "NewPassword@99",
                ConfirmPassword = "NewPassword@99"
            });

            Assert.True(interceptor.Invoked);
            var statusResult = Assert.IsType<ObjectResult>(action);
            Assert.Equal(StatusCodes.Status500InternalServerError, statusResult.StatusCode);

            // Verify from a fresh independent DbContext that DB was NOT modified
            await using var verifyDb = CreateContext(conn);
            var persistedUser = await verifyDb.Users.AsNoTracking().FirstAsync(u => u.UserId == 1);
            Assert.Equal(originalHash, persistedUser.PasswordHash);
            Assert.True(BCrypt.Net.BCrypt.Verify("Current@123", persistedUser.PasswordHash));
            Assert.False(BCrypt.Net.BCrypt.Verify("NewPassword@99", persistedUser.PasswordHash));
        }

        [Fact]
        [Trait("Category", "Unit")]
        public async Task ChangePassword_RateLimit_Allows5PerUserIdAndReturns429OnSixthWithIndependentUserBuckets()
        {
            await using var conn = CreateUsersConnection();
            await using (var seedDb = CreateContext(conn))
            {
                seedDb.Users.AddRange(
                    new User
                    {
                        UserId = 101,
                        Username = "rate_user_1",
                        PasswordHash = BCrypt.Net.BCrypt.HashPassword("ActualPass@1"),
                        FullName = "Rate User 1",
                        Role = "User",
                        IsActive = true,
                        CreatedAt = DateTime.Now
                    },
                    new User
                    {
                        UserId = 102,
                        Username = "rate_user_2",
                        PasswordHash = BCrypt.Net.BCrypt.HashPassword("ActualPass@2"),
                        FullName = "Rate User 2",
                        Role = "User",
                        IsActive = true,
                        CreatedAt = DateTime.Now
                    });
                await seedDb.SaveChangesAsync();
            }

            await using var app = await BuildTestAppAsync(conn, enableRateLimiter: true);
            var client = app.GetTestClient();

            var tokenUser1 = MintJwt(new[] { new Claim(ClaimTypes.NameIdentifier, "101") });
            var tokenUser2 = MintJwt(new[] { new Claim(ClaimTypes.NameIdentifier, "102") });

            var wrongPayload = new ChangePasswordRequest
            {
                CurrentPassword = "WrongCurrentPassword",
                NewPassword = "NewValidPassword1",
                ConfirmPassword = "NewValidPassword1"
            };

            // 5 attempts by User 1 reach controller and receive 400
            for (int i = 1; i <= 5; i++)
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, "/api/Auth/change-password");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokenUser1);
                req.Content = JsonContent.Create(wrongPayload);
                var resp = await client.SendAsync(req);
                Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
            }

            // 6th attempt by User 1 is rejected by Rate Limiter with 429 + expected JSON
            using (var sixthReq = new HttpRequestMessage(HttpMethod.Post, "/api/Auth/change-password"))
            {
                sixthReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokenUser1);
                sixthReq.Content = JsonContent.Create(wrongPayload);
                var sixthResp = await client.SendAsync(sixthReq);
                Assert.Equal(HttpStatusCode.TooManyRequests, sixthResp.StatusCode);

                var body = await sixthResp.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(body);
                Assert.Equal("AUTH_CHANGE_PASSWORD_RATE_LIMIT", doc.RootElement.GetProperty("code").GetString());
                Assert.DoesNotContain("ActualPass", body);
                Assert.DoesNotContain("WrongCurrentPassword", body);
            }

            // User 2 has an independent counter and is NOT rate-limited
            using (var user2Req = new HttpRequestMessage(HttpMethod.Post, "/api/Auth/change-password"))
            {
                user2Req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokenUser2);
                user2Req.Content = JsonContent.Create(wrongPayload);
                var user2Resp = await client.SendAsync(user2Req);
                Assert.Equal(HttpStatusCode.BadRequest, user2Resp.StatusCode);
            }
        }
    }
}
