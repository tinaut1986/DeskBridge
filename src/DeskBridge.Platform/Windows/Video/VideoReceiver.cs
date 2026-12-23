using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using DeskBridge.Core.Video;

namespace DeskBridge.Platform.Windows.Video;

/// <summary>
/// Shows a stream from a video connection: decodes each frame on the GPU and draws it in a
/// <see cref="VideoWindow"/> (full screen on a monitor, or a test window). Asks for a key frame whenever
/// the decoder starts or fails.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class VideoReceiver : IAsyncDisposable
{
    private readonly VideoChannel _channel;
    private readonly Action<string> _log;
    private readonly CancellationTokenSource _stop = new();
    private readonly Thread _thread;
    private readonly (int X, int Y, int W, int H)? _monitor;
    private readonly string? _title;

    public Task Completion => _done.Task;
    private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The machine whose display this shows.</summary>
    public string RemoteMachine => _channel.RemoteMachine;

    /// <summary>The monitor it fills (physical pixels), or null for a normal window.</summary>
    public (int X, int Y, int W, int H)? Monitor => _monitor;

    /// <summary>Frames shown and bytes received, for the status line.</summary>
    public (int Frames, long Bytes, VideoFormat? Format) Stats => (_frames, _bytes, _format);

    private int _frames;

    private VideoWindow? _window;
    private (float R, float G, float B)? _frameColor;

    /// <summary>A border in the colour of the machine shown (red, green, blue; 0-1), or null for none.</summary>
    public (float R, float G, float B)? FrameColor
    {
        get => _frameColor;
        set
        {
            _frameColor = value;
            if (_window is { } window)
                window.Frame = value;
        }
    }

    /// <summary>A frame this much later than the best so far is not shown (the receiver catches up instead).</summary>
    /// <summary>
    /// More than this waiting means the next frame is already here (pointer updates are about 30 bytes framed, and
    /// several can queue up; a picture that changed is larger).
    /// </summary>
    private const int PointerPacketBytes = 64;

    private static readonly long LateTicks = TimeSpan.FromMilliseconds(80).Ticks;
    private long _bytes;
    private VideoFormat? _format;

    /// <param name="title">Window title; null decodes without showing anything (tests).</param>
    /// <param name="monitor">Full screen on this monitor rectangle; null for a normal window.</param>
    public VideoReceiver(VideoChannel channel, string? title, (int X, int Y, int W, int H)? monitor, Action<string> log)
    {
        _channel = channel;
        _title = title;
        _monitor = monitor;
        _log = log;
        _thread = new Thread(Run) { IsBackground = true, Name = "Video receiver", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    private void Run()
    {
        Priority.MultimediaThread();
        VideoDevice? video = null;
        VideoWindow? window = null;
        H264Decoder? decoder = null;
        var report = Stopwatch.StartNew();
        var clock = Stopwatch.StartNew();
        var lateFrames = new LateFrames(TimeSpan.FromTicks(LateTicks));
        int skipped = 0;
        (int X, int Y, bool Visible) pointer = default;
        int reportFrames = 0;
        int lateByTime = 0, lateByQueue = 0;
        double decodeMs = 0, decodeMax = 0;
        int decoded = 0;
        long reportBytes = 0;
        try
        {
            // Displayed on the GPU that drives the target monitor (or the first one for a test window).
            var adapter = _monitor is { } m ? DesktopCapture.FindOutput(m.X, m.Y) is { } o ? Take(o) : null : null;
            video = VideoDevice.Create(adapter);
            if (_title is not null)
            {
                window = new VideoWindow(video, _title, _monitor) { Frame = _frameColor };
                window.Closed += () => _stop.Cancel();
                _window = window;
            }
            _log($"[video] receiving from {_channel.RemoteMachine} on {video.GpuName}"
                 + (window is null ? "" : window.CanShowAtOnce ? $" (pictures shown {(VideoWindow.Immediate ? "at once" : "at the next refresh")})" : " (cannot show pictures between refreshes)"));

            while (!_stop.IsCancellationRequested)
            {
                var packet = _channel.ReceiveAsync(_stop.Token).GetAwaiter().GetResult();
                if (packet is not { } p || p.Type == VideoPacket.Stop)
                    break;
                switch (p.Type)
                {
                    case VideoPacket.Format:
                        _format = JsonSerializer.Deserialize<VideoFormat>(p.Body);
                        _log($"[video] {_channel.RemoteMachine}: {_format?.Width}x{_format?.Height}@{_format?.Fps}, {_format?.Gpu}, {_format?.Encoder}");
                        decoder?.Dispose();
                        decoder = new H264Decoder(video);
                        // A new format is a new source: the other machine's secure desktop helper (another process,
                        // another clock) taking over while a UAC prompt or the lock screen is up, or the sender back
                        // after it. Measured against the old source's frames, its frames all looked late and none was
                        // shown: the prompt never appeared on a lent display.
                        lateFrames = new LateFrames(TimeSpan.FromTicks(LateTicks));
                        break;

                    case VideoPacket.Pointer:
                        pointer = VideoChannel.ParsePointer(p.Body);
                        // A still screen sends no frames: the pointer is drawn again over the last picture, unless a
                        // frame is already on its way (it draws it anyway).
                        if (_channel.Pending <= PointerPacketBytes)
                            window?.RequestRepaint(pointer);
                        break;

                    case VideoPacket.PointerShape:
                        if (PointerImage.FromBody(p.Body) is { } image)
                        {
                            window?.SetPointerImage(image);
                            if (_channel.Pending <= PointerPacketBytes)
                                window?.RequestRepaint(pointer);
                        }
                        break;

                    case VideoPacket.Frame when decoder is not null:
                        var (time, _, data) = VideoChannel.ParseFrame(p.Body);
                        _bytes += data.Length;
                        reportBytes += data.Length;

                        // Too far behind the least delayed frame of the last seconds (see LateFrames), or simply not
                        // the newest: the next frame is already waiting (a backlog, even one there since the start,
                        // which the timing alone takes for normal). Decoded, since the next ones depend on it, but
                        // not shown: only the newest picture is.
                        bool byTime = lateFrames.IsLate(clock.Elapsed.Ticks, time), byQueue = _channel.Pending > PointerPacketBytes;
                        bool late = byTime | byQueue;
                        if (late)
                            skipped++;
                        if (byTime)
                            lateByTime++;
                        else if (byQueue)
                            lateByQueue++;
                        long decodeStart = Stopwatch.GetTimestamp();
                        try
                        {
                            decoder.Decode(data.Span, time, (texture, slice, w, h) =>
                            {
                                // A late picture is decoded (the next ones depend on it) but not shown.
                                if (late)
                                    return;
                                // H.264 codes whole 16-pixel blocks: a 1080-line picture decodes as 1088 lines, the
                                // last 8 being padding (green). Only the size the sender sent is shown.
                                int shownWidth = _format is { Width: > 0 } f ? Math.Min(w, f.Width) : w;
                                int shownHeight = _format is { Height: > 0 } g ? Math.Min(h, g.Height) : h;
                                window?.Present(texture, slice, shownWidth, shownHeight, pointer);
                                _frames++;
                                reportFrames++;
                                if (_frames % 15 == 0)
                                    _ = _channel.SendAsync(VideoPacket.Shown, BitConverter.GetBytes(time), default);
                            });
                        }
                        catch (SharpGen.Runtime.SharpGenException ex)
                        {
                            _log($"[video] decoder error, restarting: {ex.Message}");
                            decoder.Dispose();
                            decoder = new H264Decoder(video);
                            _ = _channel.SendAsync(VideoPacket.KeyFrameRequest);
                        }
                        finally
                        {
                            double ms = Stopwatch.GetElapsedTime(decodeStart).TotalMilliseconds;
                            decodeMs += ms;
                            decodeMax = Math.Max(decodeMax, ms);
                            decoded++;
                        }
                        break;
                }

                if (report.Elapsed.TotalSeconds >= 10)
                {
                    _log($"[video] {_channel.RemoteMachine}: {reportFrames / report.Elapsed.TotalSeconds:F1} fps shown, "
                         + $"{reportBytes * 8 / 1e6 / report.Elapsed.TotalSeconds:F1} Mbps, {skipped} late frames not shown"
                         + (skipped > 0 ? $" ({lateByTime} behind time, {lateByQueue} with the next one waiting)" : "")
                         + (decoded > 0 ? $"; decode and show {decodeMs / decoded:F1} ms (worst {decodeMax:F0})" : "")
                         + $"; pointer redrawn alone {window?.TakeRepaints() ?? 0} times");
                    skipped = 0;
                    (lateByTime, lateByQueue, decodeMs, decodeMax, decoded) = (0, 0, 0, 0, 0);
                    report.Restart();
                    reportFrames = 0;
                    reportBytes = 0;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _log($"[video] receiving from {_channel.RemoteMachine} failed: {ex.Message}");
        }
        finally
        {
            decoder?.Dispose();
            _window = null;
            window?.Dispose();
            video?.Dispose();
            _done.TrySetResult();
        }
    }

    private static Vortice.DXGI.IDXGIAdapter1 Take((Vortice.DXGI.IDXGIAdapter1 Adapter, Vortice.DXGI.IDXGIOutput1 Output) found)
    {
        found.Output.Dispose();
        return found.Adapter;
    }

    private int _disposed;

    public async ValueTask DisposeAsync()
    {
        // Closed from more than one place (a machine that went away, the profile changing): once is enough.
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        try
        {
            await _channel.SendAsync(VideoPacket.Stop);
        }
        catch (Exception)
        {
        }
        _stop.Cancel();
        await _channel.DisposeAsync(); // unblocks the receive
        // Still running on a PC that is not responding: its window cancels _stop when it closes (see VideoSender).
        if (_thread.Join(3000))
            _stop.Dispose();
    }
}
