using System.Xml.Linq;
using WUDriverKit.Capture;
using WUDriverKit.Library;
using WUDriverKit.WindowsUpdate;

namespace WUDriverKit.Tests;

public sealed class CheckTests
{
    private const string Gpu = @"PCI\VEN_8086&DEV_9A49&SUBSYS_0B601028";

    private static XElement Fixture()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "fe3-syncupdates-iris.xml");
        XNamespace c = "http://www.microsoft.com/SoftwareDistribution/Server/ClientWebService";
        return XElement.Load(path).Descendants(c + "SyncUpdatesResult").First();
    }

    [Fact]
    public void Fe3_response_is_parsed_into_published_drivers()
    {
        var (drivers, nonLeaf) = Fe3Client.Parse(Fixture());

        Assert.Empty(nonLeaf);
        Assert.Equal(11, drivers.Count);
        var display = Assert.Single(drivers, d => d.UpdateId == "73f7c345-7fbc-4be0-bcb3-81f29d1cd1f0");
        Assert.Equal("32.0.101.7088", display.Version);
        Assert.Equal(new DateTime(2026, 6, 17), display.Date);
        Assert.Equal("Video", display.Class);
        Assert.Equal("Intel Corporation", display.Provider);
        Assert.Equal([Gpu], display.HardwareIds);
        Assert.Equal("Intel Corporation Display Driver Update (32.0.101.7088)", display.Title);
        Assert.True(display.AutoSelect);
        Assert.Equal(10, drivers.Count(d => d.Class == "Extension"));
    }

    private static DeviceRecord GpuDevice(string installed, DateTime date) => new()
    {
        Name = "Intel(R) Iris(R) Xe Graphics", InstanceId = @"PCI\X", Class = "Display",
        HardwareIds = [Gpu, @"PCI\VEN_8086&DEV_9A49&CC_0300"], DriverVersion = installed, DriverDate = date,
    };

    private static PackageRecord Held(string cls, string version, DateTime date, params string[] updateIds) => new()
    {
        Folder = $"{cls} - Intel - GPU - {version}", Class = cls, Version = version, Date = date,
        UpdateIds = [.. updateIds], SupportedHardwareIds = [Gpu],
    };

    [Fact]
    public void Compare_reports_installed_held_and_newest_per_stream()
    {
        var (published, _) = Fe3Client.Parse(Fixture());
        var devices = new[] { GpuDevice("32.0.101.7085", new DateTime(2026, 3, 3)) };
        var packages = new[]
        {
            Held("Display", "32.0.101.7085", new DateTime(2026, 3, 3)),
            Held("Extension", "32.0.101.7088", new DateTime(2026, 6, 17), "8c19321e-5322-4a7d-89b3-3d80db49a687"),
        };

        var result = CheckService.Compare(devices, packages, published);

        // One row for the base driver and one per published extension: ten extensions of one GPU are ten rows.
        Assert.Equal(11, result.Rows.Count);
        var driver = Assert.Single(result.Rows, r => r.Kind == "Driver");
        Assert.Equal(CheckVerdict.NewerAvailable, driver.Verdict);
        Assert.False(driver.HeldNewerThanInstalled);
        Assert.Equal("32.0.101.7085", driver.InstalledVersion);
        Assert.Equal("32.0.101.7085", driver.HeldVersion);
        Assert.Equal("32.0.101.7088", driver.Newest.Version);

        var extension = Assert.Single(result.Rows, r => r.Kind == "Extension" && r.Verdict == CheckVerdict.UpToDate);
        Assert.Equal("8c19321e-5322-4a7d-89b3-3d80db49a687", extension.Newest.UpdateId);
        Assert.Equal("32.0.101.7088", extension.Newest.Version);
        Assert.Equal(9, result.Rows.Count(r => r.Kind == "Extension" && r.Verdict == CheckVerdict.NotInLibrary));
        Assert.Empty(result.DevicesWithoutPublishedDriver);
    }

    [Fact]
    public void Compare_flags_hardware_with_nothing_held_and_devices_nobody_publishes_for()
    {
        var (published, _) = Fe3Client.Parse(Fixture());
        var devices = new[]
        {
            GpuDevice("32.0.101.7085", new DateTime(2026, 3, 3)),
            new DeviceRecord { Name = "Inbox thing", InstanceId = "ACPI\\Y", HardwareIds = ["ACPI\\PNP0C0A"] },
        };

        var result = CheckService.Compare(devices, [], published);

        Assert.All(result.Rows, r => Assert.Equal(CheckVerdict.NotInLibrary, r.Verdict));
        Assert.Equal(["Inbox thing"], result.DevicesWithoutPublishedDriver);
        Assert.Equal(1, result.DevicesQueried - result.Rows.Select(r => r.InstanceId).Distinct().Count());
    }
}
