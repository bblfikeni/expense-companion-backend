using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Companion.Api.Services;
using Companion.Api.Tests.Infrastructure;
using Companion.Data;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Companion.Api.Tests;

[Collection(PostgresCollection.Name)]
public sealed class PayfastApiTests(PostgresFixture postgres)
{
    [Fact]
    public async Task ConfiguredCheckoutAndVerifiedNotification_RecordPaymentOnce()
    {
        const string passphrase = "synthetic sandbox phrase";
        var encryptionKey = RandomNumberGenerator.GetBytes(32);
        var reviewer = Guid.NewGuid();
        var confirmationStub = new ConfirmationStub();
        using var root = new CompanionApiFactory(await postgres.CreateEmptyDatabaseAsync());
        using var factory = root.WithWebHostBuilder(builder =>
        {
            var settings = new Dictionary<string, string>
            {
                ["Enabled"] = "true", ["Sandbox"] = "true", ["MerchantId"] = "10000000",
                ["MerchantKey"] = "synthetic", ["Passphrase"] = passphrase,
                ["TokenEncryptionKey"] = Convert.ToBase64String(encryptionKey),
                ["MonthlyAmountCents"] = "9900", ["AnnualAmountCents"] = "98000",
                ["ReturnUrl"] = "https://web.example.invalid/subscribe",
                ["CancelUrl"] = "https://web.example.invalid/subscribe",
                ["NotifyUrl"] = "https://api.example.invalid/api/billing/payfast/notify",
                ["NotificationNetworks:0"] = "127.0.0.1/32",
                ["ReconcilerProfileIds:0"] = reviewer.ToString(),
            };
            foreach (var (name, value) in settings) builder.UseSetting($"Payfast:{name}", value);
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IGoogleIdTokenValidator>();
                services.AddSingleton<IGoogleIdTokenValidator, IdentityStub>();
                services.AddHttpClient("PayfastConfirmation").ConfigurePrimaryHttpMessageHandler(() => confirmationStub);
            });
        });

        using var browser = factory.CreateClient();
        using var login = await browser.PostAsJsonAsync("/api/auth/google", new { idToken = "local-fixture", popiaConsent = true });
        login.EnsureSuccessStatusCode();
        var credentials = await login.Content.ReadFromJsonAsync<JsonElement>();
        browser.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", credentials.GetProperty("accessToken").GetString());
        using var checkout = await browser.PostAsJsonAsync("/api/billing/payfast/checkout", new { plan = "monthly", amount = 1 });
        checkout.EnsureSuccessStatusCode();
        var response = await checkout.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("https://sandbox.payfast.co.za/eng/process", response.GetProperty("action").GetString());
        var fields = response.GetProperty("fields");
        Assert.Equal("99.00", fields.GetProperty("amount").GetString());
        Assert.Equal("3", fields.GetProperty("frequency").GetString());
        Assert.True(DateOnly.Parse(fields.GetProperty("billing_date").GetString()!) > DateOnly.FromDateTime(DateTime.UtcNow));
        Assert.False(fields.TryGetProperty("passphrase", out _));
        using var resume = await browser.PostAsJsonAsync("/api/billing/payfast/checkout", new { plan = "monthly" });
        resume.EnsureSuccessStatusCode();
        var resumedFields = (await resume.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("fields");
        Assert.Equal(fields.GetProperty("m_payment_id").GetString(), resumedFields.GetProperty("m_payment_id").GetString());
        Assert.Equal(fields.GetProperty("amount").GetString(), resumedFields.GetProperty("amount").GetString());

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CompanionDbContext>();
            var original = await db.BillingCheckouts.SingleAsync();
            original.CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-31);
            await db.SaveChangesAsync();
        }
        var expired = (await browser.GetFromJsonAsync<JsonElement>("/api/billing")).GetProperty("status");
        Assert.True(expired.GetProperty("expired").GetBoolean());
        using var blocked = await browser.PostAsJsonAsync("/api/billing/payfast/checkout", new { plan = "annual" });
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        var reconciliationPath = $"/api/billing/payfast/checkouts/{expired.GetProperty("id").GetGuid()}/reconcile";
        var reconciliation = new { providerReference = "sandbox-case-closed" };
        using var forbidden = await browser.PostAsJsonAsync(reconciliationPath, reconciliation);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CompanionDbContext>();
            var user = await db.Users.SingleAsync();
            user.PublicId = reviewer;
            await db.SaveChangesAsync();
        }
        using var reviewerLogin = await browser.PostAsJsonAsync("/api/auth/google", new { idToken = "local-fixture", popiaConsent = true });
        reviewerLogin.EnsureSuccessStatusCode();
        var reviewerCredentials = await reviewerLogin.Content.ReadFromJsonAsync<JsonElement>();
        browser.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            reviewerCredentials.GetProperty("accessToken").GetString());
        using var reconciled = await browser.PostAsJsonAsync(reconciliationPath, reconciliation);
        Assert.Equal(HttpStatusCode.NoContent, reconciled.StatusCode);
        using var replacement = await browser.PostAsJsonAsync("/api/billing/payfast/checkout", new { plan = "annual" });
        replacement.EnsureSuccessStatusCode();
        var replacementFields = (await replacement.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("fields");
        Assert.NotEqual(fields.GetProperty("m_payment_id").GetString(), replacementFields.GetProperty("m_payment_id").GetString());

        static string Encode(string value) => Uri.EscapeDataString(value).Replace("%20", "+");
        var token = Guid.NewGuid();
        var values = new Dictionary<string, string>
        {
            ["m_payment_id"] = fields.GetProperty("m_payment_id").GetString()!, ["pf_payment_id"] = "sandbox-fixture",
            ["payment_status"] = "COMPLETE", ["amount_gross"] = "99.00", ["merchant_id"] = "10000000",
            ["token"] = token.ToString(),
        };
        var payload = string.Join('&', values.Select(pair => $"{pair.Key}={Encode(pair.Value)}"));
        var digest = Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes($"{payload}&passphrase={Encode(passphrase)}")));

        async Task<int> Notify(string signature, IPAddress source, string unsigned = "")
        {
            var body = Encoding.UTF8.GetBytes($"{(unsigned.Length == 0 ? payload : unsigned)}&signature={signature}");
            using var stream = new MemoryStream(body);
            var context = await factory.Server.SendAsync(request =>
            {
                request.Connection.RemoteIpAddress = source;
                request.Request.Method = "POST";
                request.Request.Path = "/api/billing/payfast/notify";
                request.Request.ContentType = "application/x-www-form-urlencoded";
                request.Request.ContentLength = body.Length;
                request.Request.Body = stream;
            });
            return context.Response.StatusCode;
        }

        Assert.Equal(403, await Notify(digest, IPAddress.Parse("192.0.2.1")));
        Assert.Equal(400, await Notify(new string('0', 32), IPAddress.Loopback));
        var wrongAmount = payload.Replace("99.00", "1.00", StringComparison.Ordinal);
        Assert.Equal(400, await Notify(Sign(wrongAmount), IPAddress.Loopback, wrongAmount));
        Assert.Equal(0, confirmationStub.Attempts);
        Assert.Equal(200, await Notify(digest, IPAddress.Loopback));
        Assert.Equal(2, confirmationStub.Attempts);
        var billing = await browser.GetFromJsonAsync<JsonElement>("/api/billing");
        Assert.True(billing.GetProperty("reconciliationRequired").GetBoolean());
        var status = billing.GetProperty("status");
        var paidThrough = status.GetProperty("paidThrough").GetDateTimeOffset();
        Assert.True(paidThrough > DateTimeOffset.UtcNow);
        Assert.Equal(502, await Notify(digest, IPAddress.Loopback));
        Assert.Equal(3, confirmationStub.Attempts);
        Assert.Equal(200, await Notify(digest, IPAddress.Loopback));
        var replay = (await browser.GetFromJsonAsync<JsonElement>("/api/billing")).GetProperty("status");
        Assert.Equal(paidThrough, replay.GetProperty("paidThrough").GetDateTimeOffset());

        using var paymentScope = factory.Services.CreateScope();
        var paymentDb = paymentScope.ServiceProvider.GetRequiredService<CompanionDbContext>();
        Assert.Single(await paymentDb.BillingPayments.ToListAsync());
        var subscription = await paymentDb.BillingCheckouts.AsNoTracking().SingleAsync(item => item.PaidThrough != null);
        var encrypted = Convert.FromBase64String(subscription.ProtectedSubscriptionToken!);
        var plaintext = new byte[16];
        using (var cipher = new AesGcm(encryptionKey, 16))
            cipher.Decrypt(encrypted.AsSpan(0, 12), encrypted.AsSpan(28), encrypted.AsSpan(12, 16),
                plaintext, subscription.Id.ToByteArray());
        Assert.Equal(token, new Guid(plaintext));

        values.Remove("m_payment_id");
        values["pf_payment_id"] = "sandbox-renewal";
        var renewal = string.Join('&', values.Select(pair => $"{pair.Key}={Encode(pair.Value)}"));
        Assert.Equal(200, await Notify(Sign(renewal), IPAddress.Loopback, renewal));
        Assert.Equal(200, await Notify(Sign(renewal), IPAddress.Loopback, renewal));
        Assert.Equal(2, await paymentDb.BillingPayments.CountAsync());
        Assert.Equal(paidThrough.AddMonths(1), await paymentDb.BillingCheckouts.Where(item => item.Id == subscription.Id)
            .Select(item => item.PaidThrough).SingleAsync());

        var replacementId = replacementFields.GetProperty("m_payment_id").GetString()!;
        var replacementToken = Guid.NewGuid();
        var cancellation = $"m_payment_id={replacementId}&pf_payment_id=cancel-fixture&payment_status=CANCELLED&merchant_id=10000000&token={replacementToken}";
        Assert.Equal(200, await Notify(Sign(cancellation), IPAddress.Loopback, cancellation));
        Assert.Equal(200, await Notify(Sign(cancellation), IPAddress.Loopback, cancellation));
        var cancelled = await paymentDb.BillingCheckouts.AsNoTracking().SingleAsync(item => item.Id == Guid.Parse(replacementId));
        Assert.True(cancelled.Cancelled);
        Assert.NotNull(cancelled.ProtectedSubscriptionToken);
        Assert.Null(cancelled.PaidThrough);

        var delayedPayment = $"pf_payment_id=delayed-fixture&payment_status=COMPLETE&amount_gross=980.00&merchant_id=10000000&token={replacementToken}";
        Assert.Equal(200, await Notify(Sign(delayedPayment), IPAddress.Loopback, delayedPayment));
        Assert.Equal(200, await Notify(Sign(delayedPayment), IPAddress.Loopback, delayedPayment));
        Assert.Equal(3, await paymentDb.BillingPayments.CountAsync());
        cancelled = await paymentDb.BillingCheckouts.AsNoTracking().SingleAsync(item => item.Id == Guid.Parse(replacementId));
        Assert.True(cancelled.Cancelled);
        Assert.NotNull(cancelled.PaidThrough);

        string Sign(string unsigned) =>
            Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes($"{unsigned}&passphrase={Encode(passphrase)}")));
    }

    private sealed class IdentityStub : IGoogleIdTokenValidator
    {
        public Task<GoogleIdentity?> ValidateAsync(string idToken, CancellationToken cancellationToken = default) =>
            Task.FromResult<GoogleIdentity?>(new("billing-fixture", "billing@gmail.com", "Billing test", true));
    }

    private sealed class ConfirmationStub : HttpMessageHandler
    {
        public int Attempts { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("https://sandbox.payfast.co.za/eng/query/validate", request.RequestUri?.AbsoluteUri);
            var status = ++Attempts switch
            {
                1 => HttpStatusCode.ServiceUnavailable,
                3 => HttpStatusCode.BadRequest,
                _ => HttpStatusCode.OK,
            };
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("VALID") });
        }
    }
}
