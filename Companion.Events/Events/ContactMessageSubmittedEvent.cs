namespace Companion.Events;

public sealed record ContactMessageSubmittedEvent(Guid EventId, DateTimeOffset OccurredAtUtc, string CorrelationId, string ProtectedMessage);
