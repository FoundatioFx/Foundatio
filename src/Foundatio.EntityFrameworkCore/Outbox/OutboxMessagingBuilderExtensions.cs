using System;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.EntityFrameworkCore;
using Foundatio.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Adds the Entity Framework Core transactional outbox to Foundatio messaging.</summary>
public static class OutboxMessagingBuilderExtensions
{
    /// <summary>
    /// Adds a transactional outbox in <typeparamref name="TContext"/>'s database: inside <see cref="IOutbox.Begin"/>, the
    /// messages you send and publish and the jobs you enqueue are stored with your changes, and a dispatcher in every
    /// process that calls this sends them, and creates the jobs, after the commit. Map
    /// the table with <c>modelBuilder.AddFoundatioOutbox()</c> in <typeparamref name="TContext"/>'s <c>OnModelCreating</c>,
    /// and register the context with <c>AddDbContext</c>, <c>AddDbContextPool</c> or <c>AddDbContextFactory</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Supports SQL Server (including Azure SQL), PostgreSQL (Npgsql) and SQLite; the host fails to start on another
    /// provider, or when the model doesn't map the outbox. The dispatcher claims messages with row locks that skip rows
    /// other dispatchers hold (<c>UPDLOCK, READPAST</c>, <c>FOR UPDATE SKIP LOCKED</c>) on the database's clock, and polls
    /// every <see cref="OutboxOptions.PollInterval"/>; a commit in this process wakes it at once.
    /// </para>
    /// <para>
    /// A message is sent with the id it was staged with every time, so after a crash between the send and its removal
    /// from the table it is sent again with the same id: handlers already tolerate duplicates, and transports that
    /// deduplicate drop the copy. Messages are not sent in order. See <see cref="FoundatioMessagingBuilder.UseOutbox"/>.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// services.AddDbContext&lt;AppDbContext&gt;(o => o.UseSqlServer(connectionString));
    /// services.AddFoundatioMessaging(m => m.UseRedis(redis).UseOutbox&lt;AppDbContext&gt;());
    ///
    /// using (outbox.Begin(db))
    /// {
    ///     order.Status = OrderStatus.Submitted;
    ///     await messages.SendAsync(new ProcessOrder(order.Id));
    ///     await db.SaveChangesAsync();   // commits both, then the message is sent
    /// }
    /// </code>
    /// </example>
    public static FoundatioMessagingBuilder UseOutbox<TContext>(this FoundatioMessagingBuilder builder, Action<OutboxOptions>? configure = null) where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(builder);
        var services = builder.Services;
        services.AddSingleton<EntityFrameworkOutboxStore<TContext>>();
        // Before the dispatcher, so the host fails at start on an unsupported provider or a missing mapping.
        services.AddSingleton<IHostedService, OutboxValidator<TContext>>();
        builder.UseOutbox(sp => sp.GetRequiredService<EntityFrameworkOutboxStore<TContext>>(), configure);

        services.TryAddSingleton<DbContextOutbox>();
        services.TryAddSingleton<IOutbox>(sp => sp.GetRequiredService<DbContextOutbox>());
        services.TryAddSingleton(sp => new OutboxInterceptor(sp.GetRequiredService<DbContextOutbox>()));
        services.ConfigureDbContext<TContext>((sp, options) => options.AddInterceptors(sp.GetRequiredService<OutboxInterceptor>()), ServiceLifetime.Singleton);
        return builder;
    }

    private sealed class OutboxValidator<TContext>(EntityFrameworkOutboxStore<TContext> store) : IHostedService where TContext : DbContext
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            store.Validate();
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
