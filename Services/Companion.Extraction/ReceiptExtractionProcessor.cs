using System.Security.Cryptography;
using Companion.Core.Interfaces;
using Companion.Data.Repositories;
using Companion.Data.Models;
using Companion.Extraction.Configuration;
using Companion.Extraction.Localization;
using Companion.Extraction.Logic;
using Companion.Extraction.Ocr;
using Companion.Events;
using Microsoft.Extensions.Options;

namespace Companion.Extraction;

public sealed class ReceiptExtractionProcessor(
    ReceiptExtractionRepository repository,
    IServiceScopeFactory scopeFactory,
    IOcrEngine ocrEngine,
    IOptions<ExtractionOptions> options,
    TimeProvider clock,
    ILogger<ReceiptExtractionProcessor> logger) : IReceiptExtractionProcessor
{
    private readonly ExtractionOptions _options = options.Value;

    public async Task ProcessAsync(ReceiptUploadedEvent message, CancellationToken cancellationToken)
    {
        var started = clock.GetTimestamp();
        while (true)
        {
            var claim = await ClaimAsync(message.ExpensePublicId, cancellationToken);
            if (claim is null) return;
            try
            {
                if (await ExtractAndPersistAsync(claim, ocrEngine, started, cancellationToken)) return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                var retry = await RecordFailureAsync(claim, cancellationToken);
                logger.LogError("Receipt processing failed for {ExpensePublicId} ({EventId}); retry {WillRetry}, failure type {FailureType}.",
                    message.ExpensePublicId, message.EventId, retry, exception.GetType().Name);
            }
        }
    }

    internal async Task ProcessShadowAsync(ExtractionClaim claim, IOcrEngine engine, TimeSpan budget, CancellationToken ct)
    {
        try
        {
            await ExtractAndPersistAsync(claim, engine, clock.GetTimestamp(), ct, shadowBudget: budget);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            await RecordFailureAsync(claim, ct);
            logger.LogWarning("Receipt shadow extraction failed with {FailureType}.", exception.GetType().Name);
        }
    }

    internal async Task<bool> CanRepublishAsync(Guid expensePublicId, CancellationToken cancellationToken)
        => (await TryClaimAsync(expensePublicId, cancellationToken, checkRecovery: true)).CanRepublish;

    private async Task<ExtractionClaim?> ClaimAsync(Guid expensePublicId, CancellationToken ct)
    {
        while (true)
        {
            var decision = await TryClaimAsync(expensePublicId, ct);
            if (decision.Claim is not null || decision.WaitUntil is null) return decision.Claim;
            var delay = decision.WaitUntil.Value - clock.GetUtcNow();
            if (delay > TimeSpan.Zero) await Task.Delay(TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds, 1)), ct);
        }
    }

    private Task<ClaimDecision> TryClaimAsync(Guid expensePublicId, CancellationToken ct, bool checkRecovery = false)
        => repository.TryClaimAsync(expensePublicId, clock, ExtractionOptions.ProcessingLease,
            _options.MaxImagesPerExpense, Math.Max(1, _options.MaxRetries), ct, checkRecovery);

    private async Task<bool> ExtractAndPersistAsync(ExtractionClaim claim, IOcrEngine engine, long started,
        CancellationToken ct, TimeSpan? shadowBudget = null)
    {
        // Keep part of the delivery budget available for draining OCR and saving results.
        var budget = shadowBudget ?? TimeSpan.FromSeconds(_options.MessageTimeoutSeconds -
            Math.Min(5, _options.MessageTimeoutSeconds / 4.0)) - clock.GetElapsedTime(started);
        using var ocrBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (budget <= TimeSpan.Zero)
            ocrBudget.Cancel();
        else
            ocrBudget.CancelAfter(budget);
        var pages = new ProcessedPage[claim.Images.Count];
        await using var scope = scopeFactory.CreateAsyncScope();
        var imageStore = scope.ServiceProvider.GetRequiredService<IImageStore>();
        await Parallel.ForEachAsync(Enumerable.Range(0, pages.Length),
            new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = shadowBudget.HasValue ? 1 : Math.Max(1, _options.OcrMaxConcurrency) },
            async (index, token) => pages[index] = await ExtractPageAsync(claim.ExpensePublicId, claim.Images[index],
                imageStore, engine, ocrBudget.Token, token));

        var shouldRetry = shadowBudget.HasValue ? pages.Any(page => page.CanRetry) : pages.All(page => page.Ocr is null);
        if (shouldRetry && claim.AttemptCount < Math.Max(1, _options.MaxRetries))
        {
            await RecordFailureAsync(claim, ct);
            return ocrBudget.IsCancellationRequested;
        }

        var pageResults = pages.Select(page => new ExtractionPageResult(page.PageNo, page.DocumentType,
            page.Ocr?.MeanConfidence ?? 0, page.FailureReason)).ToArray();
        var result = Summarize(pages, DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime), _options);
        if (shadowBudget.HasValue && pages.Any(page => page.Ocr is null))
            result = result with { Status = ExpenseExtractionStatus.Failed };
        var saved = await repository.CompleteAsync(claim, result, pageResults, clock, ct);
        if (saved)
            logger.LogInformation("Receipt extraction stored for {ExpensePublicId} with {Engine}, {PageCount} pages and status {Status}.",
                claim.ExpensePublicId, claim.Engine, pages.Length, result.Status);
        return saved;
    }

    internal static ExtractionResult Summarize(ProcessedPage[] pages, DateOnly today, ExtractionOptions options)
    {
        var readablePages = pages.Where(p =>
            p.Ocr is not null && p.FailureReason is null && p.Label != "ProofOfPayment").ToArray();
        var hasReceiptPage = readablePages.Any(p => ReceiptMerger.IsReceiptType(p.DocumentType));
        var receiptPages = readablePages.Where(p => ReceiptMerger.IsReceiptType(p.DocumentType) ||
            hasReceiptPage && p.DocumentType == "Unknown" && p.CrossCheckReason is null).ToArray();
        var mergedText = ReceiptMerger.MergeI(receiptPages.SelectMany(p =>
        {
            foreach (var line in p.Ocr!.Lines) line.PageNo = p.PageNo;
            return p.Ocr.Lines;
        }).ToList());
        var tokens = receiptPages.SelectMany(p => p.Ocr!.Lines).SelectMany(line => line.Words).ToArray();
        var parsed = FieldParser.Parse(mergedText, tokens, today, options);
        var overall = new[] { parsed.VendorConfidence, parsed.DateConfidence, parsed.TotalConfidence,
            parsed.VatAmountConfidence, parsed.VatNumberConfidence, parsed.DocumentValidityConfidence }.Average();

        var status = receiptPages.Length == 0 && pages.Any(page => page.Ocr is null)
            ? ExpenseExtractionStatus.Failed
            : ExpenseExtractionStatus.NeedsReview;
        return new ExtractionResult(parsed.Vendor, parsed.InvoiceReference, parsed.SuggestedDocumentType, parsed.Date,
            parsed.TotalCents, parsed.VatAmountCents, parsed.VatNumber, parsed.VatClassification, parsed.IsValidTaxInvoice,
            parsed.VendorConfidence, parsed.DateConfidence, parsed.TotalConfidence, parsed.VatAmountConfidence,
            parsed.VatNumberConfidence, parsed.DocumentValidityConfidence, overall, status);
    }

    private async Task<ProcessedPage> ExtractPageAsync(Guid expenseId, ReceiptImage image, IImageStore imageStore, IOcrEngine engine,
        CancellationToken budget, CancellationToken ct)
    {
        try
        {
            budget.ThrowIfCancellationRequested();
            return AnalyzePage(image.PageNo, image.Label, await ExtractImageAsync(expenseId, image, imageStore, engine, budget));
        }
        catch (Exception exception) when (
            exception is OcrTimeout or OcrProcessException or InvalidDataException ||
            exception is OperationCanceledException && !ct.IsCancellationRequested && budget.IsCancellationRequested)
        {
            var reason = exception is OperationCanceledException ? "OcrBudgetExceeded" : exception.GetType().Name;
            logger.LogWarning("Page {PageNo} OCR did not complete. Failure type: {FailureType}.", image.PageNo, reason);
            return new ProcessedPage(image.PageNo, "Unknown", image.Label, null, null, reason,
                CanRetry: exception is not InvalidDataException);
        }
    }

    internal static ProcessedPage AnalyzePage(int pageNo, string? label, OcrResult ocr)
    {
        if (string.IsNullOrWhiteSpace(ocr.Text))
            return new ProcessedPage(pageNo, "Unknown", label, null, ocr, "NoText");
        var classification = DocClassifier.Classify(ocr.Text, new DocClassifierOptions());
        var documentType = label == "Receipt" ? "TaxInvoiceOrReceipt" : classification.DocType;
        return new ProcessedPage(pageNo, documentType, label, classification.CrossCheckReason, ocr);
    }

    private static async Task<OcrResult> ExtractImageAsync(Guid expenseId, ReceiptImage image, IImageStore imageStore,
        IOcrEngine engine, CancellationToken ct)
    {
        var bytes = await imageStore.ReadSubmittedImageAsync(expenseId, image.PublicId, ct)
            ?? throw new InvalidDataException("Stored receipt image has no blob.");
        try
        {
            return await engine.ExtractAsync(bytes, ct);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private Task<bool> RecordFailureAsync(ExtractionClaim claim, CancellationToken ct)
        => repository.RecordFailureAsync(claim, clock, Math.Max(1, _options.MaxRetries), _options.RetryBackoffBaseSeconds, ct);

    internal sealed record ProcessedPage(int PageNo, string DocumentType, string? Label,
        string? CrossCheckReason, OcrResult? Ocr, string? FailureReason = null, bool CanRetry = false);
}
