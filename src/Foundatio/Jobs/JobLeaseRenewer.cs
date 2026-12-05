using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Jobs.Store;
using Foundatio.Utility;
using Microsoft.Extensions.Logging;

namespace Foundatio.Jobs;

/// <summary>
/// Renews the leases of one worker's running jobs with a single timer, and cancels a running job's token when
/// cancellation is requested, when the store reports that another claim holds the job, or when renewals kept failing
/// until the lease this worker last proved had nearly run out. Fencing protects the job's stored state either way;
/// cancelling stops its side effects before another worker can claim it. A job that finishes within a renewal
/// interval never touches the store.
/// </summary>
internal sealed class JobLeaseRenewer : LeaseTracker<RunningJob, JobLeaseRenewer.Outcome>
{
    private static readonly TimeSpan MaxRenewInterval = TimeSpan.FromSeconds(5);

    private readonly IJobStore _store;
    private readonly TimeSpan _leaseDuration;
    private readonly ILogger _logger;
    private readonly long _interval;
    private readonly long _heldFor;
    private bool _aborted;

    public JobLeaseRenewer(IJobStore store, TimeSpan leaseDuration, TimeProvider timeProvider, ILogger logger)
        : base(timeProvider, leasesExpire: true, wallClock: false, renewalTimeoutClock: timeProvider)
    {
        _store = store;
        _leaseDuration = leaseDuration;
        _logger = logger;

        // Renew a third of the way through the lease, or every 5 s, and treat the lease as lost a quarter of it
        // (at most 5 s) before it would run out, so the job is cancelled before another worker could claim it.
        _interval = ToUnits(TimeSpan.FromTicks(Math.Min(leaseDuration.Ticks / 3, MaxRenewInterval.Ticks)));
        _heldFor = ToUnits(leaseDuration - GetLeaseMargin(leaseDuration));
    }

    /// <summary>What a renewal returned.</summary>
    internal struct Outcome
    {
        /// <summary>The store's answer, or null when the call failed or timed out.</summary>
        public JobLeaseStatus? Status;

        public Exception? Error;

        /// <summary>Set when the renewal found the job's cancellation requested for the first time.</summary>
        public bool Cancel;

        /// <summary>Set when the store said another claim holds the job.</summary>
        public bool Lost;
    }

    /// <summary>Starts renewing a claimed job's lease, which runs from no earlier than <paramref name="leaseStarted"/>, a <see cref="TimeProvider"/> timestamp.</summary>
    public RunningJob Track(JobInfo job, long leaseStarted)
    {
        var running = new RunningJob(job);
        long now = Now();
        bool lost, aborted;
        lock (Sync)
        {
            aborted = _aborted;
            running.Aborted = aborted;
            running.RenewAt = now + _interval;
            running.LostAt = leaseStarted + _heldFor;
            lost = running.LostAt <= now;
            running.IsLost = lost;
            if (!lost)
                TrackLocked(running, now);
        }

        if (lost)
            OnLeaseExpired(running);
        else if (aborted)
            running.Cancel();

        return running;
    }

    /// <summary>Cancels the job with <paramref name="jobId"/> if it is running on this worker. Returns whether it was.</summary>
    public bool RequestCancellation(string jobId)
    {
        RunningJob? found = null;
        lock (Sync)
        {
            foreach (var job in LeasesLocked)
            {
                if (!job.CancellationRequested && String.Equals(job.Job.Id, jobId, StringComparison.Ordinal))
                {
                    job.CancellationRequested = true;
                    found = job;
                    break;
                }
            }
        }

        if (found is null)
            return false;

        _logger.LogInformation("Cancellation requested for job {JobId}", jobId);
        found.Cancel();
        return true;
    }

    /// <summary>Cancels every running job at shutdown, and any tracked from now on. They keep their leases until they end.</summary>
    public void AbortAll()
    {
        List<RunningJob> running;
        lock (Sync)
        {
            _aborted = true;
            running = new List<RunningJob>(LeasesLocked);
            foreach (var job in running)
                job.Aborted = true;
        }

        foreach (var job in running)
            job.Cancel();
    }

    /// <summary>
    /// A job untracked after the point where its lease counts as lost is lost, even if the timer that marks it has not
    /// run yet, so <see cref="RunningJob.IsLost"/> is final once <see cref="LeaseTracker{TLease, TOutcome}.UntrackAsync"/> returns.
    /// </summary>
    protected override bool OnUntrackingLocked(RunningJob job)
    {
        if (job.LostAt > Now())
            return false;

        job.IsLost = true;
        return true;
    }

    protected override async Task<Outcome> RenewCoreAsync(RunningJob job, CancellationToken cancellationToken)
    {
        try
        {
            // Stop waiting at the timeout even if the store ignores the token.
            var renewal = _store.RenewAsync(job.Job.Id, job.Job.ClaimToken!, _leaseDuration, cancellationToken);
            if (!renewal.IsCompleted)
                _ = renewal.ContinueWith(static task => _ = task.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

            return new Outcome { Status = await renewal.WaitAsync(cancellationToken).AnyContext() };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return default;
        }
        catch (Exception ex)
        {
            return new Outcome { Error = ex };
        }
    }

    protected override bool OnRenewedLocked(RunningJob job, ref Outcome outcome, long started, long now)
    {
        if (outcome.Status == JobLeaseStatus.Lost)
        {
            job.IsLost = job.IsRevoked = true;
            outcome.Lost = true;
            return false;
        }

        if (outcome.Status is not null)
            job.LostAt = Math.Max(job.LostAt, started + _heldFor);

        if (outcome.Status == JobLeaseStatus.CancellationRequested && !job.CancellationRequested)
            outcome.Cancel = job.CancellationRequested = true;

        // A failed or timed-out renewal is retried within what is left of the lease, not a full interval later.
        job.RenewAt = now + (outcome.Status is null ? Math.Min(_interval, Math.Max(0, job.LostAt - now) / 2) : _interval);
        return true;
    }

    protected override void OnRenewed(RunningJob job, in Outcome outcome)
    {
        if (outcome.Error is not null)
            _logger.LogWarning(outcome.Error, "Could not renew the lease on job {JobId}", job.Job.Id);
        else if (outcome.Status is null)
            _logger.LogWarning("Renewing the lease on job {JobId} timed out; retrying", job.Job.Id);

        if (outcome.Cancel)
        {
            _logger.LogInformation("Cancellation requested for job {JobId}", job.Job.Id);
            job.Cancel();
        }

        if (outcome.Lost)
            job.Cancel();
    }

    protected override void OnLeaseExpiringLocked(RunningJob job) => job.IsLost = true;

    /// <summary>Cancels a job whose lease could not be renewed in time.</summary>
    protected override void OnLeaseExpired(RunningJob job)
    {
        _logger.LogWarning("Cancelling job {JobId}: its lease could not be renewed in time, so another worker may claim it", job.Job.Id);
        job.Cancel();
    }
}

/// <summary>A job running on this worker, whose lease <see cref="JobLeaseRenewer"/> renews.</summary>
internal sealed class RunningJob : TrackedLease, IDisposable
{
    private readonly CancellationTokenSource _cancellation = new();

    public RunningJob(JobInfo job)
    {
        Job = job;
    }

    public JobInfo Job { get; }

    /// <summary>The job's cancellation token: cancelled on request, when the lease is lost, and at shutdown.</summary>
    public CancellationToken Token => _cancellation.Token;

    /// <summary>Whether someone asked to cancel the job, through this process's client or the store.</summary>
    public volatile bool CancellationRequested;

    /// <summary>Whether shutdown cancelled the job.</summary>
    public volatile bool Aborted;

    /// <summary>
    /// Whether the lease was lost while the job ran: the store said another claim holds the job, or renewals kept
    /// failing until the lease this worker last proved had nearly run out. Final once the renewer stops tracking the job.
    /// </summary>
    public volatile bool IsLost;

    /// <summary>
    /// Whether the store said another claim holds the job, so the run's result can't be recorded. When only renewals
    /// failed, the store may still accept it: completions are fenced by the claim token, not the lease.
    /// </summary>
    public volatile bool IsRevoked;

    /// <summary>Cancels the job's token without running its callbacks on the caller's thread.</summary>
    public void Cancel()
    {
        try
        {
            _ = _cancellation.CancelAsync();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void Dispose() => _cancellation.Dispose();
}
