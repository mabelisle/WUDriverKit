using WUDriverKit.Capture;
using WUDriverKit.Library;
using WUDriverKit.WindowsUpdate;

namespace WUDriverKit.Tests;

public sealed class DeviceViewTests
{
    private const string Gpu = @"PCI\VEN_8086&DEV_9A49&SUBSYS_0B601028";
    private const string Hub = @"USB\ROOT_HUB30";

    private static readonly DeviceRecord Graphics = new()
    {
        InstanceId = @"PCI\GPU", Name = "Intel(R) Iris(R) Xe Graphics", Class = "Display", HardwareIds = [Gpu],
        DriverInf = "oem23.inf", DriverProvider = "Intel Corporation", DriverVersion = "32.0.101.7085", DriverDate = new DateTime(2026, 5, 12),
    };

    private static readonly DeviceRecord UsbHub = new()
    {
        InstanceId = @"USB\HUB", Name = "USB Root Hub (USB 3.0)", Class = "USB", HardwareIds = [Hub],
        DriverInf = "usbhub3.inf", DriverProvider = "Microsoft", DriverVersion = "10.0.26100.1", DriverDate = new DateTime(2006, 6, 21),
    };

    private static PackageRecord Held(string version, DateTime date, string source = "WindowsUpdate", string updateId = "") => new()
    {
        Folder = $"Display - Intel Corporation - Intel Iris Xe Graphics - {version}", Class = "Display", Provider = "Intel Corporation",
        Name = "Intel Iris Xe Graphics", Version = version, Date = date, Source = source,
        UpdateIds = updateId.Length > 0 ? [updateId] : [], AppliesTo = [new PackageDevice { InstanceId = @"PCI\GPU" }],
    };

    private static CheckResult Check(string version, DateTime date, string updateId = "id-1") => new()
    {
        CheckedUtc = new DateTime(2026, 9, 19),
        Rows = [new CheckRow
        {
            InstanceId = @"PCI\GPU", Kind = "Driver", Verdict = CheckVerdict.NewerAvailable,
            Newest = new PublishedDriver { UpdateId = updateId, Version = version, Date = date, Title = $"Intel Corporation Display Driver Update ({version})", AutoSelect = false },
        }],
    };

    [Fact]
    public void A_device_on_an_inbox_driver_with_nothing_published_comes_with_windows()
    {
        var row = Assert.Single(DeviceViewBuilder.Build([UsbHub], [], null, null));
        Assert.Equal(DeviceStatus.ComesWithWindows, row.Status);
        Assert.True(row.ComesWithWindows);
        Assert.Null(row.Held);
    }

    [Fact]
    public void A_vendor_driver_installed_but_not_held_is_not_in_library()
    {
        var row = Assert.Single(DeviceViewBuilder.Build([Graphics], [], null, null));
        Assert.Equal(DeviceStatus.NotInLibrary, row.Status);
        Assert.Equal("32.0.101.7085", row.Installed!.Version);
        Assert.Equal("oem23.inf", row.Installed.Inf);
    }

    [Fact]
    public void Held_and_nothing_newer_published_is_up_to_date()
    {
        var held = Held("32.0.101.7085", new DateTime(2026, 5, 12), updateId: "id-0");
        var row = Assert.Single(DeviceViewBuilder.Build([Graphics], [held], null, Check("32.0.101.7085", new DateTime(2026, 5, 12), "id-0")));
        Assert.Equal(DeviceStatus.UpToDate, row.Status);
        Assert.Equal("WindowsUpdate", row.HeldSource);
        Assert.Equal("32.0.101.7085", row.WindowsUpdate!.Version);
    }

    [Fact]
    public void Newer_published_than_held_is_newer_on_windows_update()
    {
        var held = Held("32.0.101.7085", new DateTime(2026, 5, 12));
        var row = Assert.Single(DeviceViewBuilder.Build([Graphics], [held], null, Check("32.0.101.7088", new DateTime(2026, 6, 17))));
        Assert.Equal(DeviceStatus.NewerOnWindowsUpdate, row.Status);
        Assert.Equal("32.0.101.7088", row.WindowsUpdate!.Version);
        Assert.True(row.WindowsUpdate.Optional);
    }

    [Fact]
    public void Held_newer_than_installed_is_newer_in_library()
    {
        var held = Held("32.0.101.7088", new DateTime(2026, 6, 17));
        var row = Assert.Single(DeviceViewBuilder.Build([Graphics], [held], null, null));
        Assert.Equal(DeviceStatus.NewerInLibrary, row.Status);
        Assert.Contains("7088", row.StatusDetail);
    }

    [Fact]
    public void The_laptop_scan_offers_count_as_windows_update_too_and_the_newest_wins()
    {
        var scan = new ScanResult
        {
            ScannedUtc = new DateTime(2026, 9, 18),
            Offers = [new DriverOffer { UpdateId = "id-9", Title = "Intel Corporation Display Driver Update (32.0.101.7090)", DriverClass = "Display", DriverHardwareId = Gpu, DriverVerDate = new DateTime(2026, 7, 1), MaxDownloadSizeBytes = 500 }],
        };
        var row = Assert.Single(DeviceViewBuilder.Build([Graphics], [Held("32.0.101.7085", new DateTime(2026, 5, 12))], scan, Check("32.0.101.7088", new DateTime(2026, 6, 17))));
        Assert.Equal("32.0.101.7090", row.WindowsUpdate!.Version);
        Assert.Equal(500, row.WindowsUpdate.SizeBytes);
        Assert.Equal(DeviceStatus.NewerOnWindowsUpdate, row.Status);
    }

    [Fact]
    public void An_inbox_device_with_a_vendor_driver_published_is_not_in_library()
    {
        var check = new CheckResult
        {
            Rows = [new CheckRow { InstanceId = @"USB\HUB", Kind = "Driver", Newest = new PublishedDriver { UpdateId = "x", Version = "3.80.4.20", Date = new DateTime(2021, 9, 13) } }],
        };
        var row = Assert.Single(DeviceViewBuilder.Build([UsbHub], [], null, check));
        Assert.Equal(DeviceStatus.NotInLibrary, row.Status);
        Assert.True(row.ComesWithWindows);
    }

    [Fact]
    public void An_extension_gets_its_own_row_only_when_something_knows_about_it()
    {
        Assert.Single(DeviceViewBuilder.Build([Graphics], [], null, null));

        var extension = new PackageRecord
        {
            Folder = "Extension - Intel - cui_dch (cui_dch.inf) - 1.0.0.1", Class = "Extension", Name = "cui_dch", Version = "1.0.0.1",
            Date = new DateTime(2026, 1, 1), Source = "Laptop", SupportedHardwareIds = [Gpu],
        };
        var rows = DeviceViewBuilder.Build([Graphics], [extension], null, null);
        Assert.Equal(2, rows.Count);
        var ext = rows.Single(r => r.IsExtension);
        Assert.Equal("cui_dch", ext.Name);
        Assert.Null(ext.Installed);
        Assert.Equal(DeviceStatus.UpToDate, ext.Status);
    }

    /// <summary>
    /// Seen on a Latitude 3450: the processor participant has dtt_ext.inf installed (9.1) and the library holds ipf_ef_ext
    /// (2.1) for the same hardware ID. They are two extensions, both in force; shown as one row, the download of the first
    /// was refused because "the library already holds" the second.
    /// </summary>
    [Fact]
    public void Each_extension_of_a_device_is_its_own_row()
    {
        const string id = @"PCI\VEN_8086&DEV_A71D";
        var participant = new DeviceRecord
        {
            InstanceId = @"PCI\DTT", Name = "Intel(R) Innovation Platform Framework Processor Participant", Class = "System", HardwareIds = [id],
            DriverInf = "oem10.inf", DriverVersion = "2.1.10103.24",
            Extensions = [new InstalledExtension { InfName = "dtt_ext.inf", OemInf = "oem22.inf", Version = "9.1.10010.2297", Date = new DateTime(2026, 5, 1) }],
        };
        var framework = new PackageRecord
        {
            Folder = "Extension - Intel - ipf_ef_ext - 2.1.10103.24", Class = "Extension", Name = "ipf_ef_ext", Version = "2.1.10103.24", Date = new DateTime(2025, 3, 1),
            UpdateIds = ["id-ipf"], PublishedModels = ["Intel(R) IPF Extensible Framework Extension"],
            Infs = [new PackageInf { FileName = "ipf_ef_ext.inf", Class = "Extension", Version = "2.1.10103.24", Date = new DateTime(2025, 3, 1), HardwareIds = [id] }],
        };
        var check = new CheckResult
        {
            CheckedUtc = new DateTime(2026, 9, 20),
            Rows =
            [
                new CheckRow { InstanceId = @"PCI\DTT", Kind = "Extension", Newest = new PublishedDriver { UpdateId = "id-dtt", Model = "Intel(R) Dynamic Tuning Technology Extension", Version = "9.1.10010.2297", Date = new DateTime(2026, 5, 1), Title = "Intel Extension Driver Update (9.1.10010.2297)" } },
                new CheckRow { InstanceId = @"PCI\DTT", Kind = "Extension", Newest = new PublishedDriver { UpdateId = "id-ipf-2", Model = "Intel(R) IPF Extensible Framework Extension", Version = "2.2.0.1", Date = new DateTime(2026, 8, 1), Title = "Intel - Extension - 2.2.0.1" } },
                new CheckRow { InstanceId = @"PCI\DTT", Kind = "Extension", Newest = new PublishedDriver { UpdateId = "id-new", Model = "Some Other Extension", Version = "1.0.0.0", Date = new DateTime(2026, 1, 1), Title = "Intel - Extension - 1.0.0.0" } },
            ],
        };

        var extensions = DeviceViewBuilder.Build([participant], [framework], null, check).Where(r => r.IsExtension).ToList();

        Assert.Equal(3, extensions.Count);
        // Installed, published under the installed version: one row, nothing held.
        var dtt = extensions.Single(r => r.ExtensionKey == "dtt_ext.inf");
        Assert.Null(dtt.Held);
        Assert.Equal("id-dtt", dtt.WindowsUpdate!.UpdateId);
        Assert.Equal(DeviceStatus.NotInLibrary, dtt.Status);
        // Held, and a newer version published under the model the held one came from.
        var ipf = extensions.Single(r => r.ExtensionKey == "ipf_ef_ext.inf");
        Assert.Same(framework, ipf.Held);
        Assert.Null(ipf.Installed);
        Assert.Equal("id-ipf-2", ipf.WindowsUpdate!.UpdateId);
        Assert.Equal(DeviceStatus.NewerOnWindowsUpdate, ipf.Status);
        // Published only: nothing says which INF it is, so it is not folded into either of the others.
        var other = extensions.Single(r => r.ExtensionKey.StartsWith("model:"));
        Assert.Equal("Some Other Extension", other.Name);
        Assert.Equal(DeviceStatus.NotInLibrary, other.Status);
    }

    [Fact]
    public void A_typed_catalog_search_cut_at_1000_with_no_match_is_doubt_and_names_a_narrower_string()
    {
        // Measured: 'USB\VID_0BDA&PID_8153' returned 1000 rows and no match; with '&REV_3111' the driver was found.
        var adapter = new DeviceRecord
        {
            InstanceId = @"USB\VID_0BDA&PID_8153\1", Name = "Realtek USB GbE Family Controller", Class = "Net",
            HardwareIds = [@"USB\VID_0BDA&PID_8153&REV_3111", @"USB\VID_0BDA&PID_8153"], MatchingDeviceId = @"USB\VID_0BDA&PID_8153&REV_3111",
            DriverInf = "rtucx21x64.inf", DriverProvider = "Microsoft", DriverVersion = "11.4.211.2022",
        };
        CatalogQuery Query(bool typed) => new()
        {
            InstanceId = adapter.InstanceId, Kind = "Driver", Query = @"USB\VID_0BDA&PID_8153", EditedByUser = typed, Capped = true, ResultCount = 25, DetailsRead = 8,
        };

        var typed = Assert.Single(DeviceViewBuilder.Build([adapter], [], null, null, [Query(typed: true)]));
        Assert.Equal(DeviceStatus.CheckFailed, typed.Status);
        Assert.Contains(@"try USB\VID_0BDA&PID_8153&REV_3111", typed.StatusDetail);

        // The tool's own guesses end on a broad string by design; that is not reported as a failed check.
        Assert.Equal(DeviceStatus.ComesWithWindows, Assert.Single(DeviceViewBuilder.Build([adapter], [], null, null, [Query(typed: false)])).Status);
    }

    /// <summary>The row the tool exists for: a device without a driver, known only to the publishers. Drawing it threw.</summary>
    [Fact]
    public void A_row_known_only_to_windows_update_and_the_catalog_shows_the_newest_of_the_two()
    {
        var view = new DeviceView
        {
            WindowsUpdate = new VersionInfo { Version = "1.0.0.0", Date = new DateTime(2026, 1, 1) },
            Catalog = new VersionInfo { Version = "1.1.0.0", Date = new DateTime(2026, 3, 1) },
        };

        Assert.Equal(["Catalog"], view.NewestSources);
    }

    [Fact]
    public void The_check_keeps_one_row_per_published_extension_model()
    {
        const string id = @"PCI\VEN_8086&DEV_A71D";
        var participant = new DeviceRecord { InstanceId = @"PCI\DTT", Name = "Processor Participant", HardwareIds = [id] };
        var held = new PackageRecord { Folder = "ipf", Class = "Extension", Version = "2.1.10103.24", Date = new DateTime(2025, 3, 1), UpdateIds = ["id-ipf"], SupportedHardwareIds = [id] };
        List<PublishedDriver> published =
        [
            new() { UpdateId = "id-dtt", Class = "Extension", Model = "DTT Extension", Version = "9.1.10010.2297", Date = new DateTime(2026, 5, 1), HardwareIds = [id] },
            new() { UpdateId = "id-ipf", Class = "Extension", Model = "IPF Extension", Version = "2.1.10103.24", Date = new DateTime(2025, 3, 1), HardwareIds = [id] },
        ];

        var rows = CheckService.Compare([participant], [held], published).Rows;

        Assert.Equal(CheckVerdict.NotInLibrary, rows.Single(r => r.Newest.UpdateId == "id-dtt").Verdict);
        Assert.Equal(CheckVerdict.UpToDate, rows.Single(r => r.Newest.UpdateId == "id-ipf").Verdict);
    }

    /// <summary>The Intel graphics package bundles HdBusExt.inf,an extension for the audio bus: it must not count as the bus's base driver.</summary>
    [Fact]
    public void A_package_matches_a_device_only_through_an_inf_of_the_right_kind_and_shows_that_infs_version()
    {
        var bus = new DeviceRecord
        {
            InstanceId = @"PCI\BUS", Name = "Intel Smart Sound Technology BUS", Class = "System", HardwareIds = [@"PCI\VEN_8086&DEV_A0C8&SUBSYS_0B601028"],
            CompatibleIds = [@"PCI\VEN_8086&DEV_A0C8"], DriverInf = "oem196.inf", DriverVersion = "10.29.0.12635", DriverDate = new DateTime(2026, 2, 18),
        };
        var graphics = new PackageRecord
        {
            Folder = "Display - Intel Corporation - Intel Iris Xe Graphics - 32.0.101.7088", Class = "Display", Version = "32.0.101.7088", Date = new DateTime(2026, 6, 17),
            Infs =
            [
                new PackageInf { FileName = "iigd_dch.inf", Class = "Display", Version = "32.0.101.7088", Date = new DateTime(2026, 6, 17), HardwareIds = [@"PCI\VEN_8086&DEV_9A49"] },
                new PackageInf { FileName = "HdBusExt.inf", Class = "Extension", Version = "32.0.101.7088", Date = new DateTime(2026, 6, 17), HardwareIds = [@"PCI\VEN_8086&DEV_A0C8"] },
            ],
            SupportedHardwareIds = [@"PCI\VEN_8086&DEV_9A49", @"PCI\VEN_8086&DEV_A0C8"],
        };
        var rows = DeviceViewBuilder.Build([bus], [graphics], null, null);

        var driver = rows.Single(r => !r.IsExtension);
        Assert.Null(driver.Held);
        Assert.Equal(DeviceStatus.NotInLibrary, driver.Status);
        var extension = rows.Single(r => r.IsExtension);
        Assert.Same(graphics, extension.Held);
        Assert.Equal("HdBusExt.inf", extension.Library!.Title);
    }

    /// <summary>Edge Gateway 5200, 2026-10-08: Intel Display Audio runs IntcDAud.inf 10.27.0.14, which the graphics package
    /// carries in DisplayAudio\10.27. The row read "Display" and 31.0.101.2140's package, as if the graphics driver served it.</summary>
    [Fact]
    public void A_device_served_by_a_bundled_inf_takes_that_infs_class_and_version()
    {
        var audio = new DeviceRecord
        {
            InstanceId = @"HDAUDIO\AUDIO", Name = "Intel(R) Display Audio", Class = "MEDIA", HardwareIds = [@"HDAUDIO\FUNC_01&VEN_8086&DEV_280B&SUBSYS_80860101"],
            CompatibleIds = [@"HDAUDIO\FUNC_01&VEN_8086&DEV_280B"], DriverInf = "oem25.inf", DriverVersion = "10.27.0.14", DriverDate = new DateTime(2024, 4, 29),
        };
        var graphics = new PackageRecord
        {
            Folder = "Display - Intel Corporation - Intel UHD Graphics 630 - 31.0.101.2140", Class = "Display", Version = "31.0.101.2140", Date = new DateTime(2025, 11, 5),
            Infs =
            [
                new PackageInf { FileName = "iigd_dch.inf", Class = "Display", Version = "31.0.101.2140", Date = new DateTime(2025, 11, 5), HardwareIds = [@"PCI\VEN_8086&DEV_3E98"] },
                new PackageInf { FileName = "IntcDAud.inf", Class = "MEDIA", Version = "10.26.0.14", Date = new DateTime(2024, 4, 29), HardwareIds = [@"HDAUDIO\FUNC_01&VEN_8086&DEV_2809"] },
                new PackageInf { FileName = "IntcDAud.inf", Class = "MEDIA", Version = "10.27.0.14", Date = new DateTime(2024, 4, 29), HardwareIds = [@"HDAUDIO\FUNC_01&VEN_8086&DEV_280B"] },
            ],
        };

        var row = Assert.Single(DeviceViewBuilder.Build([audio], [graphics], null, null));

        Assert.Same(graphics, row.Held);
        Assert.Equal("10.27.0.14", row.HeldInf!.Version);
        Assert.Equal("10.27.0.14", row.Library!.Version);
        Assert.Equal("MEDIA", row.Class);
        Assert.Equal(DeviceStatus.UpToDate, row.Status);
    }

    [Fact]
    public void A_device_with_a_problem_code_and_no_driver_has_no_driver()
    {
        var unknown = new DeviceRecord { InstanceId = @"ACPI\X", Name = "Unknown device", HardwareIds = [@"ACPI\X"], ProblemCode = 28 };
        var row = Assert.Single(DeviceViewBuilder.Build([unknown], [], null, null));
        Assert.Equal(DeviceStatus.NoDriver, row.Status);
    }

    [Fact]
    public void Newest_sources_use_one_comparator_even_when_a_date_is_missing()
    {
        var view = new DeviceView
        {
            Installed = new VersionInfo { Version = "10.0.26100.1", Date = new DateTime(2006, 6, 21) },
            WindowsUpdate = new VersionInfo { Version = "3.80.4.20", Date = new DateTime(2021, 9, 13) },
            Catalog = new VersionInfo { Version = "3.80.4.20" },                       // no date on the details page
        };
        // Date decides between installed and Windows Update; the undated Catalog entry ties on version with the winner.
        Assert.Equal(["WindowsUpdate", "Catalog"], view.NewestSources);
        Assert.True(view.DecidedByDate);

        var newer = new VersionInfo { Version = "2.0", Date = new DateTime(2026, 1, 1) };
        var plain = new DeviceView { Installed = new VersionInfo { Version = "1.0", Date = new DateTime(2025, 1, 1) }, WindowsUpdate = newer };
        Assert.Equal(["WindowsUpdate"], plain.NewestSources);
        Assert.False(plain.DecidedByDate);

        var tie = new DeviceView { Installed = newer, WindowsUpdate = newer };
        Assert.Empty(tie.NewestSources);

        // Installed already has the newest: nothing to act on, so nothing is bold even though Windows Update lags.
        var current = new DeviceView { Installed = newer, WindowsUpdate = new VersionInfo { Version = "1.0", Date = new DateTime(2025, 1, 1) }, Catalog = newer };
        Assert.Empty(current.NewestSources);
    }

    [Theory]
    [InlineData("Intel Corporation Display Driver Update (32.0.101.7088)", "32.0.101.7088")]
    [InlineData("Dell Inc. - Firmware - 1.49.0", "")]
    public void Version_is_read_from_the_title(string title, string expected) => Assert.Equal(expected, DeviceViewBuilder.VersionOf(title));
}
