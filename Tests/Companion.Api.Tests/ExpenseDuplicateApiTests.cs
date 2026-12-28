using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Companion.Api.Options;
using Companion.Api.Tests.Infrastructure;
using Companion.Core.Interfaces;
using Companion.Data;
using Companion.Data.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;

namespace Companion.Api.Tests;

[Collection(PostgresCollection.Name)]
public sealed class ExpenseDuplicateApiTests(PostgresFixture postgres) : IAsyncLifetime
{
    private const string CheckPath = "/api/expenses/duplicate-check";
    private static readonly DateOnly Date = new(2026, 12, 10);
    private static readonly byte[] Proof = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jEYkAAAAASUVORK5CYII=");
    private readonly Workspace _workspace = new() { Name = "Caller workspace" };
    private readonly Workspace _otherWorkspace = new() { Name = "Separate workspace" };
    private readonly Profile _caller = NewProfile("caller");
    private readonly Profile _other = NewProfile("other");
    private CompanionApiFactory _factory = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _factory = new CompanionApiFactory(await postgres.CreateEmptyDatabaseAsync());
        _client = _factory.CreateClient();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CompanionDbContext>();
        db.AddRange(new WorkspaceMembership { Workspace = _workspace, Profile = _caller },
            new WorkspaceMembership { Workspace = _otherWorkspace, Profile = _other });
        await db.SaveChangesAsync();
        Authenticate(_caller);
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task SameDetailsIgnoresCaseAndExtraWhitespace()
    {
        var expense = await AddExpenseAsync(_workspace, "  Résumé\u00a0\t  Market  ");
        using var response = await _client.PostAsJsonAsync(CheckPath,
            new { workspaceId = _workspace.PublicId, date = Date, supplierName = " résumé MARKET ", totalAmountCents = 11500 });
        var match = Assert.Single(await ReadMatchesAsync(response));

        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.Equal(expense.PublicId, match.GetProperty("expenseId").GetGuid());
        Assert.Equal("SAME_DETAILS", match.GetProperty("matchType").GetString());
        Assert.Equal(expense.SupplierName, match.GetProperty("supplierName").GetString());
        Assert.Equal(Date, match.GetProperty("date").Deserialize<DateOnly>());
        Assert.Equal(11500, match.GetProperty("totalAmountCents").GetInt64());
        Assert.Equal(5, match.EnumerateObject().Count());
    }

    [Fact]
    public async Task SameFileUsesStoredBytesForReviewAndProposedUpload()
    {
        var saved = await AddExpenseAsync(_workspace, "Saved supplier");
        var current = await AddExpenseAsync(_workspace, "Different supplier", "None");
        var hash = await AddProofAsync(saved, _caller);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Proof)), hash);
        Assert.Equal(hash, await AddProofAsync(current, _caller));

        var review = Assert.Single(await CheckAsync(new { currentExpenseId = current.PublicId }));
        var manual = Assert.Single(await CheckAsync(new { workspaceId = _workspace.PublicId, imageHashes = new[] { hash.ToUpperInvariant() } }));
        foreach (var match in new[] { review, manual })
        {
            Assert.Equal(saved.PublicId, match.GetProperty("expenseId").GetGuid());
            Assert.Equal("SAME_FILE", match.GetProperty("matchType").GetString());
        }
    }

    [Fact]
    public async Task NoMatchForDifferentAmountDateSupplierOrFile()
    {
        await AddProofAsync(await AddExpenseAsync(_workspace, "Market"), _caller);
        var differentHash = Convert.ToHexStringLower(SHA256.HashData([.. Proof, 0]));
        foreach (var (supplier, date, total) in new[]
        {
            ("Market", Date, 11501), ("Market", Date.AddDays(1), 11500), ("Markets", Date, 11500), ("Market", Date, -11500),
        })
        {
            Assert.Empty(await CheckAsync(new
            {
                workspaceId = _workspace.PublicId, supplierName = supplier, date, totalAmountCents = total,
                imageHashes = new[] { differentHash },
            }));
        }
    }

    [Fact]
    public async Task ExcludesCurrentRecordForBothMatchTypes()
    {
        var saved = await AddExpenseAsync(_workspace, "Market");
        var hash = await AddProofAsync(saved, _caller);
        Assert.Empty(await CheckAsync(new
        {
            currentExpenseId = saved.PublicId, supplierName = "Market", date = Date, totalAmountCents = 11500,
            imageHashes = new[] { hash },
        }));
    }

    [Fact]
    public async Task ExcludesDraftProcessingAndExpiredCandidates()
    {
        var draft = await AddExpenseAsync(_workspace, "Market", "None");
        var hash = await AddProofAsync(draft, _caller);
        await AddExpenseAsync(_workspace, "Market", "Processing");
        await AddExpenseAsync(_workspace, "Market", Expense.ExpiredDraftStatus);
        Assert.Empty(await CheckAsync(new
        {
            workspaceId = _workspace.PublicId, supplierName = "Market", date = Date, totalAmountCents = 11500,
            imageHashes = new[] { hash },
        }));
    }

    [Fact]
    public async Task ScopesMatchesAndCurrentExpenseToTheAuthorizedWorkspace()
    {
        var saved = await AddExpenseAsync(_otherWorkspace, "Market");
        var hash = await AddProofAsync(saved, _other);
        var proposal = new
        {
            workspaceId = _workspace.PublicId, supplierName = "Market", date = Date, totalAmountCents = 11500,
            imageHashes = new[] { hash },
        };
        Assert.Empty(await CheckAsync(proposal));
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostAsJsonAsync(CheckPath,
            proposal with { workspaceId = _otherWorkspace.PublicId })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostAsJsonAsync(CheckPath,
            new { currentExpenseId = saved.PublicId })).StatusCode);

        Authenticate(_other);
        Assert.Single(await CheckAsync(proposal with { workspaceId = _otherWorkspace.PublicId }));
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostAsJsonAsync(CheckPath, proposal)).StatusCode);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CompanionDbContext>();
        db.Add(new WorkspaceMembership { WorkspaceId = _workspace.Id, ProfileId = _other.Id });
        await db.SaveChangesAsync();
        Assert.Empty(await CheckAsync(proposal));
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostAsJsonAsync(CheckPath,
            new { workspaceId = _workspace.PublicId, currentExpenseId = saved.PublicId })).StatusCode);
    }

    [Fact]
    public async Task ManualSaveAndReceiptConfirmStillSucceedWithAMatch()
    {
        var existing = await AddExpenseAsync(_workspace, "Market");
        var capture = await AddExpenseAsync(_workspace, "Draft", "Processing");
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CompanionDbContext>();
            db.Add(new ExpenseExtraction
            {
                ExpenseId = capture.Id, ExpensePublicId = capture.PublicId, ImageSetHash = new string('a', 64),
                Status = ExpenseExtractionStatus.NeedsReview, ReviewRequired = true,
                StartedAt = DateTimeOffset.UtcNow, CompletedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var details = new { supplierName = "Market", date = Date, totalAmountCents = 11500 };
        var fields = new
        {
            details.supplierName, details.date, details.totalAmountCents,
            vatAmountCents = 1500, categoryCode = "4001", documentType = "till_receipt",
        };
        Assert.Single(await CheckAsync(new { workspaceId = _workspace.PublicId, details.supplierName, details.date, details.totalAmountCents }));
        using var manual = await _client.PostAsJsonAsync("/api/expenses/manual",
            new { workspaceId = _workspace.PublicId, requestId = Guid.NewGuid(), record = fields });
        Assert.Equal(HttpStatusCode.Created, manual.StatusCode);

        var matches = await CheckAsync(new { currentExpenseId = capture.PublicId, details.supplierName, details.date, details.totalAmountCents });
        Assert.Equal(2, matches.Length);
        Assert.Contains(matches, match => match.GetProperty("expenseId").GetGuid() == existing.PublicId);
        using var confirmation = await _client.PutAsJsonAsync($"/api/expenses/{capture.PublicId}/review", fields);
        Assert.Equal(HttpStatusCode.NoContent, confirmation.StatusCode);
        using var recorded = await _client.GetAsync($"/api/expenses/{capture.PublicId}");
        Assert.Equal(HttpStatusCode.OK, recorded.StatusCode);
    }

    [Fact]
    public async Task ReturnsAtMostFiveDistinctRecordsWithFileMatchFirst()
    {
        for (var i = 0; i < 6; i++)
            await AddExpenseAsync(_workspace, "Market");
        var fileMatch = await AddExpenseAsync(_workspace, "Market");
        var hash = await AddProofAsync(fileMatch, _caller);
        var matches = await CheckAsync(new
        {
            workspaceId = _workspace.PublicId, supplierName = "Market", date = Date, totalAmountCents = 11500,
            imageHashes = new[] { hash, hash },
        });

        Assert.Equal(5, matches.Length);
        Assert.Equal(5, matches.Select(match => match.GetProperty("expenseId").GetGuid()).Distinct().Count());
        Assert.Equal(fileMatch.PublicId, matches[0].GetProperty("expenseId").GetGuid());
        Assert.Equal("SAME_FILE", matches[0].GetProperty("matchType").GetString());
    }

    [Fact]
    public async Task RequiresReadPermissionAndValidInput()
    {
        var request = new { workspaceId = _workspace.PublicId, imageHashes = new[] { "invalid" } };
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.PostAsJsonAsync(CheckPath, request)).StatusCode);
        Authenticate(_caller, canRead: false);
        Assert.Equal(HttpStatusCode.Forbidden, (await _client.PostAsJsonAsync(CheckPath, request)).StatusCode);
        Authenticate(_caller);
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostAsJsonAsync(CheckPath, request)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostAsJsonAsync(CheckPath,
            new { workspaceId = _workspace.PublicId, date = Date })).StatusCode);
    }

    private async Task<Expense> AddExpenseAsync(Workspace workspace, string supplier, string status = "Recorded")
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CompanionDbContext>();
        var expense = new Expense
        {
            WorkspaceId = workspace.Id, Status = status, SupplierName = supplier, ExpenseDate = Date,
            TotalAmountCents = 11500, VatAmountCents = 1500, CategoryCode = "4001", DocumentType = "till_receipt",
        };
        db.Add(expense);
        await db.SaveChangesAsync();
        return expense;
    }

    private async Task<string> AddProofAsync(Expense expense, Profile owner)
    {
        using var scope = _factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IImageStore>();
        var image = await store.SaveAsync(owner.PublicId, expense.PublicId, "image/png", Proof, 1, 1);
        Assert.Equal(ImageStoreStatus.Success, image.Status);
        return Assert.IsType<ImageMetadata>(image.Value).Sha256;
    }

    private async Task<JsonElement[]> CheckAsync(object request)
    {
        using var response = await _client.PostAsJsonAsync(CheckPath, request);
        return await ReadMatchesAsync(response);
    }

    private static async Task<JsonElement[]> ReadMatchesAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("matches").EnumerateArray().ToArray();
    }

    private void Authenticate(Profile profile, bool canRead = true)
    {
        var jwt = _factory.Services.GetRequiredService<AuthOptions>().Jwt;
        List<Claim> claims =
        [
            new(JwtRegisteredClaimNames.Sub, profile.PublicId.ToString()),
            new("security_stamp", profile.SecurityStamp!),
            new(Role.PermissionClaimType, "images:write"),
        ];
        if (canRead) claims.Add(new Claim(Role.PermissionClaimType, "images:read"));
        var token = new JwtSecurityToken(jwt.Issuer, jwt.Audience, claims,
            expires: DateTime.UtcNow.AddMinutes(10),
            signingCredentials: new SigningCredentials(
                new SymmetricSecurityKey(Convert.FromBase64String(jwt.SigningKey)), SecurityAlgorithms.HmacSha256));
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", new JwtSecurityTokenHandler().WriteToken(token));
    }

    private static Profile NewProfile(string name) => new()
    {
        UserName = name, FullName = name, PublicId = Guid.NewGuid(),
        SecurityStamp = Guid.NewGuid().ToString(), PopiaConsentDate = DateTimeOffset.UtcNow,
    };
}
