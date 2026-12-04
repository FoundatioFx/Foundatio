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
    /// <param name="options">The store's options.</param>
    public static FoundatioJobsBuilder UseSqlServer(this FoundatioJobsBuilder builder, string connectionString, SqlServerJobStoreOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        return builder.UseStore(_ => new SqlServerJobStore(connectionString, options));
    }

    /// <summary>
    /// Stores jobs in SQL Server, with the connection string read from the service provider when the store is created,
    /// for example <c>sp =&gt; sp.GetRequiredService&lt;IConfiguration&gt;().GetConnectionString("App")!</c>.
    /// </summary>
    /// <param name="builder">The jobs builder.</param>
    /// <param name="connectionString">Returns the SqlClient connection string.</param>
    /// <param name="options">The store's options.</param>
    /// <exception cref="InvalidOperationException"><paramref name="connectionString"/> returns null or an empty string when the store is created.</exception>
    public static FoundatioJobsBuilder UseSqlServer(this FoundatioJobsBuilder builder, Func<IServiceProvider, string> connectionString, SqlServerJobStoreOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(connectionString);
        return builder.UseStore(sp => new SqlServerJobStore(Resolve(connectionString, sp), options));
    }

    internal static string Resolve(Func<IServiceProvider, string> connectionString, IServiceProvider services)
    {
        string value = connectionString(services);
        if (String.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException("The connection string factory passed to UseSqlServer returned an empty connection string.");

        return value;
    }
}
