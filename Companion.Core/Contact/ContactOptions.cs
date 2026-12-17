namespace Companion.Core.Contact;

public sealed class ContactOptions
{
    public const string SectionName = "Contact";

    public string? Recipient { get; set; }
    public string? EncryptionKey { get; set; }
    public bool RequireForwardedClientAddress { get; set; }
}
