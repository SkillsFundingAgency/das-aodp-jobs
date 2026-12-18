namespace SFA.DAS.AODP.Jobs.Interfaces;

public interface IBlobStorageFileService
{
    Task<Stream> DownloadFileAsync(string container, string blobPath, CancellationToken cancellationToken = default);

    /// <summary>
    /// Copies a blob to a new path in the same container by downloading and re-uploading it.
    /// Throws if the destination already exists or the copy fails.
    /// </summary>
    Task CopyFileAsync(string container, string sourcePath, string destinationPath, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes a blob if it exists.
    /// </summary>
    Task<bool> DeleteFileAsync(string container, string blobPath, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the blob's LastModified time (UTC). This changes when the blob's content, metadata or
    /// properties are written, but not when blob index tags are set (e.g. by Defender scans).
    /// Throws if the blob doesn't exist.
    /// </summary>
    Task<DateTimeOffset> GetLastModifiedAsync(string container, string blobPath, CancellationToken cancellationToken = default);
}
