using DeskBridge.Core.Video;

namespace DeskBridge.Core.Tests;

public class DelayedReleaseTests
{
    private sealed class Native(List<string> log, string name, bool fails = false) : IDisposable
    {
        public void Dispose()
        {
            log.Add(name);
            if (fails)
                throw new InvalidOperationException("device lost");
        }
    }

    [Fact]
    public async Task NothingIsReleasedBeforeTheGraceTime()
    {
        var log = new List<string>();
        var gate = new TaskCompletionSource();
        TimeSpan asked = default;
        var release = new DelayedRelease(TimeSpan.FromSeconds(3), t => { asked = t; return gate.Task; });

        var done = release.Release(new Native(log, "transform"));
        await Task.Delay(100);

        Assert.Empty(log); // a work item of the encoder may still be running in it
        Assert.Equal(1, release.Pending);
        Assert.Equal(TimeSpan.FromSeconds(3), asked);
        gate.SetResult();
        await done;
        Assert.Equal(["transform"], log);
        Assert.Equal(0, release.Pending);
    }

    [Fact]
    public async Task ReleasesInOrderSkippingNullsAndPastFailures()
    {
        var log = new List<string>();
        var release = new DelayedRelease(TimeSpan.Zero, _ => Task.CompletedTask);

        await release.Release(new Native(log, "events"), null, new Native(log, "transform", fails: true), new Native(log, "texture"));

        Assert.Equal(["events", "transform", "texture"], log);
        Assert.Equal(0, release.Pending);
    }

    [Fact]
    public async Task AFailedDelayStillReleases()
    {
        var log = new List<string>();
        var release = new DelayedRelease(TimeSpan.FromSeconds(3), _ => Task.FromException(new TaskCanceledException()));

        await release.Release(new Native(log, "transform"));

        Assert.Equal(["transform"], log);
    }
}
