using System;
using Foundatio.Jobs;
using Foundatio.Jobs.Store;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers <see cref="SqlServerJobStore"/> as the store for Foundatio jobs.</summary>
public static class SqlServerJobsBuilderExtensions
{
    /// <summary>
    /// Stores jobs in the SQL Server database <paramref name="connectionString"/> names, so every instance shares them.
    /// The tables are created on first use unless <see cref="SqlServerJobStoreOptions.CreateSchema"/> is false.
    /// </summary>
    /// <param name="builder">The jobs builder.</param>
    /// <param name="connectionString">The SqlClient connection string, for example "Server=.;Database=app;Integrated Security=true;TrustServerCertificate=true".</param>
    /// <param name="options">The store's options; <paramref name="connectionString"/> replaces their connection string.</param>
    public static FoundatioJobsBuilder UseSqlServer(this FoundatioJobsBuilder builder, string connectionString, SqlServerJobStoreOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        return builder.UseStore(_ => new SqlServerJobStore(connectionString, options));
    }

    /// <summary>
    /// Stores jobs in the SQL Server database <see cref="SqlServerJobStoreOptions.ConnectionString"/> names; see
    /// <see cref="UseSqlServer(FoundatioJobsBuilder, string, SqlServerJobStoreOptions?)"/>.
    /// </summary>
    /// <param name="builder">The jobs builder.</param>
    /// <param name="options">The store's options, with its connection string.</param>
    /// <exception cref="ArgumentException"><paramref name="options"/> has no connection string.</exception>
    public static FoundatioJobsBuilder UseSqlServer(this FoundatioJobsBuilder builder, SqlServerJobStoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(options);
        if (String.IsNullOrWhiteSpace(options.ConnectionString))
            throw new ArgumentException("Set ConnectionString in the options, or pass the connection string to UseSqlServer(connectionString, options).", nameof(options));

        return builder.UseStore(_ => new SqlServerJobStore(options.ConnectionString, options));
    }

    /// <summary>
    /// Stores jobs in SQL Server, with options built from the service provider when the store is created, for example
    /// <c>sp =&gt; new SqlServerJobStoreOptions { ConnectionString = sp.GetRequiredService&lt;IConfiguration&gt;().GetConnectionString("App") }</c>.
    /// </summary>
    /// <param name="builder">The jobs builder.</param>
    /// <param name="options">Builds the store's options, with its connection string.</param>
    /// <exception cref="InvalidOperationException"><paramref name="options"/> returns null, or options without a connection string, when the store is created.</exception>
    public static FoundatioJobsBuilder UseSqlServer(this FoundatioJobsBuilder builder, Func<IServiceProvider, SqlServerJobStoreOptions> options)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(options);
        return builder.UseStore(sp =>
        {
            var created = options(sp) ?? throw new InvalidOperationException("The options factory passed to UseSqlServer returned null.");
            return new SqlServerJobStore(RequireConnectionString(created.ConnectionString), created);
        });
    }

    internal static string RequireConnectionString(string? connectionString)
    {
        if (String.IsNullOrWhiteSpace(connectionString))
            throw new InvalidOperationException("The options factory passed to UseSqlServer returned options without a ConnectionString.");

        return connectionString;
    }
}
