namespace Companion.Core.Interfaces;

public interface IImageStore
{
    public const int MaximumImageBytes = 5 * 1024 * 1024;

    Task<ImageStoreResult<ImageMetadata>> SaveAsync(Guid profileId, Guid expenseId, string contentType, byte[] content, int width, int height, string? label = null, int? pageNo = null, CancellationToken cancellationToken = default, bool appendOnly = false);
    Task<ImageStoreResult<ImageMetadata>> UpdateAsync(Guid profileId, Guid expenseId, Guid imageId, bool updateLabel, string? label, int? pageNo = null, CancellationToken cancellationToken = default);
    Task<ImageStoreResult<IReadOnlyList<ImageMetadata>>> ListAsync(Guid profileId, Guid expenseId, CancellationToken cancellationToken = default);
    Task<ImageStoreResult<IReadOnlyList<UploadedImageMetadata>>> ListUploadedAsync(Guid profileId, Guid? before, int take, CancellationToken cancellationToken = default, Guid? workspaceId = null);
    Task<ImageStoreResult<ImageContent>> GetAsync(Guid profileId, Guid expenseId, Guid imageId, CancellationToken cancellationToken = default);
    Task<ImageStoreStatus> DeleteAsync(Guid profileId, Guid expenseId, Guid imageId, CancellationToken cancellationToken = default);

    /// <summary>Reads an image belonging to a submitted expense for the internal OCR worker.</summary>
    Task<byte[]?> ReadSubmittedImageAsync(Guid expenseId, Guid imageId, CancellationToken cancellationToken);

    /// <summary>Expires a batch of inactive, unsubmitted drafts and removes their stored images.</summary>
    Task<int> ExpireAbandonedDraftsAsync(DateTimeOffset inactiveBefore, int batchSize, CancellationToken cancellationToken);
}
