using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Companion.Data;
using Companion.Data.Repositories;
using Microsoft.AspNetCore.Http.Features;
using Polly;

namespace Companion.Api.Features.Billing;

internal static class PayfastEndpoints
{
    internal const string ConfirmationClient = "PayfastConfirmation";

    public static void MapPayfastEndpoints(this WebApplication app, PayfastOptions options)
    {
        var group = app.MapGroup("/api/billing");
        group.MapGet("", async (ClaimsPrincipal user, PayfastRepository repository, EntitlementOptions entitlements,
            TimeProvider clock, CancellationToken ct) =>
        {
            var profileId = ProfileId(user);
            var now = clock.GetUtcNow();
            var (checkout, reconciliationRequired) = await repository.GetStatusAsync(profileId, options.Sandbox, now, ct);
            var status = checkout is null ? null : new
            {
                checkout.Id, checkout.Plan, checkout.PaidThrough, checkout.Cancelled, checkout.AmountCents,
                expired = checkout.PaidThrough is null && checkout.CreatedAt.AddMinutes(options.CheckoutTtlMinutes) <= now,
                state = EntitlementRepository.State(checkout.PaidThrough, checkout.Cancelled, now, entitlements.DunningDays).ToString(),
                dunningUntil = checkout.Cancelled ? null : checkout.PaidThrough?.AddDays(entitlements.DunningDays),
            };
            return Results.Ok(new { options.Enabled, options.Sandbox, options.MonthlyAmountCents, options.AnnualAmountCents, status, reconciliationRequired });
        }).RequireAuthorization();

        group.MapPost("/payfast/checkout", async (CheckoutRequest request, ClaimsPrincipal user, PayfastRepository repository,
            TimeProvider clock, CancellationToken ct) =>
        {
            if (!options.Enabled) return Results.Problem(statusCode: 503, title: "Checkout is unavailable.");
            var configuredAmount = request.Plan switch { "monthly" => options.MonthlyAmountCents, "annual" => options.AnnualAmountCents, _ => 0 };
            if (configuredAmount == 0) return Results.Problem(statusCode: 400, title: "Choose a valid subscription plan.");
            var publicId = ProfileId(user);
            var result = await repository.StartCheckoutAsync(publicId, request.Plan!, configuredAmount, options.Sandbox,
                options.CheckoutTtlMinutes, clock, ct);
            if (result.Outcome != CheckoutStartOutcome.Available)
            {
                return result.Outcome switch
                {
                    CheckoutStartOutcome.Forbidden => Results.Forbid(),
                    CheckoutStartOutcome.NeedsReconciliation => Results.Problem(statusCode: 409, title: "A late payment needs reconciliation before another checkout can start."),
                    CheckoutStartOutcome.AlreadyCovered => Results.Problem(statusCode: 409, title: "Your current subscription already covers this billing period."),
                    CheckoutStartOutcome.ManageSubscription => Results.Problem(statusCode: 409, title: "Manage your current subscription before starting another checkout."),
                    CheckoutStartOutcome.Expired => Results.Problem(statusCode: 409, title: "This checkout has expired and needs reconciliation before it can be replaced."),
                    _ => Results.Problem(statusCode: 409, title: "A different checkout is pending. Complete or cancel it first."),
                };
            }

            var existing = result.Checkout!;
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
        }).RequireAuthorization();

        group.MapPost("/payfast/checkouts/{id:guid}/reconcile", async (Guid id, ReconciliationRequest request,
            ClaimsPrincipal user, PayfastRepository repository, TimeProvider clock, CancellationToken ct) =>
        {
            var reviewer = ProfileId(user);
            if (!options.ReconcilerProfileIds.Contains(reviewer)) return Results.StatusCode(403);
            var reference = request.ProviderReference?.Trim();
            if (string.IsNullOrEmpty(reference) || reference.Length > 128)
                return Results.Problem(statusCode: 400, title: "Supply the provider reference confirming the expired checkout is closed and unpaid.");

            var result = await repository.ReconcileAsync(id, reviewer, reference, options.Sandbox, options.CheckoutTtlMinutes, clock, ct);
            return result switch
            {
                CheckoutReconciliationOutcome.NotFound => Results.NotFound(),
                CheckoutReconciliationOutcome.Conflict => Results.Problem(statusCode: 409, title: "Only expired, unpaid checkouts can be closed by reconciliation."),
                _ => Results.NoContent(),
            };
        }).RequireAuthorization();

        group.MapPost("/payfast/notify", async (HttpContext context, PayfastRepository repository,
            IHttpClientFactory clients, ILoggerFactory loggerFactory, TimeProvider clock, CancellationToken ct) =>
        {
            if (!options.Enabled) return Results.NotFound();
            if (!options.IsNotificationSource(context.Connection.RemoteIpAddress)) return Results.StatusCode(403);
            if (context.Request.ContentLength > 16_384) return Results.StatusCode(413);
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
                size.MaxRequestBodySize = 16_384;
            if (!string.Equals(context.Request.GetTypedHeaders().ContentType?.MediaType.Value,
                "application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase)) return Results.BadRequest();

            IFormCollection form;
            try
            {
                form = await context.Request.ReadFormAsync(ct);
            }
            catch (InvalidDataException)
            {
                return Results.BadRequest();
            }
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
            var token = form["token"].ToString();
            var digest = Guid.TryParse(token, out var subscription) && subscription != Guid.Empty
                ? Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(subscription.ToString("N")))) : null;
            if (token.Length != 0 && digest is null)
                return Results.BadRequest();
            if (status == "COMPLETE" && (paymentId.Length is < 1 or > 64 || digest is null))
                return Results.BadRequest();
            var merchantId = form["m_payment_id"].ToString();
            Guid? checkoutId = Guid.TryParseExact(merchantId, "N", out var id) ? id : null;
            if (checkoutId is null && (merchantId.Length != 0 || digest is null))
                return Results.BadRequest();
            var original = await repository.FindCheckoutAsync(options.Sandbox, checkoutId, digest, ct);
            if (original is null || (status == "COMPLETE" &&
                (!decimal.TryParse(form["amount_gross"].ToString(), NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture, out var gross) || gross != original.AmountCents / 100m)))
                return Results.BadRequest();

            using var client = clients.CreateClient(ConfirmationClient);
            using var content = new StringContent(canonical, Encoding.UTF8, "application/x-www-form-urlencoded");
            try
            {
                using var confirmation = await client.PostAsync(options.Host + "/eng/query/validate", content, ct);
                if (!confirmation.IsSuccessStatusCode)
                {
                    loggerFactory.CreateLogger(typeof(PayfastEndpoints)).LogWarning(
                        "Payfast confirmation returned HTTP {StatusCode}.", (int)confirmation.StatusCode);
                    return Results.Problem(statusCode: 502, title: "Could not confirm the payment with Payfast.");
                }
                if ((await confirmation.Content.ReadAsStringAsync(ct)).Trim() != "VALID") return Results.BadRequest();
            }
            catch (Exception exception) when (!ct.IsCancellationRequested &&
                exception is (HttpRequestException or ExecutionRejectedException or OperationCanceledException))
            {
                loggerFactory.CreateLogger(typeof(PayfastEndpoints)).LogWarning(
                    "Payfast confirmation failed with {FailureType}.", exception.GetType().Name);
                return Results.Problem(statusCode: 502, title: "Could not confirm the payment with Payfast.");
            }

            var protectedToken = digest is not null
                ? PayfastTokenProtection.Protect(subscription, original.Id, options.TokenEncryptionKey)
                : null;
            var handled = await repository.ApplyNotificationAsync(original.Id, original.ProfileId, options.Sandbox,
                status, paymentId, digest, protectedToken, clock, ct);
            return handled ? Results.Ok() : Results.BadRequest();
        });
    }

    private static Guid ProfileId(ClaimsPrincipal user) => Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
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
