using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace DeskBridge.Platform.Windows.Video;

/// <summary>
/// Some windows ask Windows to leave them out of every screen capture (<c>SetWindowDisplayAffinity</c>; Teams'
/// compact meeting view, so that sharing the screen in a call does not show the call's controls). On a display
/// this PC sends to another machine, such a window is never in the picture: put there, it would be lost, on a
/// display nobody sees. It is moved back onto a display of this PC that is seen, and the user is told why.
/// Nothing can show its content: only the app that owns it can lift the exclusion.
/// </summary>
[SupportedOSPlatform("windows")]
public static class HiddenFromCapture
{
    /// <param name="sent">This PC's displays whose picture goes to another machine.</param>
    /// <param name="seen">Displays of this PC that are seen here (not sent, not covered by a video window).</param>
    /// <param name="moved">For each window moved: its title, and where it is now.</param>
    /// <returns>How many windows were moved.</returns>
    public static int Run(IReadOnlyList<(int X, int Y, int Width, int Height)> sent,
        IReadOnlyList<(int X, int Y, int Width, int Height)> seen, Action<string, (int X, int Y, int Width, int Height)> moved)
    {
        if (sent.Count == 0 || seen.Count == 0)
            return 0;
        // A button held: the window may be on its way across (or being dragged out by the user): let go first.
        if ((GetAsyncKeyState(0x01) & 0x8000) != 0 || (GetAsyncKeyState(0x02) & 0x8000) != 0)
            return 0;
        uint self = (uint)Environment.ProcessId;
        var windows = new List<nint>();
        EnumWindows((hwnd, _) =>
        {
            windows.Add(hwnd);
            return true;
        }, 0);
        int count = 0;
        foreach (var hwnd in windows)
        {
            // DeskBridge's own windows (the coloured borders) leave themselves out of captures on purpose.
            if (GetWindowThreadProcessId(hwnd, out uint pid) == 0 || pid == self || !IsCandidate(hwnd))
                continue;
            if (!GetWindowDisplayAffinity(hwnd, out uint affinity) || affinity == 0 /* WDA_NONE */)
                continue;
            if (!GetWindowRect(hwnd, out var r))
                continue;
            int cx = (r.Left + r.Right) / 2, cy = (r.Top + r.Bottom) / 2;
            if (!sent.Any(d => Inside(d, cx, cy)))
                continue;

            var target = seen.MinBy(d => Distance(d, cx, cy));
            bool maximized = IsZoomed(hwnd);
            if (maximized)
                ShowWindow(hwnd, 9 /* SW_RESTORE */);
            GetWindowRect(hwnd, out r);
            int w = Math.Min(r.Right - r.Left, target.Width), h = Math.Min(r.Bottom - r.Top, target.Height);
            // Just inside the edge of that display nearest to where it was, so it is found where it was dropped.
            int x = Math.Clamp(r.Left, target.X, target.X + target.Width - w);
            int y = Math.Clamp(r.Top, target.Y, target.Y + target.Height - h);
            SetWindowPos(hwnd, 0, x, y, w, h, 0x0004 /* SWP_NOZORDER */ | 0x0010 /* SWP_NOACTIVATE */);
            if (maximized)
                ShowWindow(hwnd, 3 /* SW_MAXIMIZE */);
            count++;
            var now = GetWindowRect(hwnd, out r) ? (r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top) : (x, y, w, h);
            moved(Title(hwnd), now);
        }
        return count;
    }

    private static bool Inside((int X, int Y, int Width, int Height) d, int x, int y) =>
        x >= d.X && x < d.X + d.Width && y >= d.Y && y < d.Y + d.Height;

    private static long Distance((int X, int Y, int Width, int Height) d, int x, int y)
    {
        long dx = Math.Max(0, Math.Max(d.X - x, x - (d.X + d.Width - 1)));
        long dy = Math.Max(0, Math.Max(d.Y - y, y - (d.Y + d.Height - 1)));
        return dx * dx + dy * dy;
    }

    /// <summary>
    /// A window someone works with: visible, not minimised or cloaked, not a tool window or an overlay that lets
    /// clicks through (those of graphics drivers and recorders, also left out of captures, are not moved).
    /// </summary>
    private static bool IsCandidate(nint hwnd)
    {
        if (!IsWindowVisible(hwnd) || IsIconic(hwnd))
            return false;
        if (DwmGetWindowAttribute(hwnd, 14 /* DWMWA_CLOAKED */, out int cloaked, 4) == 0 && cloaked != 0)
            return false;
        long ex = GetWindowLongPtrW(hwnd, -20 /* GWL_EXSTYLE */);
        return (ex & (0x80 /* WS_EX_TOOLWINDOW */ | 0x20 /* WS_EX_TRANSPARENT */ | 0x08000000 /* WS_EX_NOACTIVATE */)) == 0;
    }

    private static string Title(nint hwnd)
    {
        var text = new char[256];
        int n = GetWindowTextW(hwnd, text, text.Length);
        if (n > 0)
            return new string(text, 0, n);
        GetWindowThreadProcessId(hwnd, out uint pid);
        try
        {
            using var process = Process.GetProcessById((int)pid);
            return process.ProcessName;
        }
        catch (ArgumentException)
        {
            return "?";
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    private delegate bool EnumProc(nint hwnd, nint param);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc proc, nint param);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool GetWindowDisplayAffinity(nint hwnd, out uint affinity);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsZoomed(nint hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int command);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] private static extern long GetWindowLongPtrW(nint hwnd, int index);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextW(nint hwnd, char[] text, int max);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out int value, int size);
}
