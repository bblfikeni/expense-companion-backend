using System.Transactions;
using Companion.Data.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage;

namespace Companion.Data.Repositories;

public sealed class OutboxRepository(CompanionDbContext db, PostgresResilience resilience)
{
    public Task EnqueueOnceAsync(OutboxMessage message, CancellationToken ct)
    {
        if (message.EventId is not { } eventId || eventId == Guid.Empty)
            throw new ArgumentException("An event ID is required for idempotent enqueueing.", nameof(message));

        Task<int> InsertAsync(CancellationToken token) => db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO outbox_messages (type, event_id, payload, correlation_id, created_at, attempts)
            VALUES ({message.Type}, {eventId}, CAST({message.Payload} AS jsonb), {message.CorrelationId}, {message.CreatedAt}, 0)
            ON CONFLICT (event_id) DO NOTHING
            """, token);

        // A caller's transaction owns its retries. The standalone SQL command can
        // be repeated even if the first insert committed before the connection failed.
        return db.Database.CurrentTransaction is not null || db.Database.GetEnlistedTransaction() is not null ||
            Transaction.Current is not null || ExecutionStrategy.Current is not null
            ? InsertAsync(ct)
            : resilience.ExecuteAsync(token => new ValueTask<int>(InsertAsync(token)), ct).AsTask();
    }

    public Task<(OutboxMessage? Message, Exception? Failure)> ProcessNextAsync(
        TimeProvider clock, Func<OutboxMessage, CancellationToken, Task<Exception?>> process, CancellationToken ct)
    {
        (int Id, PropertyValues OriginalValues, PropertyValues UpdatedValues, Exception? Failure)? processed = null;

        return db.Database.CreateExecutionStrategy().ExecuteAsync<(OutboxMessage?, Exception?)>(async attemptToken =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(attemptToken);
            var processedId = processed?.Id;
            var messages = await db.OutboxMessages.FromSqlInterpolated($"""
                SELECT * FROM outbox_messages
                WHERE published_at IS NULL AND failed_at IS NULL
                  AND (CAST({processedId} AS integer) IS NULL OR id = {processedId})
                  AND (next_attempt_at IS NULL OR next_attempt_at <= {clock.GetUtcNow()})
                ORDER BY id
                LIMIT 1
                FOR UPDATE SKIP LOCKED
                """).ToListAsync(attemptToken);
            var message = messages.FirstOrDefault();
            if (message is null)
                return (null, null);

            var entry = db.Entry(message);
            if (processed is { } prior)
            {
                // Reapply the result only if the row still matches its state before publication.
                var currentValues = entry.CurrentValues;
                if (currentValues.Properties.Any(property => !Equals(currentValues[property], prior.OriginalValues[property])))
                    return (null, null);

                currentValues.SetValues(prior.UpdatedValues);
            }
            else
            {
                var originalValues = entry.OriginalValues.Clone();
                var failure = await process(message, attemptToken);
                processed = (message.Id, originalValues, entry.CurrentValues.Clone(), failure);
            }

            await db.SaveChangesAsync(attemptToken);
            await transaction.CommitAsync(attemptToken);
            return (message, processed.Value.Failure);
        }, ct);
    }
}
