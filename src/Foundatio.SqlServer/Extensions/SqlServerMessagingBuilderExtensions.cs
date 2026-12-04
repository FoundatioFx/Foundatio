using System;
using Foundatio.Messaging;
using Foundatio.Messaging.Transport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers <see cref="SqlServerMessageTransport"/> as the transport for Foundatio messaging.</summary>
public static class SqlServerMessagingBuilderExtensions
{
    /// <summary>
    /// Uses the SQL Server database <paramref name="connectionString"/> names as the message transport. The tables are
    /// created on first use unless <see cref="SqlServerMessageTransportOptions.CreateSchema"/> is false.
    /// </summary>
    /// <param name="builder">The messaging builder.</param>
    /// <param name="connectionString">The SqlClient connection string.</param>
    /// <param name="options">
    /// The transport's options. A <see cref="SqlServerMessageTransportOptions.LoggerFactory"/> or
    /// <see cref="SqlServerMessageTransportOptions.TimeProvider"/> left unset is taken from the service provider: the clock is <see cref="MessagingOptions.TimeProvider"/> when that is set.
    /// </param>
    public static FoundatioMessagingBuilder UseSqlServer(this FoundatioMessagingBuilder builder, string connectionString, SqlServerMessageTransportOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        return builder.UseTransport(sp => Create(sp, connectionString, options));
    }

    /// <summary>
    /// Uses SQL Server as the message transport, with the connection string read from the service provider when the
    /// transport is created, for example <c>sp =&gt; sp.GetRequiredService&lt;IConfiguration&gt;().GetConnectionString("App")!</c>.
    /// </summary>
    /// <param name="builder">The messaging builder.</param>
    /// <param name="connectionString">Returns the SqlClient connection string.</param>
    /// <param name="options">The transport's options, completed from the service provider as for <see cref="UseSqlServer(FoundatioMessagingBuilder, string, SqlServerMessageTransportOptions?)"/>.</param>
    /// <exception cref="InvalidOperationException"><paramref name="connectionString"/> returns null or an empty string when the transport is created.</exception>
    public static FoundatioMessagingBuilder UseSqlServer(this FoundatioMessagingBuilder builder, Func<IServiceProvider, string> connectionString, SqlServerMessageTransportOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(connectionString);
        return builder.UseTransport(sp => Create(sp, SqlServerJobsBuilderExtensions.Resolve(connectionString, sp), options));
    }

    private static SqlServerMessageTransport Create(IServiceProvider services, string connectionString, SqlServerMessageTransportOptions? options)
    {
        options ??= new SqlServerMessageTransportOptions();
        return new SqlServerMessageTransport(connectionString, options with
        {
            LoggerFactory = options.LoggerFactory ?? services.GetService<ILoggerFactory>(),
            TimeProvider = options.TimeProvider ?? services.GetService<IOptions<MessagingOptions>>()?.Value.TimeProvider ?? services.GetService<TimeProvider>()
        });
    }
}
