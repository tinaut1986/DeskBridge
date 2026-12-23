using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;

namespace DeskBridge.Platform.Windows.Clipboard;

/// <summary>
/// Puts files that are not on this PC on its clipboard (see <see cref="VirtualFileDataObject"/>). Explorer calls back
/// for their contents when they are pasted, possibly long after, and each read waits for the other machine: so every
/// set of files lives on a thread of its own, which never holds up the interface nor a later copy, and stays until
/// a paste that is still running when something else is copied has ended.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class VirtualFileClipboard : IDisposable
{
    private const uint WmQuitNow = 0x8000; // WM_APP
    private const uint WmTakeOff = 0x8001;
    private const uint WmTimer = 0x0113;

    /// <summary>A replaced set of files goes once nothing has been read from it for this long.</summary>
    private static readonly TimeSpan Linger = TimeSpan.FromMinutes(2);

    private readonly VirtualFileDataObject _data;
    private readonly Thread _thread;
    private readonly TaskCompletionSource<int> _placed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile uint _threadId;

    private VirtualFileClipboard(IReadOnlyList<VirtualFile> files, Func<VirtualFile, Stream> open, Action<VirtualFile, Exception>? failed)
    {
        _data = new VirtualFileDataObject(files, open, failed);
        _thread = new Thread(Run) { IsBackground = true, Name = "Clipboard files" };
        _thread.SetApartmentState(ApartmentState.STA);
    }

    /// <summary>
    /// Replaces the clipboard with these files.
    /// </summary>
    /// <param name="open">Opens one of them for reading, when it is pasted (called on the clipboard's thread).</param>
    /// <param name="failed">Told when a file could not be opened or read to the end.</param>
    /// <exception cref="COMException">Another program kept the clipboard open.</exception>
    public static async Task<VirtualFileClipboard> PlaceAsync(
        IReadOnlyList<VirtualFile> files, Func<VirtualFile, Stream> open, Action<VirtualFile, Exception>? failed = null)
    {
        var clipboard = new VirtualFileClipboard(files, open, failed);
        clipboard._thread.Start();
        Marshal.ThrowExceptionForHR(await clipboard._placed.Task);
        return clipboard;
    }

    private void Run()
    {
        _threadId = GetCurrentThreadId();
        int hr = OleInitialize(IntPtr.Zero);
        if (hr < 0)
        {
            _placed.SetResult(hr);
            return;
        }
        try
        {
            // The program that has just written the clipboard may still have it open.
            for (int attempt = 0; (hr = OleSetClipboard(_data)) < 0 && attempt < 10; attempt++)
                Thread.Sleep(50);
            SetTimer(IntPtr.Zero, 0, 5000, IntPtr.Zero);
            _placed.SetResult(hr);
            if (hr < 0)
                return;

            while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                if (msg.Window == IntPtr.Zero && msg.Message == WmQuitNow)
                    break;
                if (msg.Window == IntPtr.Zero && msg.Message == WmTakeOff)
                {
                    if (OleIsCurrentClipboard(_data) == 0)
                        OleSetClipboard(null);
                    continue;
                }
                if (msg.Window == IntPtr.Zero && msg.Message == WmTimer)
                {
                    if (OleIsCurrentClipboard(_data) != 0 && _data.IdleFor > Linger)
                        break;
                    continue;
                }
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
            // Never left behind (OleFlushClipboard would fetch every file): without this thread nobody can answer.
            if (OleIsCurrentClipboard(_data) == 0)
                OleSetClipboard(null);
        }
        finally
        {
            _data.Dispose();
            OleUninitialize();
        }
    }

    /// <summary>Nothing can be pasted from it any more: replaced on the clipboard, and no paste going on.</summary>
    public bool Finished => !_thread.IsAlive;

    /// <summary>Takes the files off the clipboard, if they are still there, letting a paste going on finish.</summary>
    public void TakeOff() => PostThreadMessage(_threadId, WmTakeOff, IntPtr.Zero, IntPtr.Zero);

    /// <summary>Takes the files off the clipboard, if they are still there; a paste going on stops with an error.</summary>
    public void Dispose()
    {
        _data.Dispose();
        PostThreadMessage(_threadId, WmQuitNow, IntPtr.Zero, IntPtr.Zero);
        _thread.Join(500); // closing DeskBridge must not end it before the clipboard is cleared
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public IntPtr Window;
        public uint Message;
        public IntPtr WParam, LParam;
        public uint Time;
        public int X, Y;
    }

    [DllImport("ole32.dll")] private static extern int OleInitialize(IntPtr reserved);
    [DllImport("ole32.dll")] private static extern void OleUninitialize();
    [DllImport("ole32.dll")] private static extern int OleSetClipboard(IDataObject? data);
    [DllImport("ole32.dll")] private static extern int OleIsCurrentClipboard(IDataObject data);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern int GetMessage(out Msg msg, IntPtr window, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref Msg msg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref Msg msg);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint thread, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern IntPtr SetTimer(IntPtr window, IntPtr id, uint ms, IntPtr callback);
}
