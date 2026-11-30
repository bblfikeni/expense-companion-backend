using Companion.Events;
using Companion.Messaging;
using Companion.Extraction.Configuration;
using Microsoft.Extensions.Options;

namespace Companion.Extraction;

public sealed class ExtractionWorker(
    ICompanionMessageBus bus,
    IReceiptExtractionProcessor processor,
    IOptions<ExtractionOptions> options,
    ILogger<ExtractionWorker> logger,
    WorkerReadiness? readiness = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            logger.LogInformation("Extraction is disabled; receipt subscription was not started.");
            return;
        }

        await using var subscription = await bus.SubscribeAsync<ReceiptUploadedEvent>(
            "companion-extraction-receipt-uploaded", ProcessAsync, stoppingToken);
        using var ready = readiness?.MarkSubscribed();
        logger.LogInformation("Subscribed to receipt extraction events.");
        await Task.Delay(Timeout.Infinite, stoppingToken);
    }

    private async Task ProcessAsync(ReceiptUploadedEvent message, CancellationToken cancellationToken)
    {
        if (!options.Value.Enabled) return;
        if (message.EventId == Guid.Empty || message.ExpensePublicId == Guid.Empty)
        {
            logger.LogWarning("Skipped invalid receipt event {EventId}.", message.EventId);
            return;
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(options.Value.MessageTimeoutSeconds));
        try
        {
            await ProcessWithRetriesAsync(message, deadline.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            logger.LogWarning("Receipt extraction deadline expired for {ExpensePublicId} ({EventId}).",
                message.ExpensePublicId, message.EventId);
            throw new ExtractionMessageTimeout();
        }
    }

    private async Task ProcessWithRetriesAsync(ReceiptUploadedEvent message, CancellationToken cancellationToken)
    {
        var maxAttempts = Math.Max(1, options.Value.MaxRetries);
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                logger.LogInformation("Receipt extraction started for {ExpensePublicId} ({EventId}).",
                    message.ExpensePublicId, message.EventId);
                await processor.ProcessAsync(message, cancellationToken);
                logger.LogInformation("Receipt extraction handler completed for {ExpensePublicId} ({EventId}).",
                    message.ExpensePublicId, message.EventId);
                return;
            }
            catch (Exception exception)
            {
                if (cancellationToken.IsCancellationRequested)
                    throw new OperationCanceledException(cancellationToken);
                logger.LogError("Receipt extraction failed for {ExpensePublicId} ({EventId}). Failure type: {FailureType}.",
                    message.ExpensePublicId, message.EventId, exception.GetType().Name);
                if (attempt == maxAttempts) throw;
                var seconds = Math.Clamp(options.Value.RetryBackoffBaseSeconds * Math.Pow(2, attempt - 1), 1, 300);
                await Task.Delay(TimeSpan.FromSeconds(seconds), cancellationToken);
            }
        }
    }
}

public sealed class ExtractionMessageTimeout() : TimeoutException("Receipt extraction exceeded the configured message deadline.");
