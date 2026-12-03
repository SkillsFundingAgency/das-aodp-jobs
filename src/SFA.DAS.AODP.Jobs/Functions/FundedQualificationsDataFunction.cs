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
                        await _fundedQualificationWriter.WriteQualifications(approvedQualifications);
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
                        await _fundedQualificationWriter.WriteQualifications(archivedQualifications);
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
                    await _fundedQualificationWriter.SeedFundingData();
                }

                await _jobConfigurationService.UpdateJobRun(username, jobControl.JobId, jobControl.JobRunId, totalProcessedRecords, JobStatus.Completed);

                // Import succeeded: move the files so they can't be re-imported. A failed move doesn't
                // undo the import — the data is already written — so it's logged, not treated as a job error.
                // CancellationToken.None: the caller's HTTP request may already have timed out (the import
                // carries on regardless), and the move must still complete once the data has been written.
                var filesMoved = await _fileProcessingService.MoveFundedFilesToImportedAsync(importedFiles, CancellationToken.None);
                if (!filesMoved)
                {
                    _logger.LogError($"[{nameof(FundedQualificationsDataFunction)}] -> Import completed but the funded import files could not be moved to imported/. They may be re-imported until moved.");
                }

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
    }
}

