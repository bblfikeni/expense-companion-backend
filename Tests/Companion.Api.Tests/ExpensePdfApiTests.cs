using System.Diagnostics;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Companion.Api.Features.Proofs;
using Companion.Api.Options;
using Companion.Api.Tests.Infrastructure;
using Companion.Data;
using Companion.Data.Models;
using Companion.Data.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;

namespace Companion.Api.Tests;

[Collection(PostgresCollection.Name)]
public sealed class ExpensePdfApiTests(PostgresFixture postgres) : IAsyncLifetime
{
    private static readonly byte[] Pdf = "%PDF-1.7\n% synthetic inspector input\n%%EOF\n"u8.ToArray();
    private readonly Profile _owner = NewProfile("pdf-owner");
    private readonly Profile _other = NewProfile("pdf-other");
    private readonly Workspace _workspace = new() { Name = "PDF workspace" };
    private CompanionApiFactory _factory = null!;
    private HttpClient _client = null!;
    private Guid _expenseId;
    private string _script = "cat >/dev/null; printf 'Pages: 1\\nEncrypted: no\\n'";
    private TimeSpan _deadline = TimeSpan.FromSeconds(5);

    private string ProofPath => $"/api/expenses/{_expenseId}/proof/pdf";

    public async Task InitializeAsync()
    {
        _factory = new CompanionApiFactory(await postgres.CreateEmptyDatabaseAsync(), services =>
        {
            services.RemoveAll<PdfInspector>();
            services.AddSingleton(_ => new PdfInspector(InspectorProcess, _deadline));
        });
        _client = _factory.CreateClient();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CompanionDbContext>();
        db.AddRange(
            new WorkspaceMembership { Workspace = _workspace, Profile = _owner },
            new WorkspaceMembership { Workspace = new Workspace { Name = "Other PDF workspace" }, Profile = _other });
        await db.SaveChangesAsync();
        Authenticate(_owner);

        using var created = await SaveManualExpenseAsync();
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var body = await created.Content.ReadFromJsonAsync<JsonElement>();
        _expenseId = body.GetProperty("expenseId").GetGuid();
        Assert.Equal("Recorded", body.GetProperty("status").GetString());
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task StoredPdfDownloadsVerbatimAndCountsAsProofWithoutExtraction()
    {
        using var uploaded = await UploadAsync(Pdf);
        Assert.Equal(HttpStatusCode.Created, uploaded.StatusCode);
        var metadata = (await uploaded.Content.ReadFromJsonAsync<ExpensePdfMetadata>())!;
        Assert.NotEqual(Guid.Empty, metadata.PdfId);
        Assert.Equal(1, metadata.PageCount);
        Assert.Equal(Pdf.Length, metadata.SizeBytes);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Pdf)), metadata.Sha256);

        using var retry = await UploadAsync(Pdf);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal(metadata, await retry.Content.ReadFromJsonAsync<ExpensePdfMetadata>());
        using var duplicate = await UploadAsync([.. Pdf, (byte)' ']);
        await AssertProblemAsync(duplicate, HttpStatusCode.Conflict, "pdf_already_attached");

        Assert.Equal(metadata, await _client.GetFromJsonAsync<ExpensePdfMetadata>(ProofPath));
        using var response = await _client.GetAsync(uploaded.Headers.Location);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/pdf", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal(Pdf, await response.Content.ReadAsByteArrayAsync());

        var ledger = await _client.GetFromJsonAsync<JsonElement>($"/api/expenses/{_expenseId}");
        Assert.True(ledger.GetProperty("hasProof").GetBoolean());
        var export = $"/api/workspaces/{_workspace.PublicId}/exports/pdf";
        Assert.Contains(PdfLiteral("Attached"), await _client.GetStringAsync(export + "?hasProof=true"));
        Assert.Contains(PdfLiteral("No expenses in this export."), await _client.GetStringAsync(export + "?hasProof=false"));

        using var submit = await _client.PostAsync($"/api/expenses/{_expenseId}/submit", null);
        Assert.Equal(HttpStatusCode.Conflict, submit.StatusCode);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CompanionDbContext>();
        Assert.Equal("Recorded", await db.Expenses.Where(e => e.PublicId == _expenseId).Select(e => e.Status).SingleAsync());
        Assert.Empty(await db.OutboxMessages.ToListAsync());
    }

    [Fact]
    public async Task RejectsANonPdfSentWithPdfContentType()
    {
        using var response = await UploadAsync("this file was renamed.pdf"u8.ToArray());
        await AssertProblemAsync(response, HttpStatusCode.UnsupportedMediaType, "pdf_invalid_signature");
    }

    [Fact]
    public async Task RejectsATruncatedPdfWithoutAnEndMarker()
    {
        using var response = await UploadAsync("%PDF-1.7\n% incomplete document\n"u8.ToArray());
        await AssertProblemAsync(response, HttpStatusCode.UnprocessableEntity, "pdf_corrupt");
    }

    [Fact]
    public async Task RejectsAnOversizedFile()
    {
        using var response = await UploadAsync(new byte[ExpensePdf.MaximumBytes + 1]);
        await AssertProblemAsync(response, HttpStatusCode.RequestEntityTooLarge, "pdf_too_large");
    }

    [Theory]
    [InlineData("printf 'Pages: 11\\nEncrypted: no\\n'", "pdf_page_limit")]
    [InlineData("printf 'Pages: 1\\nEncrypted: yes (print:no)\\n'", "pdf_encrypted")]
    [InlineData("printf 'Command Line Error: Incorrect password\\n' >&2; exit 1", "pdf_encrypted")]
    [InlineData("printf 'Syntax Error: Invalid page count 0\\n' >&2; exit 99", "pdf_zero_pages")]
    [InlineData("printf 'Syntax Error: Could not find trailer dictionary\\n' >&2; exit 1", "pdf_corrupt")]
    [InlineData("printf 'Pages: 1\\nEncrypted: no\\n'; printf 'Syntax Warning: repaired xref\\n' >&2", "pdf_corrupt")]
    public async Task RejectsPdfinfoFailuresAndUnsupportedDocuments(string report, string code)
    {
        _script = "cat >/dev/null; " + report;
        using var response = await UploadAsync(Pdf);
        await AssertProblemAsync(response, HttpStatusCode.UnprocessableEntity, code);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync(ProofPath)).StatusCode);
    }

    [Fact]
    public async Task TimesOutTheInspectorAndRejectsTheUpload()
    {
        _deadline = TimeSpan.FromMilliseconds(150);
        _script = "exec sleep 10";
        using var response = await UploadAsync(Pdf);
        await AssertProblemAsync(response, HttpStatusCode.UnprocessableEntity, "pdf_inspection_timeout");
    }

    [Fact]
    public async Task OtherWorkspacesCannotUploadListOrFetchThePdf()
    {
        using var uploaded = await UploadAsync(Pdf);
        Assert.Equal(HttpStatusCode.Created, uploaded.StatusCode);
        Authenticate(_other);
        using var upload = await UploadAsync(Pdf);
        Assert.Equal(HttpStatusCode.NotFound, upload.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync(ProofPath)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync(uploaded.Headers.Location)).StatusCode);
    }

    [Fact]
    public async Task DraftsRequireManualEntryAndManualSaveStillEnforcesQuota()
    {
        using var draft = await _client.PostAsJsonAsync("/api/expenses",
            new { workspaceId = _workspace.PublicId, requestId = Guid.NewGuid() });
        Assert.Equal(HttpStatusCode.Created, draft.StatusCode);
        _expenseId = (await draft.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("expenseId").GetGuid();
        using var upload = await UploadAsync(Pdf);
        await AssertProblemAsync(upload, HttpStatusCode.Conflict, "pdf_manual_entry_required");

        for (var i = 2; i < WorkspaceEntitlement.FreeExpenseLimit; i++)
        {
            using var expense = await SaveManualExpenseAsync();
            Assert.Equal(HttpStatusCode.Created, expense.StatusCode);
        }
        using var overQuota = await SaveManualExpenseAsync();
        await AssertProblemAsync(overQuota, HttpStatusCode.Forbidden, "monthly_expense_limit");
    }

    private ProcessStartInfo InspectorProcess()
    {
        var process = new ProcessStartInfo("/bin/sh")
        {
            UseShellExecute = false, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        process.ArgumentList.Add("-c");
        process.ArgumentList.Add(_script);
        return process;
    }

    private Task<HttpResponseMessage> SaveManualExpenseAsync()
        => _client.PostAsJsonAsync("/api/expenses/manual", new
        {
            workspaceId = _workspace.PublicId, requestId = Guid.NewGuid(),
            record = new
            {
                date = "2026-12-28", supplierName = "Synthetic supplier", documentType = "till_receipt",
                totalAmountCents = 100, vatAmountCents = 0, categoryCode = "4001",
            },
        });

    private async Task<HttpResponseMessage> UploadAsync(byte[] bytes)
    {
        using var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        return await _client.PostAsync(ProofPath, content);
    }

    private static async Task AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(code, body.GetProperty("code").GetString());
    }

    private static string PdfLiteral(string text) =>
        string.Concat(text.Select(value => "\\" + Convert.ToString(value, 8).PadLeft(3, '0')));

    private void Authenticate(Profile profile)
    {
        var jwt = _factory.Services.GetRequiredService<AuthOptions>().Jwt;
        var token = new JwtSecurityToken(jwt.Issuer, jwt.Audience,
            [
                new Claim(JwtRegisteredClaimNames.Sub, profile.PublicId.ToString()),
                new Claim("security_stamp", profile.SecurityStamp!),
                new Claim(Role.PermissionClaimType, "images:read"),
                new Claim(Role.PermissionClaimType, "images:write"),
            ],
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
