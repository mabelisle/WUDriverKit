using WUDriverKit.Library;

namespace WUDriverKit.Capture;

/// <summary>One set of eligibility rules for the installation preview and the installer.</summary>
public sealed class InstallPlan
{
    private InstallPlan(List<DeviceView> ready, List<string> skipped) => (Ready, Skipped) = (ready, skipped);

    public IReadOnlyList<DeviceView> Ready { get; }
    public IReadOnlyList<string> Skipped { get; }
    public int PackageCount => Ready.Select(r => r.Held!.Folder).Distinct(StringComparer.OrdinalIgnoreCase).Count();

    /// <summary>Show the version of the matching INF, not necessarily the package's primary driver.</summary>
    public string Preview => string.Join(Environment.NewLine, Ready.Select(r =>
        $"{r.Name}: {r.Installed?.Version ?? "not installed"} → {r.Library!.Version}\n    {(r.Held!.IsFirmware ? "Firmware" : "Drivers")} / {r.Held.Folder}")
        .Concat(Skipped.Select(reason => $"Skip — {reason}")));

    public static InstallPlan For(IReadOnlyList<DeviceView> rows)
    {
        var ready = new List<DeviceView>();
        var skipped = new List<string>();
        foreach (var row in rows)
        {
            if (row.Held is null) skipped.Add($"{row.Name}: nothing in the library for it");
            else if (row.Installed is not null && !row.Library!.IsNewerThan(row.Installed))
                skipped.Add($"{row.Name}: the laptop already runs {row.Installed.Version}, not older than the library's {row.Library.Version}");
            else ready.Add(row);
        }
        return new InstallPlan(ready, skipped);
    }
}
