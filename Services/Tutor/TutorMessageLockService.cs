using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using QuizApi.Models;

namespace QuizApi.Services.Tutor
{
    public sealed class TutorMessageLockHandle : IAsyncDisposable
    {
        private readonly SemaphoreSlim? _semaphore;
        private int _disposed;

        public bool Acquired { get; }
        public string LockName { get; }

        public TutorMessageLockHandle(string lockName, bool acquired, SemaphoreSlim? semaphore = null)
        {
            LockName = lockName;
            Acquired = acquired;
            _semaphore = semaphore;
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0 && Acquired && _semaphore != null)
            {
                _semaphore.Release();
            }
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>
    /// Khóa độc quyền ngắn hạn theo (username, messageId) cho Pha 1 (Claim) và Pha 3 (Commit/Release) của Tutor Continue.
    /// Theo đúng pattern của DraftLockAndLinkService: dùng sp_getapplock trên SQL Server và SemaphoreSlim trên SQLite/InMemory.
    /// KHÔNG giữ transaction hay lock này mở trong lúc chờ stream từ Groq.
    /// </summary>
    public static class TutorMessageLockService
    {
        private const int DefaultLockTimeoutMs = 2000;
        private static readonly ConcurrentDictionary<string, SemaphoreSlim> InProcessLocks = new(StringComparer.OrdinalIgnoreCase);

        public static string BuildLockName(string username, int messageId)
        {
            var safeUser = (username ?? "user").Trim().ToLowerInvariant();
            var raw = $"quizchat_tutor_msg_{safeUser}_{messageId}";
            return raw.Length > 250 ? raw.Substring(0, 250) : raw;
        }

        public static async Task<TutorMessageLockHandle> AcquireAsync(
            QuizDbContext context,
            IDbContextTransaction transaction,
            string username,
            int messageId,
            int timeoutMs = DefaultLockTimeoutMs,
            CancellationToken cancellationToken = default)
        {
            var lockName = BuildLockName(username, messageId);

            if (context.Database.IsSqlServer())
            {
                var dbConn = context.Database.GetDbConnection();
                await using var cmd = dbConn.CreateCommand();
                cmd.Transaction = transaction.GetDbTransaction();
                cmd.CommandText = @"
                    DECLARE @res INT;
                    EXEC @res = sp_getapplock
                        @Resource = @LockResource,
                        @LockMode = N'Exclusive',
                        @LockOwner = N'Transaction',
                        @LockTimeout = @LockTimeoutMs;
                    SELECT @res;";

                var resParam = cmd.CreateParameter();
                resParam.ParameterName = "@LockResource";
                resParam.Value = lockName;
                cmd.Parameters.Add(resParam);

                var timeoutParam = cmd.CreateParameter();
                timeoutParam.ParameterName = "@LockTimeoutMs";
                timeoutParam.Value = Math.Max(0, timeoutMs);
                cmd.Parameters.Add(timeoutParam);

                var scalar = await cmd.ExecuteScalarAsync(cancellationToken);
                var lockResult = Convert.ToInt32(scalar);
                return new TutorMessageLockHandle(lockName, acquired: lockResult >= 0, semaphore: null);
            }

            var sem = InProcessLocks.GetOrAdd(lockName, _ => new SemaphoreSlim(1, 1));
            bool entered = await sem.WaitAsync(Math.Max(0, timeoutMs), cancellationToken);
            return new TutorMessageLockHandle(lockName, acquired: entered, semaphore: entered ? sem : null);
        }
    }
}
