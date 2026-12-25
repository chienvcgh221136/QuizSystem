using System;
using System.Collections.Concurrent;
using System.Threading;

namespace QuizApi.Services.Tutor
{
    /// <summary>
    /// Đại diện cho một lượt AI học viên đang thực thi. Khi học viên bắt đầu/tiếp tục phiên thi (StartExam),
    /// ActiveUserAiRegistry kích hoạt hủy token này ngay lập tức để cắt luồng LLM và ngăn trả/lưu đáp án.
    /// </summary>
    public sealed class ActiveUserAiTurn : IDisposable
    {
        private readonly ActiveUserAiRegistry _registry;
        private readonly int _userId;
        private readonly Guid _turnId;
        private readonly object _sync = new();
        private readonly CancellationTokenSource _cts = new();
        private bool _disposed;
        private int _interruptedByExam;
        private int _interruptResultId;
        private int _interruptExamId;

        internal ActiveUserAiTurn(ActiveUserAiRegistry registry, int userId, Guid turnId)
        {
            _registry = registry;
            _userId = userId;
            _turnId = turnId;
        }

        public CancellationToken Token => _cts.Token;

        public bool InterruptedByExam => Volatile.Read(ref _interruptedByExam) != 0;

        public int? InterruptResultId
        {
            get
            {
                if (!InterruptedByExam) return null;
                int id = Volatile.Read(ref _interruptResultId);
                return id > 0 ? id : null;
            }
        }

        public int? InterruptExamId
        {
            get
            {
                if (!InterruptedByExam) return null;
                int id = Volatile.Read(ref _interruptExamId);
                return id > 0 ? id : null;
            }
        }

        internal void InterruptForExam(int resultId, int examId)
        {
            lock (_sync)
            {
                if (_disposed) return;

                if (resultId > 0)
                {
                    Volatile.Write(ref _interruptResultId, resultId);
                }
                if (examId > 0)
                {
                    Volatile.Write(ref _interruptExamId, examId);
                }
                Volatile.Write(ref _interruptedByExam, 1);

                try
                {
                    if (!_cts.IsCancellationRequested)
                    {
                        _cts.Cancel();
                    }
                }
                catch (ObjectDisposedException)
                {
                    // Đã giải phóng đồng thời — bỏ qua an toàn
                }
            }
        }

        public void Dispose()
        {
            _registry.Unregister(_userId, _turnId);
            lock (_sync)
            {
                if (_disposed) return;
                _disposed = true;
                _cts.Dispose();
            }
        }
    }

    /// <summary>
    /// Singleton theo dõi các lượt AI học viên đang chạy theo UserId (deployment 1 backend instance).
    /// Phối hợp với UserExamAiGateLock để chặn triệt để Race Condition (TOCTOU) giữa StartExam và AI học viên.
    /// </summary>
    public sealed class ActiveUserAiRegistry
    {
        private readonly ConcurrentDictionary<int, ConcurrentDictionary<Guid, ActiveUserAiTurn>> _activeTurns = new();

        public ActiveUserAiTurn Register(int userId)
        {
            var turnId = Guid.NewGuid();
            var turn = new ActiveUserAiTurn(this, userId, turnId);
            if (userId > 0)
            {
                var userTurns = _activeTurns.GetOrAdd(userId, _ => new ConcurrentDictionary<Guid, ActiveUserAiTurn>());
                userTurns[turnId] = turn;
            }
            return turn;
        }

        public int CancelAllForUser(int userId, int resultId, int examId)
        {
            if (userId <= 0 || !_activeTurns.TryGetValue(userId, out var userTurns))
            {
                return 0;
            }

            int canceledCount = 0;
            foreach (var kvp in userTurns)
            {
                kvp.Value.InterruptForExam(resultId, examId);
                canceledCount++;
            }

            return canceledCount;
        }

        internal void Unregister(int userId, Guid turnId)
        {
            if (userId <= 0) return;
            if (_activeTurns.TryGetValue(userId, out var userTurns))
            {
                userTurns.TryRemove(turnId, out _);
            }
        }
    }
}
