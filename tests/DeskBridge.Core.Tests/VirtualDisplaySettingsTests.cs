using System.Runtime.Versioning;
using System.Xml.Linq;
using DeskBridge.Platform.Windows.VirtualDisplays;

namespace DeskBridge.Core.Tests;

/// <summary>The driver's settings, written before it starts so that it needs no reload (which can crash it).</summary>
[SupportedOSPlatform("windows")]
public class VirtualDisplaySettingsTests
{
    private static XDocument Settings() => XDocument.Parse("""
        <vdd_settings>
          <monitors><count>0</count></monitors>
          <resolutions>
            <resolution><width>1920</width><height>1080</height><refresh_rate>60</refresh_rate></resolution>
          </resolutions>
        </vdd_settings>
        """);

    [Fact]
    public void Before_a_start_the_count_and_the_missing_sizes_are_written()
    {
        var doc = Settings();
        var (added, changed) = MttVirtualDisplays.EditSettings(doc, [(1920, 1080), (1920, 1200), (1920, 1200)], count: 1);

        Assert.True(changed);
        Assert.Equal([(1920, 1200)], added);
        Assert.Equal("1", doc.Descendants("count").Single().Value);
        Assert.Equal(2, doc.Descendants("resolution").Count());

        // The same again: nothing left to change, so nothing to reload once it runs.
        Assert.False(MttVirtualDisplays.EditSettings(doc, [(1920, 1200)], count: 1).Changed);
        Assert.False(MttVirtualDisplays.EditSettings(doc, [(1920, 1200)], count: null).Changed);
    }

    [Fact]
    public void A_running_driver_keeps_its_count_in_the_settings()
    {
        var doc = Settings();
        Assert.False(MttVirtualDisplays.EditSettings(doc, [(1920, 1080)], count: null).Changed);
        Assert.Equal("0", doc.Descendants("count").Single().Value);
    }

    [Fact]
    public void Settings_without_a_list_of_sizes_are_left_alone()
    {
        var doc = XDocument.Parse("<vdd_settings><monitors><count>0</count></monitors></vdd_settings>");
        Assert.False(MttVirtualDisplays.EditSettings(doc, [(1920, 1200)], count: 1).Changed);
        Assert.Equal("0", doc.Descendants("count").Single().Value);
    }
}
