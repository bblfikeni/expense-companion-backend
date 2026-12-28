using System.Security.Claims;
using Companion.Api.Features.Billing;
using Companion.Data.Repositories;

namespace Companion.Api.Features.Expenses;

internal static class WorkspaceExpenseEndpoints
{
    private static readonly string[] BusinessTypes = ["Sole Proprietor", "PTY Ltd", "CC", "Partnership"];
    private static readonly string[] DocumentTypes = ["tax_invoice", "till_receipt", "pro_forma", "credit_note", "other"];
    private const long MaximumAmountCents = 999_999_999_999;

    public static void MapWorkspaceExpenseEndpoints(this WebApplication app)
    {
        var workspaces = app.MapGroup("/api/workspaces").RequireAuthorization();
        workspaces.MapGet("", async (ClaimsPrincipal user, WorkspaceExpenseRepository repository, CancellationToken ct) =>
            Results.Ok(await repository.ListWorkspacesAsync(ProfileId(user), ct)));

        workspaces.MapGet("/{workspaceId:guid}/entitlement", async (Guid workspaceId, ClaimsPrincipal user,
            EntitlementRepository repository, CancellationToken ct) =>
        {
            var plan = await repository.FindAsync(ProfileId(user), workspaceId, ct);
            return plan is null ? Results.NotFound() : Results.Ok(new
            {
                tier = plan.Tier.ToString(),
                plan.TrialEndsAt,
                billingState = plan.BillingState?.ToString(),
                monthlyExpenseLimit = plan.HasPremiumFeatures ? (int?)null : WorkspaceEntitlement.FreeExpenseLimit,
                memberLimit = plan.HasPremiumFeatures ? WorkspaceEntitlement.PremiumMemberLimit : 1,
                exportFormats = plan.HasPremiumFeatures ? new[] { "pdf", "csv", "docx" } : ["pdf"],
            });
        });
        workspaces.MapPut("/{workspaceId:guid}/members/{profileId:guid}", async (Guid workspaceId, Guid profileId,
            ClaimsPrincipal user, EntitlementRepository repository, CancellationToken ct) =>
        {
            var result = await repository.AddMemberAsync(ProfileId(user), workspaceId, profileId, ct);
            return result switch
            {
                MembershipChange.NotFound => Results.NotFound(),
                MembershipChange.UpgradeRequired => EntitlementMiddleware.Upgrade("premium_members_required", "Upgrade to Premium to add workspace members."),
                MembershipChange.SeatLimit => Results.Problem(statusCode: 409, title: "This workspace already has five members."),
                _ => Results.NoContent(),
            };
        }).WithMetadata(new RequiresEntitlement(EntitlementAction.AddMember));
        workspaces.MapDelete("/{workspaceId:guid}/members/{profileId:guid}", async (Guid workspaceId, Guid profileId,
            ClaimsPrincipal user, EntitlementRepository repository, CancellationToken ct) =>
            await repository.RemoveMemberAsync(ProfileId(user), workspaceId, profileId, ct)
                ? Results.NoContent() : Results.NotFound());

        workspaces.MapPut("/{workspaceId:guid}", async (Guid workspaceId, WorkspaceUpdate request,
            ClaimsPrincipal user, WorkspaceExpenseRepository repository, CancellationToken ct) =>
        {
            var name = request.Name?.Trim() ?? "";
            var vat = EmptyToNull(request.VatNumber);
            if (name.Length is < 1 or > 255 || !BusinessTypes.Contains(request.BusinessType) || !ValidVat(vat))
                return Results.Problem(statusCode: 400, title: "Enter a valid business name, type and VAT number.");
            var updated = await repository.UpdateWorkspaceAsync(ProfileId(user), workspaceId, name, request.BusinessType, vat, ct);
            return updated == 0 ? Results.NotFound() : Results.Ok(new WorkspaceResponse(workspaceId, name, request.BusinessType, vat));
        });

        var ledger = app.MapGroup("/api/expenses");
        ledger.MapGet("", List).RequireAuthorization("images:read");
        ledger.MapGet("/{expenseId:guid}", Get).RequireAuthorization("images:read");
        ledger.MapPost("/duplicate-check", CheckDuplicates).RequireAuthorization("images:read");
        ledger.MapPost("/manual", CreateManual).RequireAuthorization("images:write");
        ledger.MapPut("/{expenseId:guid}/review", Review).RequireAuthorization("images:write")
            .WithMetadata(new RequiresEntitlement(EntitlementAction.EditExpense));
    }

    private static async Task<IResult> List(Guid workspaceId, Guid? before, ClaimsPrincipal user,
        WorkspaceExpenseRepository repository, CancellationToken ct)
    {
        var page = await repository.ListExpensesAsync(ProfileId(user), workspaceId, before, ct);
        return page is null ? Results.NotFound() : Results.Ok(page);
    }

    private static async Task<IResult> Get(Guid expenseId, ClaimsPrincipal user, WorkspaceExpenseRepository repository, CancellationToken ct)
    {
        var record = await repository.FindExpenseAsync(ProfileId(user), expenseId, ct);
        return record is null ? Results.NotFound() : Results.Ok(record);
    }

    private static async Task<IResult> CheckDuplicates(ExpenseDuplicateCheckRequest request, HttpContext context,
        WorkspaceExpenseRepository repository, CancellationToken ct)
    {
        var hashes = request.ImageHashes ?? [];
        if (!IsValidDuplicateCheck(request, hashes))
            return Results.Problem(statusCode: 400, title: "Enter valid expense details or image hashes.");

        var matches = await repository.FindDuplicatesAsync(ProfileId(context.User), request.WorkspaceId,
            request.CurrentExpenseId, request.Date, request.SupplierName, request.TotalAmountCents,
            hashes.Select(hash => hash!.ToLowerInvariant()).Distinct().ToArray(), ct);
        if (matches is null) return Results.NotFound();

        context.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new { matches });
    }

    private static bool IsValidDuplicateCheck(ExpenseDuplicateCheckRequest request, string?[] hashes)
    {
        if (request.WorkspaceId == Guid.Empty || request.CurrentExpenseId == Guid.Empty)
            return false;
        if (request.WorkspaceId is null && request.CurrentExpenseId is null)
            return false;

        var hasDetails = request.Date.HasValue || request.TotalAmountCents.HasValue || request.SupplierName is not null;
        if (!hasDetails && request.CurrentExpenseId is null && hashes.Length == 0)
            return false;
        if (hasDetails && !HasValidDuplicateDetails(request))
            return false;

        return hashes.Length <= PostgresImageStore.MaxImages &&
            hashes.All(hash => hash is { Length: 64 } && hash.All(Uri.IsHexDigit));
    }

    private static bool HasValidDuplicateDetails(ExpenseDuplicateCheckRequest request)
    {
        var hasDate = request.Date is { } date && date != DateOnly.MinValue;
        var hasSupplier = request.SupplierName?.Trim().Length is > 0 and <= 255;
        var hasTotal = request.TotalAmountCents is
            >= -MaximumAmountCents and <= MaximumAmountCents and not 0;
        return hasDate && hasSupplier && hasTotal;
    }

    private static async Task<IResult> CreateManual(ManualExpenseRequest request, ClaimsPrincipal user, WorkspaceExpenseRepository repository, CancellationToken ct)
    {
        if (request.RequestId == Guid.Empty || !Valid(request.Record)) return InvalidExpense();
        var result = await repository.CreateManualAsync(ProfileId(user), request.WorkspaceId, request.RequestId, request.Record!, ct);
        return result.Outcome switch
        {
            ManualExpenseOutcome.NotFound => Results.NotFound(),
            ManualExpenseOutcome.Conflict => Results.Problem(statusCode: 409, title: "This request ID was already used for a different expense submission."),
            ManualExpenseOutcome.Existing => Results.Ok(new ExpenseCaptureResponse(result.Expense!.PublicId, result.Expense.Status)),
            ManualExpenseOutcome.QuotaReached => EntitlementMiddleware.ExpenseLimit(),
            _ => Results.Created($"/api/expenses/{result.Expense!.PublicId}", new ExpenseCaptureResponse(result.Expense.PublicId, result.Expense.Status)),
        };
    }

    private static async Task<IResult> Review(Guid expenseId, ExpenseFields request, ClaimsPrincipal user, WorkspaceExpenseRepository repository, CancellationToken ct)
    {
        if (!Valid(request)) return InvalidExpense();
        var result = await repository.ReviewAsync(ProfileId(user), expenseId, request, ct);
        return result switch
        {
            ExpenseReviewOutcome.NotFound => Results.NotFound(),
            ExpenseReviewOutcome.AlreadyRecorded => Results.Problem(statusCode: 409, title: "This expense has already been recorded. Open the saved expense to see its details."),
            ExpenseReviewOutcome.Processing => Results.Problem(statusCode: 409, title: "The receipt is still being processed."),
            ExpenseReviewOutcome.ReadOnly => EntitlementMiddleware.ReadOnlyExpense(),
            _ => Results.NoContent(),
        };
    }

    private static Guid ProfileId(ClaimsPrincipal user) => Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
    private static string? EmptyToNull(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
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

internal sealed record WorkspaceUpdate(string? Name, string? BusinessType, string? VatNumber);
internal sealed record ManualExpenseRequest(Guid WorkspaceId, Guid RequestId, ExpenseFields? Record);
internal sealed record ExpenseDuplicateCheckRequest(Guid? WorkspaceId, Guid? CurrentExpenseId, DateOnly? Date,
    string? SupplierName, long? TotalAmountCents, string?[]? ImageHashes);
