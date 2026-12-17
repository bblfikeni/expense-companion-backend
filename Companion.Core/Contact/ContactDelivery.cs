using System.Net.Mail;
using System.Security.Cryptography;
using System.Text.Json;

namespace Companion.Core.Contact;

public sealed record ContactMessage(string Name, string Email, string Message);

public sealed class ContactDelivery
{
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private readonly byte[] _key = [];

    public ContactDelivery(string? recipient, string? encryptionKey)
    {
        if (string.IsNullOrWhiteSpace(recipient) && string.IsNullOrWhiteSpace(encryptionKey))
            return;

        if (!MailAddress.TryCreate(recipient, out var address) || address.Address != recipient)
            throw new InvalidOperationException("Contact:Recipient must be a single support email address.");

        _key = new byte[32];
        if (!Convert.TryFromBase64String(encryptionKey ?? string.Empty, _key, out var length) || length != _key.Length)
            throw new InvalidOperationException("Contact:EncryptionKey must be a Base64-encoded 32-byte key.");

        Recipient = address.Address;
    }

    public string? Recipient { get; }

    public string Protect(Guid eventId, ContactMessage message)
    {
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(message);
        var payload = new byte[NonceSize + TagSize + plaintext.Length];
        var nonce = payload.AsSpan(0, NonceSize);
        RandomNumberGenerator.Fill(nonce);

        using var aes = new AesGcm(_key, TagSize);
        aes.Encrypt(nonce, plaintext, payload.AsSpan(NonceSize + TagSize), payload.AsSpan(NonceSize, TagSize), eventId.ToByteArray());
        return Convert.ToBase64String(payload);
    }

    public ContactMessage Unprotect(Guid eventId, string protectedMessage)
    {
        var payload = Convert.FromBase64String(protectedMessage);
        if (payload.Length <= NonceSize + TagSize)
            throw new CryptographicException("Invalid contact message payload.");

        var plaintext = new byte[payload.Length - NonceSize - TagSize];
        using var aes = new AesGcm(_key, TagSize);
        aes.Decrypt(payload.AsSpan(0, NonceSize), payload.AsSpan(NonceSize + TagSize),
            payload.AsSpan(NonceSize, TagSize), plaintext, eventId.ToByteArray());
        return JsonSerializer.Deserialize<ContactMessage>(plaintext)
            ?? throw new CryptographicException("Invalid contact message payload.");
    }
}
