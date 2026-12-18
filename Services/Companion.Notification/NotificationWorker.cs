using System.Security.Cryptography;
using Companion.Core.Contact;
using Companion.Events;
using Companion.Messaging;

namespace Companion.Notification;

public sealed class NotificationWorker(
    ILogger<NotificationWorker> logger,
    ICompanionMessageBus bus,
    NotificationTemplateRenderer templates,
    IEnumerable<INotificationSender> senders,
    TimeProvider clock,
    WorkerReadiness? readiness = null,
    INotificationDeliveryReporter? deliveryReporter = null,
    ContactDelivery? contactDelivery = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Companion.Notification worker started.");

        var sender = senders.SingleOrDefault();
        if (sender is null)
        {
            logger.LogWarning("""No notification sender is registered. Consumption is disabled; delivery events remain pending.""");
            return;
        }

         // Decryption provider used by the subscription lambdas below.
        var decryptor = new StaticKeyOtpDecryptionProvider(Array.Empty<byte>());

        await using var emailVerificationSubscription = await bus.SubscribeAsync<EmailVerificationRequested>(
            "companion-notification-email-verification",
            (request, ct) =>
            {
                // Decrypt OTP code before rendering template
                string? otpCode = decryptor.Decrypt(request.EncryptedOtpCode);
                if (otpCode is null)
                {
                    logger.LogError("Failed to decrypt OTP code for event {EventId}.", request.EventId);
                    return;
                }
                // Render with decrypted OTP via a helper model
                return ProcessAsync(sender, request.EventId, request.ExpiresAtUtc,
                    () => templates.Render(new EmailVerificationRequestedForRendering
                    {
                        ProfilePublicId = request.ProfilePublicId,
                        Email = request.Email,
                        OtpCode = otpCode,
                        ExpiresAtUtc = request.ExpiresAtUtc,
                        EventId = request.EventId,
                        CorrelationId = request.CorrelationId
                    }), ct);
            },
            stoppingToken);
        await using var passwordResetSubscription = await bus.SubscribeAsync<PasswordResetRequested>(
            "companion-notification-password-reset",
            (request, ct) =>
            {
                // Decrypt OTP code before rendering template
                string? otpCode = decryptor.Decrypt(request.EncryptedOtpCode);
                if (otpCode is null)
                {
                    logger.LogError("Failed to decrypt OTP code for event {EventId}.", request.EventId);
                    return;
                }
                // Render with decrypted OTP via a helper model
                return ProcessAsync(sender, request.EventId, request.ExpiresAtUtc,
                    () => templates.Render(new PasswordResetRequestedForRendering
                    {
                        ProfilePublicId = request.ProfilePublicId,
                        Email = request.Email,
                        OtpCode = otpCode,
                        ExpiresAtUtc = request.ExpiresAtUtc,
                        EventId = request.EventId,
                        CorrelationId = request.CorrelationId
                    }), ct);
            },
            stoppingToken);
        await using var contactSubscription = contactDelivery is { Recipient: { } recipient }
            ? await bus.SubscribeAsync<ContactMessageSubmittedEvent>(
                "companion-notification-contact",
                (request, ct) => ProcessAsync(sender, request.EventId, null,
                    () => templates.RenderContact(recipient, request.EventId,
                        contactDelivery.Unprotect(request.EventId, request.ProtectedMessage)), ct),
                stoppingToken)
            : null;

        using var ready = readiness?.MarkSubscribed();
        logger.LogInformation("Subscribed to notification events.");
        await Task.Delay(Timeout.Infinite, stoppingToken);
    }

    /// <summary>
    /// Provider for decrypting OTP codes from encrypted events.
    /// Uses a static key configured at construction; in production configure via Secret Manager.
    /// </summary>
    public interface OtpDecryptionProvider
    {
        string? Decrypt(string encryptedOtpCode);
    }

    /// <summary>
    /// Decrypts using a static key; returns null if the key is empty (decryption disabled).
    /// </summary>
    private sealed class StaticKeyOtpDecryptionProvider(byte[] key) : OtpDecryptionProvider
    {
        private readonly byte[] _key = key;

        public string? Decrypt(string encryptedOtpCode)
        {
            if (_key.Length == 0) return null;

            try
            {
                var data = Convert.FromBase64String(encryptedOtpCode);
                if (data.Length < 12 + 1 + 16) return null;

                byte[] iv = new byte[12];
                byte[] ciphertext = new byte[data.Length - 12 - 16];
                Buffer.BlockCopy(data, 0, iv, 0, 12);
                Buffer.BlockCopy(data, 12, ciphertext, 0, ciphertext.Length);

                using var aes = Aes.Create();
                aes.Key = _key;
                aes.Mode = CipherMode.GCM;
                aes.GCMTagSize = 128;

                var decryptor = aes.CreateDecryptor(aes.Key, iv);
                var plaintext = decryptor.TransformFinalBlock(ciphertext, 0, ciphertext.Length);
                return Encoding.UTF8.GetString(plaintext);
            }
            catch
            {
                return null;
            }
        }
    }

    private async Task ProcessAsync(
        INotificationSender sender, Guid eventId, DateTimeOffset? expiresAtUtc,
        Func<RenderedNotification> render, CancellationToken ct)
    {
        if (expiresAtUtc <= clock.GetUtcNow())
        {
            logger.LogInformation("Skipped expired notification event {EventId}.", eventId);
            return;
        }

        RenderedNotification notification;
        try
        {
            notification = render();
            await sender.SendAsync(eventId, notification, ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Notification delivery failed for event {EventId}.", eventId);
            throw;
        }
        logger.LogInformation(
            "Delivered notification event {EventId} with subject {Subject}.",
            eventId,
            notification.Subject);

        try
        {
            deliveryReporter?.QueueDelivered(eventId, notification.Subject);
        }
        catch (Exception)
        {
            logger.LogWarning("Could not queue a Discord delivery report for notification event {EventId}.", eventId);
        }
    }
}
