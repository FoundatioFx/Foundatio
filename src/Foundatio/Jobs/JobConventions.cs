using System;

namespace Foundatio.Jobs;

/// <summary>
/// Names every job that doesn't name itself with <see cref="JobAttribute.Name"/>, so a catalog of jobs follows one rule
/// and moving a class doesn't rename its job (and with it the job's history, deduplication keys and schedules). Set
/// them with <see cref="FoundatioJobsBuilder.UseJobConventions"/>, the same way in every service that shares the jobs.
/// The counterpart of <see cref="Messaging.MessageConventions"/>.
/// </summary>
/// <remarks>
/// A convention fills only what a type leaves unset: <see cref="JobAttribute.Name"/> wins, then the convention, then
/// the type's full name. A convention that returns null leaves that type to the default. It must give the same answer
/// in every process.
/// </remarks>
public sealed class JobConventions
{
    /// <summary>
    /// The job name of a type, for example <c>type => $"{type.Namespace!.Split('.')[1].ToLowerInvariant()}.{type.Name}"</c>.
    /// It is given the type a job is named after: the arguments type of an <see cref="IJobHandler{TArgs}"/>, the class
    /// of an <see cref="IJobHandler"/>, and <c>TJob</c> for a <see cref="LegacyJob{TJob}"/>. Defaults to the type's full name.
    /// </summary>
    public Func<Type, string?>? Name { get; set; }
}
