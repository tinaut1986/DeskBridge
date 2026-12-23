using System.Runtime.Versioning;
using DeskBridge.Core.Video;
using DeskBridge.Platform.Windows.Video;

namespace DeskBridge.Core.Tests;

[SupportedOSPlatform("windows")]
public class VideoSenderStopTests
{
    /// <summary>A connection where nothing arrives until it is closed.</summary>
    private sealed class QuietLink : IVideoLink
    {
        public Task SendAsync(VideoPacket type, ReadOnlyMemory<byte> header, ReadOnlyMemory<byte> data, CancellationToken ct = default) =>
            Task.CompletedTask;

        public async Task<(VideoPacket Type, byte[] Body)?> ReceiveAsync(CancellationToken ct = default)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return null;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>
    /// A PC that stops responding: the capture thread is still busy when the wait for it in DisposeAsync runs out.
    /// Its thread used to fail on what had been disposed, which ended the whole program (here, the test run).
    /// </summary>
    [Fact]
    public async Task A_capture_that_outlives_the_stop_does_not_end_the_program()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var busy = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        Thread? capture = null;
        // No monitor is there: the capture fails and says so in the log, where it is held.
        var sender = new VideoSender(new QuietLink(), 987654, 987654, 60, 5, _ =>
        {
            capture = Thread.CurrentThread;
            busy.Set();
            release.Wait();
        });
        Assert.True(busy.Wait(TimeSpan.FromSeconds(20)));

        await sender.DisposeAsync();
        Assert.True(capture!.IsAlive);

        release.Set();
        Assert.True(capture.Join(TimeSpan.FromSeconds(10)));
        await Task.Delay(200); // an exception that nothing caught ends the process by now
    }
}
