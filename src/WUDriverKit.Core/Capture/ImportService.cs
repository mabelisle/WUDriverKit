using WUDriverKit.Library;
using WUDriverKit.Packages;

namespace WUDriverKit.Capture;

/// <summary>
/// Adds drivers the user already has on disk (a vendor download, extracted) to the library. Each driver goes through
/// the same package pipeline as a download: copied byte for byte, verified, refused when it cannot install.
/// </summary>
public sealed class ImportService(PackageBuilder packages)
{
    /// <summary>The package's recorded source.</summary>
    public const string Source = "Folder";

    /// <summary>
    /// The drivers under a folder: every topmost folder that holds an INF, with its whole subtree (INFs reference
    /// files such as x64\driver.sys, so the subfolders belong to the driver). A folder without an INF is looked into,
    /// which is how a folder of several extracted drivers gives one package each.
    /// </summary>
    public static List<string> FindDriverFolders(string folder)
    {
        var found = new List<string>();
        var pending = new Stack<string>();
        pending.Push(folder);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            try
            {
                if (Directory.EnumerateFiles(current, "*.inf").Any(IsDriverInf))
                {
                    found.Add(current);
                    continue;
                }
                foreach (var sub in Directory.EnumerateDirectories(current)) pending.Push(sub);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                Log.Detail($"import: cannot read {current}: {ex.Message}");
            }
        }
        found.Sort(StringComparer.OrdinalIgnoreCase);
        return found;
    }

    /// <summary>autorun.inf at the root of a vendor disc is not a driver; taking it for one would make the whole disc one package.</summary>
    private static bool IsDriverInf(string path) =>
        !Path.GetFileName(path).Equals("autorun.inf", StringComparison.OrdinalIgnoreCase);

    /// <summary>Imports every driver found under the folder that serves one of the library's devices.</summary>
    /// <remarks>
    /// A driver for none of the library's devices is skipped, not added: the library is one model's, its rows are that
    /// model's devices, and a package no row shows would still be exported.
    /// </remarks>
    public ActionOutcome Run(LibraryStore store, string folder, Action<string> status, CancellationToken cancel = default)
    {
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var library = Path.TrimEndingDirectorySeparator(Path.GetFullPath(store.Root));
        if (IsInside(folder, library) || IsInside(library, folder))
            throw new InvalidOperationException("Choose a folder outside the library: its own packages are already in it.");
        if (!Directory.Exists(folder)) throw new DirectoryNotFoundException($"Folder not found: {folder}");

        status($"Looking for drivers in {folder}...");
        var folders = FindDriverFolders(folder);
        if (folders.Count == 0)
            throw new InvalidOperationException(
                $"No driver found in {folder}: there is no .inf file in it or in its subfolders. A vendor's .exe, .zip or .cab has to be extracted first.");

        var devices = store.LoadDevices();
        var outcome = new ActionOutcome([], [], [], []);
        for (var i = 0; i < folders.Count; i++)
        {
            if (cancel.IsCancellationRequested) break;   // what was imported so far is kept
            var payload = folders[i];
            var label = payload.Equals(folder, StringComparison.OrdinalIgnoreCase) ? Path.GetFileName(folder) : Path.GetRelativePath(folder, payload);
            status($"[{i + 1}/{folders.Count}] {label}");
            try
            {
                var infs = Directory.GetFiles(payload, "*.inf", SearchOption.AllDirectories).Where(IsDriverInf).Select(InfFile.Load).ToList();
                var matched = devices.Where(d => d.HardwareIds.Concat(d.CompatibleIds).Any(id => infs.Any(inf => inf.Supports(id)))).ToList();
                if (matched.Count == 0)
                {
                    outcome.Skipped.Add($"{label}: for none of this library's devices ({string.Join(", ", infs.Select(inf => $"{inf.FileName} {inf.Version}"))})");
                    continue;
                }
                var (package, isNew) = packages.Build(store, SeedFor(label, matched, infs, devices), payload);
                (isNew ? outcome.Added : outcome.AlreadyPresent).Add(package);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log.Detail($"import failed for {payload}: {ex}");
                outcome.Failed.Add((label, ex.Message));
            }
        }
        return outcome;
    }

    private static PackageSeed SeedFor(string label, List<DeviceRecord> matched, List<InfFile> infs, IReadOnlyList<DeviceRecord> devices)
    {
        var first = matched[0];
        bool Supported(string id) => infs.Any(inf => inf.Supports(id));
        return new PackageSeed
        {
            Source = Source,
            NameHint = matched.Count == 1 ? first.Name : "",
            // The ID Windows bound the installed driver with, when this driver lists it too; else the device's first listed ID.
            HardwareIdHint = first.MatchingDeviceId.Length > 0 && Supported(first.MatchingDeviceId) ? first.MatchingDeviceId
                : first.HardwareIds.Concat(first.CompatibleIds).First(Supported),
            AppliesTo = matched.Select(PackageSeed.ToPackageDevice).ToList(),
            PresentDevices = devices,
        };
    }

    private static bool IsInside(string path, string parent) =>
        path.Equals(parent, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
}
