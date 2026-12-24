using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.Tokens;
using QuizApi.Controllers;
using QuizApi.Models;
using Xunit;

namespace QuizApi.Tests
{
    public class AuthControllerTests
    {
        private const string TestJwtSecret = "UnitTestJwtSecretKey_MustBeAtLeast32BytesLong!";
        private const string TestJwtIssuer = "QuizApiTest";
        private const string TestJwtAudience = "QuizAppTestUsers";

        private static SqliteConnection CreateUsersConnection(bool caseInsensitiveUsername = false)
        {
            var connection = new SqliteConnection("DataSource=:memory:");
            connection.Open();

            var usernameCollation = caseInsensitiveUsername ? "COLLATE NOCASE " : string.Empty;

            using var cmd = connection.CreateCommand();
            cmd.CommandText = $@"
                CREATE TABLE Users (
                    UserId INTEGER PRIMARY KEY AUTOINCREMENT,
                    Username TEXT NULL {usernameCollation}UNIQUE,
                    PasswordHash TEXT NULL,
                    FullName TEXT NULL,
                    Email TEXT NULL,
                    Role TEXT NULL,
                    IsActive INTEGER NULL,
                    CreatedAt TEXT NULL
                );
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

        private static IConfiguration BuildJwtConfig(string? secretKey = TestJwtSecret)
        {
            var dict = new Dictionary<string, string?>
            {
                ["JwtSettings:Issuer"] = TestJwtIssuer,
                ["JwtSettings:Audience"] = TestJwtAudience,
                ["JwtSettings:ExpirationInMinutes"] = "120"
            };
            if (secretKey != null)
            {
                dict["JwtSettings:SecretKey"] = secretKey;
            }
            return new ConfigurationBuilder()
                .AddInMemoryCollection(dict)
                .Build();
        }

        [Fact]
        [Trait("Category", "Unit")]
        public async Task Login_WithValidCredentialsAndTrimmedUsername_ReturnsJwtAndUserWithEmail()
        {
            await using var conn = CreateUsersConnection();
            await using var db = CreateContext(conn);

            db.Users.Add(new User
            {
                Username = "alice",
                PasswordHash = BCrypt.Net.BCrypt.HashPassword("Secret@123"),
                FullName = "Alice Nguyen",
                Email = "alice@example.com",
                Role = "Admin",
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();

            var controller = new AuthController(db, BuildJwtConfig(), NullLogger<AuthController>.Instance);

            var result = await controller.Login(new LoginRequest
            {
                Username = "  alice  ",
                Password = "Secret@123"
            });

            var ok = Assert.IsType<OkObjectResult>(result);
            var json = JsonSerializer.SerializeToElement(ok.Value);

            var token = json.GetProperty("token").GetString();
            Assert.False(string.IsNullOrWhiteSpace(token));

            var userJson = json.GetProperty("user");
            Assert.Equal("alice", userJson.GetProperty("Username").GetString());
            Assert.Equal("Alice Nguyen", userJson.GetProperty("FullName").GetString());
            Assert.Equal("alice@example.com", userJson.GetProperty("Email").GetString());
            Assert.Equal("Admin", userJson.GetProperty("Role").GetString());

            // Verify token signature with UTF8 encoding matches Program.cs
            var tokenHandler = new JwtSecurityTokenHandler();
            var principal = tokenHandler.ValidateToken(token, new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidIssuer = TestJwtIssuer,
                ValidateAudience = true,
                ValidAudience = TestJwtAudience,
                ValidateLifetime = true,
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(TestJwtSecret))
            }, out _);

            Assert.Equal("alice", principal.FindFirst(ClaimTypes.Name)?.Value);
            Assert.Equal("Admin", principal.FindFirst(ClaimTypes.Role)?.Value);
        }

        [Fact]
        [Trait("Category", "Unit")]
        public async Task Login_WithWrongPassword_ReturnsUnauthorized()
        {
            await using var conn = CreateUsersConnection();
            await using var db = CreateContext(conn);

            db.Users.Add(new User
            {
                Username = "bob",
                PasswordHash = BCrypt.Net.BCrypt.HashPassword("CorrectPass"),
                FullName = "Bob",
                Role = "User",
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();

            var controller = new AuthController(db, BuildJwtConfig(), NullLogger<AuthController>.Instance);

            var result = await controller.Login(new LoginRequest
            {
                Username = "bob",
                Password = "WrongPass"
            });

            Assert.IsType<UnauthorizedObjectResult>(result);
        }

        [Fact]
        [Trait("Category", "Unit")]
        public async Task Login_WhenUserIsInactive_ReturnsUnauthorized()
        {
            await using var conn = CreateUsersConnection();
            await using var db = CreateContext(conn);

            db.Users.Add(new User
            {
                Username = "locked_user",
                PasswordHash = BCrypt.Net.BCrypt.HashPassword("Pass123"),
                FullName = "Locked User",
                Role = "User",
                IsActive = false,
                CreatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();

            var controller = new AuthController(db, BuildJwtConfig(), NullLogger<AuthController>.Instance);

            var result = await controller.Login(new LoginRequest
            {
                Username = "locked_user",
                Password = "Pass123"
            });

            Assert.IsType<UnauthorizedObjectResult>(result);
        }

        [Theory]
        [Trait("Category", "Unit")]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("not-a-bcrypt-hash")]
        public async Task Login_WhenPasswordHashIsNullOrInvalidFormat_ReturnsUnauthorizedInsteadOf500(string? storedHash)
        {
            await using var conn = CreateUsersConnection();
            await using var db = CreateContext(conn);

            db.Users.Add(new User
            {
                Username = "legacy_user",
                PasswordHash = storedHash,
                FullName = "Legacy",
                Role = "User",
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();

            var controller = new AuthController(db, BuildJwtConfig(), NullLogger<AuthController>.Instance);

            var result = await controller.Login(new LoginRequest
            {
                Username = "legacy_user",
                Password = "AnyPassword"
            });

            Assert.IsType<UnauthorizedObjectResult>(result);
        }

        [Theory]
        [Trait("Category", "Unit")]
        [InlineData("   ", "pass")]
        [InlineData("user", "")]
        public async Task Login_WithBlankUsernameOrEmptyPassword_ReturnsBadRequest(string username, string password)
        {
            await using var conn = CreateUsersConnection();
            await using var db = CreateContext(conn);
            var controller = new AuthController(db, BuildJwtConfig(), NullLogger<AuthController>.Instance);

            var result = await controller.Login(new LoginRequest
            {
                Username = username,
                Password = password
            });

            Assert.IsType<BadRequestObjectResult>(result);
        }

        [Fact]
        [Trait("Category", "Unit")]
        public async Task Login_RateLimit_Returns429OnEleventhAttempt()
        {
            await using var conn = CreateUsersConnection();
            await using (var seedDb = CreateContext(conn))
            {
                seedDb.Users.Add(new User
                {
                    Username = "ratelimit_user",
                    PasswordHash = BCrypt.Net.BCrypt.HashPassword("Pass123"),
                    FullName = "Rate Limit",
                    Role = "User",
                    IsActive = true,
                    CreatedAt = DateTime.UtcNow
                });
                await seedDb.SaveChangesAsync();
            }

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

            builder.Services.AddRateLimiter(Program.ConfigureAuthLoginRateLimiter);
            builder.Services.AddDbContext<QuizDbContext>(options => options.UseSqlite(conn));
            builder.Services.AddControllers().AddApplicationPart(typeof(AuthController).Assembly);

            await using var app = builder.Build();
            app.UseRateLimiter();
            app.MapControllers();
            await app.StartAsync();

            var client = app.GetTestClient();

            for (int i = 0; i < 10; i++)
            {
                var resp = await client.PostAsJsonAsync("/api/Auth/login", new LoginRequest
                {
                    Username = "ratelimit_user",
                    Password = "WrongPassword"
                });
                Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
            }

            var eleventh = await client.PostAsJsonAsync("/api/Auth/login", new LoginRequest
            {
                Username = "ratelimit_user",
                Password = "WrongPassword"
            });
            Assert.Equal(HttpStatusCode.TooManyRequests, eleventh.StatusCode);

            var body = await eleventh.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            Assert.Equal("AUTH_RATE_LIMIT_EXCEEDED", doc.RootElement.GetProperty("code").GetString());
        }

        [Fact]
        [Trait("Category", "Unit")]
        public async Task Login_IssuesUniqueJtiClaimPerLoginSession()
        {
            await using var conn = CreateUsersConnection();
            await using var db = CreateContext(conn);

            db.Users.Add(new User
            {
                Username = "session_user",
                PasswordHash = BCrypt.Net.BCrypt.HashPassword("Secret@123"),
                FullName = "Session User",
                Role = "User",
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();

            var controller = new AuthController(db, BuildJwtConfig(), NullLogger<AuthController>.Instance);

            var res1 = Assert.IsType<OkObjectResult>(await controller.Login(new LoginRequest
            {
                Username = "session_user",
                Password = "Secret@123"
            }));
            var res2 = Assert.IsType<OkObjectResult>(await controller.Login(new LoginRequest
            {
                Username = "session_user",
                Password = "Secret@123"
            }));

            var token1 = JsonSerializer.SerializeToElement(res1.Value).GetProperty("token").GetString();
            var token2 = JsonSerializer.SerializeToElement(res2.Value).GetProperty("token").GetString();

            var handler = new JwtSecurityTokenHandler();
            var jti1 = handler.ReadJwtToken(token1).Id;
            var jti2 = handler.ReadJwtToken(token2).Id;

            Assert.False(string.IsNullOrWhiteSpace(jti1));
            Assert.False(string.IsNullOrWhiteSpace(jti2));
            Assert.NotEqual(jti1, jti2);
        }

        [Theory]
        [Trait("Category", "Unit")]
        [InlineData("alice01")]
        [InlineData("ALICE01")]
        [InlineData("aLiCe01")]
        public async Task Login_WithDifferentUsernameCasingOnCaseInsensitiveDb_ReturnsUnauthorized(string inputUsername)
        {
            await using var conn = CreateUsersConnection(caseInsensitiveUsername: true);
            await using var db = CreateContext(conn);

            db.Users.Add(new User
            {
                Username = "Alice01",
                PasswordHash = BCrypt.Net.BCrypt.HashPassword("Secret@123"),
                FullName = "Alice Nguyen",
                Role = "User",
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();

            var controller = new AuthController(db, BuildJwtConfig(), NullLogger<AuthController>.Instance);

            var wrongCaseResult = await controller.Login(new LoginRequest
            {
                Username = inputUsername,
                Password = "Secret@123"
            });

            Assert.IsType<UnauthorizedObjectResult>(wrongCaseResult);

            var exactCaseResult = await controller.Login(new LoginRequest
            {
                Username = "Alice01",
                Password = "Secret@123"
            });

            Assert.IsType<OkObjectResult>(exactCaseResult);
        }

        [Theory]
        [Trait("Category", "Unit")]
        [InlineData("secret@123")]
        [InlineData("SECRET@123")]
        public async Task Login_WithDifferentPasswordCasing_ReturnsUnauthorized(string inputPassword)
        {
            await using var conn = CreateUsersConnection(caseInsensitiveUsername: true);
            await using var db = CreateContext(conn);

            db.Users.Add(new User
            {
                Username = "Alice01",
                PasswordHash = BCrypt.Net.BCrypt.HashPassword("Secret@123"),
                FullName = "Alice Nguyen",
                Role = "User",
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();

            var controller = new AuthController(db, BuildJwtConfig(), NullLogger<AuthController>.Instance);

            var result = await controller.Login(new LoginRequest
            {
                Username = "Alice01",
                Password = inputPassword
            });

            Assert.IsType<UnauthorizedObjectResult>(result);
        }
    }
}
