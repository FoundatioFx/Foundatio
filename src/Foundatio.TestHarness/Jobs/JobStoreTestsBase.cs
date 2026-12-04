using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Jobs;
using Foundatio.Jobs.Store;
using Foundatio.Xunit;
using Xunit;

namespace Foundatio.Tests.Jobs;

/// <summary>
/// The conformance suite every <see cref="IJobStore"/> must pass. Derive from it and implement <see cref="CreateStore"/>.
/// Tests use unique job names so they can run in parallel against a shared database. Tests that wait for a lease or
/// retention to run out poll the store until its own clock says so, so a store whose clock is a few seconds off the
/// test machine's, or whose calls are slow, still passes.
/// </summary>
/// <example>
/// <code>
/// public class RedisJobStoreTests(ITestOutputHelper output) : JobStoreTestsBase(output)
/// {
///     protected override IJobStore CreateStore() => new RedisJobStore(...);
/// }
/// </code>
/// </example>
[Experimental(ProviderApi.DiagnosticId, UrlFormat = ProviderApi.UrlFormat)]
public abstract class JobStoreTestsBase : TestWithLoggingBase
{
    /// <summary>Creates the suite, logging to <paramref name="output"/>.</summary>
    protected JobStoreTestsBase(ITestOutputHelper output) : base(output)
    {
    }

    /// <summary>Creates a store connected to the database under test.</summary>
    protected abstract IJobStore CreateStore();

    /// <summary>The lease used by tests that wait for leases to expire.</summary>
    protected virtual TimeSpan ShortLease => TimeSpan.FromSeconds(1);

    /// <summary>The store under test, created by <see cref="CreateStore"/> on first use.</summary>
    protected IJobStore Store => field ??= CreateStore();

    /// <summary>How long tests poll for a lease or retention to run out on the store's clock before failing.</summary>
    protected virtual TimeSpan ExpiryTimeout => TimeSpan.FromSeconds(15);

    /// <summary>
    /// A store that notifies calls back when a job of a subscribed name becomes claimable: created due now, or retried at
    /// once. A store that returns no subscription is polled instead, and passes.
    /// </summary>
    [Fact]
    public async Task SubscribeToWork_WhenAJobOfTheNameBecomesClaimable_CallsBackUntilDisposed()
    {
        string name = NewName();
        using var signal = new SemaphoreSlim(0);
        var subscription = await Store.SubscribeToWorkAsync([name], () => signal.Release(), TestCancellationToken);
        if (subscription is null)
            return;

        await using (subscription)
        {
            await Store.CreateAsync(NewJob(name), TimeSpan.Zero, TestCancellationToken);
            Assert.True(await signal.WaitAsync(TimeSpan.FromSeconds(5), TestCancellationToken), "No call when a job was created due now.");

            var claimed = (await Store.ClaimOneAsync(Claim(name), TestCancellationToken))!;
            while (signal.CurrentCount > 0)
                await signal.WaitAsync(TestCancellationToken);
            Assert.True(await Store.CompleteAsync(claimed.Id, claimed.ClaimToken!, JobCompletion.Retry(TimeSpan.Zero, "again"), TestCancellationToken));
            Assert.True(await signal.WaitAsync(TimeSpan.FromSeconds(5), TestCancellationToken), "No call when a job was retried at once.");
        }

        while (signal.CurrentCount > 0)
            await signal.WaitAsync(TestCancellationToken);
        await Store.CreateAsync(NewJob(name), TimeSpan.Zero, TestCancellationToken);
        Assert.False(await signal.WaitAsync(TimeSpan.FromMilliseconds(250), TestCancellationToken), "A call after the subscription was disposed.");
    }

    /// <summary>A created job reads back queued with attempt 0 and its fields as given; an unknown id reads as null.</summary>
    [Fact]
    public async Task Create_ThenGet_ReturnsTheJob()
    {
        var job = NewJob(payload: [1, 2, 3, 0, 255]) with { CorrelationId = "correlation", ScheduleName = "nightly" };

        Assert.NotNull(await Store.CreateAsync(job, TestCancellationToken));

        var stored = await Store.GetAsync(job.Id, TestCancellationToken);
        Assert.NotNull(stored);
        Assert.Equal(job.Name, stored.Name);
        Assert.Equal(JobState.Queued, stored.State);
        Assert.Equal(0, stored.Attempt);
        Assert.Equal([1, 2, 3, 0, 255], stored.Payload.ToArray());
        Assert.Equal("correlation", stored.CorrelationId);
        Assert.Equal("nightly", stored.ScheduleName);
        AssertClose(job.AvailableAt, stored.AvailableAt);
        Assert.Null(await Store.GetAsync(Guid.NewGuid().ToString("N"), TestCancellationToken));
    }

    /// <summary>Creating a job whose id exists returns false and changes nothing.</summary>
    [Fact]
    public async Task Create_WithAnExistingId_ReturnsFalseAndKeepsTheOriginal()
    {
        var job = NewJob(payload: [1]);
        Assert.NotNull(await Store.CreateAsync(job, TestCancellationToken));

        Assert.Null(await Store.CreateAsync(job with { Payload = new byte[] { 2 } }, TestCancellationToken));

        Assert.Equal([1], (await Store.GetAsync(job.Id, TestCancellationToken))!.Payload.ToArray());
    }

    /// <summary>A claim takes a due job, marks it running and sets its attempt, worker, claim token and lease.</summary>
    [Fact]
    public async Task Claim_ReturnsADueJobAndMarksItRunning()
    {
        var job = NewJob();
        await Store.CreateAsync(job, TestCancellationToken);

        var claimed = await Store.ClaimOneAsync(Claim(job.Name, lease: TimeSpan.FromMinutes(1)), TestCancellationToken);

        Assert.NotNull(claimed);
        Assert.Equal(job.Id, claimed.Id);
        Assert.Equal(JobState.Running, claimed.State);
        Assert.Equal(1, claimed.Attempt);
        Assert.False(String.IsNullOrEmpty(claimed.ClaimToken));
        Assert.Equal("worker-1", claimed.WorkerId);
        Assert.NotNull(claimed.StartedAt);
        Assert.True(claimed.LeaseExpiresAt > DateTimeOffset.UtcNow.AddSeconds(30));
        Assert.Equal(JobState.Running, (await Store.GetAsync(job.Id, TestCancellationToken))!.State);
        Assert.Null(await Store.ClaimOneAsync(Claim(job.Name), TestCancellationToken));
    }

    /// <summary>
    /// A job created to be available after a delay is timed by the store's clock, whatever <see cref="JobInfo.AvailableAt"/>
    /// the caller's clock gave it, and is scheduled for when it became available unless the caller set <see cref="JobInfo.ScheduledFor"/>.
    /// </summary>
    [Fact]
    public async Task CreateWithAvailableAfter_UsesTheStoresClockInsteadOfAvailableAt()
    {
        var aheadOfTheStore = DateTimeOffset.UtcNow.AddHours(1);
        var immediate = NewJob() with { AvailableAt = aheadOfTheStore };
        var delayed = NewJob() with { AvailableAt = DateTimeOffset.UtcNow.AddHours(-1) };
        var scheduled = NewJob() with { AvailableAt = aheadOfTheStore, ScheduledFor = aheadOfTheStore };

        Assert.NotNull(await Store.CreateAsync(immediate, TimeSpan.Zero, TestCancellationToken));
        Assert.NotNull(await Store.CreateAsync(delayed, TimeSpan.FromHours(1), TestCancellationToken));
        Assert.NotNull(await Store.CreateAsync(scheduled, TimeSpan.Zero, TestCancellationToken));
        Assert.Null(await Store.CreateAsync(immediate, TimeSpan.Zero, TestCancellationToken));

        var claimed = await Store.ClaimOneAsync(Claim(immediate.Name), TestCancellationToken);
        Assert.NotNull(claimed);
        Assert.True(claimed.AvailableAt < aheadOfTheStore.AddMinutes(-30), $"The job was created available at {claimed.AvailableAt}, from the caller's clock.");
        Assert.Equal(claimed.AvailableAt, claimed.ScheduledFor);
        Assert.Null(await Store.ClaimOneAsync(Claim(delayed.Name), TestCancellationToken));
        Assert.True((await Store.GetAsync(delayed.Id, TestCancellationToken))!.AvailableAt > DateTimeOffset.UtcNow.AddMinutes(30));
        Assert.Equal(aheadOfTheStore.UtcTicks / TimeSpan.TicksPerMillisecond, (await Store.ClaimOneAsync(Claim(scheduled.Name), TestCancellationToken))!.ScheduledFor.UtcTicks / TimeSpan.TicksPerMillisecond);
    }

    /// <summary>A claim skips jobs that are not due yet and jobs with names it did not ask for.</summary>
    [Fact]
    public async Task Claim_IgnoresJobsThatAreNotDueOrNotRequested()
    {
        var later = NewJob() with { AvailableAt = DateTimeOffset.UtcNow.AddHours(1) };
        var other = NewJob();
        await Store.CreateAsync(later, TestCancellationToken);
        await Store.CreateAsync(other, TestCancellationToken);

        Assert.Null(await Store.ClaimOneAsync(Claim(later.Name), TestCancellationToken));
        Assert.Null(await Store.ClaimOneAsync(Claim(NewName()), TestCancellationToken));
        Assert.Equal(other.Id, (await Store.ClaimOneAsync(Claim(later.Name, other.Name), TestCancellationToken))?.Id);
    }

    /// <summary>Claims of one name return its jobs in the order they became due.</summary>
    [Fact]
    public async Task Claim_ReturnsTheJobDueLongestFirst()
    {
        string name = NewName();
        var now = DateTimeOffset.UtcNow;
        var newer = NewJob(name) with { AvailableAt = now.AddMinutes(-1) };
        var older = NewJob(name) with { AvailableAt = now.AddMinutes(-5) };
        await Store.CreateAsync(newer, TestCancellationToken);
        await Store.CreateAsync(older, TestCancellationToken);

        Assert.Equal(older.Id, (await Store.ClaimOneAsync(Claim(name), TestCancellationToken))?.Id);
        Assert.Equal(newer.Id, (await Store.ClaimOneAsync(Claim(name), TestCancellationToken))?.Id);
    }

    /// <summary>A claim of several names returns the job that has been due longest among all of them.</summary>
    [Fact]
    public async Task Claim_ReturnsTheJobDueLongestAcrossAllRequestedNames()
    {
        var now = DateTimeOffset.UtcNow;
        var recent = NewJob() with { AvailableAt = now.AddMinutes(-1) };
        var overdue = NewJob() with { AvailableAt = now.AddMinutes(-5) };
        await Store.CreateAsync(recent, TestCancellationToken);
        await Store.CreateAsync(overdue, TestCancellationToken);

        Assert.Equal(overdue.Id, (await Store.ClaimOneAsync(Claim(recent.Name, overdue.Name), TestCancellationToken))?.Id);
    }

    /// <summary>Concurrent claims never hand the same job to two workers.</summary>
    [Fact]
    public async Task Claim_FromConcurrentWorkers_ClaimsEachJobOnce()
    {
        string name = NewName();
        for (int i = 0; i < 20; i++)
            await Store.CreateAsync(NewJob(name), TestCancellationToken);

        var claimed = new ConcurrentBag<string>();
        await Parallel.ForEachAsync(Enumerable.Range(0, 8), TestCancellationToken, async (worker, token) =>
        {
            while (await Store.ClaimOneAsync(Claim(name) with { WorkerId = $"worker-{worker}" }, token) is { } job)
                claimed.Add(job.Id);
        });

        Assert.Equal(20, claimed.Count);
        Assert.Equal(20, claimed.Distinct().Count());
    }

    /// <summary>
    /// A batch claim takes up to the count asked for, those due longest first across the requested names, each running
    /// with the next attempt and its own claim token, which renews and completes only that job.
    /// </summary>
    [Fact]
    public async Task ClaimBatch_ClaimsUpToTheCountDueLongestFirstEachWithItsOwnToken()
    {
        string name = NewName(), other = NewName();
        var now = DateTimeOffset.UtcNow;
        var jobs = Enumerable.Range(0, 5).Select(i => NewJob(i % 2 == 0 ? name : other) with { AvailableAt = now.AddMinutes(-10 + i) }).ToList();
        foreach (var job in jobs)
            await Store.CreateAsync(job, TestCancellationToken);

        var claimed = await Store.ClaimAsync(Claim(name, other), 3, TestCancellationToken);

        Assert.Equal(jobs.Take(3).Select(j => j.Id), claimed.Select(j => j.Id));
        Assert.All(claimed, job =>
        {
            Assert.Equal(JobState.Running, job.State);
            Assert.Equal(1, job.Attempt);
            Assert.Equal("worker-1", job.WorkerId);
            Assert.NotNull(job.ClaimToken);
        });
        Assert.Equal(3, claimed.Select(j => j.ClaimToken).Distinct().Count());
        Assert.Equal(JobLeaseStatus.Lost, await Store.RenewAsync(claimed[0].Id, claimed[1].ClaimToken!, TimeSpan.FromMinutes(1), TestCancellationToken));
        Assert.True(await Store.CompleteAsync(claimed[1].Id, claimed[1].ClaimToken!, JobCompletion.Succeeded(TimeSpan.FromMinutes(1)), TestCancellationToken));
        Assert.Equal(JobLeaseStatus.Renewed, await Store.RenewAsync(claimed[0].Id, claimed[0].ClaimToken!, TimeSpan.FromMinutes(1), TestCancellationToken));

        var rest = await Store.ClaimAsync(Claim(name, other), 10, TestCancellationToken);
        Assert.Equal(jobs.Skip(3).Select(j => j.Id), rest.Select(j => j.Id));
        Assert.Empty(await Store.ClaimAsync(Claim(name, other), 10, TestCancellationToken));
    }

    /// <summary>Concurrent batch claims never hand the same job to two workers.</summary>
    [Fact]
    public async Task ClaimBatch_FromConcurrentWorkers_ClaimsEachJobOnce()
    {
        string name = NewName();
        for (int i = 0; i < 60; i++)
            await Store.CreateAsync(NewJob(name), TestCancellationToken);

        var claimed = new ConcurrentBag<string>();
        await Parallel.ForEachAsync(Enumerable.Range(0, 8), TestCancellationToken, async (worker, token) =>
        {
            while (await Store.ClaimAsync(Claim(name) with { WorkerId = $"worker-{worker}" }, 4, token) is { Count: > 0 } jobs)
            {
                foreach (var job in jobs)
                    claimed.Add(job.Id);
            }
        });

        Assert.Equal(60, claimed.Count);
        Assert.Equal(60, claimed.Distinct().Count());
    }

    /// <summary>A job whose lease ran out is claimed again with a new claim token and the next attempt.</summary>
    [Fact]
    public async Task Claim_AfterTheLeaseExpires_ReclaimsWithANewTokenAndAttempt()
    {
        var job = NewJob();
        await Store.CreateAsync(job, TestCancellationToken);
        var first = (await Store.ClaimOneAsync(Claim(job.Name, lease: ShortLease), TestCancellationToken))!;
        Assert.Null(await Store.ClaimOneAsync(Claim(job.Name), TestCancellationToken));

        var second = await WaitForClaimAsync(Claim(job.Name) with { WorkerId = "worker-2" });

        Assert.Equal(2, second.Attempt);
        Assert.NotEqual(first.ClaimToken, second.ClaimToken);
        Assert.Equal("worker-2", second.WorkerId);
    }

    /// <summary>Renewing extends the lease, and reports when cancellation has been requested.</summary>
    [Fact]
    public async Task Renew_ExtendsTheLeaseAndReportsCancellation()
    {
        var job = NewJob();
        var control = NewJob();
        await Store.CreateAsync(job, TestCancellationToken);
        await Store.CreateAsync(control, TestCancellationToken);
        var claimed = (await Store.ClaimOneAsync(Claim(job.Name, lease: ShortLease), TestCancellationToken))!;
        await Store.ClaimOneAsync(Claim(control.Name, lease: ShortLease), TestCancellationToken);

        Assert.Equal(JobLeaseStatus.Renewed, await Store.RenewAsync(job.Id, claimed.ClaimToken!, TimeSpan.FromMinutes(1), TestCancellationToken));
        await WaitForClaimAsync(Claim(control.Name));
        Assert.Null(await Store.ClaimOneAsync(Claim(job.Name), TestCancellationToken));

        Assert.True(await Store.RequestCancellationAsync(job.Id, TimeSpan.FromMinutes(1), TestCancellationToken));
        Assert.Equal(JobLeaseStatus.CancellationRequested, await Store.RenewAsync(job.Id, claimed.ClaimToken!, TimeSpan.FromMinutes(1), TestCancellationToken));
        Assert.True((await Store.GetAsync(job.Id, TestCancellationToken))!.CancellationRequested);
        Assert.Equal(JobLeaseStatus.Lost, await Store.RenewAsync(job.Id, "not-the-token", TimeSpan.FromMinutes(1), TestCancellationToken));
    }

    /// <summary>A renewal that comes after the lease ran out, but before another claim, keeps the job.</summary>
    [Fact]
    public async Task Renew_AfterTheLeaseExpiresButBeforeAReclaim_KeepsTheJob()
    {
        var job = NewJob();
        var control = NewJob();
        await Store.CreateAsync(job, TestCancellationToken);
        await Store.CreateAsync(control, TestCancellationToken);
        var claimed = (await Store.ClaimOneAsync(Claim(job.Name, lease: ShortLease), TestCancellationToken))!;
        await Store.ClaimOneAsync(Claim(control.Name, lease: ShortLease), TestCancellationToken);
        await WaitForClaimAsync(Claim(control.Name));

        Assert.Equal(JobLeaseStatus.Renewed, await Store.RenewAsync(job.Id, claimed.ClaimToken!, TimeSpan.FromMinutes(1), TestCancellationToken));
        Assert.Null(await Store.ClaimOneAsync(Claim(job.Name), TestCancellationToken));
    }

    /// <summary>Completing as succeeded records the state, message and completion time, and clears the claim so a second completion is rejected.</summary>
    [Fact]
    public async Task Complete_Succeeded_RecordsTheResultAndClearsTheClaim()
    {
        var job = NewJob();
        await Store.CreateAsync(job, TestCancellationToken);
        var claimed = (await Store.ClaimOneAsync(Claim(job.Name), TestCancellationToken))!;

        Assert.True(await Store.CompleteAsync(job.Id, claimed.ClaimToken!, JobCompletion.Succeeded(TimeSpan.FromMinutes(5), "all done"), TestCancellationToken));

        var stored = (await Store.GetAsync(job.Id, TestCancellationToken))!;
        Assert.Equal(JobState.Succeeded, stored.State);
        Assert.Equal("all done", stored.Message);
        Assert.NotNull(stored.CompletedAt);
        Assert.Null(stored.ClaimToken);
        Assert.False(await Store.CompleteAsync(job.Id, claimed.ClaimToken!, JobCompletion.Failed(TimeSpan.FromMinutes(5), "late"), TestCancellationToken));
        Assert.Equal(JobState.Succeeded, (await Store.GetAsync(job.Id, TestCancellationToken))!.State);
    }

    /// <summary>Completion is accepted for the current claim token, even after its lease ran out, and rejected for a replaced one.</summary>
    [Fact]
    public async Task Complete_IsFencedByTheClaimTokenNotTheLease()
    {
        var reclaimed = NewJob();
        var expired = NewJob();
        await Store.CreateAsync(reclaimed, TestCancellationToken);
        await Store.CreateAsync(expired, TestCancellationToken);
        var lapsed = (await Store.ClaimOneAsync(Claim(expired.Name, lease: ShortLease), TestCancellationToken))!;
        var first = (await Store.ClaimOneAsync(Claim(reclaimed.Name, lease: ShortLease), TestCancellationToken))!;
        var second = await WaitForClaimAsync(Claim(reclaimed.Name));

        Assert.False(await Store.CompleteAsync(reclaimed.Id, first.ClaimToken!, JobCompletion.Succeeded(TimeSpan.FromMinutes(5)), TestCancellationToken));
        Assert.True(await Store.CompleteAsync(reclaimed.Id, second.ClaimToken!, JobCompletion.Succeeded(TimeSpan.FromMinutes(5)), TestCancellationToken));
        Assert.True(await Store.CompleteAsync(expired.Id, lapsed.ClaimToken!, JobCompletion.Succeeded(TimeSpan.FromMinutes(5)), TestCancellationToken));
        Assert.Equal(JobState.Succeeded, (await Store.GetAsync(expired.Id, TestCancellationToken))!.State);
    }

    /// <summary>A retry queues the job again once the delay has passed, keeping the attempt and the error.</summary>
    [Fact]
    public async Task Complete_Retry_RequeuesAfterTheDelayAndKeepsTheError()
    {
        var job = NewJob();
        await Store.CreateAsync(job, TestCancellationToken);
        var claimed = (await Store.ClaimOneAsync(Claim(job.Name), TestCancellationToken))!;

        Assert.True(await Store.CompleteAsync(job.Id, claimed.ClaimToken!, JobCompletion.Retry(ShortLease, "transient"), TestCancellationToken));

        var stored = (await Store.GetAsync(job.Id, TestCancellationToken))!;
        Assert.Equal(JobState.Queued, stored.State);
        Assert.Equal(1, stored.Attempt);
        Assert.Equal("transient", stored.Error);
        Assert.Null(await Store.ClaimOneAsync(Claim(job.Name), TestCancellationToken));

        Assert.Equal(2, (await WaitForClaimAsync(Claim(job.Name))).Attempt);
    }

    /// <summary>A release queues the job again at once without counting the attempt.</summary>
    [Fact]
    public async Task Complete_Release_RefundsTheAttemptAndRequeuesImmediately()
    {
        var job = NewJob();
        await Store.CreateAsync(job, TestCancellationToken);
        var claimed = (await Store.ClaimOneAsync(Claim(job.Name), TestCancellationToken))!;

        Assert.True(await Store.CompleteAsync(job.Id, claimed.ClaimToken!, JobCompletion.Release(), TestCancellationToken));

        var again = await Store.ClaimOneAsync(Claim(job.Name), TestCancellationToken);
        Assert.NotNull(again);
        Assert.Equal(1, again.Attempt);
    }

    /// <summary>Progress is recorded for the current claim token and rejected for any other.</summary>
    [Fact]
    public async Task ReportProgress_IsRecordedOnlyForTheCurrentClaim()
    {
        var job = NewJob();
        await Store.CreateAsync(job, TestCancellationToken);
        var claimed = (await Store.ClaimOneAsync(Claim(job.Name), TestCancellationToken))!;

        Assert.True(await Store.ReportProgressAsync(job.Id, claimed.ClaimToken!, 40, "reading", TestCancellationToken));
        Assert.True(await Store.ReportProgressAsync(job.Id, claimed.ClaimToken!, 60, null, TestCancellationToken));
        Assert.False(await Store.ReportProgressAsync(job.Id, "not-the-token", 90, "nope", TestCancellationToken));

        var stored = (await Store.GetAsync(job.Id, TestCancellationToken))!;
        Assert.Equal(60, stored.Progress);
        Assert.Equal("reading", stored.Message);
    }

    /// <summary>Requesting cancellation cancels a queued job and flags a running one for its worker; it returns false for a finished or unknown job.</summary>
    [Fact]
    public async Task RequestCancellation_CancelsQueuedJobsAndFlagsRunningOnes()
    {
        var queued = NewJob();
        var running = NewJob();
        await Store.CreateAsync(queued, TestCancellationToken);
        await Store.CreateAsync(running, TestCancellationToken);
        await Store.ClaimOneAsync(Claim(running.Name), TestCancellationToken);

        Assert.True(await Store.RequestCancellationAsync(queued.Id, TimeSpan.FromMinutes(5), TestCancellationToken));
        Assert.True(await Store.RequestCancellationAsync(running.Id, TimeSpan.FromMinutes(5), TestCancellationToken));

        var cancelled = (await Store.GetAsync(queued.Id, TestCancellationToken))!;
        Assert.Equal(JobState.Cancelled, cancelled.State);
        Assert.NotNull(cancelled.CompletedAt);
        Assert.Null(await Store.ClaimOneAsync(Claim(queued.Name), TestCancellationToken));
        var flagged = (await Store.GetAsync(running.Id, TestCancellationToken))!;
        Assert.Equal(JobState.Running, flagged.State);
        Assert.True(flagged.CancellationRequested);

        Assert.False(await Store.RequestCancellationAsync(queued.Id, TimeSpan.FromMinutes(5), TestCancellationToken));
        Assert.False(await Store.RequestCancellationAsync(Guid.NewGuid().ToString("N"), TimeSpan.FromMinutes(5), TestCancellationToken));
    }

    /// <summary>Queries and counts filter by state and name, and queries page through jobs newest first.</summary>
    [Fact]
    public async Task QueryAndCount_FilterByStatusAndName_NewestFirst()
    {
        string name = NewName();
        var start = DateTimeOffset.UtcNow.AddMinutes(-10);
        var jobs = Enumerable.Range(0, 5).Select(i => NewJob(name) with { CreatedAt = start.AddSeconds(i) }).ToList();
        foreach (var job in jobs)
            await Store.CreateAsync(job, TestCancellationToken);
        await Store.CreateAsync(NewJob(), TestCancellationToken);

        var pages = new List<JobPage<JobInfo>>();
        string? continuation = null;
        do
        {
            var page = await Store.QueryAsync(new JobQuery { Name = name, Limit = 2, ContinuationToken = continuation }, TestCancellationToken);
            pages.Add(page);
            continuation = page.ContinuationToken;
        } while (continuation is not null);

        Assert.Equal(jobs.Select(j => j.Id).Reverse(), pages.SelectMany(p => p.Jobs).Select(j => j.Id));
        Assert.Equal(3, pages.Count);

        await Store.ClaimOneAsync(Claim(name), TestCancellationToken);
        Assert.Equal(5, await Store.CountAsync(name: name, cancellationToken: TestCancellationToken));
        Assert.Equal(4, await Store.CountAsync(JobState.Queued, name, TestCancellationToken));
        Assert.Equal(1, await Store.CountAsync(JobState.Running, name, TestCancellationToken));
        Assert.Single((await Store.QueryAsync(new JobQuery { Name = name, State = JobState.Running }, TestCancellationToken)).Jobs);
    }

    /// <summary>A finished job disappears once its retention has passed.</summary>
    [Fact]
    public async Task FinishedJobs_ExpireAfterTheirRetention()
    {
        var job = NewJob();
        await Store.CreateAsync(job, TestCancellationToken);
        var claimed = (await Store.ClaimOneAsync(Claim(job.Name), TestCancellationToken))!;
        await Store.CompleteAsync(job.Id, claimed.ClaimToken!, JobCompletion.Succeeded(ShortLease), TestCancellationToken);
        Assert.NotNull(await Store.GetAsync(job.Id, TestCancellationToken));

        await WaitUntilAsync(async () => await Store.GetAsync(job.Id, TestCancellationToken) is null);

        Assert.Equal(0, await Store.CountAsync(name: job.Name, cancellationToken: TestCancellationToken));
        Assert.Equal(0, await Store.CountAsync(JobState.Succeeded, job.Name, TestCancellationToken));
        Assert.NotNull(await Store.CreateAsync(job, TestCancellationToken));
    }

    /// <summary>Claiming and retrying a job keep the fields they do not change, such as the payload, correlation id and schedule.</summary>
    [Fact]
    public async Task ClaimAndRetry_KeepTheJobsOtherFields()
    {
        var createdAt = DateTimeOffset.UtcNow.AddHours(-1);
        var job = NewJob(payload: [9, 8, 7]) with { CorrelationId = "correlation", ScheduleName = "hourly", CreatedAt = createdAt, ConcurrencyKey = "project-1", DeduplicationKey = "reset" };
        await Store.CreateAsync(job, TestCancellationToken);

        var claimed = (await Store.ClaimOneAsync(Claim(job.Name), TestCancellationToken))!;
        AssertKeptFields(claimed);

        Assert.True(await Store.CompleteAsync(job.Id, claimed.ClaimToken!, JobCompletion.Retry(TimeSpan.Zero, "transient"), TestCancellationToken));
        var retried = (await Store.GetAsync(job.Id, TestCancellationToken))!;
        AssertKeptFields(retried);
        Assert.Equal(claimed.StartedAt, retried.StartedAt);
        Assert.Null(retried.ClaimToken);
        Assert.Null(retried.WorkerId);
        Assert.Null(retried.LeaseExpiresAt);

        AssertKeptFields(await WaitForClaimAsync(Claim(job.Name)));

        void AssertKeptFields(JobInfo stored)
        {
            Assert.Equal(job.Name, stored.Name);
            Assert.Equal([9, 8, 7], stored.Payload.ToArray());
            Assert.Equal("correlation", stored.CorrelationId);
            Assert.Equal("hourly", stored.ScheduleName);
            Assert.Equal("project-1", stored.ConcurrencyKey);
            Assert.Equal("reset", stored.DeduplicationKey);
            AssertClose(createdAt, stored.CreatedAt);
        }
    }

    /// <summary>
    /// <see cref="JobInfo.ScheduledFor"/> defaults to <see cref="JobInfo.AvailableAt"/> at creation and stays the same
    /// through claims, retries, releases and reclaims, while <see cref="JobInfo.AvailableAt"/> moves.
    /// </summary>
    [Fact]
    public async Task CompleteRetryAndRelease_KeepScheduledFor()
    {
        var scheduledFor = DateTimeOffset.UtcNow.AddMinutes(-10);
        var job = NewJob() with { AvailableAt = scheduledFor, ScheduledFor = scheduledFor };
        var unset = NewJob();
        await Store.CreateAsync(job, TestCancellationToken);
        await Store.CreateAsync(unset, TestCancellationToken);
        AssertClose(unset.AvailableAt, (await Store.GetAsync(unset.Id, TestCancellationToken))!.ScheduledFor);

        var first = (await Store.ClaimOneAsync(Claim(job.Name), TestCancellationToken))!;
        AssertClose(scheduledFor, first.ScheduledFor);
        Assert.True(await Store.CompleteAsync(job.Id, first.ClaimToken!, JobCompletion.Retry(TimeSpan.Zero, "transient"), TestCancellationToken));
        var retried = (await Store.GetAsync(job.Id, TestCancellationToken))!;
        AssertClose(scheduledFor, retried.ScheduledFor);
        Assert.True(retried.AvailableAt > scheduledFor.AddMinutes(5));

        var second = await WaitForClaimAsync(Claim(job.Name));
        AssertClose(scheduledFor, second.ScheduledFor);
        Assert.True(await Store.CompleteAsync(job.Id, second.ClaimToken!, JobCompletion.Release(), TestCancellationToken));
        AssertClose(scheduledFor, (await Store.GetAsync(job.Id, TestCancellationToken))!.ScheduledFor);

        await Store.ClaimOneAsync(Claim(job.Name, lease: ShortLease), TestCancellationToken);
        var reclaimed = await WaitForClaimAsync(Claim(job.Name));
        AssertClose(scheduledFor, reclaimed.ScheduledFor);
        Assert.True(await Store.CompleteAsync(job.Id, reclaimed.ClaimToken!, JobCompletion.Succeeded(TimeSpan.FromMinutes(5)), TestCancellationToken));
        AssertClose(scheduledFor, (await Store.GetAsync(job.Id, TestCancellationToken))!.ScheduledFor);
        AssertClose(scheduledFor, Assert.Single((await Store.QueryAsync(new JobQuery { Name = job.Name }, TestCancellationToken)).Jobs).ScheduledFor);
    }

    /// <summary>Every header round-trips exactly, through reads, claims and retries.</summary>
    [Fact]
    public async Task Create_WithHeaders_KeepsThemThroughGetClaimAndRetry()
    {
        var headers = new Dictionary<string, string>
        {
            ["traceparent"] = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01",
            ["tracestate"] = "vendor=1,other=2",
            ["tenant:id"] = "acme / ünïcode",
            ["Tenant:Id"] = "case matters",
            ["empty"] = ""
        };
        var job = NewJob() with { Headers = headers };
        var plain = NewJob();
        await Store.CreateAsync(job, TestCancellationToken);
        await Store.CreateAsync(plain, TestCancellationToken);

        AssertHeaders((await Store.GetAsync(job.Id, TestCancellationToken))!);
        var claimed = (await Store.ClaimOneAsync(Claim(job.Name), TestCancellationToken))!;
        AssertHeaders(claimed);
        Assert.True(await Store.CompleteAsync(job.Id, claimed.ClaimToken!, JobCompletion.Retry(TimeSpan.Zero, "transient"), TestCancellationToken));
        AssertHeaders((await Store.GetAsync(job.Id, TestCancellationToken))!);
        AssertHeaders(await WaitForClaimAsync(Claim(job.Name)));

        Assert.Empty((await Store.GetAsync(plain.Id, TestCancellationToken))!.Headers);
        Assert.Empty((await Store.ClaimOneAsync(Claim(plain.Name), TestCancellationToken))!.Headers);

        void AssertHeaders(JobInfo stored)
        {
            Assert.Equal(headers.OrderBy(h => h.Key, StringComparer.Ordinal), stored.Headers.OrderBy(h => h.Key, StringComparer.Ordinal));
        }
    }

    /// <summary>A succeeded job loses its payload and keeps the rest of its record; failed and cancelled jobs keep their payload.</summary>
    [Fact]
    public async Task Complete_Succeeded_DropsThePayloadAndKeepsTheRestWhileFailedAndCancelledJobsKeepTheirs()
    {
        var succeeded = NewJob(payload: [1, 2, 3]) with { CorrelationId = "correlation", ScheduleName = "nightly", Headers = new Dictionary<string, string> { ["tenant"] = "acme" } };
        var failed = NewJob(payload: [4, 5]);
        var cancelled = NewJob(payload: [6]);
        var cancelledWhileQueued = NewJob(payload: [7]);
        foreach (var job in new[] { succeeded, failed, cancelled, cancelledWhileQueued })
            await Store.CreateAsync(job, TestCancellationToken);

        await ClaimAndCompleteAsync(succeeded, JobCompletion.Succeeded(TimeSpan.FromMinutes(5), "done"));
        await ClaimAndCompleteAsync(failed, JobCompletion.Failed(TimeSpan.FromMinutes(5), "boom"));
        await ClaimAndCompleteAsync(cancelled, JobCompletion.Cancelled(TimeSpan.FromMinutes(5)));
        Assert.True(await Store.RequestCancellationAsync(cancelledWhileQueued.Id, TimeSpan.FromMinutes(5), TestCancellationToken));

        var stored = (await Store.GetAsync(succeeded.Id, TestCancellationToken))!;
        Assert.True(stored.Payload.IsEmpty);
        Assert.Equal(JobState.Succeeded, stored.State);
        Assert.Equal(succeeded.Name, stored.Name);
        Assert.Equal(1, stored.Attempt);
        Assert.Equal("done", stored.Message);
        Assert.Equal("correlation", stored.CorrelationId);
        Assert.Equal("nightly", stored.ScheduleName);
        Assert.Equal("acme", Assert.Single(stored.Headers).Value);
        Assert.NotNull(stored.StartedAt);
        Assert.NotNull(stored.CompletedAt);
        Assert.True(Assert.Single((await Store.QueryAsync(new JobQuery { Name = succeeded.Name }, TestCancellationToken)).Jobs).Payload.IsEmpty);
        Assert.Equal([4, 5], (await Store.GetAsync(failed.Id, TestCancellationToken))!.Payload.ToArray());
        Assert.Equal([6], (await Store.GetAsync(cancelled.Id, TestCancellationToken))!.Payload.ToArray());
        Assert.Equal([7], (await Store.GetAsync(cancelledWhileQueued.Id, TestCancellationToken))!.Payload.ToArray());

        async Task ClaimAndCompleteAsync(JobInfo job, JobCompletion completion)
        {
            var claimed = (await Store.ClaimOneAsync(Claim(job.Name), TestCancellationToken))!;
            Assert.True(await Store.CompleteAsync(job.Id, claimed.ClaimToken!, completion, TestCancellationToken));
        }
    }

    /// <summary>Completing as failed or cancelled records the state, error or message and completion time, and clears the claim.</summary>
    [Fact]
    public async Task Complete_FailedAndCancelled_RecordTheirStatusAndClearTheClaim()
    {
        var failed = NewJob();
        var cancelled = NewJob();
        await Store.CreateAsync(failed, TestCancellationToken);
        await Store.CreateAsync(cancelled, TestCancellationToken);
        var failedClaim = (await Store.ClaimOneAsync(Claim(failed.Name), TestCancellationToken))!;
        var cancelledClaim = (await Store.ClaimOneAsync(Claim(cancelled.Name), TestCancellationToken))!;

        Assert.True(await Store.CompleteAsync(failed.Id, failedClaim.ClaimToken!, JobCompletion.Failed(TimeSpan.FromMinutes(5), "boom"), TestCancellationToken));
        Assert.True(await Store.CompleteAsync(cancelled.Id, cancelledClaim.ClaimToken!, JobCompletion.Cancelled(TimeSpan.FromMinutes(5), "stopped"), TestCancellationToken));

        var storedFailure = (await Store.GetAsync(failed.Id, TestCancellationToken))!;
        Assert.Equal(JobState.Failed, storedFailure.State);
        Assert.Equal("boom", storedFailure.Error);
        Assert.Equal(1, storedFailure.Attempt);
        AssertFinished(storedFailure);
        var storedCancellation = (await Store.GetAsync(cancelled.Id, TestCancellationToken))!;
        Assert.Equal(JobState.Cancelled, storedCancellation.State);
        Assert.Equal("stopped", storedCancellation.Message);
        AssertFinished(storedCancellation);
        Assert.Null(await Store.ClaimOneAsync(Claim(failed.Name, cancelled.Name), TestCancellationToken));

        static void AssertFinished(JobInfo stored)
        {
            Assert.NotNull(stored.CompletedAt);
            Assert.Null(stored.ClaimToken);
            Assert.Null(stored.WorkerId);
            Assert.Null(stored.LeaseExpiresAt);
        }
    }

    /// <summary>A success after a failed attempt clears the error.</summary>
    [Fact]
    public async Task Complete_SucceededAfterARetry_ClearsTheError()
    {
        var job = NewJob();
        await Store.CreateAsync(job, TestCancellationToken);
        var first = (await Store.ClaimOneAsync(Claim(job.Name), TestCancellationToken))!;
        await Store.CompleteAsync(job.Id, first.ClaimToken!, JobCompletion.Retry(TimeSpan.Zero, "transient"), TestCancellationToken);
        var second = await WaitForClaimAsync(Claim(job.Name));

        Assert.True(await Store.CompleteAsync(job.Id, second.ClaimToken!, JobCompletion.Succeeded(TimeSpan.FromMinutes(5)), TestCancellationToken));

        var stored = (await Store.GetAsync(job.Id, TestCancellationToken))!;
        Assert.Equal(JobState.Succeeded, stored.State);
        Assert.Null(stored.Error);
        Assert.Equal(2, stored.Attempt);
    }

    /// <summary>A completion racing a claim of the same expired lease either completes the job or loses it to the claim, never both.</summary>
    [Fact]
    public Task Complete_RacingAReclaim_EitherCompletesOrIsReclaimed()
    {
        return Task.WhenAll(Enumerable.Range(0, 20).Select(async _ =>
        {
            var job = NewJob();
            await Store.CreateAsync(job, TestCancellationToken);
            var claimed = (await Store.ClaimOneAsync(Claim(job.Name, lease: TimeSpan.FromMilliseconds(1)), TestCancellationToken))!;
            await Task.Delay(TimeSpan.FromMilliseconds(20), TestCancellationToken);

            var complete = Store.CompleteAsync(job.Id, claimed.ClaimToken!, JobCompletion.Succeeded(TimeSpan.FromMinutes(5)), TestCancellationToken);
            var reclaim = Store.ClaimOneAsync(Claim(job.Name), TestCancellationToken);
            bool completed = await complete;
            var reclaimed = await reclaim;

            Assert.NotEqual(completed, reclaimed is not null);
            Assert.Equal(completed ? JobState.Succeeded : JobState.Running, (await Store.GetAsync(job.Id, TestCancellationToken))?.State);
        }));
    }

    /// <summary>Renewals and progress reports with a replaced claim token are rejected.</summary>
    [Fact]
    public async Task RenewAndReportProgress_WithATokenFromBeforeAReclaim_AreRejected()
    {
        var job = NewJob();
        await Store.CreateAsync(job, TestCancellationToken);
        var first = (await Store.ClaimOneAsync(Claim(job.Name, lease: ShortLease), TestCancellationToken))!;
        var second = await WaitForClaimAsync(Claim(job.Name) with { WorkerId = "worker-2" });

        Assert.Equal(JobLeaseStatus.Lost, await Store.RenewAsync(job.Id, first.ClaimToken!, TimeSpan.FromMinutes(1), TestCancellationToken));
        Assert.False(await Store.ReportProgressAsync(job.Id, first.ClaimToken!, 90, "stale", TestCancellationToken));

        var stored = (await Store.GetAsync(job.Id, TestCancellationToken))!;
        Assert.Equal(second.ClaimToken, stored.ClaimToken);
        Assert.Equal("worker-2", stored.WorkerId);
        Assert.Null(stored.Progress);
        Assert.Null(stored.Message);
        Assert.Equal(JobLeaseStatus.Renewed, await Store.RenewAsync(job.Id, second.ClaimToken!, TimeSpan.FromMinutes(1), TestCancellationToken));
    }

    /// <summary>A job reclaimed after its lease ran out keeps its cancellation request.</summary>
    [Fact]
    public async Task Claim_AfterTheLeaseExpires_KeepsTheCancellationRequest()
    {
        var job = NewJob();
        await Store.CreateAsync(job, TestCancellationToken);
        await Store.ClaimOneAsync(Claim(job.Name, lease: ShortLease), TestCancellationToken);
        Assert.True(await Store.RequestCancellationAsync(job.Id, TimeSpan.FromMinutes(5), TestCancellationToken));

        var reclaimed = await WaitForClaimAsync(Claim(job.Name));

        Assert.True(reclaimed.CancellationRequested);
        Assert.Equal(JobLeaseStatus.CancellationRequested, await Store.RenewAsync(job.Id, reclaimed.ClaimToken!, TimeSpan.FromMinutes(1), TestCancellationToken));
    }

    /// <summary>A queued job that was cancelled disappears after the retention passed with the request, and its id can be reused.</summary>
    [Fact]
    public async Task RequestCancellation_OfAQueuedJob_ExpiresAfterTheRetention()
    {
        var job = NewJob();
        await Store.CreateAsync(job, TestCancellationToken);

        Assert.True(await Store.RequestCancellationAsync(job.Id, ShortLease, TestCancellationToken));
        Assert.Equal(JobState.Cancelled, (await Store.GetAsync(job.Id, TestCancellationToken))?.State);
        await WaitUntilAsync(async () => await Store.GetAsync(job.Id, TestCancellationToken) is null);

        Assert.Equal(0, await Store.CountAsync(JobState.Cancelled, job.Name, TestCancellationToken));
        Assert.Empty((await Store.QueryAsync(new JobQuery { Name = job.Name }, TestCancellationToken)).Jobs);
        Assert.NotNull(await Store.CreateAsync(job, TestCancellationToken));
    }

    /// <summary>Queries and counts by state find succeeded, failed and cancelled jobs under their own state.</summary>
    [Fact]
    public async Task QueryAndCount_FinishedAndCancelledJobs_FilterByTheirStatus()
    {
        string name = NewName();
        var now = DateTimeOffset.UtcNow;
        var succeeded = NewJob(name) with { AvailableAt = now.AddMinutes(-4) };
        var failed = NewJob(name) with { AvailableAt = now.AddMinutes(-3) };
        var cancelledWhileRunning = NewJob(name) with { AvailableAt = now.AddMinutes(-2) };
        var cancelledWhileQueued = NewJob(name);
        foreach (var job in new[] { succeeded, failed, cancelledWhileRunning, cancelledWhileQueued })
            await Store.CreateAsync(job, TestCancellationToken);

        Assert.True(await Store.RequestCancellationAsync(cancelledWhileQueued.Id, TimeSpan.FromMinutes(5), TestCancellationToken));
        var retain = TimeSpan.FromMinutes(5);
        foreach (var (job, completion) in new[] { (succeeded, JobCompletion.Succeeded(retain)), (failed, JobCompletion.Failed(retain, "boom")), (cancelledWhileRunning, JobCompletion.Cancelled(retain)) })
        {
            var claimed = (await Store.ClaimOneAsync(Claim(name), TestCancellationToken))!;
            Assert.Equal(job.Id, claimed.Id);
            Assert.True(await Store.CompleteAsync(claimed.Id, claimed.ClaimToken!, completion, TestCancellationToken));
        }

        Assert.Equal(0, await Store.CountAsync(JobState.Queued, name, TestCancellationToken));
        Assert.Equal(0, await Store.CountAsync(JobState.Running, name, TestCancellationToken));
        Assert.Equal(1, await Store.CountAsync(JobState.Succeeded, name, TestCancellationToken));
        Assert.Equal(1, await Store.CountAsync(JobState.Failed, name, TestCancellationToken));
        Assert.Equal(2, await Store.CountAsync(JobState.Cancelled, name, TestCancellationToken));
        Assert.Equal(4, await Store.CountAsync(name: name, cancellationToken: TestCancellationToken));

        Assert.Equal([succeeded.Id], await QueryIdsAsync(JobState.Succeeded));
        Assert.Equal([failed.Id], await QueryIdsAsync(JobState.Failed));
        Assert.Equal(new[] { cancelledWhileRunning.Id, cancelledWhileQueued.Id }.Order(), await QueryIdsAsync(JobState.Cancelled));
        Assert.Empty(await QueryIdsAsync(JobState.Queued));
        Assert.Contains(failed.Id, (await Store.QueryAsync(new JobQuery { State = JobState.Failed, Limit = 1000 }, TestCancellationToken)).Jobs.Select(j => j.Id));

        async Task<string[]> QueryIdsAsync(JobState status) =>
            (await Store.QueryAsync(new JobQuery { Name = name, State = status }, TestCancellationToken)).Jobs.Select(j => j.Id).Order().ToArray();
    }

    /// <summary>Every operation throws <see cref="ArgumentException"/> for a missing job id or claim token, or an invalid claim request.</summary>
    [Fact]
    public async Task Operations_WithAMissingIdOrToken_ThrowArgumentException()
    {
        var lease = TimeSpan.FromMinutes(1);
        var done = JobCompletion.Succeeded(lease);
        foreach (string? missing in new[] { null, "", " " })
        {
            await Assert.ThrowsAnyAsync<ArgumentException>(() => Store.GetAsync(missing!, TestCancellationToken));
            await Assert.ThrowsAnyAsync<ArgumentException>(() => Store.RenewAsync(missing!, "token", lease, TestCancellationToken));
            await Assert.ThrowsAnyAsync<ArgumentException>(() => Store.RenewAsync("job", missing!, lease, TestCancellationToken));
            await Assert.ThrowsAnyAsync<ArgumentException>(() => Store.ReportProgressAsync(missing!, "token", 50, null, TestCancellationToken));
            await Assert.ThrowsAnyAsync<ArgumentException>(() => Store.ReportProgressAsync("job", missing!, 50, null, TestCancellationToken));
            await Assert.ThrowsAnyAsync<ArgumentException>(() => Store.CompleteAsync(missing!, "token", done, TestCancellationToken));
            await Assert.ThrowsAnyAsync<ArgumentException>(() => Store.CompleteAsync("job", missing!, done, TestCancellationToken));
            await Assert.ThrowsAnyAsync<ArgumentException>(() => Store.RequestCancellationAsync(missing!, lease, TestCancellationToken));
            await Assert.ThrowsAnyAsync<ArgumentException>(() => Store.DeleteAsync(missing!, TestCancellationToken));
        }

        await Assert.ThrowsAnyAsync<ArgumentException>(() => Store.CompleteAsync("job", "token", null!, TestCancellationToken));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => Store.ClaimOneAsync(new JobClaimRequest { Names = [NewName()], WorkerId = " ", LeaseDuration = lease }, TestCancellationToken));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => Store.ClaimOneAsync(new JobClaimRequest { Names = [NewName()], WorkerId = "worker-1", LeaseDuration = TimeSpan.Zero }, TestCancellationToken));
    }

    /// <summary>A deleted job can no longer be read, and deleting it again returns false.</summary>
    [Fact]
    public async Task Delete_RemovesTheJob()
    {
        var job = NewJob();
        await Store.CreateAsync(job, TestCancellationToken);

        Assert.True(await Store.DeleteAsync(job.Id, TestCancellationToken));
        Assert.Null(await Store.GetAsync(job.Id, TestCancellationToken));
        Assert.False(await Store.DeleteAsync(job.Id, TestCancellationToken));
    }

    /// <summary>Deleting a running job rejects its worker's later renewals, progress reports and completion.</summary>
    [Fact]
    public async Task Delete_ARunningJob_FencesItsWorker()
    {
        var job = NewJob();
        await Store.CreateAsync(job, TestCancellationToken);
        var claimed = (await Store.ClaimOneAsync(Claim(job.Name), TestCancellationToken))!;

        Assert.True(await Store.DeleteAsync(job.Id, TestCancellationToken));

        Assert.Equal(JobLeaseStatus.Lost, await Store.RenewAsync(job.Id, claimed.ClaimToken!, TimeSpan.FromMinutes(1), TestCancellationToken));
        Assert.False(await Store.ReportProgressAsync(job.Id, claimed.ClaimToken!, 50, null, TestCancellationToken));
        Assert.False(await Store.CompleteAsync(job.Id, claimed.ClaimToken!, JobCompletion.Succeeded(TimeSpan.FromMinutes(1)), TestCancellationToken));
        Assert.Null(await Store.GetAsync(job.Id, TestCancellationToken));
    }

    /// <summary>
    /// A due job whose concurrency key a running job of its name holds is skipped without an attempt, while jobs with
    /// other keys, without a key, or of other names with the same key are claimed.
    /// </summary>
    [Fact]
    public async Task Claim_WithAConcurrencyKeyHeldByARunningJob_SkipsTheJobWithoutAnAttempt()
    {
        string name = NewName(), other = NewName();
        var now = DateTimeOffset.UtcNow;
        var first = NewJob(name) with { ConcurrencyKey = "a", AvailableAt = now.AddMinutes(-5) };
        var blocked = NewJob(name) with { ConcurrencyKey = "a", AvailableAt = now.AddMinutes(-4) };
        var otherKey = NewJob(name) with { ConcurrencyKey = "b", AvailableAt = now.AddMinutes(-3) };
        var noKey = NewJob(name) with { AvailableAt = now.AddMinutes(-2) };
        var otherName = NewJob(other) with { ConcurrencyKey = "a", AvailableAt = now.AddMinutes(-1) };
        foreach (var job in new[] { first, blocked, otherKey, noKey, otherName })
            await Store.CreateAsync(job, TestCancellationToken);

        Assert.Equal(first.Id, (await Store.ClaimOneAsync(Claim(name, other), TestCancellationToken))?.Id);
        Assert.Equal(otherKey.Id, (await Store.ClaimOneAsync(Claim(name, other), TestCancellationToken))?.Id);
        Assert.Equal(noKey.Id, (await Store.ClaimOneAsync(Claim(name, other), TestCancellationToken))?.Id);
        Assert.Equal(otherName.Id, (await Store.ClaimOneAsync(Claim(name, other), TestCancellationToken))?.Id);
        Assert.Null(await Store.ClaimOneAsync(Claim(name, other), TestCancellationToken));

        var skipped = (await Store.GetAsync(blocked.Id, TestCancellationToken))!;
        Assert.Equal(JobState.Queued, skipped.State);
        Assert.Equal(0, skipped.Attempt);
        Assert.Null(skipped.ClaimToken);
        Assert.Equal(1, await Store.CountAsync(JobState.Queued, name, TestCancellationToken));
    }

    /// <summary>
    /// However the holder of a concurrency key leaves running (succeeded, failed, cancelled, retried, released or
    /// deleted), the job waiting longest for the key becomes claimable at once, and the one after it waits its turn.
    /// </summary>
    [Fact]
    public async Task CompleteOrDelete_OfAConcurrencyKeyHolder_MakesTheNextJobWithTheKeyClaimable()
    {
        var retain = TimeSpan.FromMinutes(5);
        var endings = new (string Ending, Func<JobInfo, Task<bool>> End)[]
        {
            ("succeeded", job => Store.CompleteAsync(job.Id, job.ClaimToken!, JobCompletion.Succeeded(retain), TestCancellationToken)),
            ("failed", job => Store.CompleteAsync(job.Id, job.ClaimToken!, JobCompletion.Failed(retain, "error"), TestCancellationToken)),
            ("cancelled", job => Store.CompleteAsync(job.Id, job.ClaimToken!, JobCompletion.Cancelled(retain), TestCancellationToken)),
            ("retried", job => Store.CompleteAsync(job.Id, job.ClaimToken!, JobCompletion.Retry(TimeSpan.FromHours(1), "error"), TestCancellationToken)),
            ("released", job => Store.CompleteAsync(job.Id, job.ClaimToken!, JobCompletion.Release(), TestCancellationToken)),
            ("deleted", job => Store.DeleteAsync(job.Id, TestCancellationToken))
        };

        foreach (var (ending, end) in endings)
        {
            string name = NewName();
            var now = DateTimeOffset.UtcNow;
            var holder = NewJob(name) with { ConcurrencyKey = "key", AvailableAt = now.AddMinutes(-3) };
            var next = NewJob(name) with { ConcurrencyKey = "key", AvailableAt = now.AddMinutes(-2) };
            var last = NewJob(name) with { ConcurrencyKey = "key", AvailableAt = now.AddMinutes(-1) };
            foreach (var job in new[] { holder, next, last })
                await Store.CreateAsync(job, TestCancellationToken);

            var claimed = (await Store.ClaimOneAsync(Claim(name), TestCancellationToken))!;
            Assert.Equal(holder.Id, claimed.Id);
            Assert.Null(await Store.ClaimOneAsync(Claim(name), TestCancellationToken));

            Assert.True(await end(claimed));

            var nextClaimed = await Store.ClaimOneAsync(Claim(name), TestCancellationToken);
            Assert.True(nextClaimed?.Id == next.Id, $"After the holder {ending}, claimed {nextClaimed?.Id ?? "nothing"} instead of the next job with its key.");
            Assert.Equal(1, nextClaimed!.Attempt);
            var again = await Store.ClaimOneAsync(Claim(name), TestCancellationToken);
            Assert.True(again is null, $"After the holder {ending}, claimed {again?.Id} while the next job holds the key.");
        }
    }

    /// <summary>
    /// A holder whose lease runs out keeps its concurrency key: it is claimed again before the jobs waiting for the key,
    /// and they become claimable once it finishes.
    /// </summary>
    [Fact]
    public async Task Claim_AfterAConcurrencyKeyHolderLosesItsLease_ReclaimsTheHolderFirst()
    {
        string name = NewName();
        var now = DateTimeOffset.UtcNow;
        var holder = NewJob(name) with { ConcurrencyKey = "key", AvailableAt = now.AddMinutes(-2) };
        var waiting = NewJob(name) with { ConcurrencyKey = "key", AvailableAt = now.AddMinutes(-1) };
        await Store.CreateAsync(holder, TestCancellationToken);
        await Store.CreateAsync(waiting, TestCancellationToken);
        Assert.Equal(holder.Id, (await Store.ClaimOneAsync(Claim(name, ShortLease), TestCancellationToken))?.Id);

        var reclaimed = await WaitForClaimAsync(Claim(name));

        Assert.Equal(holder.Id, reclaimed.Id);
        Assert.Equal(2, reclaimed.Attempt);
        Assert.Null(await Store.ClaimOneAsync(Claim(name), TestCancellationToken));
        Assert.True(await Store.CompleteAsync(holder.Id, reclaimed.ClaimToken!, JobCompletion.Succeeded(TimeSpan.FromMinutes(1)), TestCancellationToken));
        Assert.Equal(waiting.Id, (await Store.ClaimOneAsync(Claim(name), TestCancellationToken))?.Id);
    }

    /// <summary>A batch claim takes at most one job of each concurrency key, and fills the batch with jobs of other keys and without one.</summary>
    [Fact]
    public async Task ClaimBatch_NeverClaimsTwoJobsWithTheSameConcurrencyKey()
    {
        string name = NewName();
        var now = DateTimeOffset.UtcNow;
        var jobs = new List<JobInfo>();
        for (int i = 0; i < 5; i++)
            jobs.Add(NewJob(name) with { ConcurrencyKey = "same", AvailableAt = now.AddMinutes(-10 + i) });
        for (int i = 0; i < 3; i++)
            jobs.Add(NewJob(name) with { ConcurrencyKey = $"own-{i}", AvailableAt = now.AddMinutes(-4) });
        jobs.Add(NewJob(name) with { AvailableAt = now.AddMinutes(-4) });
        foreach (var job in jobs)
            await Store.CreateAsync(job, TestCancellationToken);

        var claimed = await Store.ClaimAsync(Claim(name), 10, TestCancellationToken);

        Assert.Equal(5, claimed.Count);
        Assert.Single(claimed, j => j.ConcurrencyKey == "same");
        Assert.Equal(jobs[0].Id, claimed.Single(j => j.ConcurrencyKey == "same").Id);
        Assert.Empty(await Store.ClaimAsync(Claim(name), 10, TestCancellationToken));
        Assert.Equal(4, await Store.CountAsync(JobState.Queued, name, TestCancellationToken));
    }

    /// <summary>
    /// Workers claiming in batches at once never run two jobs with one concurrency key at the same time, and still run
    /// every job, each with one attempt.
    /// </summary>
    [Fact]
    public async Task ClaimBatch_FromConcurrentWorkers_RunsOneJobPerConcurrencyKeyAtATime()
    {
        string name = NewName();
        var now = DateTimeOffset.UtcNow;
        const int keys = 4, perKey = 8;
        for (int i = 0; i < keys * perKey; i++)
            await Store.CreateAsync(NewJob(name) with { ConcurrencyKey = $"key-{i % keys}", AvailableAt = now.AddSeconds(-60 + i) }, TestCancellationToken);

        var running = new ConcurrentDictionary<string, string>();
        var completed = new ConcurrentBag<string>();
        var violations = new ConcurrentBag<string>();
        await Parallel.ForEachAsync(Enumerable.Range(0, 8), TestCancellationToken, async (worker, token) =>
        {
            long started = Stopwatch.GetTimestamp();
            while (completed.Count < keys * perKey && Stopwatch.GetElapsedTime(started) < ExpiryTimeout)
            {
                var batch = await Store.ClaimAsync(Claim(name) with { WorkerId = $"worker-{worker}" }, 3, token);
                if (batch.Count == 0)
                {
                    await Task.Delay(5, token);
                    continue;
                }

                foreach (var job in batch)
                {
                    if (!running.TryAdd(job.ConcurrencyKey!, job.Id))
                        violations.Add($"{job.Id} claimed while {running[job.ConcurrencyKey!]} runs with key {job.ConcurrencyKey}");
                    if (job.Attempt != 1)
                        violations.Add($"{job.Id} claimed at attempt {job.Attempt}");
                }

                await Task.Yield();
                foreach (var job in batch)
                {
                    running.TryRemove(new KeyValuePair<string, string>(job.ConcurrencyKey!, job.Id));
                    Assert.True(await Store.CompleteAsync(job.Id, job.ClaimToken!, JobCompletion.Succeeded(TimeSpan.FromMinutes(1)), token));
                    completed.Add(job.Id);
                }
            }
        });

        Assert.Empty(violations);
        Assert.Equal(keys * perKey, completed.Distinct().Count());
    }

    /// <summary>
    /// Many due jobs waiting for one concurrency key, due longer than the rest, don't keep jobs with other keys or other
    /// names from being claimed, and keep attempt 0.
    /// </summary>
    [Fact]
    public async Task Claim_BehindManyJobsWaitingForAConcurrencyKey_ClaimsJobsWithOtherKeysAndNames()
    {
        string name = NewName(), other = NewName();
        var now = DateTimeOffset.UtcNow;
        var waiting = Enumerable.Range(0, 60).Select(i => NewJob(name) with { ConcurrencyKey = "busy", AvailableAt = now.AddMinutes(-30).AddSeconds(i) }).ToList();
        var otherKey = NewJob(name) with { ConcurrencyKey = "free", AvailableAt = now.AddMinutes(-1) };
        var otherName = NewJob(other) with { AvailableAt = now.AddSeconds(-30) };
        foreach (var job in waiting.Append(otherKey).Append(otherName))
            await Store.CreateAsync(job, TestCancellationToken);
        Assert.Equal(waiting[0].Id, (await Store.ClaimOneAsync(Claim(name, other), TestCancellationToken))?.Id);

        var claimed = new List<string>();
        for (int i = 0; i < 20 && claimed.Count < 2; i++)
        {
            if (await Store.ClaimOneAsync(Claim(name, other), TestCancellationToken) is { } job)
                claimed.Add(job.Id);
        }

        Assert.Equal([otherKey.Id, otherName.Id], claimed);
        Assert.Null(await Store.ClaimOneAsync(Claim(name, other), TestCancellationToken));
        Assert.All(await Task.WhenAll(waiting.Skip(1).Select(j => Store.GetAsync(j.Id, TestCancellationToken))), j => Assert.Equal((JobState.Queued, 0), (j!.State, j.Attempt)));
    }

    /// <summary>
    /// Cancelling or deleting jobs waiting for a concurrency key, including the one a released key made claimable,
    /// never leaves the others waiting for a key nobody holds.
    /// </summary>
    [Fact]
    public async Task CancelAndDelete_OfJobsWaitingForAConcurrencyKey_LeaveTheRestClaimable()
    {
        string name = NewName();
        var now = DateTimeOffset.UtcNow;
        var jobs = Enumerable.Range(0, 5).Select(i => NewJob(name) with { ConcurrencyKey = "key", AvailableAt = now.AddMinutes(-10 + i) }).ToList();
        foreach (var job in jobs)
            await Store.CreateAsync(job, TestCancellationToken);
        var holder = (await Store.ClaimOneAsync(Claim(name), TestCancellationToken))!;
        Assert.Null(await Store.ClaimOneAsync(Claim(name), TestCancellationToken));

        Assert.True(await Store.RequestCancellationAsync(jobs[1].Id, TimeSpan.FromMinutes(1), TestCancellationToken));
        Assert.True(await Store.CompleteAsync(holder.Id, holder.ClaimToken!, JobCompletion.Succeeded(TimeSpan.FromMinutes(1)), TestCancellationToken));
        Assert.True(await Store.DeleteAsync(jobs[2].Id, TestCancellationToken));
        Assert.True(await Store.RequestCancellationAsync(jobs[3].Id, TimeSpan.FromMinutes(1), TestCancellationToken));

        Assert.Equal(jobs[4].Id, (await Store.ClaimOneAsync(Claim(name), TestCancellationToken))?.Id);
        Assert.Equal(JobState.Cancelled, (await Store.GetAsync(jobs[1].Id, TestCancellationToken))!.State);
        Assert.Equal(JobState.Cancelled, (await Store.GetAsync(jobs[3].Id, TestCancellationToken))!.State);
    }

    /// <summary>
    /// Creating a job with the deduplication key of a job of its name that has not been claimed creates nothing and
    /// returns that job's id; other keys and other names are not affected, and an existing id is checked first.
    /// </summary>
    [Fact]
    public async Task Create_WithTheDeduplicationKeyOfAPendingJob_ReturnsThePendingJobsId()
    {
        string name = NewName(), other = NewName();
        var pending = NewJob(name) with { DeduplicationKey = "org-1" };
        Assert.Equal(pending.Id, await Store.CreateAsync(pending, TestCancellationToken));

        var duplicate = NewJob(name) with { DeduplicationKey = "org-1" };
        Assert.Equal(pending.Id, await Store.CreateAsync(duplicate, TestCancellationToken));
        Assert.Equal(pending.Id, await Store.CreateAsync(NewJob(name) with { DeduplicationKey = "org-1" }, TimeSpan.FromMinutes(5), TestCancellationToken));
        Assert.Null(await Store.CreateAsync(pending with { DeduplicationKey = "org-2" }, TestCancellationToken));
        var otherKey = NewJob(name) with { DeduplicationKey = "org-2" };
        Assert.Equal(otherKey.Id, await Store.CreateAsync(otherKey, TestCancellationToken));
        var otherName = NewJob(other) with { DeduplicationKey = "org-1" };
        Assert.Equal(otherName.Id, await Store.CreateAsync(otherName, TestCancellationToken));

        Assert.Null(await Store.GetAsync(duplicate.Id, TestCancellationToken));
        Assert.Equal(2, await Store.CountAsync(JobState.Queued, name, TestCancellationToken));
    }

    /// <summary>
    /// A deduplication key is free again once its job is claimed, cancelled or deleted, and a claimed job that is
    /// retried or released does not take it back. A job waiting for its concurrency key still holds it.
    /// </summary>
    [Fact]
    public async Task Create_WithADeduplicationKey_CreatesAgainOnceThePendingJobIsClaimedCancelledOrDeleted()
    {
        string name = NewName();
        JobInfo Duplicate() => NewJob(name) with { DeduplicationKey = "key", ConcurrencyKey = "one" };

        var first = Duplicate();
        await Store.CreateAsync(first, TestCancellationToken);
        var claimed = (await Store.ClaimOneAsync(Claim(name), TestCancellationToken))!;
        var second = Duplicate();
        Assert.Equal(second.Id, await Store.CreateAsync(second, TestCancellationToken));
        Assert.Null(await Store.ClaimOneAsync(Claim(name), TestCancellationToken));
        Assert.Equal(second.Id, await Store.CreateAsync(Duplicate(), TestCancellationToken));

        Assert.True(await Store.CompleteAsync(first.Id, claimed.ClaimToken!, JobCompletion.Retry(TimeSpan.FromHours(1), "error"), TestCancellationToken));
        Assert.Equal(second.Id, await Store.CreateAsync(Duplicate(), TestCancellationToken));

        Assert.True(await Store.RequestCancellationAsync(second.Id, TimeSpan.FromMinutes(1), TestCancellationToken));
        var third = Duplicate();
        Assert.Equal(third.Id, await Store.CreateAsync(third, TestCancellationToken));

        Assert.True(await Store.DeleteAsync(third.Id, TestCancellationToken));
        var fourth = Duplicate();
        Assert.Equal(fourth.Id, await Store.CreateAsync(fourth, TestCancellationToken));
        Assert.Equal(fourth.Id, await Store.CreateAsync(Duplicate(), TestCancellationToken));
    }

    /// <summary>Concurrent creates with one deduplication key create one job, and every one of them returns its id.</summary>
    [Fact]
    public async Task Create_WithOneDeduplicationKeyFromConcurrentProducers_CreatesOneJob()
    {
        string name = NewName();
        var store = Store;

        var ids = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => Task.Run(() => store.CreateAsync(NewJob(name) with { DeduplicationKey = "key" }, TestCancellationToken))));

        Assert.Single(ids.Distinct());
        Assert.NotNull(ids[0]);
        Assert.Equal(1, await Store.CountAsync(JobState.Queued, name, TestCancellationToken));
    }

    /// <summary>A job completed with zero retention is gone at once, and its id can be used again.</summary>
    [Fact]
    public async Task Complete_WithZeroRetention_RemovesTheJobAtOnce()
    {
        var job = NewJob();
        await Store.CreateAsync(job, TestCancellationToken);
        var claimed = (await Store.ClaimOneAsync(Claim(job.Name), TestCancellationToken))!;

        Assert.True(await Store.CompleteAsync(job.Id, claimed.ClaimToken!, JobCompletion.Succeeded(TimeSpan.Zero), TestCancellationToken));

        Assert.Null(await Store.GetAsync(job.Id, TestCancellationToken));
        Assert.Equal(0, await Store.CountAsync(JobState.Succeeded, job.Name, TestCancellationToken));
        Assert.Equal(job.Id, await Store.CreateAsync(job, TestCancellationToken));
    }

    /// <summary>
    /// Workers claiming in batches and completing at once run each concurrency key's jobs in the order they became
    /// due, when all are due before the first claim.
    /// </summary>
    [Fact]
    public async Task ClaimBatch_FromConcurrentWorkers_RunsEachConcurrencyKeysJobsInDueOrder()
    {
        string name = NewName();
        var now = DateTimeOffset.UtcNow;
        var random = new Random(3);
        var jobs = Enumerable.Range(0, 200).Select(i => NewJob(name) with { ConcurrencyKey = $"k{i % 4}", AvailableAt = now.AddSeconds(-1000 + random.Next(900)) }).ToList();
        foreach (var job in jobs)
            await Store.CreateAsync(job, TestCancellationToken);

        var order = new ConcurrentQueue<JobInfo>();
        int completed = 0;
        await Parallel.ForEachAsync(Enumerable.Range(0, 6), TestCancellationToken, async (worker, token) =>
        {
            while (Volatile.Read(ref completed) < jobs.Count)
            {
                var batch = await Store.ClaimAsync(Claim(name) with { WorkerId = $"worker-{worker}" }, 3, token);
                foreach (var job in batch)
                {
                    order.Enqueue(job);
                    await Store.CompleteAsync(job.Id, job.ClaimToken!, JobCompletion.Succeeded(TimeSpan.FromMinutes(1)), token);
                    Interlocked.Increment(ref completed);
                }

                if (batch.Count == 0)
                    await Task.Delay(2, token);
            }
        });

        var outOfOrder = order.GroupBy(j => j.ConcurrencyKey).SelectMany(g => g.Zip(g.Skip(1)).Where(p => p.First.AvailableAt > p.Second.AvailableAt)
            .Select(p => $"{g.Key}: {p.First.AvailableAt:O} before {p.Second.AvailableAt:O}")).ToList();
        Assert.True(outOfOrder.Count == 0, $"{outOfOrder.Count} out of order: {String.Join("; ", outOfOrder.Take(5))}");
    }

    /// <summary>
    /// A batch takes no more of a name than <see cref="JobClaimRequest.MaxPerName"/> allows, and fills the rest with
    /// other names' jobs even when the limited name's are due longer.
    /// </summary>
    [Fact]
    public async Task ClaimBatch_WithMaxPerName_TakesNoMoreOfALimitedNameAndFillsTheBatchWithOthers()
    {
        string limited = NewName(), other = NewName();
        var now = DateTimeOffset.UtcNow;
        for (int i = 0; i < 5; i++)
        {
            await Store.CreateAsync(NewJob(limited) with { AvailableAt = now.AddMinutes(-10).AddSeconds(i) }, TestCancellationToken);
            await Store.CreateAsync(NewJob(other) with { AvailableAt = now.AddMinutes(-5).AddSeconds(i) }, TestCancellationToken);
        }

        var request = Claim(limited, other) with { MaxPerName = new Dictionary<string, int> { [limited] = 2 } };
        var claimed = await Store.ClaimAsync(request, 6, TestCancellationToken);

        Assert.Equal(2, claimed.Count(j => j.Name == limited));
        Assert.Equal(4, claimed.Count(j => j.Name == other));
        Assert.Equal(3, await Store.CountAsync(JobState.Queued, limited, TestCancellationToken));
    }

    /// <summary>
    /// A job created with <see cref="JobInfo.RetainUntil"/> is kept until then once it finishes, however short the
    /// retention it finishes with: succeeded, failed or cancelled while queued. Without it, zero retention removes it.
    /// </summary>
    [Fact]
    public async Task CompleteAndCancel_OfAJobWithRetainUntil_KeepTheJobUntilThen()
    {
        string name = NewName();
        var retainUntil = DateTimeOffset.UtcNow.AddMinutes(10);
        var succeeded = NewJob(name) with { RetainUntil = retainUntil };
        var failed = NewJob(name) with { RetainUntil = retainUntil, AvailableAt = succeeded.AvailableAt.AddSeconds(1) };
        var cancelled = NewJob(name) with { RetainUntil = retainUntil, AvailableAt = DateTimeOffset.UtcNow.AddHours(1) };
        var expired = NewJob(name) with { RetainUntil = DateTimeOffset.UtcNow.AddMinutes(-1), AvailableAt = failed.AvailableAt.AddSeconds(1) };
        foreach (var job in new[] { succeeded, failed, cancelled, expired })
            await Store.CreateAsync(job, TestCancellationToken);

        AssertClose(retainUntil, (await Store.GetAsync(succeeded.Id, TestCancellationToken))!.RetainUntil!.Value);
        var claimed = await Store.ClaimAsync(Claim(name), 3, TestCancellationToken);
        Assert.Equal([succeeded.Id, failed.Id, expired.Id], claimed.Select(j => j.Id));
        Assert.True(await Store.CompleteAsync(succeeded.Id, claimed[0].ClaimToken!, JobCompletion.Succeeded(TimeSpan.Zero), TestCancellationToken));
        Assert.True(await Store.CompleteAsync(failed.Id, claimed[1].ClaimToken!, JobCompletion.Failed(TimeSpan.Zero, "failed"), TestCancellationToken));
        Assert.True(await Store.CompleteAsync(expired.Id, claimed[2].ClaimToken!, JobCompletion.Succeeded(TimeSpan.Zero), TestCancellationToken));
        Assert.True(await Store.RequestCancellationAsync(cancelled.Id, TimeSpan.Zero, TestCancellationToken));

        Assert.Equal(JobState.Succeeded, (await Store.GetAsync(succeeded.Id, TestCancellationToken))?.State);
        Assert.Equal(JobState.Failed, (await Store.GetAsync(failed.Id, TestCancellationToken))?.State);
        Assert.Equal(JobState.Cancelled, (await Store.GetAsync(cancelled.Id, TestCancellationToken))?.State);
        Assert.Null(await Store.GetAsync(expired.Id, TestCancellationToken));
        Assert.Null(await Store.CreateAsync(succeeded, TestCancellationToken));
    }

    /// <summary>
    /// A store's own writes never join an ambient <see cref="System.Transactions.TransactionScope"/>: a job created
    /// inside one that rolls back, as the store's first call, is still stored, and a scope that completes is not broken
    /// by the store's work.
    /// </summary>
    [Fact]
    public async Task Operations_InsideAnAmbientTransactionScope_AreNotPartOfIt()
    {
        string name = NewName();
        var rolledBack = NewJob(name);
        var completed = NewJob(name) with { AvailableAt = rolledBack.AvailableAt.AddSeconds(1) };
        using (new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled))
        {
            Assert.Equal(rolledBack.Id, await Store.CreateAsync(rolledBack, TestCancellationToken));
            Assert.Equal(rolledBack.Id, (await Store.GetAsync(rolledBack.Id, TestCancellationToken))?.Id);
        }

        using (var scope = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled))
        {
            Assert.Equal(completed.Id, await Store.CreateAsync(completed, TimeSpan.Zero, TestCancellationToken));
            Assert.Equal(2, await Store.CountAsync(JobState.Queued, name, TestCancellationToken));
            Assert.Equal(2, (await Store.QueryAsync(new JobQuery { Name = name }, TestCancellationToken)).Jobs.Count);
            scope.Complete();
        }

        var claimed = await Store.ClaimBatchAsync(Claim(name), 10, TestCancellationToken);
        Assert.Equal(new[] { rolledBack.Id, completed.Id }.Order(StringComparer.Ordinal), claimed.Select(j => j.Id).Order(StringComparer.Ordinal));
        foreach (var job in claimed)
            Assert.True(await Store.CompleteAsync(job.Id, job.ClaimToken!, JobCompletion.Succeeded(TimeSpan.FromMinutes(1)), TestCancellationToken));
    }

    /// <summary>A job name no other test uses.</summary>
    protected static string NewName() => $"job-{Guid.NewGuid():N}"[..16];

    /// <summary>A job that is already due, named <paramref name="name"/> or a new name, with <paramref name="payload"/> or an empty one.</summary>
    protected static JobInfo NewJob(string? name = null, byte[]? payload = null)
    {
        var now = DateTimeOffset.UtcNow;
        return new JobInfo
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = name ?? NewName(),
            Payload = payload ?? [],
            CreatedAt = now,
            UpdatedAt = now,
            AvailableAt = now.AddMinutes(-1)
        };
    }

    /// <summary>A claim of <paramref name="names"/> with a one-minute lease.</summary>
    protected static JobClaimRequest Claim(params string[] names) => Claim(names, TimeSpan.FromMinutes(1));

    /// <summary>A claim of <paramref name="name"/> with the given lease.</summary>
    protected static JobClaimRequest Claim(string name, TimeSpan lease) => Claim([name], lease);

    private static JobClaimRequest Claim(string[] names, TimeSpan lease) => new() { Names = names, WorkerId = "worker-1", LeaseDuration = lease };

    /// <summary>Claims a job once the store considers one due, polling until <see cref="ExpiryTimeout"/>.</summary>
    protected async Task<JobInfo> WaitForClaimAsync(JobClaimRequest request)
    {
        JobInfo? claimed = null;
        await WaitUntilAsync(async () => (claimed = await Store.ClaimOneAsync(request, TestCancellationToken)) is not null);
        return claimed!;
    }

    /// <summary>Polls <paramref name="condition"/> until it holds, failing after <see cref="ExpiryTimeout"/>.</summary>
    protected async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        long started = Stopwatch.GetTimestamp();
        while (!await condition())
        {
            if (Stopwatch.GetElapsedTime(started) > ExpiryTimeout)
                Assert.Fail($"The store did not reach the expected state within {ExpiryTimeout}.");

            await Task.Delay(TimeSpan.FromMilliseconds(50), TestCancellationToken);
        }
    }

    private static void AssertClose(DateTimeOffset expected, DateTimeOffset actual)
    {
        Assert.True((expected - actual).Duration() < TimeSpan.FromSeconds(1), $"Expected {expected:O}, got {actual:O}.");
    }
}
