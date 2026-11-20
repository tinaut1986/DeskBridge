namespace DeskBridge.Core.Video;

/// <summary>
/// Releases native objects a while after they were shut down instead of right away. A hardware encoder that
/// works asynchronously (NVIDIA's, through Media Foundation) can still have work items queued on Media
/// Foundation's own threads after its shutdown returns; releasing it at once freed the encoder under one of them
/// and the whole program died with an access violation (2026-11-20, when the laptop disconnected). Kept alive a
/// few seconds, those work items find the encoder still there and end on their own.
/// </summary>
public sealed class DelayedRelease
{
    /// <summary>The one the video pipeline uses: three seconds, far longer than any work item the encoder queues.</summary>
    public static DelayedRelease Shared { get; } = new(TimeSpan.FromSeconds(3), Task.Delay);

    private readonly TimeSpan _grace;
    private readonly Func<TimeSpan, Task> _delay;
    private int _pending;

    /// <param name="delay">Waits the given time (Task.Delay; replaceable in tests).</param>
    public DelayedRelease(TimeSpan grace, Func<TimeSpan, Task> delay)
    {
        _grace = grace;
        _delay = delay;
    }

    /// <summary>Groups of objects waiting to be released.</summary>
    public int Pending => Volatile.Read(ref _pending);

    /// <summary>
    /// Disposes the objects, in the order given, once the grace time has passed. Null entries are skipped; one that
    /// fails to dispose does not keep the rest alive. The task completes when all of them have been disposed.
    /// </summary>
    public Task Release(params IDisposable?[] items)
    {
        Interlocked.Increment(ref _pending);
        return Task.Run(async () =>
        {
            try
            {
                await _delay(_grace).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // A delay that failed: release them now rather than never.
            }
            foreach (var item in items)
            {
                try
                {
                    item?.Dispose();
                }
                catch (Exception)
                {
                    // Already broken (a lost device...): nothing more to do with it.
                }
            }
            Interlocked.Decrement(ref _pending);
        });
    }
}
