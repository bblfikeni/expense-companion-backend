using Companion.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Companion.Data.Repositories;

public sealed class ExpenseExtractionReadRepository(CompanionDbContext db)
{
    public async Task<ExpenseExtractionResponse?> FindAsync(Guid profileId, Guid expenseId, CancellationToken ct)
    {
        var expense = await (
            from item in db.Expenses.AsNoTracking()
            join membership in db.WorkspaceMemberships.AsNoTracking() on item.WorkspaceId equals membership.WorkspaceId
            join profile in db.Users.AsNoTracking() on membership.ProfileId equals profile.Id
            where item.PublicId == expenseId && profile.PublicId == profileId && item.Status != Expense.ExpiredDraftStatus
            select new { item.Id, item.PublicId, item.Status })
            .SingleOrDefaultAsync(ct);
        if (expense is null)
            return null;

        var result = await db.ExpenseExtractions.AsNoTracking()
            .Where(extraction => extraction.ExpenseId == expense.Id && extraction.OcrEngine == ExpenseExtraction.PrimaryEngine)
            .OrderByDescending(extraction => extraction.CompletedAt)
            .ThenByDescending(extraction => extraction.Id)
            .Select(extraction => new ExpenseExtractionResponse(
                expense.PublicId,
                expense.Status,
                expense.Status == "Recorded" ? "Reviewed" : extraction.Status.ToString(),
                extraction.Vendor,
                extraction.ExpenseDate,
                extraction.TotalAmountCents,
                extraction.VatAmountCents,
                extraction.VatNumber,
                extraction.VatClassification,
                extraction.IsValidTaxInvoice,
                extraction.VendorConfidence,
                extraction.DateConfidence,
                extraction.TotalConfidence,
                extraction.VatAmountConfidence,
                extraction.VatNumberConfidence,
                extraction.DocumentValidityConfidence,
                expense.Status != "Recorded" && extraction.ReviewRequired,
                extraction.CompletedAt,
                db.ExpenseImageResults.Where(page => page.ExtractionId == extraction.Id && page.FailureReason != null)
                    .OrderBy(page => page.PageNo).Select(page => page.PageNo).ToArray(),
                extraction.InvoiceReference,
                extraction.SuggestedDocumentType))
            .FirstOrDefaultAsync(ct);

        return result ?? new ExpenseExtractionResponse(
            expense.PublicId, expense.Status, expense.Status == "Recorded" ? "NotRequested" : "Pending",
            null, null, null, null, null, null, null,
            null, null, null, null, null, null, null, null, []);
    }
}
