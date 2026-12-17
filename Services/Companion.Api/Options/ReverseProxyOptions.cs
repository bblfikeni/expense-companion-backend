using System.Net;

namespace Companion.Api.Options;

internal sealed class ReverseProxyOptions
{
    public const string SectionName = "ReverseProxy";

    public string? TrustedProxyAddresses { get; set; }
    public string[]? TrustedProxies { get; set; }

    public IReadOnlyList<IPAddress> GetTrustedProxies(string[]? legacyProxies)
    {
        var addresses = string.IsNullOrWhiteSpace(TrustedProxyAddresses)
            ? TrustedProxies ?? legacyProxies ?? []
            : TrustedProxyAddresses.Split(',', StringSplitOptions.TrimEntries);
        var proxies = new List<IPAddress>(addresses.Length);
        foreach (var address in addresses)
        {
            if (!IPAddress.TryParse(address, out var proxy))
                throw new InvalidOperationException("ReverseProxy trusted proxy settings must contain only exact proxy IP addresses.");
            proxies.Add(proxy);
        }

        return proxies;
    }
}
