using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace QuizApi.Services.Tutor
{
    public enum TutorLiveRunState
    {
        Running,
        Completed,
        Incomplete,
        Cancelled,
        ExamInterrupted,
        Error
    }

    public sealed record TutorLiveRunEvent(
        long Seq,
        string EventType,
        string PayloadJson);

    public sealed record TutorActiveRunSummary(
        string RunId,
        int ConversationId,
        string Mode,
        int? TargetMessageId,
        DateTimeOffset StartedAtUtc);

    /// <summary>
    /// Đại diện một lượt trả lời Gia sư AI sống trên server (độc lập với HttpContext.RequestAborted).
    /// F5/đóng tab chỉ ngắt subscriber Channel; nối lại bằng afterSeq / Last-Event-ID sẽ phát lại đầy đủ và nghe tiếp.
    /// </summary>
    public sealed class TutorLiveRun : IDisposable
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
        };

        private sealed record StoredEvent(long Seq, string EventType, string PayloadJson, string? DeltaContent);

        private readonly TutorLiveRunHub _hub;
        private readonly object _sync = new();
        private readonly CancellationTokenSource _runCts = new();
        private readonly TaskCompletionSource<bool> _finishedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<StoredEvent> _events = new();
        private readonly HashSet<Channel<TutorLiveRunEvent>> _subscribers = new();
        private long _nextSeq;
        private bool _isTerminal;
        private bool _disposed;

        internal TutorLiveRun(
            TutorLiveRunHub hub,
            string runId,
            int userId,
            int conversationId,
            string mode,
            int? targetMessageId,
            DateTimeOffset startedAtUtc)
        {
            _hub = hub;
            RunId = runId;
            UserId = userId;
            ConversationId = conversationId;
            Mode = mode;
            TargetMessageId = targetMessageId;
            StartedAtUtc = startedAtUtc;
        }

        public string RunId { get; }
        public int UserId { get; }
        public int ConversationId { get; }
        public string Mode { get; }
        public int? TargetMessageId { get; }
        public DateTimeOffset StartedAtUtc { get; }
        public DateTimeOffset? FinishedAtUtc { get; private set; }
        public TutorLiveRunState State { get; private set; } = TutorLiveRunState.Running;
        public CancellationToken Token => _runCts.Token;
        public bool IsDeletedByConversationRemoval { get; private set; }
        public Task FinishedTask => _finishedTcs.Task;

        public void PublishStep(
            string stepId,
            string kind,
            string label,
            string status,
            string? summary,
            long elapsedMs)
        {
            var payload = new
            {
                type = "data-buoc",
                stepId,
                kind,
                label,
                status,
                summary,
                elapsedMs
            };
            PublishInternal("data-buoc", JsonSerializer.Serialize(payload, JsonOptions), deltaContent: null);
        }

        public void PublishDelta(string content)
        {
            if (string.IsNullOrEmpty(content)) return;
            var payload = new { type = "delta", content };
            PublishInternal("delta", JsonSerializer.Serialize(payload, JsonOptions), deltaContent: content);
        }

        /// <summary>
        /// Xóa sạch các delta cũ trước khi fallback provider mới, đồng thời báo subscriber đang nghe xóa buffer tạm.
        /// </summary>
        public void PublishReset()
        {
            TutorLiveRunEvent? liveEvent = null;
            List<Channel<TutorLiveRunEvent>>? targets = null;

            lock (_sync)
            {
                if (_isTerminal) return;

                _events.RemoveAll(e => e.EventType == "delta");
                var seq = ++_nextSeq;
                var json = JsonSerializer.Serialize(new { type = "reset" }, JsonOptions);
                // Lưu mốc reset để client reconnect với afterSeq > 0 biết cần xóa delta cũ trước khi nhận provider mới
                _events.Add(new StoredEvent(seq, "reset", json, null));

                liveEvent = new TutorLiveRunEvent(seq, "reset", json);
                if (_subscribers.Count > 0)
                {
                    targets = _subscribers.ToList();
                }
            }

            if (targets != null && liveEvent != null)
            {
                foreach (var ch in targets)
                {
                    ch.Writer.TryWrite(liveEvent);
                }
            }
        }

        public void PublishTerminal(TutorLiveRunState finalState, string eventType, object payload)
        {
            TutorLiveRunEvent? terminalEvent = null;
            List<Channel<TutorLiveRunEvent>>? targets = null;

            lock (_sync)
            {
                if (_isTerminal) return;

                _isTerminal = true;
                State = finalState;
                FinishedAtUtc = _hub.NowUtc();

                var seq = ++_nextSeq;
                var json = JsonSerializer.Serialize(payload, JsonOptions);
                _events.Add(new StoredEvent(seq, eventType, json, null));

                terminalEvent = new TutorLiveRunEvent(seq, eventType, json);
                if (_subscribers.Count > 0)
                {
                    targets = _subscribers.ToList();
                    _subscribers.Clear();
                }
            }

            _hub.OnRunFinished(this);
            _finishedTcs.TrySetResult(true);

            if (targets != null && terminalEvent != null)
            {
                foreach (var ch in targets)
                {
                    ch.Writer.TryWrite(terminalEvent);
                    ch.Writer.TryComplete();
                }
            }
        }

        internal void CancelForConversationDeletion()
        {
            IsDeletedByConversationRemoval = true;
            Cancel();
        }

        public void Cancel()
        {
            try
            {
                if (!_disposed && !_runCts.IsCancellationRequested)
                {
                    _runCts.Cancel();
                }
            }
            catch (ObjectDisposedException)
            {
                // Bỏ qua nếu đã giải phóng đồng thời
            }
        }

        public async IAsyncEnumerable<TutorLiveRunEvent> SubscribeAsync(
            long afterSeq,
            [EnumeratorCancellation] CancellationToken subscriberCt)
        {
            List<TutorLiveRunEvent> replaySnapshot;
            Channel<TutorLiveRunEvent>? liveChannel = null;

            lock (_sync)
            {
                replaySnapshot = BuildCoalescedReplayLocked(afterSeq);
                if (!_isTerminal)
                {
                    liveChannel = Channel.CreateUnbounded<TutorLiveRunEvent>(new UnboundedChannelOptions
                    {
                        SingleReader = true,
                        SingleWriter = false
                    });
                    _subscribers.Add(liveChannel);
                }
            }

            try
            {
                foreach (var evt in replaySnapshot)
                {
                    if (subscriberCt.IsCancellationRequested) yield break;
                    yield return evt;
                }

                if (liveChannel == null)
                {
                    yield break;
                }

                while (await liveChannel.Reader.WaitToReadAsync(subscriberCt))
                {
                    while (liveChannel.Reader.TryRead(out var liveEvt))
                    {
                        yield return liveEvt;
                    }
                }
            }
            finally
            {
                if (liveChannel != null)
                {
                    lock (_sync)
                    {
                        _subscribers.Remove(liveChannel);
                    }
                }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _finishedTcs.TrySetResult(true);
            _runCts.Dispose();
        }

        private void PublishInternal(string eventType, string payloadJson, string? deltaContent)
        {
            TutorLiveRunEvent? liveEvent = null;
            List<Channel<TutorLiveRunEvent>>? targets = null;

            lock (_sync)
            {
                if (_isTerminal) return;

                var seq = ++_nextSeq;
                _events.Add(new StoredEvent(seq, eventType, payloadJson, deltaContent));
                liveEvent = new TutorLiveRunEvent(seq, eventType, payloadJson);

                if (_subscribers.Count > 0)
                {
                    targets = _subscribers.ToList();
                }
            }

            if (targets != null && liveEvent != null)
            {
                foreach (var ch in targets)
                {
                    ch.Writer.TryWrite(liveEvent);
                }
            }
        }

        private List<TutorLiveRunEvent> BuildCoalescedReplayLocked(long afterSeq)
        {
            var result = new List<TutorLiveRunEvent>();
            var pendingDelta = new StringBuilder();
            long pendingDeltaSeq = 0;

            void FlushDelta()
            {
                if (pendingDelta.Length == 0) return;
                var mergedJson = JsonSerializer.Serialize(new { type = "delta", content = pendingDelta.ToString() }, JsonOptions);
                result.Add(new TutorLiveRunEvent(pendingDeltaSeq, "delta", mergedJson));
                pendingDelta.Clear();
                pendingDeltaSeq = 0;
            }

            foreach (var ev in _events)
            {
                if (ev.Seq <= afterSeq) continue;

                // Client đọc mới hoàn toàn từ đầu (afterSeq == 0) không cần nhận mốc "reset" vì các delta cũ đã bị xóa sạch
                if (ev.EventType == "reset" && afterSeq == 0)
                {
                    continue;
                }

                if (ev.EventType == "delta" && ev.DeltaContent != null)
                {
                    pendingDelta.Append(ev.DeltaContent);
                    pendingDeltaSeq = ev.Seq;
                    continue;
                }

                FlushDelta();
                result.Add(new TutorLiveRunEvent(ev.Seq, ev.EventType, ev.PayloadJson));
            }

            FlushDelta();
            return result;
        }
    }

    /// <summary>
    /// Singleton quản lý mọi lượt chạy sống Gia sư AI trong bộ nhớ (single-instance deployment).
    /// Giới hạn tối đa 1 lượt chạy đồng thời trên mỗi (UserId, ConversationId).
    /// </summary>
    public sealed class TutorLiveRunHub
    {
        public static readonly TimeSpan CompletedRunRetention = TimeSpan.FromMinutes(10);
        public const int MaxRetainedRuns = 500;

        private readonly Func<DateTimeOffset> _utcClock;
        private readonly object _slotSync = new();
        private readonly ConcurrentDictionary<string, TutorLiveRun> _runsById = new(StringComparer.Ordinal);
        private readonly Dictionary<(int UserId, int ConversationId), string> _activeRunByConversation = new();

        public TutorLiveRunHub(Func<DateTimeOffset>? utcClock = null)
        {
            _utcClock = utcClock ?? (() => DateTimeOffset.UtcNow);
        }

        internal DateTimeOffset NowUtc() => _utcClock();

        public bool TryStartRun(
            int userId,
            int conversationId,
            string mode,
            int? targetMessageId,
            out TutorLiveRun? run,
            out string? existingActiveRunId)
        {
            run = null;
            existingActiveRunId = null;

            if (userId <= 0 || conversationId <= 0)
            {
                return false;
            }

            PruneOldCompletedRuns();

            var key = (userId, conversationId);
            lock (_slotSync)
            {
                if (_activeRunByConversation.TryGetValue(key, out var activeId)
                    && _runsById.TryGetValue(activeId, out var existingRun)
                    && existingRun.State == TutorLiveRunState.Running)
                {
                    existingActiveRunId = activeId;
                    return false;
                }

                var runId = Guid.NewGuid().ToString("N");
                var created = new TutorLiveRun(
                    this,
                    runId,
                    userId,
                    conversationId,
                    mode,
                    targetMessageId,
                    _utcClock());

                _runsById[runId] = created;
                _activeRunByConversation[key] = runId;
                run = created;
                return true;
            }
        }

        public TutorLiveRun? GetRunForUser(int userId, string runId)
        {
            if (userId <= 0 || string.IsNullOrWhiteSpace(runId))
            {
                return null;
            }

            if (_runsById.TryGetValue(runId.Trim(), out var run) && run.UserId == userId)
            {
                return run;
            }

            return null;
        }

        public string? GetActiveRunIdForConversation(int userId, int conversationId)
        {
            if (userId <= 0 || conversationId <= 0) return null;
            lock (_slotSync)
            {
                if (_activeRunByConversation.TryGetValue((userId, conversationId), out var runId)
                    && _runsById.TryGetValue(runId, out var run)
                    && run.State == TutorLiveRunState.Running)
                {
                    return runId;
                }
            }
            return null;
        }

        public List<TutorActiveRunSummary> GetActiveRuns(int userId, int? conversationId = null)
        {
            if (userId <= 0) return new List<TutorActiveRunSummary>();

            var result = new List<TutorActiveRunSummary>();
            lock (_slotSync)
            {
                foreach (var kv in _activeRunByConversation)
                {
                    if (kv.Key.UserId != userId) continue;
                    if (conversationId.HasValue && kv.Key.ConversationId != conversationId.Value) continue;
                    if (_runsById.TryGetValue(kv.Value, out var run) && run.State == TutorLiveRunState.Running)
                    {
                        result.Add(new TutorActiveRunSummary(
                            run.RunId,
                            run.ConversationId,
                            run.Mode,
                            run.TargetMessageId,
                            run.StartedAtUtc));
                    }
                }
            }

            return result.OrderByDescending(r => r.StartedAtUtc).ToList();
        }

        public bool CancelRunForUser(int userId, string runId)
        {
            var run = GetRunForUser(userId, runId);
            if (run == null)
            {
                return false;
            }

            run.Cancel();
            return true;
        }

        public int CancelRunsForConversation(int userId, int conversationId)
        {
            var target = DetachActiveRunForConversation(userId, conversationId);
            if (target == null) return 0;
            target.CancelForConversationDeletion();
            return 1;
        }

        public async Task<int> CancelAndWaitRunsForConversationAsync(
            int userId,
            int conversationId,
            TimeSpan? timeout = null)
        {
            var target = DetachActiveRunForConversation(userId, conversationId);
            if (target == null) return 0;

            target.CancelForConversationDeletion();
            var waitBudget = timeout ?? TimeSpan.FromSeconds(2);
            await Task.WhenAny(target.FinishedTask, Task.Delay(waitBudget));
            return 1;
        }

        public int CancelAllRunsForUser(int userId)
        {
            if (userId <= 0) return 0;

            var targets = new List<TutorLiveRun>();
            lock (_slotSync)
            {
                var keys = _activeRunByConversation.Keys.Where(k => k.UserId == userId).ToList();
                foreach (var key in keys)
                {
                    if (_activeRunByConversation.TryGetValue(key, out var runId))
                    {
                        _activeRunByConversation.Remove(key);
                        if (_runsById.TryGetValue(runId, out var run))
                        {
                            targets.Add(run);
                        }
                    }
                }
            }

            foreach (var run in targets)
            {
                run.CancelForConversationDeletion();
            }

            return targets.Count;
        }

        private TutorLiveRun? DetachActiveRunForConversation(int userId, int conversationId)
        {
            if (userId <= 0 || conversationId <= 0) return null;

            TutorLiveRun? target = null;
            lock (_slotSync)
            {
                var key = (userId, conversationId);
                if (_activeRunByConversation.TryGetValue(key, out var runId))
                {
                    _activeRunByConversation.Remove(key);
                    _runsById.TryGetValue(runId, out target);
                }
            }

            return target;
        }

        internal void OnRunFinished(TutorLiveRun run)
        {
            lock (_slotSync)
            {
                var key = (run.UserId, run.ConversationId);
                if (_activeRunByConversation.TryGetValue(key, out var activeId)
                    && string.Equals(activeId, run.RunId, StringComparison.Ordinal))
                {
                    _activeRunByConversation.Remove(key);
                }
            }

            PruneOldCompletedRuns();
        }

        private void PruneOldCompletedRuns()
        {
            var now = _utcClock();
            var cutoff = now - CompletedRunRetention;

            foreach (var kv in _runsById)
            {
                var r = kv.Value;
                if (r.FinishedAtUtc.HasValue && r.FinishedAtUtc.Value <= cutoff)
                {
                    if (_runsById.TryRemove(kv.Key, out var removed))
                    {
                        removed.Dispose();
                    }
                }
            }

            if (_runsById.Count <= MaxRetainedRuns)
            {
                return;
            }

            var excess = _runsById.Count - MaxRetainedRuns;
            var oldestFinished = _runsById.Values
                .Where(r => r.FinishedAtUtc.HasValue)
                .OrderBy(r => r.FinishedAtUtc!.Value)
                .Take(excess)
                .ToList();

            foreach (var old in oldestFinished)
            {
                if (_runsById.TryRemove(old.RunId, out var removed))
                {
                    removed.Dispose();
                }
            }
        }
    }
}
