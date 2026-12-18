using System;
using System.Diagnostics;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace QuizApi.Services
{
    public sealed class GeminiBulkhead : IDisposable
    {
        private readonly SemaphoreSlim _totalSemaphore;
        private readonly SemaphoreSlim _visionSemaphore;
        private readonly TimeSpan _queueTimeout;

        public GeminiBulkhead(AiResilienceOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            var maxTotal = Math.Max(1, options.GeminiMaxConcurrency);
            var maxVision = Math.Clamp(options.GeminiVisionMaxConcurrency, 1, maxTotal);
            _totalSemaphore = new SemaphoreSlim(maxTotal, maxTotal);
            _visionSemaphore = new SemaphoreSlim(maxVision, maxVision);
            _queueTimeout = TimeSpan.FromMilliseconds(Math.Max(1, options.GeminiQueueTimeoutMs));
        }

        internal int CurrentTotalAvailable => _totalSemaphore.CurrentCount;
        internal int CurrentVisionAvailable => _visionSemaphore.CurrentCount;

        public async Task<IDisposable> AcquireAsync(bool isVision, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var effectiveTimeout = _queueTimeout;
            var currentCtx = AiExecutionScope.Current;
            if (currentCtx != null)
            {
                var remaining = currentCtx.GetRemainingBudget();
                if (remaining <= TimeSpan.Zero)
                {
                    throw new GroqApiException(
                        HttpStatusCode.ServiceUnavailable,
                        GroqFailureKind.ProviderBusy,
                        "AI_PROVIDER_BUSY",
                        "Hệ thống AI dự phòng đã hết thời gian ngân sách chờ hàng đợi.",
                        retryAfterSeconds: 5);
                }

                if (remaining < effectiveTimeout)
                {
                    effectiveTimeout = remaining;
                }
            }

            if (!isVision)
            {
                var acquiredTotal = await _totalSemaphore.WaitAsync(effectiveTimeout, cancellationToken);
                if (!acquiredTotal)
                {
                    throw new GroqApiException(
                        HttpStatusCode.ServiceUnavailable,
                        GroqFailureKind.ProviderBusy,
                        "AI_PROVIDER_BUSY",
                        "Hệ thống AI dự phòng đang quá tải (hết slot xử lý Text). Vui lòng thử lại sau ít giây.",
                        retryAfterSeconds: 5);
                }

                return new Lease(_totalSemaphore, null);
            }

            // Strict lock order to prevent deadlock: Vision ALWAYS acquires visionSemaphore FIRST, then totalSemaphore.
            var sw = Stopwatch.StartNew();
            var acquiredVision = await _visionSemaphore.WaitAsync(effectiveTimeout, cancellationToken);
            if (!acquiredVision)
            {
                throw new GroqApiException(
                    HttpStatusCode.ServiceUnavailable,
                    GroqFailureKind.ProviderBusy,
                    "AI_PROVIDER_BUSY",
                    "Hệ thống AI dự phòng đang quá tải (hết slot xử lý Vision). Vui lòng thử lại sau ít giây.",
                    retryAfterSeconds: 5);
            }

            var remainingForTotal = effectiveTimeout - sw.Elapsed;
            if (remainingForTotal < TimeSpan.Zero)
            {
                remainingForTotal = TimeSpan.Zero;
            }

            bool acquiredTotalForVision;
            try
            {
                acquiredTotalForVision = await _totalSemaphore.WaitAsync(remainingForTotal, cancellationToken);
            }
            catch
            {
                _visionSemaphore.Release();
                throw;
            }

            if (!acquiredTotalForVision)
            {
                _visionSemaphore.Release();
                throw new GroqApiException(
                    HttpStatusCode.ServiceUnavailable,
                    GroqFailureKind.ProviderBusy,
                    "AI_PROVIDER_BUSY",
                    "Hệ thống AI dự phòng đang quá tải (hết slot tổng khi xử lý Vision). Vui lòng thử lại sau ít giây.",
                    retryAfterSeconds: 5);
            }

            return new Lease(_totalSemaphore, _visionSemaphore);
        }

        public void Dispose()
        {
            _totalSemaphore.Dispose();
            _visionSemaphore.Dispose();
        }

        private sealed class Lease : IDisposable
        {
            private readonly SemaphoreSlim _total;
            private readonly SemaphoreSlim? _vision;
            private int _disposed;

            public Lease(SemaphoreSlim total, SemaphoreSlim? vision)
            {
                _total = total;
                _vision = vision;
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                {
                    return;
                }

                // Reverse release order: totalSemaphore FIRST, then visionSemaphore
                _total.Release();
                _vision?.Release();
            }
        }
    }
}
