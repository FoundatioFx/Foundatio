using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Extensions;
using Foundatio.SqlServer.Utility;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace Foundatio.Messaging.Transport;

/// <summary>
/// Receives from one source of <see cref="SqlServerMessageTransport"/>: leases the messages due longest, polling while
/// the source is empty, and settles a delivery only while its lease token is still the message's.
/// </summary>
internal sealed class SqlServerMessageReceiver : IMessageReceiver
{
    private readonly SqlServerMessageTransport _transport;
    private readonly TimeSpan _lease;
    private readonly Pulse _pulse;
    private readonly ConcurrentDictionary<long, Guid> _outstanding = new();
    private readonly CancellationTokenSource _disposing = new();
    private readonly SettlementBatcher<Delivery> _completions;
    private readonly string _receiveSql;
    private readonly string _completeSql;
    private readonly string _abandonSql;
    private readonly string _deadLetterSql;
    private readonly string _renewSql;
    private readonly string _releaseSql;
    private readonly bool _checkSubscription;
    private readonly Task? _heartbeat;
    private long _pollTicks;
    private volatile bool _unsubscribed;
    private int _disposed;

    public SqlServerMessageReceiver(SqlServerMessageTransport transport, MessageSource source, string sourceKey, TimeSpan lease)
    {
        _transport = transport;
        Source = source;
        SourceKey = sourceKey;
        _lease = lease;
        _pulse = transport.GetPulse(sourceKey);
        _pollTicks = transport.Options.MinPollInterval.Ticks;
        _checkSubscription = source.Kind is MessageSourceKind.Subscription or MessageSourceKind.InstanceSubscription;
        _completions = new SettlementBatcher<Delivery>(SqlServerMessageTransport.MaxReceiveBatch, CompleteBatchAsync);

        string messages = transport.Messages;
        string leaseExpires = Jobs.Store.SqlServerJobStore.AddMicroseconds("@now", "@lease_us");
        _receiveSql = SqlServerDatabase.Background + $"""
            SET NOCOUNT ON;
            DECLARE @now datetime2(7) = SYSUTCDATETIME();
            WITH next AS (
                SELECT TOP (@count) seq, due_at, lease_token, delivery_count FROM {messages} WITH (UPDLOCK, ROWLOCK, READPAST, INDEX([IX_messages_due]))
                WHERE source = @source AND due_at <= @now ORDER BY due_at, seq)
            UPDATE m SET lease_token = NEWID(), due_at = {leaseExpires}, delivery_count = m.delivery_count + 1
            OUTPUT inserted.seq, inserted.lease_token, inserted.message_id, inserted.body, inserted.headers, inserted.group_key, inserted.enqueued_at, inserted.delivery_count
            FROM next n JOIN {messages} m WITH (FORCESEEK) ON m.seq = n.seq OPTION (KEEPFIXED PLAN);
            IF @@ROWCOUNT = 0 AND @check = 1 AND NOT EXISTS (SELECT 1 FROM {transport.Subscriptions} WHERE source = @source AND (expires_at IS NULL OR expires_at > @now))
                SELECT CAST(1 AS bit);
            """;
        _completeSql = $"""
            SET NOCOUNT ON;
            DELETE m OUTPUT deleted.seq FROM {messages} m WITH (FORCESEEK)
            JOIN OPENJSON(@deliveries) WITH (seq bigint '$.s', token uniqueidentifier '$.t') d ON m.seq = d.seq AND m.lease_token = d.token OPTION (KEEPFIXED PLAN);
            """;
        _abandonSql = $"""
            SET NOCOUNT ON;
            DECLARE @now datetime2(7) = SYSUTCDATETIME();
            UPDATE {messages} SET lease_token = NULL, due_at = {Jobs.Store.SqlServerJobStore.AddMicroseconds("@now", "@delay_us")} WHERE seq = @seq AND lease_token = @token OPTION (KEEPFIXED PLAN);
            SELECT @@ROWCOUNT;
            """;
        _deadLetterSql = $"""
            SET NOCOUNT ON; SET XACT_ABORT ON;
            DECLARE @now datetime2(7) = SYSUTCDATETIME(), @moved int;
            BEGIN TRAN;
            INSERT INTO {messages} (source, message_id, body, headers, group_key, enqueued_at, due_at, delivery_count)
            SELECT @dead_letters, message_id, body, JSON_MODIFY(ISNULL(headers, N'{"{}"}'), '$."{KnownHeaders.DeadLetterReason}"', @reason), group_key, enqueued_at, @now, 0
            FROM {messages} WHERE seq = @seq AND lease_token = @token;
            SET @moved = @@ROWCOUNT;
            IF @moved > 0
                DELETE FROM {messages} WHERE seq = @seq AND lease_token = @token;
            COMMIT;
            SELECT @moved;
            """;
        _renewSql = $"""
            SET NOCOUNT ON;
            DECLARE @now datetime2(7) = SYSUTCDATETIME();
            UPDATE {messages} SET due_at = {leaseExpires} WHERE seq = @seq AND lease_token = @token OPTION (KEEPFIXED PLAN);
            SELECT @@ROWCOUNT;
            """;
        _releaseSql = $"""
            SET NOCOUNT ON;
            UPDATE m SET lease_token = NULL, due_at = SYSUTCDATETIME() FROM {messages} m WITH (FORCESEEK)
            JOIN OPENJSON(@deliveries) WITH (seq bigint '$.s', token uniqueidentifier '$.t') d ON m.seq = d.seq AND m.lease_token = d.token;
            """;

        if (source.Kind == MessageSourceKind.InstanceSubscription)
            _heartbeat = SqlServerDatabase.RunDetached(HeartbeatAsync);
    }

    public MessageSource Source { get; }

    /// <summary>The <c>source</c> column of the messages this receiver receives.</summary>
    public string SourceKey { get; }

    public async Task<IReadOnlyList<IncomingMessage>> ReceiveAsync(int maxMessages, TimeSpan maxWait, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxMessages, 1);
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        using var receiveCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposing.Token);
        int count = Math.Min(maxMessages, SqlServerMessageTransport.MaxReceiveBatch);
        long started = Stopwatch.GetTimestamp();
        while (true)
        {
            if (_unsubscribed)
                throw new MessageReceiverFaultedException($"{Source} no longer exists: it was deleted, or its heartbeat lapsed.");

            var wake = _pulse.Next();

            // Not cancelled with the receive: a poll the receive stops waiting for may still lease messages, which it then
            // releases, so none waits for its lease to run out.
            var poll = PollAsync(count);
            Poll result;
            try
            {
                result = await poll.WaitAsync(receiveCancellation.Token).AnyContext();
            }
            catch (OperationCanceledException) when (receiveCancellation.IsCancellationRequested)
            {
                _ = ReleaseAbandonedPollAsync(poll);
                if (_disposing.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                    return [];

                throw;
            }

            if (result.Messages.Count > 0)
            {
                Interlocked.Exchange(ref _pollTicks, _transport.Options.MinPollInterval.Ticks);
                return result.Messages;
            }

            if (result.Unsubscribed)
            {
                _unsubscribed = true;
                throw new MessageReceiverFaultedException($"{Source} no longer exists: it was deleted, or its heartbeat lapsed.");
            }

            var remaining = maxWait - Stopwatch.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
                return [];

            var interval = TimeSpan.FromTicks(Interlocked.Read(ref _pollTicks));
            Interlocked.Exchange(ref _pollTicks, Math.Min(interval.Ticks * 2, _transport.Options.MaxPollInterval.Ticks));
            _transport.BeginWait(SourceKey);
            try
            {
                await wake.WaitAsync(interval < remaining ? interval : remaining, receiveCancellation.Token).AnyContext();
                Interlocked.Exchange(ref _pollTicks, _transport.Options.MinPollInterval.Ticks);
            }
            catch (TimeoutException)
            {
            }
            catch (OperationCanceledException) when (_disposing.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                return [];
            }
            finally
            {
                _transport.EndWait(SourceKey);
            }
        }
    }

    public Task CompleteAsync(IncomingMessage message, CancellationToken cancellationToken = default)
    {
        var delivery = GetDelivery(message);
        return SettleAsync(delivery, "complete", () => _completions.SendAsync(delivery, cancellationToken));
    }

    public Task AbandonAsync(IncomingMessage message, TimeSpan delay, CancellationToken cancellationToken = default)
    {
        var delivery = GetDelivery(message);
        return SettleAsync(delivery, "abandon", async () =>
        {
            if (!await UpdateAsync(_abandonSql, delivery, command => command.Parameters.Add(new SqlParameter("@delay_us", SqlDbType.BigInt) { Value = Jobs.Store.SqlServerJobStore.ToMicroseconds(delay) })).AnyContext())
                throw LeaseLost(delivery);

            if (delay <= TimeSpan.Zero)
                _transport.Wake(SourceKey);
        });
    }

    public Task DeadLetterAsync(IncomingMessage message, string reason, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reason);
        var delivery = GetDelivery(message);
        return SettleAsync(delivery, "dead-letter", async () =>
        {
            bool moved = await UpdateAsync(_deadLetterSql, delivery, command =>
            {
                command.Parameters.Add(SqlServerMessageTransport.Text("@dead_letters", SqlServerMessageTransport.DeadLetterKey(SourceKey)));
                command.Parameters.Add(new SqlParameter("@reason", SqlDbType.NVarChar, -1) { Value = reason });
            }).AnyContext();
            if (!moved)
                throw LeaseLost(delivery);

            _transport.Wake(SqlServerMessageTransport.DeadLetterKey(SourceKey));
        });
    }

    public async Task RenewAsync(IncomingMessage message, CancellationToken cancellationToken = default)
    {
        var delivery = GetDelivery(message);
        ThrowIfDisposed();
        if (!_outstanding.ContainsKey(delivery.Sequence))
            throw LeaseLost(delivery);

        bool renewed;
        try
        {
            renewed = await UpdateAsync(_renewSql, delivery, command => command.Parameters.Add(new SqlParameter("@lease_us", SqlDbType.BigInt) { Value = Jobs.Store.SqlServerJobStore.ToMicroseconds(_lease) })).AnyContext();
        }
        catch (Exception ex) when (SqlServerDatabase.IsFailure(ex))
        {
            throw new MessageBusException($"Could not renew message {delivery.MessageId} of {Source}: {ex.Message}", ex);
        }

        if (!renewed)
        {
            _outstanding.TryRemove(new(delivery.Sequence, delivery.LeaseToken));
            throw LeaseLost(delivery);
        }
    }

    /// <summary>Releases the receiver's unsettled messages, so they are delivered again at once, and removes an instance subscription.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
            return;

        await _disposing.CancelAsync().AnyContext();
        _transport.Remove(this);
        if (_heartbeat is not null)
            await _heartbeat.AnyContext();

        try
        {
            var unsettled = _outstanding.Select(o => new Delivery(o.Key, o.Value, String.Empty)).ToList();
            _outstanding.Clear();
            if (unsettled.Count > 0)
            {
                await ReleaseAsync(unsettled).AnyContext();
                _transport.Wake(SourceKey);
            }

            if (Source.Kind == MessageSourceKind.InstanceSubscription)
                await RemoveInstanceSubscriptionAsync().AnyContext();
        }
        catch (Exception ex)
        {
            _transport.Logger.LogWarning(ex, "Could not release the unsettled messages of {Source}; they are delivered again once their leases run out: {Message}", Source, ex.Message);
        }

        _disposing.Dispose();
    }

    private async Task<Poll> PollAsync(int count)
    {
        try
        {
            await using var connection = await _transport.Database.OpenAsync(CancellationToken.None).AnyContext();
            await using var command = SqlServerDatabase.Command(connection, _receiveSql);
            command.Parameters.Add(new SqlParameter("@count", SqlDbType.Int) { Value = count });
            command.Parameters.Add(SqlServerMessageTransport.Text("@source", SourceKey));
            command.Parameters.Add(new SqlParameter("@lease_us", SqlDbType.BigInt) { Value = Jobs.Store.SqlServerJobStore.ToMicroseconds(_lease) });
            command.Parameters.Add(new SqlParameter("@check", SqlDbType.Bit) { Value = _checkSubscription });

            var messages = new List<IncomingMessage>(count);
            await using var reader = await command.ExecuteReaderAsync(CancellationToken.None).AnyContext();
            while (await reader.ReadAsync(CancellationToken.None).AnyContext())
            {
                var message = new SqlServerIncomingMessage
                {
                    Owner = this,
                    Sequence = reader.GetInt64(0),
                    LeaseToken = reader.GetGuid(1),
                    MessageId = reader.GetString(2),
                    Body = reader.GetFieldValue<byte[]>(3),
                    Headers = HeaderJson.Read(reader.IsDBNull(4) ? null : reader.GetString(4)),
                    GroupKey = reader.IsDBNull(5) ? null : reader.GetString(5),
                    EnqueuedAt = new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(6), DateTimeKind.Utc)),
                    DeliveryCount = reader.GetInt32(7)
                };
                messages.Add(message);
            }

            bool unsubscribed = messages.Count == 0 && await reader.NextResultAsync(CancellationToken.None).AnyContext() && await reader.ReadAsync(CancellationToken.None).AnyContext();
            messages.Sort(static (a, b) => ((SqlServerIncomingMessage)a).Sequence.CompareTo(((SqlServerIncomingMessage)b).Sequence));
            foreach (SqlServerIncomingMessage message in messages)
                _outstanding[message.Sequence] = message.LeaseToken;

            return new Poll(messages, unsubscribed);
        }
        catch (Exception ex) when (SqlServerDatabase.IsFailure(ex))
        {
            throw new MessageBusException($"Could not receive from {Source}: {ex.Message}", ex);
        }
    }

    private async Task ReleaseAbandonedPollAsync(Task<Poll> poll)
    {
        try
        {
            var result = await poll.AnyContext();
            if (result.Messages.Count == 0)
                return;

            var deliveries = result.Messages.Cast<SqlServerIncomingMessage>().Select(m => new Delivery(m.Sequence, m.LeaseToken, m.MessageId)).ToList();
            foreach (var delivery in deliveries)
                _outstanding.TryRemove(new(delivery.Sequence, delivery.LeaseToken));

            await ReleaseAsync(deliveries).AnyContext();
            _transport.Wake(SourceKey);
        }
        catch (Exception ex)
        {
            _transport.Logger.LogDebug(ex, "A receive of {Source} that was cancelled could not release its messages; they are delivered again once their leases run out", Source);
        }
    }

    private async Task ReleaseAsync(IReadOnlyList<Delivery> deliveries)
    {
        foreach (var chunk in deliveries.Chunk(SqlServerMessageTransport.MaxReceiveBatch))
        {
            await using var connection = await _transport.Database.OpenAsync(CancellationToken.None).AnyContext();
            await using var command = SqlServerDatabase.Command(connection, _releaseSql);
            command.Parameters.Add(new SqlParameter("@deliveries", SqlDbType.NVarChar, -1) { Value = WriteDeliveries(chunk) });
            await command.ExecuteNonQueryAsync(CancellationToken.None).AnyContext();
        }
    }

    private async Task<IReadOnlyList<Exception?>?> CompleteBatchAsync(IReadOnlyList<Delivery> deliveries, CancellationToken cancellationToken)
    {
        var completed = new HashSet<long>();
        await using (var connection = await _transport.Database.OpenAsync(CancellationToken.None).AnyContext())
        await using (var command = SqlServerDatabase.Command(connection, _completeSql))
        {
            command.Parameters.Add(new SqlParameter("@deliveries", SqlDbType.NVarChar, -1) { Value = WriteDeliveries(deliveries) });
            await using var reader = await command.ExecuteReaderAsync(CancellationToken.None).AnyContext();
            while (await reader.ReadAsync(CancellationToken.None).AnyContext())
                completed.Add(reader.GetInt64(0));
        }

        if (completed.Count == deliveries.Count)
            return null;

        return deliveries.Select(d => completed.Contains(d.Sequence) ? null : (Exception?)LeaseLost(d)).ToList();
    }

    /// <summary>Runs a settlement, untracking the delivery once it is settled or its lease is known to be lost.</summary>
    private async Task SettleAsync(Delivery delivery, string operation, Func<Task> settle)
    {
        ThrowIfDisposed();
        if (!_outstanding.TryGetValue(delivery.Sequence, out var token) || token != delivery.LeaseToken)
            throw LeaseLost(delivery);

        try
        {
            await settle().AnyContext();
            _outstanding.TryRemove(new(delivery.Sequence, delivery.LeaseToken));
        }
        catch (MessageLeaseLostException)
        {
            _outstanding.TryRemove(new(delivery.Sequence, delivery.LeaseToken));
            throw;
        }
        catch (Exception ex) when (SqlServerDatabase.IsFailure(ex))
        {
            throw new MessageBusException($"Could not {operation} message {delivery.MessageId} of {Source}: {ex.Message}", ex);
        }
    }

    private async Task<bool> UpdateAsync(string sql, Delivery delivery, Action<SqlCommand> addParameters)
    {
        await using var connection = await _transport.Database.OpenAsync(CancellationToken.None).AnyContext();
        await using var command = SqlServerDatabase.Command(connection, sql);
        command.Parameters.Add(new SqlParameter("@seq", SqlDbType.BigInt) { Value = delivery.Sequence });
        command.Parameters.Add(new SqlParameter("@token", SqlDbType.UniqueIdentifier) { Value = delivery.LeaseToken });
        addParameters(command);
        return Convert.ToInt32(await command.ExecuteScalarAsync(CancellationToken.None).AnyContext(), System.Globalization.CultureInfo.InvariantCulture) > 0;
    }

    /// <summary>Keeps an instance subscription alive, renewing it every third of its timeout; marks the receiver faulted once it is gone.</summary>
    private async Task HeartbeatAsync()
    {
        var token = _disposing.Token;
        var timeout = _transport.Options.InstanceSubscriptionTimeout;
        string sql = SqlServerDatabase.Background + $"UPDATE {_transport.Subscriptions} SET expires_at = {Jobs.Store.SqlServerJobStore.AddMicroseconds("SYSUTCDATETIME()", "@timeout_us")} WHERE source = @source AND expires_at > SYSUTCDATETIME(); SELECT @@ROWCOUNT;";
        while (!token.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(timeout / 3, token).AnyContext();
                await using var connection = await _transport.Database.OpenAsync(token).AnyContext();
                await using var command = SqlServerDatabase.Command(connection, sql);
                command.Parameters.Add(SqlServerMessageTransport.Text("@source", SourceKey));
                command.Parameters.Add(new SqlParameter("@timeout_us", SqlDbType.BigInt) { Value = Jobs.Store.SqlServerJobStore.ToMicroseconds(timeout) });
                if (Convert.ToInt32(await command.ExecuteScalarAsync(token).AnyContext(), System.Globalization.CultureInfo.InvariantCulture) == 0)
                {
                    _transport.Logger.LogWarning("The instance subscription {Source} lapsed; the receiver is replaced, and messages published meanwhile are lost", Source);
                    _unsubscribed = true;
                    _pulse.Set();
                    return;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _transport.Logger.LogWarning(ex, "Could not renew the instance subscription {Source}: {Message}", Source, ex.Message);
            }
        }
    }

    private async Task RemoveInstanceSubscriptionAsync()
    {
        await using var connection = await _transport.Database.OpenAsync(CancellationToken.None).AnyContext();
        await using var command = SqlServerDatabase.Command(connection, $"""
            SET NOCOUNT ON;
            DELETE FROM {_transport.Subscriptions} WHERE source = @source;
            WHILE 1 = 1
            BEGIN
                DELETE TOP (5000) FROM {_transport.Messages} WHERE source = @source;
                IF @@ROWCOUNT < 5000 BREAK;
            END
            """);
        command.Parameters.Add(SqlServerMessageTransport.Text("@source", SourceKey));
        await command.ExecuteNonQueryAsync(CancellationToken.None).AnyContext();
    }

    private Delivery GetDelivery(IncomingMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message is not SqlServerIncomingMessage incoming || !ReferenceEquals(incoming.Owner, this))
            throw new ArgumentException("The message was not received by this receiver.", nameof(message));

        return new Delivery(incoming.Sequence, incoming.LeaseToken, incoming.MessageId);
    }

    private MessageLeaseLostException LeaseLost(Delivery delivery) =>
        new($"The lease of message {delivery.MessageId} of {Source} was lost: it expired and the message was delivered again, or the receiver released it.");

    private static string WriteDeliveries(IEnumerable<Delivery> deliveries)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>(4096);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            foreach (var delivery in deliveries)
            {
                writer.WriteStartObject();
                writer.WriteNumber("s", delivery.Sequence);
                writer.WriteString("t", delivery.LeaseToken);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) == 1 || _transport.IsDisposed)
            throw new ObjectDisposedException(nameof(SqlServerMessageReceiver), $"The receiver of {Source} has been disposed.");
    }

    private readonly record struct Delivery(long Sequence, Guid LeaseToken, string MessageId);

    private sealed record Poll(IReadOnlyList<IncomingMessage> Messages, bool Unsubscribed);

    private sealed class SqlServerIncomingMessage : IncomingMessage
    {
        public required SqlServerMessageReceiver Owner { get; init; }
        public required long Sequence { get; init; }
        public required Guid LeaseToken { get; init; }
    }
}
