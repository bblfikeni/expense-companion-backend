using System.Text.Json;
using Companion.Data.Repositories;
using Companion.Data.Models;
using Companion.Events;
using Companion.Messaging;

namespace Companion.Api.Services;

public sealed class OutboxPublisher(
    IServiceScopeFactory scopeFactory,
    ICompanionMessageBus messageBus,
    CompanionMessagingOptions messagingOptions,
    TimeProvider clock,
    ILogger<OutboxPublisher> logger) : BackgroundService
{
    private const int MaxAttempts = 10;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var pollingInterval = TimeSpan.FromMilliseconds(messagingOptions.OutboxPollingIntervalMilliseconds);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var repository = scope.ServiceProvider.GetRequiredService<OutboxRepository>();
                var published = await PublishNextAsync(repository, stoppingToken);
                if (!published)
                    await Task.Delay(pollingInterval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Outbox publishing failed. Retained messages will be retried or quarantined.");
                await Task.Delay(pollingInterval, stoppingToken);
            }
        }
    }

    private async Task<bool> PublishNextAsync(OutboxRepository repository, CancellationToken ct)
    {
        var (message, failure) = await repository.ProcessNextAsync(clock, PublishAndUpdateAsync, ct);
        if (message is null)
            return false;

        if (failure is null)
            logger.LogInformation("Published outbox message {OutboxMessageId} of type {MessageType} for event {EventId}.",
                message.Id, message.Type, message.EventId);
        else if (message.FailedAt is not null)
            logger.LogError(failure, "Quarantined outbox message {OutboxMessageId} for event {EventId} after {Attempts} attempt(s).",
                message.Id, message.EventId, message.Attempts);
        else
            logger.LogWarning(failure, "Outbox message {OutboxMessageId} for event {EventId} will retry at {NextAttemptAt}.",
                message.Id, message.EventId, message.NextAttemptAt);

        return true;
    }

    private async Task<Exception?> PublishAndUpdateAsync(OutboxMessage message, CancellationToken ct)
    {
        try
        {
            await PublishAsync(message, ct);
        }
        catch (Exception exception) when (!ct.IsCancellationRequested)
        {
            message.Attempts++;
            var now = clock.GetUtcNow();
            var permanentFailure = exception is JsonException or UnsupportedOutboxMessageException;
            var retryUntilPublished = message.Type is nameof(ReceiptUploadedEvent) or nameof(ContactMessageSubmittedEvent);
            message.FailedAt = permanentFailure || (!retryUntilPublished && message.Attempts >= MaxAttempts) ? now : null;
            message.NextAttemptAt = message.FailedAt is null
                ? now.AddSeconds(Math.Min(300, Math.Pow(2, message.Attempts - 1)))
                : null;
            return exception;
        }

        message.PublishedAt = clock.GetUtcNow();
        message.NextAttemptAt = null;
        if (message.Type == nameof(ContactMessageSubmittedEvent))
            message.Payload = "{}";
        return null;
    }

    private Task PublishAsync(OutboxMessage message, CancellationToken cancellationToken)
        => message.Type switch
        {
            nameof(EmailVerificationRequested) =>
                messageBus.PublishAsync(Deserialize<EmailVerificationRequested>(message.Payload), cancellationToken),
            nameof(PasswordResetRequested) =>
                messageBus.PublishAsync(Deserialize<PasswordResetRequested>(message.Payload), cancellationToken),
            nameof(ContactMessageSubmittedEvent) => PublishContactAsync(message, cancellationToken),
            nameof(ReceiptUploadedEvent) =>
                messageBus.PublishAsync(Deserialize<ReceiptUploadedEvent>(message.Payload), cancellationToken),
            _ => throw new UnsupportedOutboxMessageException(message.Type),
        };

    private Task PublishContactAsync(OutboxMessage message, CancellationToken cancellationToken)
    {
        var submission = Deserialize<ContactMessageSubmittedEvent>(message.Payload);
        if (submission.EventId == Guid.Empty || (message.EventId is { } eventId && eventId != submission.EventId))
            throw new JsonException("Invalid contact message event ID.");

        message.EventId = submission.EventId;
        return messageBus.PublishAsync(submission, cancellationToken);
    }

    private static T Deserialize<T>(string payload)
        where T : class
        => JsonSerializer.Deserialize<T>(payload, JsonOptions)
            ?? throw new JsonException($"Outbox payload for '{typeof(T).Name}' was empty.");

    private sealed class UnsupportedOutboxMessageException(string messageType)
        : Exception($"Unsupported outbox message type '{messageType}'.");
}
