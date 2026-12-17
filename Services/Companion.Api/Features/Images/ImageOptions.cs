namespace Companion.Api.Features.Images;

public sealed class ImageOptions
{
    public const string SectionName = "Images";
    internal const int MaximumBytes = 5 * 1024 * 1024;

    public int MaxBytes { get; set; } = MaximumBytes;
    public int CacheMaxAgeSeconds { get; set; } = 300;

    public void Validate()
    {
        if (MaxBytes is <= 0 or > MaximumBytes)
            throw new InvalidOperationException($"Images:MaxBytes must be between 1 and {MaximumBytes}.");
        if (CacheMaxAgeSeconds < 0)
            throw new InvalidOperationException("Images:CacheMaxAgeSeconds must be non-negative.");
    }
}
