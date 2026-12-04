using System;
using Foundatio.Messaging;
using Foundatio.Messaging.Transport;
using Microsoft.Extensions.Logging;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers <see cref="SqlServerMessageTransport"/> as the transport for Foundatio messaging.</summary>
public static class SqlServerMessagingBuilderExtensions
{
    /// <summary>
    /// Uses the SQL Server database <paramref name="connectionString"/> names as the message transport. The tables are
    /// created on first use unless <see cref="SqlServerMessageTransportOptions.CreateSchema"/> is false.
    /// </summary>
    /// <param name="builder">The messaging builder, or the builder <c>ForTopics</c> passes.</param>
    /// <param name="connectionString">The SqlClient connection string.</param>
    /// <param name="options">
    /// The transport's options; <paramref name="connectionString"/> replaces their connection string. A
    /// <see cref="SqlServerMessageTransportOptions.LoggerFactory"/> or <see cref="SqlServerMessageTransportOptions.TimeProvider"/>
    /// left unset is taken from the service provider: the clock is <see cref="MessagingOptions.TimeProvider"/> when that is set.
    /// </param>
    public static TBuilder UseSqlServer<TBuilder>(this TBuilder builder, string connectionString, SqlServerMessageTransportOptions? options = null) where TBuilder : IMessagingTransportBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        builder.UseTransport(sp => Create(sp, connectionString, options ?? new SqlServerMessageTransportOptions()));
        return builder;
    }

    /// <summary>
    /// Uses the SQL Server database <see cref="SqlServerMessageTransportOptions.ConnectionString"/> names as the
    /// message transport; see <see cref="UseSqlServer{TBuilder}(TBuilder, string, SqlServerMessageTransportOptions?)"/>.
    /// </summary>
    /// <param name="builder">The messaging builder, or the builder <c>ForTopics</c> passes.</param>
    /// <param name="options">The transport's options, with its connection string, completed from the service provider as for the other overloads.</param>
    /// <exception cref="ArgumentException"><paramref name="options"/> has no connection string.</exception>
    public static TBuilder UseSqlServer<TBuilder>(this TBuilder builder, SqlServerMessageTransportOptions options) where TBuilder : IMessagingTransportBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(options);
        if (String.IsNullOrWhiteSpace(options.ConnectionString))
            throw new ArgumentException("Set ConnectionString in the options, or pass the connection string to UseSqlServer(connectionString, options).", nameof(options));

        builder.UseTransport(sp => Create(sp, options.ConnectionString, options));
        return builder;
    }

    /// <summary>
    /// Uses SQL Server as the message transport, with options built from the service provider when the transport is
    /// created, for example <c>sp =&gt; new SqlServerMessageTransportOptions { ConnectionString = sp.GetRequiredService&lt;IConfiguration&gt;().GetConnectionString("App") }</c>.
    /// </summary>
    /// <param name="builder">The messaging builder, or the builder <c>ForTopics</c> passes.</param>
    /// <param name="options">Builds the transport's options, with its connection string, completed from the service provider as for the other overloads.</param>
    /// <exception cref="InvalidOperationException"><paramref name="options"/> returns null, or options without a connection string, when the transport is created.</exception>
    public static TBuilder UseSqlServer<TBuilder>(this TBuilder builder, Func<IServiceProvider, SqlServerMessageTransportOptions> options) where TBuilder : IMessagingTransportBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(options);
        builder.UseTransport(sp =>
        {
            var created = options(sp) ?? throw new InvalidOperationException("The options factory passed to UseSqlServer returned null.");
            return Create(sp, SqlServerJobsBuilderExtensions.RequireConnectionString(created.ConnectionString), created);
        });
        return builder;
    }

    private static SqlServerMessageTransport Create(IServiceProvider services, string connectionString, SqlServerMessageTransportOptions options)
    {
        return new SqlServerMessageTransport(connectionString, options with
        {
            LoggerFactory = options.LoggerFactory ?? services.GetService<ILoggerFactory>(),
            TimeProvider = options.TimeProvider ?? MessagingOptions.ResolveTimeProvider(services)
        });
    }
}
