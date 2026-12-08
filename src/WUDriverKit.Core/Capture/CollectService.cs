using WUDriverKit.Library;
using WUDriverKit.Packages;
using WUDriverKit.Platform;

namespace WUDriverKit.Capture;

/// <summary>An installed third-party package and how it relates to the present devices.</summary>
public sealed record CollectCandidate(StorePackage Package, List<DeviceRecord> Devices, bool InUse, string Reason)
{
    /// <summary>False when the package arrived with the OS deployment (image, task-sequence driver package, upgrade migration).</summary>
    public bool AddedAfterInstall { get; init; } = true;
}

public sealed record CollectFailure(CollectCandidate Candidate, string Reason);

public sealed record CollectOutcome(List<PackageRecord> Added, List<PackageRecord> AlreadyPresent, List<CollectFailure> Failed);

/// <summary>Copies installed third-party drivers from the Windows driver store into the library.</summary>
public sealed class CollectService(PackageBuilder packages)
{
    private static readonly string[] AttachedClasses = ["Extension"];

    /// <summary>Lists store packages; those in use by a present device are marked, leftovers from old versions are not.</summary>
    /// <summary>Deployment stages its drivers before setup records the install time; allow a little slack after it.</summary>
    public static readonly TimeSpan DeploymentSlack = TimeSpan.FromMinutes(10);

    public static List<CollectCandidate> FindCandidates(IReadOnlyList<StorePackage> store, IReadOnlyList<DeviceRecord> devices,
        DateTime? osInstalledOn = null)
    {
        var candidates = new List<CollectCandidate>();
        foreach (var package in store)
        {
            var bound = devices.Where(d => d.DriverInf.Equals(package.OemInf, StringComparison.OrdinalIgnoreCase)).ToList();
            if (bound.Count > 0)
            {
                candidates.Add(new CollectCandidate(package, bound, true, "in use"));
                continue;
            }
            // Extension INFs attach to a device without becoming its main driver, so match them by hardware ID.
            var attached = AttachedClasses.Contains(package.Inf.Class, StringComparer.OrdinalIgnoreCase)
                ? devices.Where(d => d.HardwareIds.Concat(d.CompatibleIds).Any(package.Inf.Supports)).ToList()
                : [];
            candidates.Add(new CollectCandidate(package, attached, attached.Count > 0,
                attached.Count > 0 ? "extension" : "not used by a present device"));
        }

        // Several versions of one extension can linger in the store; only the newest stays marked. "One extension" is
        // one ExtensionId: INFs that share a file name under different IDs are all in force on the device at once.
        var stale = candidates
            .Where(c => c.InUse && c.Reason == "extension")
            .GroupBy(c => c.Package.Inf.ExtensionKey, StringComparer.OrdinalIgnoreCase)
            .SelectMany(g => { var keep = LibraryTidy.Newest(g, c => c.Package.Inf.Version, c => c.Package.Inf.Date); return g.Where(c => !ReferenceEquals(c, keep)); })
            .ToHashSet();
        return candidates
            .Select(c => stale.Contains(c) ? c with { InUse = false, Reason = "older extension version" } : c)
            .Select(c => c with
            {
                AddedAfterInstall = osInstalledOn is null || c.Package.StagedOn is null
                    || c.Package.StagedOn > osInstalledOn + DeploymentSlack,
            })
            .OrderByDescending(c => c.InUse).ThenBy(c => c.Package.Inf.Class).ThenBy(c => c.Package.Inf.Provider)
            .ToList();
    }

    public CollectOutcome Run(LibraryStore store, IReadOnlyList<CollectCandidate> selected,
        IReadOnlyList<DriverHistoryEntry> history, Action<string> status, CancellationToken cancel = default)
    {
        var outcome = new CollectOutcome([], [], []);
        for (var i = 0; i < selected.Count; i++)
        {
            if (cancel.IsCancellationRequested) break;   // what was saved so far is kept
            var candidate = selected[i];
            var inf = candidate.Package.Inf;
            status($"[{i + 1}/{selected.Count}] {inf.Provider} {inf.Class} {inf.Version} ({inf.FileName})");
            try
            {
                var (package, isNew) = packages.Build(store, SeedFor(candidate, history), candidate.Package.Folder);
                (isNew ? outcome.Added : outcome.AlreadyPresent).Add(package);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log.Detail($"collect failed for {candidate.Package.OemInf} ({inf.FileName}): {ex}");
                outcome.Failed.Add(new CollectFailure(candidate, ex.Message));
            }
        }
        return outcome;
    }

    private static PackageSeed SeedFor(CollectCandidate candidate, IReadOnlyList<DriverHistoryEntry> history)
    {
        var inf = candidate.Package.Inf;
        var first = candidate.Devices.FirstOrDefault();
        var past = FindHistory(inf, history);
        return new PackageSeed
        {
            Source = "DriverStore",
            NameHint = first?.Name ?? "",
            HardwareIdHint = first is null ? "" :
                first.MatchingDeviceId.Length > 0 && inf.Supports(first.MatchingDeviceId) ? first.MatchingDeviceId
                : first.HardwareIds.Concat(first.CompatibleIds).FirstOrDefault(inf.Supports) ?? "",
            Title = past?.Title ?? "",
            TitleSource = past is null ? "" : "WindowsUpdateHistory",
            UpdateId = past?.UpdateId ?? "",
            InstalledOn = candidate.Package.StagedOn,
            AppliesTo = candidate.Devices
                .Select(d => new PackageDevice { Name = d.Name, InstanceId = d.InstanceId, InstalledVersion = d.DriverVersion })
                .ToList(),
        };
    }

    /// <summary>A history title names the provider and ends with the version: "Intel Corporation Display Driver Update (32.0.101.7085)".</summary>
    internal static DriverHistoryEntry? FindHistory(InfFile inf, IReadOnlyList<DriverHistoryEntry> history)
    {
        if (inf.Version.Length == 0 || inf.Provider.Length == 0) return null;
        var providerWord = inf.Provider.Split(' ', ',')[0];
        var matches = history
            .Where(h => h.Title.Contains(inf.Version, StringComparison.OrdinalIgnoreCase)
                     && h.Title.Contains(providerWord, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var byClass = matches.Where(h => h.Title.Contains(inf.Class, StringComparison.OrdinalIgnoreCase)).ToList();
        var pool = byClass.Count > 0 ? byClass : matches;
        return pool.Select(h => h.Title).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1 ? pool[0] : null;
    }

    private static Version ParseVersion(string value) => Version.TryParse(value, out var v) ? v : new Version(0, 0);
}
