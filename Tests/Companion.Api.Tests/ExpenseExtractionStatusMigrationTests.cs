using Companion.Api.Tests.Infrastructure;
using Companion.Data;
using Companion.Data.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Companion.Api.Tests;

[Collection(PostgresCollection.Name)]
public sealed class ExpenseExtractionStatusMigrationTests(PostgresFixture postgres)
{
    [Fact]
    public async Task MigrationPreservesExistingStatusAndRejectsAnInvalidCode()
    {
        using var host = CompanionHosts.Build(await postgres.CreateEmptyDatabaseAsync());
        var factory = host.Services.GetRequiredService<IDbContextFactory<CompanionDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261209172433_AddReceiptExtractionReferences");

        var expense = new Expense { Workspace = new Workspace { Name = "Status test" }, Status = "Processing" };
        db.Expenses.Add(expense);
        await db.SaveChangesAsync();

        const string legacyStatus = "Qualified";
        var started = DateTimeOffset.UtcNow;
        var hash = new string('a', 64);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO expense_extractions
                (expense_id, expense_public_id, status, overall_confidence, image_set_hash, review_required, started_at)
            VALUES ({expense.Id}, {expense.PublicId}, {legacyStatus}, 0, {hash}, false, {started})
            """);

        await migrator.MigrateAsync();

        var codes = await db.Database.SqlQueryRaw<string>("SELECT code FROM expense_extraction_statuses").ToListAsync();
        Assert.Equal(Enum.GetNames<ExpenseExtractionStatus>().Order(StringComparer.Ordinal), codes.Order(StringComparer.Ordinal));

        var extraction = await db.ExpenseExtractions.SingleAsync();
        Assert.Equal(ExpenseExtractionStatus.Qualified, extraction.Status);
        extraction.Status = ExpenseExtractionStatus.NeedsReview;
        await db.SaveChangesAsync();

        var stored = await db.Database.SqlQueryRaw<string>("SELECT status AS \"Value\" FROM expense_extractions").SingleAsync();
        Assert.Equal("NeedsReview", stored);
        var exception = await Assert.ThrowsAsync<PostgresException>(() =>
            db.Database.ExecuteSqlInterpolatedAsync($"UPDATE expense_extractions SET status = {"Typo"} WHERE id = {extraction.Id}"));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, exception.SqlState);
    }
}
