using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Companion.Api.Services;
using Companion.Api.Tests.Infrastructure;
using Companion.Data;
using Companion.Data.Models;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Companion.Api.Tests;

[Collection(PostgresCollection.Name)]
public sealed class EntitlementApiTests(PostgresFixture postgres)
{
    [Fact]
    public async Task FreeCsvGetsUpgradeProblemAndCanStillDownloadPdf()
    {
        using var root = new CompanionApiFactory(await postgres.CreateEmptyDatabaseAsync());
        using var factory = WithGoogle(root);
        using var browser = factory.CreateClient();
        var workspace = await SignInAsync(browser);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CompanionDbContext>();
        var profile = await db.Users.SingleAsync();
        profile.TrialStartedAt = DateTimeOffset.UtcNow.AddDays(-30);
        await db.SaveChangesAsync();

        using var csv = await browser.GetAsync($"/api/workspaces/{workspace}/exports/csv");
        Assert.Equal(HttpStatusCode.Forbidden, csv.StatusCode);
        var problem = await csv.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Upgrade to Premium", problem.GetProperty("title").GetString());
        Assert.Equal("premium_export_required", problem.GetProperty("code").GetString());
        Assert.Equal("/subscribe", problem.GetProperty("upgradeUrl").GetString());

        using var docx = await browser.GetAsync($"/api/workspaces/{workspace}/exports/docx");
        Assert.Equal(HttpStatusCode.Forbidden, docx.StatusCode);
        using var pdf = await browser.GetAsync($"/api/workspaces/{workspace}/exports/pdf");
        pdf.EnsureSuccessStatusCode();
        Assert.Equal("application/pdf", pdf.Content.Headers.ContentType?.MediaType);
        Assert.StartsWith("%PDF-", await pdf.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task WorkspaceSharesOneConcurrentQuotaForManualAndReceiptCaptures()
    {
        using var root = new CompanionApiFactory(await postgres.CreateEmptyDatabaseAsync());
        using var factory = WithGoogle(root);
        using var browser = factory.CreateClient();
        var workspace = await SignInAsync(browser);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CompanionDbContext>();
        var owner = await db.Users.SingleAsync();
        owner.TrialStartedAt = null;
        var internalWorkspace = await db.Workspaces.Select(item => item.Id).SingleAsync();
        db.Expenses.AddRange(Enumerable.Range(0, 19).Select(_ => new Expense
        {
            WorkspaceId = internalWorkspace, CreatedAt = DateTimeOffset.UtcNow,
        }));
        await db.SaveChangesAsync();

        var receipt = new { workspaceId = workspace, requestId = Guid.NewGuid() };
        var manual = new
        {
            workspaceId = workspace, requestId = Guid.NewGuid(),
            record = new { date = "2026-12-01", supplierName = "Fixture", documentType = "till_receipt",
                totalAmountCents = 100, vatAmountCents = 0, categoryCode = "1000" },
        };
        var responses = await Task.WhenAll(browser.PostAsJsonAsync("/api/expenses", receipt),
            browser.PostAsJsonAsync("/api/expenses/manual", manual));
        using var first = responses[0];
        using var second = responses[1];
        Assert.Single(responses, status => status.StatusCode == HttpStatusCode.Created);
        using var limited = Assert.Single(responses, status => status.StatusCode == HttpStatusCode.Forbidden);
        var problem = await limited.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("monthly_expense_limit", problem.GetProperty("code").GetString());
        Assert.Equal(20, await db.Expenses.CountAsync());
        using var replay = first.StatusCode == HttpStatusCode.Created
            ? await browser.PostAsJsonAsync("/api/expenses", receipt)
            : await browser.PostAsJsonAsync("/api/expenses/manual", manual);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
    }

    [Fact]
    public async Task MissedRenewalUsesDunningThenMakesOnlyExcessItemsReadOnly()
    {
        using var root = new CompanionApiFactory(await postgres.CreateEmptyDatabaseAsync());
        using var factory = WithGoogle(root);
        using var browser = factory.CreateClient();
        var workspace = await SignInAsync(browser);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CompanionDbContext>();
        var owner = await db.Users.SingleAsync();
        var internalWorkspace = await db.Workspaces.Select(item => item.Id).SingleAsync();
        var now = DateTimeOffset.UtcNow;
        var checkout = new BillingCheckout { Id = Guid.NewGuid(), ProfileId = owner.Id, Plan = "monthly",
            Sandbox = true, AmountCents = 9900, CreatedAt = now.AddMonths(-1), PaidThrough = now.AddDays(-1) };
        db.BillingCheckouts.Add(checkout);
        for (var index = 0; index < 21; index++)
        {
            db.Expenses.Add(new Expense { WorkspaceId = internalWorkspace, CreatedAt = now, Status = "Recorded",
                ExpenseDate = DateOnly.FromDateTime(now.Date), SupplierName = "Export fixture", DocumentType = "till_receipt",
                TotalAmountCents = 100, VatAmountCents = 0, CategoryCode = "1000" });
        }
        await db.SaveChangesAsync();
        var ids = await db.Expenses.OrderBy(item => item.Id).Select(item => item.PublicId).ToListAsync();
        var entitlementUrl = $"/api/workspaces/{workspace}/entitlement";
        var entitlement = await browser.GetFromJsonAsync<JsonElement>(entitlementUrl);
        Assert.Equal("Premium", entitlement.GetProperty("tier").GetString());
        Assert.Equal("Dunning", entitlement.GetProperty("billingState").GetString());
        using var csv = await browser.GetAsync($"/api/workspaces/{workspace}/exports/csv");
        csv.EnsureSuccessStatusCode();
        Assert.Contains("Export fixture", await csv.Content.ReadAsStringAsync());
        using var docx = await browser.GetAsync($"/api/workspaces/{workspace}/exports/docx");
        docx.EnsureSuccessStatusCode();
        using var archive = new ZipArchive(await docx.Content.ReadAsStreamAsync());
        using var document = new StreamReader(archive.GetEntry("word/document.xml")!.Open());
        Assert.Contains("Export fixture", await document.ReadToEndAsync());

        checkout.PaidThrough = now.AddDays(-6);
        await db.SaveChangesAsync();
        entitlement = await browser.GetFromJsonAsync<JsonElement>(entitlementUrl);
        Assert.Equal("Free", entitlement.GetProperty("tier").GetString());
        Assert.Equal("PaymentFailed", entitlement.GetProperty("billingState").GetString());
        using var excess = await browser.PostAsync($"/api/expenses/{ids[^1]}/submit", null);
        Assert.Equal(HttpStatusCode.Forbidden, excess.StatusCode);
        Assert.Equal("expense_read_only", (await excess.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        using var excessRead = await browser.GetAsync($"/api/expenses/{ids[^1]}");
        Assert.Equal(HttpStatusCode.OK, excessRead.StatusCode);
        using var withinCap = await browser.PostAsync($"/api/expenses/{ids[19]}/submit", null);
        Assert.Equal(HttpStatusCode.Conflict, withinCap.StatusCode); // A recorded item reaches the normal capture state checks.
    }

    [Fact]
    public async Task ImageUploadRechecksAccessAfterTheTrialExpiresDuringTheBodyRead()
    {
        var clock = new AdjustableClock();
        using var root = new CompanionApiFactory(await postgres.CreateEmptyDatabaseAsync());
        using var factory = WithGoogle(root, clock);
        using var browser = factory.CreateClient();
        var workspace = await SignInAsync(browser);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CompanionDbContext>();
        var owner = await db.Users.SingleAsync();
        owner.TrialStartedAt = clock.GetUtcNow().AddDays(-14).AddSeconds(5);
        var internalWorkspace = await db.Workspaces.Select(item => item.Id).SingleAsync();
        var expenses = Enumerable.Range(0, 21).Select(_ => new Expense
        {
            WorkspaceId = internalWorkspace, CreatedAt = clock.GetUtcNow(),
        }).ToArray();
        db.Expenses.AddRange(expenses);
        await db.SaveChangesAsync();
        var excess = await db.Expenses.OrderByDescending(item => item.Id).FirstAsync();

        var entitlement = await browser.GetFromJsonAsync<JsonElement>($"/api/workspaces/{workspace}/entitlement");
        Assert.Equal("Trial", entitlement.GetProperty("tier").GetString());

        using var upload = new MultipartFormDataContent();
        var png = Convert.FromHexString("89504E470D0A1A0A0000000D49484452000000010000000108060000001F15C4890000000D49444154789C6360606060000000050001A5F645400000000049454E44AE426082");
        var image = new ByteArrayContent(png);
        image.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        upload.Add(image, "file", "proof.png");
        var bytes = await upload.ReadAsByteArrayAsync();
        using var body = new BodyReadStream(bytes, () => clock.Advance(TimeSpan.FromSeconds(10)));
        var response = await factory.Server.SendAsync(context =>
        {
            context.Request.Method = "POST";
            context.Request.Path = $"/api/expenses/{excess.PublicId}/images";
            context.Request.Headers.Authorization = browser.DefaultRequestHeaders.Authorization!.ToString();
            context.Request.ContentType = upload.Headers.ContentType!.ToString();
            context.Request.ContentLength = bytes.Length;
            context.Request.Body = body;
        });

        Assert.True(body.ReadStarted);
        Assert.Equal(403, response.Response.StatusCode);
        var problem = await JsonSerializer.DeserializeAsync<JsonElement>(response.Response.Body);
        Assert.Equal("expense_read_only", problem.GetProperty("code").GetString());
        Assert.False(await db.ExpenseImages.AnyAsync());
    }

    [Fact]
    public async Task TrialAllowsFiveSeatsIncludingOwnerAndConcurrentAddsCannotExceedIt()
    {
        using var root = new CompanionApiFactory(await postgres.CreateEmptyDatabaseAsync());
        using var factory = WithGoogle(root);
        using var browser = factory.CreateClient();
        var workspace = await SignInAsync(browser);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CompanionDbContext>();
        var members = Enumerable.Range(0, 5).Select(index => new Profile { PublicId = Guid.NewGuid(),
            FullName = $"Member {index}", EmailConfirmed = true }).ToArray();
        db.Users.AddRange(members);
        await db.SaveChangesAsync();

        var entitlement = await browser.GetFromJsonAsync<JsonElement>($"/api/workspaces/{workspace}/entitlement");
        Assert.Equal("Trial", entitlement.GetProperty("tier").GetString());
        var results = await Task.WhenAll(members.Select(member =>
            browser.PutAsync($"/api/workspaces/{workspace}/members/{member.PublicId}", null)));
        try
        {
            Assert.Equal(4, results.Count(result => result.StatusCode == HttpStatusCode.NoContent));
            Assert.Single(results, result => result.StatusCode == HttpStatusCode.Conflict);
            Assert.Equal(5, await db.WorkspaceMemberships.CountAsync());
        }
        finally
        {
            foreach (var response in results) response.Dispose();
        }
    }

    private static Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> WithGoogle(
        CompanionApiFactory root, TimeProvider? clock = null)
        => root.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IGoogleIdTokenValidator>();
            services.AddSingleton<IGoogleIdTokenValidator, IdentityStub>();
            if (clock is not null)
                services.AddSingleton(clock);
        }));

    private static async Task<Guid> SignInAsync(HttpClient browser)
    {
        using var login = await browser.PostAsJsonAsync("/api/auth/google", new { idToken = "fixture", popiaConsent = true });
        login.EnsureSuccessStatusCode();
        var credentials = await login.Content.ReadFromJsonAsync<JsonElement>();
        browser.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", credentials.GetProperty("accessToken").GetString());
        var workspaces = await browser.GetFromJsonAsync<JsonElement>("/api/workspaces");
        return workspaces[0].GetProperty("id").GetGuid();
    }

    private sealed class IdentityStub : IGoogleIdTokenValidator
    {
        public Task<GoogleIdentity?> ValidateAsync(string idToken, CancellationToken cancellationToken = default) =>
            Task.FromResult<GoogleIdentity?>(new("entitlement-fixture", "entitlement@gmail.com", "Entitlement fixture", true));
    }

    private sealed class AdjustableClock : TimeProvider
    {
        private long _utcTicks = DateTimeOffset.UtcNow.UtcTicks;
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _utcTicks), TimeSpan.Zero);
        public void Advance(TimeSpan duration) => Interlocked.Add(ref _utcTicks, duration.Ticks);
    }

    private sealed class BodyReadStream(byte[] body, Action onRead) : MemoryStream(body)
    {
        public bool ReadStarted { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            BeforeRead();
            return base.ReadAsync(buffer, cancellationToken);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            BeforeRead();
            return base.ReadAsync(buffer, offset, count, cancellationToken);
        }

        private void BeforeRead()
        {
            if (ReadStarted)
                return;
            ReadStarted = true;
            onRead();
        }
    }
}
