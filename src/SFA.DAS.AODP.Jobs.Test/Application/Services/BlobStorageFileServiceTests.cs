using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using SFA.DAS.AODP.Infrastructure.Services;
using System.Text;
using Xunit;

namespace SFA.DAS.AODP.Jobs.UnitTests.Application.Services;

public class BlobStorageFileServiceTests
{
    [Fact]
    public async Task DownloadFileAsync_ThrowsArgumentException_WhenContainerNameIsNull()
    {
        var blobServiceClient = new Mock<BlobServiceClient>();
        var service = new BlobStorageFileService(blobServiceClient.Object, new Mock<IDelayService>().Object);

        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => service.DownloadFileAsync(null!, "file.xlsx", CancellationToken.None));

        Assert.Equal("container", ex.ParamName);
    }

    [Fact]
    public async Task DownloadFileAsync_ThrowsArgumentException_WhenBlobPathIsNull()
    {
        var blobServiceClient = new Mock<BlobServiceClient>();
        var service = new BlobStorageFileService(blobServiceClient.Object, new Mock<IDelayService>().Object);

        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => service.DownloadFileAsync("container", null!, CancellationToken.None));

        Assert.Equal("blobPath", ex.ParamName);
    }


    [Fact]
    public async Task DownloadFileAsync_ThrowsArgumentException_WhenLogicalPathIsWhitespace()
    {
        // Arrange
        var blobServiceClient = new Mock<BlobServiceClient>();
        var service = new BlobStorageFileService(blobServiceClient.Object, new Mock<IDelayService>().Object);

        // Act & Assert
        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => service.DownloadFileAsync("   ", " ", CancellationToken.None));

        Assert.Equal("container", ex.ParamName);
    }

    [Fact]
    public async Task DownloadFileAsync_ReturnsStream_WhenBlobExists()
    {
        var expectedBytes = Encoding.UTF8.GetBytes("hello world");
        var blobStream = new MemoryStream(expectedBytes);

        var blobClient = new Mock<BlobClient>();

        blobClient
            .Setup(b => b.OpenReadAsync())
            .ReturnsAsync(blobStream);

        var containerClient = new Mock<BlobContainerClient>();
        containerClient
            .Setup(c => c.GetBlobClient("defunding-list.xlsx"))
            .Returns(blobClient.Object);

        var blobServiceClient = new Mock<BlobServiceClient>();
        blobServiceClient
            .Setup(s => s.GetBlobContainerClient("imports"))
            .Returns(containerClient.Object);

        var service = new BlobStorageFileService(blobServiceClient.Object, new Mock<IDelayService>().Object);

        using var result = await service.DownloadFileAsync(
            "imports",
            "defunding-list.xlsx",
            CancellationToken.None);

        using var ms = new MemoryStream();
        await result.CopyToAsync(ms);

        Assert.Equal(expectedBytes, ms.ToArray());
    }

    [Fact]
    public async Task DownloadFileAsync_RetriesAndThrows_WhenBlobNeverAppears()
    {
        var blobClient = new Mock<BlobClient>();
        blobClient
            .Setup(b => b.OpenReadAsync())
            .ThrowsAsync(new RequestFailedException(404, "Blob not found", "BlobNotFound", null));

        var containerClient = new Mock<BlobContainerClient>();
        containerClient
            .Setup(c => c.GetBlobClient(It.IsAny<string>()))
            .Returns(blobClient.Object);

        var blobServiceClient = new Mock<BlobServiceClient>();
        blobServiceClient
            .Setup(s => s.GetBlobContainerClient("imports"))
            .Returns(containerClient.Object);

        var delayServiceMock = new Mock<IDelayService>();
        delayServiceMock
            .Setup(d => d.DelayAsync(It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var service = new BlobStorageFileService(blobServiceClient.Object, delayServiceMock.Object);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.DownloadFileAsync("imports", "missing.xlsx", CancellationToken.None));

        Assert.Contains("did not appear in storage", ex.Message);
    }

    [Fact]
    public async Task CopyFileAsync_UploadsSourceContentToDestination()
    {
        var (blobServiceClient, _, destinationBlob) = SetupCopy("approved content");
        string? uploaded = null;
        destinationBlob
            .Setup(b => b.UploadAsync(It.IsAny<Stream>(), false, It.IsAny<CancellationToken>()))
            .Callback<Stream, bool, CancellationToken>((s, _, _) => uploaded = new StreamReader(s).ReadToEnd())
            .ReturnsAsync(Mock.Of<Azure.Response<BlobContentInfo>>());

        var service = new BlobStorageFileService(blobServiceClient.Object, new Mock<IDelayService>().Object);

        await service.CopyFileAsync("container", "approved.csv", "imported/approved.20261130-141500.csv", CancellationToken.None);

        Assert.Equal("approved content", uploaded);
        destinationBlob.Verify(b => b.UploadAsync(It.IsAny<Stream>(), false, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CopyFileAsync_Throws_WhenUploadFails()
    {
        var (blobServiceClient, _, destinationBlob) = SetupCopy("approved content");
        destinationBlob
            .Setup(b => b.UploadAsync(It.IsAny<Stream>(), false, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RequestFailedException(409, "The specified blob already exists."));

        var service = new BlobStorageFileService(blobServiceClient.Object, new Mock<IDelayService>().Object);

        await Assert.ThrowsAsync<RequestFailedException>(
            () => service.CopyFileAsync("container", "approved.csv", "imported/approved.20261130-141500.csv", CancellationToken.None));
    }

    [Theory]
    [InlineData(null, "a.csv", "b.csv", "container")]
    [InlineData("container", null, "b.csv", "sourcePath")]
    [InlineData("container", "a.csv", null, "destinationPath")]
    public async Task CopyFileAsync_ThrowsArgumentException_WhenArgumentMissing(
        string? container, string? source, string? destination, string expectedParam)
    {
        var service = new BlobStorageFileService(new Mock<BlobServiceClient>().Object, new Mock<IDelayService>().Object);

        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => service.CopyFileAsync(container!, source!, destination!, CancellationToken.None));

        Assert.Equal(expectedParam, ex.ParamName);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeleteFileAsync_ReturnsWhetherBlobWasDeleted(bool deleted)
    {
        var blobClient = new Mock<BlobClient>();
        blobClient
            .Setup(b => b.DeleteIfExistsAsync(It.IsAny<DeleteSnapshotsOption>(), It.IsAny<BlobRequestConditions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Response.FromValue(deleted, Mock.Of<Response>()));

        var containerClient = new Mock<BlobContainerClient>();
        containerClient.Setup(c => c.GetBlobClient("approved.csv")).Returns(blobClient.Object);

        var blobServiceClient = new Mock<BlobServiceClient>();
        blobServiceClient.Setup(s => s.GetBlobContainerClient("container")).Returns(containerClient.Object);

        var service = new BlobStorageFileService(blobServiceClient.Object, new Mock<IDelayService>().Object);

        var result = await service.DeleteFileAsync("container", "approved.csv", CancellationToken.None);

        Assert.Equal(deleted, result);
        blobClient.Verify(b => b.DeleteIfExistsAsync(
            It.IsAny<DeleteSnapshotsOption>(), It.IsAny<BlobRequestConditions>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(null, "a.csv", "container")]
    [InlineData("container", null, "blobPath")]
    public async Task DeleteFileAsync_ThrowsArgumentException_WhenArgumentMissing(
        string? container, string? blobPath, string expectedParam)
    {
        var service = new BlobStorageFileService(new Mock<BlobServiceClient>().Object, new Mock<IDelayService>().Object);

        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => service.DeleteFileAsync(container!, blobPath!, CancellationToken.None));

        Assert.Equal(expectedParam, ex.ParamName);
    }

    [Fact]
    public async Task GetLastModifiedAsync_ReturnsBlobLastModified()
    {
        var lastModified = new DateTimeOffset(2026, 12, 8, 16, 18, 15, TimeSpan.Zero);
        var properties = BlobsModelFactory.BlobProperties(lastModified: lastModified);

        var blob = new Mock<BlobClient>();
        blob
            .Setup(b => b.GetPropertiesAsync(It.IsAny<BlobRequestConditions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Azure.Response.FromValue(properties, Mock.Of<Azure.Response>()));

        var containerClient = new Mock<BlobContainerClient>();
        containerClient.Setup(c => c.GetBlobClient("approved.csv")).Returns(blob.Object);

        var blobServiceClient = new Mock<BlobServiceClient>();
        blobServiceClient.Setup(s => s.GetBlobContainerClient("container")).Returns(containerClient.Object);

        var service = new BlobStorageFileService(blobServiceClient.Object, new Mock<IDelayService>().Object);

        var result = await service.GetLastModifiedAsync("container", "approved.csv", CancellationToken.None);

        Assert.Equal(lastModified, result);
    }

    [Theory]
    [InlineData(null, "approved.csv", "container")]
    [InlineData("container", null, "blobPath")]
    public async Task GetLastModifiedAsync_ThrowsArgumentException_WhenArgumentMissing(string? container, string? blobPath, string expectedParam)
    {
        var service = new BlobStorageFileService(new Mock<BlobServiceClient>().Object, new Mock<IDelayService>().Object);

        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => service.GetLastModifiedAsync(container!, blobPath!, CancellationToken.None));

        Assert.Equal(expectedParam, ex.ParamName);
    }

    private static (Mock<BlobServiceClient>, Mock<BlobClient>, Mock<BlobClient>) SetupCopy(string sourceContent)
    {
        var sourceBlob = new Mock<BlobClient>();
        sourceBlob
            .Setup(b => b.OpenReadAsync(It.IsAny<BlobOpenReadOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MemoryStream(Encoding.UTF8.GetBytes(sourceContent)));

        var destinationBlob = new Mock<BlobClient>();

        var containerClient = new Mock<BlobContainerClient>();
        containerClient.Setup(c => c.GetBlobClient("approved.csv")).Returns(sourceBlob.Object);
        containerClient.Setup(c => c.GetBlobClient(It.Is<string>(p => p.StartsWith("imported/")))).Returns(destinationBlob.Object);

        var blobServiceClient = new Mock<BlobServiceClient>();
        blobServiceClient.Setup(s => s.GetBlobContainerClient("container")).Returns(containerClient.Object);

        return (blobServiceClient, sourceBlob, destinationBlob);
    }
}
