using System;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using QuizApi.Models;

namespace QuizApi.Services
{
    public interface ITokenRevocationService
    {
        Task RevokeTokenAsync(string tokenId, int? userId, DateTime expiresAtUtc, CancellationToken cancellationToken = default);
        Task<bool> IsTokenRevokedAsync(string tokenId, CancellationToken cancellationToken = default);
        Task<int> CleanupExpiredTokensAsync(CancellationToken cancellationToken = default);
    }

    public static class TokenIdentifierHelper
    {
        public const int MaxTokenIdLength = 128;

        public static string? ExtractTokenId(
            ClaimsPrincipal? principal,
            string? authorizationHeader = null,
            SecurityToken? securityToken = null)
        {
            var jti = principal?.FindFirst(System.IdentityModel.Tokens.Jwt.JwtRegisteredClaimNames.Jti)?.Value;
            if (!string.IsNullOrWhiteSpace(jti))
            {
                var trimmed = jti.Trim();
                return trimmed.Length <= MaxTokenIdLength
                    ? trimmed
                    : HashToken(trimmed);
            }

            var rawToken = ExtractRawToken(authorizationHeader, securityToken);
            if (!string.IsNullOrWhiteSpace(rawToken))
            {
                return HashToken(rawToken);
            }

            return null;
        }

        public static DateTime? ExtractExpiresAtUtc(
            ClaimsPrincipal? principal,
            string? authorizationHeader = null,
            SecurityToken? securityToken = null)
        {
            var expClaim = principal?.FindFirst(System.IdentityModel.Tokens.Jwt.JwtRegisteredClaimNames.Exp)?.Value;
            if (long.TryParse(expClaim, out var expSeconds) && expSeconds > 0)
            {
                return DateTimeOffset.FromUnixTimeSeconds(expSeconds).UtcDateTime;
            }

            if (securityToken != null && securityToken.ValidTo != DateTime.MinValue)
            {
                return DateTime.SpecifyKind(securityToken.ValidTo, DateTimeKind.Utc);
            }

            var rawToken = ExtractRawToken(authorizationHeader, securityToken);
            if (!string.IsNullOrWhiteSpace(rawToken))
            {
                try
                {
                    var handler = new JsonWebTokenHandler();
                    if (handler.CanReadToken(rawToken))
                    {
                        var jwt = handler.ReadJsonWebToken(rawToken);
                        if (jwt.ValidTo != DateTime.MinValue)
                        {
                            return DateTime.SpecifyKind(jwt.ValidTo, DateTimeKind.Utc);
                        }
                    }
                }
                catch
                {
                    // Bỏ qua nếu token không đọc được claim exp
                }
            }

            return null;
        }

        private static string? ExtractRawToken(string? authorizationHeader, SecurityToken? securityToken)
        {
            if (securityToken is JsonWebToken jsonWebToken && !string.IsNullOrWhiteSpace(jsonWebToken.EncodedToken))
            {
                return jsonWebToken.EncodedToken.Trim();
            }

            if (securityToken is JwtSecurityToken jwtSecurityToken && !string.IsNullOrWhiteSpace(jwtSecurityToken.RawData))
            {
                return jwtSecurityToken.RawData.Trim();
            }

            if (!string.IsNullOrWhiteSpace(authorizationHeader) &&
                authorizationHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                var token = authorizationHeader["Bearer ".Length..].Trim();
                if (!string.IsNullOrWhiteSpace(token))
                {
                    return token;
                }
            }

            return null;
        }

        private static string HashToken(string value)
        {
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
            return $"sha256:{Convert.ToHexString(hash).ToLowerInvariant()}";
        }
    }

    public class TokenRevocationService : ITokenRevocationService
    {
        private const string CacheKeyPrefix = "revoked_jwt:";
        private readonly QuizDbContext _context;
        private readonly IMemoryCache? _cache;
        private readonly ILogger<TokenRevocationService>? _logger;

        public TokenRevocationService(
            QuizDbContext context,
            IMemoryCache? cache = null,
            ILogger<TokenRevocationService>? logger = null)
        {
            _context = context;
            _cache = cache;
            _logger = logger;
        }

        public async Task RevokeTokenAsync(
            string tokenId,
            int? userId,
            DateTime expiresAtUtc,
            CancellationToken cancellationToken = default)
        {
            var normalizedId = NormalizeTokenId(tokenId);
            if (string.IsNullOrEmpty(normalizedId))
            {
                return;
            }

            var utcNow = DateTime.UtcNow;
            var normalizedExpiresAtUtc = expiresAtUtc.Kind == DateTimeKind.Utc
                ? expiresAtUtc
                : expiresAtUtc.ToUniversalTime();

            if (normalizedExpiresAtUtc <= utcNow)
            {
                CacheRevoked(normalizedId, utcNow.AddMinutes(1));
                return;
            }

            var alreadyRevoked = await _context.RevokedTokens
                .AsNoTracking()
                .AnyAsync(t => t.Jti == normalizedId, cancellationToken);

            if (alreadyRevoked)
            {
                CacheRevoked(normalizedId, normalizedExpiresAtUtc);
                return;
            }

            var entry = new RevokedToken
            {
                Jti = normalizedId,
                UserId = userId,
                RevokedAtUtc = utcNow,
                ExpiresAtUtc = normalizedExpiresAtUtc
            };

            _context.RevokedTokens.Add(entry);
            try
            {
                await _context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                // Xử lý race condition nếu cùng token bị thu hồi đồng thời ở 2 request
                _context.Entry(entry).State = EntityState.Detached;
                var existsAfterConflict = await _context.RevokedTokens
                    .AsNoTracking()
                    .AnyAsync(t => t.Jti == normalizedId, cancellationToken);

                if (!existsAfterConflict)
                {
                    throw;
                }
            }

            CacheRevoked(normalizedId, normalizedExpiresAtUtc);
        }

        public async Task<bool> IsTokenRevokedAsync(
            string tokenId,
            CancellationToken cancellationToken = default)
        {
            var normalizedId = NormalizeTokenId(tokenId);
            if (string.IsNullOrEmpty(normalizedId))
            {
                return false;
            }

            var cacheKey = BuildCacheKey(normalizedId);
            if (_cache != null && _cache.TryGetValue(cacheKey, out bool cachedRevoked) && cachedRevoked)
            {
                return true;
            }

            var utcNow = DateTime.UtcNow;
            var revoked = await _context.RevokedTokens
                .AsNoTracking()
                .Where(t => t.Jti == normalizedId && t.ExpiresAtUtc > utcNow)
                .Select(t => new { t.ExpiresAtUtc })
                .FirstOrDefaultAsync(cancellationToken);

            if (revoked == null)
            {
                return false;
            }

            CacheRevoked(normalizedId, revoked.ExpiresAtUtc);
            return true;
        }

        public async Task<int> CleanupExpiredTokensAsync(CancellationToken cancellationToken = default)
        {
            var utcNow = DateTime.UtcNow;
            var deleted = await _context.RevokedTokens
                .Where(t => t.ExpiresAtUtc <= utcNow)
                .ExecuteDeleteAsync(cancellationToken);

            if (deleted > 0)
            {
                _logger?.LogInformation("Đã dọn dẹp {Count} JWT đã hết hạn khỏi bảng RevokedTokens.", deleted);
            }

            return deleted;
        }

        private void CacheRevoked(string normalizedId, DateTime expiresAtUtc)
        {
            if (_cache == null)
            {
                return;
            }

            var utcExpiry = expiresAtUtc.Kind == DateTimeKind.Utc
                ? expiresAtUtc
                : DateTime.SpecifyKind(expiresAtUtc, DateTimeKind.Utc);

            if (utcExpiry <= DateTime.UtcNow)
            {
                return;
            }

            _cache.Set(BuildCacheKey(normalizedId), true, new MemoryCacheEntryOptions
            {
                AbsoluteExpiration = new DateTimeOffset(utcExpiry, TimeSpan.Zero)
            });
        }

        private static string NormalizeTokenId(string tokenId) => tokenId?.Trim() ?? string.Empty;

        private static string BuildCacheKey(string normalizedId) => $"{CacheKeyPrefix}{normalizedId}";
    }

    public class RevokedTokenCleanupService : BackgroundService
    {
        private static readonly TimeSpan CleanupInterval = TimeSpan.FromHours(1);
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly ILogger<RevokedTokenCleanupService> _logger;

        public RevokedTokenCleanupService(
            IServiceScopeFactory scopeFactory,
            ILogger<RevokedTokenCleanupService> logger)
        {
            _scopeFactory = scopeFactory;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            using var timer = new PeriodicTimer(CleanupInterval);
            try
            {
                while (await timer.WaitForNextTickAsync(stoppingToken))
                {
                    try
                    {
                        using var scope = _scopeFactory.CreateScope();
                        var revocationService = scope.ServiceProvider.GetRequiredService<ITokenRevocationService>();
                        await revocationService.CleanupExpiredTokensAsync(stoppingToken);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Không thể dọn dẹp RevokedTokens hết hạn trong lần chạy định kỳ.");
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Dừng nền bình thường khi tắt ứng dụng
            }
        }
    }
}
