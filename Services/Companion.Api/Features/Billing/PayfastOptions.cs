using System.Net;

namespace Companion.Api.Features.Billing;

internal sealed class PayfastOptions
{
    public const string SectionName = "Payfast";

    public bool Enabled { get; set; }
    public bool Sandbox { get; set; } = true;
    public string MerchantId { get; set; } = "";
    public string MerchantKey { get; set; } = "";
    public string Passphrase { get; set; } = "";
    public string TokenEncryptionKey { get; set; } = "";
    public string ReturnUrl { get; set; } = "";
    public string CancelUrl { get; set; } = "";
    public string NotifyUrl { get; set; } = "";
    public int MonthlyAmountCents { get; set; }
    public int AnnualAmountCents { get; set; }
    public string[] NotificationNetworks { get; set; } = [];
    public string[]? TrustedProxies { get; set; }
    public int CheckoutTtlMinutes { get; set; } = 30;
    public Guid[] ReconcilerProfileIds { get; set; } = [];

    public string Host => Sandbox ? "https://sandbox.payfast.co.za" : "https://www.payfast.co.za";

    public void Validate()
    {
        if (!Enabled) return;
        if (MerchantId.Length != 8 || !MerchantId.All(char.IsAsciiDigit) || string.IsNullOrWhiteSpace(MerchantKey) ||
            string.IsNullOrWhiteSpace(Passphrase) || MonthlyAmountCents < 500 || AnnualAmountCents < 500 ||
            !Https(ReturnUrl) || !Https(CancelUrl) || !Https(NotifyUrl) || NotificationNetworks.Length == 0 ||
            NotificationNetworks.Any(value => !System.Net.IPNetwork.TryParse(value, out var network) || network.PrefixLength == 0))
            throw new InvalidOperationException("Enabled Payfast billing requires merchant settings, prices, HTTPS URLs and valid notification network settings.");
        if (CheckoutTtlMinutes <= 0 || ReconcilerProfileIds.Contains(Guid.Empty))
            throw new InvalidOperationException("Payfast requires a positive checkout TTL and valid billing operator profile IDs.");
        Span<byte> key = stackalloc byte[32];
        if (!Convert.TryFromBase64String(TokenEncryptionKey, key, out var keyLength) || keyLength != key.Length)
            throw new InvalidOperationException("Payfast:TokenEncryptionKey must be a Base64-encoded 32-byte key.");
    }

    public bool IsNotificationSource(IPAddress? remote)
    {
        if (remote is null) return false;
        var address = remote.IsIPv4MappedToIPv6 ? remote.MapToIPv4() : remote;
        return NotificationNetworks.Any(value => System.Net.IPNetwork.Parse(value).Contains(address));
    }

    private static bool Https(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(uri.UserInfo) && string.IsNullOrEmpty(uri.Fragment);
}
