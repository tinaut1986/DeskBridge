using System.Runtime.Versioning;
using DeskBridge.Platform.Windows.VirtualDisplays;
using State = DeskBridge.Platform.Windows.VirtualDisplays.VirtualDisplayDevice.State;

namespace DeskBridge.Core.Tests;

/// <summary>Which of the driver's devices counts when it is installed more than once.</summary>
[SupportedOSPlatform("windows")]
public class VirtualDisplayDeviceTests
{
    private static readonly State
        Disabled = new(@"ROOT\DISPLAY\0000", Present: true, ConfigFlags: 1, Problem: 22),
        Running = new(@"ROOT\DISPLAY\0001", Present: true, ConfigFlags: 0, Problem: 0),
        Failed = new(@"ROOT\DISPLAY\0002", Present: true, ConfigFlags: 0, Problem: 43),
        Gone = new(@"ROOT\DISPLAY\0003", Present: false, ConfigFlags: 0, Problem: 0);

    [Fact]
    public void The_one_in_use_counts_and_not_a_disabled_copy_listed_first()
    {
        Assert.Equal(Running, VirtualDisplayDevice.Choose([Gone, Disabled, Running]));
        Assert.Equal(Failed, VirtualDisplayDevice.Choose([Disabled, Failed]));
    }

    [Fact]
    public void With_none_enabled_one_that_Windows_started_comes_before_one_it_did_not()
    {
        Assert.Equal(Disabled, VirtualDisplayDevice.Choose([Gone, Disabled]));
        Assert.Equal(Gone, VirtualDisplayDevice.Choose([Gone]));
        Assert.Null(VirtualDisplayDevice.Choose([]));
    }

    [Fact]
    public void A_device_that_stopped_with_a_problem_is_enabled_and_a_disabled_or_absent_one_is_not()
    {
        Assert.True(Running.Enabled);
        Assert.True(Failed.Enabled);
        Assert.False(Disabled.Enabled);
        Assert.False(Gone.Enabled);
    }
}
