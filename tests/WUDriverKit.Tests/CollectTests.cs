using WUDriverKit.Capture;
using WUDriverKit.Library;
using WUDriverKit.Packages;
using WUDriverKit.Platform;

namespace WUDriverKit.Tests;

public sealed class CollectTests : IDisposable
{
    private const string Gpu = @"PCI\VEN_8086&DEV_9A49";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "uck-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static string Inf(string driverClass, string version, string file = "") => $"""
        [Version]
        Class = {driverClass}
        Provider = %P%
        DriverVer = 03/03/2026,{version}
        [Manufacturer]
        %P% = Models,NTamd64
        [Models.NTamd64]
        %D% = Install, {Gpu}
        [SourceDisksNames]
        1 = disk
        [SourceDisksFiles]
        {file}
        [Strings]
        P = "Intel Corporation"
        D = "Device"
        """;

    private StorePackage Package(string oem, string fileName, string driverClass, string version, bool withBinary = false)
    {
        var folder = Path.Combine(_root, "store", oem);
        Directory.CreateDirectory(folder);
        var text = Inf(driverClass, version, withBinary ? "igdkmd64.sys = 1" : "");
        File.WriteAllText(Path.Combine(folder, fileName), text);
        if (withBinary) File.WriteAllText(Path.Combine(folder, "igdkmd64.sys"), "binary");
        return new StorePackage(oem, folder, InfFile.Parse(fileName, text));
    }

    private static DeviceRecord GpuDevice => new()
    {
        Name = "Intel(R) Iris(R) Xe Graphics", InstanceId = @"PCI\X", HardwareIds = [Gpu],
        DriverInf = "oem212.inf", DriverVersion = "32.0.101.7085", MatchingDeviceId = Gpu,
    };

    [Fact]
    public void Candidates_mark_bound_drivers_and_only_the_newest_extension()
    {
        var candidates = CollectService.FindCandidates(
        [
            Package("oem212.inf", "iigd_dch.inf", "Display", "32.0.101.7085"),
            Package("oem100.inf", "iigd_ext.inf", "Extension", "32.0.101.7085"),
            Package("oem101.inf", "iigd_ext.inf", "Extension", "32.0.101.7088"),
            Package("oem050.inf", "iigd_dch.inf", "Display", "31.0.101.1000"),
        ], [GpuDevice]);

        Assert.Equal(["oem212.inf", "oem101.inf"], candidates.Where(c => c.InUse).Select(c => c.Package.OemInf));
        Assert.Equal("older extension version", candidates.Single(c => c.Package.OemInf == "oem100.inf").Reason);
        Assert.Equal("not used by a present device", candidates.Single(c => c.Package.OemInf == "oem050.inf").Reason);
    }

    [Fact]
    public void Collect_copies_the_package_names_it_and_takes_the_title_from_history()
    {
        var store = new LibraryStore(Path.Combine(_root, "lib"));
        var candidates = CollectService.FindCandidates(
            [Package("oem212.inf", "iigd_dch.inf", "Display", "32.0.101.7085", withBinary: true)], [GpuDevice]);
        var history = new List<DriverHistoryEntry>
        {
            new("hist-id", "Intel Corporation Display Driver Update (32.0.101.7085)", null),
            new("other", "Realtek Audio Driver Update (6.0.1.1)", null),
        };

        var outcome = new CollectService(new PackageBuilder(new ExpandCabExtractor(), _ => [])).Run(store, candidates, history, _ => { });

        var added = Assert.Single(outcome.Added);
        Assert.Equal("Display - Intel Corporation - Intel Iris Xe Graphics - 32.0.101.7085", added.Folder);
        Assert.Equal("WindowsUpdateHistory", added.TitleSource);
        Assert.Equal(["hist-id"], added.UpdateIds);
        Assert.Equal(Gpu, added.MatchedHardwareId);
        Assert.True(File.Exists(store.PathOf(Path.Combine("Drivers", added.Folder, "igdkmd64.sys"))));
        Assert.True(File.Exists(Path.Combine(candidates[0].Package.Folder, "igdkmd64.sys")));
        Assert.Equal(["oem212.inf"], Directory.GetDirectories(Path.Combine(_root, "store")).Select(Path.GetFileName));

        var again = new CollectService(new PackageBuilder(new ExpandCabExtractor(), _ => [])).Run(store, candidates, [], _ => { });
        Assert.Single(again.AlreadyPresent);
    }

    [Fact]
    public void Without_history_the_title_is_generated_in_windows_update_style()
    {
        var store = new LibraryStore(Path.Combine(_root, "lib"));
        var candidates = CollectService.FindCandidates([Package("oem212.inf", "iigd_dch.inf", "Display", "32.0.101.7085")], [GpuDevice]);

        var added = Assert.Single(new CollectService(new PackageBuilder(new ExpandCabExtractor(), _ => [])).Run(store, candidates, [], _ => { }).Added);

        Assert.Equal("Intel Corporation Display Driver Update (32.0.101.7085)", added.OfferTitle);
        Assert.Equal("Generated", added.TitleSource);
    }

    [Fact]
    public void Old_style_folders_are_renamed()
    {
        var store = new LibraryStore(Path.Combine(_root, "lib"));
        var old = new PackageRecord
        {
            Folder = "Intel Corporation - Display - Intel(R) Iris(R) Xe Graphics - 32.0.101.7088",
            Provider = "Intel Corporation", Class = "Display", Name = "Intel(R) Iris(R) Xe Graphics", Version = "32.0.101.7088",
        };
        store.SavePackage(old);
        File.WriteAllText(store.PathOf(Path.Combine("Drivers", old.Folder, "a.inf")), Inf("Display", "32.0.101.7088"));

        LibraryTidy.Refresh(store);

        Assert.Equal("Display - Intel Corporation - Intel Iris Xe Graphics - 32.0.101.7088", Assert.Single(store.LoadPackages()).Folder);
        Assert.False(Directory.Exists(store.PathOf(Path.Combine("Drivers", old.Folder))));
    }

    [Fact]
    public void Extensions_carry_their_inf_name_and_classes_are_cased_consistently()
    {
        var store = new LibraryStore(Path.Combine(_root, "lib"));
        var candidates = CollectService.FindCandidates(
        [
            Package("oem101.inf", "iigd_ext.inf", "Extension", "32.0.101.7088"),
            Package("oem212.inf", "netwtw08.inf", "net", "24.40.0.4"),
        ], [GpuDevice]);

        var added = new CollectService(new PackageBuilder(new ExpandCabExtractor(), _ => [])).Run(store, candidates, [], _ => { }).Added;

        Assert.Equal(
        [
            "Extension - Intel Corporation - Intel Iris Xe Graphics (iigd_ext) - 32.0.101.7088",
            "Net - Intel Corporation - Intel Iris Xe Graphics - 24.40.0.4",
        ], added.Select(p => p.Folder).Order());
    }

    [Fact]
    public void Different_infs_with_the_same_name_are_kept_apart()
    {
        var store = new LibraryStore(Path.Combine(_root, "lib"));
        var service = new CollectService(new PackageBuilder(new ExpandCabExtractor(), _ => []));
        var first = new CollectCandidate(Package("oem1.inf", "dptf_acpi.inf", "System", "8.7.1.1"), [GpuDevice], true, "in use");
        var second = new CollectCandidate(Package("oem2.inf", "dptf_cpu.inf", "System", "8.7.1.1"), [GpuDevice], true, "in use");

        var outcome = service.Run(store, [first, second], [], _ => { });

        Assert.Equal(2, outcome.Added.Count);
        Assert.Contains("(dptf_cpu)", outcome.Added[1].Folder);
    }

    [Fact]
    public void Packages_staged_by_the_deployment_are_told_apart_from_later_ones()
    {
        var installed = new DateTime(2025, 12, 15, 17, 19, 26);
        StorePackage At(string oem, DateTime staged) => Package(oem, oem.Replace("oem", "drv"), "System", "1.0.0.0") with { StagedOn = staged };

        var candidates = CollectService.FindCandidates(
        [
            At("oem1.inf", installed.AddHours(-2)),
            At("oem2.inf", installed.AddSeconds(18)),
            At("oem3.inf", installed.AddHours(3)),
            At("oem4.inf", installed.AddDays(200)),
        ], [], installed);

        Assert.Equal(["oem3.inf", "oem4.inf"],
            candidates.Where(c => c.AddedAfterInstall).Select(c => c.Package.OemInf).Order());
    }

    [Fact]
    public void Store_entries_split_from_one_package_share_a_catalog_but_are_both_kept()
    {
        var store = new LibraryStore(Path.Combine(_root, "lib"));
        var graphics = Package("oem1.inf", "iigd_dch.inf", "Display", "32.0.101.7085");
        var panel = Package("oem2.inf", "cui_dch.inf", "SoftwareComponent", "32.0.101.7085");
        foreach (var package in new[] { graphics, panel })
            File.WriteAllText(Path.Combine(package.Folder, "igdlh.cat"), "one shared signed catalog");

        var outcome = new CollectService(new PackageBuilder(new ExpandCabExtractor(), _ => [])).Run(store,
        [
            new CollectCandidate(graphics, [GpuDevice], true, "in use"),
            new CollectCandidate(panel, [GpuDevice with { Name = "Intel Graphics Control Panel", InstanceId = "SWC" }], true, "in use"),
        ], [], _ => { });

        Assert.Equal(2, outcome.Added.Count);
        Assert.Equal(2, store.LoadPackages().Select(p => p.Fingerprint).Distinct().Count());
    }
}
