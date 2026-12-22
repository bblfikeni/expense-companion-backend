using Companion.Api.Dtos;
using Companion.Api.Features.Auth;
using Companion.Api.Features.Images;
using Companion.Api.Services;
using Companion.Core.Interfaces;
using Companion.Data;
using Companion.Data.Models;
using Companion.Messaging;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;

namespace Companion.Api.Features.Admin;

internal static class AdminEndpoints
{
    internal const string AdminPolicy = "platform-admin";

    public static void MapAdminEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var adminGroup = endpoints.MapGroup("/api/admin")
            .RequireAuthorization(AdminPolicy)
            .WithTags("Admin");

        // GET: /api/admin/users - Paged, filtered user list
        adminGroup.MapGet("/users", async (
            string? search,
            int? page,
            int? pageSize,
            CompanionDbContext db,
            CancellationToken ct) =>
        {
            int pageNumber = page ?? 1;
            int pageSizeValue = pageSize ?? 20;
            var query = db.Profiles.AsNoTracking().Where(p => p.IsAnonymized == false).AsQueryable();

            if (!string.IsNullOrWhiteSpace(search))
            {
                query = query.Where(p =>
                    p.FullName.Contains(search) ||
                    (p.Email ?? string.Empty).Contains(search) ||
                    (p.PhoneNumber ?? string.Empty).Contains(search));
            }

            var totalCount = await query.CountAsync(ct);
            var users = await query
                .OrderBy(p => p.FullName)
                .Skip((pageNumber - 1) * pageSizeValue)
                .Take(pageSizeValue)
                .Select(p => new UserSummaryResponse(p.PublicId, p.FullName!, p.Email!, p.IsAnonymized ? "suspended" : "active"))
                .ToListAsync(ct);

            return new UserPageResponse(users, totalCount, pageNumber, pageSizeValue);
        })
        .WithName("GetAdminUsers")
        .Produces<UserPageResponse>()
        .Produces(401)
        .Produces(403);

        // GET: /api/admin/expenses - Paged, filtered expense list
        adminGroup.MapGet("/expenses", async (
            string? status,
            int? workspaceId,
            int? page,
            int? pageSize,
            CompanionDbContext db,
            CancellationToken ct) =>
        {
            int pageNumber = page ?? 1;
            int pageSizeValue = pageSize ?? 20;
            var query = db.Expenses.AsNoTracking().Where(e => e.Status != Expense.ExpiredDraftStatus).AsQueryable();

            if (!string.IsNullOrWhiteSpace(status))
            {
                query = query.Where(e => e.Status == status);
            }

            if (workspaceId.HasValue)
            {
                query = query.Where(e => e.WorkspaceId == workspaceId.Value);
            }

            var totalCount = await query.CountAsync(ct);
            var expenses = await query
                .OrderByDescending(e => e.CreatedAt)
                .Skip((pageNumber - 1) * pageSizeValue)
                .Take(pageSizeValue)
                .Select(e => new ExpenseSummaryResponse(
                    e.PublicId,
                    e.WorkspaceId,
                    e.Status,
                    e.TotalAmountCents.GetValueOrDefault(0),
                    e.CreatedAt))
                .ToListAsync(ct);

            return new ExpensePageResponse(expenses, totalCount, pageNumber, pageSizeValue);
        })
        .WithName("GetAdminExpenses")
        .Produces<ExpensePageResponse>()
        .Produces(401)
        .Produces(403);

        // GET: /api/admin/images - Paged image metadata only
        adminGroup.MapGet("/images", async (
            Guid? before,
            int? limit,
            Guid? workspaceId,
            IAuthenticationService auth,
            IImageStore store,
            ClaimsPrincipal user,
            CompanionDbContext db,
            CancellationToken ct) =>
        {
            var pageSize = limit ?? 20;
            if (pageSize < 1 || pageSize > 50)
                return Results.Problem(statusCode: 400, title: "Image page size must be between 1 and 50.");

            if (!Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var profileId))
                return Results.Unauthorized();

            var result = await store.ListUploadedAsync(profileId, before, pageSize + 1, ct, workspaceId);
            if (result.Status != ImageStoreStatus.Success) return Results.Problem(statusCode: 500, title: "Image store error");

            var images = result.Value!;
            var items = images.Take(pageSize)
                .Select(item => new UploadedImageResponse(item.ExpenseId, ImageResponse.From(item.Image))).ToArray();
            Guid? nextBefore = images.Count > pageSize ? images[pageSize - 1].Image.ImageId : null;

            return Results.Ok(new UploadedImagePage(items, nextBefore));
        })
        .WithName("GetAdminImages")
        .Produces<UploadedImagePage>()
        .Produces(401)
        .Produces(403);

        // POST: /api/admin/users/{publicId:guid}/password-reset
        adminGroup.MapPost("/users/{publicId:guid}/password-reset", async (
            Guid publicId,
            IAuthenticationService auth,
            CompanionDbContext db,
            ClaimsPrincipal user,
            CancellationToken ct) =>
        {
            var profile = await db.Profiles.FirstOrDefaultAsync(p => p.PublicId == publicId, ct);
            if (profile is null) return Results.Problem(statusCode: 404, title: "User not found");

            var result = await auth.ForgotPasswordAsync(profile.Email!, ct);
            if (result.Success)
            {
                await db.AuditLogs.AddAsync(new AuditLog
                {
                    Actor = user.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown",
                    Target = publicId.ToString(),
                    Action = "password_reset_requested",
                    CreatedAt = DateTimeOffset.UtcNow
                }, ct);
                await db.SaveChangesAsync(ct);
            }

            return Results.Accepted("", new { email = profile.Email, success = result.Success });
        })
        .WithName("PostAdminPasswordReset")
        .Produces<ForgotPasswordResponse>()
        .Produces(401)
        .Produces(403)
        .Produces(404);

        // POST: /api/admin/users/{publicId:guid}/resend-verification
        adminGroup.MapPost("/users/{publicId:guid}/resend-verification", async (
            Guid publicId,
            IAuthenticationService auth,
            CompanionDbContext db,
            ClaimsPrincipal user,
            CancellationToken ct) =>
        {
            var profile = await db.Profiles.FirstOrDefaultAsync(p => p.PublicId == publicId, ct);
            if (profile is null) return Results.Problem(statusCode: 404, title: "User not found");

            await auth.ResendVerificationAsync(profile.Email!, ct);

            await db.AuditLogs.AddAsync(new AuditLog
            {
                Actor = user.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown",
                Target = publicId.ToString(),
                Action = "verification_resent",
                CreatedAt = DateTimeOffset.UtcNow
            }, ct);
            await db.SaveChangesAsync(ct);

            return Results.Ok(new { email = profile.Email, success = true });
        })
        .WithName("PostAdminResendVerification")
        .Produces<ResendVerificationResponse>()
        .Produces(401)
        .Produces(403)
        .Produces(404);

        // POST: /api/admin/users/{publicId:guid}/suspend
        adminGroup.MapPost("/users/{publicId:guid}/suspend", async (
            Guid publicId,
            CompanionDbContext db,
            ClaimsPrincipal user,
            CancellationToken ct) =>
        {
            var profile = await db.Profiles.FirstOrDefaultAsync(p => p.PublicId == publicId, ct);
            if (profile is null) return Results.Problem(statusCode: 404, title: "User not found");

            profile.IsAnonymized = true;
            await db.SaveChangesAsync(ct);

            await db.AuditLogs.AddAsync(new AuditLog
            {
                Actor = user.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown",
                Target = publicId.ToString(),
                Action = "user_suspended",
                CreatedAt = DateTimeOffset.UtcNow
            }, ct);
            await db.SaveChangesAsync(ct);

            return Results.Ok(new { publicId = profile.PublicId, status = "suspended" });
        })
        .WithName("PostAdminSuspend")
        .Produces<ProfileResponse>()
        .Produces(401)
        .Produces(403)
        .Produces(404);

        // POST: /api/admin/users/{publicId:guid}/reactivate
        adminGroup.MapPost("/users/{publicId:guid}/reactivate", async (
            Guid publicId,
            CompanionDbContext db,
            ClaimsPrincipal user,
            CancellationToken ct) =>
        {
            var profile = await db.Profiles.FirstOrDefaultAsync(p => p.PublicId == publicId, ct);
            if (profile is null) return Results.Problem(statusCode: 404, title: "User not found");

            profile.IsAnonymized = false;
            await db.SaveChangesAsync(ct);

            await db.AuditLogs.AddAsync(new AuditLog
            {
                Actor = user.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown",
                Target = publicId.ToString(),
                Action = "user_reactivated",
                CreatedAt = DateTimeOffset.UtcNow
            }, ct);
            await db.SaveChangesAsync(ct);

            return Results.Ok(new { publicId = profile.PublicId, status = "active" });
        })
        .WithName("PostAdminReactivate")
        .Produces<ProfileResponse>()
        .Produces(401)
        .Produces(403)
        .Produces(404);

        // POST: /api/admin/users/{publicId:guid}/revoke-sessions
        adminGroup.MapPost("/users/{publicId:guid}/revoke-sessions", async (
            Guid publicId,
            IAuthenticationService auth,
            CompanionDbContext db,
            ClaimsPrincipal user,
            CancellationToken ct) =>
        {
            var profile = await db.Profiles.FirstOrDefaultAsync(p => p.PublicId == publicId, ct);
            if (profile is null) return Results.Problem(statusCode: 404, title: "User not found");

            var sessions = await db.RefreshTokens.Where(r => r.ProfileId == profile.Id && !r.Consumed).ToListAsync(ct);
            foreach (var session in sessions)
            {
                session.Consumed = true;
                session.ConsumedAt = DateTimeOffset.UtcNow;
            }
            await db.SaveChangesAsync(ct);

            await db.AuditLogs.AddAsync(new AuditLog
            {
                Actor = user.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown",
                Target = publicId.ToString(),
                Action = "sessions_revoked",
                CreatedAt = DateTimeOffset.UtcNow
            }, ct);
            await db.SaveChangesAsync(ct);

            return Results.Ok(new { sessionsRevoked = sessions.Count });
        })
        .WithName("PostAdminRevokeSessions")
        .Produces<RevokeSessionsResponse>()
        .Produces(401)
        .Produces(403)
        .Produces(404);

        // POST: /api/admin/messages - Send message through existing outbox path
        adminGroup.MapPost("/messages", async (
            MessageLogRequest request,
            ICompanionMessageBus messageBus,
            CompanionDbContext db,
            ClaimsPrincipal user,
            CancellationToken ct) =>
        {
            var outboxMessage = new OutboxMessage
            {
                Type = request.Type,
                Payload = System.Text.Json.JsonSerializer.Serialize(new { channel = request.Channel, recipient = request.Recipient, status = request.Status }),
                CreatedAt = DateTimeOffset.UtcNow
            };

            db.OutboxMessages.Add(outboxMessage);
            await db.SaveChangesAsync(ct);

            await messageBus.PublishAsync(outboxMessage, ct);

            await db.AuditLogs.AddAsync(new AuditLog
            {
                Actor = user.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown",
                Target = $"message:{request.Type}",
                Action = "message_sent",
                CreatedAt = DateTimeOffset.UtcNow
            }, ct);
            await db.SaveChangesAsync(ct);

            return Results.Ok(new { messageId = outboxMessage.Id, type = request.Type });
        })
        .WithName("PostAdminMessage")
        .Accepts<MessageLogRequest>("application/json")
        .Produces<OutboxMessageResponse>()
        .Produces(401)
        .Produces(403);
    }
}

public sealed record UserPageResponse(
    IReadOnlyList<UserSummaryResponse> Items,
    int TotalCount,
    int Page,
    int PageSize);

public sealed record UserSummaryResponse(
    Guid PublicId,
    string FullName,
    string Email,
    string Status);

public sealed record ExpensePageResponse(
    IReadOnlyList<ExpenseSummaryResponse> Items,
    int TotalCount,
    int Page,
    int PageSize);

public sealed record ExpenseSummaryResponse(
    Guid PublicId,
    int WorkspaceId,
    string Status,
    long TotalAmountCents,
    DateTimeOffset CreatedAt);

public sealed record MessageLogRequest(
    string Type,
    string Channel,
    string Recipient,
    string Status);

public sealed record OutboxMessageResponse(
    int Id,
    string Type,
    DateTimeOffset CreatedAt);

public sealed record ForgotPasswordResponse(
    string Email,
    bool Success);

public sealed record ResendVerificationResponse(
    string Email,
    bool Success);

public sealed record RevokeSessionsResponse(
    int SessionsRevoked);

public sealed record ProfileResponse(
    Guid PublicId,
    string Status);