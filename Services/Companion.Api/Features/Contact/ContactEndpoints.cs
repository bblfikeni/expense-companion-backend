using System.Diagnostics;
using System.Net;
using System.Net.Mail;
using System.Text.Json;
using Companion.Core.Contact;
using Companion.Data.Models;
using Companion.Data.Repositories;
using Companion.Events;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Companion.Api.Features.Contact;

internal static class ContactEndpoints
{
    internal const string RateLimitPolicy = "contact";
    private static readonly object OriginalPeerKey = new();

    internal static Task CaptureOriginalPeerAsync(HttpContext context, RequestDelegate next)
    {
        context.Items[OriginalPeerKey] = context.Connection.RemoteIpAddress;
        return next(context);
    }

    internal static Task RequireForwardedClientAsync(HttpContext context, RequestDelegate next)
    {
        if (context.GetEndpoint()?.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName != RateLimitPolicy)
            return next(context);

        if (context.Items[OriginalPeerKey] is IPAddress peer && context.Connection.RemoteIpAddress is { } client &&
            !peer.MapToIPv6().Equals(client.MapToIPv6()))
            return next(context);

        return Results.Problem(statusCode: 503, title: "The contact form is temporarily unavailable.").ExecuteAsync(context);
    }

    public static void MapContactEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/contact", SubmitAsync)
            .AllowAnonymous()
            .RequireRateLimiting(RateLimitPolicy)
            .WithMetadata(new RequestSizeLimitAttribute(32 * 1024))
            .WithTags("Contact");
    }

    private static async Task<IResult> SubmitAsync(ContactRequest request, ContactDelivery delivery,
        OutboxRepository outbox, TimeProvider clock, HttpContext context, CancellationToken cancellationToken)
    {
        if (delivery.Recipient is null)
            return Results.Problem(statusCode: 503, title: "The contact form is temporarily unavailable.");

        var name = request.Name?.Trim() ?? string.Empty;
        var email = request.Email?.Trim() ?? string.Empty;
        var message = request.Message?.Trim() ?? string.Empty;
        var errors = new Dictionary<string, string[]>();
        if (name.Length is 0 or > 100 || name.Any(char.IsControl))
            errors["name"] = ["Enter a name of 1 to 100 characters."];
        if (email.Length > 254 || !MailAddress.TryCreate(email, out var address) || address.Address != email)
            errors["email"] = ["Enter a valid email address."];
        if (message.Length is 0 or > 4000)
            errors["message"] = ["Enter a message of 1 to 4,000 characters."];
        if (request.SubmissionId == Guid.Empty)
            errors["submissionId"] = ["Provide a valid submission ID."];
        if (errors.Count > 0)
            return Results.ValidationProblem(errors);

        var eventId = request.SubmissionId ?? Guid.NewGuid();
        var now = clock.GetUtcNow();
        var correlationId = Activity.Current?.TraceId.ToString() ?? context.TraceIdentifier;
        var submission = new ContactMessageSubmittedEvent(eventId, now, correlationId,
            delivery.Protect(eventId, new ContactMessage(name, email, message)));
        await outbox.EnqueueOnceAsync(new OutboxMessage
        {
            Type = nameof(ContactMessageSubmittedEvent),
            EventId = eventId,
            Payload = JsonSerializer.Serialize(submission, JsonSerializerOptions.Web),
            CorrelationId = correlationId,
            CreatedAt = now,
        }, cancellationToken);
        return Results.Accepted(value: new { reference = eventId });
    }

    private sealed record ContactRequest(string? Name, string? Email, string? Message, Guid? SubmissionId);
}
