using Companion.Data.Repositories;
using System.Security.Cryptography;
using System.Text.Json;
using Companion.Api.Tests.Infrastructure;
using Companion.Data;
using Companion.Data.Extensions;
using Companion.Data.Models;
using Companion.Events;
using Companion.Extraction;
using Companion.Extraction.Configuration;
using Companion.Extraction.Ocr;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Companion.Api.Tests;

[Collection(PostgresCollection.Name)]
public sealed class ExtractionDatabaseRoleTests(PostgresFixture postgres)
{
    [Fact]
    public async Task RestrictedLoginCanClaimRetryAndPersistButCannotAccessPrivateTablesOrWriteExpenses()
    {
        var adminConnection = await postgres.CreateEmptyDatabaseAsync();
        using var adminHost = CompanionHosts.Build(adminConnection);
        await adminHost.ApplyCompanionMigrationsAsync();
        var adminFactory = adminHost.Services.GetRequiredService<IDbContextFactory<CompanionDbContext>>();
        var original = new byte[] { 4, 8, 15, 16 };
        var continuation = new byte[] { 7, 12 };
        var now = DateTimeOffset.UtcNow;
        var expense = new Expense { Workspace = new Workspace { Name = "Role test" }, Status = "Processing" };
        await using (var db = await adminFactory.CreateDbContextAsync())
        {
            var profile = new Profile { UserName = "role-test", FullName = "Role Test", PopiaConsentDate = now };
            db.AddRange(profile, expense);
            await db.SaveChangesAsync();
            db.ExpenseImages.Add(new ExpenseImage
            {
                ExpenseId = expense.Id, UploadedByProfileId = profile.Id, PageNo = 1,
                ContentType = "image/png", SizeBytes = original.Length,
                Sha256 = Convert.ToHexStringLower(SHA256.HashData(original)), Width = 1, Height = 1,
                CreatedAt = now, Blob = new ExpenseImageBlob { Content = original },
            });
            db.ExpenseImages.Add(new ExpenseImage
            {
                ExpenseId = expense.Id, UploadedByProfileId = profile.Id, PageNo = 2,
                ContentType = "image/png", SizeBytes = continuation.Length,
                Sha256 = Convert.ToHexStringLower(SHA256.HashData(continuation)), Width = 1, Height = 1,
                CreatedAt = now, Blob = new ExpenseImageBlob { Content = continuation },
            });
            db.OutboxMessages.Add(new OutboxMessage
            {
                Type = nameof(ReceiptUploadedEvent),
                Payload = JsonSerializer.Serialize(new { expensePublicId = expense.PublicId }),
                CreatedAt = now, PublishedAt = now,
            });
            await db.SaveChangesAsync();
        }

        var restrictedConnection = await ConfigureExtractionRoleAsync(adminConnection, "extraction_svc");
        await using (var restricted = new NpgsqlConnection(restrictedConnection))
        {
            await restricted.OpenAsync();
            await using var identity = new NpgsqlCommand("SELECT current_user", restricted);
            Assert.Equal("extraction_svc", await identity.ExecuteScalarAsync());
            await using var published = new NpgsqlCommand("SELECT expense_public_id FROM published_receipt_events", restricted);
            Assert.Equal(expense.PublicId.ToString(), await published.ExecuteScalarAsync());

            foreach (var statement in new[]
            {
                "SELECT * FROM profiles",
                "SELECT * FROM profile_tokens",
                "SELECT * FROM otp_codes",
                "SELECT * FROM outbox_messages",
                "DELETE FROM expenses WHERE false",
                "UPDATE expenses SET workspace_id = 1 WHERE false",
                "UPDATE expenses SET capture_request_id = NULL WHERE false",
                "UPDATE expenses SET status = 'Processing' WHERE false",
                "INSERT INTO profiles DEFAULT VALUES",
                "DELETE FROM expense_extractions WHERE false",
                "UPDATE expense_image_results SET page_no = 1 WHERE false",
            })
            {
                await using var denied = new NpgsqlCommand(statement, restricted);
                var failure = await Assert.ThrowsAsync<PostgresException>(() => denied.ExecuteNonQueryAsync());
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, failure.SqlState);
            }
        }

        using var workerHost = CompanionHosts.Build(restrictedConnection);
        var workerFactory = workerHost.Services.GetRequiredService<IDbContextFactory<CompanionDbContext>>();
        var fake = new ScriptedOcr(original, continuation, 2);
        var options = Microsoft.Extensions.Options.Options.Create(new ExtractionOptions
        {
            RetryBackoffBaseSeconds = 0, OcrMaxConcurrency = 1,
        });
        var repository = new ReceiptExtractionRepository(workerFactory);
        var processor = new ReceiptExtractionProcessor(repository,
            workerHost.Services.GetRequiredService<IServiceScopeFactory>(), fake, options, TimeProvider.System,
            NullLogger<ReceiptExtractionProcessor>.Instance);
        await processor.ProcessAsync(new ReceiptUploadedEvent { ExpensePublicId = expense.PublicId, EventId = Guid.NewGuid() },
            CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        await using var verify = await adminFactory.CreateDbContextAsync();
        var extraction = await verify.ExpenseExtractions.SingleAsync();
        Assert.Equal(ExpenseExtractionStatus.NeedsReview, extraction.Status);
        Assert.Equal(2, extraction.AttemptCount);
        Assert.Equal(4, fake.Calls);
        Assert.Equal(2, await verify.ExpenseImageResults.CountAsync(page => page.ExtractionId == extraction.Id));

        // Shadow may catch up after the receipt has been reviewed and had supporting proof appended.
        var reviewed = await verify.Expenses.SingleAsync(item => item.Id == expense.Id);
        reviewed.Status = "Recorded";
        reviewed.SupplierName = "Reviewed supplier";
        var proof = new byte[] { 23, 42 };
        verify.ExpenseImages.Add(new ExpenseImage
        {
            ExpenseId = expense.Id, UploadedByProfileId = await verify.Users.Select(profile => profile.Id).SingleAsync(),
            PageNo = 3, Label = "ProofOfPayment", ContentType = "image/png", SizeBytes = proof.Length,
            Sha256 = Convert.ToHexStringLower(SHA256.HashData(proof)), Width = 1, Height = 1,
            CreatedAt = now, Blob = new ExpenseImageBlob { Content = proof },
        });
        await verify.SaveChangesAsync();
        var claims = await Task.WhenAll(Enumerable.Range(0, 2)
            .Select(_ => repository.TryClaimShadowAsync(TimeProvider.System, TimeSpan.FromMinutes(9), 10, 3, default)));
        var shadow = Assert.Single(claims.OfType<ExtractionClaim>());
        Assert.Equal(ExpenseExtraction.ShadowEngine, shadow.Engine);
        Assert.Equal(2, shadow.Images.Count);
        var shadowEngine = new ScriptedOcr(original, continuation, 1, firstFailureCall: 2);
        await processor.ProcessShadowAsync(shadow, shadowEngine, TimeSpan.FromSeconds(30), default);
        var pending = await verify.ExpenseExtractions.AsNoTracking().SingleAsync(item => item.Id == shadow.ExtractionId);
        Assert.Equal(ExpenseExtractionStatus.RetryPending, pending.Status);
        Assert.Null(pending.CompletedAt);
        Assert.False(await verify.ExpenseImageResults.AnyAsync(page => page.ExtractionId == shadow.ExtractionId));
        var retry = await repository.TryClaimShadowAsync(TimeProvider.System, TimeSpan.FromMinutes(9), 10, 3, default);
        Assert.NotNull(retry);
        await processor.ProcessShadowAsync(retry, shadowEngine, TimeSpan.FromSeconds(30), default);
        Assert.Equal(4, shadowEngine.Calls);
        Assert.Null(await repository.TryClaimShadowAsync(TimeProvider.System, TimeSpan.FromMinutes(9), 10, 3, default));

        var results = await verify.ExpenseExtractions.AsNoTracking().OrderBy(item => item.Id).ToListAsync();
        Assert.Equal(2, results.Count);
        Assert.Equal(extraction.ImageSetHash, results[1].ImageSetHash);
        Assert.Equal(ExpenseExtraction.ShadowEngine, results[1].OcrEngine);
        Assert.False(results[1].ReviewRequired);
        Assert.NotNull(results[1].CompletedAt);
        Assert.Equal(2, await verify.ExpenseImageResults.CountAsync(page =>
            page.ExtractionId == results[1].Id && page.OcrEngine == ExpenseExtraction.ShadowEngine));
        await verify.Entry(reviewed).ReloadAsync();
        Assert.Equal("Reviewed supplier", reviewed.SupplierName);
        Assert.Equal("Recorded", reviewed.Status);
    }

    [Fact]
    public async Task DeploymentProbeRequiresColumnGrantsOnTheMigratedSchema()
    {
        const string role = "extraction_probe_svc";
        var adminConnection = await postgres.CreateEmptyDatabaseAsync();
        using var host = CompanionHosts.Build(adminConnection);
        var factory = host.Services.GetRequiredService<IDbContextFactory<CompanionDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        // Deployment uses a schema prepared from the checked-in migrations.
        await db.Database.MigrateAsync(db.Database.GetMigrations().Last());
        var restrictedConnection = await ConfigureExtractionRoleAsync(adminConnection, role);
        using var workerHost = CompanionHosts.Build(restrictedConnection);
        var probe = new ExtractionDatabaseProbe(new ExtractionAccessRepository(
            workerHost.Services.GetRequiredService<IDbContextFactory<CompanionDbContext>>(),
            workerHost.Services.GetRequiredService<PostgresResilience>()));
        Assert.Equal(0, await probe.CheckAsync());

        await using var connection = new NpgsqlConnection(adminConnection);
        await connection.OpenAsync();
        await using var revoke = new NpgsqlCommand(
            $"REVOKE INSERT (page_no) ON public.expense_image_results FROM {role}", connection);
        await revoke.ExecuteNonQueryAsync();
        await using var restricted = new NpgsqlConnection(restrictedConnection);
        await restricted.OpenAsync();
        Assert.Equal(1, await probe.CheckAsync());
    }

    private static async Task<string> ConfigureExtractionRoleAsync(string adminConnection, string role)
    {
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        await using var admin = new NpgsqlConnection(adminConnection);
        await admin.OpenAsync();
        var sql = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "extraction-role.sql"));
        await using (var apply = new NpgsqlCommand(sql.Replace("extraction_svc", role, StringComparison.Ordinal), admin))
            await apply.ExecuteNonQueryAsync();
        await using var setPassword = new NpgsqlCommand($"ALTER ROLE {role} PASSWORD '{password}'", admin);
        await setPassword.ExecuteNonQueryAsync();

        return new NpgsqlConnectionStringBuilder(adminConnection)
        {
            Username = role, Password = password,
        }.ConnectionString;
    }

    private sealed class ScriptedOcr(byte[] first, byte[] second, int failures, int firstFailureCall = 1) : IOcrEngine
    {
        public int Calls { get; private set; }

        public Task<OcrResult> ExtractAsync(byte[] imageBytes, CancellationToken cancellationToken = default)
        {
            Assert.Equal(Calls % 2 == 0 ? first : second, imageBytes);
            if (++Calls >= firstFailureCall && Calls < firstFailureCall + failures) throw new OcrTimeout();
            return Task.FromResult(new OcrResult());
        }
    }
}
