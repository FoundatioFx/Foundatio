using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Jobs.Store;

namespace Foundatio.Jobs;

/// <summary>Shorthands the store and worker test bases use for the calls they make most.</summary>
[Experimental(ProviderApi.DiagnosticId, UrlFormat = ProviderApi.UrlFormat)]
internal static class JobStoreTestExtensions
{
    /// <summary>Creates a job due at its <see cref="JobInfo.AvailableAt"/>.</summary>
    public static Task<string?> CreateAsync(this IJobStore store, JobInfo job, CancellationToken cancellationToken = default) => store.CreateAsync(job, null, cancellationToken);

    /// <summary>Claims the job due longest, or returns null when none is due.</summary>
    public static async Task<JobInfo?> ClaimOneAsync(this IJobStore store, JobClaimRequest request, CancellationToken cancellationToken = default)
        => (await store.ClaimAsync(request, 1, cancellationToken).ConfigureAwait(false)) is [var job] ? job : null;
}
