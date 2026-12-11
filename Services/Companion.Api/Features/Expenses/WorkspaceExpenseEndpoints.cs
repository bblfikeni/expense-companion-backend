using System.Security.Claims;
using Companion.Data;
using Companion.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Companion.Api.Features.Expenses;

internal static class WorkspaceExpenseEndpoints
{
    private static readonly string[] BusinessTypes = ["Sole Proprietor", "PTY Ltd", "CC", "Partnership"];
    private static readonly string[] DocumentTypes = ["tax_invoice", "till_receipt", "pro_forma", "credit_note", "other"];
    private const long MaximumAmountCents = 999_999_999_999;

    public static void MapWorkspaceExpenseEndpoints(this WebApplication app)
    {
        var workspaces = app.MapGroup("/api/workspaces").RequireAuthorization();
        workspaces.MapGet("", async (ClaimsPrincipal user, CompanionDbContext db, CancellationToken ct) =>
            Results.Ok(await Memberships(db, ProfileId(user)).OrderBy(member => member.Workspace.Name)
                .Select(member => new WorkspaceResponse(member.Workspace.PublicId, member.Workspace.Name,
                    member.Workspace.BusinessType, member.Workspace.VatNumber)).ToListAsync(ct)));

        workspaces.MapPut("/{workspaceId:guid}", async (Guid workspaceId, WorkspaceUpdate request,
            ClaimsPrincipal user, CompanionDbContext db, CancellationToken ct) =>
        {
            var name = request.Name?.Trim() ?? "";
            var vat = EmptyToNull(request.VatNumber);
            if (name.Length is < 1 or > 255 || !BusinessTypes.Contains(request.BusinessType) || !ValidVat(vat))
                return Results.Problem(statusCode: 400, title: "Enter a valid business name, type and VAT number.");
            var updated = await Memberships(db, ProfileId(user))
                .Where(member => member.Workspace.PublicId == workspaceId).Select(member => member.Workspace)
                .ExecuteUpdateAsync(setters => setters.SetProperty(workspace => workspace.Name, name)
                    .SetProperty(workspace => workspace.BusinessType, request.BusinessType)
                    .SetProperty(workspace => workspace.VatNumber, vat), ct);
            return updated == 0 ? Results.NotFound() : Results.Ok(new WorkspaceResponse(workspaceId, name, request.BusinessType, vat));
        });

        var ledger = app.MapGroup("/api/expenses");
        ledger.MapGet("", List).RequireAuthorization("images:read");
        ledger.MapGet("/{expenseId:guid}", Get).RequireAuthorization("images:read");
        ledger.MapPost("/manual", CreateManual).RequireAuthorization("images:write");
        ledger.MapPut("/{expenseId:guid}/review", Review).RequireAuthorization("images:write");
    }

    private static async Task<IResult> List(Guid workspaceId, Guid? before, ClaimsPrincipal user,
        CompanionDbContext db, CancellationToken ct)
    {
        var profile = ProfileId(user);
        if (!await Memberships(db, profile).AnyAsync(member => member.Workspace.PublicId == workspaceId, ct))
            return Results.NotFound();
        var records = Records(db, profile).Where(expense => expense.Workspace.PublicId == workspaceId && expense.Status == "Recorded");
        if (before is { } cursor)
        {
            var cursorId = await records.Where(expense => expense.PublicId == cursor).Select(expense => (int?)expense.Id).SingleOrDefaultAsync(ct);
            if (cursorId is null) return Results.NotFound();
            records = records.Where(expense => expense.Id < cursorId);
        }
        const int pageSize = 100;
        var rows = await Project(records.OrderByDescending(expense => expense.Id).Take(pageSize + 1), db).ToListAsync(ct);
        return Results.Ok(new { items = rows.Take(pageSize), nextBefore = rows.Count > pageSize ? rows[pageSize - 1].Id : (Guid?)null });
    }

    private static async Task<IResult> Get(Guid expenseId, ClaimsPrincipal user, CompanionDbContext db, CancellationToken ct)
    {
        var record = await Project(Records(db, ProfileId(user)).Where(expense => expense.PublicId == expenseId && expense.Status == "Recorded"), db)
            .SingleOrDefaultAsync(ct);
        return record is null ? Results.NotFound() : Results.Ok(record);
    }

    private static async Task<IResult> CreateManual(ManualExpenseRequest request, ClaimsPrincipal user, CompanionDbContext db, CancellationToken ct)
    {
        if (request.RequestId == Guid.Empty || !Valid(request.Record)) return InvalidExpense();
        var record = request.Record!;
        var profile = ProfileId(user);
        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT pg_advisory_xact_lock(hashtextextended({request.RequestId.ToString()}, 0))", ct);
            var workspace = await Memberships(db, profile).Where(member => member.Workspace.PublicId == request.WorkspaceId)
                .Select(member => (int?)member.WorkspaceId).SingleOrDefaultAsync(ct);
            if (workspace is null) return Results.NotFound();
            var existing = await db.Expenses.SingleOrDefaultAsync(expense => expense.CaptureRequestId == request.RequestId, ct);
            if (existing is not null)
            {
                return existing.WorkspaceId == workspace && existing.Status == "Recorded" && MatchesFields(existing, record)
                    ? Results.Ok(new ExpenseCaptureResponse(existing.PublicId, existing.Status))
                    : Results.Problem(statusCode: 409, title: "This request ID was already used for a different expense submission.");
            }
            var expense = new Expense { WorkspaceId = workspace.Value, CaptureRequestId = request.RequestId };
            SaveFields(expense, record);
            db.Expenses.Add(expense);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return Results.Created($"/api/expenses/{expense.PublicId}", new ExpenseCaptureResponse(expense.PublicId, expense.Status));
        });
    }

    private static async Task<IResult> Review(Guid expenseId, ExpenseFields request, ClaimsPrincipal user, CompanionDbContext db, CancellationToken ct)
    {
        if (!Valid(request)) return InvalidExpense();
        var profile = ProfileId(user);
        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var expense = await db.Expenses.FromSqlInterpolated($"""
                SELECT e.* FROM expenses e
                JOIN workspace_memberships m ON m.workspace_id = e.workspace_id
                JOIN profiles p ON p.id = m.profile_id
                WHERE e.public_id = {expenseId} AND p.public_id = {profile}
                FOR UPDATE OF e FOR SHARE OF m
                """).SingleOrDefaultAsync(ct);
            if (expense is null) return Results.NotFound();
            if (expense.Status == "Recorded")
                return MatchesFields(expense, request) ? Results.NoContent() :
                    Results.Problem(statusCode: 409, title: "This expense has already been recorded. Open the saved expense to see its details.");

            if (expense.Status != "Processing" ||
                !await db.ExpenseExtractions.AnyAsync(item => item.ExpenseId == expense.Id &&
                    (item.Status == ExpenseExtractionStatus.NeedsReview || item.Status == ExpenseExtractionStatus.Failed), ct))
                return Results.Problem(statusCode: 409, title: "The receipt is still being processed.");

            SaveFields(expense, request);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return Results.NoContent();
        });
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

    private static IQueryable<ExpenseRecord> Project(IQueryable<Expense> expenses, CompanionDbContext db) =>
        expenses.Select(expense => new ExpenseRecord(expense.PublicId, expense.ExpenseDate!.Value,
            expense.SupplierName!, expense.SupplierVatNumber, expense.InvoiceReference, expense.DocumentType!,
            expense.TotalAmountCents!.Value, expense.VatAmountCents!.Value, expense.CategoryCode!, expense.Notes,
            db.ExpenseImages.Any(image => image.ExpenseId == expense.Id)));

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

    private static Guid ProfileId(ClaimsPrincipal user) => Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
    private static string? EmptyToNull(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private static long CreditAmount(long amount) => -Math.Abs(amount);
    private static bool ValidVat(string? value) => value is null || value.Length == 10 && value[0] == '4' && value.All(char.IsAsciiDigit);
    private static bool Valid(ExpenseFields? request) => request is not null && request.Date != default &&
        request.SupplierName?.Trim().Length is > 0 and <= 255 && ValidVat(EmptyToNull(request.SupplierVatNumber)) &&
        (request.InvoiceReference?.Length ?? 0) <= 255 && (request.Notes?.Length ?? 0) <= 4000 &&
        DocumentTypes.Contains(request.DocumentType) && request.CategoryCode is { Length: 4 } category && category.All(char.IsAsciiDigit) &&
        ValidAmounts(request);

    private static bool ValidAmounts(ExpenseFields request)
    {
        var total = request.TotalAmountCents;
        var vat = request.VatAmountCents;
        if (request.DocumentType != "credit_note")
            return total is > 0 and <= MaximumAmountCents && vat >= 0 && vat <= total;
        if (total is 0 or < -MaximumAmountCents or > MaximumAmountCents) return false;
        var magnitude = Math.Abs(total);
        return vat >= -magnitude && vat <= magnitude;
    }
    private static IResult InvalidExpense() => Results.Problem(statusCode: 400, title: "Enter valid expense details and amounts.");
}

internal sealed record WorkspaceResponse(Guid Id, string Name, string? BusinessType, string? VatNumber);
internal sealed record WorkspaceUpdate(string? Name, string? BusinessType, string? VatNumber);
internal sealed record ExpenseFields(DateOnly Date, string? SupplierName, string? SupplierVatNumber,
    string? InvoiceReference, string? DocumentType, long TotalAmountCents, long VatAmountCents, string? CategoryCode, string? Notes);
internal sealed record ManualExpenseRequest(Guid WorkspaceId, Guid RequestId, ExpenseFields? Record);
internal sealed record ExpenseRecord(Guid Id, DateOnly Date, string SupplierName, string? SupplierVatNumber,
    string? InvoiceReference, string DocumentType, long TotalAmountCents, long VatAmountCents, string CategoryCode, string? Notes, bool HasProof);
