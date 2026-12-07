using WUDriverKit.Capture;
using WUDriverKit.Library;
using WUDriverKit.Platform;
using WUDriverKit.WindowsUpdate;

namespace WUDriverKit.Tests;

public sealed class ScanServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "uck-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed class FakeMachine(string name = "", string model = "Latitude 3450") : IMachineInfo
    {
        public LibraryInfo Detect() => new()
        {
            Manufacturer = "Dell", Model = model, WindowsRelease = "24H2",
            WindowsBuild = "26100", TargetRelease = "24H2", MachineName = name,
        };
    }

    private sealed class FakePnp : IPnpInventory
    {
        public List<DeviceRecord> GetPresentDevices() =>
            [new DeviceRecord { InstanceId = @"PCI\VEN_8086&DEV_7A60\3", Name = "Unknown", ProblemCode = 28 }];
    }

    private sealed class FakeWua : IWindowsUpdateClient
    {
        public List<DriverOffer> SearchDriverOffers() =>
            [new DriverOffer { UpdateId = "abc", Title = "Intel - System - 1.0", DriverClass = "System" }];

        public void DownloadTo(DriverOffer offer, string folder, Action<DownloadProgress>? onProgress = null) => throw new NotSupportedException();

        public List<DriverHistoryEntry> GetUpdateHistory() => [];
    }

    [Fact]
    public void Scan_creates_a_named_library_and_saves_devices_and_offers()
    {
        var outcome = new ScanService(new FakeMachine(), new FakePnp(), new FakeWua()).Run(null, _root, _ => { });

        Assert.Equal(Path.Combine(_root, "Dell-Latitude-3450-Win11-24H2"), outcome.Store.Root);
        var reloaded = new LibraryStore(outcome.Store.Root);
        Assert.Equal("Latitude 3450", reloaded.LoadInfo()!.Model);
        Assert.Equal(28, Assert.Single(reloaded.LoadDevices()).ProblemCode);
        Assert.True(File.Exists(reloaded.PathOf("last-scan.json")));
        Assert.Empty(Directory.GetFiles(outcome.Store.Root, "*.tmp", SearchOption.AllDirectories));
    }

    private sealed class OfflineWua : IWindowsUpdateClient
    {
        public List<DriverOffer> SearchDriverOffers() =>
            throw new System.Runtime.InteropServices.COMException("Exception from HRESULT: 0x8024402C", unchecked((int)0x8024402C));

        public void DownloadTo(DriverOffer offer, string folder, Action<DownloadProgress>? onProgress = null) => throw new NotSupportedException();

        public List<DriverHistoryEntry> GetUpdateHistory() => [];
    }

    [Fact]
    public void Scan_offline_saves_the_devices_and_records_that_Windows_Update_did_not_answer()
    {
        var outcome = new ScanService(new FakeMachine(), new FakePnp(), new OfflineWua()).Run(null, _root, _ => { });

        Assert.Contains("0x8024402C", outcome.WindowsUpdateError);
        Assert.Contains("offline", outcome.WindowsUpdateError);
        var reloaded = new LibraryStore(outcome.Store.Root);
        Assert.True(reloaded.Exists);
        Assert.Single(reloaded.LoadDevices());
        Assert.Equal(outcome.WindowsUpdateError, reloaded.LoadLastScan()!.SearchError);
    }

    [Fact]
    public void Scan_from_another_computer_of_the_same_model_takes_over_the_library()
    {
        var first = new ScanService(new FakeMachine("LAPTOP-A"), new FakePnp(), new FakeWua()).Run(null, _root, _ => { });
        var other = new LibraryInfo { Model = "latitude 3450", MachineName = "LAPTOP-B" };
        Assert.True(first.Info.IsSameModel(other));
        Assert.False(first.Info.IsSameMachine(other));

        var second = new ScanService(new FakeMachine("LAPTOP-B"), new FakePnp(), new FakeWua()).Run(first.Store.Root, _root, _ => { });

        Assert.Equal("LAPTOP-B", second.Store.LoadInfo()!.MachineName);
        Assert.True(second.Info.IsSameMachine(other));
    }

    [Fact]
    public void Scan_from_another_model_does_not_take_over_the_library()
    {
        var first = new ScanService(new FakeMachine("LAPTOP-A"), new FakePnp(), new FakeWua()).Run(null, _root, _ => { });

        new ScanService(new FakeMachine("DESKTOP-B", "Precision 5570"), new FakePnp(), new FakeWua()).Run(first.Store.Root, _root, _ => { });

        Assert.Equal("LAPTOP-A", first.Store.LoadInfo()!.MachineName);
    }

    [Fact]
    public void Scan_keeps_existing_library_settings()
    {
        var service = new ScanService(new FakeMachine(), new FakePnp(), new FakeWua());
        var first = service.Run(null, _root, _ => { });
        var info = first.Store.LoadInfo()!;
        info.TargetRelease = "25H2";
        first.Store.SaveInfo(info);

        var second = service.Run(null, _root, _ => { });

        Assert.Equal("25H2", second.Info.TargetRelease);
    }

    [Theory]
    [InlineData("Dell Inc.", "Dell")]
    [InlineData("HP", "HP")]
    [InlineData("LENOVO", "LENOVO")]
    public void Manufacturer_names_are_shortened(string raw, string expected) =>
        Assert.Equal(expected, MachineInfo.ShortManufacturer(raw));
}
