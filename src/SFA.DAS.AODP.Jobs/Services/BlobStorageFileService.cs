using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using SFA.DAS.AODP.Infrastructure.Services;
using SFA.DAS.AODP.Jobs.Interfaces;

namespace SFA.DAS.AODP.Jobs.Services;

public sealed class BlobStorageFileService : IBlobStorageFileService
{
    private readonly BlobServiceClient _blobServiceClient;
    private readonly IDelayService _delayService;

    //Retry settings for accessing blob storage
    //May be waiting for scan to complete, or transient issue with blob storage
    private const int MaxAttempts = 7;//Maximum of 126 seconds delay
    private static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(2);


    public BlobStorageFileService(
        BlobServiceClient blobServiceClient,
        IDelayService delayService)
    {
        _blobServiceClient = blobServiceClient;
        _delayService = delayService;
    }

    public async Task<Stream> DownloadFileAsync(
    string container,
    string blobPath,
    CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(container))
            throw new ArgumentException("Container name must be provided.", nameof(container));

        if (string.IsNullOrWhiteSpace(blobPath))
            throw new ArgumentException("Blob path must be provided.", nameof(blobPath));

        var containerClient = _blobServiceClient.GetBlobContainerClient(container);
        var blobClient = containerClient.GetBlobClient(blobPath);

        var delay = InitialDelay;

        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            try
            {
                return await blobClient.OpenReadAsync(cancellationToken: cancellationToken);
            }
            catch (Azure.RequestFailedException ex)
                when (ex.ErrorCode == "BlobNotFound")
            {
                if (attempt == MaxAttempts)
                {
                    throw new InvalidOperationException(
                        $"File did not appear in storage after {MaxAttempts} attempts. Path: {container}/{blobPath}",
                        ex);
                }

                await _delayService.DelayAsync(delay, cancellationToken);

                // Exponential backoff
                delay = TimeSpan.FromSeconds(delay.TotalSeconds * 2);
            }
        }

        throw new InvalidOperationException(
            $"Failed to download file from storage. Path: {container}/{blobPath}");
    }

    public async Task CopyFileAsync(
        string container,
        string sourcePath,
        string destinationPath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(container))
            throw new ArgumentException("Container name must be provided.", nameof(container));

        if (string.IsNullOrWhiteSpace(sourcePath))
            throw new ArgumentException("Source path must be provided.", nameof(sourcePath));

        if (string.IsNullOrWhiteSpace(destinationPath))
            throw new ArgumentException("Destination path must be provided.", nameof(destinationPath));

        var containerClient = _blobServiceClient.GetBlobContainerClient(container);
        var source = containerClient.GetBlobClient(sourcePath);
        var destination = containerClient.GetBlobClient(destinationPath);

        await using var content = await source.OpenReadAsync(new BlobOpenReadOptions(allowModifications: false), cancellationToken);
        await destination.UploadAsync(content, overwrite: false, cancellationToken);
    }

    public async Task<bool> DeleteFileAsync(
        string container,
        string blobPath,
    CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(container))
            throw new ArgumentException("Container name must be provided.", nameof(container));

        if (string.IsNullOrWhiteSpace(blobPath))
            throw new ArgumentException("Blob path must be provided.", nameof(blobPath));

        var blobClient = _blobServiceClient
            .GetBlobContainerClient(container)
            .GetBlobClient(blobPath);

        var response = await blobClient.DeleteIfExistsAsync(cancellationToken: cancellationToken);
        return response.Value;
    }

    public async Task<DateTimeOffset> GetLastModifiedAsync(
        string container,
        string blobPath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(container))
            throw new ArgumentException("Container name must be provided.", nameof(container));

        if (string.IsNullOrWhiteSpace(blobPath))
            throw new ArgumentException("Blob path must be provided.", nameof(blobPath));

        var blobClient = _blobServiceClient
            .GetBlobContainerClient(container)
            .GetBlobClient(blobPath);

        var properties = await blobClient.GetPropertiesAsync(cancellationToken: cancellationToken);
        return properties.Value.LastModified;
    }
}