using Companion.Core.Interfaces;

namespace Companion.Api.Features.Images;

public sealed class ImageOptions
{
    public const string SectionName = "Images";
    internal const int MaximumBytes = IImageStore.MaximumImageBytes;

    public int MaxBytes { get; set; } = MaximumBytes;
    public int CacheMaxAgeSeconds { get; set; } = 300;
    public int DraftRetentionDays { get; set; } = 7;
    public int DraftCleanupIntervalMinutes { get; set; } = 60;
    public int DraftCleanupBatchSize { get; set; } = 100;

    public void Validate()
    {
        if (MaxBytes is <= 0 or > MaximumBytes)
            throw new InvalidOperationException($"Images:MaxBytes must be between 1 and {MaximumBytes}.");
        if (CacheMaxAgeSeconds < 0)
            throw new InvalidOperationException("Images:CacheMaxAgeSeconds must be non-negative.");
        if (DraftRetentionDays is < 1 or > 3650)
            throw new InvalidOperationException("Images:DraftRetentionDays must be between 1 and 3650.");
        if (DraftCleanupIntervalMinutes is < 1 or > 1440)
            throw new InvalidOperationException("Images:DraftCleanupIntervalMinutes must be between 1 and 1440.");
        if (DraftCleanupBatchSize is < 1 or > 500)
            throw new InvalidOperationException("Images:DraftCleanupBatchSize must be between 1 and 500.");
    }
}
