![Foundatio](https://raw.githubusercontent.com/FoundatioFx/Foundatio/master/media/foundatio-dark-bg.svg#gh-dark-mode-only "Foundatio")![Foundatio](https://raw.githubusercontent.com/FoundatioFx/Foundatio/master/media/foundatio.svg#gh-light-mode-only "Foundatio")

[![Build status](https://github.com/FoundatioFx/Foundatio/workflows/Build/badge.svg)](https://github.com/FoundatioFx/Foundatio/actions)
[![NuGet Version](http://img.shields.io/nuget/v/Foundatio.EntityFrameworkCore.svg?style=flat)](https://www.nuget.org/packages/Foundatio.EntityFrameworkCore/)
[![feedz.io](https://img.shields.io/badge/endpoint.svg?url=https%3A%2F%2Ff.feedz.io%2Ffoundatio%2Ffoundatio%2Fshield%2FFoundatio.EntityFrameworkCore%2Flatest)](https://f.feedz.io/foundatio/foundatio/packages/Foundatio.EntityFrameworkCore/latest/download)
[![Discord](https://img.shields.io/discord/715744504891703319)](https://discord.gg/6HxgFCx)

A transactional outbox for [Foundatio messaging](https://foundatio.dev/guide/messaging) on Entity Framework Core 9 and later: messages you send in a DbContext's transaction are stored with your changes and sent once it commits, so a crash can't lose them and a rollback can't send them. Supports SQL Server (including Azure SQL), PostgreSQL (Npgsql) and SQLite.

## Quick start

```bash
dotnet add package Foundatio.EntityFrameworkCore
```

```csharp
// OnModelCreating of your DbContext, then add a migration
modelBuilder.AddFoundatioOutbox();

// Startup
services.AddDbContext<AppDbContext>(o => o.UseSqlServer(connectionString));
services.AddFoundatioMessaging(m => m.UseRedis(redis).UseOutbox<AppDbContext>());

// A unit of work: IOutbox, IMessageClient and IJobClient injected
using (outbox.Begin(db))
{
    order.Status = OrderStatus.Submitted;
    await messages.PublishAsync(new OrderSubmitted(order.Id));
    await jobs.EnqueueAsync(new SendReceipt(order.Id));
    await db.SaveChangesAsync();                     // the change, the event and the job commit together
}
```

Every process that calls `UseOutbox` sends committed messages, and creates committed jobs, on any transport and job store: at once after a commit in that process, and by polling every second for the rest. Messages are claimed with row locks that skip other dispatchers' rows, on the database's clock; each is sent with the id it was staged with, retried with backoff when the send fails, and parked when the transport can never take it. See the [Transactional Outbox guide](https://foundatio.dev/guide/outbox).

## Tests

The tests need SQL Server and PostgreSQL: `docker compose up -d sqlserver postgres` at the repo root, then `dotnet test --project tests/Foundatio.EntityFrameworkCore.Tests`. Point them elsewhere with `ConnectionStrings__SqlServerConnectionString` and `ConnectionStrings__PostgreSqlConnectionString`; the SQLite tests need nothing.
