using System.Security.Cryptography;
using System.Text;
using Companion.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Companion.Data.Repositories;

public sealed class ReceiptExtractionRepository(IDbContextFactory<CompanionDbContext> contextFactory)
{
    public async Task<ClaimDecision> TryClaimAsync(Guid expensePublicId, TimeProvider clock, TimeSpan lease,
        int maxImages, int maxRetries, CancellationToken ct, bool checkRecovery = false)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async attemptToken =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(attemptToken);
            var expense = await db.Expenses.Where(e => e.PublicId == expensePublicId)
                .Select(e => new { e.Id, e.PublicId }).SingleOrDefaultAsync(attemptToken);
            if (expense is null || !await LockProcessingExpenseAsync(db, expense.Id, attemptToken))
            {
                await transaction.RollbackAsync(attemptToken);
                return new ClaimDecision(null, null);
            }

            var images = await db.ExpenseImages.AsNoTracking().Where(i => i.ExpenseId == expense.Id)
                .OrderBy(i => i.PageNo)
                .Select(i => new ReceiptImage(i.Id, i.PageNo, i.Sha256, i.Label))
                .ToListAsync(attemptToken);
            if (images.Count == 0 || images.Count > maxImages)
            {
                await transaction.RollbackAsync(attemptToken);
                return new ClaimDecision(null, null);
            }

            var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat(images.Select(i => i.Sha256)))));
            var extraction = await db.ExpenseExtractions.SingleOrDefaultAsync(
                e => e.ExpenseId == expense.Id && e.ImageSetHash == hash, attemptToken);
            var now = clock.GetUtcNow();
            if (extraction?.CompletedAt is not null ||
                extraction is not null && extraction.Status is not (ExpenseExtractionStatus.Processing or ExpenseExtractionStatus.RetryPending))
            {
                await transaction.CommitAsync(attemptToken);
                return new ClaimDecision(null, null);
            }
            if (extraction?.Status == ExpenseExtractionStatus.Processing && now - extraction.StartedAt < lease)
            {
                await transaction.CommitAsync(attemptToken);
                return new ClaimDecision(null, extraction.StartedAt.Add(lease));
            }

            if (extraction?.Status == ExpenseExtractionStatus.RetryPending && extraction.NextAttemptAt is { } retryAt && retryAt > now)
            {
                await transaction.CommitAsync(attemptToken);
                return new ClaimDecision(null, retryAt);
            }
            if (extraction is not null && extraction.AttemptCount >= maxRetries)
            {
                extraction.Status = ExpenseExtractionStatus.Failed;
                extraction.NextAttemptAt = null;
                await db.SaveChangesAsync(attemptToken);
                await transaction.CommitAsync(attemptToken);
                return new ClaimDecision(null, null);
            }
            if (checkRecovery)
            {
                await transaction.CommitAsync(attemptToken);
                return new ClaimDecision(null, null, CanRepublish: true);
            }
            var ticks = now.UtcTicks - now.UtcTicks % 10;
            var token = new DateTimeOffset(ticks, TimeSpan.Zero);
            if (extraction is not null && token <= extraction.StartedAt)
                token = extraction.StartedAt.AddTicks(10);
            if (extraction is null)
            {
                extraction = new ExpenseExtraction
                {
                    ExpenseId = expense.Id,
                    ExpensePublicId = expense.PublicId,
                    ImageSetHash = hash,
                    OverallConfidence = 0,
                    ReviewRequired = true,
                    Status = ExpenseExtractionStatus.Processing,
                    StartedAt = token,
                    AttemptCount = 1,
                };
                db.ExpenseExtractions.Add(extraction);
            }
            else
            {
                extraction.Status = ExpenseExtractionStatus.Processing;
                extraction.StartedAt = token;
                extraction.NextAttemptAt = null;
                extraction.AttemptCount++;
            }
            await db.SaveChangesAsync(attemptToken);
            await transaction.CommitAsync(attemptToken);
            return new ClaimDecision(new ExtractionClaim(extraction.Id, expense.Id, expense.PublicId, images, token,
                extraction.AttemptCount), null);
        }, ct);
    }

    public async Task<bool> CompleteAsync(ExtractionClaim claim, ExtractionResult result,
        IReadOnlyList<ExtractionPageResult> pages, TimeProvider clock, CancellationToken ct)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async attemptToken =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(attemptToken);
            if (!await LockProcessingExpenseAsync(db, claim.ExpenseId, attemptToken))
                return false;
            var extraction = await db.ExpenseExtractions.SingleAsync(e => e.Id == claim.ExtractionId, attemptToken);
            if (extraction.Status != ExpenseExtractionStatus.Processing ||
                extraction.CompletedAt is not null || extraction.StartedAt != claim.StartedAt)
                return false;
            extraction.Vendor = result.Vendor;
            extraction.InvoiceReference = result.InvoiceReference;
            extraction.SuggestedDocumentType = result.SuggestedDocumentType;
            extraction.ExpenseDate = result.Date?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            extraction.TotalAmountCents = result.TotalCents;
            extraction.VatAmountCents = result.VatAmountCents;
            extraction.VatNumber = result.VatNumber;
            extraction.VatClassification = result.VatClassification;
            extraction.IsValidTaxInvoice = result.IsValidTaxInvoice;
            extraction.VendorConfidence = result.VendorConfidence;
            extraction.DateConfidence = result.DateConfidence;
            extraction.TotalConfidence = result.TotalConfidence;
            extraction.VatAmountConfidence = result.VatAmountConfidence;
            extraction.VatNumberConfidence = result.VatNumberConfidence;
            extraction.DocumentValidityConfidence = result.DocumentValidityConfidence;
            extraction.OverallConfidence = result.OverallConfidence;
            extraction.ReviewRequired = true;
            extraction.Status = result.Status;
            extraction.CompletedAt = clock.GetUtcNow();
            db.ExpenseImageResults.AddRange(pages.Select(page => new ExpenseImageResult
            {
                ExtractionId = extraction.Id,
                PageNo = page.PageNo,
                DocumentType = page.DocumentType,
                OcrEngine = page.OcrEngine,
                ImageQualityScore = page.OcrMeanConfidence,
                OcrMeanConfidence = page.OcrMeanConfidence,
                FailureReason = page.FailureReason,
            }));
            await db.SaveChangesAsync(attemptToken);
            await transaction.CommitAsync(attemptToken);
            return true;
        }, ct);
    }

    public async Task<byte[]?> ReadImageAsync(int imageId, CancellationToken ct)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        return await db.ExpenseImageBlobs.AsNoTracking()
            .Where(blob => blob.ExpenseImageId == imageId)
            .Select(blob => blob.Content)
            .SingleOrDefaultAsync(ct);
    }

    public async Task<bool> RecordFailureAsync(ExtractionClaim claim, TimeProvider clock, int maxRetries,
        int retryBackoffBaseSeconds, CancellationToken ct)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async attemptToken =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(attemptToken);
            if (!await LockProcessingExpenseAsync(db, claim.ExpenseId, attemptToken))
                return false;
            var extraction = await db.ExpenseExtractions.SingleOrDefaultAsync(e => e.Id == claim.ExtractionId, attemptToken);
            if (extraction is null || extraction.Status != ExpenseExtractionStatus.Processing ||
                extraction.CompletedAt is not null || extraction.StartedAt != claim.StartedAt) return false;
            if (extraction.AttemptCount >= maxRetries)
            {
                extraction.Status = ExpenseExtractionStatus.Failed;
                extraction.NextAttemptAt = null;
                await db.SaveChangesAsync(attemptToken);
                await transaction.CommitAsync(attemptToken);
                return false;
            }
            var delay = Math.Clamp(retryBackoffBaseSeconds * Math.Pow(2, extraction.AttemptCount - 1), 0, 300);
            extraction.Status = ExpenseExtractionStatus.RetryPending;
            extraction.NextAttemptAt = clock.GetUtcNow().AddSeconds(delay);
            await db.SaveChangesAsync(attemptToken);
            await transaction.CommitAsync(attemptToken);
            return true;
        }, ct);
    }

    private static Task<bool> LockProcessingExpenseAsync(CompanionDbContext db, int expenseId, CancellationToken ct)
        => db.Database.SqlQuery<bool>($"SELECT public.lock_extraction_expense({expenseId}) AS \"Value\"").SingleAsync(ct);

    public async Task<ReceiptRecoveryBatch> FindRecoveryBatchAsync(DateTimeOffset now, DateTimeOffset expiredBefore,
        int cursor, int? roundEnd, int pageSize, CancellationToken ct)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var candidates = db.Expenses.FromSqlInterpolated($"""
                SELECT e.* FROM expenses e
                WHERE e.status = 'Processing' AND EXISTS (
                    SELECT 1 FROM public.published_receipt_events o
                    WHERE o.expense_public_id = e.public_id::text
                      AND (o.published_at <= {expiredBefore} OR EXISTS (
                          SELECT 1 FROM expense_extractions x WHERE x.expense_id = e.id
                      ))
                ) AND NOT EXISTS (
                    SELECT 1 FROM expense_extractions x
                    WHERE x.expense_id = e.id
                      AND (x.completed_at IS NOT NULL OR x.status NOT IN ({nameof(ExpenseExtractionStatus.Processing)}, {nameof(ExpenseExtractionStatus.RetryPending)})
                           OR (x.status = {nameof(ExpenseExtractionStatus.Processing)} AND x.started_at > {expiredBefore})
                           OR (x.status = {nameof(ExpenseExtractionStatus.RetryPending)} AND x.next_attempt_at > {now}))
                )
                """).AsNoTracking();
        roundEnd ??= await candidates.MaxAsync(expense => (int?)expense.Id, ct);
        if (roundEnd is null)
            return new ReceiptRecoveryBatch(null, []);

        var expenses = await candidates.Where(expense => expense.Id > cursor && expense.Id <= roundEnd.Value)
            .OrderBy(expense => expense.Id).Select(expense => new ReceiptRecoveryCandidate(expense.Id, expense.PublicId))
            .Take(pageSize).ToListAsync(ct);
        return new ReceiptRecoveryBatch(roundEnd, expenses);
    }
}

public sealed record ReceiptImage(int Id, int PageNo, string Sha256, string? Label);
public sealed record ClaimDecision(ExtractionClaim? Claim, DateTimeOffset? WaitUntil, bool CanRepublish = false);
public sealed record ExtractionClaim(int ExtractionId, int ExpenseId, Guid ExpensePublicId,
    IReadOnlyList<ReceiptImage> Images, DateTimeOffset StartedAt, int AttemptCount);
public sealed record ReceiptRecoveryCandidate(int Id, Guid PublicId);
public sealed record ReceiptRecoveryBatch(int? RoundEnd, IReadOnlyList<ReceiptRecoveryCandidate> Expenses);
public sealed record ExtractionPageResult(int PageNo, string DocumentType, string OcrEngine, double OcrMeanConfidence, string? FailureReason);
public sealed record ExtractionResult(string? Vendor, string? InvoiceReference, string? SuggestedDocumentType, DateOnly? Date,
    long? TotalCents, long? VatAmountCents, string? VatNumber, string? VatClassification, bool? IsValidTaxInvoice,
    double VendorConfidence, double DateConfidence, double TotalConfidence, double VatAmountConfidence, double VatNumberConfidence,
    double DocumentValidityConfidence, double OverallConfidence, ExpenseExtractionStatus Status);
