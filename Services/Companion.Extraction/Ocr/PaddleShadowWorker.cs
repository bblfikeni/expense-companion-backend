using Companion.Data.Repositories;
using Companion.Extraction.Configuration;
using Microsoft.Extensions.Options;

namespace Companion.Extraction.Ocr;

internal sealed class PaddleShadowWorker(ReceiptExtractionRepository repository, ReceiptExtractionProcessor processor,
    PaddleOcrEngine engine, IOptions<ExtractionOptions> options, PaddleShadowOptions shadow, TimeProvider clock,
    ILogger<PaddleShadowWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var reportedUnavailable = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (await engine.IsReadyAsync(stoppingToken))
                {
                    if (reportedUnavailable)
                    {
                        logger.LogInformation("PaddleOCR is accepting shadow work.");
                        reportedUnavailable = false;
                    }
                    var maxImages = options.Value.MaxImagesPerExpense;
                    var claim = await repository.TryClaimShadowAsync(clock, PaddleShadowOptions.ClaimLease,
                        maxImages, Math.Max(1, options.Value.MaxRetries), stoppingToken);
                    if (claim is not null)
                    {
                        await processor.ProcessShadowAsync(claim, engine, shadow.AttemptBudget(claim.Images.Count), stoppingToken);
                        continue;
                    }
                }
                else if (!reportedUnavailable)
                {
                    logger.LogInformation("PaddleOCR is busy or unavailable. Shadow job claims are paused.");
                    reportedUnavailable = true;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                logger.LogWarning("PaddleOCR shadow work failed with {FailureType}.", exception.GetType().Name);
            }
            await Task.Delay(TimeSpan.FromSeconds(shadow.PollIntervalSeconds), clock, stoppingToken);
        }
    }
}
