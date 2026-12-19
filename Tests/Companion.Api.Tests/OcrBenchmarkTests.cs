using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Companion.Api.Tests.Infrastructure;
using Companion.Data;
using Companion.Data.Models;
using Companion.Data.Repositories;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Companion.Api.Tests;

[Collection(PostgresCollection.Name)]
public sealed class OcrBenchmarkTests(PostgresFixture postgres)
{
    private const string Path = "/api/admin/ocr-benchmark";
    private const string Password = "Bench-mark-123!";
    private static readonly BenchmarkFields Label = new("Berg Winkel", new DateOnly(2026, 10, 3), 11500, 1500, "4123456789");

    [Fact]
    public void ScoresFixedFixtureAndTreatsAnAbsentVatNumberAsAFieldValue()
    {
        var expected = Label with { VatNumber = null };
        var parsed = expected with { Vendor = " berg   WINKEL ", VatCents = 1450 };
        Assert.Equal(new BenchmarkMatches(true, true, true, false, true), BenchmarkScoring.Compare(expected, parsed, null));
        Assert.Equal(new BenchmarkMatches(false, false, false, false, false),
            BenchmarkScoring.Compare(expected, parsed, "OcrTimeout"));
        Assert.Null(BenchmarkScoring.Compare(null, parsed, null));
    }

    [Fact]
    public async Task PermissionFlaggingAndEngineIndependenceApplyToTheRealEndpoints()
    {
        using var factory = new CompanionApiFactory(await postgres.CreateEmptyDatabaseAsync());
        using var admin = factory.CreateClient();
        using var member = factory.CreateClient();
        using var anonymous = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var adminId = await SignInAsync(admin, services.GetRequiredService<UserManager<Profile>>(), "benchmark-admin@example.com", true);
        await SignInAsync(member, services.GetRequiredService<UserManager<Profile>>(), "benchmark-user@example.com", false);
        var repository = services.GetRequiredService<OcrBenchmarkRepository>();
        var now = DateTimeOffset.UtcNow;
        await repository.SaveSyntheticFixtureAsync(new string('a', 64), "=fixture.jpg", "thermal", "af", [0xff, 0xd8, 0xff],
            Label, now, default);
        var id = Assert.Single(await repository.FixtureIdsAsync(default));

        var db = services.GetRequiredService<CompanionDbContext>();
        var excluded = new BenchmarkImage { Name = "unflagged.jpg", Sha256 = new string('b', 64), Category = "thermal",
            Language = "af", Source = "synthetic", IsBenchmark = false, Jpeg = [0xff, 0xd8, 0xff], AddedAt = now };
        db.Add(excluded);
        await db.SaveChangesAsync();

        foreach (var (verb, subpath) in new (HttpMethod, string)[]
        {
            (HttpMethod.Get, "/access"), (HttpMethod.Get, "/images"), (HttpMethod.Get, $"/images/{id}"),
            (HttpMethod.Get, $"/images/{id}/preview"), (HttpMethod.Put, $"/images/{id}/ground-truth"),
            (HttpMethod.Put, $"/images/{id}/verdict"), (HttpMethod.Get, "/summary"), (HttpMethod.Get, "/export.csv"),
        })
        {
            using var request = new HttpRequestMessage(verb, Path + subpath);
            if (verb == HttpMethod.Put) request.Content = JsonContent.Create(new { });
            Assert.Equal(HttpStatusCode.Forbidden, (await member.SendAsync(request)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(Path + "/images")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.GetAsync(Path + "/access")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(Path + $"/images/{excluded.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(Path + $"/images/{excluded.Id}/preview")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PutAsJsonAsync(Path + $"/images/{excluded.Id}/ground-truth",
            new { fields = Label, notes = "Outside the benchmark" })).StatusCode);

        var primary = new BenchmarkEngineResult { ImageId = id, Engine = ExpenseExtraction.PrimaryEngine,
            Version = "tesseract fixture", RawText = "Berg Winkel", Boxes = "[]", StartedAt = now, LatencyMs = 40,
            Fields = JsonSerializer.Serialize(Label, new JsonSerializerOptions(JsonSerializerDefaults.Web)) };
        var shadow = new BenchmarkEngineResult { ImageId = id, Engine = ExpenseExtraction.ShadowEngine,
            Error = "OcrTimeout", LatencyMs = 200, StartedAt = now };
        await using var reader = await services.GetRequiredService<IDbContextFactory<CompanionDbContext>>().CreateDbContextAsync();
        await Task.WhenAll(repository.SaveRunAsync(primary, default), new OcrBenchmarkRepository(reader).SaveRunAsync(shadow, default));
        await repository.SaveRunAsync(new BenchmarkEngineResult { ImageId = id, Engine = ExpenseExtraction.PrimaryEngine,
            Error = "OlderAttempt", StartedAt = now.AddSeconds(-1) }, default);

        var list = await admin.GetFromJsonAsync<BenchmarkPage>(Path + "/images?language=af&category=thermal&page=1&pageSize=1");
        Assert.Equal(1, list!.Total);
        Assert.Equal(id, Assert.Single(list.Items).Id);
        Assert.Empty((await admin.GetFromJsonAsync<BenchmarkPage>(Path + "/images?language=en"))!.Items);
        Assert.Empty((await admin.GetFromJsonAsync<BenchmarkPage>(Path + "/images?page=2&pageSize=1"))!.Items);
        var detail = await admin.GetFromJsonAsync<BenchmarkDetail>(Path + $"/images/{id}");
        Assert.Equal("Berg Winkel", detail!.Runs.Single(run => run.Engine == ExpenseExtraction.PrimaryEngine).RawText);
        Assert.Equal("OcrTimeout", detail.Runs.Single(run => run.Engine == ExpenseExtraction.ShadowEngine).Error);
        using var preview = await admin.GetAsync(Path + $"/images/{id}/preview");
        Assert.Equal("image/jpeg", preview.Content.Headers.ContentType?.MediaType);
        Assert.True(preview.Headers.CacheControl?.NoStore);

        Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsJsonAsync(Path + $"/images/{id}/ground-truth",
            new { fields = Label, notes = "Reviewed fixture" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsJsonAsync(Path + $"/images/{id}/verdict",
            new { choice = "Tesseract", notes = "Clearer total" })).StatusCode);
        var updated = await admin.GetFromJsonAsync<BenchmarkDetail>(Path + $"/images/{id}");
        Assert.Equal(adminId.ToString("D"), updated!.GroundTruth!.Labeller);
        Assert.Equal(adminId, updated.Verdict!.Reviewer);
        Assert.Equal("Reviewed fixture", updated.GroundTruth.Notes);
        await repository.SaveSyntheticFixtureAsync(new string('a', 64), "=fixture.jpg", "thermal", "af",
            [0xff, 0xd8, 0xff], Label with { Vendor = "Changed seed" }, now, default);
        Assert.Equal("Reviewed fixture", (await repository.DetailAsync(id, default))!.GroundTruth!.Notes);

        var summary = await admin.GetFromJsonAsync<BenchmarkSummary>(Path + "/summary?verdict=Tesseract");
        Assert.Equal(1, summary!.Labelled);
        Assert.Equal(new BenchmarkFieldCounts(1, 1, 1, 1, 1), summary.Engines[0].Correct);
        Assert.Equal(new BenchmarkFieldCounts(0, 0, 0, 0, 0), summary.Engines[1].Correct);
        Assert.Equal(1, summary.Engines[1].Failed);
        Assert.Equal(1, summary.Engines[1].Scored);
        Assert.Equal(40, summary.Engines[0].P50LatencyMs);
        Assert.Null(summary.Engines[1].P50LatencyMs);
        Assert.Contains("'=fixture.jpg", await admin.GetStringAsync(Path + "/export.csv"), StringComparison.Ordinal);
    }

    private static async Task<Guid> SignInAsync(HttpClient client, UserManager<Profile> users, string email, bool admin)
    {
        var profile = new Profile
        {
            Email = email, UserName = email, FullName = email, EmailConfirmed = true,
            PopiaConsentGiven = true, PopiaConsentDate = DateTimeOffset.UtcNow,
        };
        Assert.True((await users.CreateAsync(profile, Password)).Succeeded);
        if (admin) Assert.True((await users.AddToRoleAsync(profile, Role.PlatformAdmin)).Succeeded);
        using var login = await client.PostAsJsonAsync("/api/auth/login", new { email, password = Password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var payload = await login.Content.ReadFromJsonAsync<JsonElement>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", payload.GetProperty("accessToken").GetString());
        return profile.PublicId;
    }
}
