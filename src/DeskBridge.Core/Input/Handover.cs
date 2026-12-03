using DeskBridge.Core.Model;
using DeskBridge.Core.Planning;

namespace DeskBridge.Core.Input;

/// <summary>What the coordinator does with a mouse move seen by its hook.</summary>
public abstract record MouseDecision
{
    /// <summary>Let it through: the cursor stays on this PC.</summary>
    public sealed record Pass : MouseDecision;

    /// <summary>
    /// The cursor crossed to <paramref name="Machine"/> at (<paramref name="X"/>, <paramref name="Y"/>) in that
    /// machine's own coordinates; <paramref name="Peers"/> are this PC's displays in those coordinates (where
    /// the cursor comes back). Swallow, and keep the local cursor parked at (ParkX, ParkY).
    /// </summary>
    /// <param name="Side">The direction it crossed in, and <paramref name="Fraction"/> along that edge (for older versions).</param>
    /// <param name="Area">Where the cursor may go over there; null: all that machine's displays.</param>
    /// <param name="SpeedX">Pixels there per pixel moved here (a display scaled up by Windows moves faster in pixels).</param>
    /// <param name="Holes">Parts of the area covered here by this PC's windows on top of the video (that machine's coordinates).</param>
    /// <param name="AreaDesk">Where each display of <paramref name="Area"/> is on this PC's desk (same order).</param>
    public sealed record Enter(string Machine, int X, int Y, IReadOnlyList<DisplayRect> Peers,
        PlacementSide Side, double Fraction, int ParkX, int ParkY, IReadOnlyList<DisplayRect>? Area = null,
        double SpeedX = 1, double SpeedY = 1, IReadOnlyList<DisplayRect>? Holes = null,
        IReadOnlyList<DisplayRect>? AreaDesk = null) : MouseDecision;

    /// <summary>The cursor is on another machine: swallow and send this relative move.</summary>
    public sealed record Forward(string Machine, int Dx, int Dy) : MouseDecision;

    /// <summary>The cursor came back to this PC: put it at (<paramref name="X"/>, <paramref name="Y"/>).</summary>
    public sealed record Here(int X, int Y) : MouseDecision;
}

/// <summary>
/// The coordinator's side of keyboard and mouse sharing, without any OS calls. Every machine's displays are
/// placed somewhere around this PC's (<see cref="InputLayout"/>); the cursor leaves this PC when it is pushed
/// past the edge of a display into another machine's, turns into relative moves while it is away, and comes
/// back at the point where it crosses into this PC's displays over there.
/// </summary>
public sealed class CoordinatorHandover
{
    private IReadOnlyList<DisplayRect> _displays;
    private IReadOnlyList<InputTarget> _targets;
    private InputTarget? _remote;
    private int _parkX, _parkY;

    /// <param name="displays">This PC's displays (physical pixels).</param>
    /// <param name="targets">Machines that can get the cursor, and where their displays are around this PC's.</param>
    public CoordinatorHandover(IReadOnlyList<DisplayRect> displays, IReadOnlyList<InputTarget> targets)
    {
        _displays = displays;
        _targets = targets;
    }

    /// <summary>The machine that has the cursor, or null while it is on this PC.</summary>
    public string? Remote => _remote?.Machine;

    public PlacementSide RemoteSide { get; private set; }

    public void Update(IReadOnlyList<DisplayRect> displays, IReadOnlyList<InputTarget> targets)
    {
        _displays = displays;
        _targets = targets;
        if (_remote is not null)
            // The same target (a machine can be reachable past an edge and through displays showing it); gone: back here.
            // A window of that machine it went into (an island) moves and changes size: any other way to that
            // machine keeps it there, the machine itself gives it back past the window's edge.
            _remote = targets.FirstOrDefault(t => t.SameAs(_remote))
                      ?? (_remote.Island ? targets.FirstOrDefault(t => t.Machine == _remote.Machine) : null);
    }

    /// <summary>
    /// Where this PC's own windows cover the displays that show other machines (asked for when the cursor goes
    /// over, so it can come back to them); null when nothing does.
    /// </summary>
    public Func<IReadOnlyList<DisplayRect>>? WindowsOverVideo { get; set; }

    /// <summary>Those covered parts, in that machine's coordinates (through each display showing it).</summary>
    private List<DisplayRect>? HolesOf(string machine)
    {
        if (WindowsOverVideo?.Invoke() is not { Count: > 0 } covered)
            return null;
        var holes = new List<DisplayRect>();
        foreach (var t in _targets.Where(t => t.Machine == machine && t.Lent is not null))
        {
            var l = t.Lent!.Value;
            foreach (var c in covered)
            {
                int left = Math.Max(c.X, l.X), top = Math.Max(c.Y, l.Y), right = Math.Min(c.Right, l.Right), bottom = Math.Min(c.Bottom, l.Bottom);
                if (right > left && bottom > top)
                    holes.Add(t.ToClient(new DisplayRect(left, top, right - left, bottom - top)));
            }
        }
        return holes.Count > 0 ? holes : null;
    }

    /// <summary>
    /// The machine that keeps buttons held for a drag (the cursor came back here mid-drag): over the whole picture
    /// of this PC it shows, the cursor goes back to it (<see cref="InputTarget.WhileDragging"/>).
    /// </summary>
    public string? DragHeldOn { get; set; }

    /// <summary>The point is on a display of this PC that shows another machine (not on one of its windows seen here).</summary>
    public bool IsOverLent(int x, int y) =>
        _targets.Any(t => t.Lent is { } l && !t.Island && x >= l.X && x < l.Right && y >= l.Y && y < l.Bottom);

    /// <param name="dragging">
    /// A mouse button is held on this PC (something is being dragged here): the cursor does not leave, so a window
    /// can be dragged across, or dropped on, a display that shows another machine.
    /// </param>
    public MouseDecision OnMouseMove(int x, int y, bool dragging = false)
    {
        if (_remote is { } remote)
        {
            int dx = x - _parkX, dy = y - _parkY;
            return dx == 0 && dy == 0 ? new MouseDecision.Pass() : new MouseDecision.Forward(remote.Machine, dx, dy);
        }
        if (_displays.Count == 0 || _targets.Count == 0 || dragging)
            return new MouseDecision.Pass();

        // A display that shows another machine's screen: that machine gets the cursor at the same spot.
        foreach (var target in _targets)
        {
            if (target.Lent is not { } lent || !(x >= lent.X && x < lent.Right && y >= lent.Y && y < lent.Bottom)
                || (target.WhileDragging && DragHeldOn != target.Machine))
                continue;
            var shown = target.Displays[0];
            var (ex, ey) = EdgeGeometry.ClampToDisplays(target.Displays, target.ToClient(x, y).X, target.ToClient(x, y).Y);
            // Parked in the middle of that display (hidden behind the video), far from any edge.
            (_parkX, _parkY) = (lent.X + lent.Width / 2, lent.Y + lent.Height / 2);
            _remote = target;
            RemoteSide = PlacementSide.Right;
            if (target.WhileDragging)
            {
                // Onto that machine's display that shows this one, the dragged window with it. Only that display: past
                // its edges the cursor comes back here (and on to that machine's display shown here, as usual), and
                // once let go, off its windows too.
                return new MouseDecision.Enter(target.Machine, ex, ey, PeersOf(target), PlacementSide.Right, 0.5, _parkX, _parkY,
                    [shown], 1 / target.ScaleX, 1 / target.ScaleY, null, [lent]);
            }
            return new MouseDecision.Enter(target.Machine, ex, ey, PeersOf(target), PlacementSide.Right, 0.5, _parkX, _parkY,
                AreaOf(target.Machine) ?? [shown], 1 / target.ScaleX, 1 / target.ScaleY, HolesOf(target.Machine),
                AreaDeskOf(target.Machine));
        }

        foreach (var (cx, cy) in Beyond(x, y))
        {
            if (InputLayout.Contains(_displays, cx, cy) || _targets.FirstOrDefault(t => t.Contains(cx, cy)) is not { } target)
                continue;

            // Where the cursor is on this PC, and the direction it is going out in.
            var (px, py) = EdgeGeometry.ClampToDisplays(_displays, x, y);
            int sx = Math.Sign(cx - px), sy = Math.Sign(cy - py);
            var side = sx > 0 ? PlacementSide.Right : sx < 0 ? PlacementSide.Left : sy < 0 ? PlacementSide.Above : PlacementSide.Below;
            // Parked just inside the edge, so the next moves outwards are still seen as moves.
            (_parkX, _parkY) = EdgeGeometry.ClampToDisplays(_displays, px - sx, py - sy);
            _remote = target;
            RemoteSide = side;

            var (tx, ty) = target.ToClient(cx, cy);
            var (ex, ey) = EdgeGeometry.ClampToDisplays(target.Displays, tx, ty);
            double fraction = EdgeGeometry.AtEdge(_displays, side, px, py) ? EdgeGeometry.Fraction(_displays, side, px, py) : 0.5;
            return new MouseDecision.Enter(target.Machine, ex, ey, PeersOf(target), side, fraction, _parkX, _parkY,
                target.Confine ? AreaOf(target.Machine) : null, 1 / target.ScaleX, 1 / target.ScaleY, HolesOf(target.Machine),
                target.Confine ? AreaDeskOf(target.Machine) : null);
        }
        return new MouseDecision.Pass();
    }

    /// <summary>
    /// The points just past the cursor that are not on this PC's displays: the cursor itself if the hook saw it
    /// off them, otherwise the next pixel out of each display edge it is touching.
    /// </summary>
    private IEnumerable<(int X, int Y)> Beyond(int x, int y)
    {
        var display = _displays.FirstOrDefault(d => x >= d.X && x < d.Right && y >= d.Y && y < d.Bottom);
        if (display == default)
        {
            yield return (x, y);
            yield break;
        }
        if (x == display.Right - 1) yield return (x + 1, y);
        if (x == display.X) yield return (x - 1, y);
        if (y == display.Bottom - 1) yield return (x, y + 1);
        if (y == display.Y) yield return (x, y - 1);
    }

    /// <summary>
    /// Where the cursor may leave to from <paramref name="target"/>, in that machine's coordinates: this PC's
    /// displays and every other display placed on the desk (the machine's own other displays included).
    /// </summary>
    private List<DisplayRect> PeersOf(InputTarget target) =>
        _displays
            .Concat(_targets.Where(t => t.Lent is null && t.Machine != target.Machine).SelectMany(t => t.Placed))
            .Select(target.ToClient)
            .ToList();

    /// <summary>
    /// Every display of that machine used from here (placed on the desk or shown on a display here): over there
    /// the cursor moves freely between them, as that machine's own desktop has them (dragging windows across too).
    /// </summary>
    private List<DisplayRect>? AreaOf(string machine)
    {
        var area = AreaPairs(machine).Select(p => p.Display).ToList();
        return area.Count > 0 ? area : null;
    }

    /// <summary>
    /// Where each display of <see cref="AreaOf"/> is on this PC's desk (same order): over there the cursor goes
    /// from one to another as they touch on the desk, not as that machine's own desktop has them (its displays
    /// can have very different pixel sizes there).
    /// </summary>
    private List<DisplayRect>? AreaDeskOf(string machine)
    {
        var desk = AreaPairs(machine).Select(p => p.Desk).ToList();
        return desk.Count > 0 ? desk : null;
    }

    private IEnumerable<(DisplayRect Display, DisplayRect Desk)> AreaPairs(string machine) =>
        _targets.Where(t => t.Machine == machine && (t.Confine || t.Lent is not null) && !t.WhileDragging)
            .SelectMany(t => t.Displays.Select(d => (Display: d, Desk: t.Lent ?? t.ToDesk(d))))
            .DistinctBy(p => p.Display);

    /// <summary>
    /// The other machine sent the cursor back at (<paramref name="x"/>, <paramref name="y"/>) in its own
    /// coordinates (or, from older versions, at <paramref name="fraction"/> along the edge): it lands on this PC
    /// (<see cref="MouseDecision.Here"/>) or, when that point is on another display placed on the desk, goes
    /// straight on to it (<see cref="MouseDecision.Enter"/>).
    /// </summary>
    public MouseDecision Back(double fraction, int? x = null, int? y = null)
    {
        var remote = _remote;
        _remote = null;
        if (remote is null || x is not { } rx || y is not { } ry)
        {
            var (ex, ey) = EdgeGeometry.PointOnEdge(_displays, RemoteSide, fraction, inset: 2);
            return new MouseDecision.Here(ex, ey);
        }

        // Left one of that machine's windows over this PC's picture there (an island): back onto that picture, mapped
        // through it (the whole display over there shows it, at its scale), when the point is still on it.
        // On that machine's display that shows this PC (it knows where it draws the picture): through that picture.
        // Both only when the cursor went over there through one of them. From another display of that machine the
        // point is past it, on a display of this PC its sums place there, even if that point is on the picture over
        // there too (down from the display showing the laptop onto this PC's virtual display below it, which the
        // laptop panel shows: through the panel's 2/3, each trip down and up again moved the cursor a third of the
        // way to the left edge of that display).
        var island = !remote.Island ? null
            : _targets.FirstOrDefault(t => t.WhileDragging && remote.WhileDragging && t.Machine == remote.Machine
                                           && InputLayout.Contains(t.Displays, rx, ry))
              ?? _targets.FirstOrDefault(t => t.Island && !t.WhileDragging && t.Machine == remote.Machine && t.Lent is { } l
            && _displays.Any(d => d.X <= l.X && d.Y <= l.Y && d.Right >= l.Right && d.Bottom >= l.Bottom
                                  && Inside(d, t.ToDesk(rx, ry))));
        // Mapped back through the display of that machine it left from (each has its own place and scale here).
        // Never through another of its windows seen here: their scale only holds over them (a sliver of a window
        // at the top of the laptop panel sent the cursor coming back from a hole far off, a bit further each time).
        var from = island ?? _targets
            .Where(t => t.Machine == remote.Machine && (t.Confine || t.Lent is not null) && (!t.Island || t.SameAs(remote)))
            // Not one the point is inside: that machine sent the cursor back instead of moving it there, so it left
            // from another one (e.g. past the right edge of the display shown on the coordinator's display 3, into
            // the machine's own next virtual display, which is shown on a tablet below display 3 on the desk).
            .OrderBy(t => t.Displays.Any(d => rx >= d.X && rx < d.Right && ry >= d.Y && ry < d.Bottom) ? 1 : 0)
            .ThenBy(t => t.Displays.Min(d => Distance(d, rx, ry)))
            .ThenBy(t => t.Lent is null) // on a display shown here (a window over the video there): through that one
            .ThenBy(t => t.Island) // not through a window of it seen here, past its edge
            .FirstOrDefault() ?? remote;
        var (dx, dy) = from.ToDesk(rx, ry);
        if (!InputLayout.Contains(_displays, dx, dy)
            && _targets.FirstOrDefault(t => t.Lent is null && t.Machine != remote.Machine && t.Contains(dx, dy)) is { } next)
        {
            _remote = next;
            var (cx, cy) = next.ToClient(dx, dy);
            var (nx, ny) = EdgeGeometry.ClampToDisplays(next.Displays, cx, cy);
            return new MouseDecision.Enter(next.Machine, nx, ny, PeersOf(next), RemoteSide, 0.5, _parkX, _parkY,
                next.Confine ? AreaOf(next.Machine) : null, 1 / next.ScaleX, 1 / next.ScaleY, HolesOf(next.Machine),
                next.Confine ? AreaDeskOf(next.Machine) : null);
        }
        var (hx, hy) = EdgeGeometry.ClampToDisplays(_displays, dx, dy);
        var (lx, ly) = AwayFrom(remote.Machine, hx, hy);
        return new MouseDecision.Here(lx, ly);
    }

    /// <summary>
    /// Where the cursor lands when it comes back from <paramref name="machine"/> near (<paramref name="x"/>,
    /// <paramref name="y"/>): not on a pixel, nor next to one, that hands it straight back to that machine (the
    /// edge row facing it, or a display or window of it shown here). Back on the edge row, a slow move along or
    /// away from it (moves of a pixel, often with no step across) sent the cursor over again, and the next step
    /// back brought it here again: it shook in place without getting anywhere. The point that hands it back can
    /// also be the one it came back to, rounded through a scaled picture (a window of a 2880-pixel laptop seen on
    /// a 1920-pixel display).
    /// </summary>
    private (int X, int Y) AwayFrom(string machine, int x, int y)
    {
        var covered = WindowsOverVideo?.Invoke();
        if (!NearCrossing(machine, x, y, covered))
            return (x, y);
        for (int r = 1; r <= 24; r++)
        {
            (int X, int Y)? best = null;
            long bestDistance = long.MaxValue;
            for (int oy = -r; oy <= r; oy++)
            {
                for (int ox = -r; ox <= r; ox++)
                {
                    if (Math.Max(Math.Abs(ox), Math.Abs(oy)) != r)
                        continue; // the ring at distance r only
                    int px = x + ox, py = y + oy;
                    long distance = (long)ox * ox + (long)oy * oy;
                    if (distance >= bestDistance || !InputLayout.Contains(_displays, px, py) || NearCrossing(machine, px, py, covered))
                        continue;
                    (best, bestDistance) = ((px, py), distance);
                }
            }
            if (best is { } found)
                return found;
        }
        return (x, y);
    }

    /// <summary>The point, or one next to it, hands the cursor to <paramref name="machine"/> (see <see cref="AwayFrom"/>).</summary>
    private bool NearCrossing(string machine, int x, int y, IReadOnlyList<DisplayRect>? covered)
    {
        for (int oy = -1; oy <= 1; oy++)
            for (int ox = -1; ox <= 1; ox++)
                if (CrossesTo(x + ox, y + oy, covered) == machine)
                    return true;
        return false;
    }

    /// <summary>
    /// The machine a move to (<paramref name="x"/>, <paramref name="y"/>) hands the cursor to, as
    /// <see cref="OnMouseMove"/> does (without a drag held anywhere), or null. A point over this PC's own windows on
    /// top of the video (<paramref name="covered"/>) stays here.
    /// </summary>
    private string? CrossesTo(int x, int y, IReadOnlyList<DisplayRect>? covered)
    {
        foreach (var t in _targets)
        {
            if (t.WhileDragging || t.Lent is not { } l || !Inside(l, (x, y)))
                continue;
            if (!t.Island && covered is not null && covered.Any(c => Inside(c, (x, y))))
                continue;
            return t.Machine;
        }
        foreach (var (cx, cy) in Beyond(x, y))
        {
            if (!InputLayout.Contains(_displays, cx, cy) && _targets.FirstOrDefault(t => t.Contains(cx, cy)) is { } target)
                return target.Machine;
        }
        return null;
    }

    /// <summary>Where the cursor lands here when it comes back (tests and older callers; never goes on elsewhere).</summary>
    public (int X, int Y) Return(double fraction, int? x = null, int? y = null) =>
        Back(fraction, x, y) switch
        {
            MouseDecision.Here here => (here.X, here.Y),
            MouseDecision.Enter enter => (enter.X, enter.Y),
            _ => (0, 0),
        };

    private static bool Inside(DisplayRect d, (int X, int Y) p) => p.X >= d.X && p.X < d.Right && p.Y >= d.Y && p.Y < d.Bottom;

    private static long Distance(DisplayRect d, int x, int y)
    {
        long dx = x < d.X ? d.X - x : x >= d.Right ? x - d.Right + 1 : 0;
        long dy = y < d.Y ? d.Y - y : y >= d.Bottom ? y - d.Bottom + 1 : 0;
        return dx * dx + dy * dy;
    }

    /// <summary>
    /// The cursor is at (<paramref name="x"/>, <paramref name="y"/>) over there (that machine's coordinates, as the
    /// pointer copy has it) and a window of this PC is on top of the video at that spot (<paramref name="covered"/>,
    /// this PC's coordinates): it comes back here, onto that window. The other machine only knows the windows that
    /// were there when the cursor went (<see cref="MouseDecision.Enter.Holes"/>): one opened or moved there since,
    /// say a window this PC opens on the display under the cursor, could not be used until the cursor left the
    /// display and came back. Null: it stays over there.
    /// </summary>
    public MouseDecision.Here? OntoWindowHere(int x, int y, IReadOnlyList<DisplayRect> covered)
    {
        if (_remote is not { } remote || covered.Count == 0)
            return null;
        foreach (var t in _targets)
        {
            if (t.Machine != remote.Machine || t.Island || t.WhileDragging || t.Lent is not { } l || !Inside(t.Displays[0], (x, y)))
                continue;
            var (dx, dy) = t.ToDesk(x, y);
            if (!Inside(l, (dx, dy)) || !covered.Any(c => Inside(c, (dx, dy))))
                continue;
            _remote = null;
            return new MouseDecision.Here(dx, dy);
        }
        return null;
    }

    /// <summary>Takes the cursor back by hand (hotkey): it reappears where it left.</summary>
    public (int X, int Y) ReturnHere()
    {
        _remote = null;
        return (_parkX, _parkY);
    }

    /// <summary>Takes the cursor back without the other machine (connection lost).</summary>
    public void ForceLocal() => _remote = null;
}

/// <summary>What the machine that gets the cursor does with a relative move.</summary>
/// <param name="X">Where the cursor goes (or, when it <paramref name="Left"/>, where it crossed, in this machine's coordinates).</param>
public readonly record struct ClientMove(int X, int Y, bool Left, double Fraction);

/// <summary>
/// The other side: where the cursor enters, where each relative move takes it (kept on the displays), and
/// when it leaves back into the coordinator's displays.
/// </summary>
public static class ClientHandover
{
    /// <summary>Older coordinators: enters through the edge facing the coordinator.</summary>
    /// <param name="side">Where this machine is relative to the coordinator; the cursor enters through the opposite edge.</param>
    public static (int X, int Y) Enter(IReadOnlyList<DisplayRect> displays, PlacementSide side, double fraction) =>
        EdgeGeometry.PointOnEdge(displays, EdgeGeometry.Opposite(side), fraction, inset: 1);

    /// <summary>
    /// A relative move when the coordinator's displays are known in this machine's coordinates
    /// (<paramref name="peers"/>): the cursor leaves when it is pushed into one of them.
    /// </summary>
    /// <param name="holes">Parts of the displays the coordinator keeps (its windows over the video): entering one leaves.</param>
    /// <param name="desk">
    /// Where each of <paramref name="displays"/> is on the coordinator's desk (same order): going from one to
    /// another follows the desk, so the cursor comes out where it went in as seen on the desk.
    /// </param>
    /// <param name="dragging">
    /// A mouse button is held here (a window being dragged): pushed past an edge into nothing (no display of
    /// the coordinator or of this machine there on the desk), the cursor jumps to the nearest display of this
    /// machine that way instead of stopping, so a drag can go between displays that do not touch.
    /// </param>
    public static ClientMove Move(IReadOnlyList<DisplayRect> displays, IReadOnlyList<DisplayRect> peers, int fromX, int fromY, int dx, int dy,
        IReadOnlyList<DisplayRect>? holes = null, IReadOnlyList<DisplayRect>? desk = null, bool dragging = false)
    {
        int x = fromX + dx, y = fromY + dy;
        if (holes is not null && InputLayout.Contains(holes, x, y) && !InputLayout.Contains(holes, fromX, fromY))
            return new ClientMove(x, y, true, 0.5);

        if (desk is not null && desk.Count == displays.Count)
        {
            int from = IndexAt(displays, fromX, fromY);
            if (from >= 0 && !Inside(displays[from], x, y))
            {
                // Out of the display it was on: where that point is on the desk, and the display there.
                var (a, ad) = (displays[from], desk[from]);
                double qx = ad.X + (x - a.X) * (double)ad.Width / a.Width, qy = ad.Y + (y - a.Y) * (double)ad.Height / a.Height;
                int to = IndexAt(desk, (int)Math.Floor(qx), (int)Math.Floor(qy));
                if (to >= 0 && to != from)
                {
                    var (b, bd) = (displays[to], desk[to]);
                    int bx = b.X + (int)Math.Floor((qx - bd.X) * b.Width / bd.Width), by = b.Y + (int)Math.Floor((qy - bd.Y) * b.Height / bd.Height);
                    return new ClientMove(Math.Clamp(bx, b.X, b.Right - 1), Math.Clamp(by, b.Y, b.Bottom - 1), false, 0);
                }
                if (dragging && !InputLayout.Contains(peers, x, y) && JumpTarget(desk, from, qx, qy) is int jump)
                {
                    // Across the gap: the nearest point of that display on the desk.
                    var (b, bd) = (displays[jump], desk[jump]);
                    double px = Math.Clamp(qx, bd.X, bd.Right - 1), py = Math.Clamp(qy, bd.Y, bd.Bottom - 1);
                    int bx = b.X + (int)Math.Floor((px - bd.X) * b.Width / bd.Width), by = b.Y + (int)Math.Floor((py - bd.Y) * b.Height / bd.Height);
                    return new ClientMove(Math.Clamp(bx, b.X, b.Right - 1), Math.Clamp(by, b.Y, b.Bottom - 1), false, 0);
                }
                // Nothing of this machine there on the desk: not onto its other displays as its own desktop has them.
                displays = [a];
            }
        }

        if (InputLayout.Contains(displays, x, y))
            return new ClientMove(x, y, false, 0);
        if (InputLayout.Contains(peers, x, y))
            return new ClientMove(x, y, true, 0.5);

        // Off both: stopped at the edge here, unless one direction of the move alone reaches the coordinator
        // (going diagonally past a corner).
        var (nx, ny) = EdgeGeometry.ClampToDisplays(displays, x, y);
        if (nx != x && InputLayout.Contains(peers, x, ny))
            return new ClientMove(x, ny, true, 0.5);
        if (ny != y && InputLayout.Contains(peers, nx, y))
            return new ClientMove(nx, y, true, 0.5);
        return new ClientMove(nx, ny, false, 0);
    }

    private static bool Inside(DisplayRect d, int x, int y) => x >= d.X && x < d.Right && y >= d.Y && y < d.Bottom;

    /// <summary>
    /// The display on the desk nearest to (<paramref name="qx"/>, <paramref name="qy"/>) that lies wholly past an
    /// edge of display <paramref name="from"/> the point went out of (below it when pushed down, and so on), or null.
    /// </summary>
    private static int? JumpTarget(IReadOnlyList<DisplayRect> desk, int from, double qx, double qy)
    {
        var a = desk[from];
        int? best = null;
        double bestDistance = double.MaxValue;
        for (int i = 0; i < desk.Count; i++)
        {
            var d = desk[i];
            bool beyond = (qx >= a.Right && d.X >= a.Right) || (qx < a.X && d.Right <= a.X)
                          || (qy >= a.Bottom && d.Y >= a.Bottom) || (qy < a.Y && d.Bottom <= a.Y);
            if (i == from || !beyond)
                continue;
            double ex = qx < d.X ? d.X - qx : qx >= d.Right ? qx - d.Right + 1 : 0;
            double ey = qy < d.Y ? d.Y - qy : qy >= d.Bottom ? qy - d.Bottom + 1 : 0;
            double distance = ex * ex + ey * ey;
            if (distance < bestDistance)
                (best, bestDistance) = (i, distance);
        }
        return best;
    }

    private static int IndexAt(IReadOnlyList<DisplayRect> displays, int x, int y)
    {
        for (int i = 0; i < displays.Count; i++)
            if (Inside(displays[i], x, y))
                return i;
        return -1;
    }

    /// <summary>Older coordinators: leaves back through the edge facing the coordinator.</summary>
    public static ClientMove Move(IReadOnlyList<DisplayRect> displays, PlacementSide side, int fromX, int fromY, int dx, int dy)
    {
        int x = fromX + dx, y = fromY + dy;
        var back = EdgeGeometry.Opposite(side);
        int edge = EdgeGeometry.OuterEdge(displays, back);
        bool beyond = back switch
        {
            PlacementSide.Left => x < edge,
            PlacementSide.Right => x > edge,
            PlacementSide.Above => y < edge,
            _ => y > edge,
        };
        if (beyond)
        {
            // Measured where it crossed, kept within the edge's own span.
            var (cx, cy) = back is PlacementSide.Left or PlacementSide.Right ? (edge, y) : (x, edge);
            return new ClientMove(cx, cy, true, EdgeGeometry.Fraction(displays, back, cx, cy));
        }
        var (nx, ny) = EdgeGeometry.ClampToDisplays(displays, x, y);
        return new ClientMove(nx, ny, false, 0);
    }
}
