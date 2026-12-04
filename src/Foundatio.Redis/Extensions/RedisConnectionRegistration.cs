using System;
using System.Collections.Concurrent;
using System.Linq;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Registers the <see cref="IConnectionMultiplexer"/> a <c>UseRedis(connectionString)</c> call connects with, once,
/// so messaging, jobs and anything else resolving it from the service provider share one connection, which the
/// service provider disposes.
/// </summary>
internal static class RedisConnectionRegistration
{
    public static void Add(IServiceCollection services, string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        if (services.LastOrDefault(d => d.ServiceType == typeof(Registered))?.ImplementationInstance is Registered registered)
        {
            if (!String.Equals(registered.ConnectionString, connectionString, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("UseRedis(connectionString) was given another connection string than an earlier UseRedis(connectionString) call, " +
                    "which registered the IConnectionMultiplexer both would use. Use one connection string, or pass each connection to UseRedis(connection).");
            }

            return;
        }

        if (services.Any(d => d.ServiceType == typeof(IConnectionMultiplexer)))
        {
            throw new InvalidOperationException("UseRedis(connectionString) registers an IConnectionMultiplexer, but one is registered already. " +
                "Call UseRedis() to use the registered one, or UseRedis(connection) to pass another.");
        }

        services.AddSingleton(new Registered(connectionString));
        services.AddSingleton<IConnectionMultiplexer>(sp => Connect(connectionString, sp.GetService<ILoggerFactory>()));
    }

    /// <summary>
    /// Registers what <see cref="Resolve"/> needs to connect with a connection string from a transport's or store's
    /// options. Call it from every <c>UseRedis</c> overload whose options may carry one.
    /// </summary>
    public static void AddConnections(IServiceCollection services) => services.TryAddSingleton<Connections>();

    /// <summary>
    /// The connection for <paramref name="connectionString"/>, made once per service provider (or the registered one,
    /// when an earlier <c>UseRedis(connectionString)</c> registered it for the same string), or the
    /// <see cref="IConnectionMultiplexer"/> registered in the service collection when it is null.
    /// </summary>
    /// <param name="services">The service provider.</param>
    /// <param name="connectionString">The options' connection string, or null.</param>
    /// <param name="builderName">"AddFoundatioMessaging" or "AddFoundatioJobs", for the error message.</param>
    public static IConnectionMultiplexer Resolve(IServiceProvider services, string? connectionString, string builderName)
    {
        if (String.IsNullOrWhiteSpace(connectionString))
        {
            return services.GetService<IConnectionMultiplexer>()
                ?? throw new InvalidOperationException($"UseRedis() inside {builderName} needs an IConnectionMultiplexer, or a ConnectionString in its options. Register one, for example "
                    + "services.AddSingleton<IConnectionMultiplexer>(ConnectionMultiplexer.Connect(\"localhost\")), or pass one, or a connection string, to UseRedis.");
        }

        if (services.GetService<Registered>() is { } registered && String.Equals(registered.ConnectionString, connectionString, StringComparison.Ordinal))
            return services.GetRequiredService<IConnectionMultiplexer>();

        return services.GetRequiredService<Connections>().Get(connectionString, services.GetService<ILoggerFactory>());
    }

    /// <summary>
    /// Connects without failing when Redis is down at startup (it reconnects in the background), unless the connection
    /// string sets <c>abortConnect</c>. The connection logs only its warnings and errors: StackExchange.Redis logs about
    /// a hundred Information lines for each connect and disconnect, including a <c>SocketClosed</c> exception for each
    /// socket on a normal shutdown. To see them, register an <see cref="IConnectionMultiplexer"/> whose
    /// <see cref="ConfigurationOptions.LoggerFactory"/> is set and call <c>UseRedis()</c>.
    /// </summary>
    private static ConnectionMultiplexer Connect(string connectionString, ILoggerFactory? loggerFactory)
    {
        var configuration = ConfigurationOptions.Parse(connectionString);
        if (!connectionString.Contains("abortConnect", StringComparison.OrdinalIgnoreCase))
            configuration.AbortOnConnectFail = false;
        if (loggerFactory is not null)
            configuration.LoggerFactory ??= new WarningLoggerFactory(loggerFactory);
        return ConnectionMultiplexer.Connect(configuration);
    }

    /// <summary>Passes on only the log entries at <see cref="LogLevel.Warning"/> and above.</summary>
    private sealed class WarningLoggerFactory(ILoggerFactory inner) : ILoggerFactory
    {
        public ILogger CreateLogger(string categoryName) => new WarningLogger(inner.CreateLogger(categoryName));

        public void AddProvider(ILoggerProvider provider) => inner.AddProvider(provider);

        public void Dispose() { }

        private sealed class WarningLogger(ILogger inner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => inner.BeginScope(state);

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning && inner.IsEnabled(logLevel);

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(logLevel))
                    inner.Log(logLevel, eventId, state, exception, formatter);
            }
        }
    }

    /// <summary>The connections made for options' connection strings, one per string, disposed with the service provider.</summary>
    private sealed class Connections : IDisposable
    {
        private readonly ConcurrentDictionary<string, Lazy<ConnectionMultiplexer>> _connections = new(StringComparer.Ordinal);

        public IConnectionMultiplexer Get(string connectionString, ILoggerFactory? loggerFactory)
            => _connections.GetOrAdd(connectionString, cs => new Lazy<ConnectionMultiplexer>(() => Connect(cs, loggerFactory))).Value;

        public void Dispose()
        {
            foreach (var connection in _connections.Values)
            {
                if (connection.IsValueCreated)
                    connection.Value.Dispose();
            }
        }
    }

    /// <summary>Marks the connection string the registered connection was made for. Never printed, as it may hold a password.</summary>
    private sealed class Registered(string connectionString)
    {
        public string ConnectionString { get; } = connectionString;
    }
}
