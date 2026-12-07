using Microsoft.Azure.Functions.Worker.Http;
using SFA.DAS.AODP.Data.Entities.Files;
using SFA.DAS.AODP.Models.Qualification;

namespace SFA.DAS.AODP.Functions
{
    public class FundedQualificationsDataFunction
    {
        private const int MoveAttempts = 3;
        private static readonly TimeSpan MoveRetryDelay = TimeSpan.FromSeconds(5);

        private readonly ILogger<FundedQualificationsDataFunction> _logger;
        private readonly ICsvReaderService _csvReaderService;
        private readonly IJobConfigurationService _jobConfigurationService;
        private readonly IFundedQualificationWriter _fundedQualificationWriter;
        private readonly IQualificationsRepository _qualificationsRepository;
        private readonly IQualificationVersionRepository _qualificationVersionRepository;
        private readonly IFileProcessingService _fileProcessingService;
        private readonly IDelayService _delayService;

        public FundedQualificationsDataFunction(ILogger<FundedQualificationsDataFunction> logger,
            ICsvReaderService csvReaderService,
            IJobConfigurationService jobConfigurationService,
            IFundedQualificationWriter fundedQualificationWriter,
            IQualificationsRepository qualificationsRepository,
            IQualificationVersionRepository qualificationVersionRepository,
            IFileProcessingService fileProcessingService,
            IDelayService delayService)
        {
            _logger = logger;
            _csvReaderService = csvReaderService;
            _jobConfigurationService = jobConfigurationService;
            _fundedQualificationWriter = fundedQualificationWriter;
            _qualificationsRepository = qualificationsRepository;
            _qualificationVersionRepository = qualificationVersionRepository;
            _fileProcessingService = fileProcessingService;
            _delayService = delayService;
        }

        [Function("ApprovedQualificationsDataFunction")]
        public async Task<IActionResult> Run(
            [HttpTrigger(AuthorizationLevel.Function, "get", "post", Route = "api/approvedQualificationsImport/{username}")] HttpRequestData req, string username = "")
        {
            _logger.LogInformation($"[{nameof(FundedQualificationsDataFunction)}] -> Reading Configuration");
            var jobControl = await _jobConfigurationService.ReadFundedJobConfiguration();

            if (!jobControl.JobEnabled)
            {
                return new OkObjectResult($"[{nameof(FundedQualificationsDataFunction)}] -> Job disabled");
            }

            if (jobControl.Status == JobStatus.Running.ToString())
            {
                return new OkObjectResult($"[{nameof(FundedQualificationsDataFunction)}] -> Job currently running");
            }

            try
            {
                _logger.LogInformation($"[{nameof(FundedQualificationsDataFunction)}] -> Starting Job");
                var lastJobRun = await _jobConfigurationService.GetLastJobRunAsync(JobNames.FundedQualifications.ToString());
                if (lastJobRun.Id != Guid.Empty && lastJobRun.Status == JobStatus.RequestSent.ToString())
                {
                    jobControl.JobRunId = lastJobRun.Id;
                    await _jobConfigurationService.UpdateJobRun(username, jobControl.JobId, jobControl.JobRunId, 0, JobStatus.Running);
                }
                else
                {
                    jobControl.JobRunId = await _jobConfigurationService.InsertJobRunAsync(jobControl.JobId, username, JobStatus.Running);
                }

                var qualificationCache = await _qualificationVersionRepository.GetLatestQualificationVersionSnapshotsAsync();

                var totalRecords = 0;
                var totalArchivedRecords = 0;

                // Files used by this run, moved to imported/ once the run completes successfully
                var importedFiles = new List<FileRecord>();

                var tablesCleared = false;
                if (jobControl.ImportFundedCsv)
                {
                    _logger.LogInformation($"[{nameof(FundedQualificationsDataFunction)}] -> Importing Funded CSV");

                    var fundedFileResult = await _fileProcessingService.GetReadyFileAsync(
                        FileCategory.ApprovedFunding,
                        username,
                        jobControl.JobId,
                        jobControl.JobRunId,
                        lastJobRun.StartTime,
                        req.FunctionContext.CancellationToken);

                    if (!fundedFileResult.IsReady)
                    {
                        return new OkObjectResult("File not ready — retrying");
                    }

                    if (fundedFileResult.File != null)
                    {
                        importedFiles.Add(fundedFileResult.File);
                    }

                    await using var fundedStream = fundedFileResult.Stream!;

                    var approvedQualifications = await _csvReaderService.ReadCsvFromStreamAsync<FundedQualificationDTO, FundedQualificationsImportClassMap>(fundedStream, qualificationCache, _logger);
                    //Commented out method to read a file from disk, useful for testing
                    //var path = "D:\\Source\\Repos\\das-aodp-jobs\\src\\SFA.DAS.AODP.Jobs\\Data\\approved.csv";
                    //var approvedQualifications = _csvReaderService.ReadCSVFromFilePath<FundedQualificationDTO, FundedQualificationsImportClassMap>(path, qualifications, organisations, _logger);

                    if (approvedQualifications.Any())
                    {
                        await _qualificationsRepository.TruncateFundingTables();
                        tablesCleared = true;

                        if (!await _fundedQualificationWriter.WriteQualifications(approvedQualifications))
                        {
                            return await FailRun(username, jobControl, "Failed to write approved qualifications. Files not moved");
                        }
                    }
                    else
                    {
                        var warningMsg = "No data found in approved qualifications csv";
                        _logger.LogWarning(warningMsg);
                        await _jobConfigurationService.UpdateJobRun(username, jobControl.JobId, jobControl.JobRunId, 0, JobStatus.Error);
                        return new NotFoundObjectResult($"[{nameof(FundedQualificationsDataFunction)}] -> {warningMsg}");
                    }
                    totalRecords = approvedQualifications.Count();
                }

                if (jobControl.ImportArchivedCsv)
                {
                    _logger.LogInformation($"[{nameof(FundedQualificationsDataFunction)}] -> Importing Archived CSV");

                    var archivedFileResult = await _fileProcessingService.GetReadyFileAsync(
                        FileCategory.ArchivedFunding,
                        username,
                        jobControl.JobId,
                        jobControl.JobRunId,
                        lastJobRun.StartTime,
                        req.FunctionContext.CancellationToken);

                    if (!archivedFileResult.IsReady)
                    {
                        return new OkObjectResult("File not ready — retrying");
                    }

                    if (archivedFileResult.File != null)
                    {
                        importedFiles.Add(archivedFileResult.File);
                    }

                    await using var archivedStream = archivedFileResult.Stream!;

                    var archivedQualifications = await _csvReaderService.ReadCsvFromStreamAsync<FundedQualificationDTO, FundedQualificationsImportClassMap>(archivedStream, qualificationCache, _logger);
                    if (archivedQualifications.Any())
                    {
                        if (!tablesCleared)
                        {
                            await _qualificationsRepository.TruncateFundingTables();
                        }

                        if (!await _fundedQualificationWriter.WriteQualifications(archivedQualifications))
                        {
                            return await FailRun(username, jobControl, "Failed to write archived qualifications. Files not moved");
                        }
                    }
                    else
                    {
                        var warningMsg = "No data found found in archived qualifications csv";
                        _logger.LogWarning(warningMsg);
                        await _jobConfigurationService.UpdateJobRun(username, jobControl.JobId, jobControl.JobRunId, 0, JobStatus.Error);
                        return new NotFoundObjectResult($"[{nameof(FundedQualificationsDataFunction)}] -> {warningMsg}");
                    }

                    totalArchivedRecords = archivedQualifications.Count();
                    _logger.LogInformation($"{totalArchivedRecords} records imported");
                }

                var totalProcessedRecords = totalRecords + totalArchivedRecords;
                if ((totalProcessedRecords) > 0)
                {
                    _logger.LogInformation($"Seeding funded data into funding offers");

                    if (!await _fundedQualificationWriter.SeedFundingData())
                    {
                        return await FailRun(username, jobControl, "Failed to seed funding data. Files not moved");
                    }
                }

                // Data written: move the files so they can't be re-imported. Retried a few times. If it still
                // fails, the import itself has succeeded and the records are already NotScanned (re-import is
                // blocked), so the run stays Completed and the failure is logged as an error for manual clean-up.
                // CancellationToken.None (in MoveFilesWithRetryAsync): the caller's HTTP request may already have
                // timed out (the import carries on regardless), and the move must still complete.
                if (!await MoveFilesWithRetryAsync(importedFiles))
                {
                    _logger.LogError($"[{nameof(FundedQualificationsDataFunction)}] -> Import completed but the funded import files could not be moved to imported/ after {MoveAttempts} attempts. Manual clean-up required.");
                }

                await _jobConfigurationService.UpdateJobRun(username, jobControl.JobId, jobControl.JobRunId, totalProcessedRecords, JobStatus.Completed);

                var msg = $"[{nameof(FundedQualificationsDataFunction)}] -> {totalRecords} approved qualifications imported, {totalArchivedRecords} archived qualifications imported";
                _logger.LogInformation(msg);
                return new OkObjectResult(msg);
            }
            catch (ApiException ex)
            {
                _logger.LogError(ex, $"[{nameof(FundedQualificationsDataFunction)}] -> Unexpected api exception occurred: {ex.Message}");
                await _jobConfigurationService.UpdateJobRun(username, jobControl.JobId, jobControl.JobRunId, 0, JobStatus.Error);
                return new StatusCodeResult((int)ex.StatusCode);
            }
            catch (SystemException ex)
            {
                _logger.LogError(ex, $"[{nameof(FundedQualificationsDataFunction)}] -> Unexpected system exception occurred: {ex.Message}");
                await _jobConfigurationService.UpdateJobRun(username, jobControl.JobId, jobControl.JobRunId, 0, JobStatus.Error);
                return new StatusCodeResult(500);
            }
        }

        private async Task<bool> MoveFilesWithRetryAsync(IReadOnlyCollection<FileRecord> files)
        {
            for (var attempt = 1; attempt <= MoveAttempts; attempt++)
            {
                if (await _fileProcessingService.MoveFundedFilesToImportedAsync(files, CancellationToken.None))
                {
                    return true;
                }

                if (attempt < MoveAttempts)
                {
                    _logger.LogWarning($"[{nameof(FundedQualificationsDataFunction)}] -> Moving funded import files failed (attempt {attempt} of {MoveAttempts}). Retrying in {MoveRetryDelay.TotalSeconds} seconds.");
                    await _delayService.DelayAsync(MoveRetryDelay, CancellationToken.None);
                }
            }

            return false;
        }

        // Mark the run as failed and stop. Used where a step reports failure by returning false.
        private async Task<IActionResult> FailRun(string username, FundedJobControl jobControl, string reason)
        {
            _logger.LogError($"[{nameof(FundedQualificationsDataFunction)}] -> {reason}. Run marked as Error.");
            await _jobConfigurationService.UpdateJobRun(username, jobControl.JobId, jobControl.JobRunId, 0, JobStatus.Error);
            return new StatusCodeResult(500);
        }
    }
}