using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;

namespace Foundatio.Jobs;

internal sealed class JobRegistration
{
    public required string Name { get; init; }
    public required Type JobType { get; init; }
    public Type? ArgumentsType { get; init; }
    /// <summary>The options runs use: <see cref="ConfiguredOptions"/>, with the test harness's retry delay if it sets one.</summary>
    public JobTypeOptions Options { get; private set; } = new();

    /// <summary>The options as registered, or as <see cref="OptionsFactory"/> returned them.</summary>
    public JobTypeOptions ConfiguredOptions { get; private set; } = new();

    /// <summary>Creates the options from the app's services when the runtime is built, for options registered with a factory.</summary>
    public Func<IServiceProvider, JobTypeOptions>? OptionsFactory { get; private init; }

    /// <summary>Whether options were given when the job was registered, rather than defaulted.</summary>
    public bool HasOptions { get; private init; }

    /// <summary>
    /// Calls <see cref="OptionsFactory"/> and validates what it returns, and applies <paramref name="retryDelay"/> to the
    /// job type's own retry policy. Runs when the runtime is built.
    /// </summary>
    public void Resolve(IServiceProvider services, TimeSpan? retryDelay)
    {
        if (OptionsFactory is not null)
        {
            var options = OptionsFactory(services) ?? throw new InvalidOperationException($"The options factory of job {Name} returned null.");
            options.Validate();
            ConfiguredOptions = options;
        }

        Options = retryDelay is { } delay && ConfiguredOptions.RetryPolicy is { } policy
            ? ConfiguredOptions with { RetryPolicy = policy with { Delay = Resilience.RetryPolicy.FixedDelay(delay) } }
            : ConfiguredOptions;
    }

    /// <summary>
    /// The job type's retry policy, or null to use <see cref="JobsOptions.DefaultRetryPolicy"/>. A
    /// <see cref="LegacyJob{TJob}"/> without one doesn't retry, as an <see cref="IJob"/> never was.
    /// </summary>
    public Resilience.RetryPolicy? RetryPolicy => Options.RetryPolicy ?? (IsLegacyJob ? Resilience.RetryPolicy.None : null);

    private bool IsLegacyJob => JobType.IsGenericType && JobType.GetGenericTypeDefinition() == typeof(LegacyJob<>);

    /// <summary>Whether this registration and <paramref name="other"/> set the same options the same way.</summary>
    public bool HasSameOptions(JobRegistration other) => OptionsFactory == other.OptionsFactory && ConfiguredOptions == other.ConfiguredOptions;

    /// <summary>Runs the job with its deserialized arguments (null for a job without arguments). Throws when the run fails.</summary>
    public required Func<IServiceProvider, object?, IJobContext, CancellationToken, Task> Invoke { get; init; }

    /// <summary>
    /// <see cref="Invoke"/> inside the app's <see cref="IJobMiddleware"/>, first registered outermost, as
    /// <see cref="UseMiddleware"/> composed it when the runtime was built; <see cref="Invoke"/> itself without middleware.
    /// </summary>
    public Func<IServiceProvider, object?, IJobContext, CancellationToken, Task> Pipeline => _pipeline ?? Invoke;

    private Func<IServiceProvider, object?, IJobContext, CancellationToken, Task>? _pipeline;

    /// <summary>
    /// Composes <see cref="Pipeline"/> from <see cref="Invoke"/> and <paramref name="middleware"/>, each resolved from
    /// the run's scope (<see cref="IHandlerContext.Services"/>). Runs when the runtime is built.
    /// </summary>
    public void UseMiddleware(IReadOnlyList<Func<IServiceProvider, IJobMiddleware>> middleware)
    {
        _pipeline = middleware.Count == 0 ? null : HandlerPipeline.Compose(Invoke, middleware, InvokeMiddleware);
    }

    private static readonly Func<IJobMiddleware, object?, IJobContext, Func<Task>, CancellationToken, Task> InvokeMiddleware =
        static (middleware, arguments, context, next, cancellationToken) => middleware.InvokeAsync(arguments, context, next, cancellationToken);

    public static IReadOnlyList<JobRegistration> For(Type jobType, JobTypeOptions options, bool hasOptions = false, Func<IServiceProvider, JobTypeOptions>? optionsFactory = null,
        JobConventions? conventions = null)
    {
        if (jobType.IsAbstract || jobType.IsInterface)
            throw new ArgumentException($"{jobType.FullName} must be a concrete class.", nameof(jobType));

        ThrowIfJobHasKeys(jobType);

        var registrations = GetArgumentsTypes(jobType)
            .Select(argumentsType => new JobRegistration
            {
                Name = JobNaming.GetName(argumentsType, conventions),
                JobType = jobType,
                ArgumentsType = argumentsType,
                Options = options,
                ConfiguredOptions = options,
                OptionsFactory = optionsFactory,
                HasOptions = hasOptions,
                Invoke = (Func<IServiceProvider, object?, IJobContext, CancellationToken, Task>)typeof(JobRegistration)
                    .GetMethod(nameof(CreateInvoker), BindingFlags.NonPublic | BindingFlags.Static)!
                    .MakeGenericMethod(jobType, argumentsType)
                    .Invoke(null, null)!
            })
            .ToList();

        // A job with arguments is named after its arguments type, so producers can enqueue it without the job class.
        bool argumentFree = typeof(IJobHandler).IsAssignableFrom(jobType);
        if (registrations.Count > 0 && !argumentFree && jobType.GetCustomAttribute<JobAttribute>(inherit: false)?.Name is { Length: > 0 } ignored)
        {
            throw new ArgumentException($"[Job(Name = \"{ignored}\")] on {jobType.FullName} has no effect: a job with arguments is named after its arguments type. "
                + $"Put the attribute on {String.Join(" and ", registrations.Select(r => r.ArgumentsType!.Name))} instead.", nameof(jobType));
        }

        foreach (var registration in registrations)
            ThrowIfJobAttributeSetsHostedProperties(registration.ArgumentsType!);

        if (argumentFree)
        {
            ThrowIfJobAttributeSetsHostedProperties(jobType);
            registrations.Add(new JobRegistration
            {
                Name = JobNaming.GetName(jobType, conventions),
                JobType = jobType,
                Options = options,
                ConfiguredOptions = options,
                OptionsFactory = optionsFactory,
                HasOptions = hasOptions,
                Invoke = (services, _, context, cancellationToken) =>
                    ((IJobHandler)ActivatorUtilities.GetServiceOrCreateInstance(services, jobType)).HandleAsync(context, cancellationToken)
            });
        }

        if (registrations.Count == 0)
        {
            string name = jobType.Name;
            throw new ArgumentException(typeof(IJob).IsAssignableFrom(jobType)
                ? $"{name} is a legacy IJob, which durable jobs do not run directly. To run it when it is enqueued or on a CRON schedule, register it with "
                    + $"AddLegacyJob<{name}>() (schedule it with AddCronJob<LegacyJob<{name}>>(...)), or implement IJobHandler. To run it continuously as a hosted "
                    + $"service, register it with services.AddJob<{name}>() from Foundatio.Extensions.Hosting instead."
                : $"{jobType.FullName} does not implement IJobHandler or IJobHandler<TArgs>.", nameof(jobType));
        }

        return registrations;
    }

    /// <summary>
    /// Throws when <paramref name="type"/>'s <see cref="JobAttribute"/> sets what only hosted jobs read, so a job ported
    /// from a hosted interval job doesn't silently stop running. Not for the legacy job a <see cref="LegacyJob{TJob}"/>
    /// runs: the same class may still run as a hosted job, so the worker warns about it at start instead.
    /// </summary>
    private static void ThrowIfJobAttributeSetsHostedProperties(Type type)
    {
        if (type.GetCustomAttribute<JobAttribute>() is not { } attribute || GetHostedProperties(attribute) is not { Count: > 0 } ignored)
            return;

        throw new ArgumentException($"[Job] on {type.Name} sets {String.Join(", ", ignored)}, which durable jobs ignore: a durable job runs once each time it is "
            + $"enqueued or its CRON schedule fires. To run it on an interval, schedule it with AddCronJob (a CRON expression with a seconds field, such as "
            + "\"*/5 * * * * *\", runs every five seconds), and limit how many run at once with JobTypeOptions.MaxConcurrency. To run it continuously or on every "
            + "instance, keep it a hosted job (IJob, registered with services.AddJob<T>() from Foundatio.Extensions.Hosting). Then remove those properties from [Job].", nameof(type));
    }

    /// <summary>The <see cref="JobAttribute"/> properties <paramref name="attribute"/> sets that only hosted jobs read.</summary>
    internal static List<string> GetHostedProperties(JobAttribute attribute)
    {
        var properties = new List<string>();
        if (!attribute.IsContinuous)
            properties.Add(nameof(JobAttribute.IsContinuous));
        if (attribute.Interval is not null)
            properties.Add(nameof(JobAttribute.Interval));
        if (attribute.InitialDelay is not null)
            properties.Add(nameof(JobAttribute.InitialDelay));
        if (attribute.IterationLimit != -1)
            properties.Add(nameof(JobAttribute.IterationLimit));
        if (attribute.InstanceCount != 1)
            properties.Add(nameof(JobAttribute.InstanceCount));
        return properties;
    }

    /// <summary>Describes job type options for an error message.</summary>
    public static string Describe(JobTypeOptions options)
    {
        string concurrency = options.MaxConcurrency is { } max ? $"MaxConcurrency {max}" : "MaxConcurrency not set";
        string retries = options.RetryPolicy is { } policy ? $"RetryPolicy with MaxAttempts {policy.MaxAttempts}" : "RetryPolicy not set";
        string retention = options.RetainSucceededFor is { } retain ? $", RetainSucceededFor {retain}" : "";
        return $"{concurrency}, {retries}{retention}";
    }

    /// <summary>The arguments types of the <see cref="IJobHandler{TArgs}"/> interfaces <paramref name="jobType"/> implements.</summary>
    public static IEnumerable<Type> GetArgumentsTypes(Type jobType)
    {
        return jobType.GetInterfaces()
            .Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IJobHandler<>))
            .Select(i => i.GetGenericArguments()[0]);
    }

    /// <summary>Throws when a job was passed where its arguments belong, naming the call to make instead.</summary>
    /// <param name="arguments">What was passed as job arguments.</param>
    /// <param name="argumentFreeCall">Formats the call that takes a job type, given the type's name.</param>
    /// <param name="paramName">The parameter <paramref name="arguments"/> was passed as.</param>
    public static void ThrowIfJob(object arguments, Func<string, string> argumentFreeCall, string paramName)
    {
        var type = arguments.GetType();
        if (arguments is EnqueueOptions or JobTypeOptions or CronJobOptions)
        {
            throw new ArgumentException($"{type.Name} is options, not job arguments. For a job without arguments, call {argumentFreeCall("TJob")} with the job class as TJob, "
                + "passing the options; for a job with arguments, pass the arguments first.", paramName);
        }

        if (arguments is IJobHandler)
            throw new ArgumentException($"{type.Name} is a job, not job arguments. Call {argumentFreeCall(type.Name)} instead.", paramName);

        if (arguments is IJob)
            throw new ArgumentException($"{type.Name} is a legacy job, not job arguments. Call {argumentFreeCall($"LegacyJob<{type.Name}>")} instead, and register it with AddLegacyJob<{type.Name}>().", paramName);

        if (GetArgumentsTypes(type).Any())
            throw new ArgumentException($"{type.Name} is a job, not job arguments. Pass the arguments it takes instead.", paramName);
    }

    /// <summary>
    /// Throws when a job class, or the legacy job a <see cref="LegacyJob{TJob}"/> runs, implements <see cref="IHaveJobKeys"/>:
    /// keys are read from the arguments a job is enqueued with, never from the job class, so they would be ignored.
    /// </summary>
    public static void ThrowIfJobHasKeys(Type jobType)
    {
        var named = JobNaming.GetNamedType(jobType);
        if (!typeof(IHaveJobKeys).IsAssignableFrom(named) && !typeof(IHaveJobKeys).IsAssignableFrom(jobType))
            return;

        throw new ArgumentException($"{JobNaming.GetDisplayName(jobType)} implements IHaveJobKeys, which has no effect on a job class: keys are read from the "
            + "arguments a job is enqueued with. Implement it on the arguments of an IJobHandler<TArgs>, or pass EnqueueOptions.ConcurrencyKey and "
            + "DeduplicationKey when you enqueue the job. A CRON schedule already runs one occurrence at a time unless AllowConcurrent is set.", nameof(jobType));
    }

    private static Func<IServiceProvider, object?, IJobContext, CancellationToken, Task> CreateInvoker<TJob, TArgs>()
        where TJob : class, IJobHandler<TArgs> where TArgs : class
    {
        return (services, arguments, context, cancellationToken) =>
            ActivatorUtilities.GetServiceOrCreateInstance<TJob>(services).HandleAsync((TArgs)arguments!, context, cancellationToken);
    }
}
