using WUDriverKit.Capture;
using WUDriverKit.Cli;
using WUDriverKit.Library;
using WUDriverKit.Packages;
using WUDriverKit.Platform;
using WUDriverKit.WindowsUpdate;

namespace WUDriverKit.Tests;

public sealed class DownloadTests : IDisposable
{
    private const string Gpu = @"PCI\VEN_8086&DEV_9A49&SUBSYS_0B601028";

    private const string SampleInf = """
        ; sample
        [Version]
        Signature = "$WINDOWS NT$"
        Class = Display ; trailing comment
        Provider = %Intel%
        CatalogFile = igdlh.cat
        DriverVer = 06/17/2026,32.0.101.7088

        [Manufacturer]
        %Intel% = IntelGfx,NTamd64.10.0...16299

        [IntelGfx.NTamd64.10.0...16299]
        %iTGL% = iTGL_w10, PCI\VEN_8086&DEV_9A49
        "Quoted; name" = iTGL_w10, PCI\VEN_8086&DEV_9A49&SUBSYS_0B601028, PCI\VEN_8086&DEV_9A40

        [Strings]
        Intel = "Intel Corporation"
        iTGL = "Intel(R) Iris(R) Xe Graphics"
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "uck-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static DriverOffer Offer(string id, string title, string hardwareId, string driverClass = "Display", bool auto = false) =>
        new() { UpdateId = id, Title = title, DriverHardwareId = hardwareId, DriverClass = driverClass,
                DriverModel = "Intel(R) Iris(R) Xe Graphics", AutoSelect = auto };

    [Fact]
    public void Selector_keeps_newest_version_per_hardware_id_and_class()
    {
        var choices = OfferSelector.SelectNewest(
        [
            Offer("a", "Intel Corporation Extension Driver Update (32.0.101.7085)", Gpu, "Extension"),
            Offer("b", "Intel Corporation Extension Driver Update (32.0.101.7088)", Gpu, "Extension"),
            Offer("c", "Intel Corporation Display Driver Update (32.0.101.7088)", Gpu),
            Offer("d", "Intel Driver Update (9.5.0.1)", @"PCI\VEN_8086&DEV_A0E0", "System"),
            Offer("e", "Intel Driver Update (31.0.0.2)", @"PCI\VEN_8086&DEV_A0E0", "System"),
        ]);

        // Two extension offers for one device can be two extensions (the ExtensionId is inside the INF): both are kept.
        Assert.Equal(["c", "a", "b", "e"], choices.Select(c => c.Offer.UpdateId));
        Assert.All(choices.Take(3), c => Assert.Empty(c.Superseded));
        Assert.Equal("d", Assert.Single(choices[3].Superseded).UpdateId);
    }

    [Fact]
    public void Inf_parser_reads_identity_and_decorated_hardware_ids()
    {
        var inf = InfFile.Parse("igdlh.inf", SampleInf);

        Assert.Equal("Intel Corporation", inf.Provider);
        Assert.Equal("Display", inf.Class);
        Assert.Equal("32.0.101.7088", inf.Version);
        Assert.Equal(new DateTime(2026, 6, 17), inf.Date);
        Assert.True(inf.Supports(Gpu.ToLowerInvariant()));
        Assert.Equal(3, inf.HardwareIds.Count);
        Assert.All(inf.HardwareIds, h => Assert.Equal("NTamd64.10.0...16299", h.Decoration));
    }

    private sealed class FakeWua(Action<string> writePayload) : IWindowsUpdateClient
    {
        public List<DriverOffer> SearchDriverOffers() => [];

        public List<DriverHistoryEntry> GetUpdateHistory() => [];

        public void DownloadTo(DriverOffer offer, string folder, Action<DownloadProgress>? onProgress = null)
        {
            if (offer.UpdateId == "bad") throw new InvalidOperationException("access denied");
            Directory.CreateDirectory(folder);
            writePayload(folder);
        }
    }

    private sealed class FakeCabs : ICabExtractor
    {
        public void Extract(string cabPath, string destination)
        {
            Directory.CreateDirectory(destination);
            File.WriteAllText(Path.Combine(destination, "igdlh.inf"), File.ReadAllText(cabPath));
        }
    }

    [Fact]
    public void Download_builds_named_packages_dedupes_and_reports_failures()
    {
        var store = new LibraryStore(_root);
        var devices = new List<DeviceRecord>
        {
            new() { Name = "Intel(R) Iris(R) Xe Graphics", InstanceId = @"PCIX", HardwareIds = [Gpu], DriverVersion = "32.0.101.7085" },
        };
        var service = new DownloadService(
            new FakeWua(folder => File.WriteAllText(Path.Combine(folder, "payload.cab"), SampleInf)),
            new PackageBuilder(new FakeCabs(), _ => []));

        var outcome = service.Run(store, devices,
        [
            Offer("one", "Intel Corporation Display Driver Update (32.0.101.7088)", Gpu),
            Offer("two", "Intel Corporation Display Driver Update (32.0.101.7088)", @"PCI\VEN_8086&DEV_9A40"),
            Offer("bad", "Broken Driver Update (1.0.0.0)", @"PCI\VEN_1234&DEV_0001"),
        ], _ => { });

        var added = Assert.Single(outcome.Added);
        Assert.Equal("Display - Intel Corporation - Intel Iris Xe Graphics - 32.0.101.7088", added.Folder);
        Assert.True(File.Exists(store.PathOf(Path.Combine("Drivers", added.Folder, "igdlh.inf"))));
        Assert.Equal("32.0.101.7085", Assert.Single(added.AppliesTo).InstalledVersion);
        Assert.True(added.OfferedAsOptional);

        Assert.Single(outcome.AlreadyPresent);
        Assert.Equal(["one", "two"], Assert.Single(store.LoadPackages()).UpdateIds.Order());
        Assert.Equal("access denied", Assert.Single(outcome.Failed).Reason);
        Assert.False(Directory.Exists(store.PathOf(Path.Combine("Cache", "wu"))) &&
            Directory.GetDirectories(store.PathOf(Path.Combine("Cache", "wu"))).Length > 0);
    }

    [Fact]
    public void Expanded_payloads_keep_their_subfolders()
    {
        var store = new LibraryStore(_root);
        var service = new DownloadService(
            new FakeWua(folder =>
            {
                File.WriteAllText(Path.Combine(folder, "heci.inf"), SampleInf);
                Directory.CreateDirectory(Path.Combine(folder, "x64"));
                File.WriteAllText(Path.Combine(folder, "x64", "TeeDriverW10x64.sys"), "binary");
            }),
            new PackageBuilder(new FakeCabs(), _ => []));

        var outcome = service.Run(store, [], [Offer("me", "Intel System Driver Update (2603.9.4.0)", Gpu)], _ => { });

        var added = Assert.Single(outcome.Added);
        Assert.True(File.Exists(store.PathOf(Path.Combine("Drivers", added.Folder, "x64", "TeeDriverW10x64.sys"))));
    }

    private const string InfWithFiles = SampleInf + """

        [SourceDisksNames]
        1 = %Intel%,,,

        [SourceDisksFiles.amd64]
        TeeDriverW10x64.sys=1,.\x64
        """;

    [Fact]
    public void Inf_parser_lists_source_files_with_subfolders() =>
        Assert.Equal([@"x64\TeeDriverW10x64.sys"], InfFile.Parse("heci.inf", InfWithFiles).SourceFiles);

    /// <summary>Printer drivers (Canon TS3400 from Windows Update) keep their files inside a CAB named on the disk line; the CAB is what must exist.</summary>
    [Fact]
    public void Files_on_a_cab_disk_resolve_to_the_cab()
    {
        var inf = InfFile.Parse("TS3400P6.inf", SampleInf + """

            [SourceDisksNames]
            1   = %DISK1%,"PRNG6.cab",,,0x10,"TS3400P6.cat"
            3   = %DISK1%,"PrnCm.cab",,,0x10,"TS3400P6.cat"

            [SourceDisksFiles]
            CNMLR.DLL        = 1
            CNMPCOM8.DLL     = 1
            CNMCOMM.DLL      = 3
            """);
        Assert.Equal(["PRNG6.cab", "PrnCm.cab"], inf.SourceFiles);
    }

    [Fact]
    public void Incomplete_payload_is_rejected_and_a_broken_existing_package_is_replaced()
    {
        var store = new LibraryStore(_root);
        var complete = false;
        var service = new DownloadService(
            new FakeWua(folder =>
            {
                File.WriteAllText(Path.Combine(folder, "heci.inf"), InfWithFiles);
                if (!complete) return;
                Directory.CreateDirectory(Path.Combine(folder, "x64"));
                File.WriteAllText(Path.Combine(folder, "x64", "TeeDriverW10x64.sys"), "binary");
            }),
            new PackageBuilder(new FakeCabs(), _ => []));
        var offer = Offer("me", "Intel System Driver Update (2603.9.4.0)", Gpu);

        var first = service.Run(store, [], [offer], _ => { });
        Assert.Contains("TeeDriverW10x64.sys", Assert.Single(first.Failed).Reason);
        Assert.Empty(store.LoadPackages());

        // A package saved by an earlier, buggy run: present but missing its binary.
        var broken = store.PathOf(Path.Combine("Drivers", "Display - Intel Corporation - Intel Iris Xe Graphics - 32.0.101.7088"));
        Directory.CreateDirectory(broken);
        File.WriteAllText(Path.Combine(broken, "heci.inf"), InfWithFiles);

        complete = true;
        var second = service.Run(store, [], [offer], _ => { });
        Assert.Single(second.Added);
        Assert.True(File.Exists(Path.Combine(broken, "x64", "TeeDriverW10x64.sys")));
    }

    [Fact]
    public void Checklist_toggles_items_and_select_all()
    {
        var state = new ChecklistState([true, false, false]);

        state.Toggle();                       // header: not all checked -> check all
        Assert.True(state.AllChecked);
        state.Toggle();                       // header again -> none
        Assert.Equal(0, state.CheckedCount);

        state.Move(2); state.Toggle();        // second item
        state.Move(99); state.Toggle();       // clamps to the last item
        Assert.Equal([1, 2], state.CheckedIndexes());

        state.Move(-99);
        Assert.Equal(0, state.Cursor);
    }

    [Fact]
    public void Offers_not_newer_than_the_installed_driver_are_recognised()
    {
        var devices = new List<DeviceRecord>
        {
            new() { Name = "GPU", HardwareIds = [Gpu], DriverVersion = "32.0.101.7085", DriverDate = new DateTime(2026, 3, 3) },
            new() { Name = "Voice Clarity", HardwareIds = ["SWC\\VC"], DriverVersion = "10.0.26100.6710", DriverDate = new DateTime(2026, 3, 31) },
        };
        var extension7088 = new StorePackage("oem9.inf", "", InfFile.Parse("iigd_ext.inf", SampleInf.Replace("Class = Display", "Class = Extension")));
        bool Newer(DriverOffer o) => OfferSelector.IsNewerThan(o, OfferSelector.InstalledCounterpart(o, devices, [extension7088]));

        // The installed extension is 7088: an offer of that version is no upgrade. An older offer may be another
        // ExtensionId under the same file name (the offer does not say), so it counts as new; tidy retires it if it was not.
        Assert.False(Newer(Offer("a", "Intel Corporation Extension Driver Update (32.0.101.7088)", Gpu, "Extension") with { DriverVerDate = new DateTime(2026, 6, 17) }));
        Assert.True(Newer(Offer("a", "Intel Corporation Extension Driver Update (32.0.101.7085)", Gpu, "Extension") with { DriverVerDate = new DateTime(2026, 3, 3) }));
        Assert.True(Newer(Offer("b", "Intel Corporation Display Driver Update (32.0.101.7088)", Gpu) with { DriverVerDate = new DateTime(2026, 6, 17) }));
        Assert.False(Newer(Offer("c", "Intel Corporation Display Driver Update (32.0.101.7085)", Gpu) with { DriverVerDate = new DateTime(2026, 3, 3) }));
        // A renumbered driver: smaller version, newer date.
        Assert.True(Newer(Offer("d", "Microsoft Corporation AudioProcessingObject Driver Update (1.0.4.7057)", "SWC\\VC", "AudioProcessingObject") with { DriverVerDate = new DateTime(2026, 6, 16) }));
        // Nothing installed for the target: always worth offering.
        Assert.True(Newer(Offer("e", "Some Driver Update (1.0.0.0)", "PCI\\NEW")));
    }

    [Theory]
    [InlineData(20059, "19 KB")]
    [InlineData(5 * 1048576 + 524288, "5.5 MB")]
    [InlineData(3L * 1073741824, "3.0 GB")]
    [InlineData(0, "1 KB")]
    public void Sizes_are_readable(long bytes, string expected) => Assert.Equal(expected, Checklist.FormatSize(bytes));

    [Fact]
    public void Progress_bar_text_shows_percent_and_sizes()
    {
        Assert.Equal("      [###############...............]  50%  262.5 MB / 525.0 MB",
            ProgressBar.Format(50, 275251200, 550502400));
        Assert.Equal("      [##############################] 100%", ProgressBar.Format(140, 0, 0));
        Assert.EndsWith("  copying from the Windows Update cache", ProgressBar.Format(10, 1, 10, "copying from the Windows Update cache"));
    }

    [Fact]
    public void Cab_files_inside_an_expanded_driver_are_copied_untouched()
    {
        var store = new LibraryStore(_root);
        var service = new DownloadService(
            new FakeWua(folder =>
            {
                File.WriteAllText(Path.Combine(folder, "igdlh.inf"), SampleInf);
                File.WriteAllText(Path.Combine(folder, "dxg_on_android.cab"), "part of the driver, listed in its catalog");
            }),
            new PackageBuilder(new FakeCabs(), _ => []));

        var added = Assert.Single(service.Run(store, [], [Offer("gfx", "Intel Corporation Display Driver Update (32.0.101.7088)", Gpu)], _ => { }).Added);

        var cab = store.PathOf(Path.Combine("Drivers", added.Folder, "dxg_on_android.cab"));
        Assert.Equal("part of the driver, listed in its catalog", File.ReadAllText(cab));
    }

    [Fact]
    public void A_package_that_fails_its_signature_check_is_rejected()
    {
        var store = new LibraryStore(_root);
        var service = new DownloadService(
            new FakeWua(folder => File.WriteAllText(Path.Combine(folder, "igdlh.inf"), SampleInf)),
            new PackageBuilder(new FakeCabs(), _ => ["dxg_on_android.cab"]));

        var outcome = service.Run(store, [], [Offer("gfx", "Intel Corporation Display Driver Update (32.0.101.7088)", Gpu)], _ => { });

        Assert.Contains("dxg_on_android.cab", Assert.Single(outcome.Failed).Reason);
        Assert.Empty(store.LoadPackages());
    }
}
