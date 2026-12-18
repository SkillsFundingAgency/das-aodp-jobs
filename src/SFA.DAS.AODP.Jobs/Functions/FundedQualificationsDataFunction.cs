using Microsoft.Azure.Functions.Worker.Http;
using SFA.DAS.AODP.Data.Entities.Files;
using SFA.DAS.AODP.Models.Qualification;

namespace SFA.DAS.AODP.Functions
{
    public class FundedQualificationsDataFunction
    {
        private readonly ILogger<FundedQualificationsDataFunction> _logger;
        private readonly ICsvReaderService _csvReaderService;
        private readonly IJobConfigurationService _jobConfigurationService;
        private readonly IFundedQualificationWriter _fundedQualificationWriter;
        private readonly IQualificationsRepository _qualificationsRepository;
        private readonly IQualificationVersionRepository _qualificationVersionRepository;
        private readonly IFileProcessingService _fileProcessingService;

        public FundedQualificationsDataFunction(ILogger<FundedQualificationsDataFunction> logger,
            ICsvReaderService csvReaderService,
            IJobConfigurationService jobConfigurationService,
            IFundedQualificationWriter fundedQualificationWriter,
            IQualificationsRepository qualificationsRepository,
            IQualificationVersionRepository qualificationVersionRepository,
            IFileProcessingService fileProcessingService)
        {
            _logger = logger;
            _csvReaderService = csvReaderService;
            _jobConfigurationService = jobConfigurationService;
            _fundedQualificationWriter = fundedQualificationWriter;
            _qualificationsRepository = qualificationsRepository;
            _qualificationVersionRepository = qualificationVersionRepository;
            _fileProcessingService = fileProcessingService;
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

            var dataImported = false;

            try
            {
                _logger.LogInformation($"[{nameof(FundedQualificationsDataFunction)}] -> Starting Job");
                var lastJobRun = await _jobConfigurationService.GetLastJobRunAsync(JobNames.FundedQualifications.ToString());

                if (lastJobRun.Id != Guid.Empty && lastJobRun.Status == JobStatus.RequestSent.ToString())
                {
                    jobControl.JobRunId = lastJobRun.Id;
                }
                else
                {
                    jobControl.JobRunId = await _jobConfigurationService.InsertJobRunAsync(jobControl.JobId, username, JobStatus.Running);
                }

                if (jobControl.JobRunId == Guid.Empty ||
                    !await _jobConfigurationService.UpdateJobRun(username, jobControl.JobId, jobControl.JobRunId, 0, JobStatus.Running))
                {
                    return await FailRun(username, jobControl, "Failed to record job run as Running");
                }

                // 1. Pre-flight: get every enabled file and check it before anything is changed.
                //    Each file must be Clean and must have been uploaded after the last Completed funded run,
                //    so a file that has already been imported can never be imported again.
                FileProcessingResult? fundedFile = null;
                FileProcessingResult? archivedFile = null;

                if (jobControl.ImportFundedCsv)
                {
                    fundedFile = await _fileProcessingService.GetReadyFileAsync(
                        FileCategory.ApprovedFunding,
                        username,
                        jobControl.JobId,
                        jobControl.JobRunId,
                        lastJobRun.StartTime,
                        req.FunctionContext.CancellationToken);

                    if (!fundedFile.IsReady)
                    {
                        return new OkObjectResult("File not ready — retrying");
                    }
                }

                if (jobControl.ImportArchivedCsv)
                {
                    archivedFile = await _fileProcessingService.GetReadyFileAsync(
                        FileCategory.ArchivedFunding,
                        username,
                        jobControl.JobId,
                        jobControl.JobRunId,
                        lastJobRun.StartTime,
                        req.FunctionContext.CancellationToken);

                    if (!archivedFile.IsReady)
                    {
                        if (fundedFile?.Stream != null)
                        {
                            await fundedFile.Stream.DisposeAsync();
                        }

                        return new OkObjectResult("File not ready — retrying");
                    }
                }

                await using var fundedStream = fundedFile?.Stream;
                await using var archivedStream = archivedFile?.Stream;

                foreach (var readyFile in new[] { fundedFile, archivedFile })
                {
                    if (readyFile != null &&
                        !await _fileProcessingService.IsNewSinceLastImportAsync(readyFile.File, JobNames.FundedQualifications.ToString(), req.FunctionContext.CancellationToken))
                    {
                        return await FailRun(username, jobControl,
                            $"{readyFile.File?.BlobPath} has already been imported (or could not be checked). Upload a new file. No data changed");
                    }
                }

                // Files used by this run, tidied up once the run has completed
                var importedFiles = new[] { fundedFile?.File, archivedFile?.File }
                    .Where(f => f != null)
                    .Cast<FileRecord>()
                    .ToList();

                // 2. Read both CSVs before anything is truncated, so an empty file changes nothing.
                var qualificationCache = await _qualificationVersionRepository.GetLatestQualificationVersionSnapshotsAsync();

                List<FundedQualificationDTO>? approvedQualifications = null;
                List<FundedQualificationDTO>? archivedQualifications = null;

                if (fundedStream != null)
                {
                    _logger.LogInformation($"[{nameof(FundedQualificationsDataFunction)}] -> Importing Funded CSV");
                    approvedQualifications = await _csvReaderService.ReadCsvFromStreamAsync<FundedQualificationDTO, FundedQualificationsImportClassMap>(fundedStream, qualificationCache, _logger);
                    //Commented out method to read a file from disk, useful for testing
                    //var path = "D:\\Source\\Repos\\das-aodp-jobs\\src\\SFA.DAS.AODP.Jobs\\Data\\approved.csv";
                    //var approvedQualifications = _csvReaderService.ReadCSVFromFilePath<FundedQualificationDTO, FundedQualificationsImportClassMap>(path, qualifications, organisations, _logger);

                    if (!approvedQualifications.Any())
                    {
                        var warningMsg = "No data found in approved qualifications csv";
                        _logger.LogWarning(warningMsg);
                        await _jobConfigurationService.UpdateJobRun(username, jobControl.JobId, jobControl.JobRunId, 0, JobStatus.Error);
                        return new NotFoundObjectResult($"[{nameof(FundedQualificationsDataFunction)}] -> {warningMsg}");
                    }
                }

                if (archivedStream != null)
                {
                    _logger.LogInformation($"[{nameof(FundedQualificationsDataFunction)}] -> Importing Archived CSV");
                    archivedQualifications = await _csvReaderService.ReadCsvFromStreamAsync<FundedQualificationDTO, FundedQualificationsImportClassMap>(archivedStream, qualificationCache, _logger);

                    if (!archivedQualifications.Any())
                    {
                        var warningMsg = "No data found found in archived qualifications csv";
                        _logger.LogWarning(warningMsg);
                        await _jobConfigurationService.UpdateJobRun(username, jobControl.JobId, jobControl.JobRunId, 0, JobStatus.Error);
                        return new NotFoundObjectResult($"[{nameof(FundedQualificationsDataFunction)}] -> {warningMsg}");
                    }
                }

                // 3. Write the data. Each writer reports failure by returning false.
                var totalRecords = approvedQualifications?.Count ?? 0;
                var totalArchivedRecords = archivedQualifications?.Count ?? 0;
                var totalProcessedRecords = totalRecords + totalArchivedRecords;

                if (totalProcessedRecords > 0 &&
                    !await _qualificationsRepository.TruncateFundingTables())
                {
                    return await FailRun(
                        username,
                        jobControl,
                        "Failed to truncate funding tables");
                }

                if (approvedQualifications != null &&
                    !await _fundedQualificationWriter.WriteQualifications(approvedQualifications))
                {
                    return await FailRun(username, jobControl, "Failed to write approved qualifications");
                }

                if (archivedQualifications != null)
                {
                    if (!await _fundedQualificationWriter.WriteQualifications(archivedQualifications))
                    {
                        return await FailRun(username, jobControl, "Failed to write archived qualifications");
                    }

                    _logger.LogInformation($"{totalArchivedRecords} records imported");
                }

                if (totalProcessedRecords > 0)
                {
                    _logger.LogInformation($"Seeding funded data into funding offers");

                    if (!await _fundedQualificationWriter.SeedFundingData())
                    {
                        return await FailRun(username, jobControl, "Failed to seed funding data");
                    }
                }

                dataImported = true;

                // 4. Data imported: mark the run Completed. From here the pre-flight check refuses these files.
                if (!await _jobConfigurationService.UpdateJobRun(username, jobControl.JobId, jobControl.JobRunId, totalProcessedRecords, JobStatus.Completed))
                {
                    _logger.LogCritical("Funding data has been imported but completion could not be recorded for job run {JobRunId}. Manual intervention is required.", jobControl.JobRunId);
                    return new StatusCodeResult(500);
                }

                // 5. Tidy up (one attempt): reset the records so the web check shows "No new file uploaded",
                //    and move the files to imported/. A failure here is logged only — the import has succeeded
                //    and the files still can't be imported again.
                //    CancellationToken.None: the caller's HTTP request may already have timed out (the import
                //    carries on regardless), and the tidy-up should still run.
                if (!await _fileProcessingService.MoveFundedFilesToImportedAsync(importedFiles, CancellationToken.None))
                {
                    _logger.LogError($"[{nameof(FundedQualificationsDataFunction)}] -> Import completed but the funded import files could not be reset and/or moved to imported/. They can't be imported again; manual clean-up of the container may be needed.");
                }

                var msg = $"[{nameof(FundedQualificationsDataFunction)}] -> {totalRecords} approved qualifications imported, {totalArchivedRecords} archived qualifications imported";
                _logger.LogInformation(msg);
                return new OkObjectResult(msg);
            }
            catch (ApiException ex)
            {
                _logger.LogError(ex, $"[{nameof(FundedQualificationsDataFunction)}] -> Unexpected api exception occurred: {ex.Message}");

                if (!dataImported)
                {
                    await _jobConfigurationService.UpdateJobRun(username, jobControl.JobId, jobControl.JobRunId, 0, JobStatus.Error);
                }

                return new StatusCodeResult((int)ex.StatusCode);
            }
            catch (SystemException ex)
            {
                _logger.LogError(ex, $"[{nameof(FundedQualificationsDataFunction)}] -> Unexpected system exception occurred: {ex.Message}");

                if (!dataImported)
                {
                    await _jobConfigurationService.UpdateJobRun(username, jobControl.JobId, jobControl.JobRunId, 0, JobStatus.Error);
                }

                return new StatusCodeResult(500);
            }
        }

        // Mark the run as failed and stop. Used where a step reports failure by returning false.
        private async Task<IActionResult> FailRun(string username, FundedJobControl jobControl, string reason)
        {
            _logger.LogError($"[{nameof(FundedQualificationsDataFunction)}] -> {reason}");

            if (!await _jobConfigurationService.UpdateJobRun(username, jobControl.JobId, jobControl.JobRunId, 0, JobStatus.Error))
            {
                _logger.LogError("Failed to record Error status for job run {JobRunId}. Manual intervention may be required.", jobControl.JobRunId);
            }

            return new StatusCodeResult(500);
        }
    }
}
