namespace ExchangeAdminWeb.Services.Jobs;

/// <summary>
/// A job's recorded rows, as the job store holds them. A processor that says something of a job's rows as the job ends
/// reads them here, because the job may end in another process than the one that ran its rows: a job interrupted by a
/// restart is completed by the next start, with a processor that ran none of them. Implemented by
/// <see cref="BulkJobRepository"/>, the rows' store.
/// </summary>
public interface IBulkJobRows
{
    /// <summary>The rows recorded for job <paramref name="jobId"/>, in row order.</summary>
    IReadOnlyList<BulkJobRow> GetRows(string jobId);
}
