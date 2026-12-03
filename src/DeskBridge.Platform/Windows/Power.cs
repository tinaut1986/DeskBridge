using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace DeskBridge.Platform.Windows;

/// <summary>
/// Whether the user is at this PC, and keeping it from going to sleep, and its displays from turning off, while
/// another connected machine is in use (see <c>StayAwake</c>). The request shows in <c>powercfg /requests</c> with DeskBridge's reason.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class Power : IDisposable
{
    private const string Reason = "DeskBridge: another connected machine is in use";

    private readonly object _lock = new();
    private nint _request;
    private bool _held;

    /// <summary>Time since the last keyboard or mouse input in this session (input DeskBridge sends here counts too).</summary>
    public static TimeSpan? IdleTime()
    {
        var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        if (!GetLastInputInfo(ref info))
            return null;
        uint elapsed = unchecked((uint)Environment.TickCount - info.Time); // both wrap at 49.7 days
        return TimeSpan.FromMilliseconds(elapsed);
    }

    /// <summary>The request is held now.</summary>
    public bool Holding
    {
        get
        {
            lock (_lock)
                return _held;
        }
    }

    /// <summary>Holds (true) or drops (false) the request that keeps the system awake and the displays on. Any thread.</summary>
    public void Hold(bool awake)
    {
        lock (_lock)
        {
            if (awake == _held)
                return;
            if (_request == 0)
            {
                var context = new ReasonContext
                {
                    Version = 0, // POWER_REQUEST_CONTEXT_VERSION
                    Flags = 1, // POWER_REQUEST_CONTEXT_SIMPLE_STRING
                    SimpleReasonString = Marshal.StringToHGlobalUni(Reason),
                };
                try
                {
                    _request = PowerCreateRequest(ref context);
                    if (_request == -1)
                        _request = 0;
                }
                finally
                {
                    Marshal.FreeHGlobal(context.SimpleReasonString);
                }
                if (_request == 0)
                    return;
            }
            if (awake)
            {
                if (!PowerSetRequest(_request, PowerRequestSystemRequired))
                    return;
                PowerSetRequest(_request, PowerRequestDisplayRequired);
            }
            else
            {
                PowerClearRequest(_request, PowerRequestDisplayRequired);
                if (!PowerClearRequest(_request, PowerRequestSystemRequired))
                    return;
            }
            _held = awake;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_request == 0)
                return;
            if (_held)
            {
                PowerClearRequest(_request, PowerRequestDisplayRequired);
                PowerClearRequest(_request, PowerRequestSystemRequired);
            }
            CloseHandle(_request);
            _request = 0;
            _held = false;
        }
    }

    private const int PowerRequestDisplayRequired = 0, PowerRequestSystemRequired = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint Size;
        public uint Time;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ReasonContext
    {
        public uint Version;
        public uint Flags;
        public nint SimpleReasonString;
        private readonly nint _detailedRest1, _detailedRest2; // the union's other member is 24 bytes
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint PowerCreateRequest(ref ReasonContext context);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool PowerSetRequest(nint request, int type);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool PowerClearRequest(nint request, int type);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(nint handle);
}
