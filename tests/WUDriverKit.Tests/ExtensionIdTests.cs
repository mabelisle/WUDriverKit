using WUDriverKit.Capture;
using WUDriverKit.Library;
using WUDriverKit.Packages;
using WUDriverKit.Platform;
using WUDriverKit.WindowsUpdate;

namespace WUDriverKit.Tests;

/// <summary>
/// Windows identifies an extension by the ExtensionId in its INF, not by the file name or the published driver model.
/// Measured on a Latitude 3450: eight iigd_ext.inf, all published as "Intel(R) UHD Graphics", carry eight IDs, and
/// Windows Update installed the seven the library had dropped as "older versions".
/// </summary>
public sealed class ExtensionIdTests
{
    private const string Gpu = @"PCI\VEN_8086&DEV_A721&SUBSYS_0C971028";
    private const string IdA = "{95597CB0-2D13-42E2-B4EE-AA1358D556FE}";
    private const string IdB = "{080C7637-D4E5-4C4D-8D20-1C042F491334}";
    private const string Model = "Intel(R) UHD Graphics";

    private static string Inf(string version, string date, string extensionId) => $"""
        [Version]
        Class = Extension
        ClassGuid = {"{e2f84ce7-8efa-411c-aa69-97454ca4cb57}"}
        ExtensionId = {extensionId}
        Provider = %P%
        DriverVer = {date},{version}
        [Manufacturer]
        %P% = Models,NTamd64
        [Models.NTamd64]
        %D% = Install, {Gpu}
        [Strings]
        P = "Intel Corporation"
        D = "Device"
        """;

    private static StorePackage Store(string oem, string version, string date, string extensionId) =>
        new(oem, "", InfFile.Parse("iigd_ext.inf", Inf(version, date, extensionId)));

    private static readonly DeviceRecord Graphics = new()
    {
        InstanceId = @"PCI\GPU", Name = Model, Class = "Display", HardwareIds = [Gpu],
        DriverInf = "oem9.inf", DriverVersion = "32.0.101.7088", DriverDate = new DateTime(2026, 6, 17),
    };

    private static PackageRecord Held(string version, DateTime date, string extensionId, string updateId) => new()
    {
        Folder = $"Extension - Intel Corporation - Intel UHD Graphics (iigd_ext) - {version}", Class = "Extension", Provider = "Intel Corporation",
        Name = "Intel UHD Graphics (iigd_ext)", Version = version, Date = date, UpdateIds = [updateId], PublishedModels = [Model],
        SupportedHardwareIds = [Gpu],
        Infs = [new PackageInf { FileName = "iigd_ext.inf", Class = "Extension", Version = version, Date = date, ExtensionId = extensionId, HardwareIds = [Gpu] }],
    };

    private static PublishedDriver Published(string updateId, string version, DateTime date) => new()
    {
        UpdateId = updateId, Class = "Extension", Model = Model, Version = version, Date = date, HardwareIds = [Gpu],
        Title = $"Intel Corporation - Extension - {version}",
    };

    [Fact]
    public void The_inf_parser_reads_the_extension_id_in_one_canonical_form()
    {
        Assert.Equal(IdA, InfFile.Parse("iigd_ext.inf", Inf("32.0.101.7088", "06/17/2026", IdA.ToLowerInvariant())).ExtensionId);
        Assert.Equal("iigd_ext.inf|" + IdA, InfFile.Parse("iigd_ext.inf", Inf("32.0.101.7088", "06/17/2026", IdA)).ExtensionKey);
        Assert.Equal("", InfFile.Parse("a.inf", "[Version]\nClass = Display\n").ExtensionId);
        Assert.Equal("a.inf", InfFile.Parse("a.inf", "[Version]\nClass = Display\n").ExtensionKey);
    }

    [Fact]
    public void Collect_keeps_every_extension_id_and_only_the_newest_build_of_each()
    {
        var candidates = CollectService.FindCandidates(
        [
            Store("oem23.inf", "32.0.101.7088", "06/17/2026", IdA),
            Store("oem20.inf", "32.0.101.7000", "01/01/2026", IdA),
            Store("oem113.inf", "31.0.101.5081", "12/09/2023", IdB),
        ], [Graphics]);

        Assert.Equal(["oem113.inf", "oem23.inf"], candidates.Where(c => c.InUse).Select(c => c.Package.OemInf).Order());
        Assert.Equal("older extension version", candidates.Single(c => c.Package.OemInf == "oem20.inf").Reason);
    }

    [Fact]
    public void A_scan_lists_one_installed_extension_per_extension_id()
    {
        var device = Assert.Single(ScanService.WithExtensions([Graphics],
        [
            Store("oem23.inf", "32.0.101.7088", "06/17/2026", IdA),
            Store("oem20.inf", "32.0.101.7000", "01/01/2026", IdA),
            Store("oem113.inf", "31.0.101.5081", "12/09/2023", IdB),
        ]));

        Assert.Equal([("oem113.inf", IdB), ("oem23.inf", IdA)], device.Extensions.Select(e => (e.OemInf, e.ExtensionId)).Order());
    }

    [Fact]
    public void Tidy_retires_an_extension_only_for_a_newer_build_of_the_same_extension_id()
    {
        var newest = Held("32.0.101.7088", new DateTime(2026, 6, 17), IdA, "u-7088");
        var olderSameId = Held("32.0.101.7000", new DateTime(2026, 1, 1), IdA, "u-7000");
        var otherId = Held("31.0.101.5081", new DateTime(2023, 12, 9), IdB, "u-5081");
        var ids = new HashSet<string> { Gpu };

        var retired = Assert.Single(LibraryTidy.FindSuperseded([newest, olderSameId, otherId], ids));

        Assert.Same(olderSameId, retired.Package);
        Assert.Same(newest, retired.ReplacedBy);
        Assert.Empty(LibraryTidy.FindOverlaps([newest, otherId], ids));
    }

    [Fact]
    public void Extension_offers_of_one_model_are_all_kept_and_an_older_one_is_not_old()
    {
        DriverOffer Offer(string id, string version, DateTime date) => new()
        {
            UpdateId = id, Title = $"Intel Corporation - Extension - {version}", DriverClass = "Extension", DriverModel = Model,
            DriverHardwareId = Gpu, DriverVerDate = date,
        };
        var older = Offer("u-5081", "31.0.101.5081", new DateTime(2023, 12, 9));
        var newer = Offer("u-6881", "32.0.101.6881", new DateTime(2025, 6, 4));

        var choices = OfferSelector.SelectNewest([older, newer]);
        Assert.Equal(2, choices.Count);
        Assert.All(choices, c => Assert.Empty(c.Superseded));

        // The one installed extension is another ExtensionId: it says nothing about these offers.
        var installed = new[] { Store("oem23.inf", "32.0.101.7088", "06/17/2026", IdA) };
        Assert.Null(OfferSelector.InstalledCounterpart(older, [Graphics], installed));
        Assert.True(OfferSelector.IsNewerThan(older, OfferSelector.InstalledCounterpart(older, [Graphics], installed)));
        // The very same version installed is the counterpart.
        var same = Offer("u-7088", "32.0.101.7088", new DateTime(2026, 6, 17));
        Assert.Equal("32.0.101.7088", OfferSelector.InstalledCounterpart(same, [Graphics], installed)!.Value.Version);
    }

    [Fact]
    public void The_check_judges_each_published_extension_on_its_own()
    {
        var held = Held("32.0.101.7088", new DateTime(2026, 6, 17), IdA, "u-7088");
        var replaced = Held("32.0.101.7000", new DateTime(2026, 1, 1), IdA, "u-7000") with { SupersededBy = held.Folder };
        var published = new[]
        {
            Published("u-7088", "32.0.101.7088", new DateTime(2026, 6, 17)),   // held
            Published("u-5081", "31.0.101.5081", new DateTime(2023, 12, 9)),   // older, never seen: may be another ExtensionId
            Published("u-7000", "32.0.101.7000", new DateTime(2026, 1, 1)),    // downloaded once, retired by 7088
            Published("u-7090", "32.0.101.7090", new DateTime(2026, 8, 1)),    // newer than anything held under the model
        };

        var rows = CheckService.Compare([Graphics], [held], published, [replaced]).Rows;

        Assert.Equal(4, rows.Count);
        Assert.Equal(CheckVerdict.UpToDate, rows.Single(r => r.Newest.UpdateId == "u-7088").Verdict);
        Assert.Equal(CheckVerdict.NotInLibrary, rows.Single(r => r.Newest.UpdateId == "u-5081").Verdict);
        Assert.Equal(CheckVerdict.UpToDate, rows.Single(r => r.Newest.UpdateId == "u-7000").Verdict);
        var newer = rows.Single(r => r.Newest.UpdateId == "u-7090");
        Assert.Equal(CheckVerdict.NewerAvailable, newer.Verdict);
        Assert.Equal(held.Folder, newer.HeldFolder);
    }

    [Fact]
    public void Each_extension_id_is_a_row_and_an_unseen_older_update_gets_its_own()
    {
        var device = Graphics with
        {
            Extensions =
            [
                new InstalledExtension { InfName = "iigd_ext.inf", ExtensionId = IdA, OemInf = "oem23.inf", Version = "32.0.101.7088", Date = new DateTime(2026, 6, 17) },
                new InstalledExtension { InfName = "iigd_ext.inf", ExtensionId = IdB, OemInf = "oem113.inf", Version = "31.0.101.5081", Date = new DateTime(2023, 12, 9) },
            ],
        };
        var a = Held("32.0.101.7088", new DateTime(2026, 6, 17), IdA, "u-7088");
        var b = Held("31.0.101.5081", new DateTime(2023, 12, 9), IdB, "u-5081");
        var check = new CheckResult
        {
            CheckedUtc = new DateTime(2026, 9, 21),
            Rows =
            [
                new CheckRow { InstanceId = @"PCI\GPU", Kind = "Extension", Newest = Published("u-7088", "32.0.101.7088", new DateTime(2026, 6, 17)) },
                new CheckRow { InstanceId = @"PCI\GPU", Kind = "Extension", Newest = Published("u-5081", "31.0.101.5081", new DateTime(2023, 12, 9)) },
                new CheckRow { InstanceId = @"PCI\GPU", Kind = "Extension", Newest = Published("u-6078", "32.0.101.6078", new DateTime(2024, 9, 13)) },
            ],
        };

        var rows = DeviceViewBuilder.Build([device], [a, b], null, check).Where(r => r.IsExtension).ToList();

        Assert.Equal(3, rows.Count);
        var rowA = rows.Single(r => r.ExtensionKey == "iigd_ext.inf|" + IdA);
        Assert.Equal(("32.0.101.7088", "32.0.101.7088", DeviceStatus.UpToDate), (rowA.Installed!.Version, rowA.Library!.Version, rowA.Status));
        var rowB = rows.Single(r => r.ExtensionKey == "iigd_ext.inf|" + IdB);
        Assert.Equal(("31.0.101.5081", "31.0.101.5081", DeviceStatus.UpToDate), (rowB.Installed!.Version, rowB.Library!.Version, rowB.Status));
        var unseen = rows.Single(r => r.ExtensionKey.StartsWith("model:"));
        Assert.Equal(DeviceStatus.NotInLibrary, unseen.Status);
        Assert.Equal("32.0.101.6078", unseen.WindowsUpdate!.Version);
    }

    [Fact]
    public void A_package_with_two_extensions_published_under_two_update_ids_is_not_missing()
    {
        // Realtek's audio extension package on the Latitude 3450: two ExtensionIds in one package, one version, and
        // Windows Update publishes it twice. The library holds one of the two update IDs.
        var date = new DateTime(2026, 2, 10);
        var package = new PackageRecord
        {
            Folder = "Extension - Realtek - Realtek Device Extension - 6.0.9954.1", Class = "Extension", Version = "6.0.9954.1", Date = date,
            UpdateIds = ["u-dsp"], SupportedHardwareIds = [Gpu],
            Infs =
            [
                new PackageInf { FileName = "HDX_DSP.inf", Class = "Extension", Version = "6.0.9954.1", Date = date, ExtensionId = IdA, HardwareIds = [Gpu] },
                new PackageInf { FileName = "HDX_WAVES.inf", Class = "Extension", Version = "6.0.9954.1", Date = date, ExtensionId = IdB, HardwareIds = [Gpu] },
            ],
        };
        var check = new CheckResult
        {
            CheckedUtc = new DateTime(2026, 9, 21),
            Rows =
            [
                new CheckRow { InstanceId = @"PCI\GPU", Kind = "Extension", Newest = Published("u-dsp", "6.0.9954.1", date) },
                new CheckRow { InstanceId = @"PCI\GPU", Kind = "Extension", Newest = Published("u-waves", "6.0.9954.1", date) },
            ],
        };

        var rows = DeviceViewBuilder.Build([Graphics], [package], null, check).Where(r => r.IsExtension).ToList();

        Assert.Equal(2, rows.Count);
        Assert.All(rows, r => Assert.Equal(DeviceStatus.UpToDate, r.Status));
        Assert.DoesNotContain(rows, r => r.ExtensionKey.StartsWith("model:"));
    }

    [Fact]
    public void A_scan_from_before_extension_ids_still_joins_its_held_package()
    {
        var device = Graphics with
        {
            Extensions = [new InstalledExtension { InfName = "iigd_ext.inf", OemInf = "oem23.inf", Version = "32.0.101.7088", Date = new DateTime(2026, 6, 17) }],
        };
        var a = Held("32.0.101.7088", new DateTime(2026, 6, 17), IdA, "u-7088");
        var b = Held("31.0.101.5081", new DateTime(2023, 12, 9), IdB, "u-5081");

        var rows = DeviceViewBuilder.Build([device], [a, b], null, null).Where(r => r.IsExtension).ToList();

        Assert.Equal(2, rows.Count);
        Assert.Equal("32.0.101.7088", rows.Single(r => r.Installed is not null).Library!.Version);
        Assert.Equal(DeviceStatus.UpToDate, rows.Single(r => r.Installed is null).Status);
    }
}