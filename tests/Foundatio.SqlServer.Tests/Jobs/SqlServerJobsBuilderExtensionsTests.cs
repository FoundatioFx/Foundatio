using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Jobs;
using Foundatio.Jobs.Store;
using Foundatio.Xunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Foundatio.SqlServer.Tests.Jobs;

public class SqlServerJobsBuilderExtensionsTests(ITestOutputHelper output) : TestWithLoggingBase(output)
{
    [Fact]
    public async Task UseSqlServer_WithAConnectionStringFromServices_RunsAnEnqueuedJob()
    {
        // Arrange
        Assert.SkipWhen(SqlServerTestDatabase.ConfiguredConnectionString is null, "SqlServerConnectionString is not configured.");
        string connectionString = await SqlServerTestDatabase.GetAsync();
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(Log);
        services.AddSingleton(new AppSettings(connectionString));
        services.AddFoundatioJobs(j => j
            .UseSqlServer(sp => new SqlServerJobStoreOptions { ConnectionString = sp.GetRequiredService<AppSettings>().ConnectionString })
            .AddJob<GreetJob>());
        var provider = services.BuildServiceProvider();
        var hostedServices = provider.GetServices<IHostedService>().ToList();
        foreach (var hostedService in hostedServices)
            await hostedService.StartAsync(TestCancellationToken);

        // Act
        var handle = await provider.GetRequiredService<IJobClient>().EnqueueAsync(new Greet("SQL Server"), cancellationToken: TestCancellationToken);
        var job = await handle.WaitForCompletionAsync(TimeSpan.FromSeconds(30), TestCancellationToken);
        var store = provider.GetRequiredService<IJobStore>();
        foreach (var hostedService in Enumerable.Reverse(hostedServices))
            await hostedService.StopAsync(CancellationToken.None);
        await provider.DisposeAsync();

        // Assert
        Assert.Equal(JobState.Succeeded, job.State);
        Assert.Equal("Hello, SQL Server", job.Message);
        Assert.IsType<SqlServerJobStore>(store);
    }

    [Fact]
    public async Task UseSqlServer_WhenTheFactoryReturnsNoConnectionString_ThrowsWhenTheStoreIsCreated()
    {
        var services = new ServiceCollection();
        services.AddFoundatioJobs(j => j.UseSqlServer(_ => new SqlServerJobStoreOptions()));
        await using var provider = services.BuildServiceProvider();

        var exception = Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<IJobStore>());

        Assert.Contains("UseSqlServer", exception.Message);
        Assert.Contains("ConnectionString", exception.Message);
        Assert.Throws<ArgumentException>(() => new ServiceCollection().AddFoundatioJobs(j => j.UseSqlServer(new SqlServerJobStoreOptions())));
    }

    private sealed record AppSettings(string ConnectionString);

    public record Greet(string Name);

    public class GreetJob : IJobHandler<Greet>
    {
        public Task HandleAsync(Greet args, IJobContext context, CancellationToken cancellationToken)
            => context.ReportProgressAsync(100, $"Hello, {args.Name}", cancellationToken);
    }
}
