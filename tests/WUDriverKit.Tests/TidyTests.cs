using WUDriverKit.Capture;
using WUDriverKit.Library;
using WUDriverKit.Packages;
using WUDriverKit.WindowsUpdate;

namespace WUDriverKit.Tests;

public sealed class TidyTests : IDisposable
{
    private const string Smbus = @"PCI\VEN_8086&DEV_A0A3";
    private const string Spi = @"PCI\VEN_8086&DEV_A0A4";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "uck-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static PackageRecord Pkg(string folder, string[] ids, params (string File, string Version)[] infs) => new()
    {
        Folder = folder, Class = "System", Provider = "Intel", Name = folder, Version = infs[0].Version,
        SupportedHardwareIds = [.. ids],
        Infs = infs.Select(i => new PackageInf { FileName = i.File, Version = i.Version }).ToList(),
    };

    [Fact]
    public void A_package_fully_carried_by_a_newer_one_is_superseded()
    {
        var graphics = Pkg("Display 7088", [Smbus], ("iigd_dch.inf", "32.0.101.7088"), ("igs.inf", "32.0.101.7088"));
        var oldSoftware = Pkg("igs 7085", [Smbus], ("igs.inf", "32.0.101.7085"));
        var unrelated = Pkg("heci", [Spi], ("heci.inf", "2603.9.4.0"));

        var result = LibraryTidy.FindSuperseded([graphics, oldSoftware, unrelated], new HashSet<string> { Smbus, Spi });

        var only = Assert.Single(result);
        Assert.Same(oldSoftware, only.Package);
        Assert.Same(graphics, only.ReplacedBy);
    }

    [Fact]
    public void Same_inf_name_for_different_hardware_is_not_superseded()
    {
        var bios = Pkg("BIOS", [@"UEFI\RES_{AAAA}"], ("firmware.inf", "1.49.0.0"));
        var dock = Pkg("Dock", [@"UEFI\RES_{BBBB}"], ("firmware.inf", "1.0.0.0"));

        Assert.Empty(LibraryTidy.FindSuperseded([bios, dock], new HashSet<string> { @"UEFI\RES_{AAAA}", @"UEFI\RES_{BBBB}" }));
    }

    [Fact]
    public void Identical_versions_and_partial_overlaps_are_kept_and_reported()
    {
        var a = Pkg("A", [Smbus], ("chipset.inf", "10.1.24.7"), ("lpss.inf", "10.1.24.7"));
        var b = Pkg("B", [Smbus], ("chipset.inf", "10.1.24.7"), ("usb.inf", "10.1.24.7"));
        var ids = new HashSet<string> { Smbus };

        Assert.Empty(LibraryTidy.FindSuperseded([a, b], ids));
        Assert.Equal(["chipset.inf"], Assert.Single(LibraryTidy.FindOverlaps([a, b], ids)).SharedInfs);
    }

    private sealed class FakeWua(string cat) : IWindowsUpdateClient
    {
        public List<DriverOffer> SearchDriverOffers() => [];
        public List<DriverHistoryEntry> GetUpdateHistory() => [];

        public void DownloadTo(DriverOffer offer, string folder, Action<DownloadProgress>? onProgress = null)
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "chipset.cat"), cat);
            File.WriteAllText(Path.Combine(folder, "chipset.inf"), $"""
                [Version]
                Class = System
                Provider = INTEL
                DriverVer = 07/18/1968,10.1.24.7
                [Manufacturer]
                INTEL = Models,NTamd64
                [Models.NTamd64]
                SMBus = Install, {Smbus}
                SPI = Install, {Spi}
                """);
        }
    }

    [Fact]
    public void One_package_offered_for_two_devices_is_stored_once_and_named_after_its_inf()
    {
        var store = new LibraryStore(_root);
        var devices = new List<DeviceRecord>
        {
            new() { Name = "Intel SMBus - A0A3", InstanceId = "1", HardwareIds = [Smbus] },
            new() { Name = "Intel SPI (flash) Controller - A0A4", InstanceId = "2", HardwareIds = [Spi] },
        };
        var service = new DownloadService(new FakeWua("signed-catalog"), new PackageBuilder(new ExpandCabExtractor(), _ => []));

        var outcome = service.Run(store, devices,
        [
            new DriverOffer { UpdateId = "u1", Title = "INTEL Driver Update (10.1.24.7)", DriverHardwareId = Smbus, DriverModel = "Intel SMBus - A0A3" },
            new DriverOffer { UpdateId = "u2", Title = "INTEL Driver Update (10.1.24.7)", DriverHardwareId = Spi, DriverModel = "Intel SPI (flash) Controller - A0A4" },
        ], _ => { });

        Assert.Single(outcome.Added);
        Assert.Single(outcome.AlreadyPresent);
        var package = Assert.Single(store.LoadPackages());
        Assert.Equal("System - INTEL - chipset - 10.1.24.7", package.Folder);
        Assert.Equal(["u1", "u2"], package.UpdateIds);
        Assert.Equal(2, package.AppliesTo.Count);
    }

    [Fact]
    public void Tidy_moves_superseded_packages_to_history()
    {
        var store = new LibraryStore(_root);
        store.SaveDevices([new DeviceRecord { Name = "GPU", InstanceId = "1", HardwareIds = [Smbus] }]);
        foreach (var package in new[]
        {
            Pkg("Display 7088", [Smbus], ("iigd_dch.inf", "32.0.101.7088"), ("igs.inf", "32.0.101.7088")),
            Pkg("igs 7085", [Smbus], ("igs.inf", "32.0.101.7085")),
        })
        {
            var record = package with { Fingerprint = package.Folder, Folder = PackageBuilder.FolderName(package) };
            store.SavePackage(record);
        }

        var outcome = LibraryTidy.Run(store);

        Assert.Single(outcome.Superseded);
        Assert.Single(store.LoadPackages());
        var retired = Assert.Single(Directory.GetDirectories(store.PathOf(Path.Combine("History", "Superseded"))));
        Assert.Contains("igs 7085", retired);
        Assert.Contains("SupersededBy", File.ReadAllText(Path.Combine(retired, "package.json")));
    }

    [Fact]
    public void A_newer_date_wins_over_a_bigger_version_number()
    {
        PackageRecord Clarity(string folder, string version, DateTime date) => new()
        {
            Folder = folder, SupportedHardwareIds = [Smbus],
            Infs = [new PackageInf { FileName = "voiceclarity.inf", Version = version, Date = date }],
        };
        var renumbered = Clarity("new", "1.0.4.7057", new DateTime(2026, 6, 16));
        var installed = Clarity("old", "10.0.26100.6710", new DateTime(2026, 3, 31));

        var only = Assert.Single(LibraryTidy.FindSuperseded([renumbered, installed], new HashSet<string> { Smbus }));

        Assert.Same(installed, only.Package);
    }

    [Fact]
    public void The_same_build_stored_twice_keeps_the_first_copy()
    {
        var first = Pkg("first", [Smbus], ("heci.inf", "2603.9.4.0")) with { Fingerprint = "F", AddedUtc = new DateTime(2026, 9, 1) };
        var second = Pkg("second", [Smbus], ("heci.inf", "2603.9.4.0")) with { Fingerprint = "F", AddedUtc = new DateTime(2026, 9, 18) };

        var only = Assert.Single(LibraryTidy.FindSuperseded([second, first], new HashSet<string> { Smbus }));

        Assert.Same(second, only.Package);
    }

    /// <summary>
    /// Intel dates its chipset INFs 1968-07-18 or 1970-01-01 on purpose; such a date is no date (the user's rule, 2026-09-23:
    /// the Edge Gateway 5200 runs 10.1.7.4 dated 1968, and the tool must let it into the library over 10.1.1.38 dated 2016).
    /// </summary>
    [Fact]
    public void A_placeholder_date_before_2000_is_no_date_so_the_version_decides()
    {
        Assert.True(LibraryTidy.CompareAge("10.1.7.4", new DateTime(1968, 7, 18), "10.1.1.38", new DateTime(2016, 10, 3)) > 0);
        Assert.True(LibraryTidy.CompareAge("10.1.1.42", new DateTime(1970, 1, 1), "10.1.7.4", new DateTime(1968, 7, 18)) < 0);
        Assert.True(LibraryTidy.CompareAge("1.0.0.1", new DateTime(2026, 1, 1), "9.9.9.9", new DateTime(2025, 1, 1)) > 0);   // real dates: date first, as before
        Assert.Null(LibraryTidy.RealDate(new DateTime(1968, 7, 18)));
        Assert.Equal(new DateTime(2016, 10, 3), LibraryTidy.RealDate(new DateTime(2016, 10, 3)));
    }

    [Fact]
    public void Newest_picks_by_the_same_rule_and_keeps_the_first_on_a_tie()
    {
        var items = new[] { ("10.1.1.38", (DateTime?)new DateTime(2016, 10, 3)), ("10.1.7.4", new DateTime(1968, 7, 18)), ("10.1.7.4", new DateTime(1968, 7, 17)) };
        var newest = LibraryTidy.Newest(items, i => i.Item1, i => i.Item2);
        Assert.Equal(new DateTime(1968, 7, 18), newest.Item2);
        Assert.Null(LibraryTidy.Newest(Array.Empty<(string, DateTime?)>(), i => i.Item1, i => i.Item2).Item1);
    }

    [Fact]
    public void A_chipset_package_dated_1968_supersedes_the_lower_version_dated_2016()
    {
        var newer = Pkg("GMM 10.1.7.4", [@"PCI\VEN_8086&DEV_1911"], ("gmm.inf", "10.1.7.4")) with { Date = new DateTime(1968, 7, 18) };
        newer = newer with { Infs = newer.Infs.Select(i => i with { Date = new DateTime(1968, 7, 18) }).ToList() };
        var older = Pkg("GMM 10.1.1.38", [@"PCI\VEN_8086&DEV_1911"], ("gmm.inf", "10.1.1.38")) with { Date = new DateTime(2016, 10, 3) };
        older = older with { Infs = older.Infs.Select(i => i with { Date = new DateTime(2016, 10, 3) }).ToList() };

        var result = LibraryTidy.FindSuperseded([older, newer], new HashSet<string> { @"PCI\VEN_8086&DEV_1911" });

        var only = Assert.Single(result);
        Assert.Same(older, only.Package);
        Assert.Same(newer, only.ReplacedBy);
    }
}
