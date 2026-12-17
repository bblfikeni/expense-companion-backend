namespace Companion.Api.Options;

internal sealed class SeqOptions
{
    public const string SectionName = "Seq";

    public string? ServerUrl { get; set; }
    public string? ApiKey { get; set; }

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ServerUrl))
            return;

        if (!Uri.TryCreate(ServerUrl, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.Host.Length == 0 ||
            uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidOperationException("Seq:ServerUrl must be an absolute HTTP or HTTPS URL without credentials or a fragment.");

        if (ApiKey?.Any(character => char.IsWhiteSpace(character) || char.IsControl(character)) == true)
            throw new InvalidOperationException("Seq:ApiKey must not contain whitespace or control characters.");
    }
}
