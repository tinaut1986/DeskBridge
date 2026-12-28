using DeskBridge.Core.Abstractions;
using DeskBridge.Core.Model;
using DeskBridge.Core.Planning;
using DeskBridge.Core.Simulation;

namespace DeskBridge.Core.Tests;

public class PlanApplierTests
{
    private sealed class RecordingDriver : IVirtualDisplayDriver
    {
        public List<List<string>> Calls { get; } = [];
        public List<IReadOnlyList<VirtualDisplaySpec>> Specs { get; } = [];
        public int Removals { get; private set; }

        public Task SetDisplaysAsync(IReadOnlyList<VirtualDisplaySpec> displays, CancellationToken ct = default)
        {
            Calls.Add(displays.Select(d => d.Key).ToList());
            Specs.Add(displays);
            return Task.CompletedTask;
        }

        public Task RemoveAllAsync(CancellationToken ct = default)
        {
            Removals++;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Coordinator_leaves_out_virtual_displays_for_machines_not_connected_until_they_connect()
    {
        var config = LayoutPlannerTests.Example();
        var plan = LayoutPlanner.Plan(config, "four-screens");
        Assert.Equal("desktop", plan.Coordinator);
        var driver = new RecordingDriver();
        var applier = Simulated.Applier(_ => { }, driver);
        bool laptopHere = false;
        applier.IsConnected = m => m == "desktop" || (m == "laptop" && laptopHere);

        await applier.ApplyAsync(config, plan, "desktop");
        Assert.Empty(driver.Calls[^1]);

        // Nothing to take off, nothing to add: no call.
        Assert.False(await applier.RefreshVirtualDisplaysAsync(plan, "desktop", removing: true));

        laptopHere = true;
        Assert.True(await applier.RefreshVirtualDisplaysAsync(plan, "desktop", removing: false));
        Assert.Single(driver.Calls[^1]);

        // Gone again: not at once, only when removals are allowed (after the wait).
        laptopHere = false;
        Assert.False(await applier.RefreshVirtualDisplaysAsync(plan, "desktop", removing: false));
        Assert.True(await applier.RefreshVirtualDisplaysAsync(plan, "desktop", removing: true));
        Assert.Empty(driver.Calls[^1]);
    }

    [Fact]
    public async Task A_virtual_display_added_after_the_primary_display_changed_is_placed_where_the_plan_means()
    {
        var config = LayoutPlannerTests.Example();
        var plan = LayoutPlanner.Plan(config, "work");
        var driver = new RecordingDriver();
        var applier = Simulated.Applier(_ => { }, driver);
        bool laptopHere = false;
        applier.IsConnected = m => m == "desktop" || (m == "laptop" && laptopHere);
        var offset = (X: 0, Y: 0);
        applier.DeskOffset = () => offset;

        await applier.ApplyAsync(config, plan, "desktop");
        var planned = plan.VirtualDisplaysOf("desktop").Single(v => v.ForMachine == "laptop");

        // The profile then made the display on the right primary: the original (0,0) is now at (-1920,0).
        offset = (-1920, 0);
        laptopHere = true;
        Assert.True(await applier.RefreshVirtualDisplaysAsync(plan, "desktop", removing: false));
        var placed = driver.Specs[^1].Single(v => v.Key == planned.Key);
        Assert.Equal((planned.X - 1920, planned.Y), (placed.X, placed.Y));
    }

    [Fact]
    public async Task The_driver_is_needed_only_while_a_machine_that_shows_a_virtual_display_is_connected()
    {
        var config = LayoutPlannerTests.Example();
        var plan = LayoutPlanner.Plan(config, "four-screens");
        var applier = Simulated.Applier(_ => { }, new RecordingDriver());
        bool laptopHere = false;
        applier.IsConnected = m => m == "desktop" || (m == "laptop" && laptopHere);
        Assert.False(applier.NeedsVirtualDisplays);

        // The profile plans one, but DeskBridge leaves the driver disabled until the laptop connects: not a failure.
        await applier.ApplyAsync(config, plan, "desktop");
        Assert.NotEmpty(plan.VirtualDisplaysOf("desktop"));
        Assert.False(applier.NeedsVirtualDisplays);

        laptopHere = true;
        await applier.RefreshVirtualDisplaysAsync(plan, "desktop", removing: false);
        Assert.True(applier.NeedsVirtualDisplays);

        laptopHere = false;
        await applier.RefreshVirtualDisplaysAsync(plan, "desktop", removing: true);
        Assert.False(applier.NeedsVirtualDisplays);

        // On a client the coordinator shows them; once let go of, none is needed.
        await applier.ApplyAsync(config, LayoutPlanner.Plan(config, "work"), "laptop");
        Assert.True(applier.NeedsVirtualDisplays);
        await applier.ReleaseAsync();
        Assert.False(applier.NeedsVirtualDisplays);
    }

    [Fact]
    public async Task A_client_places_its_virtual_displays_whoever_is_connected()
    {
        var config = LayoutPlannerTests.Example();
        var plan = LayoutPlanner.Plan(config, "work");
        var driver = new RecordingDriver();
        var applier = Simulated.Applier(_ => { }, driver);
        applier.IsConnected = _ => false;

        await applier.ApplyAsync(config, plan, "laptop");

        Assert.Equal(2, driver.Calls[^1].Count);
        Assert.False(await applier.RefreshVirtualDisplaysAsync(plan, "laptop", removing: true));
    }

    [Fact]
    public async Task On_its_own_the_machine_has_its_virtual_displays_removed_not_only_set_aside()
    {
        var config = LayoutPlannerTests.Example();
        var driver = new RecordingDriver();
        var applier = Simulated.Applier(_ => { }, driver);
        applier.IsConnected = _ => false;

        await applier.ApplyAsync(config, LayoutPlanner.Plan(config, "work"), "laptop");
        Assert.Equal(0, driver.Removals);

        // Independent machines, or its coordinator gone: none left with the driver either.
        await applier.ReleaseAsync();
        Assert.Equal(1, driver.Removals);
        // Nothing placed any more: a refresh does not think they are still there.
        Assert.True(await applier.RefreshVirtualDisplaysAsync(LayoutPlanner.Plan(config, "work"), "laptop", removing: true));
    }
}
