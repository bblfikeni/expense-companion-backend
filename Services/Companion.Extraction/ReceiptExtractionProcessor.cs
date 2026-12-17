using System.Security.Cryptography;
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
                if (await ExtractAndPersistAsync(claim, started, cancellationToken)) return;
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

    private async Task<bool> ExtractAndPersistAsync(ExtractionClaim claim, long started, CancellationToken ct)
    {
        // Keep part of the delivery budget available for draining OCR and saving results.
        var budget = TimeSpan.FromSeconds(_options.MessageTimeoutSeconds -
            Math.Min(5, _options.MessageTimeoutSeconds / 4.0)) - clock.GetElapsedTime(started);
        using var ocrBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (budget <= TimeSpan.Zero)
            ocrBudget.Cancel();
        else
            ocrBudget.CancelAfter(budget);
        var pages = new ProcessedPage[claim.Images.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, pages.Length),
            new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Math.Max(1, _options.OcrMaxConcurrency) },
            async (index, token) => pages[index] = await ExtractPageAsync(claim.Images[index], ocrBudget.Token, token));

        var allFailed = pages.All(page => page.Ocr is null);
        if (allFailed && claim.AttemptCount < Math.Max(1, _options.MaxRetries))
        {
            await RecordFailureAsync(claim, ct);
            return ocrBudget.IsCancellationRequested;
        }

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
        var parsed = FieldParser.Parse(mergedText, tokens, DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime), _options);
        var overall = new[] { parsed.VendorConfidence, parsed.DateConfidence, parsed.TotalConfidence,
            parsed.VatAmountConfidence, parsed.VatNumberConfidence, parsed.DocumentValidityConfidence }.Average();

        var status = receiptPages.Length == 0 && pages.Any(page => page.Ocr is null)
            ? ExpenseExtractionStatus.Failed
            : ExpenseExtractionStatus.NeedsReview;
        var pageResults = pages.Select(page => new ExtractionPageResult(page.PageNo, page.DocumentType, "Tesseract",
            page.Ocr?.MeanConfidence ?? 0, page.FailureReason)).ToArray();
        var result = new ExtractionResult(parsed.Vendor, parsed.InvoiceReference, parsed.SuggestedDocumentType, parsed.Date,
            parsed.TotalCents, parsed.VatAmountCents, parsed.VatNumber, parsed.VatClassification, parsed.IsValidTaxInvoice,
            parsed.VendorConfidence, parsed.DateConfidence, parsed.TotalConfidence, parsed.VatAmountConfidence,
            parsed.VatNumberConfidence, parsed.DocumentValidityConfidence, overall, status);
        var saved = await repository.CompleteAsync(claim, result, pageResults, clock, ct);
        if (saved)
            logger.LogInformation("Receipt extraction stored for {ExpensePublicId} with {PageCount} pages and status {Status}.",
                claim.ExpensePublicId, pages.Length, status);
        return saved;
    }

    private async Task<ProcessedPage> ExtractPageAsync(ReceiptImage image, CancellationToken budget, CancellationToken ct)
    {
        try
        {
            budget.ThrowIfCancellationRequested();
            var ocr = await ExtractImageAsync(image, budget);
            if (string.IsNullOrWhiteSpace(ocr.Text))
                return new ProcessedPage(image.PageNo, "Unknown", image.Label, null, ocr, "NoText");
            var classification = DocClassifier.Classify(ocr.Text, new DocClassifierOptions());
            var documentType = image.Label == "Receipt" ? "TaxInvoiceOrReceipt" : classification.DocType;
            return new ProcessedPage(image.PageNo, documentType, image.Label, classification.CrossCheckReason, ocr);
        }
        catch (Exception exception) when (
            exception is OcrTimeout or OcrProcessException or InvalidDataException ||
            exception is OperationCanceledException && !ct.IsCancellationRequested && budget.IsCancellationRequested)
        {
            var reason = exception is OperationCanceledException ? "OcrBudgetExceeded" : exception.GetType().Name;
            logger.LogWarning("Page {PageNo} OCR did not complete. Failure type: {FailureType}.", image.PageNo, reason);
            return new ProcessedPage(image.PageNo, "Unknown", image.Label, null, null, reason);
        }
    }

    private async Task<OcrResult> ExtractImageAsync(ReceiptImage image, CancellationToken ct)
    {
        var bytes = await repository.ReadImageAsync(image.Id, ct)
            ?? throw new InvalidDataException("Stored receipt image has no blob.");
        try
        {
            return await ocrEngine.ExtractAsync(bytes, ct);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private Task<bool> RecordFailureAsync(ExtractionClaim claim, CancellationToken ct)
        => repository.RecordFailureAsync(claim, clock, Math.Max(1, _options.MaxRetries), _options.RetryBackoffBaseSeconds, ct);

    private sealed record ProcessedPage(int PageNo, string DocumentType, string? Label,
        string? CrossCheckReason, OcrResult? Ocr, string? FailureReason = null);
}
