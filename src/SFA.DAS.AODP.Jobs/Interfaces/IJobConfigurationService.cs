namespace SFA.DAS.AODP.Jobs.Interfaces
{
    public interface IJobConfigurationService
    {
        Task<RegulatedJobControl> ReadRegulatedJobConfiguration();
        Task<FundedJobControl> ReadFundedJobConfiguration();
        Task<PldnsImportControl> ReadPldnsImportConfiguration();
        Task<DefundingListImportControl> ReadDefundingListImportConfiguration();
        Task<JobControl> ReadJobConfiguration(JobNames jobName);
        Task<bool> UpdateJobRun(string username, Guid jobId, Guid jobRunId, int totalRecords, JobStatus status);
        Task<Guid> InsertJobRunAsync(Guid jobId, string userName, JobStatus status);
        Task<JobRunControl> GetLastJobRunAsync(string jobName);

        /// <summary>
        /// StartTime (UTC) of the most recent run of the job with Status = Completed, or null if there
        /// has never been one. Throws on database errors rather than returning null, because null means
        /// "no Completed run" and would allow an import.
        /// </summary>
        Task<DateTime?> GetLastCompletedJobRunStartTimeAsync(string jobName);
    }
}