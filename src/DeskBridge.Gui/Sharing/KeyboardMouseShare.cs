using DeskBridge.Core.Control;
using DeskBridge.Core.Input;
using DeskBridge.Core.Localization;
using DeskBridge.Core.Model;
using DeskBridge.Core.Planning;
using DeskBridge.Platform.Windows.Input;
using DeskBridge.Platform.Windows.Video;

namespace DeskBridge.Gui.Sharing;

/// <summary>
/// The coordinator's keyboard and mouse sharing on Windows: global hooks watch the cursor; when it touches
/// the edge on the side where a connected machine is, the cursor "moves" there: local input is swallowed and
/// sent to that machine (in order, mouse moves merged) until it comes back, Ctrl+Alt+Home is pressed, or the
/// connection drops.
/// </summary>
public sealed class KeyboardMouseShare : IDisposable
{
    private const int VkControl = 0x11, VkLControl = 0xA2, VkRControl = 0xA3;
    private const int VkMenu = 0x12, VkLMenu = 0xA4, VkRMenu = 0xA5, VkHome = 0x24;
    private const int VkShift = 0x10, VkLShift = 0xA0, VkRShift = 0xA1;

    /// <summary>
    /// Ctrl+Alt+Shift+Home while the cursor is on another machine: back here, and then everything off (independent
    /// machines). Elsewhere the same keys reach Windows' hotkey (see MainWindow.Emergency).
    /// </summary>
    public Action? Emergency { get; set; }

    private abstract record Item;
    private sealed record EnterItem(InputEnterMessage Message) : Item;
    private sealed record EventItem(InputEvent Event) : Item;
    /// <param name="Machine">Who lets go (a drag left held there); null: where the items go.</param>
    private sealed record ReleaseItem(string? Machine = null) : Item;

    private readonly object _gate = new();
    private readonly CoordinatorHandover _logic;
    private readonly Func<string, ControlSession?> _sessionOf;
    private readonly Action<string> _log;
    private readonly Action<string?> _remoteChanged;
    private readonly List<Item> _queue = [];
    private readonly SemaphoreSlim _signal = new(0);
    private readonly CancellationTokenSource _stop = new();
    private readonly HashSet<int> _localDown = [];
    private readonly HashSet<int> _modifiersDown = [];
    private readonly GlobalInputHook _hook;
    private readonly Task _sender;
    private string? _target; // where queued items go
    private int _localButtons; // mouse buttons held on this PC (bit per button)
    private int _remoteButtons; // mouse buttons sent to the machine that has the cursor (bit per button)
    private string? _heldOn; // the cursor came back mid-drag: that machine keeps the buttons held...
    private int _heldButtons; // ...these ones, until they are let go here or the cursor goes back there
    private long _settleUntil;
    private int _parkedX, _parkedY; // where the local cursor waits while the other machine has it
    private int _settleFromX, _settleFromY;
    private Task _pointerChain = Task.CompletedTask;
    private readonly PointerMirror _mirror = new();
    private long _seq;
    private readonly Queue<(long Seq, int X, int Y)> _sentPositions = new(); // where the copy was after each batch sent
    private long _lastCorrectionLog;
    private readonly Timer _watch;
    private volatile IReadOnlyList<DisplayRect> _covered = []; // this PC's windows over the video, while the cursor is away
    private string? _inputDesktop = "Default"; // the desktop with the input at the last look (null: not readable)
    private int _strayLooks; // looks in a row that found this PC's cursor away from where it waits

    /// <summary>
    /// The other machine says where the cursor really ended after batch <paramref name="cursor"/>.Seq: the copy moves
    /// by the difference from where it was then (it keeps the moves sent since, so no jump back by the network delay).
    /// </summary>
    public void OnCursor(string from, InputCursorMessage cursor)
    {
        lock (_gate)
        {
            if (_logic.Remote != from)
                return;
            (long Seq, int X, int Y)? then = null;
            while (_sentPositions.Count > 0 && _sentPositions.Peek().Seq <= cursor.Seq)
                then = _sentPositions.Dequeue();
            if (then is not { } t || t.Seq != cursor.Seq || _mirror.Position is not { } now)
                return;
            int dx = cursor.X - t.X, dy = cursor.Y - t.Y;
            if (dx == 0 && dy == 0)
                return;
            _mirror.Correct(now.X + dx, now.Y + dy);
            // The positions recorded since were off by the same amount.
            int n = _sentPositions.Count;
            for (int i = 0; i < n; i++)
            {
                var p = _sentPositions.Dequeue();
                _sentPositions.Enqueue((p.Seq, p.X + dx, p.Y + dy));
            }
            PublishPointer();
            if ((Math.Abs(dx) > 16 || Math.Abs(dy) > 16) && Environment.TickCount64 - _lastCorrectionLog > 5000)
            {
                _lastCorrectionLog = Environment.TickCount64;
                Task.Run(() => _log($"[input] {from} has the cursor {dx}, {dy} px from where it was drawn: corrected"));
            }
        }
    }
    private IReadOnlyList<InputTarget> _targets;

    /// <summary>
    /// Starts the coordinator's copy of the other machine's cursor (see <see cref="PointerMirror"/>): only where
    /// the cursor is confined to known displays (always the case for a display shown here).
    /// </summary>
    private void Mirror(MouseDecision.Enter enter)
    {
        _sentPositions.Clear();
        if (enter.Area is { } area)
            _mirror.Enter(enter.X, enter.Y, area, enter.Peers, enter.SpeedX, enter.SpeedY, enter.Holes, enter.AreaDesk);
        else
            _mirror.Clear();
        PublishPointer();
    }

    /// <summary>Tells the video windows where to draw the other machine's pointer themselves (or nowhere).</summary>
    private void PublishPointer()
    {
        if (_mirror.Position is { } p && _targets.FirstOrDefault(t => t.Lent is not null && !t.Island && t.Machine == _logic.Remote
                && p.X >= t.Displays[0].X && p.X < t.Displays[0].Right && p.Y >= t.Displays[0].Y && p.Y < t.Displays[0].Bottom) is { } target)
        {
            var shown = target.Displays[0];
            VideoWindow.SetLocalPointer(target.Lent!.Value.X, target.Lent.Value.Y, (p.X - shown.X, p.Y - shown.Y));
        }
        else
        {
            VideoWindow.ClearLocalPointer();
        }
    }

    /// <summary>The video showed the pointer somewhere else once the mouse rested: carry on from there.</summary>
    private void OnPointerCorrected(int monitorX, int monitorY, int x, int y)
    {
        lock (_gate)
        {
            if (_logic.Remote is not { } remote
                || _targets.FirstOrDefault(t => t.Machine == remote && t.Lent is { } l && l.X == monitorX && l.Y == monitorY) is not { } target)
                return;
            _mirror.Correct(target.Displays[0].X + x, target.Displays[0].Y + y);
        }
    }

    /// <summary>
    /// Hides or shows this PC's pointer off the hook's thread (swapping system cursors takes a while, and the hook
    /// must answer at once), in the order asked.
    /// </summary>
    private void Pointer(bool hide)
    {
        lock (_gate)
            _pointerChain = _pointerChain.ContinueWith(_ =>
            {
                if (hide)
                    CursorHider.Hide();
                else
                    CursorHider.Show();
            }, TaskScheduler.Default);
    }

    /// <summary>The cursor came back: ignore, for a moment, moves that still come from where it was parked.</summary>
    private void Settle(int parkX, int parkY)
    {
        _settleFromX = parkX;
        _settleFromY = parkY;
        _settleUntil = Environment.TickCount64 + 150;
    }

    public KeyboardMouseShare(
        IReadOnlyList<DisplayRect> displays,
        IReadOnlyList<InputTarget> targets,
        Func<string, ControlSession?> sessionOf,
        Action<string> log,
        Action<string?> remoteChanged)
    {
        _logic = new CoordinatorHandover(displays, targets)
        {
            WindowsOverVideo = CoveredNow,
        };
        _targets = targets;
        _sessionOf = sessionOf;
        _log = log;
        _remoteChanged = remoteChanged;
        VideoWindow.PointerCorrected += OnPointerCorrected;
        _hook = new GlobalInputHook(OnMouse, OnKey);
        _sender = Task.Run(SendLoopAsync);
        _watch = new Timer(_ => Watch(), null, WatchMs, WatchMs);
        _stuckWatch = new Timer(_ => StuckOverVideo(), null, StuckWatchMs, StuckWatchMs);
    }

    private const int WatchMs = 100;

    /// <summary>Often enough that the arrow shows over the video before the cursor has gone far into it.</summary>
    private const int StuckWatchMs = 20;
    private readonly Timer _stuckWatch;

    /// <summary>This PC's windows on top of the video right now (screen coordinates), kept for the hook's next moves.</summary>
    private IReadOnlyList<DisplayRect> CoveredNow() =>
        _covered = VideoWindow.WindowsAbove().Select(w => new DisplayRect(w.X, w.Y, w.Width, w.Height)).ToList();

    /// <summary>
    /// While the cursor is on another machine: keeps up with this PC's windows over the video (one opened there
    /// meanwhile takes the cursor back at the next move over it, see <see cref="CoordinatorHandover.OntoWindowHere"/>),
    /// and takes the cursor back when this PC's own cursor moves without the hook seeing it. That happens when an
    /// administrator prompt comes up: on the secure desktop, or on this one from a program running as SYSTEM, the hook
    /// is not called for its input. The mouse then moved the hidden cursor here (the blank pointers are those of the
    /// whole session), leaving only the buttons that light up to go by, and it could not come back here by itself.
    /// </summary>
    private void Watch()
    {
        if (Interlocked.Exchange(ref _watching, 1) == 1)
            return; // the last look is still going
        try
        {
            var desktop = Platform.Windows.Secure.InputDesktop.Name();
            if (desktop != _inputDesktop)
            {
                _log($"[input] input desktop: {desktop ?? "not readable (the secure desktop)"}");
                _inputDesktop = desktop;
            }
            string? remote, why = null;
            lock (_gate)
            {
                remote = _logic.Remote;
                if (remote is null)
                {
                    _covered = [];
                    _strayLooks = 0;
                    return;
                }
                var at = InputInjector.TryCursorPosition();
                bool stray = at is not { } p || Math.Abs(p.X - _parkedX) > 2 || Math.Abs(p.Y - _parkedY) > 2;
                _strayLooks = stray ? _strayLooks + 1 : 0;
                if (_strayLooks >= 2)
                {
                    _strayLooks = 0;
                    _logic.ReturnHere();
                    // Left where the mouse took it (shown there), or where it waited when it cannot even be read.
                    var (x, y) = at ?? (_parkedX, _parkedY);
                    BackHere(x, y);
                    why = at is null
                        ? $"the secure desktop has the input (desktop {desktop ?? "not readable"})"
                        : $"this PC's cursor moved to ({x}, {y}) without the hook seeing it (desktop {desktop ?? "not readable"}; an administrator prompt?)";
                }
            }
            if (why is not null)
            {
                _log($"[input] {why}: keyboard and mouse back from {remote}");
                _remoteChanged(null);
                return;
            }
            CoveredNow();
        }
        catch (Exception ex)
        {
            _log($"[input] watching the windows over the video failed: {ex.Message}");
        }
        finally
        {
            Volatile.Write(ref _watching, 0);
        }
    }

    private int _watching;
    private int _stuckLooks; // looks in a row that found this PC's cursor over the video, still on this PC

    /// <summary>
    /// The cursor is on this PC and stays over the video of another machine: the hook does not see the mouse (an
    /// administrator prompt has the focus), so it does not go over there, and the video window hid it (the other
    /// machine's pointer is drawn in the picture). Shown there then, so the prompt can still be reached.
    /// </summary>
    private void StuckOverVideo()
    {
        if (Interlocked.Exchange(ref _lookingStuck, 1) == 1)
            return; // the last look is still going
        try
        {
            bool over = false;
            if (InputInjector.TryCursorPosition() is { } p)
            {
                lock (_gate)
                    over = _logic.Remote is null && _logic.IsOverLent(p.X, p.Y);
                over = over && VideoWindow.IsVideoAt(p.X, p.Y);
            }
            ShowOverVideo(over);
        }
        catch (Exception ex)
        {
            _log($"[input] watching the cursor over the video failed: {ex.Message}");
        }
        finally
        {
            Volatile.Write(ref _lookingStuck, 0);
        }
    }

    private int _lookingStuck;

    /// <summary>Two looks in a row (40 ms) over the video: the hook would have sent the cursor over by then.</summary>
    private void ShowOverVideo(bool over)
    {
        _stuckLooks = over ? _stuckLooks + 1 : 0;
        bool show = _stuckLooks >= 2;
        if (show == VideoWindow.ShowLocalCursor)
            return;
        VideoWindow.ShowLocalCursor = show;
        if (show)
            Task.Run(() => _log("[input] this PC's cursor stays over the video without going to the other machine (an administrator prompt?): shown there"));
    }

    /// <summary>
    /// The cursor is back on this PC at (<paramref name="x"/>, <paramref name="y"/>) without the other machine
    /// giving it back: shown again there, and that machine lets go of everything. Under the gate.
    /// </summary>
    private void BackHere(int x, int y)
    {
        Settle(_parkedX, _parkedY);
        InputInjector.SetCursor(x, y);
        Pointer(hide: false);
        _mirror.Clear();
        PublishPointer();
        _sentPositions.Clear();
        Enqueue(new ReleaseItem());
        _remoteButtons = 0;
    }

    /// <summary>New displays or machines (called periodically).</summary>
    public void Update(IReadOnlyList<DisplayRect> displays, IReadOnlyList<InputTarget> targets)
    {
        string? lost = null;
        lock (_gate)
        {
            var before = _logic.Remote;
            _logic.Update(displays, targets);
            _targets = targets;
            if (before is not null && _logic.Remote is null)
                lost = before;
        }
        if (lost is not null)
            CameBack(lost, reason: null);
    }

    private bool OnMouse(HookedMouse m)
    {
        if (m.Injected)
            return false;
        lock (_gate)
        {
            if (m.Message == NativeMessages.MouseMove)
            {
                // Just back here: moves still in flight from the old park point (where the cursor waited, maybe over
                // a display showing the other machine) must not send it straight back there.
                if (_logic.Remote is null && Environment.TickCount64 < _settleUntil
                    && Math.Abs(m.X - _settleFromX) < 64 && Math.Abs(m.Y - _settleFromY) < 64)
                    return true;
                // A button held here (a window or a file being dragged on this PC): the cursor stays here, over
                // displays showing another machine too, so the drag can go across them or be dropped on them.
                // Also over a window of this PC that is on top of the video there (one dropped on that display, the
                // taskbar): it stays usable from here; only over the video does the cursor go to the other machine.
                bool stay = _logic.Remote is null
                            && (_localButtons != 0 || (_logic.IsOverLent(m.X, m.Y) && !VideoWindow.IsVideoAt(m.X, m.Y)));
                _logic.DragHeldOn = _heldOn; // a window of it dragged here: onto its display showing this PC too
                switch (_logic.OnMouseMove(m.X, m.Y, dragging: stay))
                {
                    case MouseDecision.Enter enter:
                        InputInjector.SetCursor(enter.ParkX, enter.ParkY);
                        (_parkedX, _parkedY) = (enter.ParkX, enter.ParkY);
                        ResumeOrDrop(enter.Machine);
                        _target = enter.Machine;
                        Enqueue(new EnterItem(new InputEnterMessage(enter.Side, enter.Fraction, enter.X, enter.Y, enter.Peers, enter.Area, enter.SpeedX, enter.SpeedY, enter.Holes, enter.AreaDesk, HoldsDrag: true)));
                        var how = enter.Area is null ? "past the edge" : "onto its display (on the desk, or shown here)";
                        Task.Run(() => _log($"[input] keyboard and mouse to {enter.Machine} at ({enter.X}, {enter.Y}), {how}"));
                        Pointer(hide: true); // not left in sight here while the other machine has the cursor
                        Mirror(enter);
                        _remoteChanged(enter.Machine);
                        return true;
                    case MouseDecision.Forward forward:
                        EnqueueMove(forward.Dx, forward.Dy);
                        if (_mirror.Position is { } before)
                        {
                            if (!_mirror.Move(forward.Dx, forward.Dy, _remoteButtons != 0))
                            {
                                // Troubleshooting: the other machine should now give the cursor back ("back from" follows).
                                var (machine, dx, dy) = (forward.Machine, forward.Dx, forward.Dy);
                                Task.Run(() => _log($"[input] by this PC's sums the cursor leaves {machine} from ({before.X}, {before.Y}) moving {dx}, {dy}"));
                            }
                            PublishPointer();
                            // Onto a window of this PC opened over the video since the cursor went (no button held
                            // over there: a drag goes on as the other machine sees it).
                            if (_remoteButtons == 0 && _mirror.Position is { } now
                                && _logic.OntoWindowHere(now.X, now.Y, _covered) is { } onto)
                            {
                                var machine = forward.Machine;
                                BackHere(onto.X, onto.Y);
                                Task.Run(() => _log($"[input] onto a window of this PC over the video: keyboard and mouse back from {machine}, at ({onto.X}, {onto.Y})"));
                                _remoteChanged(null);
                            }
                        }
                        return true;
                    default:
                        return _logic.Remote is not null; // a move to the park point itself
                }
            }
            if (_logic.Remote is null)
            {
                // Let go here of a button pressed over there (a window dragged out of that machine): it is let go there.
                if (_heldOn is { } heldOn && ButtonUp(m) is int up && (_heldButtons & (1 << up)) != 0)
                {
                    _heldButtons &= ~(1 << up);
                    if (_heldButtons == 0)
                    {
                        _heldOn = null;
                        Enqueue(new ReleaseItem(heldOn));
                        Task.Run(() => _log($"[input] drag from {heldOn} dropped off it: let go there"));
                    }
                    return true;
                }
                _localButtons = m.Message switch
                {
                    NativeMessages.LeftDown => _localButtons | 1,
                    NativeMessages.LeftUp => _localButtons & ~1,
                    NativeMessages.RightDown => _localButtons | 2,
                    NativeMessages.RightUp => _localButtons & ~2,
                    NativeMessages.MiddleDown => _localButtons | 4,
                    NativeMessages.MiddleUp => _localButtons & ~4,
                    _ => _localButtons,
                };
                return false;
            }

            var e = m.Message switch
            {
                NativeMessages.LeftDown or NativeMessages.LeftUp => new InputEvent(InputKind.MouseButton, Code: 0, Down: m.Message == NativeMessages.LeftDown),
                NativeMessages.RightDown or NativeMessages.RightUp => new InputEvent(InputKind.MouseButton, Code: 1, Down: m.Message == NativeMessages.RightDown),
                NativeMessages.MiddleDown or NativeMessages.MiddleUp => new InputEvent(InputKind.MouseButton, Code: 2, Down: m.Message == NativeMessages.MiddleDown),
                NativeMessages.XDown or NativeMessages.XUp => new InputEvent(InputKind.MouseButton, Code: (m.Data >> 16) == 1 ? 3 : 4, Down: m.Message == NativeMessages.XDown),
                NativeMessages.Wheel => new InputEvent(InputKind.Wheel, X: (short)(m.Data >> 16)),
                NativeMessages.HWheel => new InputEvent(InputKind.Wheel, X: (short)(m.Data >> 16), Extended: true),
                _ => null,
            };
            if (e is { Kind: InputKind.MouseButton })
                _remoteButtons = e.Down ? _remoteButtons | (1 << e.Code) : _remoteButtons & ~(1 << e.Code);
            if (e is not null)
                Enqueue(new EventItem(e));
            return true;
        }
    }

    /// <summary>
    /// The scan code sent for a key. The two Shift keys are never extended (some keyboards report Right Shift
    /// as extended, and E0 36 is ignored by the other PC); a key with no scan code gets the one its virtual key
    /// maps to.
    /// </summary>
    private static (int Scan, bool Extended) KeyCode(HookedKey k)
    {
        if (k.VirtualKey == 0xA1) // VK_RSHIFT
            return (0x36, false);
        if (k.VirtualKey is 0xA0 or 0x10) // VK_LSHIFT, VK_SHIFT
            return (k.ScanCode == 0x36 ? 0x36 : 0x2A, false);
        if (k.ScanCode != 0)
            return (k.ScanCode, k.Extended);
        uint mapped = MapVirtualKeyW((uint)k.VirtualKey, 4 /* MAPVK_VK_TO_VSC_EX */);
        return ((int)(mapped & 0xFF), (mapped & 0xFF00) == 0xE000 || k.Extended);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint MapVirtualKeyW(uint code, uint mapType);

    private bool OnKey(HookedKey k)
    {
        if (k.Injected)
            return false;
        bool isModifier = k.VirtualKey is VkControl or VkLControl or VkRControl or VkMenu or VkLMenu or VkRMenu
                          or VkShift or VkLShift or VkRShift;
        string? cameBack = null;
        bool emergency = false;
        lock (_gate)
        {
            if (isModifier)
            {
                if (k.Down)
                    _modifiersDown.Add(k.VirtualKey);
                else
                    _modifiersDown.Remove(k.VirtualKey);
            }

            if (_logic.Remote is null)
            {
                if (k.Down)
                    _localDown.Add(k.VirtualKey);
                else
                    _localDown.Remove(k.VirtualKey);
                return false;
            }

            // Ctrl+Alt+Home: take the cursor back, whatever the other machine does.
            bool ctrl = _modifiersDown.Overlaps([VkControl, VkLControl, VkRControl]);
            bool alt = _modifiersDown.Overlaps([VkMenu, VkLMenu, VkRMenu]);
            if (k.Down && k.VirtualKey == VkHome && ctrl && alt)
            {
                emergency = _modifiersDown.Overlaps([VkShift, VkLShift, VkRShift]);
                cameBack = _logic.Remote;
                var (x, y) = _logic.ReturnHere();
                BackHere(x, y);
            }
            else if (!k.Down && _localDown.Remove(k.VirtualKey))
            {
                return false; // pressed here before the cursor left: its release belongs here too
            }
            else
            {
                var (scan, extended) = KeyCode(k);
                Enqueue(new EventItem(new InputEvent(InputKind.Key, Code: scan, Down: k.Down, Extended: extended)));
                return true;
            }
        }
        if (cameBack is not null)
            _remoteChanged(null);
        if (emergency)
            Emergency?.Invoke();
        return true;
    }

    /// <summary>The machine that had the cursor sent it back (it reached the edge facing this PC).</summary>
    public void OnLeave(string from, InputLeaveMessage leave)
    {
        lock (_gate)
        {
            if (_logic.Remote != from)
                return;
            switch (_logic.Back(leave.Fraction, leave.X, leave.Y))
            {
                case MouseDecision.Enter next:
                    // Straight on to another display placed on the desk (maybe of the same machine).
                    HoldDrag(from);
                    ResumeOrDrop(next.Machine);
                    _target = next.Machine;
                    Enqueue(new EnterItem(new InputEnterMessage(next.Side, next.Fraction, next.X, next.Y, next.Peers, next.Area, next.SpeedX, next.SpeedY, next.Holes, next.AreaDesk, HoldsDrag: true)));
                    Task.Run(() => _log($"[input] keyboard and mouse from {from} on to {next.Machine} at ({next.X}, {next.Y})"));
                    Mirror(next);
                    if (next.Machine != from)
                        _remoteChanged(next.Machine);
                    return;
                case MouseDecision.Here here:
                    HoldDrag(from);
                    _mirror.Clear();
                    PublishPointer();
                    Settle(_parkedX, _parkedY);
                    InputInjector.SetCursor(here.X, here.Y);
                    Pointer(hide: false);
                    Task.Run(() => _log($"[input] keyboard and mouse back from {from}, at ({here.X}, {here.Y})"));
                    break;
            }
        }
        _remoteChanged(null);
    }

    private void CameBack(string machine, string? reason)
    {
        if (reason is not null)
            _log(reason);
        lock (_gate)
        {
            _logic.ForceLocal();
            _mirror.Clear();
            PublishPointer();
        }
        Pointer(hide: false);
        _remoteChanged(null);
    }

    /// <summary>
    /// The cursor came back from <paramref name="machine"/> with buttons held there (a window being dragged): that
    /// machine keeps them held, and the drag goes on if the cursor goes back there before they are let go.
    /// </summary>
    private void HoldDrag(string machine)
    {
        if (_remoteButtons == 0)
            return;
        if (_heldOn is { } other && other != machine)
            Enqueue(new ReleaseItem(other));
        (_heldOn, _heldButtons, _remoteButtons) = (machine, _remoteButtons, 0);
        Task.Run(() => _log($"[input] back from {machine} mid-drag: kept held there"));
    }

    /// <summary>
    /// The cursor goes to <paramref name="machine"/>: a drag kept held there goes on; one kept held on another
    /// machine is let go there.
    /// </summary>
    private void ResumeOrDrop(string machine)
    {
        _remoteButtons = 0;
        if (_heldOn is not { } held)
            return;
        if (held == machine)
            _remoteButtons = _heldButtons;
        else
            Enqueue(new ReleaseItem(held));
        (_heldOn, _heldButtons) = (null, 0);
    }

    /// <summary>The button a hooked message lets go (0 left, 1 right, 2 middle, 3 X1, 4 X2), or null.</summary>
    private static int? ButtonUp(HookedMouse m) => m.Message switch
    {
        NativeMessages.LeftUp => 0,
        NativeMessages.RightUp => 1,
        NativeMessages.MiddleUp => 2,
        NativeMessages.XUp => (m.Data >> 16) == 1 ? 3 : 4,
        _ => null,
    };

    private void EnqueueMove(int dx, int dy)
    {
        if (_queue.Count > 0 && _queue[^1] is EventItem { Event: { Kind: InputKind.MouseMove } last })
            _queue[^1] = new EventItem(last with { X = last.X + dx, Y = last.Y + dy });
        else
            _queue.Add(new EventItem(new InputEvent(InputKind.MouseMove, X: dx, Y: dy)));
        _signal.Release();
    }

    private void Enqueue(Item item)
    {
        _queue.Add(item);
        _signal.Release();
    }

    private async Task SendLoopAsync()
    {
        var ct = _stop.Token;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await _signal.WaitAsync(TimeSpan.FromMilliseconds(500), ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            List<Item> items;
            string? target;
            long? seq = null;
            lock (_gate)
            {
                items = [.. _queue];
                _queue.Clear();
                target = _target;
                // Where the pointer copy is once this batch is played over there (see OnCursor).
                if (_mirror.Position is { } p && items.Any(i => i is EventItem { Event.Kind: InputKind.MouseMove }))
                {
                    seq = ++_seq;
                    _sentPositions.Enqueue((seq.Value, p.X, p.Y));
                    while (_sentPositions.Count > 256)
                        _sentPositions.Dequeue();
                }
            }
            if (target is null)
                continue;

            var session = _sessionOf(target);
            if (session is null)
            {
                if (_logic.Remote == target)
                    CameBack(target, L.T("The connection with {machine} was lost: the keyboard and mouse are back on this PC.", ("machine", target)));
                continue;
            }

            try
            {
                var events = new List<InputEvent>();
                foreach (var item in items)
                {
                    if (item is EventItem ev)
                    {
                        events.Add(ev.Event);
                        continue;
                    }
                    if (item is ReleaseItem { Machine: { } other } && other != target)
                    {
                        // A drag left held on a machine that no longer gets the items.
                        if (_sessionOf(other) is { } otherSession)
                        {
                            try
                            {
                                await otherSession.NotifyAsync(new InputReleaseMessage(), ct);
                            }
                            catch (ControlException)
                            {
                                // it lets go by itself when the connection drops
                            }
                        }
                        continue;
                    }
                    if (events.Count > 0)
                    {
                        await session.NotifyAsync(new InputEventsMessage([.. events]), ct);
                        events.Clear();
                    }
                    await session.NotifyAsync(item is EnterItem enter ? enter.Message : new InputReleaseMessage(), ct);
                }
                if (events.Count > 0)
                    await session.NotifyAsync(new InputEventsMessage(events, seq), ct);
                await Task.Delay(3, ct); // at most a few hundred messages a second; moves merge meanwhile
            }
            catch (ControlException)
            {
                CameBack(target, L.T("The connection with {machine} was lost: the keyboard and mouse are back on this PC.", ("machine", target)));
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    public void Dispose()
    {
        string? remote;
        lock (_gate)
            remote = _logic.Remote;
        if (remote is not null && _sessionOf(remote) is { } session)
            _ = session.NotifyAsync(new InputReleaseMessage());
        _watch.Dispose();
        _stuckWatch.Dispose();
        VideoWindow.ShowLocalCursor = false;
        _hook.Dispose();
        VideoWindow.PointerCorrected -= OnPointerCorrected;
        VideoWindow.ClearLocalPointer();
        Pointer(hide: false);
        _stop.Cancel();
        try
        {
            _sender.Wait(1000);
        }
        catch (AggregateException)
        {
        }
        _stop.Dispose();
    }
}
