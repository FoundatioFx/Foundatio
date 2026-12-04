using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Transactions;
using Foundatio.Messaging;
using Foundatio.Messaging.Outbox;
using Microsoft.EntityFrameworkCore;

namespace Foundatio.EntityFrameworkCore;

/// <summary>
/// Stages messages in a context's change tracker, and wakes the dispatcher when a save that stored some commits: at the
/// save when there is no transaction, at the commit of an EF Core transaction (<see cref="OutboxInterceptor"/>), or
/// at the completion of an ambient <see cref="Transaction"/>. A commit it doesn't see, such as of a transaction the app
/// began on the connection itself, is picked up by the dispatcher's poll.
/// </summary>
internal sealed class MessageOutbox : IMessageOutbox
{
    private readonly ConditionalWeakTable<DbContext, StagingState> _states = new();
    private readonly IOutboxStaging _staging;

    public MessageOutbox(IOutboxStaging staging)
    {
        _staging = staging;
    }

    public IMessageClient For(DbContext db) => For(db, null);

    /// <summary>A client staging in <paramref name="db"/>, whose outgoing middleware runs in the scope of <paramref name="services"/>.</summary>
    public IMessageClient For(DbContext db, IServiceProvider? services)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (db.Model.FindEntityType(typeof(OutboxMessage)) is null)
            throw new InvalidOperationException($"{db.GetType().Name} doesn't map the outbox table. Call modelBuilder.AddFoundatioOutbox() in its OnModelCreating, then add a migration.");

        return _staging.CreateClient(new Writer(this, db), services);
    }

    /// <summary>The outbox as resolved from <paramref name="services"/>, so outgoing middleware runs in that scope.</summary>
    internal sealed class Scoped(MessageOutbox outbox, IServiceProvider services) : IMessageOutbox
    {
        public IMessageClient For(DbContext db) => outbox.For(db, services);
    }

    /// <summary>After a save: wakes the dispatcher now, or at the commit of the transaction the save ran in.</summary>
    public void OnSaved(DbContext db)
    {
        if (!_states.TryGetValue(db, out var state) || !state.HasUnsavedMessages)
            return;

        state.HasUnsavedMessages = false;
        if (db.Database.CurrentTransaction is not null)
        {
            state.HasUncommittedMessages = true;
            return;
        }

        if (Transaction.Current is { } ambient)
        {
            ambient.TransactionCompleted += OnAmbientCompleted;
            return;
        }

        _staging.NotifyCommitted();
    }

    /// <summary>After an EF Core transaction committed.</summary>
    public void OnCommitted(DbContext db)
    {
        if (_states.TryGetValue(db, out var state) && state.HasUncommittedMessages)
        {
            state.HasUncommittedMessages = false;
            _staging.NotifyCommitted();
        }
    }

    /// <summary>After an EF Core transaction rolled back: its messages are gone with it.</summary>
    public void OnRolledBack(DbContext db)
    {
        if (_states.TryGetValue(db, out var state))
            state.HasUncommittedMessages = false;
    }

    private void OnAmbientCompleted(object? sender, TransactionEventArgs e)
    {
        if (e.Transaction?.TransactionInformation.Status == TransactionStatus.Committed)
            _staging.NotifyCommitted();
    }

    private void Stage(DbContext db, IReadOnlyList<StagedMessage> messages)
    {
        var set = db.Set<OutboxMessage>();
        foreach (var message in messages)
        {
            set.Add(new OutboxMessage
            {
                Id = message.Id,
                Destination = message.Destination.ToString(),
                MessageType = message.MessageType,
                Body = message.Body.ToArray(),
                Headers = JsonSerializer.Serialize(message.Headers),
                DeliverAt = message.DeliverAt?.UtcDateTime,
                ExpiresAt = message.ExpiresAt?.UtcDateTime,
                GroupKey = message.GroupKey,
                DeduplicationId = message.DeduplicationId,
                CreatedAt = message.CreatedAt.UtcDateTime
            });
        }

        _states.GetValue(db, static _ => new StagingState()).HasUnsavedMessages = true;
    }

    private sealed class Writer(MessageOutbox outbox, DbContext db) : IOutboxWriter
    {
        public ValueTask WriteAsync(IReadOnlyList<StagedMessage> messages, CancellationToken cancellationToken = default)
        {
            outbox.Stage(db, messages);
            return default;
        }
    }

    /// <summary>Whether a context holds messages not saved yet, or saved in a transaction that hasn't committed.</summary>
    private sealed class StagingState
    {
        public volatile bool HasUnsavedMessages;
        public volatile bool HasUncommittedMessages;
    }
}
