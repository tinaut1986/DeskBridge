using DeskBridge.Core.Localization;
using DeskBridge.Platform.Windows.Video;

namespace DeskBridge.Gui;

/// <summary>
/// Windows that leave themselves out of screen captures (Teams' compact meeting view) are never in the picture of a
/// display this PC sends: they are moved back onto one of its displays that is seen, with a word why (see
/// <see cref="HiddenFromCapture"/>).
/// </summary>
public partial class MainWindow
{
    private System.Windows.Threading.DispatcherTimer? _hiddenTimer;

    private void WatchHiddenFromCapture()
    {
        _hiddenTimer = new System.Windows.Threading.DispatcherTimer(TimeSpan.FromSeconds(1),
            System.Windows.Threading.DispatcherPriority.Background, (_, _) => MoveHiddenFromCapture(), Dispatcher);
        _hiddenTimer.Start();
    }

    private void MoveHiddenFromCapture()
    {
        if (_videoSenders.IsEmpty)
            return;
        var displays = Platform.Windows.WindowsDisplayDetector.DetectAll();
        var sending = _videoSenders.Values.Select(s => s.Monitor).ToHashSet();
        var covered = VideoWindow.Areas();
        var sent = displays.Where(d => sending.Contains((d.X, d.Y))).Select(d => (d.X, d.Y, d.Width, d.Height)).ToList();
        var seen = displays
            .Where(d => !sending.Contains((d.X, d.Y)) && !covered.Any(c => c.X == d.X && c.Y == d.Y))
            .Select(d => (d.X, d.Y, d.Width, d.Height))
            .ToList();
        HiddenFromCapture.Run(sent, seen, title =>
        {
            // "Compact meeting view | <meeting> | <organisation> | <account> | Microsoft Teams": the first part says it.
            var name = title.Split(" | ")[0];
            var text = L.T("'{window}' hides itself from screen captures, so it cannot be shown on another machine. It was moved back to a display of this PC.",
                ("window", name));
            AddLog(text);
            Notify(text, always: true);
        });
    }
}
