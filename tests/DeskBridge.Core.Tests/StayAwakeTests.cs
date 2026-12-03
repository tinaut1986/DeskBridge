using DeskBridge.Core.Agent;
using DeskBridge.Core.Control;

namespace DeskBridge.Core.Tests;

public class StayAwakeTests
{
    private static readonly long Hold = (long)StayAwake.HoldFor.TotalMilliseconds;

    [Fact]
    public void A_machine_in_use_tells_the_others_and_an_idle_one_does_not()
    {
        var awake = new StayAwake();
        Assert.Equal(new AwakeMessage(), awake.ToTell(TimeSpan.FromSeconds(5), now: 0));
        Assert.Null(awake.ToTell(TimeSpan.FromMinutes(5), now: 0));
        Assert.Null(awake.ToTell(null, now: 0));
    }

    [Fact]
    public void Hearing_from_another_machine_keeps_this_one_awake_for_a_while()
    {
        var awake = new StayAwake();
        Assert.False(awake.Hold(0));
        awake.Heard(new AwakeMessage(), fromClient: false, now: 1000);
        Assert.True(awake.Hold(1000 + Hold));
        Assert.False(awake.Hold(1001 + Hold));
    }

    [Fact]
    public void The_coordinator_passes_on_what_a_client_says_once()
    {
        var coordinator = new StayAwake();
        coordinator.Heard(new AwakeMessage(), fromClient: true, now: 0);
        Assert.Equal(new AwakeMessage(Forwarded: true), coordinator.ToTell(TimeSpan.FromHours(1), now: 10));
        Assert.Null(coordinator.ToTell(TimeSpan.FromHours(1), now: Hold + 1));

        // A client does not pass on what its coordinator says, and nobody passes on a forwarded message.
        var client = new StayAwake();
        client.Heard(new AwakeMessage(Forwarded: true), fromClient: false, now: 0);
        client.Heard(new AwakeMessage(), fromClient: false, now: 0);
        Assert.Null(client.ToTell(TimeSpan.FromHours(1), now: 10));
        var other = new StayAwake();
        other.Heard(new AwakeMessage(Forwarded: true), fromClient: true, now: 0);
        Assert.Null(other.ToTell(TimeSpan.FromHours(1), now: 10));
        Assert.True(other.Hold(10));
    }
}

public class WindowsPowerTests
{
    [Fact]
    public void The_power_request_is_held_and_dropped()
    {
        if (!OperatingSystem.IsWindows())
            return;
        Assert.NotNull(Platform.Windows.Power.IdleTime());
        using var power = new Platform.Windows.Power();
        power.Hold(true);
        Assert.True(power.Holding);
        Assert.True(power.HoldingDisplays);

        power.Allow(system: true, displays: false); // the user turns the displays switch off meanwhile
        Assert.True(power.Holding);
        Assert.False(power.HoldingDisplays);
        power.Allow(system: false, displays: true); // and keeping awake: nothing held, even displays
        Assert.False(power.Holding);
        Assert.False(power.HoldingDisplays);
        power.Allow(system: true, displays: true);
        Assert.True(power.HoldingDisplays);

        power.Hold(false);
        Assert.False(power.Holding);
        Assert.False(power.HoldingDisplays);
    }
}
