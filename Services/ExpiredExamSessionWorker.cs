using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace QuizApi.Services
{
    public class ExpiredExamSessionWorker : BackgroundService
    {
        private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(30);
        private const int BatchSize = 100;

        private readonly IServiceScopeFactory _scopeFactory;
        private readonly ILogger<ExpiredExamSessionWorker> _logger;

        public ExpiredExamSessionWorker(
            IServiceScopeFactory scopeFactory,
            ILogger<ExpiredExamSessionWorker> logger)
        {
            _scopeFactory = scopeFactory;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await using var scope = _scopeFactory.CreateAsyncScope();
                    var finalizer = scope.ServiceProvider.GetRequiredService<ExamSessionFinalizationService>();
                    int finalized = await finalizer.ProcessExpiredSessionsBatchAsync(BatchSize, stoppingToken);
                    if (finalized > 0)
                    {
                        _logger.LogInformation("ExpiredExamSessionWorker finalized {Count} expired exam session(s).", finalized);
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "ExpiredExamSessionWorker cycle failed.");
                }

                try
                {
                    await Task.Delay(PollInterval, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }
}
