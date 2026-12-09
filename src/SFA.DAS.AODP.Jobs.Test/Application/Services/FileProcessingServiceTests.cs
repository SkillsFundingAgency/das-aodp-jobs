using SFA.DAS.AODP.Data.Entities.Files;
using SFA.DAS.AODP.Data.Repositories.Jobs;
using SFA.DAS.AODP.Infrastructure.Services;

namespace SFA.DAS.AODP.Jobs.UnitTests.Application.Services;

public class FileProcessingServiceTests
{
    private readonly Mock<IFileRecordRepository> _fileRepo;
    private readonly Mock<IBlobStorageFileService> _blobService;
    private readonly Mock<IJobConfigurationService> _jobService;
    private readonly Mock<ISystemClockService> _clock;
    private readonly Mock<ILogger<FileProcessingService>> _logger;

    private readonly FileProcessingService _service;

    private const string FundingContainer = "funded-qualifications-import";
    private static readonly DateTime MoveTime = new(2026, 11, 30, 14, 15, 0, DateTimeKind.Utc);

    public FileProcessingServiceTests()
    {
        _fileRepo = new Mock<IFileRecordRepository>();
        _blobService = new Mock<IBlobStorageFileService>();
        _jobService = new Mock<IJobConfigurationService>();
        _clock = new Mock<ISystemClockService>();
        _logger = new Mock<ILogger<FileProcessingService>>();

        _service = new FileProcessingService(
            _fileRepo.Object,
            _blobService.Object,
            _jobService.Object,
            _clock.Object,
            _logger.Object);
    }

    [Fact]
    public async Task GetReadyFileAsync_ReturnsNotReady_WhenFileMissing()
    {
        _fileRepo
            .Setup(r => r.GetByCategoryAsync(It.IsAny<FileCategory>()))
            .ReturnsAsync((FileRecord?)null);

        _clock.Setup(c => c.UtcNow).Returns(DateTime.UtcNow);

        var result = await _service.GetReadyFileAsync(
            FileCategory.DefundingList,
            "user",
            Guid.NewGuid(),
            Guid.NewGuid(),
            DateTime.UtcNow,
            CancellationToken.None);

        Assert.False(result.IsReady);
        Assert.False(result.IsTimedOut);
        Assert.Null(result.Stream);
    }

    [Fact]
    public async Task GetReadyFileAsync_ReturnsNotReady_WhenFileNotClean()
    {
        _fileRepo
            .Setup(r => r.GetByCategoryAsync(It.IsAny<FileCategory>()))
            .ReturnsAsync(new FileRecord
            {
                ScanResult = MalwareScanStatus.NotScanned
            });

        _clock.Setup(c => c.UtcNow).Returns(DateTime.UtcNow);

        var result = await _service.GetReadyFileAsync(
            FileCategory.DefundingList,
            "user",
            Guid.NewGuid(),
            Guid.NewGuid(),
            DateTime.UtcNow,
            CancellationToken.None);

        Assert.False(result.IsReady);
        Assert.False(result.IsTimedOut);
        Assert.Null(result.Stream);
        Assert.Null(result.File);
    }

    [Fact]
    public async Task GetReadyFileAsync_ReturnsTimedOut_WhenNotReadyAndOlderThanOneHour()
    {
        _fileRepo
            .Setup(r => r.GetByCategoryAsync(It.IsAny<FileCategory>()))
            .ReturnsAsync((FileRecord?)null);

        var now = DateTime.UtcNow;

        _clock.Setup(c => c.UtcNow).Returns(now);

        var startTime = now.AddHours(-2); // older than 1 hour

        var jobId = Guid.NewGuid();
        var jobRunId = Guid.NewGuid();

        var result = await _service.GetReadyFileAsync(
            FileCategory.DefundingList,
            "user",
            jobId,
            jobRunId,
            startTime,
            CancellationToken.None);

        Assert.False(result.IsReady);
        Assert.True(result.IsTimedOut);
        Assert.Null(result.Stream);

        _jobService.Verify(s =>
            s.UpdateJobRun("user", jobId, jobRunId, 0, JobStatus.Error),
            Times.Once);
    }

    [Fact]
    public async Task GetReadyFileAsync_ReturnsStreamAndFileRecord_WhenFileIsClean()
    {
        var stream = new MemoryStream(new byte[] { 1, 2, 3 });

        var fileRecord = new FileRecord
        {
            ScanResult = MalwareScanStatus.Clean,
            BlobContainer = "container",
            BlobPath = "file.xlsx"
        };

        _fileRepo
            .Setup(r => r.GetByCategoryAsync(It.IsAny<FileCategory>()))
            .ReturnsAsync(fileRecord);

        _blobService
            .Setup(b => b.DownloadFileAsync("container", "file.xlsx", It.IsAny<CancellationToken>()))
            .ReturnsAsync(stream);

        var result = await _service.GetReadyFileAsync(
            FileCategory.DefundingList,
            "user",
            Guid.NewGuid(),
            Guid.NewGuid(),
            DateTime.UtcNow,
            CancellationToken.None);

        Assert.True(result.IsReady);
        Assert.False(result.IsTimedOut);
        Assert.NotNull(result.Stream);
        Assert.Same(fileRecord, result.File);
    }

    [Fact]
    public async Task MoveFundedFilesToImportedAsync_MovesAllFilesAndResetsRecords_WhenAllCopiesSucceed()
    {
        SetupMove();
        var approved = CleanFundingRecord("approved.csv");
        var archived = CleanFundingRecord("archived.csv");

        var result = await _service.MoveFundedFilesToImportedAsync([approved, archived], CancellationToken.None);

        Assert.True(result);

        _blobService.Verify(b => b.CopyFileAsync(FundingContainer, "approved.csv", "imported/approved.20261130-141500.csv", It.IsAny<CancellationToken>()), Times.Once);
        _blobService.Verify(b => b.CopyFileAsync(FundingContainer, "archived.csv", "imported/archived.20261130-141500.csv", It.IsAny<CancellationToken>()), Times.Once);

        _blobService.Verify(b => b.DeleteFileAsync(FundingContainer, "approved.csv", It.IsAny<CancellationToken>()), Times.Once);
        _blobService.Verify(b => b.DeleteFileAsync(FundingContainer, "archived.csv", It.IsAny<CancellationToken>()), Times.Once);

        Assert.Equal(MalwareScanStatus.NotScanned, approved.ScanResult);
        Assert.Equal(MalwareScanStatus.NotScanned, archived.ScanResult);
        _fileRepo.Verify(r => r.UpdateAsync(approved), Times.Once);
        _fileRepo.Verify(r => r.UpdateAsync(archived), Times.Once);
    }

    [Fact]
    public async Task MoveFundedFilesToImportedAsync_RollsBackCopiesButKeepsRecordsReset_WhenAnyCopyFails()
    {
        SetupMove();
        var approved = CleanFundingRecord("approved.csv");
        var archived = CleanFundingRecord("archived.csv");

        _blobService
            .Setup(b => b.CopyFileAsync(FundingContainer, "archived.csv", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("copy failed"));

        var result = await _service.MoveFundedFilesToImportedAsync([approved, archived], CancellationToken.None);

        Assert.False(result);

        // Records reset so the files can't be re-imported
        Assert.Equal(MalwareScanStatus.NotScanned, approved.ScanResult);
        Assert.Equal(MalwareScanStatus.NotScanned, archived.ScanResult);
        _fileRepo.Verify(r => r.UpdateAsync(approved), Times.Once);
        _fileRepo.Verify(r => r.UpdateAsync(archived), Times.Once);

        // The successful copy is removed
        _blobService.Verify(b => b.DeleteFileAsync(FundingContainer, "imported/approved.20261130-141500.csv", It.IsAny<CancellationToken>()), Times.Once);

        // Originals left in place
        _blobService.Verify(b => b.DeleteFileAsync(FundingContainer, "approved.csv", It.IsAny<CancellationToken>()), Times.Never);
        _blobService.Verify(b => b.DeleteFileAsync(FundingContainer, "archived.csv", It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task MoveFundedFilesToImportedAsync_ReturnsFalse_WhenRollbackDeleteAlsoFails()
    {
        SetupMove();
        var approved = CleanFundingRecord("approved.csv");
        var archived = CleanFundingRecord("archived.csv");

        _blobService
            .Setup(b => b.CopyFileAsync(FundingContainer, "archived.csv", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("copy failed"));
        _blobService
            .Setup(b => b.DeleteFileAsync(FundingContainer, "imported/approved.20261130-141500.csv", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("delete failed"));

        var result = await _service.MoveFundedFilesToImportedAsync([approved, archived], CancellationToken.None);

        Assert.False(result);

        // Records were reset before the copy, so both updates still happen
        _fileRepo.Verify(r => r.UpdateAsync(It.IsAny<FileRecord>()), Times.Exactly(2));
    }

    [Fact]
    public async Task MoveFundedFilesToImportedAsync_DoesNotMoveFiles_WhenRecordUpdateFails()
    {
        SetupMove();
        var approved = CleanFundingRecord("approved.csv");

        _fileRepo
            .Setup(r => r.UpdateAsync(approved))
            .ThrowsAsync(new InvalidOperationException("db failed"));

        var result = await _service.MoveFundedFilesToImportedAsync([approved], CancellationToken.None);

        Assert.False(result);
        _blobService.Verify(b => b.CopyFileAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _blobService.Verify(b => b.DeleteFileAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task MoveFundedFilesToImportedAsync_ReturnsTrue_WhenOriginalAlreadyGone()
    {
        SetupMove();
        var approved = CleanFundingRecord("approved.csv");

        _blobService
            .Setup(b => b.DeleteFileAsync(FundingContainer, "approved.csv", It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var result = await _service.MoveFundedFilesToImportedAsync([approved], CancellationToken.None);

        Assert.True(result);
        Assert.Equal(MalwareScanStatus.NotScanned, approved.ScanResult);
    }

    [Fact]
    public async Task MoveFundedFilesToImportedAsync_DoesNothing_WhenNoFiles()
    {
        var result = await _service.MoveFundedFilesToImportedAsync([], CancellationToken.None);

        Assert.True(result);
        _blobService.VerifyNoOtherCalls();
        _fileRepo.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task MoveFundedFilesToImportedAsync_ReturnsFalse_WhenDeletingOriginalFails()
    {
        SetupMove();
        var approved = CleanFundingRecord("approved.csv");
        var archived = CleanFundingRecord("archived.csv");

        _blobService
            .Setup(b => b.DeleteFileAsync(FundingContainer, "approved.csv", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("delete failed"));

        var result = await _service.MoveFundedFilesToImportedAsync([approved, archived], CancellationToken.None);

        Assert.False(result);

        // Both files were copied before the delete failed
        _blobService.Verify(b => b.CopyFileAsync(FundingContainer, "approved.csv", "imported/approved.20261130-141500.csv", It.IsAny<CancellationToken>()), Times.Once);
        _blobService.Verify(b => b.CopyFileAsync(FundingContainer, "archived.csv", "imported/archived.20261130-141500.csv", It.IsAny<CancellationToken>()), Times.Once);

        // Copies are kept (no rollback once copying has succeeded)
        _blobService.Verify(b => b.DeleteFileAsync(FundingContainer, "imported/approved.20261130-141500.csv", It.IsAny<CancellationToken>()), Times.Never);
        _blobService.Verify(b => b.DeleteFileAsync(FundingContainer, "imported/archived.20261130-141500.csv", It.IsAny<CancellationToken>()), Times.Never);

        // Stops at the first failed delete
        _blobService.Verify(b => b.DeleteFileAsync(FundingContainer, "archived.csv", It.IsAny<CancellationToken>()), Times.Never);

        // Records stay NotScanned, so re-import is blocked
        Assert.Equal(MalwareScanStatus.NotScanned, approved.ScanResult);
        Assert.Equal(MalwareScanStatus.NotScanned, archived.ScanResult);
    }

    private void SetupMove()
    {
        _clock.Setup(c => c.UtcNow).Returns(MoveTime);

        _blobService
            .Setup(b => b.DeleteFileAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
    }

    private const string FundedJob = "FundedQualifications";
    private static readonly DateTime LastCompletedStart = new(2026, 12, 8, 10, 0, 0, DateTimeKind.Unspecified);

    [Fact]
    public async Task IsNewSinceLastImportAsync_ReturnsTrue_WhenUploadedAfterLastCompletedRunStarted()
    {
        var file = CleanFundingRecord("approved.csv");
        _jobService.Setup(j => j.GetLastCompletedJobRunStartTimeAsync(FundedJob)).ReturnsAsync(LastCompletedStart);
        _blobService
            .Setup(b => b.GetLastModifiedAsync(FundingContainer, "approved.csv", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DateTimeOffset(2026, 12, 8, 10, 0, 1, TimeSpan.Zero));

        var result = await _service.IsNewSinceLastImportAsync(file, FundedJob, CancellationToken.None);

        Assert.True(result);
    }

    [Theory]
    [InlineData(0)]     // modified at exactly the start time
    [InlineData(-60)]   // modified before the run started
    public async Task IsNewSinceLastImportAsync_ReturnsFalse_WhenNotUploadedAfterLastCompletedRunStarted(int secondsFromStart)
    {
        var file = CleanFundingRecord("approved.csv");
        _jobService.Setup(j => j.GetLastCompletedJobRunStartTimeAsync(FundedJob)).ReturnsAsync(LastCompletedStart);
        _blobService
            .Setup(b => b.GetLastModifiedAsync(FundingContainer, "approved.csv", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DateTimeOffset(DateTime.SpecifyKind(LastCompletedStart, DateTimeKind.Utc)).AddSeconds(secondsFromStart));

        var result = await _service.IsNewSinceLastImportAsync(file, FundedJob, CancellationToken.None);

        Assert.False(result);
    }

    [Fact]
    public async Task IsNewSinceLastImportAsync_ReturnsTrue_WhenNoCompletedRunExists()
    {
        var file = CleanFundingRecord("approved.csv");
        _jobService.Setup(j => j.GetLastCompletedJobRunStartTimeAsync(FundedJob)).ReturnsAsync((DateTime?)null);

        var result = await _service.IsNewSinceLastImportAsync(file, FundedJob, CancellationToken.None);

        Assert.True(result);
        _blobService.Verify(b => b.GetLastModifiedAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task IsNewSinceLastImportAsync_ReturnsFalse_WhenFileRecordIsNull()
    {
        var result = await _service.IsNewSinceLastImportAsync(null, FundedJob, CancellationToken.None);

        Assert.False(result);
    }

    [Fact]
    public async Task IsNewSinceLastImportAsync_ReturnsFalse_WhenLastRunLookupFails()
    {
        var file = CleanFundingRecord("approved.csv");
        _jobService.Setup(j => j.GetLastCompletedJobRunStartTimeAsync(FundedJob)).ThrowsAsync(new InvalidOperationException("db down"));

        var result = await _service.IsNewSinceLastImportAsync(file, FundedJob, CancellationToken.None);

        Assert.False(result);
    }

    [Fact]
    public async Task IsNewSinceLastImportAsync_ReturnsFalse_WhenBlobLookupFails()
    {
        var file = CleanFundingRecord("approved.csv");
        _jobService.Setup(j => j.GetLastCompletedJobRunStartTimeAsync(FundedJob)).ReturnsAsync(LastCompletedStart);
        _blobService
            .Setup(b => b.GetLastModifiedAsync(FundingContainer, "approved.csv", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Azure.RequestFailedException(404, "Blob not found"));

        var result = await _service.IsNewSinceLastImportAsync(file, FundedJob, CancellationToken.None);

        Assert.False(result);
    }

    private static FileRecord CleanFundingRecord(string blobPath) => new()
    {
        Id = Guid.NewGuid(),
        BlobContainer = FundingContainer,
        BlobPath = blobPath,
        FileCategory = blobPath.StartsWith("approved") ? FileCategory.ApprovedFunding : FileCategory.ArchivedFunding,
        ScanResult = MalwareScanStatus.Clean
    };
}