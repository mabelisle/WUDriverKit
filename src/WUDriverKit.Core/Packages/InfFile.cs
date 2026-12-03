using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace WUDriverKit.Packages;

/// <summary>Reads the facts WUDriverKit needs from a driver INF: identity and supported hardware IDs.</summary>
public sealed partial class InfFile
{
    private readonly Dictionary<string, List<string>> _sections = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _strings = new(StringComparer.OrdinalIgnoreCase);

    public string FileName { get; }
    public string Provider { get; }
    public string Class { get; }
    public string Version { get; }
    public DateTime? Date { get; }
    public string CatalogFile { get; }

    /// <summary>
    /// The [Version] ExtensionId of an extension INF, as "{GUID}" in upper case; empty for anything else. This, not the
    /// INF's file name, is what Windows identifies an extension by: a device keeps one extension per ExtensionId, all in
    /// force at once, and vendors reuse a file name across IDs (Intel has shipped iigd_ext.inf under at least eight).
    /// </summary>
    public string ExtensionId { get; }

    /// <summary>What tells one extension from another: the file name and, when the INF states one, its ExtensionId.</summary>
    public string ExtensionKey => ExtensionKeyOf(FileName, ExtensionId);

    public static string ExtensionKeyOf(string fileName, string extensionId) =>
        extensionId.Length == 0 ? fileName : fileName + "|" + extensionId;

    /// <summary>Every hardware ID in a models section, with the section decoration it was listed under.</summary>
    public IReadOnlyList<(string HardwareId, string Decoration)> HardwareIds { get; }

    /// <summary>Files the INF expects beside it for x64, as paths relative to the INF's folder.</summary>
    public IReadOnlyList<string> SourceFiles { get; }

    private InfFile(string fileName, string text)
    {
        FileName = fileName;
        ReadSections(text);
        foreach (var line in Section("Strings"))
        {
            var (key, value) = SplitPair(line);
            if (key.Length > 0) _strings[key] = value.Trim().Trim('"');
        }
        var version = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in Section("Version").Select(SplitPair)) version[key] = value;
        Provider = Expand(version.GetValueOrDefault("Provider", ""));
        Class = Expand(version.GetValueOrDefault("Class", ""));
        CatalogFile = Expand(version.GetValueOrDefault("CatalogFile", ""));
        ExtensionId = Guid.TryParse(Expand(version.GetValueOrDefault("ExtensionId", "")), out var extensionId)
            ? extensionId.ToString("B").ToUpperInvariant() : "";
        var driverVer = version.GetValueOrDefault("DriverVer", "").Split(',');
        Date = DateTime.TryParseExact(driverVer[0].Trim(), "MM/dd/yyyy", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var date) ? date : null;
        Version = driverVer.Length > 1 ? driverVer[1].Trim() : "";
        HardwareIds = ReadHardwareIds();
        SourceFiles = ReadSourceFiles();
    }

    public static InfFile Load(string path) => new(Path.GetFileName(path), ReadText(path));

    public static InfFile Parse(string fileName, string text) => new(fileName, text);

    /// <summary>
    /// The DriverVer version, read from the head of the file only: [Version] comes first (line 23-28 in Intel's INFs) and
    /// Intel's IntcDAud.inf is 5 MB. For display; the rest of the INF is not read, so nothing else here is complete.
    /// </summary>
    public static string ReadVersion(string path) => new InfFile(Path.GetFileName(path), ReadText(path, 64 * 1024)).Version;

    public bool Supports(string hardwareId) =>
        HardwareIds.Any(h => h.HardwareId.Equals(hardwareId, StringComparison.OrdinalIgnoreCase));

    private List<(string, string)> ReadHardwareIds()
    {
        var found = new List<(string, string)>();
        foreach (var line in Section("Manufacturer"))
        {
            var parts = SplitPair(line).Value.Split(',').Select(p => p.Trim()).ToArray();
            if (parts.Length == 0 || parts[0].Length == 0) continue;
            var decorations = parts.Length > 1 ? parts[1..] : [""];
            foreach (var decoration in decorations)
            {
                var name = decoration.Length > 0 ? parts[0] + "." + decoration : parts[0];
                foreach (var model in Section(name))
                    foreach (var id in SplitPair(model).Value.Split(',').Skip(1))
                        if (id.Trim().Trim('"') is { Length: > 0 } clean)
                            found.Add((Expand(clean).ToUpperInvariant(), decoration));
            }
        }
        return found.Distinct().ToList();
    }

    private List<string> ReadSourceFiles()
    {
        // diskid = description, [tag-or-cab-file], [unused], [path], [flags], [tag-file]
        // A disk whose second field names a .cab (printer drivers do this) ships its files inside that CAB:
        // Windows setup extracts them, so the CAB is the file to require, not the loose names.
        var diskPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var diskCabs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var section in new[] { "SourceDisksNames", "SourceDisksNames.amd64" })
            foreach (var (disk, value) in Section(section).Select(SplitPair))
            {
                var fields = value.Split(',');
                if (fields.Length > 3) diskPaths[disk] = CleanPath(fields[3]);
                var cab = fields.Length > 1 ? CleanPath(fields[1]) : "";
                if (cab.EndsWith(".cab", StringComparison.OrdinalIgnoreCase)) diskCabs[disk] = cab;
            }

        // A platform section overrides the generic one for the same file name.
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var section in new[] { "SourceDisksFiles", "SourceDisksFiles.amd64" })
            foreach (var (file, value) in Section(section).Select(SplitPair))
            {
                if (file.Length == 0) continue;
                var fields = value.Split(',');
                var disk = fields[0].Trim();
                var diskPath = diskPaths.GetValueOrDefault(disk, "");
                var subdir = fields.Length > 1 ? CleanPath(fields[1]) : "";
                var name = Expand(file);
                files[name] = diskCabs.TryGetValue(disk, out var cab) ? Path.Combine(diskPath, cab) : Path.Combine(diskPath, subdir, name);
            }
        return files.Values.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private string CleanPath(string value)
    {
        var path = Expand(value).Replace('/', '\\').Trim('\\');
        while (path.StartsWith(@".\")) path = path[2..];
        return path == "." ? "" : path;
    }

    private void ReadSections(string text)
    {
        List<string>? current = null;
        foreach (var raw in text.Split('\n'))
        {
            var line = StripComment(raw).Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                var name = line[1..^1].Trim();
                if (!_sections.TryGetValue(name, out current)) _sections[name] = current = [];
            }
            else current?.Add(line);
        }
    }

    private IEnumerable<string> Section(string name) => _sections.GetValueOrDefault(name) ?? [];

    private string Expand(string value) =>
        TokenPattern().Replace(value.Trim().Trim('"'), m => _strings.GetValueOrDefault(m.Groups[1].Value, m.Value));

    private static (string Key, string Value) SplitPair(string line)
    {
        var index = line.IndexOf('=');
        return index < 0 ? ("", line) : (line[..index].Trim(), line[(index + 1)..].Trim());
    }

    private static string StripComment(string line)
    {
        var inQuotes = false;
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '"') inQuotes = !inQuotes;
            else if (line[i] == ';' && !inQuotes) return line[..i];
        }
        return line;
    }

    private static string ReadText(string path, int maxBytes = int.MaxValue)
    {
        byte[] bytes;
        if (maxBytes == int.MaxValue) bytes = File.ReadAllBytes(path);
        else
        {
            using var stream = File.OpenRead(path);
            bytes = new byte[(int)Math.Min(stream.Length, maxBytes)];
            stream.ReadExactly(bytes);
        }
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        // UTF-16 without a BOM shows up as a NUL second byte for ASCII text.
        if (bytes.Length >= 2 && bytes[1] == 0) return Encoding.Unicode.GetString(bytes);
        return Encoding.Latin1.GetString(bytes);
    }

    [GeneratedRegex("%([^%]+)%")]
    private static partial Regex TokenPattern();
}
