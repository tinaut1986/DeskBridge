using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using DeskBridge.Core.Localization;
using DeskBridge.Platform.Windows.Video;

namespace DeskBridge.Gui;

/// <summary>
/// Windows that leave themselves out of screen captures (Teams' compact meeting view) are never in the picture of a
/// display this PC sends: they are moved back onto one of its displays that is seen, with a word why next to them
/// (see <see cref="HiddenFromCapture"/>). Not a Windows notification: those are held back during a call or while
/// an app is full screen, which is when this happens.
/// </summary>
public partial class MainWindow
{
    private DispatcherTimer? _hiddenTimer;
    private Window? _hiddenNotice;
    private DispatcherTimer? _hiddenNoticeTimer;

    private void WatchHiddenFromCapture()
    {
        _hiddenTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => MoveHiddenFromCapture(), Dispatcher);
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
        HiddenFromCapture.Run(sent, seen, (title, at) =>
        {
            // "Compact meeting view | <meeting> | <organisation> | <account> | Microsoft Teams": the first part says it.
            var name = title.Split(" | ")[0];
            var text = L.T("'{window}' hides itself from screen captures, so it cannot be shown on another machine. It was moved back to a display of this PC.",
                ("window", name));
            AddLog(text);
            var display = seen.FirstOrDefault(d => at.X + at.Width / 2 >= d.X && at.X + at.Width / 2 < d.X + d.Width
                                                   && at.Y + at.Height / 2 >= d.Y && at.Y + at.Height / 2 < d.Y + d.Height);
            ShowHiddenNotice(text, at, display == default ? seen[0] : display);
        });
    }

    /// <summary>A note right by the window that came back, for a few seconds (or until clicked).</summary>
    private void ShowHiddenNotice(string text, (int X, int Y, int Width, int Height) near, (int X, int Y, int Width, int Height) display)
    {
        CloseHiddenNotice();
        var window = new Window
        {
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            Topmost = true,
            ShowActivated = false,
            ShowInTaskbar = false,
            Focusable = false,
            SizeToContent = SizeToContent.WidthAndHeight,
            Background = new SolidColorBrush(Color.FromRgb(0x2B, 0x2B, 0x2B)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x4C, 0xC2, 0xFF)),
            BorderThickness = new Thickness(1),
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -32000,
            Top = -32000,
            Title = "DeskBridge",
            Content = new StackPanel
            {
                Margin = new Thickness(14, 10, 14, 12),
                MaxWidth = 380,
                Children =
                {
                    new TextBlock { Text = "DeskBridge", FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, Margin = new Thickness(0, 0, 0, 4) },
                    new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Color.FromRgb(0xE0, 0xE0, 0xE0)) },
                },
            },
        };
        window.MouseLeftButtonUp += (_, _) => CloseHiddenNotice();
        window.Show();
        var hwnd = new WindowInteropHelper(window).Handle;
        // On that display first (its size follows that display's scale), then measured in physical pixels.
        SetWindowPos(hwnd, -1, display.X, display.Y, 0, 0, 0x0001 | 0x0010);
        window.UpdateLayout();
        GetWindowRect(hwnd, out var r);
        int w = r.Right - r.Left, h = r.Bottom - r.Top;
        // Below the window if it fits on that display, otherwise above it; never off the display.
        int y = near.Y + near.Height + 8 + h <= display.Y + display.Height ? near.Y + near.Height + 8 : near.Y - 8 - h;
        y = Math.Clamp(y, display.Y, Math.Max(display.Y, display.Y + display.Height - h));
        int x = Math.Clamp(near.X, display.X, Math.Max(display.X, display.X + display.Width - w));
        SetWindowPos(hwnd, -1, x, y, 0, 0, 0x0001 | 0x0010 | 0x0040);
        _hiddenNotice = window;
        _hiddenNoticeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        _hiddenNoticeTimer.Tick += (_, _) => CloseHiddenNotice();
        _hiddenNoticeTimer.Start();
    }

    private void CloseHiddenNotice()
    {
        _hiddenNoticeTimer?.Stop();
        _hiddenNoticeTimer = null;
        _hiddenNotice?.Close();
        _hiddenNotice = null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NoticeRect
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowRect")]
    private static extern bool GetWindowRect(nint hwnd, out NoticeRect rect);
}
