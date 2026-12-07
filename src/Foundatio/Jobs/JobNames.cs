using System;
using System.Linq;

namespace Foundatio.Jobs;

/// <summary>The names Foundatio gives jobs.</summary>
public static class JobNames
{
    /// <summary>
    /// The job name of <typeparamref name="TJob"/>, which is also the default <see cref="CronJobOptions.Name"/> of its
    /// schedule: the <see cref="JobAttribute.Name"/> declared on the type, or its full name. It doesn't know the
    /// <see cref="FoundatioJobsBuilder.UseJobConventions"/> of any app: with conventions, a type without the attribute
    /// is named by them instead. A
    /// <see cref="LegacyJob{TJob}"/> has the name of the legacy job it runs. A job with arguments is named after its
    /// arguments type, so a class that handles one arguments type (an <see cref="IJobHandler{TArgs}"/> and not an
    /// <see cref="IJobHandler"/>) gives the name of its arguments, as does the arguments type itself.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// The type's <see cref="JobAttribute.Name"/> is not a valid name, or the type handles several arguments types, each
    /// a job of its own: pass the arguments type.
    /// </exception>
    public static string Of<TJob>() where TJob : class => Of(typeof(TJob));

    /// <summary>
    /// The job name of <paramref name="jobType"/>, for a type found at runtime; see <see cref="Of{TJob}"/>. A legacy
    /// <see cref="IJob"/> gives the same name as the <see cref="LegacyJob{TJob}"/> that runs it.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="jobType"/> is null.</exception>
    /// <exception cref="ArgumentException">See <see cref="Of{TJob}"/>.</exception>
    public static string Of(Type jobType) => Of(jobType, null);

    /// <summary>The job name of <paramref name="jobType"/> under <paramref name="conventions"/>; see <see cref="Of(Type)"/>.</summary>
    internal static string Of(Type jobType, JobConventions? conventions)
    {
        ArgumentNullException.ThrowIfNull(jobType);
        var type = jobType;
        if (typeof(IJobHandler).IsAssignableFrom(type))
            return JobNaming.GetName(type, conventions);

        var argumentsTypes = JobRegistration.GetArgumentsTypes(type).ToList();
        return argumentsTypes.Count switch
        {
            0 => JobNaming.GetName(type, conventions),
            1 => JobNaming.GetName(argumentsTypes[0], conventions),
            _ => throw new ArgumentException($"{type.Name} handles {String.Join(" and ", argumentsTypes.Select(t => t.Name))}, each a job named after its arguments type. "
                + $"Pass the arguments type, for example JobNames.Of<{argumentsTypes[0].Name}>().", nameof(jobType))
        };
    }
}
