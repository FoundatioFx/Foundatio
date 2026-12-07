using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Extensions;
using Foundatio.SqlServer;
using Foundatio.SqlServer.Utility;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Foundatio.Messaging.Transport;

/// <summary>
/// A message transport on SQL Server (2016 or later, or Azure SQL): every queue, subscription and dead-letter queue is
/// a set of rows of one <c>messages</c> table, so messages live in the database the rest of an app's state does, and a
/// send can join the app's own transaction through a <see cref="SqlServerTransactionScope"/>.
/// </summary>
/// <remarks>
/// <para>
/// A receive leases the messages due longest with <c>UPDLOCK, READPAST</c>, so receivers never wait for each other, and
/// stamps each with a new lease token that settlements must match; every time comes from the database's clock. A
/// publish copies the message to each of the topic's subscriptions in one statement. Delays and retry delays are
/// unlimited. <see cref="OutgoingMessage.DeduplicationId"/> is honoured for
/// <see cref="SqlServerMessageTransportOptions.DeduplicationWindow"/>, in the send's transaction. Groups are not ordered.
/// </para>
/// <para>
/// Receivers poll, backing off from <see cref="SqlServerMessageTransportOptions.MinPollInterval"/> to
/// <see cref="SqlServerMessageTransportOptions.MaxPollInterval"/>; sends through this transport wake its own receivers
/// at once, and with <see cref="SqlServerMessageTransportOptions.WatchForNewMessages"/> one query per transport notices
/// messages other processes send within milliseconds. Queue, topic and subscription names are at most 200 characters, and compare case-sensitively.
/// </para>
/// </remarks>
public sealed class SqlServerMessageTransport : IMessageTransport, ITransactionalScopeParticipant
{
    internal const int MaxNameLength = 200;
    internal const int MaxReceiveBatch = 100;
    private const int MaxMessagesPerCommand = 100;
    private const long MaxMessageSizeLimit = 1024L * 1024 * 1024;
    private const int DeleteBatchSize = 5000;
    private static readonly TimeSpan PruneInterval = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<SqlServerMessageReceiver, byte> _receivers = new();
    private readonly ConcurrentDictionary<string, Pulse> _pulses = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _disposing = new();
    private readonly ConcurrentDictionary<(MessageDestinationKind Kind, int Count, bool Deduplicate), string> _sendSql = new();
    private readonly string _deduplication;
    private readonly string _createSubscriptionSql;
    private readonly string _statsSql;
    private readonly string _deleteSql;
    private readonly string _pruneSql;
    private readonly object _pruneLock = new();
    private readonly ConcurrentDictionary<string, int> _waiting = new(StringComparer.Ordinal);
    private readonly object _watcherLock = new();
    private RowWatcher? _watcher;
    private Task? _pruning;
    private int _disposed;

    /// <summary>Creates a transport on the database <paramref name="connectionString"/> names.</summary>
    /// <exception cref="ArgumentException">The connection string or <see cref="SqlServerMessageTransportOptions.Schema"/> is not valid.</exception>
    /// <exception cref="ArgumentOutOfRangeException">An option is out of range.</exception>
    public SqlServerMessageTransport(string connectionString, SqlServerMessageTransportOptions? options = null)
    {
        Options = options ?? new SqlServerMessageTransportOptions();
        SqlServerDatabase.ValidateSchema(Options.Schema);
        if (Options.MaxMessageSize is <= 0 or > MaxMessageSizeLimit)
            throw new ArgumentOutOfRangeException(nameof(options), Options.MaxMessageSize, $"MaxMessageSize must be between 1 and {MaxMessageSizeLimit} bytes.");
        if (Options.DeduplicationWindow < TimeSpan.FromMilliseconds(1))
            throw new ArgumentOutOfRangeException(nameof(options), Options.DeduplicationWindow, "DeduplicationWindow must be at least 1 millisecond.");
        if (Options.InstanceSubscriptionTimeout < TimeSpan.FromSeconds(1))
            throw new ArgumentOutOfRangeException(nameof(options), Options.InstanceSubscriptionTimeout, "InstanceSubscriptionTimeout must be at least a second.");
        if (Options.MinPollInterval < TimeSpan.FromMilliseconds(1))
            throw new ArgumentOutOfRangeException(nameof(options), Options.MinPollInterval, "MinPollInterval must be at least 1 millisecond.");
        if (Options.MaxPollInterval < Options.MinPollInterval)
            throw new ArgumentOutOfRangeException(nameof(options), Options.MaxPollInterval, "MaxPollInterval cannot be shorter than MinPollInterval.");

        Logger = (Options.LoggerFactory ?? NullLoggerFactory.Instance).CreateLogger<SqlServerMessageTransport>();
        Database = new SqlServerDatabase(connectionString, Options.Schema, "message transport", Options.CreateSchema ? GetSchemaScript(Options) : null, Logger);
        TimeProvider = Options.TimeProvider ?? TimeProvider.System;
        Messages = Database.Table("messages");
        Subscriptions = Database.Table("message_subscriptions");
        _deduplication = Database.Table("message_deduplication");
        Capabilities = new TransportCapabilities
        {
            MaxDelay = null,
            MaxPublishDelay = null,
            MaxRetryDelay = null,
            MaxSendBatchSize = 1000,
            MaxReceiveBatchSize = MaxReceiveBatch,
            MaxConcurrentReceives = 4,
            ReceiveAhead = true,
            MaxMessageSize = Options.MaxMessageSize,
            MaxLeaseDuration = null,
            LeaseExpiration = true,
            Deduplication = true,
            ReportsOldestQueuedAt = true
        };

        const string Now = "DECLARE @now datetime2(7) = SYSUTCDATETIME();\n";
        // Inserts that may meet an existing key catch the duplicate rather than checking first WITH (HOLDLOCK), whose
        // key-range lock would block other writers for as long as a caller's transaction stays open.
        _createSubscriptionSql = $"""
            BEGIN TRY
                INSERT INTO {Subscriptions} (source, topic, name, expires_at, created_at)
                SELECT @source, @topic, @name, NULL, SYSUTCDATETIME()
                WHERE NOT EXISTS (SELECT 1 FROM {Subscriptions} WITH (FORCESEEK) WHERE source = @source);
            END TRY
            BEGIN CATCH
                IF ERROR_NUMBER() NOT IN (2601, 2627) OR XACT_STATE() = -1 THROW;
            END CATCH
            """;

        _statsSql = $"""
            SET NOCOUNT ON;
            {Now}SELECT COUNT_BIG(CASE WHEN due_at <= @now THEN 1 END), COUNT_BIG(CASE WHEN due_at > @now AND lease_token IS NULL THEN 1 END),
                COUNT_BIG(CASE WHEN due_at > @now AND lease_token IS NOT NULL THEN 1 END), MIN(CASE WHEN due_at <= @now THEN due_at END),
                (SELECT COUNT_BIG(*) FROM {Messages} WITH (READPAST, INDEX([IX_messages_due])) WHERE source = @dead_letters)
            FROM {Messages} WITH (READPAST, INDEX([IX_messages_due])) WHERE source = @source;
            """;

        _deleteSql = $"""
            SET NOCOUNT ON;
            DELETE FROM {Subscriptions} WHERE source = @subscription;
            WHILE 1 = 1
            BEGIN
                DELETE TOP ({DeleteBatchSize}) FROM {Messages} WHERE source IN (@source, @dead_letters);
                IF @@ROWCOUNT < {DeleteBatchSize} BREAK;
            END
            """;

        _pruneSql = SqlServerDatabase.Background + $"""
            SET NOCOUNT ON;
            DECLARE @now datetime2(7) = SYSUTCDATETIME(), @source nvarchar(450);
            WITH expired AS (
                SELECT TOP (1000) destination FROM {_deduplication} WITH (READPAST, INDEX([IX_message_deduplication_expires])) WHERE expires_at <= @now)
            DELETE FROM expired;
            WHILE 1 = 1
            BEGIN
                SELECT TOP (1) @source = source FROM {Subscriptions} WITH (READPAST) WHERE expires_at <= @now;
                IF @@ROWCOUNT = 0 BREAK;
                DELETE FROM {Subscriptions} WHERE source = @source AND expires_at <= @now;
                WHILE 1 = 1
                BEGIN
                    DELETE TOP ({DeleteBatchSize}) FROM {Messages} WHERE source = @source;
                    IF @@ROWCOUNT < {DeleteBatchSize} BREAK;
                END
            END
            """;
    }

    /// <summary>
    /// Every delay is unlimited, <see cref="OutgoingMessage.DeduplicationId"/> is honoured, receives may run four at once
    /// and read ahead, and groups are not ordered. <see cref="TransportCapabilities.MaxMessageSize"/> comes from
    /// <see cref="SqlServerMessageTransportOptions.MaxMessageSize"/>.
    /// </summary>
    public TransportCapabilities Capabilities { get; }

    internal SqlServerMessageTransportOptions Options { get; }
    internal SqlServerDatabase Database { get; }
    internal TimeProvider TimeProvider { get; }
    internal ILogger Logger { get; }
    internal string Messages { get; }
    internal string Subscriptions { get; }

    /// <summary>
    /// Returns the idempotent T-SQL that creates the transport's schema, tables and indexes when they don't
    /// exist, for an app's migrations. It is one batch, without <c>GO</c>. Needs SQL Server 2016 or later.
    /// </summary>
    /// <param name="options">The options the transport will use; only <see cref="SqlServerMessageTransportOptions.Schema"/> matters.</param>
    public static string GetSchemaScript(SqlServerMessageTransportOptions? options = null)
    {
        string schema = (options ?? new SqlServerMessageTransportOptions()).Schema;
        SqlServerDatabase.ValidateSchema(schema);
        string quoted = SqlServerDatabase.Quote(schema);
        const string Ordinal = SqlServerDatabase.Ordinal;
        string Index(string table, string index, string createIndex) => SqlServerDatabase.CreateIndexStatement(schema, table, index, createIndex);
        return SqlServerDatabase.CreateSchemaStatement(schema) + $"""
            IF OBJECT_ID(N'{schema}.messages', N'U') IS NULL
                CREATE TABLE {quoted}.[messages] (
                    seq bigint IDENTITY(1, 1) NOT NULL,
                    source nvarchar(450) {Ordinal} NOT NULL,
                    message_id nvarchar({OutgoingMessage.MaxIdLength}) NOT NULL,
                    body varbinary(max) NOT NULL,
                    headers nvarchar(max) NULL,
                    group_key nvarchar({OutgoingMessage.MaxIdLength}) NULL,
                    enqueued_at datetime2(7) NOT NULL,
                    due_at datetime2(7) NOT NULL,
                    lease_token uniqueidentifier NULL,
                    delivery_count int NOT NULL,
                    CONSTRAINT [PK_messages] PRIMARY KEY CLUSTERED (seq)
                );
            {Index("messages", "IX_messages_due", $"CREATE INDEX [IX_messages_due] ON {quoted}.[messages] (source, due_at, seq) INCLUDE (lease_token)")}
            IF OBJECT_ID(N'{schema}.message_subscriptions', N'U') IS NULL
                CREATE TABLE {quoted}.[message_subscriptions] (
                    source nvarchar(450) {Ordinal} NOT NULL,
                    topic nvarchar({MaxNameLength}) {Ordinal} NOT NULL,
                    name nvarchar(450) {Ordinal} NOT NULL,
                    expires_at datetime2(7) NULL,
                    created_at datetime2(7) NOT NULL,
                    CONSTRAINT [PK_message_subscriptions] PRIMARY KEY CLUSTERED (source)
                );
            {Index("message_subscriptions", "IX_message_subscriptions_topic", $"CREATE INDEX [IX_message_subscriptions_topic] ON {quoted}.[message_subscriptions] (topic) INCLUDE (expires_at)")}
            IF OBJECT_ID(N'{schema}.message_deduplication', N'U') IS NULL
                CREATE TABLE {quoted}.[message_deduplication] (
                    destination nvarchar(450) {Ordinal} NOT NULL,
                    deduplication_id nvarchar({OutgoingMessage.MaxIdLength}) {Ordinal} NOT NULL,
                    expires_at datetime2(7) NOT NULL,
                    CONSTRAINT [PK_message_deduplication] PRIMARY KEY NONCLUSTERED (destination, deduplication_id)
                );
            {Index("message_deduplication", "IX_message_deduplication_expires", $"CREATE INDEX [IX_message_deduplication_expires] ON {quoted}.[message_deduplication] (expires_at)")}
            """;
    }

    /// <inheritdoc />
    Task IMessageTransport.EnsureSubscriptionAsync(MessageSource subscription, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        if (subscription.Kind != MessageSourceKind.Subscription)
            throw new ArgumentException($"Only a durable subscription can be created ahead of its receiver, not {subscription}.", nameof(subscription));
        ThrowIfDisposed();
        ValidateName(subscription.Topic!);
        ValidateName(subscription.Name);
        cancellationToken.ThrowIfCancellationRequested();
        return CreateSubscriptionAsync(subscription, cancellationToken);
    }

    /// <inheritdoc />
    async Task IMessageTransport.SendAsync(MessageDestination destination, IReadOnlyList<OutgoingMessage> messages, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(messages);
        ThrowIfDisposed();
        ValidateName(destination.Name);
        if (destination.TopicName is not null)
            ValidateName(destination.TopicName);
        cancellationToken.ThrowIfCancellationRequested();

        var target = destination.Kind switch
        {
            MessageDestinationKind.Queue => MessageSource.Queue(destination.Name),
            MessageDestinationKind.Subscription => MessageSource.Subscription(destination.TopicName!, destination.Name),
            _ => null
        };

        if (messages.Count == 0)
            return;

        foreach (var message in messages)
        {
            ArgumentNullException.ThrowIfNull(message);
            long size = MessageSize.Of(message);
            if (size > Options.MaxMessageSize)
                throw new MessageTooLargeException($"Message {message.MessageId} is {size} bytes with its headers and ids, which exceeds the transport limit of {Options.MaxMessageSize} bytes.") { Size = size, Limit = Options.MaxMessageSize };
        }

        StartPruning();
        var now = TimeProvider.GetUtcNow();
        string destinationKey = target is not null ? SourceKey(target) : "t:" + destination.Name;
        try
        {
            var lease = await Database.OpenForWriteAsync(cancellationToken).AnyContext();
            await using (lease.ConfigureAwait(false))
            {
                for (int offset = 0; offset < messages.Count; offset += MaxMessagesPerCommand)
                {
                    int count = Math.Min(MaxMessagesPerCommand, messages.Count - offset);
                    bool deduplicate = false;
                    for (int i = offset; i < offset + count && !deduplicate; i++)
                        deduplicate = messages[i].DeduplicationId is not null;

                    string sql = _sendSql.GetOrAdd((destination.Kind, count, deduplicate), key => CreateSendSql(key.Kind, key.Count, key.Deduplicate));
                    await SqlServerDatabase.RetryOnDeadlockAsync(async () =>
                    {
                        await using var command = SqlServerDatabase.Command(lease.Connection, sql, lease.Transaction);
                        var parameters = command.Parameters;
                        parameters.Add(Text("@source", target is null ? null : destinationKey));
                        parameters.Add(Text("@destination", destinationKey));
                        parameters.Add(Text("@topic", destination.TopicName));
                        parameters.Add(Text("@name", destination.Kind == MessageDestinationKind.Subscription ? destination.Name : null));
                        if (deduplicate)
                            parameters.Add(new SqlParameter("@window_us", SqlDbType.BigInt) { Value = Jobs.Store.SqlServerJobStore.ToMicroseconds(Options.DeduplicationWindow) });

                        for (int i = 0; i < count; i++)
                            AddMessage(parameters, i, messages[offset + i], now);

                        await command.ExecuteNonQueryAsync(CancellationToken.None).AnyContext();
                        return true;
                    }, canRetry: !lease.IsCallers).AnyContext();
                }
            }
        }
        catch (Exception ex) when (SqlServerDatabase.IsFailure(ex))
        {
            throw new MessageBusException($"Could not send to {destination}: {ex.Message}", ex);
        }

        // A receiver woken before the app's transaction commits would find nothing and wait for its next poll.
        if (SqlServerTransactionScope.Current is not { } scope || !WakeAfterCommit(scope, destination, target))
            WakeAfterSend(destination, target);
    }

    /// <summary>Wakes the receivers once <paramref name="scope"/> commits; a method of its own, so only a send in a scope allocates the closure.</summary>
    private bool WakeAfterCommit(SqlServerTransactionScope scope, MessageDestination destination, MessageSource? target)
        => scope.TryAfterCommit(() =>
        {
            WakeAfterSend(destination, target);
            return Task.CompletedTask;
        });

    /// <summary>Whether a send made now writes in <paramref name="scope"/>'s transaction: in any <see cref="SqlServerTransactionScope"/>.</summary>
    bool ITransactionalScopeParticipant.CanJoin(TransactionalScope scope) => scope is SqlServerTransactionScope;

    private void WakeAfterSend(MessageDestination destination, MessageSource? target)
    {
        if (target is not null)
            Wake(SourceKey(target));
        else
            WakeTopic(destination.Name);
    }

    /// <inheritdoc />
    async Task<IMessageReceiver> IMessageTransport.CreateReceiverAsync(MessageSource source, ReceiverOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(options);
        ThrowIfDisposed();
        ValidateSource(source);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.LeaseDuration, TimeSpan.Zero, nameof(options));
        cancellationToken.ThrowIfCancellationRequested();
        StartPruning();

        var receiveFrom = source;
        try
        {
            if (source.Kind == MessageSourceKind.Subscription)
            {
                await CreateSubscriptionAsync(source, cancellationToken).AnyContext();
            }
            else if (source.Kind == MessageSourceKind.InstanceSubscription)
            {
                string name = $"{source.Name}.{Guid.NewGuid():N}";
                await using var connection = await Database.OpenAsync(cancellationToken).AnyContext();
                await using var command = SqlServerDatabase.Command(connection, $"INSERT INTO {Subscriptions} (source, topic, name, expires_at, created_at) VALUES (@source, @topic, @name, {Jobs.Store.SqlServerJobStore.AddMicroseconds("SYSUTCDATETIME()", "@timeout_us")}, SYSUTCDATETIME());");
                command.Parameters.Add(Text("@source", InstanceKey(source.Topic!, name)));
                command.Parameters.Add(Text("@topic", source.Topic));
                command.Parameters.Add(Text("@name", name));
                command.Parameters.Add(new SqlParameter("@timeout_us", SqlDbType.BigInt) { Value = Jobs.Store.SqlServerJobStore.ToMicroseconds(Options.InstanceSubscriptionTimeout) });
                await command.ExecuteNonQueryAsync(cancellationToken).AnyContext();
                receiveFrom = MessageSource.InstanceSubscription(source.Topic!, name);
            }
            else
            {
                await using var connection = await Database.OpenAsync(cancellationToken).AnyContext();
            }
        }
        catch (Exception ex) when (SqlServerDatabase.IsFailure(ex))
        {
            throw new MessageBusException($"Could not open a receiver for {source}: {ex.Message}", ex);
        }

        var receiver = new SqlServerMessageReceiver(this, source, receiveFrom.Kind == MessageSourceKind.InstanceSubscription ? InstanceKey(receiveFrom.Topic!, receiveFrom.Name) : SourceKey(source), options.LeaseDuration);
        _receivers.TryAdd(receiver, 0);
        StartWatching();
        return receiver;
    }

    /// <inheritdoc />
    async Task IMessageTransport.DeleteAsync(MessageSource source, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ThrowIfDisposed();
        if (source.Kind == MessageSourceKind.InstanceSubscription)
            throw new ArgumentException("Instance subscriptions are removed when their receiver is disposed.", nameof(source));
        ValidateSource(source);
        cancellationToken.ThrowIfCancellationRequested();

        string key = SourceKey(source);
        try
        {
            await using var connection = await Database.OpenAsync(cancellationToken).AnyContext();
            await using var command = SqlServerDatabase.Command(connection, _deleteSql);
            command.CommandTimeout = 300;
            bool deadLettersOnly = source.Kind == MessageSourceKind.DeadLetter;
            command.Parameters.Add(Text("@subscription", source.Kind == MessageSourceKind.Subscription ? key : null));
            command.Parameters.Add(Text("@source", key));
            command.Parameters.Add(Text("@dead_letters", deadLettersOnly ? key : DeadLetterKey(key)));
            await command.ExecuteNonQueryAsync(cancellationToken).AnyContext();
        }
        catch (Exception ex) when (SqlServerDatabase.IsFailure(ex))
        {
            throw new MessageBusException($"Could not delete {source}: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Counts every message of the source: <see cref="MessageSourceStats.Queued"/> includes deliveries whose lease ran
    /// out, and <see cref="MessageSourceStats.OldestQueuedAt"/> is when the longest-waiting of them became ready (was
    /// sent, its delay or retry delay passed, or its lease ran out). Rows other transactions hold locked at that moment
    /// are not counted, so a count never waits.
    /// </summary>
    async Task<MessageSourceStats?> IMessageTransport.GetStatsAsync(MessageSource source, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ThrowIfDisposed();
        if (source.Kind == MessageSourceKind.DeadLetter)
            throw new ArgumentException("Dead-letter queues are counted as the DeadLettered count of the source they belong to.", nameof(source));
        ValidateSource(source);
        cancellationToken.ThrowIfCancellationRequested();

        if (source.Kind == MessageSourceKind.InstanceSubscription)
        {
            var receiver = _receivers.Keys.FirstOrDefault(r => r.Source == source);
            if (receiver is null)
                return null;

            return await CountAsync(source, receiver.SourceKey, null, cancellationToken).AnyContext();
        }

        string key = SourceKey(source);
        return await CountAsync(source, key, DeadLetterKey(key), cancellationToken).AnyContext();
    }

    private async Task<MessageSourceStats> CountAsync(MessageSource source, string key, string? deadLetters, CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await Database.OpenAsync(cancellationToken).AnyContext();
            await using var command = SqlServerDatabase.Command(connection, _statsSql);
            command.Parameters.Add(Text("@source", key));
            command.Parameters.Add(Text("@dead_letters", deadLetters ?? String.Empty));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).AnyContext();
            await reader.ReadAsync(cancellationToken).AnyContext();
            return new MessageSourceStats
            {
                Source = source,
                Queued = reader.GetInt64(0),
                Delayed = reader.GetInt64(1),
                InFlight = reader.GetInt64(2),
                OldestQueuedAt = reader.IsDBNull(3) ? null : new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(3), DateTimeKind.Utc)),
                DeadLettered = deadLetters is null ? null : reader.GetInt64(4)
            };
        }
        catch (Exception ex) when (SqlServerDatabase.IsFailure(ex))
        {
            throw new MessageBusException($"Could not count {source}: {ex.Message}", ex);
        }
    }

    /// <summary>Closes every receiver, releasing its unsettled messages, and stops removing lapsed instance subscriptions.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
            return;

        await _disposing.CancelAsync().AnyContext();
        RowWatcher? watcher;
        lock (_watcherLock)
            watcher = _watcher;
        if (watcher is not null)
            await watcher.DisposeAsync().AnyContext();

        foreach (var receiver in _receivers.Keys)
            await receiver.DisposeAsync().AnyContext();

        if (_pruning is { } pruning)
            await pruning.ContinueWith(static _ => { }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default).AnyContext();

        _disposing.Dispose();
    }

    internal bool IsDisposed => Volatile.Read(ref _disposed) == 1;

    /// <summary>
    /// Forgets a disposed receiver. An instance subscription's source key is its receiver's alone, so its pulse and wait count go too;
    /// other sources keep theirs for the next receiver.
    /// </summary>
    internal void Remove(SqlServerMessageReceiver receiver)
    {
        _receivers.TryRemove(receiver, out _);
        if (receiver.Source.Kind == MessageSourceKind.InstanceSubscription)
        {
            _pulses.TryRemove(receiver.SourceKey, out _);
            _waiting.TryRemove(receiver.SourceKey, out _);
        }
    }

    internal int PulseCount => _pulses.Count;

    internal int WaitingSourceCount => _waiting.Count;

    /// <summary>
    /// With <see cref="SqlServerMessageTransportOptions.WatchForNewMessages"/>, starts the one query that notices messages
    /// other processes send to the sources this process's receivers wait on, once per transport.
    /// </summary>
    private void StartWatching()
    {
        if (!Options.WatchForNewMessages || _watcher is not null)
            return;

        lock (_watcherLock)
        {
            if (_watcher is not null || IsDisposed)
                return;

            _watcher = new RowWatcher(Database, Messages, "source", "r.due_at <= SYSUTCDATETIME() AND r.lease_token IS NULL", () => GetWaitingSources(), hits =>
            {
                foreach (string sourceKey in hits)
                    Wake(sourceKey);
            }, "messages", Logger);
            _watcher.Start();
        }
    }

    private IReadOnlyCollection<string> GetWaitingSources()
    {
        if (_waiting.IsEmpty)
            return [];

        var sources = new List<string>(_waiting.Count);
        foreach (var (sourceKey, waiting) in _waiting)
        {
            if (waiting > 0)
                sources.Add(sourceKey);
        }

        return sources;
    }

    /// <summary>A receive of <paramref name="sourceKey"/> found nothing and waits to be woken; end it with <see cref="EndWait"/>.</summary>
    internal void BeginWait(string sourceKey)
    {
        if (_watcher is not { } watcher)
            return;

        if (_waiting.AddOrUpdate(sourceKey, 1, static (_, count) => count + 1) == 1)
            watcher.Changed();
    }

    internal void EndWait(string sourceKey)
    {
        if (_watcher is null)
            return;

        _waiting.AddOrUpdate(sourceKey, 0, static (_, count) => Math.Max(count - 1, 0));
    }

    internal Pulse GetPulse(string sourceKey) => _pulses.GetOrAdd(sourceKey, _ => new Pulse());

    internal void Wake(string sourceKey)
    {
        if (_pulses.TryGetValue(sourceKey, out var pulse))
            pulse.Set();
    }

    private void WakeTopic(string topic)
    {
        foreach (var receiver in _receivers.Keys)
        {
            if (receiver.Source.Topic == topic && receiver.Source.Kind is MessageSourceKind.Subscription or MessageSourceKind.InstanceSubscription)
                Wake(receiver.SourceKey);
        }
    }

    private async Task CreateSubscriptionAsync(MessageSource subscription, CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await Database.OpenAsync(cancellationToken).AnyContext();
            await SqlServerDatabase.RetryOnDeadlockAsync(async () =>
            {
                await using var command = SqlServerDatabase.Command(connection, "SET NOCOUNT ON;\n" + _createSubscriptionSql);
                command.Parameters.Add(Text("@source", SourceKey(subscription)));
                command.Parameters.Add(Text("@topic", subscription.Topic));
                command.Parameters.Add(Text("@name", subscription.Name));
                await command.ExecuteNonQueryAsync(CancellationToken.None).AnyContext();
                return true;
            }).AnyContext();
        }
        catch (Exception ex) when (SqlServerDatabase.IsFailure(ex))
        {
            throw new MessageBusException($"Could not create {subscription}: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Starts a background loop, once per transport, that forgets expired deduplication ids and removes instance
    /// subscriptions whose process stopped heartbeating, with their messages.
    /// </summary>
    private void StartPruning()
    {
        if (_pruning is not null)
            return;

        lock (_pruneLock)
            _pruning ??= SqlServerDatabase.RunDetached(PruneLoopAsync);
    }

    private async Task PruneLoopAsync()
    {
        var token = _disposing.Token;
        using var timer = new PeriodicTimer(PruneInterval);
        do
        {
            try
            {
                await using var connection = await Database.OpenAsync(token).AnyContext();
                await using var command = SqlServerDatabase.Command(connection, _pruneSql);
                command.CommandTimeout = 300;
                await command.ExecuteNonQueryAsync(token).AnyContext();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Could not remove lapsed instance subscriptions and expired deduplication ids: {Message}", ex.Message);
            }
        }
        while (await WaitAsync(timer, token).AnyContext());

        static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken token)
        {
            try
            {
                return await timer.WaitForNextTickAsync(token).AnyContext();
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }
    }

    private static void AddMessage(SqlParameterCollection parameters, int row, OutgoingMessage message, DateTimeOffset now)
    {
        string suffix = row.ToString(System.Globalization.CultureInfo.InvariantCulture);
        parameters.Add(new SqlParameter("@i" + suffix, SqlDbType.NVarChar, OutgoingMessage.MaxIdLength) { Value = message.MessageId });
        parameters.Add(new SqlParameter("@b" + suffix, SqlDbType.VarBinary, -1) { Value = ToArray(message.Body) });
        parameters.Add(new SqlParameter("@h" + suffix, SqlDbType.NVarChar, -1) { Value = (object?)HeaderJson.Write(message.Headers) ?? DBNull.Value });
        parameters.Add(new SqlParameter("@g" + suffix, SqlDbType.NVarChar, OutgoingMessage.MaxIdLength) { Value = (object?)message.GroupKey ?? DBNull.Value });
        parameters.Add(new SqlParameter("@u" + suffix, SqlDbType.NVarChar, OutgoingMessage.MaxIdLength) { Value = (object?)message.DeduplicationId ?? DBNull.Value });
        parameters.Add(new SqlParameter("@d" + suffix, SqlDbType.BigInt)
        {
            Value = message.DeliverAt is { } deliverAt && deliverAt > now ? Jobs.Store.SqlServerJobStore.ToMicroseconds(deliverAt - now) : DBNull.Value
        });
    }

    /// <summary>
    /// The statement that sends <paramref name="count"/> messages, each as parameters @iN, @bN, @hN, @gN, @uN and @dN (id,
    /// body, headers, group key, deduplication id, delay): one INSERT without deduplication ids, and otherwise a
    /// transaction that remembers the ids first and sends only the messages whose id is new.
    /// </summary>
    private string CreateSendSql(MessageDestinationKind kind, int count, bool deduplicate)
    {
        var rows = new System.Text.StringBuilder(count * 48);
        for (int i = 0; i < count; i++)
            rows.Append(i == 0 ? "" : ", ").Append(System.Globalization.CultureInfo.InvariantCulture, $"({i}, @i{i}, @b{i}, @h{i}, @g{i}, @u{i}, @d{i})");

        string due = $"CASE WHEN m.delay_us IS NULL THEN @now ELSE {Jobs.Store.SqlServerJobStore.AddMicroseconds("@now", "m.delay_us")} END";
        const string Columns = "source, message_id, body, headers, group_key, enqueued_at, due_at, delivery_count";
        string values = $"m.message_id, m.body, m.headers, m.group_key, @now, {due}, 0";
        string messages = deduplicate ? "@messages m" : $"(VALUES {rows}) m (ordinal, message_id, body, headers, group_key, deduplication_id, delay_us)";
        string accepted = deduplicate ? "m.ordinal IN (SELECT ordinal FROM @accepted)" : "1 = 1";
        string insert = kind == MessageDestinationKind.Topic
            ? $"""
                INSERT INTO {Messages} ({Columns})
                SELECT s.source, {values}
                FROM {Subscriptions} s WITH (INDEX([IX_message_subscriptions_topic])) CROSS JOIN {messages}
                WHERE s.topic = @topic AND (s.expires_at IS NULL OR s.expires_at > @now) AND {accepted}
                ORDER BY m.ordinal, s.source;
                """
            : $"""
                INSERT INTO {Messages} ({Columns})
                SELECT @source, {values} FROM {messages} WHERE {accepted}
                ORDER BY m.ordinal;
                """;
        if (!deduplicate && kind != MessageDestinationKind.Subscription)
        {
            return $"""
                SET NOCOUNT ON; SET XACT_ABORT ON;
                DECLARE @now datetime2(7) = SYSUTCDATETIME();
                {insert}
                """;
        }

        string subscribe = kind == MessageDestinationKind.Subscription ? _createSubscriptionSql : "";
        string dedupe = deduplicate ? $"""
            INSERT INTO @accepted (ordinal) SELECT ordinal FROM @messages WHERE deduplication_id IS NULL;
            DELETE d FROM @messages m JOIN {_deduplication} d WITH (FORCESEEK ([PK_message_deduplication] (destination, deduplication_id))) ON d.destination = @destination AND d.deduplication_id = m.deduplication_id
            WHERE d.expires_at <= @now;
            WHILE 1 = 1
            BEGIN
                BEGIN TRY
                    INSERT INTO {_deduplication} (destination, deduplication_id, expires_at)
                    OUTPUT inserted.deduplication_id INTO @remembered
                    SELECT @destination, m.deduplication_id, {Jobs.Store.SqlServerJobStore.AddMicroseconds("@now", "@window_us")}
                    FROM (SELECT DISTINCT deduplication_id FROM @messages WHERE deduplication_id IS NOT NULL) m
                    WHERE NOT EXISTS (SELECT 1 FROM {_deduplication} d WITH (FORCESEEK ([PK_message_deduplication] (destination, deduplication_id))) WHERE d.destination = @destination AND d.deduplication_id = m.deduplication_id);
                    BREAK;
                END TRY
                BEGIN CATCH
                    -- Another send remembered one of the ids since the check: look again.
                    SET @attempt += 1;
                    IF ERROR_NUMBER() NOT IN (2601, 2627) OR XACT_STATE() = -1 OR @attempt >= 5 THROW;
                    DELETE FROM @remembered;
                END CATCH
            END
            INSERT INTO @accepted (ordinal)
            SELECT MIN(m.ordinal) FROM @messages m JOIN @remembered r ON r.deduplication_id = m.deduplication_id GROUP BY m.deduplication_id;
            """ : "";
        string variables = deduplicate ? $"""
            DECLARE @messages TABLE (ordinal int PRIMARY KEY, message_id nvarchar({OutgoingMessage.MaxIdLength}), body varbinary(max), headers nvarchar(max),
                group_key nvarchar({OutgoingMessage.MaxIdLength}), deduplication_id nvarchar({OutgoingMessage.MaxIdLength}) {SqlServerDatabase.Ordinal}, delay_us bigint);
            DECLARE @accepted TABLE (ordinal int PRIMARY KEY);
            DECLARE @remembered TABLE (deduplication_id nvarchar({OutgoingMessage.MaxIdLength}) {SqlServerDatabase.Ordinal} PRIMARY KEY);
            DECLARE @attempt int = 0;
            INSERT INTO @messages VALUES {rows};
            """ : "";

        // XACT_ABORT off, so a duplicate key caught above leaves a caller's transaction usable; any other error rolls back
        // the send's own transaction, or the caller's, which it joined.
        return $"""
            SET NOCOUNT ON; SET XACT_ABORT OFF;
            DECLARE @now datetime2(7) = SYSUTCDATETIME();
            DECLARE @own bit = CASE WHEN @@TRANCOUNT = 0 THEN 1 ELSE 0 END;
            {variables}
            BEGIN TRY
                IF @own = 1 BEGIN TRAN;
                {subscribe}
                {dedupe}
                {insert}
                IF @own = 1 COMMIT;
            END TRY
            BEGIN CATCH
                IF XACT_STATE() <> 0 ROLLBACK;
                THROW;
            END CATCH
            """;
    }

    private static byte[] ToArray(ReadOnlyMemory<byte> body)
    {
        return MemoryMarshal.TryGetArray(body, out var segment) && segment.Offset == 0 && segment.Count == segment.Array!.Length ? segment.Array : body.ToArray();
    }

    internal static SqlParameter Text(string name, string? value) => new(name, SqlDbType.NVarChar, 450) { Value = (object?)value ?? DBNull.Value };

    /// <summary>The <c>source</c> column of a queue, durable subscription or dead-letter queue.</summary>
    internal static string SourceKey(MessageSource source) => source.Kind switch
    {
        MessageSourceKind.Queue => "q:" + source.Name,
        MessageSourceKind.Subscription => $"s:{source.Topic}/{source.Name}",
        MessageSourceKind.DeadLetter => DeadLetterKey(SourceKey(source.DeadLetterOf!)),
        _ => throw new ArgumentException($"{source.Kind} sources have a key of their own receiver.", nameof(source))
    };

    internal static string DeadLetterKey(string sourceKey) => "d:" + sourceKey;

    private static string InstanceKey(string topic, string name) => $"i:{topic}/{name}";

    private static void ValidateSource(MessageSource source)
    {
        var root = source.Kind == MessageSourceKind.DeadLetter ? source.DeadLetterOf! : source;
        ValidateName(root.Name);
        if (root.Topic is not null)
            ValidateName(root.Topic);
    }

    private static void ValidateName(string name)
    {
        if (name.Length > MaxNameLength)
            throw new ArgumentException($"\"{name[..20]}...\" is {name.Length} characters long; the SQL Server transport allows names of at most {MaxNameLength}.", nameof(name));
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(IsDisposed, this);
}
