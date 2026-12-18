using System.Security.Claims;
using Companion.Api.Features.Billing;
using Companion.Data.Repositories;

namespace Companion.Api.Features.Expenses;

internal static class ExpenseExportEndpoints
{
    public static void MapExpenseExportEndpoints(this WebApplication app)
    {
        var exports = app.MapGroup("/api/workspaces/{workspaceId:guid}/exports")
            .RequireAuthorization("images:read");
        exports.MapGet("/pdf", Handler(ExpenseExportFormat.Pdf));
        exports.MapGet("/csv", Handler(ExpenseExportFormat.Csv))
            .WithMetadata(new RequiresEntitlement(EntitlementAction.ExportPremium));
        exports.MapGet("/docx", Handler(ExpenseExportFormat.Docx))
            .WithMetadata(new RequiresEntitlement(EntitlementAction.ExportPremium));
    }

    private static Delegate Handler(ExpenseExportFormat format) => async (
        Guid workspaceId, DateOnly? from, DateOnly? through, bool? hasProof, HttpContext context,
        WorkspaceExpenseRepository repository, CancellationToken ct) =>
    {
        if (from > through)
            return Results.Problem(statusCode: 400, title: "The export start date must be on or before the end date.");
        if (!Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var profile))
            return Results.Unauthorized();

        var rows = await repository.ExportExpensesAsync(profile, workspaceId, from, through, hasProof, ct);
        if (rows is null)
            return Results.NotFound();

        context.Response.Headers.CacheControl = "no-store";
        return ExpenseExportFile.Create(rows, format);
    };
}
