using WUDriverKit.Capture;
using WUDriverKit.Packages;

namespace WUDriverKit.Library;

public enum DeviceStatus
{
    /// <summary>Windows Update publishes something newer than the library holds.</summary>
    NewerOnWindowsUpdate,
    /// <summary>The Catalog lists something newer than the library holds.</summary>
    NewerOnCatalog,
    /// <summary>The library holds a newer build than the laptop was running at its last scan.</summary>
    NewerInLibrary,
    /// <summary>A vendor driver exists (installed or published) but the library holds nothing for the device.</summary>
    NotInLibrary,
    UpToDate,
    /// <summary>Driven by a driver that ships inside Windows; nothing to keep.</summary>
    ComesWithWindows,
    /// <summary>The device has a problem code (typically no driver at all).</summary>
    NoDriver,
    /// <summary>The last check for this device ended in an error; the truth is unknown.</summary>
    CheckFailed,
}

/// <summary>One version of a driver as one source knows it.</summary>
public sealed record VersionInfo
{
    public string Version { get; init; } = "";
    public DateTime? Date { get; init; }
    public string Title { get; init; } = "";
    public string Provider { get; init; } = "";
    public long SizeBytes { get; init; }
    public bool Optional { get; init; }
    public string UpdateId { get; init; } = "";
    /// <summary>When this source was last consulted.</summary>
    public DateTime? SeenUtc { get; init; }
    /// <summary>For the installed driver: the INF in %windir%\INF, e.g. oem23.inf.</summary>
    public string Inf { get; init; } = "";

    public bool IsNewerThan(VersionInfo? other) =>
        other is null || LibraryTidy.CompareAge(Version, Date, other.Version, other.Date) > 0;

    public static VersionInfo? FromPackage(PackageRecord? p) => p is null ? null : new()
    {
        Version = p.Version, Date = p.Date, Title = p.OfferTitle, Provider = p.Provider, UpdateId = p.UpdateIds.FirstOrDefault() ?? "",
        Optional = p.OfferedAsOptional, SeenUtc = p.AddedUtc,
    };
}

/// <summary>
/// One row of the main window: a device (or one of its extensions) seen from every source.
/// Built from saved library data only, so it is the same on the laptop and on a prep computer.
/// </summary>
public sealed record DeviceView
{
    public DeviceRecord Device { get; init; } = new();
    /// <summary>"Driver" or "Extension".</summary>
    public string Kind { get; init; } = "Driver";
    public bool IsExtension => Kind == "Extension";
    /// <summary>Tells one extension row of a device from another: the extension INF's name, or "model:..." while only Windows Update knows it. Empty for the base driver.</summary>
    public string ExtensionKey { get; init; } = "";
    public string Name { get; init; } = "";
    public string Class { get; init; } = "";
    public bool ComesWithWindows { get; init; }

    public VersionInfo? Installed { get; init; }
    public PackageRecord? Held { get; init; }
    /// <summary>The INF of the held package that serves this row; null when the package does not record its INFs per hardware ID.</summary>
    public PackageInf? HeldInf { get; init; }
    /// <summary>The held package as it serves this row: the version of the INF that applies, which can differ from the package's.</summary>
    public VersionInfo? Library { get; init; }
    public VersionInfo? WindowsUpdate { get; init; }
    public VersionInfo? Catalog { get; init; }
    /// <summary>The Catalog search state for this row (query string, whether the user typed it, last outcome); null when never searched.</summary>
    public CatalogQuery? CatalogQuery { get; init; }

    public DeviceStatus Status { get; init; }
    public string StatusLabel => Status switch
    {
        DeviceStatus.NewerOnWindowsUpdate => "newer on Windows Update",
        DeviceStatus.NewerOnCatalog => "newer on MS Catalog",
        DeviceStatus.NewerInLibrary => "newer in library",
        DeviceStatus.NotInLibrary => "not in library",
        DeviceStatus.UpToDate => "up to date",
        DeviceStatus.ComesWithWindows => "comes with Windows",
        DeviceStatus.NoDriver => "no driver",
        DeviceStatus.CheckFailed => "check failed",
        _ => "",
    };
    public bool NeedsAttention => Status is DeviceStatus.NewerOnWindowsUpdate or DeviceStatus.NewerOnCatalog
        or DeviceStatus.NewerInLibrary or DeviceStatus.NotInLibrary or DeviceStatus.NoDriver or DeviceStatus.CheckFailed;
    public string StatusDetail { get; init; } = "";

    /// <summary>Laptop, WindowsUpdate, Catalog or Folder (imported); empty when nothing is held.</summary>
    public string HeldSource => Held?.Source ?? "";

    /// <summary>
    /// The sources to emphasise in the grid: those holding the newest build, and only when that build is newer than the
    /// reference (what the laptop runs; for a row without an installed version, what the library holds). Nothing is
    /// emphasised when nothing beats the reference, so bold always means "there is something newer to act on".
    /// "Newer" is date first then version, the way Windows ranks drivers.
    /// </summary>
    public IReadOnlyList<string> NewestSources => Newest(dateFirst: true);

    /// <summary>
    /// True when the emphasis by date differs from what version numbers alone would give: the cells then show the date,
    /// because a bold "3.80.4.20" next to a plain "10.0.26100.1" is otherwise unreadable.
    /// </summary>
    public bool DecidedByDate => !NewestSources.SequenceEqual(Newest(dateFirst: false));

    private List<string> Newest(bool dateFirst)
    {
        var known = new[] { ("Installed", Installed), ("Library", Library), ("WindowsUpdate", WindowsUpdate), ("Catalog", Catalog) }
            .Where(x => x.Item2 is not null && x.Item2.Version.Length > 0).ToList();
        if (known.Count < 2) return [];
        int Compare(VersionInfo a, VersionInfo b) => dateFirst
            ? LibraryTidy.CompareAge(a.Version, a.Date, b.Version, b.Date)
            : ParseVersion(a.Version).CompareTo(ParseVersion(b.Version));
        var reference = known.FirstOrDefault(x => x.Item1 is "Installed" or "Library").Item2;
        var best = known[0].Item2!;
        foreach (var (_, v) in known.Skip(1)) if (Compare(v!, best) > 0) best = v!;
        // Nothing installed and nothing held (a device without a driver): whatever is newest among the publishers stands out.
        if (reference is not null && Compare(best, reference) <= 0) return [];
        return known.Where(x => Compare(x.Item2!, best) >= 0).Select(x => x.Item1).ToList();
    }

    private static Version ParseVersion(string value) => Version.TryParse(value, out var v) ? v : new Version(0, 0);
}

/// <summary>Builds the rows from what the library folder has saved.</summary>
public static class DeviceViewBuilder
{
    public static List<DeviceView> Build(LibraryStore store)
    {
        var devices = store.LoadDevices();
        var packages = store.LoadPackages();
        var scan = store.LoadLastScan();
        var check = store.LoadLastCheck();
        return Build(devices, packages, scan, check, store.LoadCatalogQueries(), store.LoadSuperseded());
    }

    public static List<DeviceView> Build(IReadOnlyList<DeviceRecord> devices, IReadOnlyList<PackageRecord> packages,
        ScanResult? scan, CheckResult? check, IReadOnlyList<CatalogQuery>? catalogQueries = null, IReadOnlyList<PackageRecord>? retired = null)
    {
        var rows = new List<DeviceView>();
        foreach (var device in devices)
        {
            // The device tree root (HTREE\ROOT\0) and similar placeholders have no IDs, no driver and nothing to say.
            if (device.HardwareIds.Count == 0 && device.CompatibleIds.Count == 0 && device.DriverInf.Length == 0 && !device.HasProblem) continue;
            var ids = device.HardwareIds.Concat(device.CompatibleIds).ToHashSet(StringComparer.OrdinalIgnoreCase);
            // The base driver: one per device.
            {
                var (held, heldInf) = HeldFor(packages, device, ids, isExtension: false);
                var published = LibraryTidy.Newest(Published(device, ids, isExtension: false, scan, check).Select(p => p.Version), c => c.Version, c => c.Date);
                var query = catalogQueries?.FirstOrDefault(q => q.InstanceId.Equals(device.InstanceId, StringComparison.OrdinalIgnoreCase) && q.Kind == "Driver");
                var comesWithWindows = !device.HasProblem && !device.IsThirdPartyDriver;
                var installed = device.DriverVersion.Length == 0 ? null : new VersionInfo
                {
                    Version = device.DriverVersion, Date = device.DriverDate, Provider = device.DriverProvider,
                    Title = device.DriverDescription, Inf = device.DriverInf,
                };
                // The class of the INF that serves the device, not the package's: the graphics package's IntcDAud.inf is MEDIA.
                var heldClass = heldInf?.Class.Length > 0 ? heldInf.Class : held?.Class ?? "";
                rows.Add(Row(device, "Driver", "", device.Name, heldClass.Length > 0 && !comesWithWindows ? heldClass : device.Class,
                    comesWithWindows, installed, held, heldInf, published, CatalogVersion(query), query));
            }

            // Extensions: any number per device, all in force at once, each its own row.
            var extensionQuery = catalogQueries?.FirstOrDefault(q => q.InstanceId.Equals(device.InstanceId, StringComparison.OrdinalIgnoreCase) && q.Kind == "Extension");
            foreach (var s in ExtensionStreams(device, ids, packages, retired ?? [], scan, check, extensionQuery))
            {
                var installed = s.Installed is null ? null : new VersionInfo
                {
                    Version = s.Installed.Version, Date = s.Installed.Date, Provider = s.Installed.Provider, Inf = s.Installed.OemInf, Title = s.Installed.InfName,
                };
                var name = s.Held?.Name.Length > 0 ? s.Held.Name
                    : s.Model.Length > 0 ? s.Model
                    : s.Published?.Title.Length > 0 ? s.Published.Title
                    : s.Installed is not null ? $"{device.Name} extension ({Path.GetFileNameWithoutExtension(s.Installed.InfName)})"
                    : device.Name + " extension";
                rows.Add(Row(device, "Extension", s.Key, name, "Extension", false, installed, s.Held, s.HeldInf, s.Published, s.Catalog, s.Query));
            }
        }
        return rows;
    }

    private static DeviceView Row(DeviceRecord device, string kind, string extensionKey, string name, string driverClass, bool comesWithWindows,
        VersionInfo? installed, PackageRecord? held, PackageInf? heldInf, VersionInfo? published, VersionInfo? catalog, CatalogQuery? query)
    {
        // The INF that serves this device is what counts: a graphics package can bundle an extension INF for the audio bus.
        var library = VersionInfo.FromPackage(held) is { } lib && heldInf is not null && heldInf.Version.Length > 0
            ? lib with { Version = heldInf.Version, Date = heldInf.Date ?? lib.Date, Title = heldInf.FileName }
            : VersionInfo.FromPackage(held);
        var (status, detail) = Judge(device, kind == "Extension", comesWithWindows, installed, held, library, published, catalog, query);
        return new DeviceView
        {
            Device = device, Kind = kind, ExtensionKey = extensionKey, Name = name, Class = driverClass, ComesWithWindows = comesWithWindows,
            Installed = installed, Held = held, HeldInf = heldInf, Library = library, WindowsUpdate = published, Catalog = catalog, CatalogQuery = query,
            Status = status, StatusDetail = detail,
        };
    }

    private static VersionInfo? CatalogVersion(CatalogQuery? query) => query?.Match is { } m ? new VersionInfo
    {
        Version = m.Version, Date = m.Date, Title = m.Title, Provider = m.Provider, SizeBytes = m.SizeBytes,
        UpdateId = m.UpdateId, SeenUtc = query.LastSearchedUtc,
    } : null;

    /// <summary>One extension of one device, as every source knows it.</summary>
    private sealed class ExtensionStream
    {
        /// <summary>The extension INF's file name plus its ExtensionId when known; "model:..." or "catalog" while only a publisher knows about it and the INF is still unknown.</summary>
        public string Key = "";
        public string FileName = "";
        public string ExtensionId = "";
        public string Model = "";
        public InstalledExtension? Installed;
        public PackageRecord? Held;
        public PackageInf? HeldInf;
        public VersionInfo? Published;
        public VersionInfo? Catalog;
        public CatalogQuery? Query;

        public bool HasVersion(string version) =>
            Version.TryParse(version, out var v) && new[] { Installed?.Version, HeldInf?.Version ?? Held?.Version }
                .Any(x => Version.TryParse(x, out var mine) && mine == v);   // "03.02.1002.0" is "3.2.1002.0"
    }

    /// <summary>
    /// A device's extensions. Windows keeps one extension per ExtensionId on a device, all in force at once, so that ID
    /// (with the INF's file name, which vendors reuse across IDs) is what makes a row. The driver store and the library
    /// know it; Windows Update names an extension by driver model only and never says which INF or ID is inside. A
    /// published entry joins a row when the library holds that update, when its version is the one installed or held,
    /// or when it is newer than everything held under its model; otherwise it gets a row of its own, because guessing
    /// which extension it belongs to would hide one of them (an older "Intel(R) UHD Graphics" extension is not an old
    /// version of the newest one: it carries another ExtensionId and Windows Update installs it as well).
    /// </summary>
    private static List<ExtensionStream> ExtensionStreams(DeviceRecord device, HashSet<string> ids, IReadOnlyList<PackageRecord> packages, IReadOnlyList<PackageRecord> retired,
        ScanResult? scan, CheckResult? check, CatalogQuery? query)
    {
        var streams = new List<ExtensionStream>();
        ExtensionStream Stream(string key)
        {
            var found = streams.FirstOrDefault(s => s.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
            if (found is null) streams.Add(found = new ExtensionStream { Key = key });
            return found;
        }

        foreach (var group in device.Extensions.GroupBy(e => e.ExtensionKey, StringComparer.OrdinalIgnoreCase))
        {
            var s = Stream(group.Key);
            s.Installed = LibraryTidy.Newest(group, e => e.Version, e => e.Date)!;
            (s.FileName, s.ExtensionId) = (s.Installed.InfName, s.Installed.ExtensionId);
        }

        var heldInfs = new List<(PackageRecord Package, PackageInf? Inf, string FileName, string ExtensionId)>();
        foreach (var p in packages)
        {
            if (p.Infs.Any(i => i.HardwareIds.Count > 0))
                heldInfs.AddRange(p.Infs.Where(i => i.IsExtension && i.HardwareIds.Any(ids.Contains)).Select(i => (p, (PackageInf?)i, i.FileName, i.ExtensionId)));
            else if (IsExtension(p.Class) && (p.AppliesTo.Any(a => a.InstanceId.Equals(device.InstanceId, StringComparison.OrdinalIgnoreCase)) || p.SupportedHardwareIds.Any(ids.Contains)))
                heldInfs.Add((p, null, p.InfFiles.FirstOrDefault() ?? p.Folder, ""));
        }
        foreach (var (p, inf, fileName, extensionId) in heldInfs)
        {
            // A scan saved before ExtensionIds were recorded names its extensions by file alone. Its row takes the held
            // INF of that file when there is only one, or the one of the same version; the next scan settles the rest.
            var legacy = extensionId.Length == 0 ? null : streams.FirstOrDefault(s => s.Held is null && s.Installed is { ExtensionId.Length: 0 }
                && s.FileName.Equals(fileName, StringComparison.OrdinalIgnoreCase)
                && (heldInfs.Count(h => h.FileName.Equals(fileName, StringComparison.OrdinalIgnoreCase)) == 1 || s.HasVersion(inf?.Version ?? p.Version)));
            var s = legacy ?? Stream(Packages.InfFile.ExtensionKeyOf(fileName, extensionId));
            if (legacy is not null) (s.Key, s.ExtensionId) = (Packages.InfFile.ExtensionKeyOf(fileName, extensionId), extensionId);
            s.FileName = fileName;
            var better = s.Held is null || LibraryTidy.CompareAge(inf?.Version ?? p.Version, inf?.Date ?? p.Date, s.HeldInf?.Version ?? s.Held.Version, s.HeldInf?.Date ?? s.Held.Date) > 0;
            if (better) (s.Held, s.HeldInf) = (p, inf);
        }

        ExtensionStream? Owner(string updateId, string version)
        {
            var byLibrary = streams.FirstOrDefault(s => s.Held is not null && s.Held.UpdateIds.Contains(updateId, StringComparer.OrdinalIgnoreCase));
            if (byLibrary is not null) return byLibrary;
            var byVersion = streams.Where(s => s.HasVersion(version)).ToList();
            if (byVersion.Count == 1) return byVersion[0];
            // One held package can carry several extensions of the device at one version (Realtek's audio extension
            // package holds two ExtensionIds) and Windows Update publishes it once per extension, under different
            // update IDs. Whichever of its rows the update lands on, it is that package: no guess hides anything.
            // A row that has no published entry yet takes it, so each update gets a row.
            var samePackage = byVersion.Count > 1 && byVersion.All(s => s.Held is not null && ReferenceEquals(s.Held, byVersion[0].Held));
            return samePackage ? byVersion.FirstOrDefault(s => s.Published is null) ?? byVersion[0] : null;
        }

        foreach (var (published, model) in Published(device, ids, isExtension: true, scan, check))
        {
            var s = Owner(published.UpdateId, published.Version);
            if (s is null)
            {
                // Downloaded before and retired by a newer build of the same ExtensionId: known, nothing to show.
                if (published.UpdateId.Length > 0 && retired.Any(r => r.UpdateIds.Contains(published.UpdateId, StringComparer.OrdinalIgnoreCase))) continue;
                var newestOfModel = model.Length == 0 ? null : LibraryTidy.Newest(
                    streams.Where(x => x.Held is not null && x.Held.PublishedModels.Contains(model, StringComparer.OrdinalIgnoreCase)),
                    x => x.HeldInf?.Version ?? x.Held!.Version, x => x.HeldInf?.Date ?? x.Held!.Date);
                var heldOfModel = newestOfModel is null ? null : VersionInfo.FromPackage(newestOfModel.Held)! with
                {
                    Version = newestOfModel.HeldInf?.Version ?? newestOfModel.Held!.Version, Date = newestOfModel.HeldInf?.Date ?? newestOfModel.Held!.Date,
                };
                s = heldOfModel is not null && published.IsNewerThan(heldOfModel) ? newestOfModel!
                    : Stream("model:" + (model.Length > 0 ? model : published.Title) + "|" + published.Version);
            }
            if (s.Model.Length == 0) s.Model = model;
            if (s.Published is null || published.IsNewerThan(s.Published)) s.Published = published;
        }

        if (CatalogVersion(query) is { } catalog)
            (Owner(catalog.UpdateId, catalog.Version) ?? (streams.Count == 1 ? streams[0] : Stream("catalog"))).Catalog = catalog;
        // The Catalog is searched once per device for its extensions, so every extension row carries that one search
        // (its string, who typed it, when it ran); only the row the match belongs to shows the match. A row without
        // the search would offer an empty "Edit Catalog search" box, and saving that box would erase the typed string.
        foreach (var s in streams) s.Query = query;

        return streams;
    }

    /// <summary>
    /// The held package whose INF of the right kind (base driver or extension) supports one of the device's IDs, hardware or
    /// compatible, newest INF first. Packages saved before INFs carried their own IDs fall back to the package's flat list.
    /// </summary>
    private static (PackageRecord? Package, PackageInf? Inf) HeldFor(IReadOnlyList<PackageRecord> packages, DeviceRecord device, HashSet<string> ids, bool isExtension)
    {
        var candidates = new List<(PackageRecord Package, PackageInf? Inf)>();
        foreach (var p in packages)
        {
            var perInf = p.Infs.Any(i => i.HardwareIds.Count > 0);
            if (perInf)
            {
                var inf = LibraryTidy.Newest(p.Infs.Where(i => i.IsExtension == isExtension && i.HardwareIds.Any(ids.Contains)), i => i.Version, i => i.Date);
                if (inf is not null) candidates.Add((p, inf));
                else if (!isExtension && !IsExtension(p.Class) && p.AppliesTo.Any(a => a.InstanceId.Equals(device.InstanceId, StringComparison.OrdinalIgnoreCase)))
                    candidates.Add((p, null));
            }
            else if (IsExtension(p.Class) == isExtension
                     && (p.AppliesTo.Any(a => a.InstanceId.Equals(device.InstanceId, StringComparison.OrdinalIgnoreCase)) || p.SupportedHardwareIds.Any(ids.Contains)))
                candidates.Add((p, null));
        }
        if (candidates.Count == 0) return (null, null);
        var best = LibraryTidy.Newest(candidates, c => c.Inf?.Version ?? c.Package.Version, c => c.Inf?.Date ?? c.Package.Date);
        return (best.Package, best.Inf);
    }

    private static (DeviceStatus, string) Judge(DeviceRecord device, bool isExtension, bool comesWithWindows,
        VersionInfo? installed, PackageRecord? held, VersionInfo? library, VersionInfo? published, VersionInfo? catalog, CatalogQuery? query)
    {
        if (!isExtension && device.HasProblem && installed is null)
            return (DeviceStatus.NoDriver, $"problem code {device.ProblemCode}");

        // A source counts as "newer" when the library does not already hold that exact update and it beats the held version.
        var wuNewer = published is not null && (held is null || (!held.UpdateIds.Contains(published.UpdateId, StringComparer.OrdinalIgnoreCase) && published.IsNewerThan(library)));
        var catNewer = catalog is not null && (held is null || (!held.UpdateIds.Contains(catalog.UpdateId, StringComparer.OrdinalIgnoreCase) && catalog.IsNewerThan(library)));
        if (wuNewer || catNewer)
        {
            var fromCatalog = catNewer && (!wuNewer || catalog!.IsNewerThan(published));
            var best = fromCatalog ? catalog! : published!;
            var source = fromCatalog ? "the MS Catalog lists" : "Windows Update publishes";
            return held is null
                ? (DeviceStatus.NotInLibrary, $"{source} {best.Version}")
                : (fromCatalog ? DeviceStatus.NewerOnCatalog : DeviceStatus.NewerOnWindowsUpdate, $"{library!.Version} in library, {source} {best.Version}");
        }

        if (query is { LastError.Length: > 0 } && catalog is null)
            return (DeviceStatus.CheckFailed, "MS Catalog: " + query.LastError);

        // No match out of a list the Catalog cut at 1000 is not "nothing there": the cut is made before sorting, so the
        // entry can sit in the part that was dropped. "USB\VID_0BDA&PID_8153" found nothing for a dock's network adapter;
        // the same string with "&REV_3111" found its driver. Say so, and name the narrower string to try.
        // Only for a string the user typed: the tool's own guesses run from narrow to broad, and a cut broad one after
        // an uncut narrow one that matched nothing is the expected end of that list, not a doubt.
        if (query is { EditedByUser: true } && CappedWithoutMatch(device, query) is { } hint && catalog is null)
            return (DeviceStatus.CheckFailed, "MS Catalog: " + hint);

        if (held is null)
            return comesWithWindows ? (DeviceStatus.ComesWithWindows, device.DriverInf.Length == 0 ? "no driver loaded and Windows reports no problem" : "")
                : installed is not null ? (DeviceStatus.NotInLibrary, "installed on the laptop, not saved")
                : (DeviceStatus.UpToDate, "");

        if (installed is not null && library!.IsNewerThan(installed))
            return (DeviceStatus.NewerInLibrary, $"laptop runs {installed.Version}, library holds {library.Version}");

        return (DeviceStatus.UpToDate, "");
    }

    /// <summary>What to tell the user when a Catalog search was cut at 1000 results and matched nothing; null when that is not the case.</summary>
    public static string? CappedWithoutMatch(DeviceRecord device, CatalogQuery? query)
    {
        if (query is not { Capped: true, Match: null }) return null;
        var narrower = new[] { device.MatchingDeviceId }.Concat(device.HardwareIds)
            .FirstOrDefault(id => id.Length > 0 && !query.Query.Contains(id, StringComparison.OrdinalIgnoreCase));
        return "the result list was cut at 1000 and no match was in the part shown, so nothing is known; make the search more specific"
            + (narrower is null ? "" : $" (try {narrower})");
    }

    /// <summary>Everything Windows Update said about this device, from the laptop's own scan or a laptop-free check, with the driver model it was published under.</summary>
    private static List<(VersionInfo Version, string Model)> Published(DeviceRecord device, HashSet<string> ids, bool isExtension, ScanResult? scan, CheckResult? check)
    {
        var candidates = new List<(VersionInfo, string)>();
        if (check is not null)
            candidates.AddRange(check.Rows
                .Where(r => r.InstanceId.Equals(device.InstanceId, StringComparison.OrdinalIgnoreCase) && (r.Kind == "Extension") == isExtension)
                .Select(r => (new VersionInfo
                {
                    Version = r.Newest.Version, Date = r.Newest.Date, Title = r.Newest.Title, Provider = r.Newest.Provider,
                    Optional = !r.Newest.AutoSelect, UpdateId = r.Newest.UpdateId, SeenUtc = check.CheckedUtc,
                }, r.Newest.Model)));
        if (scan is not null)
            candidates.AddRange(scan.Offers
                .Where(o => ids.Contains(o.DriverHardwareId) && IsExtension(o.DriverClass) == isExtension)
                .Select(o => (new VersionInfo
                {
                    Version = VersionOf(o.Title), Date = o.DriverVerDate, Title = o.Title, Provider = o.DriverProvider,
                    SizeBytes = o.MaxDownloadSizeBytes, Optional = !o.AutoSelect, UpdateId = o.UpdateId, SeenUtc = scan.ScannedUtc,
                }, o.DriverModel)));
        return candidates;
    }

    /// <summary>Windows Update titles end in the version: "Intel Corporation Display Driver Update (32.0.101.7088)" or "Intel Corporation - Extension - 31.0.101.5081".</summary>
    internal static string VersionOf(string title) => OfferSelector.VersionOf(title) is var v && v != new Version(0, 0) ? v.ToString() : "";

    private static bool IsExtension(string driverClass) => driverClass.Equals("Extension", StringComparison.OrdinalIgnoreCase);

    private static Version ParseVersion(string value) => Version.TryParse(value, out var v) ? v : new Version(0, 0);
}
