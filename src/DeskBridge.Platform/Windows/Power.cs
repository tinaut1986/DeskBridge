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
    private bool _wanted, _allowSystem = true, _allowDisplays = true, _heldSystem, _heldDisplays;

    /// <summary>Time since the last keyboard or mouse input in this session (input DeskBridge sends here counts too).</summary>
    public static TimeSpan? IdleTime()
    {
        var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        if (!GetLastInputInfo(ref info))
            return null;
        uint elapsed = unchecked((uint)Environment.TickCount - info.Time); // both wrap at 49.7 days
        return TimeSpan.FromMilliseconds(elapsed);
    }

    /// <summary>The system is kept awake now.</summary>
    public bool Holding
    {
        get
        {
            lock (_lock)
                return _heldSystem;
        }
    }

    /// <summary>The displays are kept on now.</summary>
    public bool HoldingDisplays
    {
        get
        {
            lock (_lock)
                return _heldDisplays;
        }
    }

    /// <summary>Another connected machine is in use (true) or no longer (false). Any thread.</summary>
    public void Hold(bool awake)
    {
        lock (_lock)
        {
            _wanted = awake;
            Apply();
        }
    }

    /// <summary>
    /// What this PC's user allows: keeping the system awake, and the displays on too (only with the system). Takes
    /// effect at once, also while held. Any thread.
    /// </summary>
    public void Allow(bool system, bool displays)
    {
        lock (_lock)
        {
            _allowSystem = system;
            _allowDisplays = displays;
            Apply();
        }
    }

    private void Apply()
    {
        bool system = _wanted && _allowSystem;
        bool displays = system && _allowDisplays;
        if (system == _heldSystem && displays == _heldDisplays)
            return;
        if (_request == 0 && !Create())
            return;
        Set(ref _heldDisplays, displays && _heldDisplays, PowerRequestDisplayRequired); // displays off first
        Set(ref _heldSystem, system, PowerRequestSystemRequired);
        Set(ref _heldDisplays, displays, PowerRequestDisplayRequired);
    }

    private void Set(ref bool held, bool want, int type)
    {
        if (want == held)
            return;
        if (want ? PowerSetRequest(_request, type) : PowerClearRequest(_request, type))
            held = want;
    }

    private bool Create()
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
        return _request != 0;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_request == 0)
                return;
            _wanted = false;
            Apply();
            CloseHandle(_request);
            _request = 0;
            _heldSystem = _heldDisplays = false;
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
