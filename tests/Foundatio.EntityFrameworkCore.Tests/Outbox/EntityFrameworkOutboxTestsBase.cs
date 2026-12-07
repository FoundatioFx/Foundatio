using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Transactions;
using Foundatio.Messaging;
using Foundatio.Tests.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Foundatio.EntityFrameworkCore.Tests.Outbox;

/// <summary>Runs the outbox suite on one database, plus the tests that need the EF Core model.</summary>
public abstract class EntityFrameworkOutboxTestsBase : OutboxTestsBase
{
    private static readonly SemaphoreSlim CreateLock = new(1, 1);
    private static readonly System.Collections.Generic.HashSet<string> Created = [];

    protected EntityFrameworkOutboxTestsBase(ITestOutputHelper output) : base(output)
    {
    }

    /// <summary>Points the context at this class's own database.</summary>
    protected abstract void ConfigureDbContext(DbContextOptionsBuilder options);

    /// <summary>Runs once per test run, after the database was created, for example to change its settings.</summary>
    protected virtual Task OnCreatedAsync(TestDbContext db) => Task.CompletedTask;

    protected override void AddOutbox(FoundatioMessagingBuilder messaging, Action<OutboxOptions> configure)
    {
        messaging.Services.AddDbContext<TestDbContext>(ConfigureDbContext);
        messaging.UseOutbox<TestDbContext>(configure);
    }

    protected override async Task<OutboxUnitOfWork> BeginAsync(IServiceProvider services, bool transaction)
    {
        var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
        var dbTransaction = transaction ? await db.Database.BeginTransactionAsync(TestCancellationToken) : null;
        return new UnitOfWork(services, scope, db, dbTransaction, services.GetRequiredService<IOutbox>());
    }

    protected override async Task ResetAsync(IServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
        await CreateLock.WaitAsync(TestCancellationToken);
        try
        {
            if (Created.Add(GetType().Name))
            {
                await db.Database.EnsureDeletedAsync(TestCancellationToken);
                await db.Database.EnsureCreatedAsync(TestCancellationToken);
                await OnCreatedAsync(db);
            }
        }
        finally
        {
            CreateLock.Release();
        }

        await db.OutboxMessages.ExecuteDeleteAsync(TestCancellationToken);
        await db.Orders.ExecuteDeleteAsync(TestCancellationToken);
    }

    /// <summary>The message and the change that caused it commit together, or neither does.</summary>
    [Fact]
    public virtual async Task Save_StoresTheMessageWithTheChange()
    {
        await using var host = await StartHostAsync();
        await using (var work = (UnitOfWork)await BeginAsync(host.Services, transaction: true))
        {
            work.Db.Orders.Add(new Order { Status = "Submitted" });
            await work.Messages.SendAsync(new OutboxCommand { Value = 1 }, cancellationToken: TestCancellationToken);
            await work.SaveAsync();
            await work.RollbackAsync();
        }

        await using (var work = (UnitOfWork)await BeginAsync(host.Services, transaction: true))
        {
            work.Db.Orders.Add(new Order { Status = "Submitted" });
            await work.Messages.SendAsync(new OutboxCommand { Value = 2 }, cancellationToken: TestCancellationToken);
            await work.SaveAsync();
            await work.CommitAsync();
        }

        var sent = Assert.Single(await host.Transport.WaitForSendsAsync(1, Timeout, TestCancellationToken));
        Assert.Equal(2, host.Deserialize<OutboxCommand>(sent.Message).Value);
        await using var scope = host.Services.CreateAsyncScope();
        Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<TestDbContext>().Orders.CountAsync(TestCancellationToken));
    }

    /// <summary>Messages saved in an ambient <see cref="TransactionScope"/> are sent once it completes, and not if it doesn't.</summary>
    [Fact]
    public virtual async Task SaveInTransactionScope_SendsOnlyWhenItCompletes()
    {
        await using var host = await StartHostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
        var outbox = host.Services.GetRequiredService<IOutbox>();
        var messages = host.Services.GetRequiredService<IMessageClient>();

        using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        using (outbox.Begin(db))
        {
            await messages.SendAsync(new OutboxCommand { Value = 1 }, cancellationToken: TestCancellationToken);
            await db.SaveChangesAsync(TestCancellationToken);
        }

        db.ChangeTracker.Clear();
        using (var transaction = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        using (outbox.Begin(db))
        {
            await messages.SendAsync(new OutboxCommand { Value = 2 }, cancellationToken: TestCancellationToken);
            await db.SaveChangesAsync(TestCancellationToken);
            transaction.Complete();
        }

        var sent = Assert.Single(await host.Transport.WaitForSendsAsync(1, Timeout, TestCancellationToken));
        Assert.Equal(2, host.Deserialize<OutboxCommand>(sent.Message).Value);
        await Task.Delay(PollInterval * 3, TestCancellationToken);
        Assert.Single(host.Transport.Sends);
    }

    /// <summary>A commit wakes the dispatcher at once, without waiting for its poll.</summary>
    [Fact]
    public virtual async Task Commit_WakesTheDispatcher()
    {
        await using var host = await StartHostAsync(configure: o => o.PollInterval = TimeSpan.FromMinutes(5));
        await Task.Delay(500, TestCancellationToken);

        await StageAsync(host, 1);
        Assert.Single(await host.Transport.WaitForSendsAsync(1, TimeSpan.FromSeconds(5), TestCancellationToken));

        await using (var work = await BeginAsync(host.Services, transaction: true))
        {
            await work.Messages.SendAsync(new OutboxCommand { Value = 2 }, cancellationToken: TestCancellationToken);
            await work.SaveAsync();
            await work.CommitAsync();
        }

        Assert.Equal(2, (await host.Transport.WaitForSendsAsync(2, TimeSpan.FromSeconds(5), TestCancellationToken)).Count);
    }

    /// <summary>The rows the suite stages are mapped as configured: parked rows show up in a LINQ query, and releasing one sends it.</summary>
    [Fact]
    public virtual async Task ParkedMessage_IsQueryableAndCanBeReleased()
    {
        await using var host = await StartHostAsync(dispatch: false);
        var id = Assert.Single(await StageAsync(host, 1));
        host.Transport.Reject(id, () => new MessageTooLargeException("Too large") { Size = 2, Limit = 1 });
        await host.DispatchOnceAsync(TestCancellationToken);

        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
        var parked = await db.OutboxMessages.SingleAsync(m => m.ParkedAt != null, TestCancellationToken);
        Assert.Equal(id, parked.Id);
        Assert.Contains("Too large", parked.LastError);
        Assert.Equal(1, parked.Attempts);

        host.Transport.ClearRejections();
        await db.OutboxMessages.Where(m => m.Id == id).ExecuteUpdateAsync(s => s.SetProperty(m => m.ParkedAt, (DateTime?)null).SetProperty(m => m.AvailableAt, (DateTime?)null), TestCancellationToken);

        Assert.Equal(1, await host.DispatchOnceAsync(TestCancellationToken));
        Assert.Equal(id, Assert.Single(host.Transport.Sends).Message.MessageId);
    }

    protected sealed class UnitOfWork(IServiceProvider services, AsyncServiceScope scope, TestDbContext db, IDbContextTransaction? transaction, IOutbox outbox) : OutboxUnitOfWork(services)
    {
        public TestDbContext Db => db;

        public override TransactionalScope BeginScope() => outbox.Begin(db);

        public override Task SaveAsync() => db.SaveChangesAsync();

        public override Task CommitAsync() => transaction!.CommitAsync();

        public override Task RollbackAsync() => transaction!.RollbackAsync();

        public override async ValueTask DisposeAsync()
        {
            if (transaction is not null)
                await transaction.DisposeAsync();

            await scope.DisposeAsync();
        }
    }
}
