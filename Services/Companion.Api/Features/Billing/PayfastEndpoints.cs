using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Companion.Data;
using Companion.Data.Models;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;

namespace Companion.Api.Features.Billing;

internal static class PayfastEndpoints
{
    internal const string ConfirmationClient = "PayfastConfirmation";

    public static void MapPayfastEndpoints(this WebApplication app, PayfastOptions options)
    {
        var group = app.MapGroup("/api/billing");
        group.MapGet("", async (ClaimsPrincipal user, CompanionDbContext db, TimeProvider clock, CancellationToken ct) =>
        {
            var profileId = ProfileId(user);
            var now = clock.GetUtcNow();
            var query = db.BillingCheckouts.AsNoTracking().Where(item => item.Profile.PublicId == profileId && item.Sandbox == options.Sandbox);
            var current = query.Where(item => item.ReconciledAt == null || item.PaidThrough != null);
            var checkout = await current.OrderByDescending(item => item.PaidThrough != null && item.PaidThrough > now)
                .ThenByDescending(item => item.CreatedAt)
                .Select(item => new { item.Id, item.Plan, item.PaidThrough, item.Cancelled, item.AmountCents, item.CreatedAt })
                .FirstOrDefaultAsync(ct);
            var status = checkout is null ? null : new
            {
                checkout.Id, checkout.Plan, checkout.PaidThrough, checkout.Cancelled, checkout.AmountCents,
                expired = checkout.PaidThrough is null && checkout.CreatedAt.AddMinutes(options.CheckoutTtlMinutes) <= now,
            };
            var reconciliationRequired = await query.AnyAsync(item => item.ReconciledAt != null && item.PaidThrough != null && !item.Cancelled, ct);
            return Results.Ok(new { options.Enabled, options.Sandbox, options.MonthlyAmountCents, options.AnnualAmountCents, status, reconciliationRequired });
        }).RequireAuthorization();

        group.MapPost("/payfast/checkout", async (CheckoutRequest request, ClaimsPrincipal user, CompanionDbContext db,
            TimeProvider clock, CancellationToken ct) =>
        {
            if (!options.Enabled) return Results.Problem(statusCode: 503, title: "Checkout is unavailable.");
            var configuredAmount = request.Plan switch { "monthly" => options.MonthlyAmountCents, "annual" => options.AnnualAmountCents, _ => 0 };
            if (configuredAmount == 0) return Results.Problem(statusCode: 400, title: "Choose a valid subscription plan.");
            var publicId = ProfileId(user);
            return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                var profile = await db.Users.Where(item => item.PublicId == publicId)
                    .Select(item => new { item.Id, item.EmailConfirmed }).SingleOrDefaultAsync(ct);
                if (profile is not { EmailConfirmed: true }) return Results.Forbid();
                await LockProfile(db, profile.Id, ct);
                var now = clock.GetUtcNow();
                var checkouts = db.BillingCheckouts.Where(item => item.ProfileId == profile.Id && item.Sandbox == options.Sandbox);
                if (await checkouts.AnyAsync(item => item.ReconciledAt != null && item.PaidThrough != null && !item.Cancelled, ct))
                    return Results.Problem(statusCode: 409, title: "A late payment needs reconciliation before another checkout can start.");
                if (await checkouts.AnyAsync(item => item.PaidThrough > now, ct))
                    return Results.Problem(statusCode: 409, title: "Your current subscription already covers this billing period.");
                var existing = await checkouts.Where(item => !item.Cancelled && item.ReconciledAt == null)
                    .OrderByDescending(item => item.CreatedAt).FirstOrDefaultAsync(ct);
                if (existing?.PaidThrough is not null)
                    return Results.Problem(statusCode: 409, title: "Manage your current subscription before starting another checkout.");
                if (existing is not null && existing.CreatedAt.AddMinutes(options.CheckoutTtlMinutes) <= now)
                    return Results.Problem(statusCode: 409, title: "This checkout has expired and needs reconciliation before it can be replaced.");
                if (existing is not null && existing.Plan != request.Plan)
                    return Results.Problem(statusCode: 409, title: "A different checkout is pending. Complete or cancel it first.");
                if (existing is null)
                {
                    existing = new BillingCheckout { Id = Guid.NewGuid(), ProfileId = profile.Id,
                        Plan = request.Plan!, AmountCents = configuredAmount, Sandbox = options.Sandbox, CreatedAt = now };
                    db.BillingCheckouts.Add(existing);
                    await db.SaveChangesAsync(ct);
                }
                await tx.CommitAsync(ct);

                var price = (existing.AmountCents / 100m).ToString("0.00", CultureInfo.InvariantCulture);
                var nextBillingDate = TimeZoneInfo.ConvertTime(existing.CreatedAt, TimeZoneInfo.FindSystemTimeZoneById("Africa/Johannesburg"))
                    .AddMonths(existing.Plan == "monthly" ? 1 : 12);
                var fields = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["merchant_id"] = options.MerchantId,
                    ["merchant_key"] = options.MerchantKey,
                    ["return_url"] = options.ReturnUrl,
                    ["cancel_url"] = options.CancelUrl,
                    ["notify_url"] = options.NotifyUrl,
                    ["m_payment_id"] = existing.Id.ToString("N"),
                    ["amount"] = price,
                    ["item_name"] = existing.Plan == "monthly" ? "Companion Monthly" : "Companion Annual",
                    ["subscription_type"] = "1",
                    ["billing_date"] = nextBillingDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    ["recurring_amount"] = price,
                    ["frequency"] = existing.Plan == "monthly" ? "3" : "6",
                    ["cycles"] = "0",
                };
                fields.Add("signature", Sign(EncodeFields(fields, trim: true), options.Passphrase));
                return Results.Ok(new { action = options.Host + "/eng/process", fields });
            });
        }).RequireAuthorization();

        group.MapPost("/payfast/checkouts/{id:guid}/reconcile", async (Guid id, ReconciliationRequest request,
            ClaimsPrincipal user, CompanionDbContext db, TimeProvider clock, CancellationToken ct) =>
        {
            var reviewer = ProfileId(user);
            if (!options.ReconcilerProfileIds.Contains(reviewer)) return Results.StatusCode(403);
            var reference = request.ProviderReference?.Trim();
            if (string.IsNullOrEmpty(reference) || reference.Length > 128)
                return Results.Problem(statusCode: 400, title: "Supply the provider reference confirming the expired checkout is closed and unpaid.");

            return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                var profile = await db.BillingCheckouts.Where(item => item.Id == id && item.Sandbox == options.Sandbox)
                    .Select(item => (int?)item.ProfileId).SingleOrDefaultAsync(ct);
                if (profile is null) return Results.NotFound();
                await LockProfile(db, profile.Value, ct);
                var checkout = await db.BillingCheckouts.SingleAsync(item => item.Id == id, ct);
                var now = clock.GetUtcNow();
                if (checkout.PaidThrough is not null || checkout.CreatedAt.AddMinutes(options.CheckoutTtlMinutes) > now)
                    return Results.Problem(statusCode: 409, title: "Only expired, unpaid checkouts can be closed by reconciliation.");
                if (checkout.ReconciledAt is null && !checkout.Cancelled)
                {
                    checkout.ReconciledAt = now;
                    checkout.ReconciledBy = reviewer;
                    checkout.ReconciliationReference = reference;
                    await db.SaveChangesAsync(ct);
                }
                await tx.CommitAsync(ct);
                return Results.NoContent();
            });
        }).RequireAuthorization();

        group.MapPost("/payfast/notify", async (HttpContext context, CompanionDbContext db,
            IHttpClientFactory clients, TimeProvider clock, CancellationToken ct) =>
        {
            if (!options.Enabled) return Results.NotFound();
            if (!options.IsNotificationSource(context.Connection.RemoteIpAddress)) return Results.StatusCode(403);
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
                size.MaxRequestBodySize = 16_384;
            if (!string.Equals(context.Request.GetTypedHeaders().ContentType?.MediaType.Value,
                "application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase)) return Results.BadRequest();

            var form = await context.Request.ReadFormAsync(ct);
            if (form.Any(pair => pair.Value.Count != 1) || !form.TryGetValue("signature", out var signature))
                return Results.BadRequest();
            var canonical = EncodeFields(form.Where(pair => pair.Key != "signature")
                .Select(pair => KeyValuePair.Create(pair.Key, pair.Value.ToString())), trim: false);
            if (signature.ToString().Length != 32 || !CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(signature.ToString()), Encoding.ASCII.GetBytes(Sign(canonical, options.Passphrase))))
                return Results.BadRequest();
            if (form["merchant_id"] != options.MerchantId)
                return Results.BadRequest();
            var status = form["payment_status"].ToString();
            if (status is not ("COMPLETE" or "CANCELLED")) return Results.Ok();
            var paymentId = form["pf_payment_id"].ToString();
            var digest = Guid.TryParse(form["token"].ToString(), out var subscription)
                ? Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(subscription.ToString("N")))) : null;
            if (status == "COMPLETE" && (paymentId.Length is < 1 or > 64 || digest is null))
                return Results.BadRequest();
            var checkouts = db.BillingCheckouts.AsNoTracking().Where(item => item.Sandbox == options.Sandbox);
            var merchantId = form["m_payment_id"].ToString();
            if (Guid.TryParseExact(merchantId, "N", out var id))
                checkouts = checkouts.Where(item => item.Id == id);
            else if (merchantId.Length == 0 && digest is not null)
                checkouts = checkouts.Where(item => item.SubscriptionDigest == digest);
            else return Results.BadRequest();
            var original = await checkouts.SingleOrDefaultAsync(ct);
            if (original is null || (status == "COMPLETE" &&
                (!decimal.TryParse(form["amount_gross"].ToString(), NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture, out var gross) || gross * 100m != original.AmountCents)))
                return Results.BadRequest();

            using var client = clients.CreateClient(ConfirmationClient);
            using var content = new StringContent(canonical, Encoding.UTF8, "application/x-www-form-urlencoded");
            var confirmation = await client.PostAsync(options.Host + "/eng/query/validate", content, ct);
            using (confirmation)
            {
                if (!confirmation.IsSuccessStatusCode) return Results.StatusCode(502);
                if ((await confirmation.Content.ReadAsStringAsync(ct)).Trim() != "VALID") return Results.BadRequest();
            }

            return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                await LockProfile(db, original.ProfileId, ct);
                var checkout = await db.BillingCheckouts.SingleAsync(item => item.Id == original.Id, ct);
                if (checkout.SubscriptionDigest is not null && checkout.SubscriptionDigest != digest) return Results.BadRequest();
                if (status == "CANCELLED") checkout.Cancelled = true;
                else if (!await db.BillingPayments.AnyAsync(item => item.Sandbox == options.Sandbox && item.ProviderPaymentId == paymentId, ct))
                {
                    var now = clock.GetUtcNow();
                    var starts = checkout.PaidThrough is { } paid && paid > now ? paid : now;
                    checkout.PaidThrough = starts.AddMonths(checkout.Plan == "monthly" ? 1 : 12);
                    checkout.SubscriptionDigest = digest;
                    db.BillingPayments.Add(new BillingPayment { Sandbox = options.Sandbox,
                        ProviderPaymentId = paymentId, CheckoutId = checkout.Id, ConfirmedAt = now });
                }
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                return Results.Ok();
            });
        });
    }

    private static Guid ProfileId(ClaimsPrincipal user) => Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
    private static Task<int> LockProfile(CompanionDbContext db, int profileId, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(617520332, {profileId})", ct);

    private static string Encode(string value) => Uri.EscapeDataString(value).Replace("%20", "+").Replace("~", "%7E");
    internal static string EncodeFields(IEnumerable<KeyValuePair<string, string>> fields, bool trim) =>
        string.Join('&', fields.Where(field => !trim || !string.IsNullOrWhiteSpace(field.Value))
            .Select(field => $"{field.Key}={Encode(trim ? field.Value.Trim() : field.Value)}"));

    // Payfast's hosted form protocol specifies MD5 with a merchant passphrase.
    internal static string Sign(string canonical, string passphrase) =>
        Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes($"{canonical}&passphrase={Encode(passphrase.Trim())}")));

    private sealed record CheckoutRequest(string? Plan);
    private sealed record ReconciliationRequest(string? ProviderReference);
}
