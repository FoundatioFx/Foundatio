using Foundatio.Jobs.Store;
using Xunit;

namespace Foundatio.Tests.Jobs;

public class InMemoryJobWorkerTests(ITestOutputHelper output) : JobWorkerTestsBase(output)
{
    protected override IJobStore CreateStore() => new InMemoryJobStore();
}
