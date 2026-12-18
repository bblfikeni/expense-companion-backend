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

            var images = await ReadImagesAsync(db, expense.Id, attemptToken);
            if (images.Count == 0 || images.Count > maxImages)
                return new ClaimDecision(null, null);

            var decision = await ClaimLockedAsync(db, expense.Id, expense.PublicId, ImageSetHash(images), images,
                ExpenseExtraction.PrimaryEngine, null, clock.GetUtcNow(), lease, maxRetries, checkRecovery, attemptToken);
            await transaction.CommitAsync(attemptToken);
            return decision;
        }, ct);
    }

    public async Task<ExtractionClaim?> TryClaimShadowAsync(TimeProvider clock, TimeSpan lease,
        int maxImages, int maxRetries, CancellationToken ct)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(token);
            var now = clock.GetUtcNow();
            var staleBefore = now - lease;
            var candidates = await db.ExpenseExtractions.AsNoTracking()
                .Where(primary => primary.OcrEngine == ExpenseExtraction.PrimaryEngine &&
                    (primary.CompletedAt != null || primary.Status == ExpenseExtractionStatus.Failed) &&
                    db.Expenses.Any(expense => expense.Id == primary.ExpenseId &&
                        (expense.Status == "Processing" || expense.Status == "Recorded")) &&
                    !db.ExpenseExtractions.Any(shadow => shadow.ExpenseId == primary.ExpenseId &&
                        shadow.ImageSetHash == primary.ImageSetHash && shadow.OcrEngine == ExpenseExtraction.ShadowEngine &&
                        (shadow.CompletedAt != null ||
                         (shadow.Status != ExpenseExtractionStatus.Processing && shadow.Status != ExpenseExtractionStatus.RetryPending) ||
                         (shadow.Status == ExpenseExtractionStatus.Processing && shadow.StartedAt > staleBefore) ||
                         (shadow.Status == ExpenseExtractionStatus.RetryPending && shadow.NextAttemptAt > now))))
                .OrderBy(primary => primary.Id).Take(16).ToListAsync(token);
            foreach (var primary in candidates)
            {
                if (!await db.Database.SqlQuery<bool>(
                    $"SELECT pg_try_advisory_xact_lock(617520339, {primary.Id}) AS \"Value\"").SingleAsync(token))
                    continue;

                var images = await ReadImagesAsync(db, primary.ExpenseId, token);
                // Recorded expenses can gain proof pages. Match the original ordered prefix by hash.
                IReadOnlyList<ReceiptImage>? matched = null;
                for (var count = Math.Min(maxImages, images.Count); count > 0; count--)
                {
                    var prefix = images.Take(count).ToArray();
                    if (ImageSetHash(prefix) == primary.ImageSetHash)
                    {
                        matched = prefix;
                        break;
                    }
                }

                var decision = await ClaimLockedAsync(db, primary.ExpenseId, primary.ExpensePublicId, primary.ImageSetHash,
                    matched, ExpenseExtraction.ShadowEngine, primary.Id, now, lease, maxRetries, false, token);
                if (decision.Claim is not null)
                {
                    await transaction.CommitAsync(token);
                    return decision.Claim;
                }
            }

            await transaction.CommitAsync(token);
            return null;
        }, ct);
    }

    private static async Task<ClaimDecision> ClaimLockedAsync(CompanionDbContext db, int expenseId, Guid expensePublicId,
        string hash, IReadOnlyList<ReceiptImage>? images, string engine, int? primaryId,
        DateTimeOffset now, TimeSpan lease, int maxRetries, bool checkRecovery, CancellationToken ct)
    {
        var row = await db.ExpenseExtractions.SingleOrDefaultAsync(
            item => item.ExpenseId == expenseId && item.ImageSetHash == hash && item.OcrEngine == engine, ct);
        if (row?.CompletedAt is not null ||
            row is not null && row.Status is not (ExpenseExtractionStatus.Processing or ExpenseExtractionStatus.RetryPending))
            return new ClaimDecision(null, null);
        if (row?.Status == ExpenseExtractionStatus.Processing && now - row.StartedAt < lease)
            return new ClaimDecision(null, row.StartedAt.Add(lease));
        if (row?.Status == ExpenseExtractionStatus.RetryPending && row.NextAttemptAt is { } retryAt && retryAt > now)
            return new ClaimDecision(null, retryAt);
        if (row is not null && row.AttemptCount >= maxRetries)
        {
            row.Status = ExpenseExtractionStatus.Failed;
            row.NextAttemptAt = null;
            if (primaryId.HasValue)
                row.CompletedAt = now;
            await db.SaveChangesAsync(ct);
            return new ClaimDecision(null, null);
        }
        if (checkRecovery)
            return new ClaimDecision(null, null, CanRepublish: true);

        var ticks = now.UtcTicks - now.UtcTicks % 10;
        var leaseStart = new DateTimeOffset(ticks, TimeSpan.Zero);
        if (row is not null && leaseStart <= row.StartedAt)
            leaseStart = row.StartedAt.AddTicks(10);
        if (row is null)
        {
            row = new ExpenseExtraction
            {
                ExpenseId = expenseId,
                ExpensePublicId = expensePublicId,
                ImageSetHash = hash,
                OcrEngine = engine,
                ReviewRequired = engine == ExpenseExtraction.PrimaryEngine,
                RejectionReason = images is null ? "ShadowImageSetUnavailable" : null,
            };
            db.ExpenseExtractions.Add(row);
        }

        row.StartedAt = leaseStart;
        row.NextAttemptAt = null;
        if (images is null)
        {
            row.Status = ExpenseExtractionStatus.Failed;
            row.CompletedAt = leaseStart;
            await db.SaveChangesAsync(ct);
            return new ClaimDecision(null, null);
        }

        row.Status = ExpenseExtractionStatus.Processing;
        row.AttemptCount++;
        await db.SaveChangesAsync(ct);
        return new ClaimDecision(new ExtractionClaim(row.Id, expenseId, expensePublicId, images, leaseStart,
            row.AttemptCount, engine, primaryId), null);
    }

    private static Task<List<ReceiptImage>> ReadImagesAsync(CompanionDbContext db, int expenseId, CancellationToken ct)
        => db.ExpenseImages.AsNoTracking().Where(i => i.ExpenseId == expenseId).OrderBy(i => i.PageNo)
            .Select(i => new ReceiptImage(i.PublicId, i.PageNo, i.Sha256, i.Label)).ToListAsync(ct);

    private static string ImageSetHash(IEnumerable<ReceiptImage> images)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat(images.Select(i => i.Sha256)))));

    public async Task<bool> CompleteAsync(ExtractionClaim claim, ExtractionResult result,
        IReadOnlyList<ExtractionPageResult> pages, TimeProvider clock, CancellationToken ct)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async attemptToken =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(attemptToken);
            if (!await LockClaimAsync(db, claim, attemptToken))
                return false;
            var extraction = await db.ExpenseExtractions.SingleAsync(e => e.Id == claim.ExtractionId && e.OcrEngine == claim.Engine, attemptToken);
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
            extraction.ReviewRequired = claim.Engine == ExpenseExtraction.PrimaryEngine;
            extraction.Status = result.Status;
            extraction.CompletedAt = clock.GetUtcNow();
            db.ExpenseImageResults.AddRange(pages.Select(page => new ExpenseImageResult
            {
                ExtractionId = extraction.Id,
                PageNo = page.PageNo,
                DocumentType = page.DocumentType,
                OcrEngine = claim.Engine,
                ImageQualityScore = page.OcrMeanConfidence,
                OcrMeanConfidence = page.OcrMeanConfidence,
                FailureReason = page.FailureReason,
            }));
            await db.SaveChangesAsync(attemptToken);
            await transaction.CommitAsync(attemptToken);
            return true;
        }, ct);
    }

    public async Task<bool> RecordFailureAsync(ExtractionClaim claim, TimeProvider clock, int maxRetries,
        int retryBackoffBaseSeconds, CancellationToken ct)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async attemptToken =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(attemptToken);
            if (!await LockClaimAsync(db, claim, attemptToken))
                return false;
            var extraction = await db.ExpenseExtractions.SingleOrDefaultAsync(e => e.Id == claim.ExtractionId && e.OcrEngine == claim.Engine, attemptToken);
            if (extraction is null || extraction.Status != ExpenseExtractionStatus.Processing ||
                extraction.CompletedAt is not null || extraction.StartedAt != claim.StartedAt) return false;
            if (extraction.AttemptCount >= maxRetries)
            {
                extraction.Status = ExpenseExtractionStatus.Failed;
                extraction.NextAttemptAt = null;
                if (claim.PrimaryExtractionId.HasValue)
                    extraction.CompletedAt = clock.GetUtcNow();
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

    private static async Task<bool> LockClaimAsync(CompanionDbContext db, ExtractionClaim claim, CancellationToken ct)
    {
        if (claim.PrimaryExtractionId is not int primaryId)
            return await LockProcessingExpenseAsync(db, claim.ExpenseId, ct);

        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(617520339, {primaryId})", ct);
        return true;
    }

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
                          SELECT 1 FROM expense_extractions x WHERE x.expense_id = e.id AND x.ocr_engine = {ExpenseExtraction.PrimaryEngine}
                      ))
                ) AND NOT EXISTS (
                    SELECT 1 FROM expense_extractions x
                    WHERE x.expense_id = e.id AND x.ocr_engine = {ExpenseExtraction.PrimaryEngine}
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

public sealed record ReceiptImage(Guid PublicId, int PageNo, string Sha256, string? Label);
public sealed record ClaimDecision(ExtractionClaim? Claim, DateTimeOffset? WaitUntil, bool CanRepublish = false);
public sealed record ExtractionClaim(int ExtractionId, int ExpenseId, Guid ExpensePublicId,
    IReadOnlyList<ReceiptImage> Images, DateTimeOffset StartedAt, int AttemptCount, string Engine, int? PrimaryExtractionId);
public sealed record ReceiptRecoveryCandidate(int Id, Guid PublicId);
public sealed record ReceiptRecoveryBatch(int? RoundEnd, IReadOnlyList<ReceiptRecoveryCandidate> Expenses);
public sealed record ExtractionPageResult(int PageNo, string DocumentType, double OcrMeanConfidence, string? FailureReason);
public sealed record ExtractionResult(string? Vendor, string? InvoiceReference, string? SuggestedDocumentType, DateOnly? Date,
    long? TotalCents, long? VatAmountCents, string? VatNumber, string? VatClassification, bool? IsValidTaxInvoice,
    double VendorConfidence, double DateConfidence, double TotalConfidence, double VatAmountConfidence, double VatNumberConfidence,
    double DocumentValidityConfidence, double OverallConfidence, ExpenseExtractionStatus Status);
