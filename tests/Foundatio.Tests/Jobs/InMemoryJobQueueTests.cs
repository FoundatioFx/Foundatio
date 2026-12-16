using System;
using System.Threading.Tasks;
using Foundatio.Queues;

using Xunit;

namespace Foundatio.Tests.Jobs;

public class InMemoryJobQueueTests : JobQueueTestsBase
{
    public InMemoryJobQueueTests(ITestOutputHelper output) : base(output) { }

    protected override IQueue<SampleQueueWorkItem> GetSampleWorkItemQueue(int retries, TimeSpan retryDelay)
    {
        return new InMemoryQueue<SampleQueueWorkItem>(o => o.RetryDelay(retryDelay).Retries(retries).LoggerFactory(Log));
    }

    [Fact]
    public override Task ActivityWillFlowThroughQueueJobAsync()
    {
        return base.ActivityWillFlowThroughQueueJobAsync();
    }

    [Fact]
    public override Task CanRunMultipleQueueJobsAsync()
    {
        return base.CanRunMultipleQueueJobsAsync();
    }

    [Fact]
    public override Task CanRunQueueJobAsync()
    {
        return base.CanRunQueueJobAsync();
    }

    [Fact]
    public override Task CanRunQueueJobWithLockFailAsync()
    {
        return base.CanRunQueueJobWithLockFailAsync();
    }

    [Fact]
    public override Task GetQueueEntryLockAsync_WhenLockThrows_AbandonsQueueEntry()
    {
        return base.GetQueueEntryLockAsync_WhenLockThrows_AbandonsQueueEntry();
    }

    [Fact]
    public override Task RunAsync_WithTraceParent_ContinuesProducerTraceAsync()
    {
        return base.RunAsync_WithTraceParent_ContinuesProducerTraceAsync();
    }

    [Fact]
    public override Task RunAsync_WithLegacyCorrelationIdOnly_ContinuesTraceAsync()
    {
        return base.RunAsync_WithLegacyCorrelationIdOnly_ContinuesTraceAsync();
    }

    [Fact]
    public override Task RunAsync_WithInvalidCorrelationId_StartsNewRootAsync()
    {
        return base.RunAsync_WithInvalidCorrelationId_StartsNewRootAsync();
    }

    [Fact]
    public override Task RunAsync_WithTraceParent_LinksDequeueActivityAsync()
    {
        return base.RunAsync_WithTraceParent_LinksDequeueActivityAsync();
    }
}
