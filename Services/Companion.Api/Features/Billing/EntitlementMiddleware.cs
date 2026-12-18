using System.Security.Claims;
using Companion.Data.Repositories;

namespace Companion.Api.Features.Billing;

internal enum EntitlementAction { EditExpense, ExportPremium, AddMember }
internal sealed record RequiresEntitlement(EntitlementAction Action);

internal sealed class EntitlementMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context, EntitlementRepository repository)
    {
        var requirement = context.GetEndpoint()?.Metadata.GetMetadata<RequiresEntitlement>();
        if (requirement is null)
        {
            await next(context);
            return;
        }

        if (!Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var profile))
        {
            await Results.Unauthorized().ExecuteAsync(context);
            return;
        }

        if (requirement.Action == EntitlementAction.EditExpense)
        {
            var canEdit = Guid.TryParse(context.Request.RouteValues["expenseId"]?.ToString(), out var expense)
                ? await repository.CanEditAsync(profile, expense, context.RequestAborted)
                : null;
            if (canEdit == false)
            {
                await ReadOnlyExpense().ExecuteAsync(context);
                return;
            }

            // Keep the endpoint's existing response for a missing or inaccessible expense.
            await next(context);
            return;
        }

        var plan = Guid.TryParse(context.Request.RouteValues["workspaceId"]?.ToString(), out var workspace)
            ? await repository.FindAsync(profile, workspace, context.RequestAborted)
            : null;
        if (plan is null)
            await Results.NotFound().ExecuteAsync(context);
        else if (plan.HasPremiumFeatures)
            await next(context);
        else if (requirement.Action == EntitlementAction.AddMember)
            await Upgrade("premium_members_required", "Upgrade to Premium to add workspace members.").ExecuteAsync(context);
        else
            await Upgrade("premium_export_required", "Upgrade to Premium to export CSV or DOCX. PDF is available on Free.").ExecuteAsync(context);
    }

    internal static IResult Upgrade(string code, string detail)
        => Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Upgrade to Premium", detail: detail,
            extensions: new Dictionary<string, object?> { ["code"] = code, ["upgradeUrl"] = "/subscribe" });

    internal static IResult ExpenseLimit()
        => Upgrade("monthly_expense_limit", $"Free allows {WorkspaceEntitlement.FreeExpenseLimit} expenses per workspace each month. Upgrade to Premium for unlimited expenses.");

    internal static IResult ReadOnlyExpense()
        => Upgrade("expense_read_only",
            "This expense is read-only on Free because it exceeds the monthly cap. Upgrade to Premium to edit it.");
}
