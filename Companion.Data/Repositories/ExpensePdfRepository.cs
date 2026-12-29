using System.Security.Cryptography;
using Companion.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Companion.Data.Repositories;

public sealed class ExpensePdfRepository(CompanionDbContext db, EntitlementRepository entitlements)
{
    public Task<string?> GetExpenseStatusAsync(Guid profileId, Guid expenseId, CancellationToken ct)
        => MemberExpenses(profileId, expenseId).Select(expense => expense.Status).SingleOrDefaultAsync(ct);

    public Task<ExpensePdfMetadata?> GetMetadataAsync(Guid profileId, Guid expenseId, CancellationToken ct)
        => MemberPdfs(profileId, expenseId).Select(pdf => new ExpensePdfMetadata(
            pdf.PublicId, pdf.PageCount, pdf.SizeBytes, pdf.Sha256)).SingleOrDefaultAsync(ct);

    public Task<byte[]?> GetContentAsync(Guid profileId, Guid expenseId, Guid pdfId, CancellationToken ct)
        => MemberPdfs(profileId, expenseId).Where(pdf => pdf.PublicId == pdfId)
            .Select(pdf => pdf.Content).SingleOrDefaultAsync(ct);

    public Task<ExpensePdfSaveResult> SaveAsync(Guid profileId, Guid expenseId, byte[] bytes, int pageCount, CancellationToken ct)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var publicId = Guid.NewGuid();
        return db.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(token);
            var expense = await db.Expenses.FromSqlInterpolated($"""
                SELECT e.* FROM expenses e
                JOIN workspace_memberships m ON m.workspace_id = e.workspace_id
                JOIN profiles p ON p.id = m.profile_id
                WHERE e.public_id = {expenseId} AND p.public_id = {profileId}
                FOR UPDATE OF e FOR SHARE OF m
                """).SingleOrDefaultAsync(token);
            if (expense is null) return new ExpensePdfSaveResult(ExpensePdfSaveOutcome.NotFound);
            if (expense.Status != "Recorded") return new ExpensePdfSaveResult(ExpensePdfSaveOutcome.NotRecorded);
            if (!await entitlements.CanEditAsync(expense, token))
                return new ExpensePdfSaveResult(ExpensePdfSaveOutcome.ReadOnly);

            var existing = await db.ExpensePdfs.Where(pdf => pdf.ExpenseId == expense.Id)
                .Select(pdf => new ExpensePdfMetadata(pdf.PublicId, pdf.PageCount, pdf.SizeBytes, pdf.Sha256))
                .SingleOrDefaultAsync(token);
            if (existing is not null)
                return existing.Sha256 == hash
                    ? new ExpensePdfSaveResult(ExpensePdfSaveOutcome.Existing, existing)
                    : new ExpensePdfSaveResult(ExpensePdfSaveOutcome.AlreadyAttached);

            db.ExpensePdfs.Add(new ExpensePdf
            {
                ExpenseId = expense.Id, PublicId = publicId, PageCount = pageCount,
                SizeBytes = bytes.Length, Sha256 = hash, Content = bytes,
            });
            await db.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
            return new ExpensePdfSaveResult(ExpensePdfSaveOutcome.Created,
                new ExpensePdfMetadata(publicId, pageCount, bytes.Length, hash));
        }, ct);
    }

    private IQueryable<Expense> MemberExpenses(Guid profileId, Guid expenseId)
        => db.Expenses.AsNoTracking().Where(expense => expense.PublicId == expenseId &&
            db.WorkspaceMemberships.Any(m => m.WorkspaceId == expense.WorkspaceId && m.Profile.PublicId == profileId));

    private IQueryable<ExpensePdf> MemberPdfs(Guid profileId, Guid expenseId)
        => db.ExpensePdfs.AsNoTracking().Where(pdf => MemberExpenses(profileId, expenseId)
            .Any(expense => expense.Id == pdf.ExpenseId && expense.Status == "Recorded"));
}

public sealed record ExpensePdfMetadata(Guid PdfId, int PageCount, int SizeBytes, string Sha256);
public sealed record ExpensePdfSaveResult(ExpensePdfSaveOutcome Outcome, ExpensePdfMetadata? Pdf = null);
public enum ExpensePdfSaveOutcome { Created, Existing, AlreadyAttached, NotFound, NotRecorded, ReadOnly }
