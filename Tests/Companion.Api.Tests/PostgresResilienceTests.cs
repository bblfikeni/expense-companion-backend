using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Companion.Api.Middleware;
using Companion.Api.Tests.Infrastructure;
using Companion.Data;
using Companion.Data.Extensions;
using Companion.Data.Models;
using Companion.Data.Repositories;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Companion.Api.Tests;

[Collection(PostgresCollection.Name)]
public sealed class PostgresResilienceTests(PostgresFixture postgres)
{
    [Fact]
    public async Task Enqueue_RetriesAfterLostDatabaseResponse_AndStoresOneEvent()
    {
        var connectionString = await postgres.CreateEmptyDatabaseAsync();
        using var host = CompanionHosts.Build(connectionString);
        await host.ApplyCompanionMigrationsAsync();
        var interceptor = new LostResponseInterceptor();
        var builder = new DbContextOptionsBuilder<CompanionDbContext>();
        builder.UseCompanionDatabase(connectionString).AddInterceptors(interceptor);
        await using var db = new CompanionDbContext(builder.Options);
        var repository = new OutboxRepository(db, host.Services.GetRequiredService<PostgresResilience>());
        var reference = Guid.NewGuid();

        await repository.EnqueueOnceAsync(new OutboxMessage
        {
            EventId = reference,
            Type = "RetryFixture",
            CreatedAt = DateTimeOffset.UtcNow,
            Payload = "{}",
        }, default);

        Assert.Equal(2, interceptor.InsertAttempts);
        Assert.Equal(reference, (await db.OutboxMessages.SingleAsync()).EventId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OutboxCommitRetry_DoesNotRepublishOrProcessTheNextRow(bool commitSucceeded)
    {
        var connectionString = await postgres.CreateEmptyDatabaseAsync();
        using var host = CompanionHosts.Build(connectionString);
        await host.ApplyCompanionMigrationsAsync();
        var interceptor = new OutboxCommitInterceptor(commitSucceeded);
        var builder = new DbContextOptionsBuilder<CompanionDbContext>();
        builder.UseCompanionDatabase(connectionString).AddInterceptors(interceptor);
        await using var db = new CompanionDbContext(builder.Options);
        var repository = new OutboxRepository(db, host.Services.GetRequiredService<PostgresResilience>());
        var firstEventId = Guid.NewGuid();
        var secondEventId = Guid.NewGuid();
        foreach (var eventId in new[] { firstEventId, secondEventId })
        {
            await repository.EnqueueOnceAsync(new OutboxMessage
            {
                EventId = eventId,
                Type = "RetryFixture",
                CreatedAt = DateTimeOffset.UtcNow,
                Payload = """{"message": "test"}""",
            }, default);
        }

        var publishedEvents = new List<Guid?>();
        await repository.ProcessNextAsync(TimeProvider.System, (message, _) =>
        {
            publishedEvents.Add(message.EventId);
            message.PublishedAt = DateTimeOffset.UtcNow;
            message.Payload = "{}";
            return Task.FromResult<Exception?>(null);
        }, default);

        Assert.True(interceptor.Faulted);
        Assert.Equal(firstEventId, Assert.Single(publishedEvents));
        var messages = await db.OutboxMessages.AsNoTracking().OrderBy(message => message.Id).ToListAsync();
        Assert.NotNull(messages[0].PublishedAt);
        Assert.Equal("{}", messages[0].Payload);
        Assert.Equal(secondEventId, messages[1].EventId);
        Assert.Null(messages[1].PublishedAt);
    }

    [Fact]
    public async Task Retry_AttemptsAreBounded_AndPermanentErrorsAreNotRetried()
    {
        var resilience = new PostgresResilience(new CompanionPostgresOptions { MaxRetryCount = 2 },
            NullLogger<PostgresResilience>.Instance);

        async Task<int> CountAttempts(string sqlState)
        {
            var attempts = 0;
            var failure = new PostgresException("synthetic database failure", "ERROR", "ERROR", sqlState);
            var thrown = await Assert.ThrowsAsync<PostgresException>(async () =>
                await resilience.ExecuteAsync<int>(_ =>
                {
                    attempts++;
                    return ValueTask.FromException<int>(failure);
                }, default));
            Assert.Same(failure, thrown);
            return attempts;
        }

        Assert.Equal(3, await CountAttempts(PostgresErrorCodes.SerializationFailure));
        Assert.Equal(1, await CountAttempts(PostgresErrorCodes.UniqueViolation));
    }

    [Fact]
    public async Task Retry_HonorsCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        var resilience = new PostgresResilience(new CompanionPostgresOptions(), NullLogger<PostgresResilience>.Instance);
        var attempts = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await resilience.ExecuteAsync<int>(_ =>
            {
                attempts++;
                cancellation.Cancel();
                return ValueTask.FromCanceled<int>(cancellation.Token);
            }, cancellation.Token));
        Assert.Equal(1, attempts);
    }

    [Theory]
    [InlineData(PostgresErrorCodes.SerializationFailure, true, 503)]
    [InlineData(PostgresErrorCodes.UniqueViolation, false, 500)]
    public async Task ApiDatabaseErrors_ReturnSafeProblemDetails(string sqlState, bool exhausted, int statusCode)
    {
        const string privateMessage = "synthetic private database detail";
        Exception failure = new PostgresException(privateMessage, "ERROR", "ERROR", sqlState);
        failure = exhausted
            ? new RetryLimitExceededException(privateMessage, failure)
            : new DbUpdateException(privateMessage, failure);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddProblemDetails();
        builder.Services.AddExceptionHandler<PostgresExceptionHandler>();
        await using var app = builder.Build();
        app.UseExceptionHandler();
        app.MapGet("/failure", (HttpContext _) => throw failure);
        await app.StartAsync();

        using var client = app.GetTestClient();
        using var response = await client.GetAsync("/failure");
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal((HttpStatusCode)statusCode, response.StatusCode);
        Assert.Equal(statusCode, body.GetProperty("status").GetInt32());
        Assert.False(string.IsNullOrEmpty(body.GetProperty("correlationId").GetString()));
        Assert.DoesNotContain(privateMessage, body.GetRawText());
        Assert.True(response.Headers.CacheControl?.NoStore);
    }

    private sealed class OutboxCommitInterceptor(bool commitSucceeded) : DbTransactionInterceptor
    {
        public bool Faulted { get; private set; }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (!commitSucceeded)
                FailOnce();

            return ValueTask.FromResult(result);
        }

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (commitSucceeded)
                FailOnce();

            return Task.CompletedTask;
        }

        private void FailOnce()
        {
            if (Faulted)
                return;

            Faulted = true;
            throw new NpgsqlException("Synthetic commit failure", new IOException("Synthetic transport failure"));
        }
    }

    private sealed class LostResponseInterceptor : DbCommandInterceptor
    {
        public int InsertAttempts { get; private set; }

        public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            int result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.StartsWith("INSERT INTO outbox_messages", StringComparison.Ordinal) && ++InsertAttempts == 1)
                throw new NpgsqlException("Synthetic response loss", new IOException("Synthetic transport failure"));

            return ValueTask.FromResult(result);
        }
    }
}
