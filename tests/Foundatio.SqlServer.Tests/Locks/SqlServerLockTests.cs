using System.Threading.Tasks;
using Foundatio.Lock;
using Foundatio.Tests.Locks;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Foundatio.SqlServer.Tests.Locks;

public class SqlServerLockTests(ITestOutputHelper output) : LockTestBase(output)
{
    private string? _connectionString;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        Assert.SkipWhen(SqlServerTestDatabase.ConfiguredConnectionString is null, "SqlServerConnectionString is not configured.");
        _connectionString = await SqlServerTestDatabase.GetAsync();
    }

    protected override ILockProvider GetLockProvider() => new SqlServerLockProvider(_connectionString!, new SqlServerLockProviderOptions { LoggerFactory = Log });

    [Fact]
    public override Task CanAcquireAndReleaseLockAsync() => base.CanAcquireAndReleaseLockAsync();

    [Fact]
    public override Task CanReleaseLockMultipleTimes() => base.CanReleaseLockMultipleTimes();

    [Fact]
    public override Task LockWillTimeoutAsync() => base.LockWillTimeoutAsync();

    [Fact]
    public override Task LockWontTimeoutEarly() => base.LockWontTimeoutEarly();

    [Fact]
    public override Task CanAcquireMultipleResources() => base.CanAcquireMultipleResources();

    [Fact]
    public override Task CanAcquireMultipleScopedResources() => base.CanAcquireMultipleScopedResources();

    [Fact]
    public override Task CanAcquireLocksInParallel() => base.CanAcquireLocksInParallel();

    [Fact]
    public override Task CanAcquireScopedLocksInParallel() => base.CanAcquireScopedLocksInParallel();

    [Fact]
    public override Task CanAcquireMultipleLocksInParallel() => base.CanAcquireMultipleLocksInParallel();

    [Fact]
    public override Task LockOneAtATimeAsync() => base.LockOneAtATimeAsync();

    [Fact]
    public override Task AcquireAsync_ThrowsWhenLockNotAvailableAsync() => base.AcquireAsync_ThrowsWhenLockNotAvailableAsync();

    [Fact]
    public override Task AcquireAsync_ThrowsWhenCancellationTokenCancelledAsync() => base.AcquireAsync_ThrowsWhenCancellationTokenCancelledAsync();

    [Fact]
    public override Task AcquireAsync_MultiResource_ThrowsWhenAnyLockUnavailableAsync() => base.AcquireAsync_MultiResource_ThrowsWhenAnyLockUnavailableAsync();

    [Fact]
    public override Task AcquireAsync_WithReleaseOnDisposeFalse_DoesNotReleaseOnDispose() => base.AcquireAsync_WithReleaseOnDisposeFalse_DoesNotReleaseOnDispose();

    [Fact]
    public override Task Lock_AcquiredTimeUtc_ReturnsValidTimestamp() => base.Lock_AcquiredTimeUtc_ReturnsValidTimestamp();

    [Fact]
    public override Task Lock_LockIdAndResource_ReturnCorrectValues() => base.Lock_LockIdAndResource_ReturnCorrectValues();

    [Fact]
    public override Task ReleaseAsync_WithForceRelease_ReleasesLockWithoutLockId() => base.ReleaseAsync_WithForceRelease_ReleasesLockWithoutLockId();

    [Fact]
    public override Task TryUsingAsync_WithSuccessfulAction_ExecutesAndReleasesLock() => base.TryUsingAsync_WithSuccessfulAction_ExecutesAndReleasesLock();

    [Fact]
    public async Task TryAcquireAsync_WhileAnotherProcessHoldsTheLock_GetsItWhenTheHolderReleases()
    {
        var holder = GetLockProvider();
        var waiter = GetLockProvider();
        string resource = System.Guid.NewGuid().ToString("N");
        var held = await holder.AcquireAsync(resource, cancellationToken: TestCancellationToken);

        var acquiring = waiter.TryAcquireAsync(resource, acquireTimeout: System.TimeSpan.FromSeconds(10));
        await Task.Delay(300, TestCancellationToken);
        Assert.False(acquiring.IsCompleted);
        await held.ReleaseAsync();

        await using var acquired = await acquiring;
        Assert.NotNull(acquired);
        Assert.True(await holder.IsLockedAsync(resource));
    }

    [Fact]
    public async Task AcquireAsync_InsideAnAmbientTransactionScopeThatRollsBack_StillHoldsTheLock()
    {
        var provider = GetLockProvider();
        string resource = System.Guid.NewGuid().ToString("N");
        ILock? held;
        using (new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled))
            held = await provider.AcquireAsync(resource, System.TimeSpan.FromMinutes(1), cancellationToken: TestCancellationToken);

        Assert.True(await provider.IsLockedAsync(resource));
        Assert.Null(await GetLockProvider().TryAcquireAsync(resource, cancellationToken: new System.Threading.CancellationToken(true)));
        await held.ReleaseAsync();
        Assert.False(await provider.IsLockedAsync(resource));
    }

    [Fact]
    public async Task GetSchemaScript_CreatesTheLocksTable()
    {
        string schema = "locks_" + System.Guid.NewGuid().ToString("N")[..8];
        var options = new SqlServerLockProviderOptions { Schema = schema, CreateSchema = false };
        await using (var connection = new SqlConnection(_connectionString))
        {
            await connection.OpenAsync(TestCancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = SqlServerLockProvider.GetSchemaScript(options);
            await command.ExecuteNonQueryAsync(TestCancellationToken);
            await command.ExecuteNonQueryAsync(TestCancellationToken);
        }

        var provider = new SqlServerLockProvider(_connectionString!, options);
        await using var acquired = await provider.TryAcquireAsync("resource", cancellationToken: TestCancellationToken);
        Assert.NotNull(acquired);
    }
}
