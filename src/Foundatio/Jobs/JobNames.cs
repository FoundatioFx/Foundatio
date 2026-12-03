using System;
using System.Linq;

namespace Foundatio.Jobs;

/// <summary>The names Foundatio gives jobs.</summary>
public static class JobNames
{
    /// <summary>
    /// The job name of <typeparamref name="TJob"/>, which is also the default <see cref="CronJobOptions.Name"/> of its
    /// schedule: the <see cref="JobAttribute.Name"/> declared on the type, or its full name. A
    /// <see cref="LegacyJob{TJob}"/> has the name of the legacy job it runs. A job with arguments is named after its
    /// arguments type, so a class that handles one arguments type (an <see cref="IJobHandler{TArgs}"/> and not an
    /// <see cref="IJobHandler"/>) gives the name of its arguments, as does the arguments type itself.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// The type's <see cref="JobAttribute.Name"/> is not a valid name, or the type handles several arguments types, each
    /// a job of its own: pass the arguments type.
    /// </exception>
    public static string Of<TJob>() where TJob : class
    {
        var type = typeof(TJob);
        if (typeof(IJobHandler).IsAssignableFrom(type))
            return JobNaming.GetName(type);

        var argumentsTypes = JobRegistration.GetArgumentsTypes(type).ToList();
        return argumentsTypes.Count switch
        {
            0 => JobNaming.GetName(type),
            1 => JobNaming.GetName(argumentsTypes[0]),
            _ => throw new ArgumentException($"{type.Name} handles {String.Join(" and ", argumentsTypes.Select(t => t.Name))}, each a job named after its arguments type. "
                + $"Pass the arguments type, for example JobNames.Of<{argumentsTypes[0].Name}>().", nameof(TJob))
        };
    }
}
