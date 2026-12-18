using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using QuizApi.Models;
using QuizApi.Services;
using Xunit;

namespace QuizApi.Tests
{
    public class WrongQuestionCacheSingleFlightTests
    {
        private static async Task<(SqliteConnection Keeper, string ConnectionString, int QuestionId)> CreateSharedWrongQuestionDbAsync(int[] userIds)
        {
            var connString = $"Data Source=wq_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
            var keeper = new SqliteConnection(connString);
            await keeper.OpenAsync();

            using (var schemaConn = SqliteQuizTestFixture.CreateInitializedConnection())
            {
                schemaConn.BackupDatabase(keeper);
            }

            await using var seedConn = new SqliteConnection(connString);
            await seedConn.OpenAsync();
            await using var db = SqliteQuizTestFixture.CreateDbContext(seedConn);

            const int questionId = 200;
            const int examId = 10;
            int resultId = 100;
            foreach (var uid in userIds)
            {
                await SqliteQuizTestFixture.SeedMissedQuestionAsync(
                    db,
                    userId: uid,
                    examId: examId,
                    resultId: resultId++,
                    questionId: questionId,
                    content: "2 + 2 bằng mấy?",
                    optionA: "3",
                    optionB: "4",
                    optionC: "5",
                    optionD: "6",
                    correctOption: "B",
                    explanation: "Vì 2 + 2 = 4.",
                    createProgress: true,
                    isMastered: false,
                    isDismissed: false);
            }

            return (keeper, connString, questionId);
        }

        private static async Task<(SqliteConnection Conn, QuizDbContext Db)> OpenSharedDbContextAsync(string connectionString)
        {
            var conn = new SqliteConnection(connectionString);
            await conn.OpenAsync();
            using (var pragma = conn.CreateCommand())
            {
                pragma.CommandText = "PRAGMA busy_timeout = 5000;";
                await pragma.ExecuteNonQueryAsync();
            }
            var db = SqliteQuizTestFixture.CreateDbContext(conn);
            return (conn, db);
        }

        [Fact]
        public void Cache_EnforcesBothCharLimitAndUtf8ByteLimit_AndIsolatesFromAppMemoryCache()
        {
            var options = new AiResilienceOptions
            {
                CacheMaxEntries = 1000,
                CacheMaxAnswerChars = 16000,
                CacheMaxEntryBytes = 32768
            };
            using var cache = new WrongQuestionAiCacheService(options);

            // 15,000-char Vietnamese Unicode string: passes 16,000-char check, exceeds 32,768 UTF-8 bytes (~45 KB)
            var vietnameseLarge = new string('ệ', 15000);
            Assert.True(vietnameseLarge.Length <= 16000);
            Assert.True(Encoding.UTF8.GetByteCount(vietnameseLarge) > 32768);

            var storedLarge = cache.TrySet("k-large", new WrongQuestionAiCacheEntry(vietnameseLarge, "stop", "openai/gpt-oss-20b", Encoding.UTF8.GetByteCount(vietnameseLarge)));
            Assert.False(storedLarge);
            Assert.False(cache.TryGet("k-large", out _));

            // Normal entry stores with Size = 1
            var normal = "Gợi ý giải thích ngắn gọn.";
            var storedNormal = cache.TrySet("k-normal", new WrongQuestionAiCacheEntry(normal, "stop", "openai/gpt-oss-20b", Encoding.UTF8.GetByteCount(normal)));
            Assert.True(storedNormal);
            Assert.True(cache.TryGet("k-normal", out var fetched));
            Assert.Equal(normal, fetched!.Answer);
            Assert.Equal(1, cache.CachedEntryCount);
            Assert.True(cache.EstimatedCachedBytes > 0);
        }

        [Fact]
        public void CacheKey_SeparatesHintExplain_InvalidatesOnImageUrlSnapshotOrPromptVersionChange_AndHashesDecodedImageBytes()
        {
            var options = new AiResilienceOptions();
            using var cache = new WrongQuestionAiCacheService(options);

            var q = new AuthoritativeMissedQuestion
            {
                QuestionId = 10,
                Content = "Câu hỏi gốc",
                OptionA = "A",
                OptionB = "B",
                OptionC = "C",
                OptionD = "D",
                ImageUrl = "https://cdn.example.com/a.png",
                Category = "Math",
                Level = "Easy",
                CorrectOption = "B",
                Explanation = "Bí mật đáp án B"
            };

            Assert.True(WrongQuestionService.TryBuildAiPrompts(q, isMastered: false, out _, out var hintUser));
            Assert.DoesNotContain("Bí mật đáp án B", hintUser);
            Assert.DoesNotContain("correctOption", hintUser);

            var kHint = cache.BuildCacheKey(10, "hint", 1, hintUser, q.ImageUrl, 2000, "low");
            var kExplain = cache.BuildCacheKey(10, "explain", 1, hintUser, q.ImageUrl, 2000, "low");
            var kV2 = cache.BuildCacheKey(10, "hint", 2, hintUser, q.ImageUrl, 2000, "low");
            var kImgUrl = cache.BuildCacheKey(10, "hint", 1, hintUser, "https://cdn.example.com/b.png", 2000, "low");
            var kSnapshot = cache.BuildCacheKey(10, "hint", 1, hintUser + " ", q.ImageUrl, 2000, "low");
            var kBytes1 = cache.BuildCacheKey(10, "hint", 1, hintUser, q.ImageUrl, 2000, "low", new[] { ("image/png", new byte[] { 1, 2, 3 }) });
            var kBytes2 = cache.BuildCacheKey(10, "hint", 1, hintUser, q.ImageUrl, 2000, "low", new[] { ("image/png", new byte[] { 1, 2, 4 }) });

            var all = new[] { kHint, kExplain, kV2, kImgUrl, kSnapshot, kBytes1, kBytes2 };
            Assert.Equal(all.Length, all.Distinct().Count());
        }

        [Fact]
        public async Task SingleFlight_LeaderCancelsWhileWaiterActive_ContinuesFlightAndWaiterRunsOwnPhase3a()
        {
            var (keeper, connString, questionId) = await CreateSharedWrongQuestionDbAsync(new[] { 1, 2, 3 });
            await using var _ = keeper;

            var options = new AiResilienceOptions { UserDailyLimit = 10 };
            var quota = new UserAiDailyQuotaService(options);
            using var cache = new WrongQuestionAiCacheService(options, quota);

            var leaderStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseAi = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var fakeAi = new FakeGroqChatClient
            {
                ResponseToReturn = "Gợi ý chuẩn xác",
                OnBeforeReturnAsync = async (_, _) =>
                {
                    leaderStarted.TrySetResult();
                    await releaseAi.Task;
                }
            };

            var sp = new ServiceCollection()
                .AddSingleton<IGroqChatClient>(fakeAi)
                .BuildServiceProvider();

            using var leaderCts = new CancellationTokenSource();

            var leaderTask = Task.Run(async () =>
            {
                var (c, db) = await OpenSharedDbContextAsync(connString);
                await using var _c = c;
                await using var _db = db;
                var svc = new WrongQuestionService(db, NullLogger<WrongQuestionService>.Instance, sp, quota, cache, null, options);
                return await svc.AskAiWrongQuestionAsync(1, questionId, leaderCts.Token);
            });

            await leaderStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var waiter2Task = Task.Run(async () =>
            {
                var (c, db) = await OpenSharedDbContextAsync(connString);
                await using var _c = c;
                await using var _db = db;
                var svc = new WrongQuestionService(db, NullLogger<WrongQuestionService>.Instance, sp, quota, cache, null, options);
                return await svc.AskAiWrongQuestionAsync(2, questionId, CancellationToken.None);
            });

            var waiter3Task = Task.Run(async () =>
            {
                var (c, db) = await OpenSharedDbContextAsync(connString);
                await using var _c = c;
                await using var _db = db;
                var svc = new WrongQuestionService(db, NullLogger<WrongQuestionService>.Instance, sp, quota, cache, null, options);
                return await svc.AskAiWrongQuestionAsync(3, questionId, CancellationToken.None);
            });

            // Wait briefly so waiters join the open flight, then dismiss user 3's wrong question and cancel leader
            await Task.Delay(150);
            {
                var (c, dismissDb) = await OpenSharedDbContextAsync(connString);
                await using var _c = c;
                await using var _db = dismissDb;
                var prog3 = await dismissDb.WrongQuestionProgress.FirstAsync(p => p.UserId == 3 && p.QuestionId == questionId);
                prog3.IsDismissed = true;
                prog3.DismissedAt = AppTimeHelper.NowVietnam();
                await dismissDb.SaveChangesAsync();
            }

            leaderCts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => leaderTask);

            // Release AI -> flight MUST still be alive for Waiters 2 and 3
            releaseAi.SetResult();

            var res2 = await waiter2Task;
            var res3 = await waiter3Task;

            Assert.Equal(200, res2.StatusCode);
            Assert.Equal("Gợi ý chuẩn xác", res2.Data!.Answer);
            // User 3 ran its own Phase 3a SQL recheck -> gets 404 even though Leader & Waiter 2 succeeded!
            Assert.Equal(404, res3.StatusCode);
            Assert.Single(fakeAi.CapturedCalls);
        }

        [Fact]
        public async Task SingleFlight_LastParticipantCancels_CancelsFlightCts()
        {
            var options = new AiResilienceOptions { UserDailyLimit = 10 };
            var quota = new UserAiDailyQuotaService(options);
            using var cache = new WrongQuestionAiCacheService(options, quota);

            var flightStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var flightTokenCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            using var leaderCts = new CancellationTokenSource();
            var reserve = quota.TryReserve(1, "User");

            var task = cache.ExecuteSingleFlightAsync(
                "k-solo",
                reserve.Handle,
                TimeSpan.FromSeconds(30),
                async (ctx, flightCt) =>
                {
                    flightStarted.TrySetResult();
                    try
                    {
                        await Task.Delay(Timeout.Infinite, flightCt);
                    }
                    catch (OperationCanceledException)
                    {
                        flightTokenCancelled.TrySetResult();
                        throw;
                    }
                    return new SingleFlightExecutionOutcome(false, null, null, ctx.ToOutcome(), false);
                },
                leaderCts.Token);

            await flightStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            leaderCts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
            await flightTokenCancelled.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }

        [Fact]
        public async Task SingleFlight_WaiterCancelsBetweenDispatchAndOutput_SettlesOnImmutableAiExecutionOutcome()
        {
            // Subcase A: flight hits 429 before output -> BOTH Leader and departed Waiter settle Refund
            {
                var options = new AiResilienceOptions { UserDailyLimit = 10 };
                var quota = new UserAiDailyQuotaService(options);
                using var cache = new WrongQuestionAiCacheService(options, quota);

                var dispatched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

                var hLeader = quota.TryReserve(1, "User").Handle!;
                var hWaiter = quota.TryReserve(2, "User").Handle!;

                var leaderTask = cache.ExecuteSingleFlightAsync("k-429", hLeader, TimeSpan.FromSeconds(30), async (ctx, _) =>
                {
                    ctx.RecordDispatched();
                    dispatched.TrySetResult();
                    await proceed.Task;
                    return new SingleFlightExecutionOutcome(
                        false,
                        null,
                        AskAiOutcome.Error(429, "RATE_LIMITED", "429"),
                        ctx.ToOutcome(),
                        false);
                }, CancellationToken.None);

                await dispatched.Task.WaitAsync(TimeSpan.FromSeconds(3));

                using var waiterCts = new CancellationTokenSource();
                var waiterTask = cache.ExecuteSingleFlightAsync("k-429", hWaiter, TimeSpan.FromSeconds(30),
                    (_, _) => throw new InvalidOperationException("Waiter should not run leader delegate"),
                    waiterCts.Token);

                await Task.Delay(50);
                waiterCts.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiterTask);

                // While flight is still Open, departed Waiter's reservation MUST stay Reserved!
                Assert.Equal(1, quota.GetDaySnapshotForTesting(2, hWaiter.DayKey).ActiveReservedCount);

                proceed.SetResult();
                var leaderRes = await leaderTask;
                Assert.False(leaderRes.Success);

                // After flight finishes with pre-output 429 -> BOTH refunded!
                Assert.Equal(0, quota.GetDaySnapshotForTesting(1, hLeader.DayKey).UsedCount);
                Assert.Equal(0, quota.GetDaySnapshotForTesting(2, hWaiter.DayKey).UsedCount);
            }

            // Subcase B: flight observes output -> BOTH Leader and departed Waiter settle Commit
            {
                var options = new AiResilienceOptions { UserDailyLimit = 10 };
                var quota = new UserAiDailyQuotaService(options);
                using var cache = new WrongQuestionAiCacheService(options, quota);

                var dispatched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

                var hLeader = quota.TryReserve(3, "User").Handle!;
                var hWaiter = quota.TryReserve(4, "User").Handle!;

                var leaderTask = cache.ExecuteSingleFlightAsync("k-ok", hLeader, TimeSpan.FromSeconds(30), async (ctx, _) =>
                {
                    ctx.RecordDispatched();
                    dispatched.TrySetResult();
                    await proceed.Task;
                    ctx.RecordOutputObserved();
                    return new SingleFlightExecutionOutcome(
                        true,
                        new GroqCompletionResult("Answer", GroqCompletionStatus.Complete, "stop", true, "openai/gpt-oss-20b", null),
                        null,
                        ctx.ToOutcome(explicitSuccess: true),
                        true);
                }, CancellationToken.None);

                await dispatched.Task.WaitAsync(TimeSpan.FromSeconds(3));

                using var waiterCts = new CancellationTokenSource();
                var waiterTask = cache.ExecuteSingleFlightAsync("k-ok", hWaiter, TimeSpan.FromSeconds(30),
                    (_, _) => throw new InvalidOperationException("Waiter should not run leader delegate"),
                    waiterCts.Token);

                await Task.Delay(50);
                waiterCts.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiterTask);

                // Departed Waiter still Reserved until flight completes
                Assert.Equal(1, quota.GetDaySnapshotForTesting(4, hWaiter.DayKey).ActiveReservedCount);

                proceed.SetResult();
                var leaderRes = await leaderTask;
                Assert.True(leaderRes.Success);

                // Both Leader and departed Waiter settled to Commit!
                Assert.Equal(1, quota.GetDaySnapshotForTesting(3, hLeader.DayKey).UsedCount);
                Assert.Equal(0, quota.GetDaySnapshotForTesting(3, hLeader.DayKey).ActiveReservedCount);
                Assert.Equal(1, quota.GetDaySnapshotForTesting(4, hWaiter.DayKey).UsedCount);
                Assert.Equal(0, quota.GetDaySnapshotForTesting(4, hWaiter.DayKey).ActiveReservedCount);
            }
        }

        [Fact]
        public async Task SingleFlight_RaceBetweenCompletingAndNewJoin_AndDoubleCheckCacheCommit()
        {
            var options = new AiResilienceOptions { UserDailyLimit = 20 };
            var quota = new UserAiDailyQuotaService(options);
            using var cache = new WrongQuestionAiCacheService(options, quota);

            // Pre-populate cache -> ExecuteSingleFlightAsync hits cache and commits cleanly without invoking AI
            cache.TrySet("k-pre", new WrongQuestionAiCacheEntry("Cached!", "stop", "m", 7));
            var hPre = quota.TryReserve(10, "User").Handle!;
            int aiCalls = 0;
            var hit = await cache.ExecuteSingleFlightAsync("k-pre", hPre, TimeSpan.FromSeconds(30), (_, _) =>
            {
                Interlocked.Increment(ref aiCalls);
                throw new InvalidOperationException("Must not call AI on cache hit");
            }, CancellationToken.None);
            Assert.True(hit.Success);
            Assert.True(hit.WasCacheHit);
            Assert.Equal("Cached!", hit.Completion!.Content);
            Assert.Equal(0, aiCalls);
            Assert.Equal(1, quota.GetDaySnapshotForTesting(10, hPre.DayKey).UsedCount);

            // Rapid burst of concurrent callers right as flights finish -> never leaks reservation or double-calls AI
            int burstAiCalls = 0;
            var handles = Enumerable.Range(100, 12).Select(uid => quota.TryReserve(uid, "User").Handle!).ToArray();
            var tasks = handles.Select(h => Task.Run(() => cache.ExecuteSingleFlightAsync(
                "k-burst",
                h,
                TimeSpan.FromSeconds(30),
                async (ctx, _) =>
                {
                    Interlocked.Increment(ref burstAiCalls);
                    await Task.Delay(25);
                    ctx.RecordOutputObserved();
                    return new SingleFlightExecutionOutcome(
                        true,
                        new GroqCompletionResult("Burst answer", GroqCompletionStatus.Complete, "stop", true, "m", null),
                        null,
                        ctx.ToOutcome(explicitSuccess: true),
                        true);
                },
                CancellationToken.None))).ToArray();

            var results = await Task.WhenAll(tasks);
            Assert.Equal(1, burstAiCalls);
            Assert.All(results, r => Assert.Equal("Burst answer", r.Completion!.Content));
            foreach (var h in handles)
            {
                var snap = quota.GetDaySnapshotForTesting(h.UserId, h.DayKey);
                Assert.Equal(1, snap.UsedCount);
                Assert.Equal(0, snap.ActiveReservedCount);
            }
        }

        [Fact]
        public async Task WrongQuestionService_ModeA_ChargesQuotaOnCacheHitAndWaiter_WithZeroExtraAiCalls()
        {
            var userIds = Enumerable.Range(1, 10).ToArray();
            var (keeper, connString, questionId) = await CreateSharedWrongQuestionDbAsync(userIds);
            await using var _ = keeper;

            var options = new AiResilienceOptions { UserDailyLimit = 30 };
            var quota = new UserAiDailyQuotaService(options);
            using var cache = new WrongQuestionAiCacheService(options, quota);

            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var fakeAi = new FakeGroqChatClient
            {
                ResponseToReturn = "Đáp án đúng là 4 vì 2+2=4.",
                OnBeforeReturnAsync = async (_, _) => await gate.Task
            };
            var sp = new ServiceCollection()
                .AddSingleton<IGroqChatClient>(fakeAi)
                .BuildServiceProvider();

            var tasks = userIds.Select(uid => Task.Run(async () =>
            {
                var (c, db) = await OpenSharedDbContextAsync(connString);
                await using var _c = c;
                await using var _db = db;
                var svc = new WrongQuestionService(db, NullLogger<WrongQuestionService>.Instance, sp, quota, cache, null, options);
                return await svc.AskAiWrongQuestionAsync(uid, questionId, CancellationToken.None);
            })).ToArray();

            await Task.Delay(200);
            gate.SetResult();

            var outcomes = await Task.WhenAll(tasks);
            Assert.All(outcomes, o =>
            {
                Assert.Equal(200, o.StatusCode);
                Assert.Equal("Đáp án đúng là 4 vì 2+2=4.", o.Data!.Answer);
            });
            Assert.Single(fakeAi.CapturedCalls);

            // Every student charged strictly 1 quota (Mode A)
            var todayKey = AppTimeHelper.NowVietnam().ToString("yyyy-MM-dd");
            foreach (var uid in userIds)
            {
                var snap = quota.GetDaySnapshotForTesting(uid, todayKey);
                Assert.Equal(1, snap.UsedCount);
                Assert.Equal(0, snap.ActiveReservedCount);
            }

            // Follow-up cache hit for user 1 -> still 0 extra AI calls, user 1 quota increments to 2 (Mode A)
            {
                var (c1, db1) = await OpenSharedDbContextAsync(connString);
                await using var _c1 = c1;
                await using var _db1 = db1;
                var svc1 = new WrongQuestionService(db1, NullLogger<WrongQuestionService>.Instance, sp, quota, cache, null, options);
                var cachedOutcome = await svc1.AskAiWrongQuestionAsync(1, questionId, CancellationToken.None);
                Assert.Equal(200, cachedOutcome.StatusCode);
                Assert.Equal("Đáp án đúng là 4 vì 2+2=4.", cachedOutcome.Data!.Answer);
            }

            Assert.Single(fakeAi.CapturedCalls);
            Assert.Equal(2, quota.GetDaySnapshotForTesting(1, todayKey).UsedCount);
        }
    }
}
