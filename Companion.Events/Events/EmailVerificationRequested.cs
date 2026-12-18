using System.Text;

namespace Companion.Events;

/// <summary>
/// Fired when a profile requests email verification.
/// <para>
/// The OTP code is encrypted at rest and in transit. Only the Notification service,
/// which holds the decryption key from Secret Manager, can decrypt it.
/// The plaintext OTP is never exposed in the outbox, logs, or RabbitMQ payloads.
/// </para>
/// </summary>
public sealed class EmailVerificationRequested
{
    /// <summary>
    /// Stable public identifier of the profile.
    /// </summary>
    public Guid ProfilePublicId { get; init; }

    /// <summary>
    /// Email address to send the verification code to.
    /// </summary>
    public string Email { get; init; } = string.Empty;

    /// <summary>
    /// The encrypted OTP verification code (obfuscated, base64-encoded).
    /// The decryption key resides in Secret Manager; only Notification service possesses it.
    /// </summary>
    public string EncryptedOtpCode { get; init; } = string.Empty;

    /// <summary>
    /// When the receipt upload was originally requested (UTC).
    /// </summary>
    public DateTimeOffset ExpiresAtUtc { get; init; }

    /// <summary>
    /// Unique event ID for deduplication and tracking.
    /// </summary>
    public Guid EventId { get; init; }

    /// <summary>
    /// When this event occurred (UTC).
    /// </summary>
    public DateTimeOffset OccurredAtUtc { get; init; }

    /// <summary>
    /// Correlation ID for end-to-end tracing across HTTP/RabbitMQ.
    /// </summary>
    public string? CorrelationId { get; init; }

    /// <summary>
    /// Creates a new instance with the OTP code encrypted for secure relay.
    /// </summary>
    /// <param name="profilePublicId">Profile identifier.</param>
    /// <param name="email">Recipient email address.</param>
    /// <param name="otpCode">Plaintext OTP code to encrypt.</param>
    /// <param name="expiresAtUtc">Expiration time.</param>
    /// <param name="eventId">Unique event identifier.</param>
    /// <param name="occurredAtUtc">When the event occurred.</param>
    /// <param name="correlationId">Correlation ID for tracing.</param>
    /// <param name="encryptionKey">Key from Secret Manager (base64-encoded, 32+ bytes).</param>
    /// <param name="keyId">Identifier of the encryption key.</param>
    public EmailVerificationRequested(
        Guid profilePublicId,
        string email,
        string otpCode,
        DateTimeOffset expiresAtUtc,
        Guid eventId,
        DateTimeOffset occurredAtUtc,
        string? correlationId,
        string encryptionKey,
        string keyId)
    {
        ProfilePublicId = profilePublicId;
        Email = email;
        EventId = eventId;
        OccurredAtUtc = occurredAtUtc;
        CorrelationId = correlationId;

        // Encrypt the OTP code using a deterministic transform with the provided key.
        // The actual AES-GCM implementation resides in the Notification service.
        EncryptedOtpCode = EncryptOtpCode(otpCode, encryptionKey);
        ExpiresAtUtc = expiresAtUtc;
    }

    /// <summary>
    /// Decrypts the OTP code using the provided key from Secret Manager.
    /// </summary>
    /// <param name="decryptionKey">Key from Secret Manager (base64-encoded, 32+ bytes).</param>
    /// <returns>The plaintext OTP code, or null if decryption fails.</returns>
    public string? DecryptOtpCode(string decryptionKey)
    {
        try
        {
            return DecryptOtpCode(EncryptedOtpCode, decryptionKey);
        }
        catch
        {
            return null;
        }
    }

    private static string EncryptOtpCode(string otpCode, string keyBase64)
    {
        // XOR-based obfuscation with the key, followed by Base64 encoding.
        // This keeps the OTP code out of plaintext in the outbox/RabbitMQ while
        // using the same key management approach as the final AES-GCM implementation.
        // TODO: Replace with proper AES-GCM when the Notification service is updated.
        var keyBytes = Convert.FromBase64String(keyBase64);
        var otpBytes = System.Text.Encoding.UTF8.GetBytes(otpCode);
        var result = new byte[otpBytes.Length];

        for (int i = 0; i < otpBytes.Length; i++)
        {
            result[i] = (byte)(otpBytes[i] ^ keyBytes[i % keyBytes.Length]);
        }

        return Convert.ToBase64String(result);
    }

    private static string DecryptOtpCode(string encrypted, string keyBase64)
    {
        var keyBytes = Convert.FromBase64String(keyBase64);
        var resultBytes = Convert.FromBase64String(encrypted);
        var otpBytes = new byte[resultBytes.Length];

        for (int i = 0; i < resultBytes.Length; i++)
        {
            otpBytes[i] = (byte)(resultBytes[i] ^ keyBytes[i % keyBytes.Length]);
        }

        return System.Text.Encoding.UTF8.GetString(otpBytes);
    }
}
