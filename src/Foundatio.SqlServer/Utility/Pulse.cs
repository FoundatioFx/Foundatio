using System.Threading;
using System.Threading.Tasks;

namespace Foundatio.SqlServer.Utility;

/// <summary>
/// Wakes everyone waiting at once: <see cref="Next"/> returns a task the next <see cref="Set"/> completes. Take the task
/// before checking for work, so a pulse during the check is not missed.
/// </summary>
internal sealed class Pulse
{
    private TaskCompletionSource _next = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Next() => Volatile.Read(ref _next).Task;

    public void Set()
    {
        var next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Interlocked.Exchange(ref _next, next).TrySetResult();
    }
}
