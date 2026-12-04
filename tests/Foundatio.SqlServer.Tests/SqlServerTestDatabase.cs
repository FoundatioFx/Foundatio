using System;
using System.Collections.Concurrent;
using System.Threading.Tasks;
using Foundatio.Tests.Utility;
using Microsoft.Data.SqlClient;

namespace Foundatio.SqlServer.Tests;

/// <summary>
/// The database the tests use, from <c>ConnectionStrings:SqlServerConnectionString</c> (appsettings.json, or the
/// <c>ConnectionStrings__SqlServerConnectionString</c> environment variable). It is created on first use, waiting up to a
/// minute for a server that is still starting, as one started by <c>docker compose up</c> may be.
/// </summary>
internal static class SqlServerTestDatabase
{
    private static readonly ConcurrentDictionary<string, Lazy<Task<string>>> _databases = new(StringComparer.Ordinal);

    /// <summary>The configured connection string, or null when none is configured.</summary>
    public static string? ConfiguredConnectionString => Configuration.GetConnectionString("SqlServerConnectionString");

    /// <summary>
    /// The connection string of the configured database, or of a sibling named with <paramref name="suffix"/>, created
    /// when missing; with <paramref name="snapshot"/>, with READ_COMMITTED_SNAPSHOT on, as Azure SQL has by default.
    /// </summary>
    public static Task<string> GetAsync(string suffix = "", bool snapshot = false)
    {
        string configured = ConfiguredConnectionString ?? throw new InvalidOperationException("ConnectionStrings:SqlServerConnectionString is not configured.");
        return _databases.GetOrAdd(suffix + (snapshot ? ":snapshot" : ""), _ => new Lazy<Task<string>>(() => CreateAsync(configured, suffix, snapshot))).Value;
    }

    private static async Task<string> CreateAsync(string configured, string suffix, bool snapshot)
    {
        var builder = new SqlConnectionStringBuilder(configured);
        string database = (String.IsNullOrEmpty(builder.InitialCatalog) ? "foundatio_tests" : builder.InitialCatalog) + suffix;
        builder.InitialCatalog = database;
        var master = new SqlConnectionStringBuilder(builder.ConnectionString) { InitialCatalog = "master" };

        var started = DateTime.UtcNow;
        while (true)
        {
            try
            {
                await using var connection = new SqlConnection(master.ConnectionString);
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = $"""
                    IF DB_ID(@name) IS NULL EXEC(N'CREATE DATABASE [{database}]');
                    IF @snapshot = 1 AND NOT EXISTS (SELECT 1 FROM sys.databases WHERE name = @name AND is_read_committed_snapshot_on = 1)
                        EXEC(N'ALTER DATABASE [{database}] SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE');
                    """;
                command.Parameters.AddWithValue("@name", database);
                command.Parameters.AddWithValue("@snapshot", snapshot);
                await command.ExecuteNonQueryAsync();
                return builder.ConnectionString;
            }
            catch (SqlException) when (DateTime.UtcNow - started < TimeSpan.FromMinutes(1))
            {
                await Task.Delay(TimeSpan.FromSeconds(2));
            }
        }
    }
}
