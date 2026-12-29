using Companion.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Companion.Data.Repositories;

public sealed class WorkspaceExpenseRepository(CompanionDbContext db, EntitlementRepository entitlements)
{
    public Task<List<WorkspaceResponse>> ListWorkspacesAsync(Guid profile, CancellationToken ct)
        => Memberships(db, profile).OrderBy(member => member.Workspace.Name)
            .Select(member => new WorkspaceResponse(member.Workspace.PublicId, member.Workspace.Name,
                member.Workspace.BusinessType, member.Workspace.VatNumber)).ToListAsync(ct);

    public Task<int> UpdateWorkspaceAsync(Guid profile, Guid workspaceId, string name, string? businessType, string? vat, CancellationToken ct)
        => Memberships(db, profile)
            .Where(member => member.Workspace.PublicId == workspaceId).Select(member => member.Workspace)
            .ExecuteUpdateAsync(setters => setters.SetProperty(workspace => workspace.Name, name)
                .SetProperty(workspace => workspace.BusinessType, businessType)
                .SetProperty(workspace => workspace.VatNumber, vat), ct);

    public async Task<ExpenseRecordPage?> ListExpensesAsync(Guid profile, Guid workspaceId, Guid? before, CancellationToken ct)
    {
        if (!await Memberships(db, profile).AnyAsync(member => member.Workspace.PublicId == workspaceId, ct))
            return null;
        var records = Records(db, profile).Where(expense => expense.Workspace.PublicId == workspaceId && expense.Status == "Recorded");
        if (before is { } cursor)
        {
            var cursorId = await records.Where(expense => expense.PublicId == cursor).Select(expense => (int?)expense.Id).SingleOrDefaultAsync(ct);
            if (cursorId is null) return null;
            records = records.Where(expense => expense.Id < cursorId);
        }
        const int pageSize = 100;
        var rows = await Project(records.OrderByDescending(expense => expense.Id).Take(pageSize + 1), db).ToListAsync(ct);
        return new ExpenseRecordPage(rows.Take(pageSize), rows.Count > pageSize ? rows[pageSize - 1].Id : null);
    }

    public Task<ExpenseRecord?> FindExpenseAsync(Guid profile, Guid expenseId, CancellationToken ct)
        => Project(Records(db, profile).Where(expense => expense.PublicId == expenseId && expense.Status == "Recorded"), db)
            .SingleOrDefaultAsync(ct);

    public async Task<IReadOnlyList<ExpenseDuplicateMatch>?> FindDuplicatesAsync(Guid profile, Guid? workspaceId,
        Guid? currentExpenseId, DateOnly? date, string? supplier, long? totalAmountCents, string[] imageHashes, CancellationToken ct)
    {
        var records = Records(db, profile);
        if (workspaceId is { } workspace)
            records = records.Where(expense => expense.Workspace.PublicId == workspace);

        int? currentId = null;
        if (currentExpenseId is { } expenseId)
        {
            var current = await records.Where(expense => expense.PublicId == expenseId && expense.Status != Expense.ExpiredDraftStatus)
                .Select(expense => new { expense.Id, expense.WorkspaceId }).SingleOrDefaultAsync(ct);
            if (current is null) return null;
            currentId = current.Id;
            records = records.Where(expense => expense.WorkspaceId == current.WorkspaceId && expense.Id != current.Id);
        }
        else if (!await Memberships(db, profile).AnyAsync(member => member.Workspace.PublicId == workspaceId, ct))
        {
            return null;
        }

        var storedHashes = db.ExpenseImages.Where(image => image.ExpenseId == currentId).Select(image => image.Sha256);
        var candidates = records
            .Where(expense => expense.Status == "Recorded" && expense.SupplierName != null &&
                expense.ExpenseDate != null && expense.TotalAmountCents != null)
            .Select(expense => new
            {
                expense.PublicId,
                SupplierName = expense.SupplierName!,
                Date = expense.ExpenseDate!.Value,
                TotalAmountCents = expense.TotalAmountCents!.Value,
                SameFile = db.ExpenseImages.Any(image => image.ExpenseId == expense.Id &&
                    (imageHashes.Contains(image.Sha256) || storedHashes.Contains(image.Sha256))),
            })
            .Where(expense => expense.SameFile ||
                (date != null && expense.Date == date && expense.TotalAmountCents == totalAmountCents))
            .OrderByDescending(expense => expense.SameFile)
            .ThenByDescending(expense => expense.Date)
            .ThenBy(expense => expense.PublicId);

        const int maximumMatches = 5;
        var normalizedSupplier = NormalizeSupplier(supplier ?? "");
        List<ExpenseDuplicateMatch> matches = [];
        await foreach (var expense in candidates.AsAsyncEnumerable().WithCancellation(ct))
        {
            var isMatch = expense.SameFile || string.Equals(
                NormalizeSupplier(expense.SupplierName), normalizedSupplier, StringComparison.OrdinalIgnoreCase);
            if (!isMatch) continue;

            matches.Add(new ExpenseDuplicateMatch(expense.PublicId, expense.SameFile ? "SAME_FILE" : "SAME_DETAILS",
                expense.SupplierName, expense.Date, expense.TotalAmountCents));
            if (matches.Count == maximumMatches) break;
        }
        return matches;
    }

    public async Task<List<ExpenseRecord>?> ExportExpensesAsync(Guid profile, Guid workspaceId,
        DateOnly? from, DateOnly? through, bool? hasProof, CancellationToken ct)
    {
        if (!await Memberships(db, profile).AnyAsync(member => member.Workspace.PublicId == workspaceId, ct))
            return null;
        var records = Records(db, profile).Where(expense => expense.Workspace.PublicId == workspaceId && expense.Status == "Recorded");
        if (from is { } first) records = records.Where(expense => expense.ExpenseDate >= first);
        if (through is { } last) records = records.Where(expense => expense.ExpenseDate <= last);
        if (hasProof is { } required)
        {
            var withProof = ExpenseIdsWithProof(db);
            records = records.Where(expense => withProof.Contains(expense.Id) == required);
        }
        return await Project(records.OrderByDescending(expense => expense.ExpenseDate)
            .ThenByDescending(expense => expense.Id), db).ToListAsync(ct);
    }

    public Task<ManualExpenseResult> CreateManualAsync(Guid profile, Guid workspaceId, Guid requestId, ExpenseFields record, CancellationToken ct)
    {
        return db.Database.CreateExecutionStrategy().ExecuteAsync(async attemptToken =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(attemptToken);
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT pg_advisory_xact_lock(hashtextextended({requestId.ToString()}, 0))", attemptToken);
            var workspace = await db.WorkspaceMemberships.FromSqlInterpolated($"""
                SELECT m.* FROM workspace_memberships m
                JOIN profiles p ON p.id = m.profile_id
                JOIN workspaces w ON w.id = m.workspace_id
                WHERE p.public_id = {profile} AND w.public_id = {workspaceId}
                FOR SHARE OF m
                """).Select(member => (int?)member.WorkspaceId).SingleOrDefaultAsync(attemptToken);
            if (workspace is null) return new ManualExpenseResult(ManualExpenseOutcome.NotFound);
            var existing = await db.Expenses.SingleOrDefaultAsync(expense => expense.CaptureRequestId == requestId, attemptToken);
            if (existing is not null)
            {
                return existing.WorkspaceId == workspace && existing.Status == "Recorded" && MatchesFields(existing, record)
                    ? new ManualExpenseResult(ManualExpenseOutcome.Existing, existing)
                    : new ManualExpenseResult(ManualExpenseOutcome.Conflict);
            }
            if (await entitlements.ReserveExpenseSlotAsync(workspace.Value, attemptToken) is not { } now)
                return new ManualExpenseResult(ManualExpenseOutcome.QuotaReached);

            var expense = new Expense { WorkspaceId = workspace.Value, CaptureRequestId = requestId, CreatedAt = now };
            SaveFields(expense, record);
            db.Expenses.Add(expense);
            await db.SaveChangesAsync(attemptToken);
            await tx.CommitAsync(attemptToken);
            return new ManualExpenseResult(ManualExpenseOutcome.Created, expense);
        }, ct);
    }

    public Task<ExpenseReviewOutcome> ReviewAsync(Guid profile, Guid expenseId, ExpenseFields request, CancellationToken ct)
    {
        return db.Database.CreateExecutionStrategy().ExecuteAsync(async attemptToken =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(attemptToken);
            var expense = await db.Expenses.FromSqlInterpolated($"""
                SELECT e.* FROM expenses e
                JOIN workspace_memberships m ON m.workspace_id = e.workspace_id
                JOIN profiles p ON p.id = m.profile_id
                WHERE e.public_id = {expenseId} AND p.public_id = {profile} AND e.status <> {Expense.ExpiredDraftStatus}
                FOR UPDATE OF e FOR SHARE OF m
                """).SingleOrDefaultAsync(attemptToken);
            if (expense is null) return ExpenseReviewOutcome.NotFound;
            if (!await entitlements.CanEditAsync(expense, attemptToken)) return ExpenseReviewOutcome.ReadOnly;
            if (expense.Status == "Recorded")
                return MatchesFields(expense, request) ? ExpenseReviewOutcome.Saved :
                    ExpenseReviewOutcome.AlreadyRecorded;

            if (expense.Status != "Processing" ||
                !await db.ExpenseExtractions.AnyAsync(item => item.ExpenseId == expense.Id &&
                    item.OcrEngine == ExpenseExtraction.PrimaryEngine &&
                    (item.Status == ExpenseExtractionStatus.NeedsReview || item.Status == ExpenseExtractionStatus.Failed), attemptToken))
                return ExpenseReviewOutcome.Processing;

            SaveFields(expense, request);
            await db.SaveChangesAsync(attemptToken);
            await tx.CommitAsync(attemptToken);
            return ExpenseReviewOutcome.Saved;
        }, ct);
    }

    private static bool MatchesFields(Expense expense, ExpenseFields request) =>
        expense.ExpenseDate == request.Date && expense.SupplierName == request.SupplierName!.Trim() &&
        expense.SupplierVatNumber == EmptyToNull(request.SupplierVatNumber) &&
        expense.InvoiceReference == EmptyToNull(request.InvoiceReference) && expense.DocumentType == request.DocumentType &&
        ((expense.TotalAmountCents == request.TotalAmountCents && expense.VatAmountCents == request.VatAmountCents) ||
         (request.DocumentType == "credit_note" && expense.TotalAmountCents == CreditAmount(request.TotalAmountCents) &&
          expense.VatAmountCents == CreditAmount(request.VatAmountCents))) &&
        expense.CategoryCode == request.CategoryCode && expense.Notes == EmptyToNull(request.Notes);

    private static IQueryable<WorkspaceMembership> Memberships(CompanionDbContext db, Guid profileId) =>
        db.WorkspaceMemberships.Where(member => member.Profile.PublicId == profileId);

    private static IQueryable<Expense> Records(CompanionDbContext db, Guid profileId) =>
        db.Expenses.AsNoTracking().Where(expense => Memberships(db, profileId).Any(member => member.WorkspaceId == expense.WorkspaceId));

    private static IQueryable<int> ExpenseIdsWithProof(CompanionDbContext db) =>
        db.ExpenseImages.Select(image => image.ExpenseId).Concat(db.ExpensePdfs.Select(pdf => pdf.ExpenseId));

    private static IQueryable<ExpenseRecord> Project(IQueryable<Expense> expenses, CompanionDbContext db)
    {
        var withProof = ExpenseIdsWithProof(db);
        return expenses.Select(expense => new ExpenseRecord(expense.PublicId, expense.ExpenseDate!.Value,
            expense.SupplierName!, expense.SupplierVatNumber, expense.InvoiceReference, expense.DocumentType!,
            expense.TotalAmountCents!.Value, expense.VatAmountCents!.Value, expense.CategoryCode!, expense.Notes,
            withProof.Contains(expense.Id)));
    }

    private static void SaveFields(Expense expense, ExpenseFields request)
    {
        expense.ExpenseDate = request.Date;
        expense.SupplierName = request.SupplierName!.Trim();
        expense.SupplierVatNumber = EmptyToNull(request.SupplierVatNumber);
        expense.InvoiceReference = EmptyToNull(request.InvoiceReference);
        expense.DocumentType = request.DocumentType;
        var credit = request.DocumentType == "credit_note";
        expense.TotalAmountCents = credit ? CreditAmount(request.TotalAmountCents) : request.TotalAmountCents;
        expense.VatAmountCents = credit ? CreditAmount(request.VatAmountCents) : request.VatAmountCents;
        expense.CategoryCode = request.CategoryCode;
        expense.Notes = EmptyToNull(request.Notes);
        expense.Status = "Recorded";
    }

    private static string? EmptyToNull(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private static string NormalizeSupplier(string supplier) =>
        string.Join(' ', supplier.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static long CreditAmount(long amount) => -Math.Abs(amount);
}

public sealed record WorkspaceResponse(Guid Id, string Name, string? BusinessType, string? VatNumber);
public sealed record ExpenseRecordPage(IEnumerable<ExpenseRecord> Items, Guid? NextBefore);
public sealed record ManualExpenseResult(ManualExpenseOutcome Outcome, Expense? Expense = null);
public enum ManualExpenseOutcome { Created, Existing, NotFound, Conflict, QuotaReached }
public enum ExpenseReviewOutcome { Saved, NotFound, AlreadyRecorded, Processing, ReadOnly }
public sealed record ExpenseFields(DateOnly Date, string? SupplierName, string? SupplierVatNumber,
    string? InvoiceReference, string? DocumentType, long TotalAmountCents, long VatAmountCents, string? CategoryCode, string? Notes);
public sealed record ExpenseRecord(Guid Id, DateOnly Date, string SupplierName, string? SupplierVatNumber,
    string? InvoiceReference, string DocumentType, long TotalAmountCents, long VatAmountCents, string CategoryCode, string? Notes, bool HasProof);
public sealed record ExpenseDuplicateMatch(Guid ExpenseId, string MatchType, string SupplierName, DateOnly Date, long TotalAmountCents);
