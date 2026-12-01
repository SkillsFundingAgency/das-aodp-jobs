namespace SFA.DAS.AODP.Jobs.Interfaces;

public interface IBlobStorageFileService
{
    Task<Stream> DownloadFileAsync(string container, string blobPath,  CancellationToken cancellationToken = default);

    /// <summary>
    /// Copies a blob to a new path in the same container and waits for the copy to complete.
    /// Throws if the copy does not finish successfully.
    /// </summary>
    Task CopyFileAsync(string container, string sourcePath, string destinationPath, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes a blob if it exists.
    /// </summary>
    Task<bool> DeleteFileAsync(string container, string blobPath, CancellationToken cancellationToken = default);
}
