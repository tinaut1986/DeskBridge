using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using DeskBridge.Core.Abstractions;
using DeskBridge.Core.Model;

namespace DeskBridge.Platform.Windows.VirtualDisplays;

/// <summary>
/// Virtual monitors through the "Virtual Display Driver" (MttVDD, github.com/VirtualDrivers/Virtual-Display-Driver,
/// MIT, signed; install with <c>winget install --id=VirtualDrivers.Virtual-Display-Driver -e</c>). The driver
/// takes a monitor count over its named pipe; each monitor is then given the planned mode and position with
/// the Windows display settings API. Without the driver, every planned virtual display falls back to this
/// PC's main display (so streaming can still be tried).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class MttVirtualDisplays(Action<string> log) : IVirtualDisplayDriver
{
    private const string PipeName = "MTTVirtualDisplayPipe";

    /// <summary>Where each planned virtual display ended up (its top-left corner in this PC's desktop), by key.</summary>
    public static ConcurrentDictionary<string, (int X, int Y)> Placed { get; } = new();

    /// <summary>The monitor (a \\.\DISPLAYn name) of each planned virtual display, by key.</summary>
    private static ConcurrentDictionary<string, string> PlacedDevices { get; } = new();

    /// <summary>
    /// Where the planned virtual display <paramref name="key"/> ("machine/vN") is: as placed when the profile was
    /// applied, or else the N-th of the driver's monitors on the desktop (after a restart of the app, for example).
    /// </summary>
    public static (int X, int Y)? Find(string key)
    {
        // Where its monitor is now: the whole desktop moves when the primary display changes (after the profile
        // placed it), so the position it was given may be stale.
        if (PlacedDevices.TryGetValue(key, out var device) && IsAttached(device))
        {
            var now = new DevMode { Size = (ushort)Marshal.SizeOf<DevMode>() };
            if (EnumDisplaySettingsW(device, EnumCurrentSettings, ref now))
                return (now.PositionX, now.PositionY);
        }
        if (Placed.TryGetValue(key, out var placed))
            return placed;
        int slash = key.LastIndexOf("/v", StringComparison.Ordinal);
        if (slash < 0 || !int.TryParse(key[(slash + 2)..], out int n) || n < 1)
            return null;
        var attached = VirtualMonitors().Where(IsAttached).ToList();
        if (attached.Count < n)
            return null;
        var mode = new DevMode { Size = (ushort)Marshal.SizeOf<DevMode>() };
        return EnumDisplaySettingsW(attached[n - 1], EnumCurrentSettings, ref mode) ? (mode.PositionX, mode.PositionY) : null;
    }

    /// <summary>
    /// True when the driver's pipe takes a connection (some versions do not answer PING, so the connection itself
    /// is the sign that the driver is installed and running).
    /// </summary>
    public static bool IsInstalled()
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut);
            pipe.Connect(1500);
            return true;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public async Task SetDisplaysAsync(IReadOnlyList<VirtualDisplaySpec> displays, CancellationToken ct = default)
    {
        Placed.Clear();
        PlacedDevices.Clear();
        bool installed = await Task.Run(IsInstalled, ct), started = false;
        if (!installed && displays.Count > 0 && await Task.Run(() => EnableDisabledDriver(log, () => PrepareStart(displays)), ct))
        {
            for (int i = 0; i < 20 && !(installed = await Task.Run(IsInstalled, ct)); i++)
                await Task.Delay(500, ct);
            log(installed ? "[virtual displays] the Virtual Display Driver is enabled again"
                          : "[virtual displays] the Virtual Display Driver did not answer after enabling it");
            if (installed)
                TryDelete(DisabledMarkPath);
            started = installed;
        }
        if (!installed && displays.Count > 0 && await Task.Run(() => RestartStoppedDriver(() => PrepareStart(displays)), ct))
        {
            for (int i = 0; i < 20 && !(installed = await Task.Run(IsInstalled, ct)); i++)
                await Task.Delay(500, ct);
            log(installed ? "[virtual displays] the Virtual Display Driver is running again"
                          : "[virtual displays] the Virtual Display Driver did not come back after restarting it");
            started = installed;
        }
        if (!installed)
        {
            if (displays.Count > 0)
            {
                var device = await Task.Run(SafeFindDevice, ct);
                string why = device is null ? "is not installed"
                    : !device.Present ? $"is installed but Windows did not start its device ({device}); "
                        + "if it stays so, remove that device (pnputil /remove-device) and install the driver again"
                    : $"does not answer ({device})";
                log($"[virtual displays] the Virtual Display Driver {why}: {displays.Count} planned virtual display(s) "
                    + "will show this PC's main display instead");
                foreach (var d in displays)
                    Placed[d.Key] = (0, 0);
            }
            return;
        }

        if (displays.Count > 0 && Input.PointerOverlay.Needed)
        {
            // A Remote Desktop session only gets Remote Desktop's own displays: virtual monitors appear on this PC's
            // own (console) session, once the remote one is handed back to it (tscon <session> /dest:console).
            log("[virtual displays] this is a Remote Desktop session, where Windows shows no virtual monitors: "
                + "its main display is sent instead until the session is back on this PC's own screen");
            foreach (var d in displays)
                Placed[d.Key] = (0, 0);
            return;
        }

        // Every SETDISPLAYCOUNT reloads the driver, and a few reloads in a row can leave it stopped with a problem
        // (code 43, seen going from one monitor to none and back): only when it needs more monitors than it has.
        // With none needed they are only taken off the desktop (they stay with the driver, ready for the next
        // profile). With fewer but some needed, the count goes down to that: a monitor taken off the desktop is still
        // listed by Windows' display settings (at the driver's 800x600), as if a display were left over.
        // A size the driver does not list cannot be given to its monitors (e.g. a laptop's 2880x1800): added to its
        // settings once, then the driver is reloaded to read them.
        // A driver just started answers before its monitors are there. Counted then, there were none, and it was asked
        // for the one it was about to add: that reload made it crash. It was started with the right count
        // (PrepareStart), so its monitors only have to be waited for. A moment too when it already answered: it may
        // have been started just now from somewhere else (its banner, Device Manager).
        for (int i = 0; i < (started ? 40 : 8) && VirtualMonitors().Count < displays.Count; i++)
            await Task.Delay(250, ct);
        bool reload = await Task.Run(() => AddMissingResolutions(displays), ct);
        int have = VirtualMonitors().Count;
        int want = displays.Count == 0 ? have : displays.Count;
        bool recount = want != have;
        if ((reload || recount) && Send($"SETDISPLAYCOUNT {want}", wantReply: false) is null)
        {
            log("[virtual displays] the Virtual Display Driver did not take the new monitor count");
            return;
        }
        if (want < have)
            log($"[virtual displays] {have - want} virtual monitor(s) no profile display needs: the driver keeps {want}");
        if (reload || want < have)
            await Task.Delay(2000, ct); // its monitors go away and come back (with new names) as it reloads
        if (displays.Count == 0)
        {
            await DetachLeftOversAsync(0, ct);
            log("[virtual displays] none");
            return;
        }

        // The new monitors take a moment to appear.
        List<string> devices = [];
        for (int i = 0; i < 60 && (devices = VirtualMonitors()).Count < displays.Count; i++)
            await Task.Delay(250, ct);
        if (devices.Count < displays.Count)
        {
            log($"[virtual displays] only {devices.Count} of {displays.Count} virtual monitors appeared");
            return;
        }

        // A virtual monitor that is Windows' primary display (a profile made it so) cannot be moved away from (0,0):
        // its whole new mode was refused and it stayed at the driver's default (800x600). A physical display of this
        // PC is made primary first; the profile makes the virtual one primary again once it is in place.
        var detailed = WindowsDisplayDetector.DetectDetailed(includeVirtual: true);
        if (detailed.FirstOrDefault(d => d.IsPrimary) is { } primary && devices.Contains(primary.DeviceName)
            && detailed.FirstOrDefault(d => !devices.Contains(d.DeviceName)) is { } physical)
        {
            log($"[virtual displays] {primary.DeviceName} is the primary display: display {physical.Config.Id} is made primary while they are set up");
            WindowsDisplayDetector.MakePrimary(physical.Config.Id, log);
        }

        // A monitor that is not part of the desktop cannot be given a mode directly: extend the desktop onto
        // every connected display first, as Windows' display settings do.
        if (devices.Take(displays.Count).Any(d => !IsAttached(d)))
        {
            int extended = SetDisplayConfig(0, 0, 0, 0, SdcApply | SdcTopologyExtend);
            if (extended != 0)
                log($"[virtual displays] extending the desktop onto the virtual monitors failed ({extended})");
            await Task.Delay(1000, ct);
        }

        // A driver just enabled again (or reloaded) may not list its sizes yet: a mode it refuses is asked again a
        // few times, a second apart, before giving up (then the profile shows the main display instead).
        List<int> refused = [], refusedBefore = [];
        for (int attempt = 0; attempt < 5; attempt++)
        {
            if (attempt > 0)
            {
                await Task.Delay(1000, ct);
                var again = VirtualMonitors(); // their names may change as the driver settles
                if (again.Count >= displays.Count)
                    devices = again;
            }
            refused.Clear();
            foreach (int i in attempt == 0 ? Enumerable.Range(0, displays.Count) : refusedBefore)
                if (SetMode(i, last: attempt == 4) != 0)
                    refused.Add(i);
            ChangeDisplaySettingsExW(null, 0, 0, 0, 0); // apply everything at once
            if (refused.Count == 0)
            {
                if (attempt > 0)
                    log($"[virtual displays] the virtual monitors took their modes at attempt {attempt + 1}");
                break;
            }
            refusedBefore = [.. refused];
        }

        int SetMode(int i, bool last)
        {
            var spec = displays[i];
            var mode = new DevMode
            {
                Size = (ushort)Marshal.SizeOf<DevMode>(),
                Fields = DmPelsWidth | DmPelsHeight | DmDisplayFrequency | DmPosition,
                PelsWidth = (uint)spec.Width,
                PelsHeight = (uint)spec.Height,
                DisplayFrequency = (uint)spec.RefreshHz,
                PositionX = spec.X,
                PositionY = spec.Y,
            };
            int result = ChangeDisplaySettingsExW(devices[i], ref mode, 0, CdsUpdateRegistry | CdsNoReset, 0);
            if (result != 0)
            {
                // Not every refresh rate is in the driver's list: let Windows pick one for that size.
                mode.Fields &= ~DmDisplayFrequency;
                result = ChangeDisplaySettingsExW(devices[i], ref mode, 0, CdsUpdateRegistry | CdsNoReset, 0);
            }
            if (result != 0 && last && ClosestMode(devices[i], spec.Width, spec.Height) is { } closest)
            {
                // Still not a size it has, after the last wait: the nearest one it has, so it is a display of its own
                // (extended), not a copy of the main one.
                mode.PelsWidth = closest.Width;
                mode.PelsHeight = closest.Height;
                result = ChangeDisplaySettingsExW(devices[i], ref mode, 0, CdsUpdateRegistry | CdsNoReset, 0);
                if (result == 0)
                    log($"[virtual displays] {devices[i]}: {spec.Width}x{spec.Height} is not one of its sizes; {closest.Width}x{closest.Height} instead");
            }
            if (result != 0)
                log(last ? $"[virtual displays] {devices[i]}: mode {spec.Width}x{spec.Height}@{spec.RefreshHz} refused ({result})"
                         : $"[virtual displays] {devices[i]}: mode {spec.Width}x{spec.Height}@{spec.RefreshHz} refused ({result}), trying again");
            return result;
        }
        await DetachLeftOversAsync(displays.Count, ct);

        for (int i = 0; i < displays.Count; i++)
        {
            var current = new DevMode { Size = (ushort)Marshal.SizeOf<DevMode>() };
            if (EnumDisplaySettingsW(devices[i], EnumCurrentSettings, ref current))
            {
                Placed[displays[i].Key] = (current.PositionX, current.PositionY);
                PlacedDevices[displays[i].Key] = devices[i];
                log($"[virtual displays] {displays[i].Key} = {devices[i]} {current.PelsWidth}x{current.PelsHeight}@{current.DisplayFrequency} at ({current.PositionX},{current.PositionY})");
            }
        }
    }

    public Task RemoveAllAsync(CancellationToken ct = default) => Task.Run(() => RemoveAll(log), ct);

    /// <summary>
    /// The driver keeps no monitors at all (see <see cref="IVirtualDisplayDriver.RemoveAllAsync"/>): a virtual one
    /// that is the primary display gives that to a physical one first (Windows keeps its primary display on the
    /// desktop), they are taken off the desktop, the driver's count goes to zero and its device is disabled
    /// (<see cref="DisableDriver"/>), which Windows keeps across restarts. Taken off the desktop only, they stayed
    /// with the driver: still listed in Windows' display settings, and a PC switched off with one of them as its primary display started with nothing on its own screen.
    /// Synchronous, so it can run while Windows is shutting down; it does not wait for the driver to reload.
    /// </summary>
    public static void RemoveAll(Action<string> log)
    {
        Placed.Clear();
        PlacedDevices.Clear();
        var monitors = VirtualMonitors();
        if (monitors.Count == 0 || !IsInstalled())
            return;
        var detailed = WindowsDisplayDetector.DetectDetailed(includeVirtual: true);
        if (detailed.FirstOrDefault(d => d.IsPrimary) is { } primary && monitors.Contains(primary.DeviceName)
            && detailed.FirstOrDefault(d => !monitors.Contains(d.DeviceName)) is { } physical)
        {
            log($"[virtual displays] {primary.DeviceName} is the primary display: display {physical.Config.Id} is made primary before they go");
            WindowsDisplayDetector.MakePrimary(physical.Config.Id, log);
        }
        new MttVirtualDisplays(log).DetachAll(monitors.Where(IsAttached).ToList());
        // Disabling the driver takes its monitors away on its own. A count of zero first reloads it, which can make
        // it crash or stop answering: only when it cannot be disabled.
        if (DisableDriver(log))
        {
            log($"[virtual displays] removed ({monitors.Count}): only the physical displays are left, until a profile needs them again");
            return;
        }
        if (Send("SETDISPLAYCOUNT 0", wantReply: false) is null)
        {
            log("[virtual displays] the Virtual Display Driver did not take the new monitor count");
            return;
        }
        log($"[virtual displays] removed ({monitors.Count}): only the physical displays are left, until a profile needs them again");
    }

    /// <summary>Whether the driver has monitors, on the desktop or kept aside (left over from a previous run, for example).</summary>
    public static bool HasMonitors() => VirtualMonitors().Count > 0;

    /// <summary>Whether any of the driver's monitors is part of the desktop.</summary>
    public static bool HasAttachedMonitors() => VirtualMonitors().Any(IsAttached);

    /// <summary>
    /// Windows is shutting down: the driver is disabled before anything else (or, when it cannot be, its count goes
    /// to zero), with no display change of this process (each one waits for every window to hear of it, which can
    /// last until Windows ends the process, and that left the virtual monitors for the next start). Its monitors go
    /// away as if they were unplugged, and Windows puts the saved arrangement of the remaining displays back. True
    /// when it was done.
    /// </summary>
    public static bool RemoveAllNow(Action<string> log)
    {
        Placed.Clear();
        PlacedDevices.Clear();
        var monitors = VirtualMonitors();
        if (monitors.Count == 0)
            return false;
        if (DisableDriver(log, waitMs: 5000))
        {
            log($"[virtual displays] removed ({monitors.Count}) before Windows shuts down");
            return true;
        }
        if (Send("SETDISPLAYCOUNT 0", wantReply: false) is null)
        {
            log("[virtual displays] the Virtual Display Driver did not take the new monitor count");
            return false;
        }
        log($"[virtual displays] removed ({monitors.Count}) before Windows shuts down");
        return true;
    }

    /// <summary>
    /// Marks that DeskBridge disabled the driver's device (so it enables it again, and only then: a device someone
    /// disabled by hand stays as it is).
    /// </summary>
    private static string DisabledMarkPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeskBridge", "virtual-display-driver-disabled");

    private static bool IsElevated()
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        return new System.Security.Principal.WindowsPrincipal(identity).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    }

    /// <summary>
    /// Disables the driver's device, which Windows keeps across restarts: the count alone is not enough, as the
    /// driver starts with at least one monitor (a count of 0 in its settings is read as 1), so after a restart
    /// without DeskBridge running, a virtual monitor nobody shows was back on the desktop (the cursor and windows
    /// could go there, and the sign-in screen when it was the primary display). Needs administrator rights;
    /// enabled again when a profile needs virtual displays (<see cref="EnableDisabledDriver"/>). True when it is
    /// disabled and its monitors are gone.
    /// </summary>
    public static bool DisableDriver(Action<string> log, int waitMs = 15000)
    {
        try
        {
            if (!IsElevated())
            {
                log("[virtual displays] without administrator rights the Virtual Display Driver cannot be disabled: "
                    + "it may start with one virtual monitor next time, until DeskBridge removes it");
                return false;
            }
            // Every copy of the device: one left enabled would bring a virtual monitor back after a restart.
            var enabled = SafeFindDevices().Where(d => d.Enabled).Select(d => d.InstanceId).ToList();
            if (enabled.Count == 0)
                return false;
            string instances = string.Join(", ", enabled);
            Directory.CreateDirectory(Path.GetDirectoryName(DisabledMarkPath)!);
            File.WriteAllText(DisabledMarkPath, instances);
            foreach (var instance in enabled)
                RunPnpUtil($"/disable-device \"{instance}\"", waitMs / enabled.Count);
            bool gone = false;
            for (int i = 0; i < 12 && !(gone = !SafeFindDevices().Any(d => d.Enabled) && VirtualMonitors().Count == 0); i++)
                Thread.Sleep(250);
            if (!gone)
            {
                log($"[virtual displays] the Virtual Display Driver could not be disabled ({instances})");
                return false;
            }
            log($"[virtual displays] the Virtual Display Driver is disabled ({instances}) until a profile needs it: no virtual monitor after a restart");
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            log($"[virtual displays] disabling the Virtual Display Driver failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>The argument that makes DeskBridge.exe run <see cref="ReviveDevice"/> and exit (started elevated).</summary>
    public const string ReviveArgument = "--revive-virtual-display-driver";

    /// <summary>
    /// Brings the driver's device back (<see cref="VirtualDisplayDevice.Revive"/>), in this process: what the copy
    /// started with <see cref="ReviveArgument"/> runs. Needs administrator rights.
    /// </summary>
    public static void ReviveDevice(Action<string> log)
    {
        try
        {
            log("[virtual displays] " + (VirtualDisplayDevice.Revive() ?? "the Virtual Display Driver's device needed nothing"));
        }
        catch (Exception ex)
        {
            log($"[virtual displays] bringing the Virtual Display Driver's device back failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Enables the driver's device again when DeskBridge disabled it (<see cref="DisableDriver"/>), or when Windows
    /// did not start it with the disabled flag left by that: after a restart the device was not even present
    /// ("Disconnected"), which pnputil cannot enable, and the profile showed the main display until the driver was
    /// installed again. A device someone disabled by hand (present, no mark) stays as it is. True when it was
    /// asked to (its pipe takes a moment to appear); the mark goes only once the driver answers. Without
    /// administrator rights, Windows asks for them.
    /// </summary>
    private static bool EnableDisabledDriver(Action<string> log, Action prepare)
    {
        try
        {
            var device = SafeFindDevice();
            bool marked = File.Exists(DisabledMarkPath);
            if (device is null || device.Enabled)
                return false; // not installed, or running (one that does not answer is restarted instead)
            if (!marked && device.Present)
                return false; // disabled by hand
            log($"[virtual displays] bringing the Virtual Display Driver's device back ({device})");
            prepare();
            if (!IsElevated())
                return RunElevated(ReviveArgument);
            ReviveDevice(log);
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            log($"[virtual displays] bringing the Virtual Display Driver's device back failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>Starts a copy of DeskBridge.exe with administrator rights (Windows asks) that does one thing and exits.</summary>
    private static bool RunElevated(string argument)
    {
        if (Path.GetFileName(Environment.ProcessPath)?.Equals("DeskBridge.exe", StringComparison.OrdinalIgnoreCase) != true)
            return false;
        using var elevated = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!, argument)
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
        });
        elevated?.WaitForExit(60_000);
        return true;
    }

    /// <summary>The argument that makes DeskBridge.exe run <see cref="RestartDevices"/> and exit (started elevated).</summary>
    public const string RestartArgument = "--restart-virtual-display-driver";

    /// <summary>
    /// Restarts the driver's device, as disabling and enabling it in Device Manager does: every enabled copy, as
    /// all of them serve the same pipe and which one is stuck cannot be told from here. With none enabled, one is
    /// brought back. Needs administrator rights.
    /// </summary>
    public static void RestartDevices(Action<string> log)
    {
        var enabled = SafeFindDevices().Where(d => d.Enabled).ToList();
        if (enabled.Count == 0)
        {
            ReviveDevice(log);
            return;
        }
        if (enabled.Count > 1)
            log($"[virtual displays] the Virtual Display Driver is installed {enabled.Count} times: one is enough (pnputil /remove-device removes one)");
        foreach (var device in enabled)
        {
            log($"[virtual displays] the Virtual Display Driver does not answer: restarting its device ({device})");
            RunPnpUtil($"/restart-device \"{device.InstanceId}\"");
        }
    }

    /// <summary>
    /// The user asks to restart the driver (its banner): <see cref="RestartDevices"/>, asking Windows for
    /// administrator rights when this process has none. False when that was refused.
    /// </summary>
    public static bool RestartDriver(Action<string> log)
    {
        try
        {
            if (!IsElevated())
                return RunElevated(RestartArgument);
            RestartDevices(log);
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            log($"[virtual displays] restarting the Virtual Display Driver failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>The driver has a device on this PC, whether or not it answers (see <see cref="IsInstalled"/>).</summary>
    public static bool HasDevice() => SafeFindDevice() is not null;

    private static VirtualDisplayDevice.State? SafeFindDevice() => VirtualDisplayDevice.Choose(SafeFindDevices());

    private static IReadOnlyList<VirtualDisplayDevice.State> SafeFindDevices()
    {
        try
        {
            return VirtualDisplayDevice.FindAll();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or InvalidOperationException)
        {
            return [];
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>What can be seen of the driver from here (troubleshooting): pipes, its answer, display devices.</summary>
    public static string Report()
    {
        var lines = new List<string>();
        try
        {
            var pipes = Directory.GetFiles(@"\\.\pipe\")
                .Select(Path.GetFileName)
                .Where(n => n is not null && (n.Contains("MTT", StringComparison.OrdinalIgnoreCase)
                                              || n.Contains("Virtual", StringComparison.OrdinalIgnoreCase)
                                              || n.Contains("VDD", StringComparison.OrdinalIgnoreCase)))
                .ToList();
            lines.Add("pipes: " + (pipes.Count == 0 ? "none matching MTT/Virtual/VDD" : string.Join(", ", pipes)));
        }
        catch (Exception ex)
        {
            lines.Add("pipes: " + ex.Message);
        }

        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut);
            pipe.Connect(1500);
            lines.Add($"connect {PipeName}: ok");
            try
            {
                pipe.ReadMode = PipeTransmissionMode.Message;
            }
            catch (Exception ex)
            {
                lines.Add("message mode: " + ex.Message);
            }
            var bytes = Encoding.Unicode.GetBytes("PING");
            pipe.Write(bytes, 0, bytes.Length);
            pipe.Flush();
            var buffer = new byte[1024];
            var read = pipe.ReadAsync(buffer, 0, buffer.Length);
            if (read.Wait(2000))
                lines.Add($"PING -> {read.Result} bytes: '{Encoding.Unicode.GetString(buffer, 0, read.Result)}' / ascii '{Encoding.ASCII.GetString(buffer, 0, read.Result)}'");
            else
                lines.Add("PING -> no answer in 2 s");
        }
        catch (Exception ex)
        {
            lines.Add($"connect {PipeName}: {ex.GetType().Name}: {ex.Message}");
        }

        var device = new DisplayDevice { Size = (uint)Marshal.SizeOf<DisplayDevice>() };
        for (uint i = 0; EnumDisplayDevicesW(null, i, ref device, 0); i++)
        {
            lines.Add($"display {device.DeviceName}: '{device.DeviceString}' flags 0x{device.StateFlags:X} id '{device.DeviceId}'");
            device = new DisplayDevice { Size = (uint)Marshal.SizeOf<DisplayDevice>() };
        }
        // Display devices Windows knows of (installed drivers, even when not part of this session).
        try
        {
            using var pnp = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("pnputil.exe", "/enum-devices /class Display")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            })!;
            var output = pnp.StandardOutput.ReadToEnd();
            pnp.WaitForExit(5000);
            foreach (var line in output.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith("Microsoft PnP", StringComparison.Ordinal)))
                lines.Add("pnp: " + line);
        }
        catch (Exception ex)
        {
            lines.Add("pnputil: " + ex.Message);
        }
        try
        {
            var devices = VirtualDisplayDevice.FindAll();
            lines.Add("device: " + (devices.Count == 0 ? "none" : string.Join("; ", devices)));
        }
        catch (Exception ex)
        {
            lines.Add("device: " + ex.Message);
        }
        lines.Add($"disabled by DeskBridge (mark): {(File.Exists(DisabledMarkPath) ? File.ReadAllText(DisabledMarkPath).Trim() : "no")}");
        using (var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\MikeTheTech\VirtualDisplayDriver"))
            lines.Add("registry HKLM\\SOFTWARE\\MikeTheTech\\VirtualDisplayDriver: " + (key is null ? "missing" : string.Join(", ", key.GetValueNames().Select(v => $"{v}={key.GetValue(v)}"))));
        foreach (var path in new[] { @"C:\VirtualDisplayDriver\vdd_settings.xml", @"C:\Program Files\Virtual Display Driver" })
            lines.Add($"{path}: {(File.Exists(path) || Directory.Exists(path) ? "exists" : "missing")}");
        return string.Join("\n", lines);
    }

    /// <summary>
    /// The driver's monitors (\\.\DISPLAYn names), in order, whether or not they are part of the desktop yet:
    /// giving one a mode and a position attaches it.
    /// </summary>
    private static List<string> VirtualMonitors()
    {
        var found = new List<string>();
        var device = new DisplayDevice { Size = (uint)Marshal.SizeOf<DisplayDevice>() };
        for (uint i = 0; EnumDisplayDevicesW(null, i, ref device, 0); i++)
        {
            bool virtualDriver = device.DeviceString.Contains("Virtual Display", StringComparison.OrdinalIgnoreCase)
                                 || device.DeviceId.Contains("MttVDD", StringComparison.OrdinalIgnoreCase);
            if (virtualDriver && HasMonitor(device.DeviceName))
                found.Add(device.DeviceName);
            device = new DisplayDevice { Size = (uint)Marshal.SizeOf<DisplayDevice>() };
        }
        return found;
    }

    /// <summary>
    /// Whether an output of the driver has a monitor: an output can stay listed after the driver's monitor count
    /// went down, and only the monitors count (or can be given a mode).
    /// </summary>
    private static bool HasMonitor(string output)
    {
        var monitor = new DisplayDevice { Size = (uint)Marshal.SizeOf<DisplayDevice>() };
        return EnumDisplayDevicesW(output, 0, ref monitor, 0);
    }

    private static DateTime _lastRestart;

    /// <summary>Where the driver reads its settings (the monitor count and the sizes its monitors offer).</summary>
    private static string SettingsPath
    {
        get
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\MikeTheTech\VirtualDisplayDriver");
            var folder = key?.GetValue("VDDPATH") as string;
            return Path.Combine(string.IsNullOrWhiteSpace(folder) ? @"C:\VirtualDisplayDriver" : folder, "vdd_settings.xml");
        }
    }

    /// <summary>
    /// Adds to the driver's settings every planned size it does not list yet (at 60 Hz; its global refresh rates
    /// apply too). True when the file changed, so the driver has to be reloaded. Needs administrator rights.
    /// </summary>
    private bool AddMissingResolutions(IReadOnlyList<VirtualDisplaySpec> displays) => UpdateSettings(displays, count: null);

    /// <summary>
    /// Before the driver starts: its settings get the sizes and the number of monitors the profile needs, so it
    /// starts with them instead of being reloaded for them right after.
    /// </summary>
    private void PrepareStart(IReadOnlyList<VirtualDisplaySpec> displays) => UpdateSettings(displays, displays.Count);

    /// <summary>
    /// The driver's settings with these sizes among the ones it offers and, when given, this monitor count. Returns
    /// the sizes added and whether anything changed; settings without a list of sizes are left as they are.
    /// </summary>
    public static (IReadOnlyList<(int Width, int Height)> Added, bool Changed) EditSettings(
        System.Xml.Linq.XDocument doc, IEnumerable<(int Width, int Height)> sizes, int? count)
    {
        if (doc.Descendants("resolutions").FirstOrDefault() is not { } list)
            return ([], false);
        static int Value(System.Xml.Linq.XElement e, string name) =>
            int.TryParse((string?)e.Element(name), out var v) ? v : 0;
        var have = list.Elements("resolution").Select(r => (Value(r, "width"), Value(r, "height"))).ToHashSet();
        var missing = sizes.Where(size => !have.Contains(size)).Distinct().ToList();
        foreach (var (width, height) in missing)
        {
            list.Add(new System.Xml.Linq.XElement("resolution",
                new System.Xml.Linq.XElement("width", width),
                new System.Xml.Linq.XElement("height", height),
                new System.Xml.Linq.XElement("refresh_rate", 60)));
        }
        bool changed = missing.Count > 0;
        if (count is { } wanted && doc.Descendants("monitors").FirstOrDefault()?.Element("count") is { } current
            && current.Value.Trim() != wanted.ToString(System.Globalization.CultureInfo.InvariantCulture))
        {
            current.Value = wanted.ToString(System.Globalization.CultureInfo.InvariantCulture);
            changed = true;
        }
        return (missing, changed);
    }

    private bool UpdateSettings(IReadOnlyList<VirtualDisplaySpec> displays, int? count)
    {
        try
        {
            var path = SettingsPath;
            if (!File.Exists(path) || displays.Count == 0)
                return false;
            var doc = System.Xml.Linq.XDocument.Load(path, System.Xml.Linq.LoadOptions.PreserveWhitespace);
            var (missing, changed) = EditSettings(doc, displays.Select(d => (d.Width, d.Height)), count);
            if (!changed)
                return false;
            doc.Save(path);
            if (missing.Count > 0)
                log($"[virtual displays] added to the driver's sizes: {string.Join(", ", missing.Select(m => $"{m.Width}x{m.Height}"))}"
                    + (count is null ? "; reloading it" : ""));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            log($"[virtual displays] the driver's sizes could not be updated: {ex.Message}");
            return false;
        }
    }

    /// <summary>The size the monitor offers that is closest to the wanted one (same shape first, not larger).</summary>
    private static (uint Width, uint Height)? ClosestMode(string device, int width, int height)
    {
        var sizes = new HashSet<(uint Width, uint Height)>();
        var mode = new DevMode { Size = (ushort)Marshal.SizeOf<DevMode>() };
        for (int i = 0; EnumDisplaySettingsW(device, i, ref mode); i++)
        {
            sizes.Add((mode.PelsWidth, mode.PelsHeight));
            mode = new DevMode { Size = (ushort)Marshal.SizeOf<DevMode>() };
        }
        if (sizes.Count == 0)
            return null;
        double shape = (double)width / height;
        return sizes
            .OrderBy(s => s.Width > width || s.Height > height ? 1 : 0)                 // not larger than wanted
            .ThenBy(s => Math.Abs((double)s.Width / s.Height - shape) < 0.02 ? 0 : 1)  // same shape
            .ThenByDescending(s => (long)s.Width * s.Height)                            // as large as possible
            .First();
    }

    /// <summary>
    /// The driver's device is there but its pipe does not answer (stopped with a problem, e.g. code 43 after a
    /// reload): restart the device, as disabling and enabling it in Device Manager does. At most once every few
    /// minutes, so a driver that keeps failing is not restarted in a loop. Needs administrator rights.
    /// </summary>
    private bool RestartStoppedDriver(Action prepare)
    {
        if (DateTime.UtcNow - _lastRestart < TimeSpan.FromMinutes(5))
            return false;
        try
        {
            // Only an enabled one: a device someone disabled by hand stays as it is.
            if (!SafeFindDevices().Any(d => d.Enabled))
                return false;
            if (!IsElevated())
            {
                log("[virtual displays] the Virtual Display Driver does not answer, and restarting it needs administrator rights");
                return false;
            }
            _lastRestart = DateTime.UtcNow;
            prepare();
            RestartDevices(log);
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            log($"[virtual displays] restarting the Virtual Display Driver failed: {ex.Message}");
            return false;
        }
    }

    private static string RunPnpUtil(string arguments, int waitMs = 15000)
    {
        using var pnp = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("pnputil.exe", arguments)
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        var output = pnp.StandardOutput.ReadToEndAsync();
        pnp.WaitForExit(waitMs);
        return output.Wait(1000) ? output.Result : "";
    }

    /// <summary>
    /// Virtual monitors past the first <paramref name="keep"/> that are still part of the desktop (a profile that
    /// used more of them before: the driver keeps them, see SetDisplaysAsync) are taken off it, so the cursor and
    /// windows cannot go onto a display nobody shows.
    /// </summary>
    private Task DetachLeftOversAsync(int keep, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var extra = VirtualMonitors().Skip(keep).Where(IsAttached).ToList();
        if (extra.Count == 0)
            return Task.CompletedTask;
        DetachAll(extra);
        return Task.CompletedTask;
    }

    private void DetachAll(List<string> extra)
    {
        if (extra.Count == 0)
            return;
        foreach (var device in extra)
        {
            // A position and a size of zero take a display off the desktop.
            var mode = new DevMode { Size = (ushort)Marshal.SizeOf<DevMode>(), Fields = DmPelsWidth | DmPelsHeight | DmPosition };
            int result = ChangeDisplaySettingsExW(device, ref mode, 0, CdsUpdateRegistry | CdsNoReset, 0);
            if (result != 0)
                log($"[virtual displays] {device}: taking it off the desktop refused ({result})");
        }
        ChangeDisplaySettingsExW(null, 0, 0, 0, 0);
        log($"[virtual displays] taken off the desktop (not in the profile any more): {string.Join(", ", extra)}");
    }

    private static bool IsAttached(string deviceName)
    {
        var device = new DisplayDevice { Size = (uint)Marshal.SizeOf<DisplayDevice>() };
        for (uint i = 0; EnumDisplayDevicesW(null, i, ref device, 0); i++)
        {
            if (device.DeviceName == deviceName)
                return (device.StateFlags & DisplayDeviceAttachedToDesktop) != 0;
            device = new DisplayDevice { Size = (uint)Marshal.SizeOf<DisplayDevice>() };
        }
        return false;
    }

    /// <summary>One command per connection, UTF-16, as the driver expects; null when it could not be sent.</summary>
    private static string? Send(string command, bool wantReply)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut);
            pipe.Connect(1500);
            pipe.ReadMode = PipeTransmissionMode.Message;
            var bytes = Encoding.Unicode.GetBytes(command);
            pipe.Write(bytes, 0, bytes.Length);
            pipe.Flush();
            if (!wantReply)
                return "";
            var buffer = new byte[1024];
            int read = pipe.Read(buffer, 0, buffer.Length);
            return Encoding.Unicode.GetString(buffer, 0, read).TrimEnd('\0');
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // Win32.

    private const uint DmPosition = 0x20, DmPelsWidth = 0x80000, DmPelsHeight = 0x100000, DmDisplayFrequency = 0x400000;
    private const uint CdsUpdateRegistry = 0x1, CdsNoReset = 0x10000000;
    private const uint SdcTopologyExtend = 0x4, SdcApply = 0x80;

    [DllImport("user32.dll")]
    private static extern int SetDisplayConfig(uint pathCount, nint paths, uint modeCount, nint modes, uint flags);
    private const uint DisplayDeviceAttachedToDesktop = 0x1;
    private const int EnumCurrentSettings = -1;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDevice
    {
        public uint Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public uint StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceId;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DevMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        public ushort SpecVersion, DriverVersion, Size, DriverExtra;
        public uint Fields;
        public int PositionX, PositionY;
        public uint DisplayOrientation, DisplayFixedOutput;
        public short Color, Duplex, YResolution, TTOption, Collate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string FormName;
        public ushort LogPixels;
        public uint BitsPerPel, PelsWidth, PelsHeight, DisplayFlags, DisplayFrequency;
        public uint IcmMethod, IcmIntent, MediaType, DitherType, Reserved1, Reserved2, PanningWidth, PanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevicesW(string? device, uint index, ref DisplayDevice info, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsW(string device, int mode, ref DevMode devMode);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsExW(string device, ref DevMode devMode, nint hwnd, uint flags, nint param);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsExW(string? device, nint devMode, nint hwnd, uint flags, nint param);
}
