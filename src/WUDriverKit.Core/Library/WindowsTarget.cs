using System.Globalization;
using System.Text.RegularExpressions;

namespace WUDriverKit.Library;

/// <summary>
/// The Windows product a library targets, derived from the saved build number and installation type (never asked):
/// "Win11 24H2", "Win10 22H2", "Server2022 21H2". Windows 10, Windows 11 and the Servers share DisplayVersion values
/// (Server 2022 reports 21H2, Windows 10 reports 22H2), so the release alone does not name the product; and
/// ProductName still says "Windows 10" on Windows 11, so the build number is what tells them apart.
/// </summary>
public sealed record WindowsTarget(string Product, string Label, string Release, string Build, bool IsServer)
{
    public static WindowsTarget For(LibraryInfo info) => For(info.WindowsBuild, info.WindowsRelease, info.InstallationType);

    public static WindowsTarget For(string build, string release, string installationType = "")
    {
        var number = int.TryParse(build, out var n) ? n : 0;
        // Build 20348 exists only as Server 2022 (Windows 10 21H2 is 19044): a library scanned before the installation type
        // was recorded (the Edge Gateway 5200) is still recognised. 17763 and 26100 are shared with client releases and stay Client.
        var server = installationType.Equals("Server", StringComparison.OrdinalIgnoreCase) || (installationType.Length == 0 && number == 20348);
        var (product, label) = server
            ? ServerProduct(number)
            : number is 0 or >= 22000 ? ("Win11", "Windows 11") : ("Win10", "Windows 10");
        return new WindowsTarget(product, label, release, build, server);
    }

    private static (string Product, string Label) ServerProduct(int build) => build switch
    {
        >= 26100 => ("Server2025", "Windows Server 2025"),
        >= 20348 => ("Server2022", "Windows Server 2022"),
        >= 17763 => ("Server2019", "Windows Server 2019"),
        _ => ("Server", "Windows Server"),
    };

    /// <summary>"Windows 11 24H2", for headlines and reports.</summary>
    public string Description => Release.Length > 0 ? $"{Label} {Release}" : Label;

    private static readonly string[] Releases = ["25H2", "24H2", "23H2", "22H2", "21H2"];

    /// <summary>
    /// The words that narrow a Catalog hardware-ID search: the library's release and the one before it, whatever the
    /// product (an entry tagged "24H2 and later" covers 25H2 without containing the word). The user's rule (2026-09-23):
    /// Server 2022 runs the Windows 10/11 21H2 drivers, and product words ("Server 2019", "Vibranium") hid the Edge
    /// Gateway 5200's chipset drivers, while "PCI\VEN_8086&DEV_1911 21H2" found the very version installed there.
    /// </summary>
    public IReadOnlyList<string> CatalogWords => ReleaseWords().ToList();

    /// <summary>The word that marks an entry as published for this very release; breaks ties between same-age entries.</summary>
    public string PreferredWord => CatalogWords.Count > 0 ? CatalogWords[0] : "";

    // "Windows - Client, version 21H2" is the Catalog's first label for Windows 11 21H2 (seen 2026-09-23 on a Realtek entry);
    // "Windows - Server, version 21H2" is Server 2022's (seen 2026-10-08 on the I225-IT's 1.1.4.45).
    private static readonly Regex ReleaseTag = new(@"Windows (?:11 |- )(?:Client(?: S)?|Server), version (\d\d)H(\d)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Whether a Catalog entry's Products column covers this library: only the release number matters. An entry whose
    /// every "version XXHY and later" tag is newer than the library's release is not a candidate (a 25H2 build seen from
    /// 24H2, a Windows 11 24H2 build seen from Windows 10 22H2, a Server 24H2 build seen from Server 2022). Windows 10 and
    /// older Server tags ("version 1809", "Vibranium", "Creators Update", "Windows Server 2019 and later") are never a
    /// reason to drop an entry, and neither is a column with no recognisable tag.
    /// </summary>
    public bool Applies(string products)
    {
        var tags = ReleaseTag.Matches(products).Select(m => int.Parse(m.Groups[1].Value) * 10 + int.Parse(m.Groups[2].Value)).ToList();
        return tags.Count == 0 || tags.Any(v => v <= ReleaseNumber(Release));
    }

    /// <summary>
    /// The entry is published for a Server ("Windows - Server, version 21H2", "Windows Server 2019 and later"). On a Server
    /// library such an entry ranks above a client one (the user's choice, 2026-10-08): the I225-IT's client-tagged 2.1.5.x
    /// lists the device for build 22000 and up only, while the Server-tagged 1.1.4.45 installs on Server 2022.
    /// </summary>
    public static bool IsServerEntry(string products) => ServerTag.IsMatch(products);

    private static readonly Regex ServerTag = new(@"\bWindows(?: -)? Server\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // NT[architecture][.major[.minor[.productType[.suiteMask[.build]]]]], the TargetOSVersion of an INF models section.
    // The product type comes in decimal ("1") or hex ("0x0000003"); both are in this PC's driver store.
    private static readonly Regex Decoration = new(@"^NT(?<arch>[A-Za-z0-9]*)(?:\.(?<major>\d*)(?:\.(?<minor>\d*)(?:\.(?<type>0x[0-9A-Fa-f]+|\d*)(?:\.(?<suite>[0-9A-Fa-fx]*)(?:\.(?<build>\d*))?)?)?)?)?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Whether Windows on this library's machine (x64, its build, client or server) would use an INF models section with
    /// this decoration. Only a decoration that names another architecture, a later Windows version, another product type
    /// (1 workstation, 3 server) or a higher build rules a section out; an undecorated or unrecognised one never does.
    /// </summary>
    public bool InstallsUnder(string decoration)
    {
        var m = Decoration.Match(decoration.Trim());
        if (!m.Success) return true;
        var arch = m.Groups["arch"].Value;
        if (arch.Length > 0 && !arch.Equals("amd64", StringComparison.OrdinalIgnoreCase)) return false;
        var major = int.TryParse(m.Groups["major"].Value, out var ma) ? ma : 0;
        var minor = int.TryParse(m.Groups["minor"].Value, out var mi) ? mi : 0;
        if (major > 10 || (major == 10 && minor > 0)) return false;
        var typeText = m.Groups["type"].Value;
        var hasType = typeText.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? int.TryParse(typeText[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var type)
            : int.TryParse(typeText, out type);
        if (hasType && type != (IsServer ? 3 : 1)) return false;
        return !(int.TryParse(m.Groups["build"].Value, out var minimum) && int.TryParse(Build, out var build) && build > 0 && minimum > build);
    }

    /// <summary>"24H2" → 242; unknown → the largest, so an unrecognised release rejects nothing.</summary>
    private static int ReleaseNumber(string release)
    {
        var m = Regex.Match(release, @"^(\d\d)H(\d)$", RegexOptions.IgnoreCase);
        return m.Success ? int.Parse(m.Groups[1].Value) * 10 + int.Parse(m.Groups[2].Value) : int.MaxValue;
    }

    private IEnumerable<string> ReleaseWords()
    {
        if (Release.Length == 0) yield break;
        var index = Array.FindIndex(Releases, r => r.Equals(Release, StringComparison.OrdinalIgnoreCase));
        if (index < 0) { yield return Release; yield break; }
        foreach (var word in Releases.Skip(index).Take(2)) yield return word;
    }
}
