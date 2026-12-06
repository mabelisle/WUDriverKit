using System.Security.Cryptography;
using System.Text;
using WUDriverKit.Capture;
using WUDriverKit.Library;

namespace WUDriverKit.Packages;

/// <summary>What is known about a package before its files are read.</summary>
public sealed record PackageSeed
{
    public string Source { get; init; } = "";
    public string NameHint { get; init; } = "";
    /// <summary>The driver model Windows Update published it under; empty for other sources.</summary>
    public string PublishedModel { get; init; } = "";
    public string HardwareIdHint { get; init; } = "";
    public string Title { get; init; } = "";
    public string TitleSource { get; init; } = "";
    public string UpdateId { get; init; } = "";
    public bool OfferedAsOptional { get; init; }
    public bool IsFirmware { get; init; }
    public string FallbackProvider { get; init; } = "";
    public string FallbackClass { get; init; } = "";
    public string FallbackVersion { get; init; } = "";
    public DateTime? FallbackDate { get; init; }
    public List<PackageDevice> AppliesTo { get; init; } = [];
    public DateTime? InstalledOn { get; init; }

    /// <summary>Present devices, so a downloaded package can list every device it supports, not just the one it was offered for.</summary>
    public IReadOnlyList<DeviceRecord> PresentDevices { get; init; } = [];

    public static PackageSeed FromOffer(DriverOffer offer, IReadOnlyList<DeviceRecord> devices) => new()
    {
        Source = "WindowsUpdate",
        NameHint = offer.DriverModel,
        PublishedModel = offer.DriverModel,
        HardwareIdHint = offer.DriverHardwareId,
        Title = offer.Title,
        TitleSource = "WindowsUpdateOffer",
        UpdateId = offer.UpdateId,
        OfferedAsOptional = !offer.AutoSelect,
        IsFirmware = offer.IsFirmware,
        FallbackProvider = offer.DriverProvider,
        FallbackClass = offer.DriverClass,
        FallbackVersion = OfferSelector.VersionOf(offer.Title).ToString(),
        FallbackDate = offer.DriverVerDate,
        AppliesTo = devices
            .Where(d => d.HardwareIds.Contains(offer.DriverHardwareId) || d.CompatibleIds.Contains(offer.DriverHardwareId))
            .Select(ToPackageDevice).ToList(),
        PresentDevices = devices,
    };

    public static PackageDevice ToPackageDevice(DeviceRecord d) =>
        new() { Name = d.Name, InstanceId = d.InstanceId, InstalledVersion = d.DriverVersion };
}

/// <summary>Turns a folder of payload files into a named, described package inside the library.</summary>
/// <param name="findUncoveredFiles">Signature check; defaults to the Windows catalog API.</param>
public sealed class PackageBuilder(ICabExtractor cabs, Func<string, List<string>>? findUncoveredFiles = null)
{
    private readonly Func<string, List<string>> _findUncoveredFiles = findUncoveredFiles ?? CatalogVerifier.FindUncoveredFiles;

    private const int MaxNameLength = 60;

    /// <summary>Stages a driver payload and adds or reuses its package in the library without modifying the source folder.</summary>
    /// <returns>The package, and whether it was new (false when the same package was already in the library).</returns>
    public (PackageRecord Package, bool IsNew) Build(LibraryStore store, PackageSeed seed, string payloadFolder)
    {
        // Staging lives inside the library; the payload folder may be the Windows driver store and is never written to.
        var staging = store.PathOf(Path.Combine("Cache", "staging", Guid.NewGuid().ToString("N")[..8]));
        try
        {
            return BuildFrom(store, seed, payloadFolder, staging);
        }
        finally
        {
            try { Retry(() => { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); }); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Detail($"could not remove staging folder {staging}: {ex.Message}");
            }
        }
    }

    /// <summary>Removes a working folder; a file antivirus still holds is retried, then left behind with a log line rather than failing the operation.</summary>
    public static void DeleteQuietly(string folder)
    {
        try { Retry(() => { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Detail($"could not remove {folder}: {ex.Message}");
        }
    }

    private (PackageRecord Package, bool IsNew) BuildFrom(LibraryStore store, PackageSeed seed, string payloadFolder, string staging)
    {
        var label = seed.Title.Length > 0 ? seed.Title : seed.NameHint;
        ExtractAll(payloadFolder, staging);

        var infs = Directory.GetFiles(staging, "*.inf", SearchOption.AllDirectories).Select(InfFile.Load).ToList();
        if (infs.Count == 0) throw new InvalidOperationException($"'{label}' contains no INF file.");
        var missing = MissingFiles(staging);
        if (missing.Count > 0)
            throw new InvalidOperationException(
                $"'{label}' is incomplete; the INF references missing files: {string.Join(", ", missing.Take(5))}" +
                (missing.Count > 5 ? $" (+{missing.Count - 5} more)" : ""));

        var uncovered = _findUncoveredFiles(staging);
        if (uncovered.Count > 0)
            throw new InvalidOperationException(
                $"'{label}' fails its signature check; Windows would call it unsigned. Not in the signed catalog: " +
                string.Join(", ", uncovered.Take(5)) + (uncovered.Count > 5 ? $" (+{uncovered.Count - 5} more)" : ""));

        RefuseIfItCannotInstall(store, seed, infs, label);

        var primary = infs.FirstOrDefault(i => seed.HardwareIdHint.Length > 0 && i.Supports(seed.HardwareIdHint)) ?? infs[0];
        var supported = infs.SelectMany(i => i.HardwareIds).Select(h => h.HardwareId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var appliesTo = MergeDevices(seed.AppliesTo,
            seed.PresentDevices.Where(d => d.HardwareIds.Concat(d.CompatibleIds).Any(supported.Contains)).Select(PackageSeed.ToPackageDevice));

        // The signed catalog is unique to one build of a package: equal fingerprints are the same package,
        // whatever it was offered for, wherever it came from, and whichever update ID published it.
        var fingerprint = Fingerprint(staging);
        var same = store.LoadPackages().FirstOrDefault(p => p.Fingerprint == fingerprint);
        if (same is not null)
        {
            var sameFolder = store.PathOf(Path.Combine(same.IsFirmware ? "Firmware" : "Drivers", same.Folder));
            if (MissingFiles(sameFolder).Count == 0 && _findUncoveredFiles(sameFolder).Count == 0)
            {
                var merged = same with
                {
                    UpdateIds = same.UpdateIds.Concat(seed.UpdateId.Length > 0 ? [seed.UpdateId] : [])
                        .Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                    PublishedModels = same.PublishedModels.Concat(seed.PublishedModel.Length > 0 ? [seed.PublishedModel] : [])
                        .Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                    AppliesTo = MergeDevices(same.AppliesTo, appliesTo),
                    InstalledOn = same.InstalledOn ?? seed.InstalledOn,
                };
                store.SavePackage(merged);
                return (merged, false);
            }
            Log.Detail($"replacing incomplete or corrupt package {same.Folder}");
            Directory.Delete(sameFolder, recursive: true);
        }

        var version = First(primary.Version, seed.FallbackVersion);
        var isFirmware = seed.IsFirmware || primary.Class.Equals("Firmware", StringComparison.OrdinalIgnoreCase);
        var provider = First(primary.Provider, seed.FallbackProvider, "Unknown");
        var driverClass = First(primary.Class, seed.FallbackClass, "Unknown");
        var primaryDevices = seed.PresentDevices.Where(d => d.HardwareIds.Concat(d.CompatibleIds).Any(primary.Supports)).Select(d => d.Name);
        var record = new PackageRecord
        {
            Provider = provider,
            Class = driverClass,
            Name = NameFor(seed.NameHint, driverClass, primary.FileName, seed.AppliesTo.Select(d => d.Name).Concat(primaryDevices)),
            Version = version,
            Date = primary.Date ?? seed.FallbackDate,
            IsFirmware = isFirmware,
            Source = seed.Source,
            OfferedAsOptional = seed.OfferedAsOptional,
            UpdateIds = seed.UpdateId.Length > 0 ? [seed.UpdateId] : [],
            PublishedModels = seed.PublishedModel.Length > 0 ? [seed.PublishedModel] : [],
            OfferTitle = First(seed.Title, GeneratedTitle(provider, driverClass, version)),
            TitleSource = seed.Title.Length > 0 ? seed.TitleSource : "Generated",
            MatchedHardwareId = seed.HardwareIdHint,
            AppliesTo = appliesTo,
            Fingerprint = fingerprint,
            Infs = infs.Select(ToPackageInf).ToList(),
            InfFiles = infs.Select(i => i.FileName).ToList(),
            SupportedHardwareIds = supported.Order().ToList(),
            AddedUtc = DateTime.UtcNow,
            InstalledOn = seed.InstalledOn,
        };
        record = record with { Folder = FolderName(record) };

        // A different package that would get the same folder name is told apart by its INF, then by its fingerprint.
        var parent = store.PathOf(isFirmware ? "Firmware" : "Drivers");
        var infName = Path.GetFileNameWithoutExtension(primary.FileName);
        foreach (var suffix in new[] { $"({infName})", $"[{fingerprint[..6]}]" })
        {
            var taken = Path.Combine(parent, record.Folder);
            if (!Directory.Exists(taken)) break;
            if (!File.Exists(Path.Combine(taken, "package.json")))
            {
                // Debris from an interrupted run, not a package.
                Directory.Delete(taken, recursive: true);
                break;
            }
            if (record.Name.Contains(suffix, StringComparison.OrdinalIgnoreCase)) continue;
            record = record with { Name = $"{record.Name} {suffix}" };
            record = record with { Folder = FolderName(record) };
        }

        Directory.CreateDirectory(parent);
        Retry(() => Directory.Move(staging, Path.Combine(parent, record.Folder)));
        store.SavePackage(record);
        return (record, true);
    }

    /// <summary>
    /// A package whose INFs list the devices it was fetched for only in models sections Windows on the library's machine
    /// would not use (a later build, another edition) cannot install there. Measured 2026-10-08: the I225-IT's e2fn.inf
    /// 2.1.5.x lists the device under NTamd64.10.0...22000 only, and the Edge Gateway 5200 runs Server 2022 (20348); the
    /// library held it as "newer" all the same. Skipped when the library's build or the devices' IDs are unknown, or no
    /// INF lists one of those IDs at all: only a sure "no" refuses.
    /// </summary>
    private static void RefuseIfItCannotInstall(LibraryStore store, PackageSeed seed, List<InfFile> infs, string label)
    {
        if (store.LoadInfo() is not { } info || !int.TryParse(info.WindowsBuild, out var build) || build <= 0) return;
        var target = info.Target;
        var forDevices = seed.PresentDevices.Where(d => seed.AppliesTo.Any(a => a.InstanceId.Equals(d.InstanceId, StringComparison.OrdinalIgnoreCase))).ToList();
        var ids = forDevices.SelectMany(d => d.HardwareIds.Concat(d.CompatibleIds)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var listed = infs.SelectMany(i => i.HardwareIds.Where(h => ids.Contains(h.HardwareId))).ToList();
        if (listed.Count == 0 || listed.Any(h => target.InstallsUnder(h.Decoration))) return;
        var sections = listed.Select(h => h.Decoration).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        throw new InvalidOperationException(
            $"'{label}' cannot install on {target.Description} (build {build}): its INF lists {forDevices[0].Name} only for " +
            string.Join("; ", sections.Select(Describe).Distinct()) + $" ({string.Join(", ", sections)}). Not added to the library.");
    }

    /// <summary>"build 22000 and later, client editions" for NTamd64.10.0.1..22000.</summary>
    private static string Describe(string decoration)
    {
        var parts = decoration.Split('.');
        var what = new List<string>();
        if (parts[0].Length > 2 && !parts[0][2..].Equals("amd64", StringComparison.OrdinalIgnoreCase)) what.Add(parts[0][2..] + " only");
        if (parts.Length > 5 && parts[5].Length > 0) what.Add($"build {parts[5]} and later");
        if (parts.Length > 3 && parts[3] == "1") what.Add("client editions");
        if (parts.Length > 3 && parts[3] == "3") what.Add("server editions");
        return what.Count > 0 ? string.Join(", ", what) : decoration;
    }

    /// <summary>
    /// Identity of a package build: its signed catalogs plus its INFs. The INFs matter because Windows splits a
    /// multi-INF package into separate driver-store entries that all carry the same catalog.
    /// </summary>
    public static string Fingerprint(string packageFolder)
    {
        var files = Directory.GetFiles(packageFolder, "*.cat", SearchOption.AllDirectories)
            .Concat(Directory.GetFiles(packageFolder, "*.inf", SearchOption.AllDirectories));
        var hashes = files
            .Select(f => Path.GetFileName(f).ToLowerInvariant() + ":" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f))))
            .Order();
        return Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(string.Join(',', hashes))));
    }

    public static PackageInf ToPackageInf(InfFile inf) =>
        new()
        {
            FileName = inf.FileName, Version = inf.Version, Date = inf.Date, Class = inf.Class, ExtensionId = inf.ExtensionId,
            HardwareIds = inf.HardwareIds.Select(h => h.HardwareId.ToUpperInvariant()).Distinct().Order().ToList(),
        };

    /// <summary>Files that an INF in the folder references but that are not present.</summary>
    public static List<string> MissingFiles(string packageFolder) =>
        !Directory.Exists(packageFolder) ? ["(package folder is missing)"] :
        Directory.GetFiles(packageFolder, "*.inf", SearchOption.AllDirectories)
            .SelectMany(path => InfFile.Load(path).SourceFiles
                .Where(file => !File.Exists(Path.Combine(Path.GetDirectoryName(path)!, file)))
                .Select(file => Path.GetFileName(path) + " -> " + file))
            .ToList();

    /// <summary>Windows Update's own title pattern, for packages that did not come with a title.</summary>
    public static string GeneratedTitle(string provider, string driverClass, string version) =>
        $"{provider} {driverClass} Driver Update ({version})";

    /// <summary>Class first so folders sort usefully: "Display - Intel Corporation - Intel Iris Xe Graphics - 32.0.101.7088".</summary>
    public static string FolderName(PackageRecord p)
    {
        var name = CleanName(p.Name);
        if (name.Length > MaxNameLength)
        {
            // Shorten the device name, never the "(inf name)" suffix that tells similar packages apart.
            var suffixStart = name.EndsWith(')') ? name.LastIndexOf(" (", StringComparison.Ordinal) : -1;
            var suffix = suffixStart > 0 ? name[suffixStart..] : "";
            var head = suffixStart > 0 ? name[..suffixStart] : name;
            name = head[..Math.Min(head.Length, Math.Max(10, MaxNameLength - suffix.Length))].TrimEnd() + suffix;
        }
        var invalid = Path.GetInvalidFileNameChars();
        var raw = $"{DisplayClass(p.Class)} - {CleanName(p.Provider)} - {name} - {p.Version}";
        var clean = new string(raw.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        return string.Join(' ', clean.Split(' ', StringSplitOptions.RemoveEmptyEntries)).TrimEnd('.', ' ');
    }

    /// <summary>One device: its name. Several different devices: the INF's name, since no single device describes the package.</summary>
    private static string NameFor(string nameHint, string driverClass, string infFileName, IEnumerable<string> deviceNames)
    {
        var infName = Path.GetFileNameWithoutExtension(infFileName);
        var distinct = deviceNames.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (distinct.Count > 1) return infName;
        var name = First(nameHint, distinct.FirstOrDefault() ?? "");
        if (name.Length == 0) return infName;
        // Extensions attach to another driver's device; the INF name says which extension this is.
        return driverClass.Equals("Extension", StringComparison.OrdinalIgnoreCase) ? $"{name} ({infName})" : name;
    }

    /// <summary>INFs spell classes inconsistently ("net", "MEDIA"); show them one way so folders sort together.</summary>
    private static string DisplayClass(string value) =>
        value.Length > 1 && (value == value.ToLowerInvariant() || value == value.ToUpperInvariant())
            ? char.ToUpperInvariant(value[0]) + value[1..].ToLowerInvariant()
            : value;

    private static string CleanName(string value)
    {
        foreach (var mark in new[] { "(R)", "(r)", "(TM)", "(tm)", "(C)", "®", "™" })
            value = value.Replace(mark, " ");
        return string.Join(' ', value.Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private static List<PackageDevice> MergeDevices(IEnumerable<PackageDevice> first, IEnumerable<PackageDevice> second) =>
        first.Concat(second).GroupBy(d => d.InstanceId, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();

    /// <summary>Antivirus briefly locks freshly written driver binaries; give it a moment instead of failing the package.</summary>
    internal static void Retry(Action action)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                action();
                return;
            }
            catch (Exception ex) when (attempt < 6 && ex is IOException or UnauthorizedAccessException)
            {
                Log.Detail($"retry {attempt}: {ex.Message}");
                Thread.Sleep(500 * attempt);
            }
        }
    }

    private void ExtractAll(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        var files = Directory.GetFiles(source, "*", SearchOption.AllDirectories);
        foreach (var file in files) Log.Detail($"payload {Path.GetRelativePath(source, file)} ({new FileInfo(file).Length} bytes)");

        // A payload that already contains an INF is the expanded driver: copy it byte for byte. CAB files inside it
        // are part of the driver and listed in its signed catalog, so they must never be unpacked.
        var expanded = files.Any(f => Path.GetExtension(f).Equals(".inf", StringComparison.OrdinalIgnoreCase));
        foreach (var file in files)
        {
            var target = Path.Combine(destination, Path.GetRelativePath(source, file));
            if (!expanded && Path.GetExtension(file).Equals(".cab", StringComparison.OrdinalIgnoreCase))
            {
                cabs.Extract(file, Path.GetDirectoryName(target)!);
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
        // Some payloads wrap the driver in a second CAB.
        if (Directory.GetFiles(destination, "*.inf", SearchOption.AllDirectories).Length > 0) return;
        foreach (var inner in Directory.GetFiles(destination, "*.cab", SearchOption.AllDirectories))
        {
            cabs.Extract(inner, Path.Combine(Path.GetDirectoryName(inner)!, Path.GetFileNameWithoutExtension(inner)));
            File.Delete(inner);
        }
    }

    private static string First(params string[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim() ?? "";
}
