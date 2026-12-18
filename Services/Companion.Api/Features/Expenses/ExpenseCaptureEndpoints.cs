using System.Diagnostics;
using System.Security.Claims;
using System.Text.Json;
using Companion.Api.Features.Billing;
using Companion.Data.Repositories;
using Companion.Data.Models;
using Companion.Events;

namespace Companion.Api.Features.Expenses;

public static class ExpenseCaptureEndpoints
{
    public static void MapExpenseCaptureEndpoints(this WebApplication app)
    {
        app.MapPost("/api/expenses", async (
            InitializeExpenseCaptureRequest request, ClaimsPrincipal user, ExpenseCaptureRepository repository, CancellationToken ct) =>
                await Initialize(request, user, repository, ct))
            .WithName("InitializeExpenseCapture")
            .RequireAuthorization("images:write")
            .Produces<ExpenseCaptureResponse>(201)
            .Produces<ExpenseCaptureResponse>(200)
            .ProducesProblem(400)
            .Produces(401).Produces(403).ProducesProblem(409).ProducesProblem(410);

        app.MapPost("/api/expenses/{expenseId:guid}/submit", async (
            Guid expenseId, HttpContext context, ExpenseCaptureRepository repository, TimeProvider clock, CancellationToken ct) =>
                await Submit(expenseId, context, repository, clock, ct))
            .WithName("SubmitExpenseCapture")
            .RequireAuthorization("images:write")
            .WithMetadata(new RequiresEntitlement(EntitlementAction.EditExpense))
            .Produces<ExpenseCaptureResponse>(202)
            .Produces<ExpenseCaptureResponse>(200)
            .Produces(401).Produces(403).ProducesProblem(404).ProducesProblem(409).ProducesProblem(410);
    }

    private static async Task<IResult> Initialize(
        InitializeExpenseCaptureRequest request, ClaimsPrincipal user, ExpenseCaptureRepository repository, CancellationToken ct)
    {
        if (!Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var profileId))
            return Results.Unauthorized();
        if (request.RequestId == Guid.Empty)
            return Results.Problem(statusCode: 400, title: "A capture request ID is required.");

        var result = await repository.InitializeAsync(profileId, request.RequestId, request.WorkspaceId, ct);
        return result.Outcome switch
        {
            CaptureInitializationOutcome.WorkspaceUnavailable => Results.Problem(statusCode: 409, title: "Select a workspace you can access to start a receipt."),
            CaptureInitializationOutcome.RequestUnavailable => Results.Problem(statusCode: 409, title: "This capture request ID is unavailable."),
            CaptureInitializationOutcome.Existing => Results.Ok(new ExpenseCaptureResponse(result.Expense!.PublicId, result.Expense.Status)),
            CaptureInitializationOutcome.QuotaReached => EntitlementMiddleware.ExpenseLimit(),
            CaptureInitializationOutcome.Expired => ExpiredDraft(),
            _ => Results.Created($"/api/expenses/{result.Expense!.PublicId}", new ExpenseCaptureResponse(result.Expense.PublicId, result.Expense.Status)),
        };
    }

    private static async Task<IResult> Submit(
        Guid expenseId, HttpContext context, ExpenseCaptureRepository repository, TimeProvider clock, CancellationToken ct)
    {
        if (!Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var profileId))
            return Results.Unauthorized();

        var result = await repository.SubmitAsync(profileId, expenseId, publicId =>
        {
            var occurredAt = clock.GetUtcNow();
            var eventId = Guid.NewGuid();
            var correlationId = Activity.Current?.TraceId.ToString() ?? context.TraceIdentifier;
            var message = new ReceiptUploadedEvent
            {
                ExpensePublicId = publicId,
                CorrelationId = correlationId,
                RequestedAt = occurredAt,
                EventId = eventId,
                OccurredAtUtc = occurredAt,
            };
            return new OutboxMessage
            {
                Type = nameof(ReceiptUploadedEvent),
                Payload = JsonSerializer.Serialize(message, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                CorrelationId = correlationId,
                CreatedAt = occurredAt,
            };
        }, ct);

        return result switch
        {
            CaptureSubmissionOutcome.NotFound => Results.Problem(statusCode: 404, title: "Expense not found"),
            CaptureSubmissionOutcome.Empty => Results.Problem(statusCode: 409, title: "Add at least one image before submitting."),
            CaptureSubmissionOutcome.InvalidStatus => Results.Problem(statusCode: 409, title: "This expense cannot be submitted."),
            CaptureSubmissionOutcome.ReadOnly => EntitlementMiddleware.ReadOnlyExpense(),
            CaptureSubmissionOutcome.Expired => ExpiredDraft(),
            CaptureSubmissionOutcome.AlreadyRecorded => Results.Ok(new ExpenseCaptureResponse(expenseId, "Recorded")),
            _ => Results.Accepted($"/api/expenses/{expenseId}", new ExpenseCaptureResponse(expenseId, "Processing")),
        };
    }

    internal static IResult ExpiredDraft()
        => Results.Problem(statusCode: 410, title: "This receipt draft expired.",
            detail: "Start a new capture and upload the receipt again.",
            extensions: new Dictionary<string, object?> { ["code"] = "receipt_draft_expired" });
}
