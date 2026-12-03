using System.Text.Json;

namespace WUDriverKit.Library;

/// <summary>Sole reader/writer of a library folder. All writes are atomic.</summary>
public sealed class LibraryStore(string root)
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public string Root { get; } = Path.GetFullPath(root);

    public bool Exists => File.Exists(PathOf("library.json"));

    public LibraryInfo? LoadInfo() => Load<LibraryInfo>("library.json");
    public void SaveInfo(LibraryInfo info) => Save("library.json", info);

    public List<DeviceRecord> LoadDevices() => Load<List<DeviceRecord>>("devices.json") ?? [];
    public void SaveDevices(IEnumerable<DeviceRecord> devices) => Save("devices.json", devices.ToList());

    public void SaveCheck(Capture.CheckResult check) =>
        Save("History/check-" + check.CheckedUtc.ToString("yyyyMMdd-HHmmss") + ".json", check);

    public List<CatalogQuery> LoadCatalogQueries() => Load<List<CatalogQuery>>("catalog-queries.json") ?? [];
    public void SaveCatalogQueries(IEnumerable<CatalogQuery> queries) =>
        Save("catalog-queries.json", queries.OrderBy(q => q.DeviceName).ThenBy(q => q.Kind).ToList());

    /// <summary>The most recent laptop-free check, if any was saved.</summary>
    public Capture.CheckResult? LoadLastCheck()
    {
        var history = PathOf("History");
        if (!Directory.Exists(history)) return null;
        var newest = Directory.GetFiles(history, "check-*.json").Order(StringComparer.Ordinal).LastOrDefault();
        return newest is null ? null : Load<Capture.CheckResult>(Path.Combine("History", Path.GetFileName(newest)));
    }

    /// <summary>What an SCCM bundle contained (without its file list): the next export's ADD / REMOVE / KEEP is measured against the newest.</summary>
    public void SaveExport(Export.BundleManifest export) =>
        Save("History/export-" + export.CreatedUtc.ToString("yyyyMMdd-HHmmss") + ".json", export);

    public Export.BundleManifest? LoadLastExport()
    {
        var history = PathOf("History");
        if (!Directory.Exists(history)) return null;
        var newest = Directory.GetFiles(history, "export-*.json").Order(StringComparer.Ordinal).LastOrDefault();
        return newest is null ? null : Load<Export.BundleManifest>(Path.Combine("History", Path.GetFileName(newest)));
    }

    public ScanResult? LoadLastScan() => Load<ScanResult>("last-scan.json");

    public void SaveScan(ScanResult scan)
    {
        Save("History/scan-" + scan.ScannedUtc.ToString("yyyyMMdd-HHmmss") + ".json", scan);
        Save("last-scan.json", scan);
    }

    public void SavePackage(PackageRecord package) =>
        Save(Path.Combine(package.IsFirmware ? "Firmware" : "Drivers", package.Folder, "package.json"), package);

    /// <summary>Retires a package from the active set; it stays recoverable under History\Superseded.</summary>
    public void Supersede(PackageRecord package, PackageRecord replacedBy)
    {
        var from = PathOf(Path.Combine(package.IsFirmware ? "Firmware" : "Drivers", package.Folder));
        var to = PathOf(Path.Combine("History", "Superseded", package.Folder));
        if (Directory.Exists(to)) to += "-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        Packages.PackageBuilder.Retry(() => Directory.Move(from, to));   // freshly written binaries are briefly held by antivirus
        var retired = package with { SupersededBy = replacedBy.Folder, SupersededUtc = DateTime.UtcNow };
        var temp = Path.Combine(to, "package.json.tmp");
        File.WriteAllText(temp, JsonSerializer.Serialize(retired, Json));
        File.Move(temp, Path.Combine(to, "package.json"), overwrite: true);
    }

    public List<PackageRecord> LoadPackages() =>
        new[] { "Drivers", "Firmware" }
            .Select(PathOf).Where(Directory.Exists)
            .SelectMany(Directory.GetDirectories)
            .Select(folder => Load<PackageRecord>(Path.Combine(folder, "package.json")))
            .OfType<PackageRecord>().ToList();

    /// <summary>
    /// Takes a package out of the active set because the user said so. Like a retired package it is moved, not deleted:
    /// it stays recoverable under History\Removed (move the folder back into Drivers or Firmware to undo). Unlike a
    /// retired one it is not remembered by the checks, so Windows Update or the Catalog will show it as missing again.
    /// </summary>
    public string Remove(PackageRecord package)
    {
        var from = PathOf(Path.Combine(package.IsFirmware ? "Firmware" : "Drivers", package.Folder));
        if (!Directory.Exists(from)) throw new InvalidOperationException($"The package folder is not in the library: {package.Folder}");
        var to = PathOf(Path.Combine("History", "Removed", package.Folder));
        if (Directory.Exists(to)) to += "-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        Packages.PackageBuilder.Retry(() => Directory.Move(from, to));
        var temp = Path.Combine(to, "package.json.tmp");
        File.WriteAllText(temp, JsonSerializer.Serialize(package with { RemovedUtc = DateTime.UtcNow }, Json));
        File.Move(temp, Path.Combine(to, "package.json"), overwrite: true);
        return to;
    }

    /// <summary>The packages retired to History\Superseded: what the library once held and a newer build replaced.</summary>
    public List<PackageRecord> LoadSuperseded() =>
        Directory.Exists(PathOf(Path.Combine("History", "Superseded")))
            ? Directory.GetDirectories(PathOf(Path.Combine("History", "Superseded")))
                .Select(folder => Load<PackageRecord>(Path.Combine(folder, "package.json")))
                .OfType<PackageRecord>().ToList()
            : [];

    public string PathOf(string relative) => Path.Combine(Root, relative);

    /// <summary>
    /// Where an INF sits inside its package folder ("DisplayAudio\10.27\IntcDAud.inf"); package.json records only the file
    /// name, and the Intel graphics package carries four IntcDAud.inf. The file name alone when no single copy is found.
    /// </summary>
    public string InfPathIn(PackageRecord package, PackageInf inf)
    {
        var folder = PathOf(Path.Combine(package.IsFirmware ? "Firmware" : "Drivers", package.Folder));
        try
        {
            if (!Directory.Exists(folder)) return inf.FileName;
            var found = Directory.GetFiles(folder, inf.FileName, SearchOption.AllDirectories);
            if (found.Length > 1)
                found = found.Where(f => System.Version.TryParse(Packages.InfFile.ReadVersion(f), out var v)
                                         && System.Version.TryParse(inf.Version, out var wanted) && v == wanted).ToArray();
            return found.Length == 1 ? Path.GetRelativePath(folder, found[0]) : inf.FileName;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return inf.FileName; }
    }

    public static string FolderNameFor(LibraryInfo info)
    {
        var raw = $"{info.Manufacturer} {info.Model} {info.Target.Product} {info.WindowsRelease}";
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(raw.Select(c => invalid.Contains(c) ? ' ' : c).ToArray());
        return string.Join('-', clean.Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private T? Load<T>(string relative) where T : class
    {
        var path = PathOf(relative);
        return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json) : null;
    }

    private void Save<T>(string relative, T value)
    {
        var path = PathOf(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(value, Json));
        // Security software briefly locks freshly written files; the rename is retried like every other file move.
        Packages.PackageBuilder.Retry(() => File.Move(temp, path, overwrite: true));
    }
}
