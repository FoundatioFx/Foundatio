using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks;
using StackExchange.Redis;

namespace Foundatio.Redis.Tests.Jobs;

/// <summary>
/// Wraps a connection so its servers report <c>maxmemory-policy</c> and <c>maxmemory</c> as given, without changing
/// the shared Redis. Without an inner connection, it is a connected one-server connection that only answers that.
/// </summary>
public static class EvictionPolicyConnection
{
    public static readonly EndPoint Server = new DnsEndPoint("redis-under-test", 6379);

    public static IConnectionMultiplexer Create(string policy, string maxMemory, IConnectionMultiplexer? inner = null)
    {
        var server = DispatchProxy.Create<IServer, ServerProxy>();
        ((ServerProxy)(object)server).Memory =
        [
            new KeyValuePair<string, string>("maxmemory", maxMemory),
            new KeyValuePair<string, string>("maxmemory_policy", policy)
        ];

        var connection = DispatchProxy.Create<IConnectionMultiplexer, ConnectionProxy>();
        ((ConnectionProxy)(object)connection).Initialize(inner, server);
        return connection;
    }

    public class ConnectionProxy : DispatchProxy
    {
        private IConnectionMultiplexer? _inner;
        private IServer _server = null!;

        internal void Initialize(IConnectionMultiplexer? inner, IServer server)
        {
            _inner = inner;
            _server = server;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod!.Name)
            {
                case nameof(IConnectionMultiplexer.GetServers):
                    return new[] { _server };
                case "get_" + nameof(IConnectionMultiplexer.IsConnected) when _inner is null:
                    return true;
            }

            if (_inner is null)
                throw new NotSupportedException($"{targetMethod.Name} needs an inner connection.");

            try
            {
                return targetMethod.Invoke(_inner, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                ExceptionDispatchInfo.Throw(ex.InnerException);
                throw;
            }
        }
    }

    public class ServerProxy : DispatchProxy
    {
        internal KeyValuePair<string, string>[] Memory { get; set; } = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod!.Name switch
        {
            "get_" + nameof(IServer.IsConnected) => true,
            "get_" + nameof(IServer.IsReplica) => false,
            "get_" + nameof(IServer.EndPoint) => Server,
            "get_" + nameof(IServer.Version) => new Version(7, 4),
            nameof(IServer.InfoAsync) => Task.FromResult(Memory.GroupBy(_ => "Memory").ToArray()),
            _ => throw new NotSupportedException(targetMethod.Name)
        };
    }
}
