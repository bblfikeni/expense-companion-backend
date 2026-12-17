namespace Companion.Api.Options;

internal sealed class CorsSettings
{
    public const string SectionName = "Cors";

    public string? AllowedOrigins { get; set; }

    public string[] GetAllowedOrigins(bool production)
    {
        if (AllowedOrigins is null)
            throw new InvalidOperationException("Cors:AllowedOrigins is required.");

        var origins = AllowedOrigins.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        foreach (var origin in origins)
        {
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) ||
                uri.Scheme is not ("http" or "https") || uri.Host.Length == 0 || uri.UserInfo.Length != 0 ||
                origin.IndexOf('/', uri.Scheme.Length + 3) >= 0 || origin.Contains('\\') ||
                uri.Query.Length != 0 || uri.Fragment.Length != 0)
                throw new InvalidOperationException("Cors:AllowedOrigins must contain HTTP or HTTPS origins with no credentials, path, query or fragment.");

            if (production && (uri.Scheme != "https" || uri.IsLoopback))
                throw new InvalidOperationException("Cors:AllowedOrigins must contain HTTPS origins outside loopback in Production.");
        }

        return origins;
    }
}
