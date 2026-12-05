using System;
using Foundatio.Serializer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Foundatio;

/// <summary>
/// How messaging and jobs fill the settings they share (<c>Serializer</c>, <c>TimeProvider</c>) and their logging
/// from the service provider when their options leave them unset, so both resolve them the same way.
/// </summary>
internal static class RuntimeDefaults
{
    /// <summary><paramref name="configured"/>, the registered <see cref="ISerializer"/>, or JSON.</summary>
    public static ISerializer GetSerializer(ISerializer? configured, IServiceProvider services)
        => configured ?? services.GetService<ISerializer>() ?? DefaultSerializer.Instance;

    /// <summary><paramref name="configured"/>, the registered <see cref="TimeProvider"/>, or the system clock.</summary>
    public static TimeProvider GetTimeProvider(TimeProvider? configured, IServiceProvider services)
        => configured ?? services.GetService<TimeProvider>() ?? TimeProvider.System;

    /// <summary>The registered <see cref="ILoggerFactory"/>, or one that logs nothing.</summary>
    public static ILoggerFactory GetLoggerFactory(IServiceProvider services)
        => services.GetService<ILoggerFactory>() ?? NullLoggerFactory.Instance;
}
