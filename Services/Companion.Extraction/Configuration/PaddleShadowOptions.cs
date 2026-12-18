namespace Companion.Extraction.Configuration;

public sealed class PaddleShadowOptions
{
    public const string SectionName = "Extraction:PaddleShadow";
    private const int MaximumPageTimeoutSeconds = 60;
    private const int ImageReadAllowanceSeconds = 30;
    internal static readonly TimeSpan ClaimLease = TimeSpan.FromSeconds(
        ExtractionOptions.ApiMaximumImagesPerExpense * MaximumPageTimeoutSeconds + ImageReadAllowanceSeconds + 60);
    public bool Enabled { get; set; }
    public string Endpoint { get; set; } = "http://paddle-ocr:8080";
    public int PageTimeoutSeconds { get; set; } = 30;
    public int PollIntervalSeconds { get; set; } = 5;

    internal TimeSpan AttemptBudget(int pageCount) => TimeSpan.FromSeconds(pageCount * PageTimeoutSeconds + ImageReadAllowanceSeconds);

    public void Validate()
    {
        if (!Uri.TryCreate(Endpoint, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0 ||
            uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidOperationException("Extraction:PaddleShadow:Endpoint must be an HTTP or HTTPS origin for the self-hosted service.");
        if (PageTimeoutSeconds is < 1 or > MaximumPageTimeoutSeconds || PollIntervalSeconds is < 1 or > 3600)
            throw new InvalidOperationException("Extraction:PaddleShadow requires a page timeout from 1 to 60 seconds and a poll interval from 1 to 3600 seconds.");
    }
}
