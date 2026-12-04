using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Foundatio;

/// <summary>The app's <see cref="IOutgoingMiddleware"/>, shared by the messaging and jobs builders so either registers it for both.</summary>
internal sealed class OutgoingMiddlewareRegistrations
{
    private readonly HashSet<Type> _types = [];

    /// <summary>Resolve each middleware from the caller's scope, outermost first.</summary>
    public List<Func<IServiceProvider, IOutgoingMiddleware>> Middleware { get; } = [];

    /// <summary>Adds <typeparamref name="TMiddleware"/> unless it was added already, through either builder.</summary>
    public void Add<TMiddleware>(IServiceCollection services) where TMiddleware : class, IOutgoingMiddleware
    {
        if (!_types.Add(typeof(TMiddleware)))
            return;

        services.TryAddScoped<TMiddleware>();
        Middleware.Add(static services => ActivatorUtilities.GetServiceOrCreateInstance<TMiddleware>(services));
    }

    public void Add(Func<OutgoingContext, Func<Task>, CancellationToken, Task> middleware)
    {
        var instance = new DelegateOutgoingMiddleware(middleware);
        Middleware.Add(_ => instance);
    }

    /// <summary>The registrations of <paramref name="services"/>, added with the <see cref="OutgoingPipeline"/> on first use.</summary>
    public static OutgoingMiddlewareRegistrations GetOrAdd(IServiceCollection services)
    {
        if (services.FirstOrDefault(d => d.ServiceType == typeof(OutgoingMiddlewareRegistrations))?.ImplementationInstance is OutgoingMiddlewareRegistrations registrations)
            return registrations;

        registrations = new OutgoingMiddlewareRegistrations();
        services.AddSingleton(registrations);
        services.TryAddSingleton(sp => new OutgoingPipeline(registrations.Middleware, sp, sp.GetRequiredService<IServiceScopeFactory>()));
        return registrations;
    }

    private sealed class DelegateOutgoingMiddleware(Func<OutgoingContext, Func<Task>, CancellationToken, Task> middleware) : IOutgoingMiddleware
    {
        public Task InvokeAsync(OutgoingContext context, Func<Task> next, CancellationToken cancellationToken) => middleware(context, next, cancellationToken);
    }
}
