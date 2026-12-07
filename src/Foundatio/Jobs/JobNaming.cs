using System;
using System.Reflection;
using Foundatio.Messaging;

namespace Foundatio.Jobs;

internal static class JobNaming
{
    /// <summary>
    /// The stable name of a job: the <see cref="JobAttribute.Name"/> declared on the type itself, else the name
    /// <paramref name="conventions"/> give it, else the type's full name. A derived type does not inherit its base
    /// type's name, so it is a different job. A <see cref="LegacyJob{TJob}"/> is named after the legacy job it runs.
    /// </summary>
    /// <exception cref="ArgumentException">The attribute's or the convention's name is not a valid name.</exception>
    public static string GetName(Type type, JobConventions? conventions = null)
    {
        type = GetNamedType(type);
        if (type.GetCustomAttribute<JobAttribute>(inherit: false)?.Name is { Length: > 0 } name)
            return MessageTypeRegistry.ValidateName(name, nameof(JobAttribute.Name));

        if (conventions?.Name?.Invoke(type) is { } conventional)
        {
            try
            {
                return MessageTypeRegistry.ValidateName(conventional, nameof(JobConventions.Name));
            }
            catch (ArgumentException ex)
            {
                throw new ArgumentException($"The JobConventions.Name convention gave {type.FullName} \"{conventional}\", which is not a valid name. Use letters, digits, '.', '_' and '-'.",
                    nameof(JobConventions.Name), ex);
            }
        }

        return MessageTypeRegistry.NormalizeName((type.FullName ?? type.Name).Replace('+', '.'));
    }

    /// <summary>The type a job is named after, and whose <see cref="JobAttribute"/> applies: <c>TJob</c> for a <see cref="LegacyJob{TJob}"/>, otherwise the type itself.</summary>
    public static Type GetNamedType(Type type)
    {
        return type.IsGenericType && type.GetGenericTypeDefinition() == typeof(LegacyJob<>) ? type.GetGenericArguments()[0] : type;
    }

    /// <summary>The type's name as it is written in code, for error messages.</summary>
    public static string GetDisplayName(Type type)
    {
        var named = GetNamedType(type);
        return named == type ? type.Name : $"LegacyJob<{named.Name}>";
    }
}
