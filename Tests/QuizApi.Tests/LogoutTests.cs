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
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using QuizApi.Controllers;
using QuizApi.Models;
using QuizApi.Services;
using Xunit;

namespace QuizApi.Tests
{
    public class LogoutTests
    {
        private const string TestJwtSecret = "LogoutUnitTestJwtSecretKey_MustBeAtLeast32Bytes!";
        private const string TestJwtIssuer = "QuizApiLogoutTest";
        private const string TestJwtAudience = "QuizAppLogoutUsers";

        private static SqliteConnection CreateAuthConnection()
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
                CREATE TABLE RevokedTokens (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    Jti TEXT NOT NULL UNIQUE,
                    UserId INTEGER NULL,
                    RevokedAtUtc TEXT NOT NULL,
                    ExpiresAtUtc TEXT NOT NULL
                );
                CREATE INDEX IX_RevokedTokens_ExpiresAtUtc ON RevokedTokens (ExpiresAtUtc);
            ";
            cmd.ExecuteNonQuery();
            return connection;
        }

        private static QuizDbContext CreateContext(SqliteConnection connection)
        {
            var options = new DbContextOptionsBuilder<QuizDbContext>()
                .UseSqlite(connection)
                .Options;
            return new QuizDbContext(options);
        }

        private static async Task<WebApplication> BuildTestAppAsync(SqliteConnection conn)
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

            builder.Services.AddMemoryCache();
            builder.Services.AddScoped<ITokenRevocationService, TokenRevocationService>();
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
                    Program.ConfigureJwtTokenValidationEvents(options);
                });
            builder.Services.AddAuthorization();
            builder.Services.AddRateLimiter(options =>
            {
                Program.ConfigureAuthLoginRateLimiter(options);
                Program.ConfigureAuthChangePasswordRateLimiter(options);
            });
            builder.Services.AddDbContext<QuizDbContext>(options => options.UseSqlite(conn));
            builder.Services.AddControllers().AddApplicationPart(typeof(AuthController).Assembly);

            var app = builder.Build();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseRateLimiter();
            app.MapControllers();
            await app.StartAsync();
            return app;
        }

        private static async Task SeedUserAsync(SqliteConnection conn, string username, string password)
        {
            await using var db = CreateContext(conn);
            db.Users.Add(new User
            {
                Username = username,
                PasswordHash = BCrypt.Net.BCrypt.HashPassword(password),
                FullName = "Test User",
                Role = "User",
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        private static async Task<string> LoginAndGetTokenAsync(HttpClient client, string username, string password)
        {
            var resp = await client.PostAsJsonAsync("/api/Auth/login", new LoginRequest
            {
                Username = username,
                Password = password
            });
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var body = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            var token = doc.RootElement.GetProperty("token").GetString();
            Assert.False(string.IsNullOrWhiteSpace(token));
            return token!;
        }

        [Fact]
        [Trait("Category", "Unit")]
        public async Task Logout_WithoutToken_ReturnsUnauthorized()
        {
            await using var conn = CreateAuthConnection();
            await using var app = await BuildTestAppAsync(conn);
            var client = app.GetTestClient();

            var resp = await client.PostAsync("/api/Auth/logout", null);
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        }

        [Fact]
        [Trait("Category", "Unit")]
        public async Task Logout_WithValidJwt_RevokesTokenAndSubsequentRequestReturns401TokenRevoked()
        {
            await using var conn = CreateAuthConnection();
            await SeedUserAsync(conn, "logout_user", "Pass@123");
            await using var app = await BuildTestAppAsync(conn);
            var client = app.GetTestClient();

            var token = await LoginAndGetTokenAsync(client, "logout_user", "Pass@123");

            using var logoutReq = new HttpRequestMessage(HttpMethod.Post, "/api/Auth/logout");
            logoutReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var logoutResp = await client.SendAsync(logoutReq);
            Assert.Equal(HttpStatusCode.OK, logoutResp.StatusCode);

            // Kiểm tra đã lưu bản ghi vào RevokedTokens
            await using (var db = CreateContext(conn))
            {
                Assert.Equal(1, await db.RevokedTokens.CountAsync());
            }

            // Gọi lại API bảo vệ bằng token vừa đăng xuất -> phải bị từ chối 401 TOKEN_REVOKED
            using var reuseReq = new HttpRequestMessage(HttpMethod.Post, "/api/Auth/logout");
            reuseReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var reuseResp = await client.SendAsync(reuseReq);
            Assert.Equal(HttpStatusCode.Unauthorized, reuseResp.StatusCode);

            var body = await reuseResp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            Assert.Equal("TOKEN_REVOKED", doc.RootElement.GetProperty("code").GetString());
        }

        [Fact]
        [Trait("Category", "Unit")]
        public async Task Logout_RevokingOneSession_DoesNotInvalidateOtherSessionOfSameUser()
        {
            await using var conn = CreateAuthConnection();
            await SeedUserAsync(conn, "multi_session_user", "Pass@123");
            await using var app = await BuildTestAppAsync(conn);
            var client = app.GetTestClient();

            var token1 = await LoginAndGetTokenAsync(client, "multi_session_user", "Pass@123");
            var token2 = await LoginAndGetTokenAsync(client, "multi_session_user", "Pass@123");

            // Đăng xuất phiên 1
            using var logout1 = new HttpRequestMessage(HttpMethod.Post, "/api/Auth/logout");
            logout1.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token1);
            var resp1 = await client.SendAsync(logout1);
            Assert.Equal(HttpStatusCode.OK, resp1.StatusCode);

            // Phiên 1 bị thu hồi
            using var check1 = new HttpRequestMessage(HttpMethod.Post, "/api/Auth/logout");
            check1.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token1);
            var checkResp1 = await client.SendAsync(check1);
            Assert.Equal(HttpStatusCode.Unauthorized, checkResp1.StatusCode);

            // Phiên 2 vẫn hợp lệ (đăng xuất được -> 200 OK)
            using var logout2 = new HttpRequestMessage(HttpMethod.Post, "/api/Auth/logout");
            logout2.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token2);
            var resp2 = await client.SendAsync(logout2);
            Assert.Equal(HttpStatusCode.OK, resp2.StatusCode);
        }

        [Fact]
        [Trait("Category", "Unit")]
        public async Task Logout_WithJwtMissingJtiClaim_RevokesUsingTokenHashFallback()
        {
            await using var conn = CreateAuthConnection();
            await SeedUserAsync(conn, "legacy_jwt_user", "Pass@123");
            await using var app = await BuildTestAppAsync(conn);
            var client = app.GetTestClient();

            var handler = new JwtSecurityTokenHandler();
            var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(TestJwtSecret));
            var legacyToken = handler.WriteToken(handler.CreateToken(new SecurityTokenDescriptor
            {
                Subject = new ClaimsIdentity(new[]
                {
                    new Claim(ClaimTypes.NameIdentifier, "1"),
                    new Claim(ClaimTypes.Name, "legacy_jwt_user"),
                    new Claim(ClaimTypes.Role, "User")
                }),
                Expires = DateTime.UtcNow.AddMinutes(30),
                Issuer = TestJwtIssuer,
                Audience = TestJwtAudience,
                SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256Signature)
            }));

            using var logoutReq = new HttpRequestMessage(HttpMethod.Post, "/api/Auth/logout");
            logoutReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", legacyToken);
            var logoutResp = await client.SendAsync(logoutReq);
            Assert.Equal(HttpStatusCode.OK, logoutResp.StatusCode);

            using var reuseReq = new HttpRequestMessage(HttpMethod.Post, "/api/Auth/logout");
            reuseReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", legacyToken);
            var reuseResp = await client.SendAsync(reuseReq);
            Assert.Equal(HttpStatusCode.Unauthorized, reuseResp.StatusCode);

            var body = await reuseResp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            Assert.Equal("TOKEN_REVOKED", doc.RootElement.GetProperty("code").GetString());
        }

        [Fact]
        [Trait("Category", "Unit")]
        public async Task TokenRevocationService_IsIdempotentAndPersistsAcrossFreshCache()
        {
            await using var conn = CreateAuthConnection();
            await using var db1 = CreateContext(conn);
            using var cache1 = new MemoryCache(new MemoryCacheOptions());
            var service1 = new TokenRevocationService(db1, cache1);

            var expires = DateTime.UtcNow.AddMinutes(30);
            await service1.RevokeTokenAsync("jti-duplicate-test", 42, expires);
            await service1.RevokeTokenAsync("jti-duplicate-test", 42, expires);

            Assert.Equal(1, await db1.RevokedTokens.CountAsync());
            Assert.True(await service1.IsTokenRevokedAsync("jti-duplicate-test"));

            // Mô phỏng restart server với MemoryCache mới hoàn toàn
            await using var db2 = CreateContext(conn);
            using var cache2 = new MemoryCache(new MemoryCacheOptions());
            var service2 = new TokenRevocationService(db2, cache2);

            Assert.True(await service2.IsTokenRevokedAsync("jti-duplicate-test"));
            Assert.False(await service2.IsTokenRevokedAsync("jti-other"));
        }

        [Fact]
        [Trait("Category", "Unit")]
        public async Task TokenRevocationService_CleanupExpiredTokens_RemovesOnlyExpiredRows()
        {
            await using var conn = CreateAuthConnection();
            await using var db = CreateContext(conn);
            db.RevokedTokens.AddRange(
                new RevokedToken
                {
                    Jti = "expired-jti",
                    UserId = 1,
                    RevokedAtUtc = DateTime.UtcNow.AddHours(-2),
                    ExpiresAtUtc = DateTime.UtcNow.AddMinutes(-5)
                },
                new RevokedToken
                {
                    Jti = "active-jti",
                    UserId = 1,
                    RevokedAtUtc = DateTime.UtcNow.AddMinutes(-1),
                    ExpiresAtUtc = DateTime.UtcNow.AddMinutes(30)
                });
            await db.SaveChangesAsync();

            var service = new TokenRevocationService(db);
            var deleted = await service.CleanupExpiredTokensAsync();

            Assert.Equal(1, deleted);
            Assert.False(await db.RevokedTokens.AnyAsync(t => t.Jti == "expired-jti"));
            Assert.True(await db.RevokedTokens.AnyAsync(t => t.Jti == "active-jti"));
        }
    }
}
