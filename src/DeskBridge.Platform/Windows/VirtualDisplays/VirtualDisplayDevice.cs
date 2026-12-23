using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace DeskBridge.Platform.Windows.VirtualDisplays;

/// <summary>
/// The Virtual Display Driver's device as Windows' device manager sees it, including when it is not present.
/// A device disabled by DeskBridge (<see cref="MttVirtualDisplays.DisableDriver"/>) keeps the disabled flag in its
/// settings; after a restart Windows did not start it at all ("Disconnected" in pnputil), and pnputil can neither
/// enable it ("the device is not connected") nor bring it back with /scan-devices. <see cref="Revive"/> clears
/// that flag and makes the device present again, as installing it did.
/// </summary>
[SupportedOSPlatform("windows")]
public static class VirtualDisplayDevice
{
    /// <summary>The device: its instance id, whether Windows started it this time, its flags and problem code.</summary>
    public sealed record State(string InstanceId, bool Present, uint ConfigFlags, uint Problem)
    {
        public bool DisabledFlag => (ConfigFlags & ConfigFlagDisabled) != 0;

        /// <summary>Windows started it and nobody disabled it (it may still not answer, or have stopped with a problem).</summary>
        public bool Enabled => Present && !DisabledFlag && Problem != ProblemDisabled;

        public override string ToString() =>
            $"{InstanceId}: {(Present ? "present" : "not present (Windows did not start it)")}, "
            + $"config flags 0x{ConfigFlags:X}{(DisabledFlag ? " (disabled)" : "")}"
            + (Present && Problem != 0 ? $", problem {Problem}" : "");
    }

    /// <summary>The driver's device, present or not; null when it is not installed. With several, see <see cref="Choose"/>.</summary>
    public static State? Find() => Choose(FindAll());

    /// <summary>
    /// The device that counts when there are several (installing the driver again can add one next to the one there
    /// was): one that is enabled, since its pipe is the one in use, even when it does not answer; then one Windows
    /// started; then any. Taking simply the first one enabled a disabled copy while the one in use stayed stuck.
    /// </summary>
    public static State? Choose(IReadOnlyList<State> devices) =>
        devices.FirstOrDefault(d => d.Enabled) ?? devices.FirstOrDefault(d => d.Present) ?? devices.FirstOrDefault();

    /// <summary>Every device of the driver, present or not.</summary>
    public static IReadOnlyList<State> FindAll()
    {
        var set = SetupDiGetClassDevsW(GuidDevClassDisplay, null, IntPtr.Zero, 0); // no DIGCF_PRESENT: phantoms too
        var found = new List<State>();
        if (set == InvalidHandle)
            return found;
        try
        {
            var data = new SpDevInfoData { Size = (uint)Marshal.SizeOf<SpDevInfoData>() };
            for (uint i = 0; SetupDiEnumDeviceInfo(set, i, ref data); i++)
            {
                if (!IsDriver(set, ref data))
                    continue;
                string id = InstanceId(set, ref data);
                uint flags = DwordProperty(set, ref data, SpdrpConfigFlags) ?? 0;
                bool present = CM_Get_DevNode_Status(out _, out uint problem, data.DevInst, 0) == CrSuccess;
                found.Add(new State(id, present, flags, present ? problem : 0));
            }
            return found;
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }
    }

    /// <summary>
    /// Brings the driver's device back when it is disabled or not present: clears the disabled flag, enables it
    /// when present, and otherwise creates it again from its settings (as installing it did). Needs administrator
    /// rights. Returns what was done, or null when there was nothing to do.
    /// </summary>
    public static string? Revive()
    {
        if (Find() is not { } target)
            return null;
        var set = SetupDiGetClassDevsW(GuidDevClassDisplay, null, IntPtr.Zero, 0);
        if (set == InvalidHandle)
            throw new InvalidOperationException($"listing display devices failed ({Marshal.GetLastWin32Error()})");
        try
        {
            var data = new SpDevInfoData { Size = (uint)Marshal.SizeOf<SpDevInfoData>() };
            for (uint i = 0; SetupDiEnumDeviceInfo(set, i, ref data); i++)
            {
                string id = InstanceId(set, ref data);
                if (!id.Equals(target.InstanceId, StringComparison.OrdinalIgnoreCase))
                    continue;
                var done = new List<string>();
                uint flags = DwordProperty(set, ref data, SpdrpConfigFlags) ?? 0;
                if ((flags & ConfigFlagDisabled) != 0)
                {
                    uint cleared = flags & ~ConfigFlagDisabled;
                    if (!SetupDiSetDeviceRegistryPropertyW(set, ref data, SpdrpConfigFlags, ref cleared, sizeof(uint)))
                        throw new InvalidOperationException($"clearing the disabled flag of {id} failed ({Marshal.GetLastWin32Error()})");
                    done.Add("disabled flag cleared");
                }

                bool present = CM_Get_DevNode_Status(out _, out uint problem, data.DevInst, 0) == CrSuccess;
                if (present)
                {
                    if (problem == ProblemDisabled)
                    {
                        uint cr = CM_Enable_DevNode(data.DevInst, 0);
                        if (cr != CrSuccess)
                            throw new InvalidOperationException($"enabling {id} failed (CONFIGRET {cr})");
                        done.Add("enabled");
                    }
                    return done.Count == 0 ? null : $"{id}: {string.Join(", ", done)}";
                }

                // Not present: the device's settings are there, Windows only did not create it. Creating it with the
                // same id makes it present again (a phantom becomes a live device) and its installed driver loads.
                uint located = CM_Locate_DevNodeW(out uint root, null, 0);
                if (located != CrSuccess)
                    throw new InvalidOperationException($"finding the root device failed (CONFIGRET {located})");
                uint created = CM_Create_DevNodeW(out uint node, id, root, 0);
                if (created == CrSuccess)
                {
                    done.Add("created again");
                    CM_Setup_DevNode(node, 0); // CM_SETUP_DEVNODE_READY: start it now
                }
                else if (created == CrAlreadySuchDevNode)
                    done.Add("already there");
                else
                    done.Add($"creating it failed (CONFIGRET {created})");
                CM_Reenumerate_DevNode(root, CmReenumerateSynchronous);
                bool nowPresent = Find() is { Present: true };
                done.Add(nowPresent ? "present now" : "still not present");
                return $"{id}: {string.Join(", ", done)}";
            }
            return null;
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }
    }

    private static bool IsDriver(IntPtr set, ref SpDevInfoData data)
    {
        if (StringProperty(set, ref data, SpdrpHardwareId) is { } hardwareIds
            && hardwareIds.Split('\0').Any(h => h.Equals(@"Root\MttVDD", StringComparison.OrdinalIgnoreCase)))
            return true;
        return StringProperty(set, ref data, SpdrpDeviceDesc)?.Contains("Virtual Display Driver", StringComparison.OrdinalIgnoreCase) == true;
    }

    private static string InstanceId(IntPtr set, ref SpDevInfoData data)
    {
        var buffer = new char[512];
        return SetupDiGetDeviceInstanceIdW(set, ref data, buffer, (uint)buffer.Length, out uint size)
            ? new string(buffer, 0, (int)Math.Max(0, size - 1)).TrimEnd('\0')
            : "";
    }

    private static string? StringProperty(IntPtr set, ref SpDevInfoData data, uint property)
    {
        var buffer = new byte[2048];
        if (!SetupDiGetDeviceRegistryPropertyW(set, ref data, property, out _, buffer, (uint)buffer.Length, out uint size))
            return null;
        return System.Text.Encoding.Unicode.GetString(buffer, 0, (int)size).TrimEnd('\0');
    }

    private static uint? DwordProperty(IntPtr set, ref SpDevInfoData data, uint property)
    {
        var buffer = new byte[4];
        return SetupDiGetDeviceRegistryPropertyW(set, ref data, property, out _, buffer, 4, out uint size) && size >= 4
            ? BitConverter.ToUInt32(buffer, 0)
            : null;
    }

    private static readonly Guid GuidDevClassDisplay = new("4d36e968-e325-11ce-bfc1-08002be10318");
    private static readonly IntPtr InvalidHandle = new(-1);
    private const uint SpdrpDeviceDesc = 0x00, SpdrpHardwareId = 0x01, SpdrpConfigFlags = 0x0A;
    private const uint ConfigFlagDisabled = 0x1;
    private const uint ProblemDisabled = 22; // CM_PROB_DISABLED
    private const uint CrSuccess = 0, CrAlreadySuchDevNode = 0x10;
    private const uint CmReenumerateSynchronous = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDevInfoData
    {
        public uint Size;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevsW(in Guid classGuid, string? enumerator, IntPtr parent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInfo(IntPtr set, uint index, ref SpDevInfoData data);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInstanceIdW(IntPtr set, ref SpDevInfoData data, char[] id, uint size, out uint required);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceRegistryPropertyW(IntPtr set, ref SpDevInfoData data, uint property,
        out uint type, byte[] buffer, uint size, out uint required);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiSetDeviceRegistryPropertyW(IntPtr set, ref SpDevInfoData data, uint property,
        ref uint value, uint size);

    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Get_DevNode_Status(out uint status, out uint problem, uint devInst, uint flags);

    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Enable_DevNode(uint devInst, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Locate_DevNodeW(out uint devInst, string? id, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Create_DevNodeW(out uint devInst, string id, uint parent, uint flags);

    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Setup_DevNode(uint devInst, uint flags);

    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Reenumerate_DevNode(uint devInst, uint flags);
}
