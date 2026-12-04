using Microsoft.Extensions.Logging;

namespace Foundatio.Jobs.Store;

/// <summary>Settings for <see cref="SqlServerJobStore"/>.</summary>
public sealed record SqlServerJobStoreOptions
{
    /// <summary>
    /// The SqlClient connection string, for <c>UseSqlServer(options)</c> and an options factory; ignored when a
    /// connection string is passed to <c>UseSqlServer</c> or the constructor.
    /// </summary>
    public string? ConnectionString { get; init; }

    /// <summary>
    /// The database schema the store's tables (<c>jobs</c> and <c>job_keys</c>) live in: letters, digits and
    /// underscores. Defaults to <c>foundatio</c>.
    /// </summary>
    public string Schema { get; init; } = "foundatio";

    /// <summary>
    /// True, the default, to create the schema and tables on first use when they don't exist, which needs permission to
    /// create them. Set it to false when your migrations create them from <see cref="SqlServerJobStore.GetSchemaScript"/>.
    /// </summary>
    public bool CreateSchema { get; init; } = true;

    /// <summary>
    /// Receives the store's logs: failed schema creations and retention sweeps. Null for no logging; <c>UseSqlServer</c>
    /// takes it from the service provider when unset.
    /// </summary>
    public ILoggerFactory? LoggerFactory { get; init; }
}
