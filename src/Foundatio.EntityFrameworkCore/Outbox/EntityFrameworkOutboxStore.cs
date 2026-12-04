using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Transactions;
using Foundatio.Messaging.Outbox;
using Foundatio.Messaging.Transport;
using Foundatio.Utility;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Foundatio.EntityFrameworkCore;

/// <summary>
/// The outbox table of <typeparamref name="TContext"/>, claimed with raw SQL for its database: a context from a new DI
/// scope per call provides the connection, and EF Core maps the table, so the application's migrations own it.
/// </summary>
internal sealed class EntityFrameworkOutboxStore<TContext> : IOutboxStore where TContext : DbContext
{
    private static readonly IReadOnlyDictionary<string, string> NoHeaders = new Dictionary<string, string>();

    private readonly IServiceScopeFactory _scopes;
    private OutboxSql? _sql;

    public EntityFrameworkOutboxStore(IServiceScopeFactory scopes)
    {
        _scopes = scopes;
    }

    /// <summary>Checks the context's provider and model without opening a connection, so the host fails at start instead of at the first claim.</summary>
    public void Validate()
    {
        using var scope = _scopes.CreateScope();
        GetSql(scope.ServiceProvider.GetRequiredService<TContext>());
    }

    public Task<IReadOnlyList<StagedMessage>> ClaimAsync(int maxCount, TimeSpan lease, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        return ExecuteAsync<IReadOnlyList<StagedMessage>>(async (sql, command, token) =>
        {
            command.CommandText = sql.Claim;
            AddParameter(command, "@max", maxCount);
            AddParameter(command, "@lease", sql.FormatDuration(lease));
            var claimed = new List<StagedMessage>(maxCount);
            await using var reader = await command.ExecuteReaderAsync(token).AnyContext();
            while (await reader.ReadAsync(token).AnyContext())
                claimed.Add(Read(reader));

            return claimed;
        }, cancellationToken);
    }

    public Task CompleteAsync(IReadOnlyCollection<string> ids, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count == 0)
            return Task.CompletedTask;

        return ExecuteAsync(async (sql, command, token) =>
        {
            var text = new StringBuilder(sql.CompletePrefix);
            int index = 0;
            foreach (string id in ids)
            {
                string name = "@id" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
                text.Append(index++ == 0 ? name : ", " + name);
                AddParameter(command, name, id);
            }

            command.CommandText = text.Append(");").ToString();
            return await command.ExecuteNonQueryAsync(token).AnyContext();
        }, cancellationToken);
    }

    public Task RetryAsync(string id, TimeSpan delay, string error, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        return ExecuteAsync(async (sql, command, token) =>
        {
            command.CommandText = sql.Retry;
            AddParameter(command, "@delay", sql.FormatDuration(delay));
            AddParameter(command, "@error", error);
            AddParameter(command, "@id", id);
            return await command.ExecuteNonQueryAsync(token).AnyContext();
        }, cancellationToken);
    }

    public Task ParkAsync(string id, string error, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        return ExecuteAsync(async (sql, command, token) =>
        {
            command.CommandText = sql.Park;
            AddParameter(command, "@error", error);
            AddParameter(command, "@id", id);
            return await command.ExecuteNonQueryAsync(token).AnyContext();
        }, cancellationToken);
    }

    public Task<OutboxStats> GetStatsAsync(CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(async (sql, command, token) =>
        {
            command.CommandText = sql.Stats;
            await using var reader = await command.ExecuteReaderAsync(token).AnyContext();
            if (!await reader.ReadAsync(token).AnyContext())
                return new OutboxStats();

            return new OutboxStats
            {
                Pending = Convert.ToInt64(reader.GetValue(0), System.Globalization.CultureInfo.InvariantCulture),
                Parked = Convert.ToInt64(reader.GetValue(1), System.Globalization.CultureInfo.InvariantCulture),
                OldestPendingAt = reader.IsDBNull(2) ? null : ToUtc(reader.GetDateTime(2))
            };
        }, cancellationToken);
    }

    private async Task<T> ExecuteAsync<T>(Func<OutboxSql, DbCommand, CancellationToken, Task<T>> run, CancellationToken cancellationToken)
    {
        // The outbox's statements are never part of the caller's ambient transaction, such as a test's TransactionScope around WaitForIdleAsync.
        using var suppress = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TContext>();
        var sql = GetSql(db);
        await db.Database.OpenConnectionAsync(cancellationToken).AnyContext();
        try
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            if (db.Database.GetCommandTimeout() is { } timeout)
                command.CommandTimeout = timeout;

            return await run(sql, command, cancellationToken).AnyContext();
        }
        finally
        {
            await db.Database.CloseConnectionAsync().AnyContext();
        }
    }

    private OutboxSql GetSql(TContext db) => _sql ??= OutboxSql.Create(db);

    private static void AddParameter(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    private static StagedMessage Read(DbDataReader reader)
    {
        string headers = reader.GetString(4);
        return new StagedMessage
        {
            Id = reader.GetString(0),
            Destination = ParseDestination(reader.GetString(1)),
            MessageType = reader.GetString(2),
            Body = (byte[])reader.GetValue(3),
            Headers = headers.Length > 2 ? JsonSerializer.Deserialize<Dictionary<string, string>>(headers) ?? NoHeaders : NoHeaders,
            DeliverAt = reader.IsDBNull(5) ? null : ToUtc(reader.GetDateTime(5)),
            ExpiresAt = reader.IsDBNull(6) ? null : ToUtc(reader.GetDateTime(6)),
            GroupKey = reader.IsDBNull(7) ? null : reader.GetString(7),
            DeduplicationId = reader.IsDBNull(8) ? null : reader.GetString(8),
            CreatedAt = ToUtc(reader.GetDateTime(9)),
            Attempts = Convert.ToInt32(reader.GetValue(10), System.Globalization.CultureInfo.InvariantCulture)
        };
    }

    /// <summary>Parses <see cref="MessageDestination.ToString"/> of a queue or topic.</summary>
    internal static MessageDestination ParseDestination(string value)
    {
        int separator = value.IndexOf(':');
        string kind = separator > 0 ? value[..separator] : String.Empty;
        string name = value[(separator + 1)..];
        return kind switch
        {
            "queue" => MessageDestination.Queue(name),
            "topic" => MessageDestination.Topic(name),
            _ => throw new FormatException($"Outbox destination \"{value}\" is not queue:name or topic:name.")
        };
    }

    private static DateTimeOffset ToUtc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));
}
