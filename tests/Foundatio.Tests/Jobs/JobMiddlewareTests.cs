using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Jobs;
using Foundatio.Resilience;
using Foundatio.Testing;
using Foundatio.Xunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Foundatio.Tests.Jobs;

/// <summary>Job middleware: <see cref="FoundatioJobsBuilder.UseMiddleware{TMiddleware}"/> and its delegate overload.</summary>
public class JobMiddlewareTests : TestWithLoggingBase
{
    private const string TenantHeader = "tenant-id";
    private readonly ITestOutputHelper _output;
    private IHost? _host;

    public JobMiddlewareTests(ITestOutputHelper output) : base(output)
    {
        _output = output;
    }

    [Fact]
    public async Task UseMiddleware_RunsAroundEveryJob_FirstRegisteredOutermost()
    {
        var calls = new ConcurrentQueue<string>();
        var harness = await StartAsync(j => j
            .UseMiddleware(async (arguments, context, next, _) =>
            {
                calls.Enqueue($"outer before {context.JobName} {arguments?.GetType().Name ?? "no arguments"}");
                await next();
                calls.Enqueue("outer after");
            })
            .UseMiddleware(async (_, _, next, _) =>
            {
                calls.Enqueue("inner before");
                await next();
                calls.Enqueue("inner after");
            }), calls);
        var jobs = _host!.Services.GetRequiredService<IJobClient>();

        await jobs.EnqueueAsync(new RecordTenant("first"), cancellationToken: TestCancellationToken);
        await harness.WaitForIdleAsync(TimeSpan.FromSeconds(10), TestCancellationToken);
        await jobs.EnqueueAsync<CleanupJob>(cancellationToken: TestCancellationToken);
        await harness.WaitForIdleAsync(TimeSpan.FromSeconds(10), TestCancellationToken);

        Assert.Equal([
            "outer before middleware.record-tenant RecordTenant", "inner before", "job first: ", "inner after", "outer after",
            "outer before middleware.cleanup no arguments", "inner before", "cleanup", "inner after", "outer after"
        ], calls);
        Assert.All(harness.JobRuns, run => Assert.Equal(JobState.Succeeded, run.State));
    }

    [Fact]
    public async Task UseMiddleware_ClassMiddleware_IsResolvedFromTheJobsScope()
    {
        var calls = new ConcurrentQueue<string>();
        var harness = await StartAsync(j => j.UseMiddleware<TenantMiddleware>(), calls);
        var jobs = _host!.Services.GetRequiredService<IJobClient>();

        await jobs.EnqueueAsync(new RecordTenant("first"), new EnqueueOptions { Headers = new Dictionary<string, string> { [TenantHeader] = "acme" } }, TestCancellationToken);
        await harness.WaitForIdleAsync(TimeSpan.FromSeconds(10), TestCancellationToken);

        Assert.Equal(["job first: acme"], calls);
        Assert.Equal(JobState.Succeeded, Assert.Single(harness.JobRuns).State);
    }

    [Fact]
    public async Task UseMiddleware_Delegate_ReadsTheRunsScopedServicesFromTheContext()
    {
        var calls = new ConcurrentQueue<string>();
        var harness = await StartAsync(j => j.UseMiddleware((_, context, next, _) =>
        {
            context.Services.GetRequiredService<TenantContext>().TenantId = context.Headers.GetValueOrDefault(TenantHeader);
            return next();
        }), calls);
        var jobs = _host!.Services.GetRequiredService<IJobClient>();

        await jobs.EnqueueAsync(new RecordTenant("first"), new EnqueueOptions { Headers = new Dictionary<string, string> { [TenantHeader] = "acme" } }, TestCancellationToken);
        await jobs.EnqueueAsync(new RecordTenant("second"), new EnqueueOptions { Headers = new Dictionary<string, string> { [TenantHeader] = "globex" } }, TestCancellationToken);
        await harness.WaitForIdleAsync(TimeSpan.FromSeconds(10), TestCancellationToken);

        Assert.Equal(["job first: acme", "job second: globex"], calls.Order());
    }

    [Fact]
    public async Task UseMiddleware_ThatThrowsOrSkipsNext_DecidesTheOutcomeLikeTheJob()
    {
        var calls = new ConcurrentQueue<string>();
        var harness = await StartAsync(j => j.UseMiddleware((arguments, _, next, _) => arguments switch
        {
            RecordTenant { Name: "rejected" } => throw new InvalidOperationException("Rejected by middleware"),
            RecordTenant { Name: "skipped" } => Task.CompletedTask,
            _ => next()
        }), calls);
        var jobs = _host!.Services.GetRequiredService<IJobClient>();

        var rejected = await jobs.EnqueueAsync(new RecordTenant("rejected"), cancellationToken: TestCancellationToken);
        var skipped = await jobs.EnqueueAsync(new RecordTenant("skipped"), cancellationToken: TestCancellationToken);
        await jobs.EnqueueAsync(new RecordTenant("run"), cancellationToken: TestCancellationToken);
        await harness.WaitForIdleAsync(TimeSpan.FromSeconds(10), TestCancellationToken);

        Assert.Equal(["job run: "], calls);
        var states = harness.JobRuns.ToDictionary(r => r.JobId, r => r);
        Assert.Equal(JobState.Failed, states[rejected.Id].State);
        Assert.Contains("Rejected by middleware", states[rejected.Id].Error);
        Assert.Equal(JobState.Succeeded, states[skipped.Id].State);
    }

    public override async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            await _host.StopAsync(CancellationToken.None);
            _host.Dispose();
        }

        await base.DisposeAsync();
    }

    private async Task<FoundatioTestHarness> StartAsync(Action<FoundatioJobsBuilder> configure, ConcurrentQueue<string> calls)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders().AddTestLogger(_output);
        builder.Services.AddSingleton(calls);
        builder.Services.AddScoped<TenantContext>();
        builder.Services.AddFoundatioJobs(j => configure(j
            .UseInMemory()
            .AddJob<RecordTenantJob>(new JobTypeOptions { RetryPolicy = RetryPolicy.None })
            .AddJob<CleanupJob>()));
        builder.Services.AddFoundatioTestHarness(o => o.RetryDelay = TimeSpan.Zero);
        _host = builder.Build();
        await _host.StartAsync(TestCancellationToken);
        return _host.Services.GetRequiredService<FoundatioTestHarness>();
    }

    [Job(Name = "middleware.record-tenant")]
    public record RecordTenant(string Name);

    public sealed class TenantContext
    {
        public string? TenantId { get; set; }
    }

    public sealed class TenantMiddleware(TenantContext tenant) : IJobMiddleware
    {
        public Task InvokeAsync(object? arguments, IJobContext context, Func<Task> next, CancellationToken cancellationToken)
        {
            tenant.TenantId = context.Headers.GetValueOrDefault(TenantHeader);
            return next();
        }
    }

    public sealed class RecordTenantJob(TenantContext tenant, ConcurrentQueue<string> calls) : IJobHandler<RecordTenant>
    {
        public Task HandleAsync(RecordTenant arguments, IJobContext context, CancellationToken cancellationToken)
        {
            calls.Enqueue($"job {arguments.Name}: {tenant.TenantId}");
            return Task.CompletedTask;
        }
    }

    [Job(Name = "middleware.cleanup")]
    public sealed class CleanupJob(ConcurrentQueue<string> calls) : IJobHandler
    {
        public Task HandleAsync(IJobContext context, CancellationToken cancellationToken)
        {
            calls.Enqueue("cleanup");
            return Task.CompletedTask;
        }
    }
}
