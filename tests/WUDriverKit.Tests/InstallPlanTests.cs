using WUDriverKit.Capture;
using WUDriverKit.Library;

namespace WUDriverKit.Tests;

public sealed class InstallPlanTests
{
    [Fact]
    public void Preview_uses_the_matching_inf_counts_a_shared_package_once_and_explains_skips()
    {
        var held = new PackageRecord { Folder = "Graphics", Version = "31.0.101.2140" };
        var audio = new DeviceView
        {
            Name = "Display Audio", Held = held, Library = new VersionInfo { Version = "10.27.0.14" },
            Installed = new VersionInfo { Version = "10.26.0.14" },
        };
        var display = new DeviceView { Name = "Display", Held = held, Library = VersionInfo.FromPackage(held) };
        var current = audio with { Name = "Current", Installed = audio.Library };
        var plan = InstallPlan.For([audio, display, current, new DeviceView { Name = "Missing" }]);
        Assert.Equal([audio, display], plan.Ready);
        Assert.Equal(1, plan.PackageCount);
        Assert.Contains("Display Audio: 10.26.0.14 → 10.27.0.14", plan.Preview);
        Assert.Contains("Current: the laptop already runs", plan.Preview);
        Assert.Contains("Missing: nothing in the library", plan.Preview);
        Assert.Equal(2, plan.Skipped.Count);
    }
}
