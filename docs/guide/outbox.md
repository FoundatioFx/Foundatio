# Transactional Outbox

A state change and the message announcing it must commit together. Sent straight to the broker, a message is lost when the process crashes after the database commits, or sent for a change that then rolls back. The outbox stores each message in your database transaction, with the change that caused it, and sends it once the transaction commits.

Foundatio.EntityFrameworkCore provides the outbox for Entity Framework Core 9 and later on SQL Server (including Azure SQL), PostgreSQL (Npgsql) and SQLite.

## Setup

```bash
dotnet add package Foundatio.EntityFrameworkCore
```

Map the outbox table in your DbContext, then add a migration, which creates the `FoundatioOutbox` table:

```csharp
public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<Order> Orders => Set<Order>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.AddFoundatioOutbox();                  // .ToTable("Outbox", "messaging") to rename or move it
    }
}
```

Register the context as usual and add the outbox to messaging:

```csharp
builder.Services.AddDbContext<AppDbContext>(o => o.UseSqlServer(connectionString));
builder.Services.AddFoundatioMessaging(m => m
    .UseRedis(redis)
    .UseOutbox<AppDbContext>());
```

`AddDbContext`, `AddDbContextPool` and `AddDbContextFactory` all work. The host fails to start if the context uses another database provider or doesn't map the table.

## Sending through the outbox

Inject `IMessageOutbox` and send through `For(db)` instead of `IMessageClient`:

```csharp
using Foundatio.Messaging;              // IMessageOutbox, IMessageHandler<T>; AddFoundatioOutbox() is in Microsoft.EntityFrameworkCore

public sealed class SubmitOrderHandler(AppDbContext db, IMessageOutbox outbox) : IMessageHandler<SubmitOrder>
{
    public async Task HandleAsync(SubmitOrder command, IMessageContext context, CancellationToken ct)
    {
        var order = await db.Orders.FindAsync([command.OrderId], ct);
        order!.Status = OrderStatus.Submitted;

        var messages = outbox.For(db);
        await messages.PublishAsync(new OrderSubmitted(order.Id), cancellationToken: ct);
        await messages.SendAsync(new ChargeCard(order.Id), cancellationToken: ct);

        await db.SaveChangesAsync(ct);                      // the change and both messages commit together
    }
}
```

- `For(db)` returns an `IMessageClient`. Sends, publishes and batches work as on the usual client.
- The message is validated, routed and serialized when you send it, so mistakes (an unknown type, `Delay` with `DeliverAt`, a reserved header) throw at the call. It keeps the correlation id and trace context of that moment, and your [outgoing middleware](./messaging#outgoing-middleware) and `DecorateClient` decorators run then too, so headers they stamp, such as a tenant id, are kept. Resolve `IMessageOutbox` where you use it (inject it), so outgoing middleware runs in that request's or handler's scope. A `Delay` becomes an absolute delivery time and a time to live an absolute expiry.
- The message is added to the context's change tracker. `SaveChanges` stores it with your changes; if you never save, nothing is sent.
- In a transaction (`db.Database.BeginTransactionAsync()` or a `TransactionScope`), messages are sent only once it commits. A rollback sends nothing.
- The returned id is the message id the message is delivered with.

### Creating an entity and announcing it

When the message needs a key the database generates, the entity must be saved before you stage the message, and two `SaveChanges` calls outside a transaction are two commits: a crash between them keeps the entity and loses the message. Wrap both in one transaction:

```csharp
await using var transaction = await db.Database.BeginTransactionAsync(ct);

var order = new Order { CustomerId = command.CustomerId };
db.Orders.Add(order);
await db.SaveChangesAsync(ct);                          // assigns order.Id, inside the transaction

await outbox.For(db).PublishAsync(new OrderCreated(order.Id), cancellationToken: ct);
await db.SaveChangesAsync(ct);                          // stores the message

await transaction.CommitAsync(ct);                      // the order and the message commit together
```

Or generate the key yourself (a `Guid`, or a sequence you read first), so one `SaveChanges` stores both without a transaction.

## Dispatch

Every process that calls `UseOutbox` runs a dispatcher. A commit in that process wakes it at once; it also polls every second for messages that other processes committed, or that a crashed process left behind. Each poll is one indexed query.

- Messages are claimed with row locks that skip rows another dispatcher holds (`UPDLOCK, READPAST` on SQL Server, `FOR UPDATE SKIP LOCKED` on PostgreSQL), so several processes share the work without sending a message twice. Claims are leases timed on the database's clock, so clock skew between processes doesn't matter. The SQL Server claim works with `READ_COMMITTED_SNAPSHOT` on, as Azure SQL has by default.
- A message is always sent with the id it was staged with. A process that crashes after sending, before it removes the row, leaves its claim to expire (30 seconds), and the message is sent again with the same id. Handlers already tolerate duplicates, since delivery is at least once; on a transport that deduplicates (SQS FIFO, Service Bus with duplicate detection), the outbox sets each message's `DeduplicationId` to its id unless you set one, so the copy is dropped.
- A failed send is retried with backoff, from 1 second doubling up to a minute. A message the transport can never take, such as one over its size limit, is **parked**: it stays in the table, is logged as an error, and is not sent again.
- A message whose time to live ended before it was dispatched is dropped with a warning.
- Messages are not sent in any particular order.
- The dispatcher waits for [startup actions](./durable-jobs#health-checks) (Foundatio.Extensions.Hosting) like your handlers do, so a migration that creates the table can run first. At shutdown it keeps sending while handlers drain, since they may commit messages, and stops last.

Tune it with `UseOutbox<AppDbContext>(o => ...)`:

| Option | Default | |
|---|---|---|
| `PollInterval` | 1 second | How often each process checks for messages other processes committed |
| `BatchSize` | 100 | Messages per claim |
| `LeaseDuration` | 30 seconds | How long a claimed message is hidden from other dispatchers; keep it well above the time one batch takes to send |
| `MaxRetryDelay` | 1 minute | The longest wait between retries of a failed send |

## Parked messages

Parked messages show up in the table with `ParkedAt` and `LastError` set. Query them like any entity, delete them, or release one after fixing the cause:

```csharp
var parked = await db.Set<OutboxMessage>().Where(m => m.ParkedAt != null).ToListAsync();

await db.Set<OutboxMessage>().Where(m => m.Id == id)
    .ExecuteUpdateAsync(s => s.SetProperty(m => m.ParkedAt, (DateTime?)null).SetProperty(m => m.AvailableAt, (DateTime?)null));
```

Don't change a message's other columns: it is sent as it was staged.

## Monitoring

- `AddBacklogMetrics()` also publishes `foundatio.messaging.outbox.messages` by `foundatio.message.state` (`pending`, `parked`) and `foundatio.messaging.outbox.oldest_age`, how long the oldest pending message has waited. Alert on `parked > 0` and on a growing `oldest_age`. See [Monitoring](./monitoring#metrics).
- `MessagingStatus`, and so the `AddFoundatioMessaging()` health check, reports the dispatcher as `outbox`: Degraded while claims or sends fail and are retried, Unhealthy after 5 minutes of failures.
- The [test harness](./messaging#testing)'s `WaitForIdleAsync` waits until the outbox has sent everything committed, and records each message as sent when the dispatcher sends it, not when it is staged.

## Testing

Run your tests on SQLite (a file, so the dispatcher's connection sees the test's commits) or on your production database. SQLite doesn't take part in `TransactionScope`. With the test harness:

```csharp
services.AddDbContext<AppDbContext>(o => o.UseSqlite($"Data Source={path}"));
services.AddFoundatioMessaging(m => m.UseOutbox<AppDbContext>().AddConsumer<ChargeCardHandler>());
services.AddFoundatioTestHarness();

await outbox.For(db).SendAsync(new ChargeCard(1));
await db.SaveChangesAsync();
await harness.WaitForIdleAsync();                       // sent by the outbox and handled
```

## Limits

- One outbox per app, in one DbContext's database. A context of another type works with `For` if its model maps the same table.
- A commit the outbox doesn't see, such as of a transaction you began on the `DbConnection` yourself, is sent at the next poll instead of at once.
- No inbox: incoming messages are not deduplicated by id. Make handlers idempotent.
- Another ORM or a hand-written data layer can have an outbox too: implement `IOutboxStore` and stage through `IOutboxStaging` (see [Building a Transport or Job Store](./implementing-providers)), and prove it with `OutboxTestsBase` from Foundatio.TestHarness.
