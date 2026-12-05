using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;

namespace Foundatio.Jobs.Store;

/// <summary>
/// The contract a database implements to store Foundatio jobs. Each operation must be atomic.
/// </summary>
/// <remarks>
/// A store only persists state. Retries, backoff, scheduling, concurrency and cancellation are handled by Foundatio.
/// Use the store's own clock for "now" (lease expiry, availability, retention) so workers with skewed clocks agree.
/// Implementations are verified by <c>JobStoreTestsBase</c> in Foundatio.TestHarness. To wrap a store, for example to
/// log, measure or fail some calls, derive from <see cref="JobStoreDecorator"/>, which forwards every member.
/// </remarks>
[Experimental(ProviderApi.DiagnosticId, UrlFormat = ProviderApi.UrlFormat)]
public interface IJobStore
{
    /// <summary>
    /// Adds a new job as <see cref="JobState.Queued"/> with <see cref="JobInfo.Attempt"/> 0 and no claim, keeping the
    /// other fields as given, including every <see cref="JobInfo.Headers"/> entry exactly (names are case-sensitive and
    /// values may be empty); every read of the job returns them. <see cref="JobInfo.CreatedAt"/>,
    /// <see cref="JobInfo.AvailableAt"/> and <see cref="JobInfo.ScheduledFor"/> come from the caller's clock.
    /// </summary>
    /// <param name="job">The job to add.</param>
    /// <param name="availableAfter">
    /// When set, the job becomes available this long after now on the store's own clock instead of at
    /// <see cref="JobInfo.AvailableAt"/>. Clients pass it for immediate and delayed jobs, so a producer whose clock is
    /// ahead of the store's doesn't hold its jobs back, and one behind it doesn't run them early. Null for a job due at a
    /// set time (a CRON occurrence or <see cref="EnqueueOptions.RunAt"/>). A store with no clock of its own uses the
    /// caller's: <see cref="JobInfo.AvailableAt"/> already holds the caller's now plus <paramref name="availableAfter"/>.
    /// When <see cref="JobInfo.ScheduledFor"/> is <c>default</c>, the store sets it to the time the job becomes
    /// available; no later operation changes it.
    /// </param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>
    /// The job's id when it was created. Null, changing nothing, when a job with the same id exists (including a
    /// finished job that is still retained). When <see cref="JobInfo.DeduplicationKey"/> is set and another job with the
    /// same name and key has not been claimed, cancelled or deleted since it was created, that job's id, creating nothing.
    /// The id check comes first. Both checks and the creation are one atomic step, so concurrent creates with one key
    /// create one job.
    /// </returns>
    Task<string?> CreateAsync(JobInfo job, TimeSpan? availableAfter, CancellationToken cancellationToken = default);

    /// <summary>Returns the job, or null when it does not exist or its retention has passed.</summary>
    Task<JobInfo?> GetAsync(string jobId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists jobs newest first (by <see cref="JobInfo.CreatedAt"/>, then id) matching the query's status and name.
    /// Expired jobs are excluded. Call <see cref="JobQuery.Validate"/> first.
    /// </summary>
    Task<JobPage<JobInfo>> QueryAsync(JobQuery query, CancellationToken cancellationToken = default);

    /// <summary>Counts jobs matching the status and name. Jobs past their retention should not be counted.</summary>
    Task<long> CountAsync(JobState? state = null, string? name = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically claims up to <paramref name="maxCount"/> jobs among <see cref="JobClaimRequest.Names"/>, those due
    /// longest first: queued jobs whose <see cref="JobInfo.AvailableAt"/> has passed, and running jobs whose lease
    /// expired. Marks each running, increments its <see cref="JobInfo.Attempt"/>, assigns it its own
    /// <see cref="JobInfo.ClaimToken"/> and a lease, and returns them. Never claims two jobs with the same name and
    /// <see cref="JobInfo.ConcurrencyKey"/>, nor more of a name than <see cref="JobClaimRequest.MaxPerName"/> allows (a
    /// limited name's other due jobs don't keep jobs of other names out of the batch). Returns an empty list when none is
    /// due, and may return fewer than are due. Workers call this to fill their free slots, so a store with a network round
    /// trip should claim the batch in one.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A job's <see cref="JobInfo.ConcurrencyKey"/> is held, for its name, from when the job is claimed until it leaves
    /// <see cref="JobState.Running"/> (any <see cref="CompleteAsync"/>, a retry or release included) or is deleted. A
    /// running job whose lease expired keeps its key until it is claimed again. A queued job whose key another job holds
    /// is skipped: it stays queued with its attempt unchanged, and is claimable once the key is released. Skipped jobs
    /// must not keep other jobs from being claimed, so a store moves them aside (or indexes them by key) rather than
    /// scanning past them on every claim.
    /// </para>
    /// <para>Claiming a job releases its <see cref="JobInfo.DeduplicationKey"/>, so a later create with that key creates a new job.</para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxCount"/> is less than 1.</exception>
    Task<IReadOnlyList<JobInfo>> ClaimAsync(JobClaimRequest request, int maxCount, CancellationToken cancellationToken = default);

    /// <summary>
    /// Calls <paramref name="onWorkAvailable"/> when a job of one of <paramref name="names"/> may have become claimable,
    /// in any process using the store: created due now, retried at once, released, or freed from waiting for its
    /// <see cref="JobInfo.ConcurrencyKey"/>. Workers wait for it, as well as for their next poll, after a claim finds
    /// nothing, so a job enqueued by another process starts without waiting up to <c>JobWorkerOptions.PollInterval</c>.
    /// </summary>
    /// <remarks>
    /// The callback may run on any thread and must return at once. Calls may be spurious, and one that is lost only
    /// delays a job until the next poll, so a store may signal more than it needs to, and need not signal for delayed
    /// jobs coming due or expired leases, which polls find. A store with no way to notify returns null, and workers poll it.
    /// </remarks>
    /// <param name="names">The job names the caller claims.</param>
    /// <param name="onWorkAvailable">Called when a job of one of <paramref name="names"/> may have become claimable.</param>
    /// <param name="cancellationToken">Cancels subscribing.</param>
    /// <returns>A subscription that stops the calls when disposed, or null when the store can't notify.</returns>
    Task<IAsyncDisposable?> SubscribeToWorkAsync(IReadOnlyCollection<string> names, Action onWorkAvailable, CancellationToken cancellationToken = default);

    /// <summary>
    /// Extends the lease of a running job if <paramref name="claimToken"/> still holds it, including after the lease
    /// expired as long as no other worker has claimed the job since.
    /// </summary>
    Task<JobLeaseStatus> RenewAsync(string jobId, string claimToken, TimeSpan leaseDuration, CancellationToken cancellationToken = default);

    /// <summary>Records progress if <paramref name="claimToken"/> still holds the job.</summary>
    Task<bool> ReportProgressAsync(string jobId, string claimToken, int? percent, string? message, CancellationToken cancellationToken = default);

    /// <summary>
    /// Finishes or requeues a running job if <paramref name="claimToken"/> still holds it, even when its lease has
    /// expired, as long as no other worker has claimed it since. Clears the claim. A job that succeeds drops its
    /// <see cref="JobInfo.Payload"/> and keeps the rest of its record until <see cref="JobCompletion.RetainFor"/> runs
    /// out (at once for a zero <see cref="JobCompletion.RetainFor"/>), or until <see cref="JobInfo.RetainUntil"/> if that is
    /// later, so retained history costs little; failed
    /// and cancelled jobs keep their payload. Releases the job's <see cref="JobInfo.ConcurrencyKey"/>, so the next job
    /// waiting for it becomes claimable.
    /// </summary>
    Task<bool> CompleteAsync(string jobId, string claimToken, JobCompletion completion, CancellationToken cancellationToken = default);

    /// <summary>
    /// Cancels a queued job immediately (retaining it for <paramref name="retainFor"/>, or until
    /// <see cref="JobInfo.RetainUntil"/> if that is later, and releasing its
    /// <see cref="JobInfo.DeduplicationKey"/>), or flags a running job so <see cref="RenewAsync"/> reports
    /// <see cref="JobLeaseStatus.CancellationRequested"/>. Returns false for finished or missing jobs.
    /// </summary>
    Task<bool> RequestCancellationAsync(string jobId, TimeSpan retainFor, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes a job in any status, releasing its <see cref="JobInfo.ConcurrencyKey"/> and <see cref="JobInfo.DeduplicationKey"/>.
    /// A worker still running it can no longer renew, report progress or complete it.
    /// </summary>
    Task<bool> DeleteAsync(string jobId, CancellationToken cancellationToken = default);
}
