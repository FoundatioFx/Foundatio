using System;
using Foundatio.Jobs.Store;
using Xunit;

namespace Foundatio.SqlServer.Tests;

public class ExperimentalApiTests
{
    [Fact]
    public void PublicApi_WithoutExperimental_DoesNotExposeTheProviderSpi()
    {
        var leaks = ExperimentalApiBoundary.FindLeaks(typeof(SqlServerJobStore).Assembly);
        Assert.True(leaks.Count == 0, String.Join(Environment.NewLine, leaks));
    }
}
