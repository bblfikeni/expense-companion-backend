using Companion.Data.Repositories;
using Companion.Events;
using Companion.Extraction.Configuration;
using Companion.Messaging;
using Microsoft.Extensions.Options;

namespace Companion.Extraction;

public sealed class ReceiptRecoveryWorker(
    ReceiptExtractionRepository repository,
    ReceiptExtractionProcessor processor,
    ICompanionMessageBus bus,
    TimeProvider clock,
    IOptions<ExtractionOptions> options,
    ILogger<ReceiptRecoveryWorker> logger) : BackgroundService
{
    private const int PageSize = 100;
    private static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(30);
    private readonly SemaphoreSlim _sweepLock = new(1, 1);
    private int _cursor;
    private int? _roundEnd;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await SweepOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                logger.LogError("Receipt recovery sweep failed; failure type {FailureType}.", exception.GetType().Name);
            }
            await Task.Delay(SweepInterval, stoppingToken);
        }
    }

    public async Task SweepOnceAsync(CancellationToken cancellationToken)
    {
        if (!options.Value.Enabled) return;
        await _sweepLock.WaitAsync(cancellationToken);
        try
        {
            var now = clock.GetUtcNow();
            var batch = await repository.FindRecoveryBatchAsync(now, now - ExtractionOptions.ProcessingLease,
                _cursor, _roundEnd, PageSize, cancellationToken);
            _roundEnd = batch.RoundEnd;
            if (_roundEnd is null) return;
            var expenses = batch.Expenses;
            foreach (var expense in expenses)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if (await processor.CanRepublishAsync(expense.PublicId, cancellationToken))
                    {
                        await bus.PublishAsync(new ReceiptUploadedEvent
                        {
                            EventId = Guid.NewGuid(),
                            ExpensePublicId = expense.PublicId,
                            RequestedAt = now,
                            OccurredAtUtc = now,
                        }, cancellationToken);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    logger.LogError("Receipt recovery could not process {ExpensePublicId}; failure type {FailureType}.",
                        expense.PublicId, exception.GetType().Name);
                }
                _cursor = expense.Id;
            }
            if (expenses.Count < PageSize || _cursor == _roundEnd)
            {
                _cursor = 0;
                _roundEnd = null;
            }
        }
        finally
        {
            _sweepLock.Release();
        }
    }
}
