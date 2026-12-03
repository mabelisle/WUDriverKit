using WUDriverKit.Library;

namespace WUDriverKit.Packages;

public sealed record Superseded(PackageRecord Package, PackageRecord ReplacedBy);

public sealed record Overlap(PackageRecord First, PackageRecord Second, List<string> SharedInfs);

public sealed record TidyOutcome(List<Superseded> Superseded, List<Overlap> Overlaps);

/// <summary>Keeps the library's active set free of redundant packages.</summary>
public static class LibraryTidy
{
    public static TidyOutcome Run(LibraryStore store)
    {
        Refresh(store);
        // Compatible IDs too: a generic package serves a device through one, and retiring it needs a replacement that does as well.
        var deviceIds = store.LoadDevices().SelectMany(d => d.HardwareIds.Concat(d.CompatibleIds)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var packages = store.LoadPackages();
        var superseded = FindSuperseded(packages, deviceIds);
        foreach (var entry in superseded)
        {
            store.Supersede(entry.Package, entry.ReplacedBy);
            Log.Detail($"superseded '{entry.Package.Folder}' by '{entry.ReplacedBy.Folder}'");
        }
        var gone = superseded.Select(s => s.Package.Folder).ToHashSet();
        return new TidyOutcome(superseded, FindOverlaps(packages.Where(p => !gone.Contains(p.Folder)).ToList(), deviceIds));
    }

    /// <summary>Fills in facts that older package records lack and renames folders saved under an older naming scheme.</summary>
    public static void Refresh(LibraryStore store)
    {
        foreach (var package in store.LoadPackages())
        {
            var parent = store.PathOf(package.IsFirmware ? "Firmware" : "Drivers");
            var folder = Path.Combine(parent, package.Folder);
            var updated = package;
            // Records written before extensions were told apart by ExtensionId: reread the INFs, or two extensions that
            // share a file name would look like two versions of one and the older would be retired.
            var extensionIdUnread = package.Infs.Any(i => i.IsExtension && i.ExtensionId.Length == 0) && Directory.Exists(folder)
                && Directory.GetFiles(folder, "*.inf", SearchOption.AllDirectories).Select(InfFile.Load).Any(i => i.ExtensionId.Length > 0);
            if (package.Fingerprint.Length == 0 || package.Infs.Count == 0 || package.Infs.All(i => i.HardwareIds.Count == 0) || extensionIdUnread)
                updated = updated with
                {
                    Fingerprint = PackageBuilder.Fingerprint(folder),
                    Infs = Directory.GetFiles(folder, "*.inf", SearchOption.AllDirectories)
                        .Select(InfFile.Load).Select(PackageBuilder.ToPackageInf).ToList(),
                };

            var expected = PackageBuilder.FolderName(updated);
            if (expected != updated.Folder && !Directory.Exists(Path.Combine(parent, expected)))
            {
                PackageBuilder.Retry(() => Directory.Move(folder, Path.Combine(parent, expected)));
                Log.Detail($"renamed package '{updated.Folder}' -> '{expected}'");
                updated = updated with { Folder = expected };
            }
            if (!ReferenceEquals(updated, package)) store.SavePackage(updated);
        }
    }

    /// <summary>
    /// A package is superseded when another one carries every one of its INFs at the same or a newer version,
    /// is strictly better somewhere, and still supports the hardware IDs this model has.
    /// </summary>
    public static List<Superseded> FindSuperseded(IReadOnlyList<PackageRecord> packages, IReadOnlySet<string> deviceIds)
    {
        var result = new List<Superseded>();

        // The same build stored twice: keep the one added first.
        foreach (var copies in packages.Where(p => p.Fingerprint.Length > 0).GroupBy(p => p.Fingerprint).Where(g => g.Count() > 1))
        {
            var kept = copies.OrderBy(p => p.AddedUtc).First();
            result.AddRange(copies.Where(p => !ReferenceEquals(p, kept)).Select(p => new Superseded(p, kept)));
        }
        var duplicates = result.Select(r => r.Package).ToHashSet();

        foreach (var candidate in packages.Where(p => p.Infs.Count > 0 && !duplicates.Contains(p)))
        {
            var replacement = packages
                .Where(other => !ReferenceEquals(other, candidate) && !duplicates.Contains(other) && Covers(other, candidate, deviceIds))
                // Two packages can never supersede each other: the replacement must not itself be covered back.
                .Where(other => !Covers(candidate, other, deviceIds))
                .ToList();
            var best = Newest(replacement, other => other.Infs.Max(i => i.Version) ?? "", other => other.Infs.Max(i => RealDate(i.Date)));
            if (best is not null) result.Add(new Superseded(candidate, best));
        }
        // Never retire a package in favour of one that is being retired itself.
        var retiring = result.Select(r => r.Package).ToHashSet();
        return result.Where(r => !retiring.Contains(r.ReplacedBy)).ToList();
    }

    /// <summary>Packages that share an INF for hardware this model has, without one fully replacing the other.</summary>
    public static List<Overlap> FindOverlaps(IReadOnlyList<PackageRecord> packages, IReadOnlySet<string> deviceIds)
    {
        var overlaps = new List<Overlap>();
        for (var i = 0; i < packages.Count; i++)
            for (var j = i + 1; j < packages.Count; j++)
            {
                // The same extension file name under another ExtensionId is another extension, not an overlap.
                var shared = packages[i].Infs.Where(f => packages[j].Infs.Any(g => SameInf(f, g))).Select(f => f.FileName).ToList();
                if (shared.Count == 0) continue;
                if (!RelevantIds(packages[i], deviceIds).Overlaps(RelevantIds(packages[j], deviceIds))) continue;
                overlaps.Add(new Overlap(packages[i], packages[j], shared));
            }
        return overlaps;
    }

    private static bool Covers(PackageRecord newer, PackageRecord older, IReadOnlySet<string> deviceIds)
    {
        var strictlyBetter = newer.Infs.Count > older.Infs.Count;
        foreach (var inf in older.Infs)
        {
            var match = newer.Infs.FirstOrDefault(n => SameInf(n, inf));
            if (match is null) return false;
            var comparison = CompareAge(match, inf);
            if (comparison < 0) return false;
            if (comparison > 0) strictlyBetter = true;
        }
        // Many unrelated packages reuse an INF name (every firmware package ships "firmware.inf"):
        // the newer package must also support the hardware the older one serves on this model.
        return strictlyBetter && RelevantIds(older, deviceIds).IsSubsetOf(newer.SupportedHardwareIds.ToHashSet(StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The same INF in two packages: the same file name and, for extensions, the same ExtensionId. Windows keeps one
    /// extension per ExtensionId on a device, so iigd_ext.inf under another ID is a different extension that a newer
    /// iigd_ext.inf does not replace (retiring it left Windows Update installing seven of them on a fresh laptop).
    /// </summary>
    private static bool SameInf(PackageInf a, PackageInf b) =>
        a.FileName.Equals(b.FileName, StringComparison.OrdinalIgnoreCase)
        && a.ExtensionId.Equals(b.ExtensionId, StringComparison.OrdinalIgnoreCase);

    private static HashSet<string> RelevantIds(PackageRecord package, IReadOnlySet<string> deviceIds)
    {
        var present = package.SupportedHardwareIds.Where(deviceIds.Contains).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return present.Count > 0 ? present : package.SupportedHardwareIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Windows ranks drivers by date first and version second; vendors do renumber (10.0.26100.x then 1.0.4.x).</summary>
    public static int CompareAge(PackageInf a, PackageInf b) => CompareAge(a.Version, a.Date, b.Version, b.Date);

    /// <summary>
    /// Date first, then version, as Windows ranks drivers; but a placeholder date is no date. Intel dates its chipset
    /// INFs 1968-07-18 or 1970-01-01 on purpose (so they never displace another driver), and comparing those against a
    /// real date made 10.1.1.38 (2016) "newer" than 10.1.7.4 (1968) on the Edge Gateway 5200; the user's rule
    /// (2026-09-23): such a date is blank, and the version decides.
    /// </summary>
    public static int CompareAge(string versionA, DateTime? dateA, string versionB, DateTime? dateB)
    {
        if (RealDate(dateA) is { } first && RealDate(dateB) is { } second && first.Date != second.Date) return first.CompareTo(second);
        return ParseVersion(versionA).CompareTo(ParseVersion(versionB));
    }

    /// <summary>The date, or null when it is a placeholder (before 2000: no driver for a current Windows is that old).</summary>
    public static DateTime? RealDate(DateTime? date) => date is { Year: >= 2000 } d ? d : null;

    /// <summary>
    /// The item that no other beats under <see cref="CompareAge"/>, the first on a tie. A pairwise pick, not a sort: with
    /// placeholder dates the rule is not a total order (a dated item is compared by date to one item and by version to
    /// another), so sorting by date then version would put every 1968-dated package last.
    /// </summary>
    public static T? Newest<T>(IEnumerable<T> items, Func<T, string> version, Func<T, DateTime?> date)
    {
        T? best = default;
        var any = false;
        foreach (var item in items)
        {
            if (!any || CompareAge(version(item), date(item), version(best!), date(best!)) > 0) (best, any) = (item, true);
        }
        return best;
    }

    private static Version ParseVersion(string value) => Version.TryParse(value, out var v) ? v : new Version(0, 0);
}
