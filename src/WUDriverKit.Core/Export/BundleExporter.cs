using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WUDriverKit.Library;
using WUDriverKit.Packages;

namespace WUDriverKit.Export;

public sealed record ManifestFile(string Path, long Size, string Sha256);

/// <summary>One package of a bundle, as the index files and the next export's comparison need it.</summary>
public sealed record BundlePackage
{
    /// <summary>"Drivers" or "Firmware": the bundle folder the package sits in.</summary>
    public string Kind { get; init; } = "";
    public string Folder { get; init; } = "";
    public string Class { get; init; } = "";
    public string Provider { get; init; } = "";
    public string Version { get; init; } = "";
    public DateTime? Date { get; init; }
    public string Source { get; init; } = "";
    public string Fingerprint { get; init; } = "";
    public List<string> InfFiles { get; init; } = [];
    public List<string> AppliesTo { get; init; } = [];
    /// <summary>ADD (not in the previous bundle) or KEEP (the very same build was in it).</summary>
    public string Change { get; init; } = "ADD";
}

/// <summary>A package the previous bundle had and this one does not: to be removed from SCCM by hand.</summary>
public sealed record RemovedPackage(string Kind, string Folder, string Version, string Fingerprint, string ReplacedBy);

/// <summary>manifest.json of a bundle; without <see cref="Files"/> it is also the library's record of that export.</summary>
public sealed record BundleManifest
{
    public string BundleName { get; init; } = "";
    public string Manufacturer { get; init; } = "";
    public string Model { get; init; } = "";
    public string WindowsRelease { get; init; } = "";
    /// <summary>"Windows 11", "Windows 10", "Windows Server 2022".</summary>
    public string WindowsProduct { get; init; } = "Windows 11";
    public DateTime CreatedUtc { get; init; }
    public string ToolVersion { get; init; } = "";
    /// <summary>The bundle the ADD / REMOVE / KEEP list is measured against; empty for a first export.</summary>
    public string PreviousBundle { get; init; } = "";
    /// <summary>
    /// Characters of the longest file path, counted from the bundle folder's own name. Windows tools that still have
    /// the 260-character limit (Explorer, the SCCM import wizard, the signature API) fail on a file whose full path is
    /// longer, so the folder the bundle is copied into may be at most <see cref="PathBudget"/> characters long.
    /// </summary>
    public int LongestPath { get; init; }
    public int PathBudget => 259 - 1 - LongestPath;
    public List<BundlePackage> Packages { get; init; } = [];
    public List<RemovedPackage> Removed { get; init; } = [];
    public List<ManifestFile> Files { get; init; } = [];
}

public sealed record ExportResult(string BundlePath, BundleManifest Manifest);

/// <summary>A library package that is not fit to export; the export is refused rather than shipped without it.</summary>
public sealed class BundleProblemException(IReadOnlyList<string> problems)
    : InvalidOperationException("The library has packages that are not intact; nothing was exported:" + Environment.NewLine + "  " + string.Join(Environment.NewLine + "  ", problems))
{
    public IReadOnlyList<string> Problems { get; } = problems;
}

/// <summary>
/// Builds the folder that is carried to the offline SCCM: one folder per active package, byte for byte, an index a
/// person can read, the ADD / REMOVE / KEEP list against the previous export, and a manifest that lets the copy be
/// checked on the other side. The import itself stays manual, with the SCCM wizard.
/// </summary>
public sealed class BundleExporter(Func<string, List<string>>? findUncoveredFiles = null)
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly Func<string, List<string>> _findUncoveredFiles = findUncoveredFiles ?? CatalogVerifier.FindUncoveredFiles;

    public const string ManifestName = "manifest.json";

    public ExportResult Export(LibraryStore store, string destinationRoot, Action<string>? status = null, DateTime? now = null, CancellationToken cancel = default)
    {
        var info = store.LoadInfo() ?? throw new InvalidOperationException($"No library at {store.Root}.");
        // Only the active set: History\Superseded and Cache never leave the library.
        var packages = store.LoadPackages().OrderBy(p => p.IsFirmware).ThenBy(p => p.Folder, StringComparer.OrdinalIgnoreCase).ToList();
        if (packages.Count == 0) throw new InvalidOperationException("The library holds no packages; there is nothing to export.");

        // A driver that Windows would refuse must not travel: the library copy is checked the way Windows checks it
        // (referenced files present, every file covered by a validly signed catalog) before anything is written.
        status?.Invoke($"Checking {packages.Count} package(s) before export...");
        var problems = new List<string>();
        foreach (var p in packages)
        {
            var folder = SourceFolder(store, p);
            problems.AddRange(PackageBuilder.MissingFiles(folder).Select(f => $"{p.Folder}: missing {f}"));
            if (Directory.Exists(folder)) problems.AddRange(_findUncoveredFiles(folder).Select(f => $"{p.Folder}: not covered by a valid catalog: {f}"));
        }
        if (problems.Count > 0) throw new BundleProblemException(problems);

        var created = now ?? DateTime.UtcNow;
        var previous = store.LoadLastExport();
        // Short on purpose: package folders are long already, and every character here is one fewer for the SCCM source path.
        var bundlePath = FreeFolder(Path.Combine(Path.GetFullPath(destinationRoot), $"Bundle-{Words(info.Model)}-{info.Target.Product}-{Words(info.WindowsRelease)}-{created.ToLocalTime():yyyy-MM-dd}"));
        try
        {
            Directory.CreateDirectory(bundlePath);
            var files = new List<ManifestFile>();
            for (var i = 0; i < packages.Count; i++)
            {
                cancel.ThrowIfCancellationRequested();
                status?.Invoke($"[{i + 1}/{packages.Count}] {packages[i].Folder}");
                files.AddRange(CopyPackage(SourceFolder(store, packages[i]), bundlePath, Path.Combine(KindOf(packages[i]), packages[i].Folder)));
            }

            var before = previous?.Packages.Select(p => p.Fingerprint).ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];
            var now_ = packages.Select(p => p.Fingerprint).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var retired = store.LoadSuperseded();
            var manifest = new BundleManifest
            {
                BundleName = Path.GetFileName(bundlePath), Manufacturer = info.Manufacturer, Model = info.Model, WindowsRelease = info.WindowsRelease, WindowsProduct = info.Target.Label,
                CreatedUtc = created, ToolVersion = typeof(BundleExporter).Assembly.GetName().Version?.ToString() ?? "",
                PreviousBundle = previous?.BundleName ?? "",
                LongestPath = Path.GetFileName(bundlePath).Length + 1 + files.Max(f => f.Path.Length),
                Packages = packages.Select(p => new BundlePackage
                {
                    Kind = KindOf(p), Folder = p.Folder, Class = p.Class, Provider = p.Provider, Version = p.Version, Date = p.Date, Source = p.Source,
                    Fingerprint = p.Fingerprint, InfFiles = p.InfFiles, AppliesTo = p.AppliesTo.Select(a => a.Name).Distinct().Order().ToList(),
                    Change = previous is not null && before.Contains(p.Fingerprint) ? "KEEP" : "ADD",
                }).ToList(),
                Removed = (previous?.Packages ?? []).Where(p => !now_.Contains(p.Fingerprint))
                    .Select(p => new RemovedPackage(p.Kind, p.Folder, p.Version, p.Fingerprint,
                        retired.FirstOrDefault(r => r.Fingerprint.Equals(p.Fingerprint, StringComparison.OrdinalIgnoreCase))?.SupersededBy ?? ""))
                    .ToList(),
                Files = files,
            };

            File.WriteAllText(Path.Combine(bundlePath, ManifestName), JsonSerializer.Serialize(manifest, Json));
            File.WriteAllText(Path.Combine(bundlePath, "Changes.txt"), BundleReport.Changes(manifest), Encoding.UTF8);
            File.WriteAllText(Path.Combine(bundlePath, "Drivers.csv"), BundleReport.Csv(manifest), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            File.WriteAllText(Path.Combine(bundlePath, "Drivers.html"), BundleReport.Html(manifest), Encoding.UTF8);

            store.SaveExport(manifest with { Files = [] });
            status?.Invoke($"Exported {packages.Count} package(s), {files.Count} file(s), {files.Sum(f => f.Size) / 1024 / 1024} MB to {bundlePath}");
            var parent = Path.GetDirectoryName(bundlePath)!.Length;
            status?.Invoke(parent > manifest.PathBudget
                ? $"WARNING: here the longest file path is {parent + 1 + manifest.LongestPath} characters, over the 260 limit of Explorer and the SCCM wizard. Copy the bundle into a folder of at most {manifest.PathBudget} characters (for example a short share path) before importing."
                : $"Longest file path inside the bundle: {manifest.LongestPath} characters. The folder it is copied into may be at most {manifest.PathBudget} characters long.");
            return new ExportResult(bundlePath, manifest);
        }
        catch
        {
            // Half a bundle looks like a bundle: leave nothing behind.
            PackageBuilder.DeleteQuietly(bundlePath);
            throw;
        }
    }

    private static string KindOf(PackageRecord p) => p.IsFirmware ? "Firmware" : "Drivers";

    private static string Words(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return string.Join('-', new string(value.Select(c => invalid.Contains(c) ? ' ' : c).ToArray()).Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private static string SourceFolder(LibraryStore store, PackageRecord p) => store.PathOf(Path.Combine(KindOf(p), p.Folder));

    private static string FreeFolder(string path)
    {
        if (!Directory.Exists(path)) return path;
        for (var n = 2; ; n++) if (!Directory.Exists($"{path}-{n}")) return $"{path}-{n}";
    }

    /// <summary>Copies a package byte for byte, subfolders kept, without the library's own package.json; every copy is read back and compared.</summary>
    private static List<ManifestFile> CopyPackage(string source, string bundlePath, string relativeFolder)
    {
        var copied = new List<ManifestFile>();
        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories).Order(StringComparer.OrdinalIgnoreCase))
        {
            var inside = Path.GetRelativePath(source, file);
            if (inside.Equals("package.json", StringComparison.OrdinalIgnoreCase)) continue;
            var relative = Path.Combine(relativeFolder, inside);
            var target = Path.Combine(bundlePath, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            PackageBuilder.Retry(() => File.Copy(file, target, overwrite: true));
            var hash = Hash(file);
            // A USB stick returned a 22 MB file of the right size and the wrong content; Windows then called the driver tampered.
            if (Hash(target) != hash) throw new IOException($"The copy of {relative} does not match its source; the destination drive is not reliable.");
            copied.Add(new ManifestFile(relative.Replace('\\', '/'), new FileInfo(file).Length, hash));
        }
        return copied;
    }

    internal static string Hash(string path)
    {
        FileStream? opened = null;
        PackageBuilder.Retry(() => opened = File.OpenRead(path));
        using var stream = opened!;
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}

public sealed record VerifyResult
{
    public string BundleName { get; init; } = "";
    public int FilesChecked { get; init; }
    public int PackagesChecked { get; init; }
    public List<string> Missing { get; init; } = [];
    public List<string> Changed { get; init; } = [];
    /// <summary>Files under Drivers or Firmware that the manifest does not list.</summary>
    public List<string> Extra { get; init; } = [];
    /// <summary>What Windows would refuse: a referenced file absent, or a file no valid catalog covers.</summary>
    public List<string> NotInstallable { get; init; } = [];
    /// <summary>Files whose full path, where the bundle sits now, is over 259 characters: intact, but Explorer and the SCCM wizard cannot open them. A warning, not a failure.</summary>
    public List<string> OverPathLimit { get; init; } = [];
    public bool Ok => Missing.Count == 0 && Changed.Count == 0 && Extra.Count == 0 && NotInstallable.Count == 0;
}

/// <summary>Checks a bundle where it landed: against its manifest, and each package the way Windows will check it at install.</summary>
public sealed class BundleVerifier(Func<string, List<string>>? findUncoveredFiles = null)
{
    private readonly Func<string, List<string>> _findUncoveredFiles = findUncoveredFiles ?? CatalogVerifier.FindUncoveredFiles;

    public VerifyResult Verify(string bundlePath, Action<string>? status = null)
    {
        var manifestPath = Path.Combine(bundlePath, BundleExporter.ManifestName);
        if (!File.Exists(manifestPath)) throw new InvalidOperationException($"No {BundleExporter.ManifestName} in {bundlePath}; this is not a bundle folder.");
        var manifest = JsonSerializer.Deserialize<BundleManifest>(File.ReadAllText(manifestPath))
            ?? throw new InvalidOperationException($"{BundleExporter.ManifestName} could not be read.");

        var missing = new List<string>();
        var changed = new List<string>();
        foreach (var file in manifest.Files)
        {
            var path = Path.Combine(bundlePath, file.Path.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path)) missing.Add(file.Path);
            else if (new FileInfo(path).Length != file.Size || BundleExporter.Hash(path) != file.Sha256) changed.Add(file.Path);
        }

        var listed = manifest.Files.Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var extra = new[] { "Drivers", "Firmware" }.Select(k => Path.Combine(bundlePath, k)).Where(Directory.Exists)
            .SelectMany(k => Directory.GetFiles(k, "*", SearchOption.AllDirectories))
            .Select(f => Path.GetRelativePath(bundlePath, f).Replace('\\', '/'))
            .Where(f => !listed.Contains(f)).Order().ToList();

        var notInstallable = new List<string>();
        foreach (var p in manifest.Packages)
        {
            status?.Invoke($"{p.Kind}/{p.Folder}");
            var folder = Path.Combine(bundlePath, p.Kind, p.Folder);
            if (!Directory.Exists(folder)) continue;   // its files are already reported missing
            notInstallable.AddRange(PackageBuilder.MissingFiles(folder).Select(f => $"{p.Kind}/{p.Folder}: missing {f}"));
            notInstallable.AddRange(_findUncoveredFiles(folder).Select(f => $"{p.Kind}/{p.Folder}: not covered by a valid catalog: {f}"));
        }

        return new VerifyResult
        {
            BundleName = manifest.BundleName, FilesChecked = manifest.Files.Count, PackagesChecked = manifest.Packages.Count,
            Missing = missing, Changed = changed, Extra = extra, NotInstallable = notInstallable,
            OverPathLimit = manifest.Files.Select(f => f.Path).Where(p => Path.GetFullPath(bundlePath).Length + 1 + p.Length > 259).ToList(),
        };
    }
}

/// <summary>The files of a bundle a person reads: the change list, the CSV and the HTML index.</summary>
public static class BundleReport
{
    public static string Changes(BundleManifest m)
    {
        var text = new StringBuilder();
        text.AppendLine($"{m.BundleName}   {m.Manufacturer} {m.Model}, {m.WindowsProduct} {m.WindowsRelease}   exported {m.CreatedUtc.ToLocalTime():yyyy-MM-dd HH:mm}");
        text.AppendLine(m.PreviousBundle.Length > 0 ? $"Compared with {m.PreviousBundle}" : "First export of this library: everything is to be added.");
        text.AppendLine($"Longest file path: {m.LongestPath} characters from the bundle folder; copy the bundle into a folder of at most {m.PathBudget} characters (260-character limit of Explorer and the SCCM wizard).");
        Section("ADD to SCCM", m.Packages.Where(p => p.Change == "ADD").Select(p => $"{p.Kind}\\{p.Folder}"));
        Section("REMOVE from SCCM", m.Removed.Select(r => $"{r.Kind}\\{r.Folder}" + (r.ReplacedBy.Length > 0 ? $"    (replaced by {r.ReplacedBy})" : "    (no longer in the library)")));
        Section("KEEP (unchanged)", m.Packages.Where(p => p.Change == "KEEP").Select(p => $"{p.Kind}\\{p.Folder}"));
        return text.ToString();

        void Section(string title, IEnumerable<string> lines)
        {
            var list = lines.ToList();
            text.AppendLine().AppendLine($"{title} ({list.Count})");
            foreach (var line in list) text.AppendLine("  " + line);
        }
    }

    public static string Csv(BundleManifest m)
    {
        var text = new StringBuilder("Change,Kind,Folder,Class,Provider,Version,Date,Source,INF files,Applies to\r\n");
        foreach (var p in m.Packages)
            text.Append(string.Join(',', new[] { p.Change, p.Kind, p.Folder, p.Class, p.Provider, p.Version, p.Date?.ToString("yyyy-MM-dd") ?? "", p.Source,
                string.Join("; ", p.InfFiles), string.Join("; ", p.AppliesTo) }.Select(Quote))).Append("\r\n");
        foreach (var r in m.Removed)
            text.Append(string.Join(',', new[] { "REMOVE", r.Kind, r.Folder, "", "", r.Version, "", "", "", r.ReplacedBy.Length > 0 ? "replaced by " + r.ReplacedBy : "" }.Select(Quote))).Append("\r\n");
        return text.ToString();

        static string Quote(string value) => value.IndexOfAny([',', '"', '\n', ';']) >= 0 ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
    }

    public static string Html(BundleManifest m)
    {
        static string E(string s) => WebUtility.HtmlEncode(s);
        var html = new StringBuilder();
        html.Append("<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><title>").Append(E(m.BundleName)).Append("</title><style>")
            .Append("body{font:14px Segoe UI,Arial,sans-serif;margin:24px;color:#222}h1{font-size:20px}h2{font-size:16px;margin-top:28px}")
            .Append("table{border-collapse:collapse;width:100%}th,td{border:1px solid #ccc;padding:4px 8px;text-align:left;vertical-align:top}th{background:#f0f0f0}")
            .Append(".ADD{background:#e6f4e6}.REMOVE{background:#fbe6e6}.KEEP{color:#555}small{color:#555}</style></head><body>");
        html.Append("<h1>").Append(E($"{m.Manufacturer} {m.Model} — {m.WindowsProduct} {m.WindowsRelease}")).Append("</h1>");
        html.Append("<p>").Append(E(m.BundleName)).Append(" · exported ").Append(E(m.CreatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm")))
            .Append(" · ").Append(m.Packages.Count).Append(" packages · ")
            .Append(E(m.PreviousBundle.Length > 0 ? "compared with " + m.PreviousBundle : "first export: everything is to be added")).Append("</p>");
        html.Append("<p><b>").Append(m.Packages.Count(p => p.Change == "ADD")).Append("</b> to add, <b>").Append(m.Removed.Count)
            .Append("</b> to remove, <b>").Append(m.Packages.Count(p => p.Change == "KEEP")).Append("</b> unchanged.</p>");

        foreach (var kind in new[] { "Drivers", "Firmware" })
        {
            var rows = m.Packages.Where(p => p.Kind == kind).ToList();
            if (rows.Count == 0) continue;
            html.Append("<h2>").Append(kind).Append(" (").Append(rows.Count).Append(")</h2><table><tr><th>Change</th><th>Folder</th><th>Version</th><th>Date</th><th>Source</th><th>INF files</th><th>Applies to</th></tr>");
            foreach (var p in rows)
                html.Append("<tr class=\"").Append(p.Change).Append("\"><td>").Append(p.Change).Append("</td><td>").Append(E(p.Folder)).Append("</td><td>").Append(E(p.Version))
                    .Append("</td><td>").Append(E(p.Date?.ToString("yyyy-MM-dd") ?? "")).Append("</td><td>").Append(E(p.Source)).Append("</td><td>")
                    .Append(E(string.Join(", ", p.InfFiles))).Append("</td><td>").Append(E(string.Join(", ", p.AppliesTo))).Append("</td></tr>");
            html.Append("</table>");
        }
        if (m.Removed.Count > 0)
        {
            html.Append("<h2>Remove from SCCM (").Append(m.Removed.Count).Append(")</h2><table><tr><th>Change</th><th>Folder</th><th>Version</th><th>Why</th></tr>");
            foreach (var r in m.Removed)
                html.Append("<tr class=\"REMOVE\"><td>REMOVE</td><td>").Append(E($"{r.Kind}\\{r.Folder}")).Append("</td><td>").Append(E(r.Version)).Append("</td><td>")
                    .Append(E(r.ReplacedBy.Length > 0 ? "replaced by " + r.ReplacedBy : "no longer in the library")).Append("</td></tr>");
            html.Append("</table>");
        }
        html.Append("<h2>Notes</h2><ul>")
            .Append("<li>After copying this folder, run <code>WUDriverKit.Cli verify \"&lt;this folder&gt;\"</code>: it re-hashes every file against manifest.json and checks each package the way Windows does at install.</li>")
            .Append("<li>Path length: the longest file path is ").Append(m.LongestPath).Append(" characters counted from this bundle folder. Explorer, the SCCM import wizard and other Windows tools stop at 260, so the folder this bundle is copied into may be at most <b>").Append(m.PathBudget).Append("</b> characters long (a short share path).</li>")
            .Append("<li>Each folder under Drivers is one driver to import. A device can carry several extensions at once: packages that share a name and differ in version (several “iigd_ext”) are all needed, not old versions.</li>")
            .Append("<li>Firmware packages install like drivers and flash at the next restart.</li>")
            .Append("<li>Windows keeps its own ranking: a package older than the driver already on a device is staged and not used. That is not an import failure.</li>")
            .Append("</ul></body></html>");
        return html.ToString();
    }
}
