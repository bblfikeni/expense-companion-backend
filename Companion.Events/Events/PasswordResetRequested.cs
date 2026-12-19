namespace Companion.Events;

/// <summary>
/// Fired when a confirmed profile requests a password reset.
/// The transactional outbox carries the recipient and code for Notification delivery.
/// </summary>
public sealed class PasswordResetRequested
{
    public Guid ProfilePublicId { get; init; }

    public string Email { get; init; } = string.Empty;

    public string OtpCode { get; init; } = string.Empty;

    public DateTimeOffset ExpiresAtUtc { get; init; }

    public Guid EventId { get; init; }

    public DateTimeOffset OccurredAtUtc { get; init; }

    public string? CorrelationId { get; init; }
}
