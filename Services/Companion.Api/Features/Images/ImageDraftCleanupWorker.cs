using Companion.Core.Interfaces;

namespace Companion.Api.Features.Images;

internal sealed class ImageDraftCleanupWorker(
    IServiceScopeFactory scopeFactory, ImageOptions options, TimeProvider clock,
    ILogger<ImageDraftCleanupWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(options.DraftCleanupIntervalMinutes), clock);
        do
        {
            try
            {
                await CleanAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error)
            {
                logger.LogError(error, "Abandoned image draft cleanup failed. It will retry on the next interval.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal async Task CleanAsync(CancellationToken cancellationToken)
    {
        var inactiveBefore = clock.GetUtcNow().AddDays(-options.DraftRetentionDays);
        await using var scope = scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IImageStore>();
        int expired;
        do
        {
            expired = await store.ExpireAbandonedDraftsAsync(inactiveBefore, options.DraftCleanupBatchSize, cancellationToken);
            if (expired > 0)
                logger.LogInformation("Expired {DraftCount} abandoned receipt drafts and removed their stored images.", expired);
        }
        while (expired == options.DraftCleanupBatchSize);
    }
}
