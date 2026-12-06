using WUDriverKit.Library;
using WUDriverKit.Packages;
using WUDriverKit.WindowsUpdate;

namespace WUDriverKit.Capture;

public enum CheckVerdict { NewerAvailable, NotInLibrary, UpToDate }

/// <summary>One device (base driver or its extension) compared three ways: installed, held in the library, newest published.</summary>
public sealed record CheckRow
{
    public string DeviceName { get; init; } = "";
    public string InstanceId { get; init; } = "";
    public string Kind { get; init; } = "";
    public string InstalledVersion { get; init; } = "";
    public DateTime? InstalledDate { get; init; }
    public string HeldFolder { get; init; } = "";
    public string HeldVersion { get; init; } = "";
    public DateTime? HeldDate { get; init; }
    public PublishedDriver Newest { get; init; } = new();
    public CheckVerdict Verdict { get; init; }
    /// <summary>The library holds a newer build than the laptop was running at its last scan.</summary>
    public bool HeldNewerThanInstalled { get; init; }
}

public sealed record CheckResult
{
    public DateTime CheckedUtc { get; init; }
    public int DevicesQueried { get; init; }
    public int DriversPublished { get; init; }
    public List<CheckRow> Rows { get; init; } = [];
    public List<string> DevicesWithoutPublishedDriver { get; init; } = [];
}

/// <summary>Compares what Windows Update publishes for the library's hardware with what the library holds.</summary>
public static class CheckService
{
    /// <summary>Compares published driver offers against the devices and packages in the library.</summary>
    /// <param name="retired">Packages in History\Superseded: an update downloaded once and retired is known, not missing.</param>
    public static CheckResult Compare(IReadOnlyList<DeviceRecord> devices, IReadOnlyList<PackageRecord> packages,
        IReadOnlyList<PublishedDriver> published, IReadOnlyList<PackageRecord>? retired = null)
    {
        var rows = new List<CheckRow>();
        var covered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var device in devices.Where(d => d.HardwareIds.Count > 0))
        {
            var ids = device.HardwareIds.Concat(device.CompatibleIds).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var mine = published.Where(p => p.HardwareIds.Any(ids.Contains)).ToList();
            if (mine.Count == 0) continue;
            covered.Add(device.InstanceId);

            // A device has one base driver and any number of extensions, all in force at once. Windows tells extensions
            // apart by the ExtensionId inside the INF, which the service does not state: neither the driver model nor the
            // file name does it (eight iigd_ext.inf, all published as "Intel(R) UHD Graphics", are eight extensions and
            // Windows Update installs every one). So each published extension is a row of its own.
            rows.AddRange(mine.Where(p => IsExtension(p.Class)).Select(p => ExtensionRow(device, ids, p, packages, retired ?? [])));

            if (mine.Where(p => !IsExtension(p.Class)).ToList() is { Count: > 0 } drivers)
            {
                var newest = LibraryTidy.Newest(drivers, p => p.Version, p => p.Date)!;
                // Per INF, as the rows do: a graphics package bundles an extension INF for the audio bus, which does not
                // make it the bus's base driver. Packages saved before INFs carried their own IDs fall back to the
                // package's class and flat ID list. Compatible IDs count: a chipset INF lists PCI\VEN_x&DEV_y.
                var held = LibraryTidy.Newest(Candidates(packages, device, ids, wantExtension: false), p => p.Version, p => p.Date);

                var verdict = held is null ? CheckVerdict.NotInLibrary
                    : held.UpdateIds.Contains(newest.UpdateId, StringComparer.OrdinalIgnoreCase) ? CheckVerdict.UpToDate
                    : LibraryTidy.CompareAge(newest.Version, newest.Date, held.Version, held.Date) > 0 ? CheckVerdict.NewerAvailable
                    : CheckVerdict.UpToDate;

                rows.Add(new CheckRow
                {
                    DeviceName = device.Name,
                    InstanceId = device.InstanceId,
                    Kind = "Driver",
                    InstalledVersion = device.DriverVersion,
                    InstalledDate = device.DriverDate,
                    HeldFolder = held?.Folder ?? "",
                    HeldVersion = held?.Version ?? "",
                    HeldDate = held?.Date,
                    Newest = newest,
                    Verdict = verdict,
                    HeldNewerThanInstalled = held is not null && device.DriverVersion.Length > 0
                        && LibraryTidy.CompareAge(held.Version, held.Date, device.DriverVersion, device.DriverDate) > 0,
                });
            }
        }

        return new CheckResult
        {
            CheckedUtc = DateTime.UtcNow,
            DevicesQueried = devices.Count(d => d.HardwareIds.Count > 0),
            DriversPublished = published.Count,
            Rows = rows.OrderBy(r => r.Verdict).ThenBy(r => r.Newest.Class).ThenBy(r => r.DeviceName).ToList(),
            DevicesWithoutPublishedDriver = devices
                .Where(d => d.HardwareIds.Count > 0 && !covered.Contains(d.InstanceId))
                .Select(d => d.Name).Distinct().Order().ToList(),
        };
    }

    /// <summary>The held packages with an INF of the right kind (base driver or extension) for one of the device's IDs.</summary>
    private static IEnumerable<PackageRecord> Candidates(IReadOnlyList<PackageRecord> packages, DeviceRecord device, HashSet<string> ids, bool wantExtension)
    {
        var applies = (PackageRecord p) => p.AppliesTo.Any(a => a.InstanceId.Equals(device.InstanceId, StringComparison.OrdinalIgnoreCase));
        return packages.Where(p => p.Infs.Any(i => i.HardwareIds.Count > 0)
            ? p.Infs.Any(i => i.IsExtension == wantExtension && i.HardwareIds.Any(ids.Contains)) || (!wantExtension && !IsExtension(p.Class) && applies(p))
            : IsExtension(p.Class) == wantExtension && (applies(p) || p.SupportedHardwareIds.Any(ids.Contains)));
    }

    /// <summary>
    /// One published extension against the library. It is held when a package carries its update ID or the very same
    /// version; known when it was downloaded before and retired by a newer build of the same ExtensionId; a newer build
    /// when it beats everything held under its driver model; and otherwise an extension the library has never seen.
    /// An older version under a model that is already held is not "old": it may be another ExtensionId, which only the
    /// INF inside the download can tell, so it is reported as missing rather than assumed covered.
    /// </summary>
    private static CheckRow ExtensionRow(DeviceRecord device, HashSet<string> ids, PublishedDriver published,
        IReadOnlyList<PackageRecord> packages, IReadOnlyList<PackageRecord> retired)
    {
        var candidates = Candidates(packages, device, ids, wantExtension: true).ToList();
        bool Carries(PackageRecord p) => p.UpdateIds.Contains(published.UpdateId, StringComparer.OrdinalIgnoreCase);
        bool SameVersion(PackageRecord p) => ParseVersion(published.Version) is var v && v != new Version(0, 0)
            && (p.Infs.Any(i => i.IsExtension && ParseVersion(i.Version) == v) || ParseVersion(p.Version) == v);

        var held = candidates.FirstOrDefault(Carries) ?? candidates.FirstOrDefault(SameVersion);
        var verdict = CheckVerdict.UpToDate;
        if (held is null && retired.FirstOrDefault(Carries) is { } past)
            held = packages.FirstOrDefault(p => p.Folder.Equals(past.SupersededBy, StringComparison.OrdinalIgnoreCase)) ?? past;
        else if (held is null)
        {
            var newestOfModel = LibraryTidy.Newest(candidates.Where(p => p.PublishedModels.Contains(published.Model, StringComparer.OrdinalIgnoreCase)), p => p.Version, p => p.Date);
            var newer = newestOfModel is not null && LibraryTidy.CompareAge(published.Version, published.Date, newestOfModel.Version, newestOfModel.Date) > 0;
            held = newer ? newestOfModel : null;
            verdict = newer ? CheckVerdict.NewerAvailable : CheckVerdict.NotInLibrary;
        }

        return new CheckRow
        {
            DeviceName = device.Name, InstanceId = device.InstanceId, Kind = "Extension",
            HeldFolder = held?.Folder ?? "", HeldVersion = held?.Version ?? "", HeldDate = held?.Date,
            Newest = published, Verdict = verdict,
        };
    }

    private static bool IsExtension(string driverClass) => driverClass.Equals("Extension", StringComparison.OrdinalIgnoreCase);

    private static Version ParseVersion(string value) => Version.TryParse(value, out var v) ? v : new Version(0, 0);
}
