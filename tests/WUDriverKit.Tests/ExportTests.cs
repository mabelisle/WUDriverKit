using System.Text.Json;
using WUDriverKit.Export;
using WUDriverKit.Library;

namespace WUDriverKit.Tests;

public sealed class ExportTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "uck-tests-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTime Day1 = new(2026, 9, 21, 15, 0, 0, DateTimeKind.Utc);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static string Inf(string version, string sourceFile) => $"""
        [Version]
        Class = System
        Provider = %P%
        DriverVer = 03/03/2026,{version}
        CatalogFile = a.cat
        [SourceDisksNames]
        1 = disk,,,x64
        [SourceDisksFiles]
        {sourceFile} = 1
        [Strings]
        P = "Intel"
        """;

    private LibraryStore NewLibrary()
    {
        var store = new LibraryStore(Path.Combine(_root, "Library", "Dell-Latitude-3450-Win11-24H2"));
        store.SaveInfo(new LibraryInfo { Manufacturer = "Dell", Model = "Latitude 3450", WindowsRelease = "24H2" });
        return store;
    }

    /// <summary>A package on disk: INF, fake catalog, one binary in a subfolder, and the library's package.json.</summary>
    private static PackageRecord AddPackage(LibraryStore store, string folder, string version, string fingerprint, bool firmware = false)
    {
        var record = new PackageRecord
        {
            Folder = folder, Class = firmware ? "Firmware" : "System", Provider = "Intel", Name = folder, Version = version, Date = new DateTime(2026, 3, 3),
            IsFirmware = firmware, Source = "WindowsUpdate", Fingerprint = fingerprint, InfFiles = ["a.inf"],
            AppliesTo = [new PackageDevice { Name = "Some device", InstanceId = @"PCI\X" }],
        };
        store.SavePackage(record);
        var path = store.PathOf(Path.Combine(firmware ? "Firmware" : "Drivers", folder));
        Directory.CreateDirectory(Path.Combine(path, "x64"));
        File.WriteAllText(Path.Combine(path, "a.inf"), Inf(version, "driver.sys"));
        File.WriteAllText(Path.Combine(path, "a.cat"), "catalog " + fingerprint);
        File.WriteAllText(Path.Combine(path, "x64", "driver.sys"), "binary " + fingerprint);
        return record;
    }

    // Fake .cat text files cannot be read by the real catalog API.
    private static BundleExporter Exporter => new(_ => []);
    private static BundleVerifier Verifier => new(_ => []);

    [Fact]
    public void Export_copies_the_active_packages_only_and_writes_a_manifest_and_an_index()
    {
        var store = NewLibrary();
        AddPackage(store, "System - Intel - Chipset - 1.0", "1.0", "F1");
        AddPackage(store, "Firmware - Dell - BIOS - 1.24", "1.24", "F2", firmware: true);
        // Retired and cached content must never travel.
        Directory.CreateDirectory(store.PathOf(@"History\Superseded\System - Intel - Old - 0.9"));
        File.WriteAllText(store.PathOf(@"History\Superseded\System - Intel - Old - 0.9\old.inf"), "old");
        Directory.CreateDirectory(store.PathOf(@"Cache\staging"));

        var result = Exporter.Export(store, Path.Combine(_root, "Bundles"), now: Day1);

        Assert.Equal("Bundle-Latitude-3450-Win11-24H2-" + Day1.ToLocalTime().ToString("yyyy-MM-dd"), Path.GetFileName(result.BundlePath));
        // "Bundle-Latitude-3450-Win11-24H2-2026-09-21" + "/" + the longest file path below it.
        Assert.Equal(42 + 1 + "Drivers/System - Intel - Chipset - 1.0/x64/driver.sys".Length, result.Manifest.LongestPath);
        Assert.Equal(259 - 1 - result.Manifest.LongestPath, result.Manifest.PathBudget);
        var files = Directory.GetFiles(result.BundlePath, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(result.BundlePath, f).Replace('\\', '/')).Order().ToList();
        Assert.Equal(
        [
            "Changes.txt", "Drivers.csv", "Drivers.html",
            "Drivers/System - Intel - Chipset - 1.0/a.cat", "Drivers/System - Intel - Chipset - 1.0/a.inf", "Drivers/System - Intel - Chipset - 1.0/x64/driver.sys",
            "Firmware/Firmware - Dell - BIOS - 1.24/a.cat", "Firmware/Firmware - Dell - BIOS - 1.24/a.inf", "Firmware/Firmware - Dell - BIOS - 1.24/x64/driver.sys",
            "manifest.json",
        ], files);

        var manifest = JsonSerializer.Deserialize<BundleManifest>(File.ReadAllText(Path.Combine(result.BundlePath, "manifest.json")))!;
        Assert.Equal(6, manifest.Files.Count);
        var sys = manifest.Files.Single(f => f.Path == "Drivers/System - Intel - Chipset - 1.0/x64/driver.sys");
        Assert.Equal(BundleExporter.Hash(Path.Combine(result.BundlePath, "Drivers", "System - Intel - Chipset - 1.0", "x64", "driver.sys")), sys.Sha256);
        Assert.All(manifest.Packages, p => Assert.Equal("ADD", p.Change));
        Assert.Contains("First export", File.ReadAllText(Path.Combine(result.BundlePath, "Changes.txt")));
        Assert.Contains("System - Intel - Chipset - 1.0", File.ReadAllText(Path.Combine(result.BundlePath, "Drivers.html")));
        Assert.Contains("Some device", File.ReadAllText(Path.Combine(result.BundlePath, "Drivers.csv")));
        Assert.True(Verifier.Verify(result.BundlePath).Ok);
    }

    [Fact]
    public void The_next_export_lists_what_to_add_remove_and_keep_against_the_previous_one()
    {
        var store = NewLibrary();
        var kept = AddPackage(store, "System - Intel - Chipset - 1.0", "1.0", "F1");
        var old = AddPackage(store, "System - Intel - Serial IO - 30.1", "30.1", "F2");
        var gone = AddPackage(store, "System - Intel - Dropped - 5.0", "5.0", "F3");
        var first = Exporter.Export(store, Path.Combine(_root, "Bundles"), now: Day1);

        var replacement = AddPackage(store, "System - Intel - Serial IO - 30.2", "30.2", "F4");
        store.Supersede(old, replacement);
        Directory.Delete(store.PathOf(Path.Combine("Drivers", gone.Folder)), recursive: true);

        var second = Exporter.Export(store, Path.Combine(_root, "Bundles"), now: Day1.AddHours(1));

        // Same day: the first bundle is never written over.
        Assert.Equal(Path.GetFileName(first.BundlePath) + "-2", Path.GetFileName(second.BundlePath));
        Assert.Equal(Path.GetFileName(first.BundlePath), second.Manifest.PreviousBundle);
        Assert.Equal([("System - Intel - Chipset - 1.0", "KEEP"), ("System - Intel - Serial IO - 30.2", "ADD")], second.Manifest.Packages.Select(p => (p.Folder, p.Change)));
        Assert.Equal(
        [
            ("System - Intel - Dropped - 5.0", ""),
            ("System - Intel - Serial IO - 30.1", "System - Intel - Serial IO - 30.2"),
        ], second.Manifest.Removed.Select(r => (r.Folder, r.ReplacedBy)).Order());
        var changes = File.ReadAllText(Path.Combine(second.BundlePath, "Changes.txt"));
        Assert.Contains("ADD to SCCM (1)", changes);
        Assert.Contains("REMOVE from SCCM (2)", changes);
        Assert.Contains("replaced by System - Intel - Serial IO - 30.2", changes);
        Assert.Contains("KEEP (unchanged) (1)", changes);
        Assert.False(Directory.Exists(Path.Combine(second.BundlePath, "Drivers", old.Folder)));
    }

    [Fact]
    public void A_removed_package_leaves_the_active_set_stays_recoverable_and_shows_as_REMOVE_in_the_next_export()
    {
        var store = NewLibrary();
        AddPackage(store, "System - Intel - Chipset - 1.0", "1.0", "F1");
        var unwanted = AddPackage(store, "System - Intel - Thunderbolt - 1.41", "1.41", "F2");
        Exporter.Export(store, Path.Combine(_root, "Bundles"), now: Day1);

        var movedTo = store.Remove(unwanted);

        Assert.Equal(["System - Intel - Chipset - 1.0"], store.LoadPackages().Select(p => p.Folder));
        Assert.Equal(store.PathOf(@"History\Removed\System - Intel - Thunderbolt - 1.41"), movedTo);
        Assert.True(File.Exists(Path.Combine(movedTo, "x64", "driver.sys")));      // moved whole, not deleted
        Assert.NotNull(JsonSerializer.Deserialize<PackageRecord>(File.ReadAllText(Path.Combine(movedTo, "package.json")))!.RemovedUtc);
        Assert.Empty(store.LoadSuperseded());                                       // removed is not "replaced by a newer build"

        var next = Exporter.Export(store, Path.Combine(_root, "Bundles"), now: Day1.AddHours(1));
        var removed = Assert.Single(next.Manifest.Removed);
        Assert.Equal(("System - Intel - Thunderbolt - 1.41", ""), (removed.Folder, removed.ReplacedBy));
        Assert.Contains("(no longer in the library)", File.ReadAllText(Path.Combine(next.BundlePath, "Changes.txt")));
        Assert.Throws<InvalidOperationException>(() => store.Remove(unwanted));     // already gone
    }

    [Fact]
    public void A_package_that_is_not_intact_stops_the_export_and_leaves_no_bundle()
    {
        var store = NewLibrary();
        var package = AddPackage(store, "System - Intel - Chipset - 1.0", "1.0", "F1");
        File.Delete(store.PathOf(Path.Combine("Drivers", package.Folder, "x64", "driver.sys")));

        var missing = Assert.Throws<BundleProblemException>(() => Exporter.Export(store, Path.Combine(_root, "Bundles"), now: Day1));
        Assert.Contains("driver.sys", Assert.Single(missing.Problems));

        AddPackage(store, package.Folder, "1.0", "F1");
        var unsigned = Assert.Throws<BundleProblemException>(() => new BundleExporter(_ => ["x64\\driver.sys"]).Export(store, Path.Combine(_root, "Bundles"), now: Day1));
        Assert.Contains("not covered by a valid catalog", Assert.Single(unsigned.Problems));

        Assert.False(Directory.Exists(Path.Combine(_root, "Bundles")) && Directory.GetDirectories(Path.Combine(_root, "Bundles")).Length > 0);
        Assert.Null(store.LoadLastExport());
    }

    [Fact]
    public void Verify_finds_a_changed_a_missing_and_an_extra_file_in_a_copied_bundle()
    {
        var store = NewLibrary();
        AddPackage(store, "System - Intel - Chipset - 1.0", "1.0", "F1");
        AddPackage(store, "System - Intel - Serial IO - 30.1", "30.1", "F2");
        var bundle = Exporter.Export(store, Path.Combine(_root, "Bundles"), now: Day1).BundlePath;

        // The USB-stick case: same size, other content.
        var damaged = Path.Combine(bundle, "Drivers", "System - Intel - Chipset - 1.0", "x64", "driver.sys");
        File.WriteAllText(damaged, new string('x', (int)new FileInfo(damaged).Length));
        File.Delete(Path.Combine(bundle, "Drivers", "System - Intel - Serial IO - 30.1", "a.cat"));
        File.WriteAllText(Path.Combine(bundle, "Drivers", "System - Intel - Chipset - 1.0", "stray.dll"), "?");

        var result = Verifier.Verify(bundle);

        Assert.False(result.Ok);
        Assert.Equal(["Drivers/System - Intel - Chipset - 1.0/x64/driver.sys"], result.Changed);
        Assert.Equal(["Drivers/System - Intel - Serial IO - 30.1/a.cat"], result.Missing);
        Assert.Equal(["Drivers/System - Intel - Chipset - 1.0/stray.dll"], result.Extra);
        Assert.Equal((6, 2), (result.FilesChecked, result.PackagesChecked));
        Assert.Throws<InvalidOperationException>(() => Verifier.Verify(_root));
    }
}
