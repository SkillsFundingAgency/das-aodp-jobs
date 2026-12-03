using SFA.DAS.AODP.Common.Storage;
using SFA.DAS.AODP.Data.Entities.Files;

namespace SFA.DAS.AODP.Jobs.Services
{
    public sealed record FileProcessingResult(
    bool IsReady,
    bool IsTimedOut,
    Stream? Stream,
    FileRecord? File = null);
    public interface IFileProcessingService
    {
        Task<FileProcessingResult> GetReadyFileAsync(
            FileCategory category,
            string username,
            Guid jobId,
            Guid jobRunId,
            DateTime startTime,
            CancellationToken cancellationToken);

        /// <summary>
        /// Called after a successful funded import. Resets each FileRecord's scan status to
        /// NotScanned so the same files can't be imported again, then moves the files to
        /// imported/ with a timestamp.
        /// Records are reset first, so re-import is blocked even if the move then fails.
        /// The move is all or nothing: if any copy fails, copies already made are removed and
        /// the originals are left in place. Never throws — returns false and logs on failure.
        /// </summary>
        Task<bool> MoveFundedFilesToImportedAsync(
            IReadOnlyCollection<FileRecord> files,
            CancellationToken cancellationToken);
    }
    public class FileProcessingService : IFileProcessingService
    {
        private const string ImportedTimestampFormat = "yyyyMMdd-HHmmss";

        private readonly IFileRecordRepository _fileRepo;
        private readonly IBlobStorageFileService _blob;
        private readonly IJobConfigurationService _jobService;
        private readonly ISystemClockService _clock;
        private readonly ILogger<FileProcessingService> _logger;

        public FileProcessingService(
            IFileRecordRepository fileRepo,
            IBlobStorageFileService blob,
            IJobConfigurationService jobService,
            ISystemClockService clock,
            ILogger<FileProcessingService> logger)
        {
            _fileRepo = fileRepo;
            _blob = blob;
            _jobService = jobService;
            _clock = clock;
            _logger = logger;
        }

        public async Task<FileProcessingResult> GetReadyFileAsync(
            FileCategory category,
            string username,
            Guid jobId,
            Guid jobRunId,
            DateTime startTime,
            CancellationToken cancellationToken)
        {
            var file = await _fileRepo.GetByCategoryAsync(category);

            if (file == null || file.ScanResult != MalwareScanStatus.Clean)
            {
                if (startTime < _clock.UtcNow.AddHours(-1))
                {
                    await _jobService.UpdateJobRun(username, jobId, jobRunId, 0, JobStatus.Error);
                    return new FileProcessingResult(false, true, null);
                }

                await _jobService.UpdateJobRun(username, jobId, jobRunId, 0, JobStatus.Requested);
                return new FileProcessingResult(false, false, null);
            }

            var stream = await _blob.DownloadFileAsync(
                file.BlobContainer,
                file.BlobPath,
                cancellationToken);

            return new FileProcessingResult(true, false, stream, file);
        }

        public async Task<bool> MoveFundedFilesToImportedAsync(
            IReadOnlyCollection<FileRecord> files,
            CancellationToken cancellationToken)
        {
            if (files.Count == 0)
            {
                _logger.LogInformation("[{Service}] -> No funded import files to move.", nameof(FileProcessingService));
                return true;
            }

            // 1. Reset every record first. The import has already succeeded, so these files must
            //    not be used again — this blocks re-import even if the move below fails.
            try
            {
                foreach (var file in files)
                {
                    _logger.LogInformation(
                        "[{Service}] -> Resetting scan status for {Container}/{Path} to NotScanned.",
                        nameof(FileProcessingService), file.BlobContainer, file.BlobPath);

                    file.ScanResult = MalwareScanStatus.NotScanned;
                    await _fileRepo.UpdateAsync(file);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "[{Service}] -> Failed to reset scan status after funded import. Files not moved and may be re-imported until a new upload is scanned.",
                    nameof(FileProcessingService));
                return false;
            }

            var timestamp = _clock.UtcNow.ToString(ImportedTimestampFormat);
            var copied = new List<(FileRecord File, string Destination)>();

            // 2. Copy every file. If any copy fails, remove the copies already made and leave the
            //    originals in place (already blocked by the reset above).
            try
            {
                foreach (var file in files)
                {
                    var destination = BuildImportedPath(file.BlobPath, timestamp);

                    _logger.LogInformation(
                        "[{Service}] -> Copying {Container}/{Path} to {Destination}.",
                        nameof(FileProcessingService), file.BlobContainer, file.BlobPath, destination);

                    await _blob.CopyFileAsync(file.BlobContainer, file.BlobPath, destination, cancellationToken);
                    copied.Add((file, destination));

                    _logger.LogInformation(
                        "[{Service}] -> Copied {Container}/{Path} to {Destination}.",
                        nameof(FileProcessingService), file.BlobContainer, file.BlobPath, destination);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "[{Service}] -> Copying funded import files to {Folder}/ failed. Rolling back {Count} copied file(s); originals left in place with scan status NotScanned.",
                    nameof(FileProcessingService), BlobStoragePaths.FolderFundingImported, copied.Count);

                await RollBackCopiesAsync(copied, cancellationToken);
                return false;
            }

            // 3. All copies succeeded: delete the originals.
            try
            {
                foreach (var (file, destination) in copied)
                {
                    _logger.LogInformation(
                        "[{Service}] -> Deleting original {Container}/{Path}.",
                        nameof(FileProcessingService), file.BlobContainer, file.BlobPath);

                    var deleted = await _blob.DeleteFileAsync(file.BlobContainer, file.BlobPath, cancellationToken);
                    if (!deleted)
                    {
                        _logger.LogWarning(
                            "[{Service}] -> Original {Container}/{Path} was already gone when deleting after copy to {Destination}.",
                            nameof(FileProcessingService), file.BlobContainer, file.BlobPath, destination);
                    }

                    _logger.LogInformation(
                        "[{Service}] -> Moved {Container}/{Path} to {Destination}.",
                        nameof(FileProcessingService), file.BlobContainer, file.BlobPath, destination);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "[{Service}] -> Failed to delete original funded import file(s) after copying to {Folder}/. Records are NotScanned so re-import is blocked; leftover originals can be removed manually.",
                    nameof(FileProcessingService), BlobStoragePaths.FolderFundingImported);
                return false;
            }

            return true;
        }

        private async Task RollBackCopiesAsync(
            List<(FileRecord File, string Destination)> copied,
            CancellationToken cancellationToken)
        {
            foreach (var (file, destination) in copied)
            {
                try
                {
                    await _blob.DeleteFileAsync(file.BlobContainer, destination, cancellationToken);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex,
                        "[{Service}] -> Failed to remove copied file {Container}/{Destination} during rollback.",
                        nameof(FileProcessingService), file.BlobContainer, destination);
                }
            }
        }

        // approved.csv -> imported/approved.20261130-141500.csv
        private static string BuildImportedPath(string blobPath, string timestamp)
        {
            var name = Path.GetFileNameWithoutExtension(blobPath);
            var extension = Path.GetExtension(blobPath);
            return $"{BlobStoragePaths.FolderFundingImported}/{name}.{timestamp}{extension}";
        }
    }
}