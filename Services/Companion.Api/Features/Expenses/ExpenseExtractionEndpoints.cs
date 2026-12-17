using System.Security.Claims;
using Companion.Data.Repositories;

namespace Companion.Api.Features.Expenses;

public static class ExpenseExtractionEndpoints
{
    public static void MapExpenseExtractionEndpoints(this WebApplication app)
    {
        app.MapGet("/api/expenses/{expenseId:guid}/extraction", async (
            Guid expenseId, ClaimsPrincipal user, ExpenseExtractionReadRepository repository, CancellationToken ct) =>
        {
            if (!Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var profileId))
                return Results.Unauthorized();

            var result = await repository.FindAsync(profileId, expenseId, ct);
            return result is null ? Results.Problem(statusCode: 404, title: "Expense not found") : Results.Ok(result);
        })
        .WithName("GetExpenseExtraction")
        .RequireAuthorization("images:read")
        .Produces<ExpenseExtractionResponse>()
        .Produces(401).Produces(403).ProducesProblem(404);
    }
}
