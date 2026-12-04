using System;
using Microsoft.Extensions.Logging;

namespace Foundatio.Lock;

/// <summary>Settings for <see cref="SqlServerLockProvider"/>.</summary>
public sealed record SqlServerLockProviderOptions
{
    /// <summary>The database schema the <c>locks</c> table lives in: letters, digits and underscores. Defaults to <c>foundatio</c>.</summary>
    public string Schema { get; init; } = "foundatio";

    /// <summary>
    /// True, the default, to create the schema and table on first use when they don't exist. Set it to false when your
    /// migrations create them from <see cref="SqlServerLockProvider.GetSchemaScript"/>.
    /// </summary>
    public bool CreateSchema { get; init; } = true;

    /// <summary>Where the provider logs; nothing is logged when null.</summary>
    public ILoggerFactory? LoggerFactory { get; init; }

    /// <summary>
    /// The clock <see cref="ILock.AcquiredTimeUtc"/> comes from. Expiry is always timed by the database's clock. Defaults to <see cref="TimeProvider.System"/>.
    /// </summary>
    public TimeProvider? TimeProvider { get; init; }
}
