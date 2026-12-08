using WUDriverKit.Capture;
using WUDriverKit.Library;
using WUDriverKit.Packages;

namespace WUDriverKit.Tests;

public sealed class ImportTests : IDisposable
{
    private const string Gpu = @"PCI\VEN_8086&DEV_9A49";
    private const string Nic = @"PCI\VEN_8086&DEV_15FC";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "uck-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static string Inf(string driverClass, string version, string hardwareId, string file = "") => $"""
        [Version]
        Class = {driverClass}
        Provider = %P%
        DriverVer = 03/03/2026,{version}
        [Manufacturer]
        %P% = Models,NTamd64
        [Models.NTamd64]
        %D% = Install, {hardwareId}
        [SourceDisksNames]
        1 = disk
        [SourceDisksFiles]
        {file}
        [Strings]
        P = "Intel Corporation"
        D = "Device"
        """;

    private string Source(params string[] parts) => Path.Combine([_root, "source", .. parts]);

    private void Write(string folder, string fileName, string text)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, fileName), text);
    }

    private LibraryStore Library()
    {
        var store = new LibraryStore(Path.Combine(_root, "lib"));
        store.SaveDevices([new DeviceRecord { Name = "Intel(R) Iris(R) Xe Graphics", InstanceId = @"PCI\X", HardwareIds = [Gpu], DriverVersion = "32.0.101.7000" }]);
        return store;
    }

    private static ImportService Service => new(new PackageBuilder(new ExpandCabExtractor(), _ => []));

    [Fact]
    public void A_folder_with_a_driver_is_imported_with_its_subfolders()
    {
        Write(Source(), "iigd_dch.inf", Inf("Display", "32.0.101.7085", Gpu, @"igdkmd64.sys = 1,x64"));
        Write(Source("x64"), "igdkmd64.sys", "binary");
        var store = Library();

        var outcome = Service.Run(store, Source(), _ => { });

        var added = Assert.Single(outcome.Added);
        Assert.Empty(outcome.Failed);
        Assert.Equal("Folder", added.Source);
        Assert.Equal("32.0.101.7085", added.Version);
        Assert.Equal(@"PCI\X", Assert.Single(added.AppliesTo).InstanceId);
        Assert.True(File.Exists(Path.Combine(store.Root, "Drivers", added.Folder, "x64", "igdkmd64.sys")));
        Assert.True(File.Exists(Source("x64", "igdkmd64.sys")));   // the source folder is left as it was
    }

    [Fact]
    public void Importing_the_same_folder_twice_adds_nothing_new()
    {
        Write(Source(), "iigd_dch.inf", Inf("Display", "32.0.101.7085", Gpu));
        var store = Library();
        Service.Run(store, Source(), _ => { });

        var again = Service.Run(store, Source(), _ => { });

        Assert.Empty(again.Added);
        Assert.Single(again.AlreadyPresent);
        Assert.Single(store.LoadPackages());
    }

    [Fact]
    public void Each_driver_folder_under_the_chosen_folder_is_its_own_package_and_others_models_drivers_are_skipped()
    {
        Write(Source("video"), "iigd_dch.inf", Inf("Display", "32.0.101.7085", Gpu));
        Write(Source("network", "win11"), "e2f.inf", Inf("Net", "2.1.5.3", Nic));
        File.WriteAllText(Source("autorun.inf"), "[autorun]");
        var store = Library();

        Assert.Equal([Source("network", "win11"), Source("video")], ImportService.FindDriverFolders(Source()));
        var outcome = Service.Run(store, Source(), _ => { });

        Assert.Equal("Display", Assert.Single(outcome.Added).Class);
        Assert.Contains("e2f.inf", Assert.Single(outcome.Skipped));
        Assert.Empty(outcome.Failed);
        Assert.Single(store.LoadPackages());
    }

    [Fact]
    public void An_incomplete_driver_is_reported_as_failed_and_not_added()
    {
        Write(Source(), "iigd_dch.inf", Inf("Display", "32.0.101.7085", Gpu, "igdkmd64.sys = 1"));
        var store = Library();

        var outcome = Service.Run(store, Source(), _ => { });

        Assert.Empty(outcome.Added);
        Assert.Contains("incomplete", Assert.Single(outcome.Failed).Reason);
        Assert.Empty(store.LoadPackages());
    }

    [Fact]
    public void A_folder_without_an_inf_or_inside_the_library_is_refused()
    {
        Write(Source(), "setup.exe", "binary");
        var store = Library();

        Assert.Contains("no .inf file", Assert.Throws<InvalidOperationException>(() => Service.Run(store, Source(), _ => { })).Message);
        Assert.Throws<InvalidOperationException>(() => Service.Run(store, Path.Combine(store.Root, "Drivers"), _ => { }));
        Assert.Throws<InvalidOperationException>(() => Service.Run(store, _root, _ => { }));
    }
}
