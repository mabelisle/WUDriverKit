namespace WUDriverKit.Library;

/// <summary>What changed between two device scans of the same machine.</summary>
public sealed record ScanDiff(List<DeviceRecord> Added, List<DeviceRecord> Removed, List<(DeviceRecord Before, DeviceRecord After)> DriverChanged)
{
    public bool IsEmpty => Added.Count == 0 && Removed.Count == 0 && DriverChanged.Count == 0;

    public static ScanDiff Between(IReadOnlyList<DeviceRecord> before, IReadOnlyList<DeviceRecord> after)
    {
        var old = before.ToDictionary(d => d.InstanceId, StringComparer.OrdinalIgnoreCase);
        var now = after.ToDictionary(d => d.InstanceId, StringComparer.OrdinalIgnoreCase);
        var changed = after
            .Where(d => old.TryGetValue(d.InstanceId, out var was)
                        && (!was.DriverVersion.Equals(d.DriverVersion, StringComparison.OrdinalIgnoreCase)
                            || !was.DriverInf.Equals(d.DriverInf, StringComparison.OrdinalIgnoreCase)
                            || was.ProblemCode != d.ProblemCode))
            .Select(d => (old[d.InstanceId], d)).ToList();
        return new ScanDiff(
            after.Where(d => !old.ContainsKey(d.InstanceId)).ToList(),
            before.Where(d => !now.ContainsKey(d.InstanceId)).ToList(),
            changed);
    }

    /// <summary>One line per change, for the log; a single line when nothing changed.</summary>
    public static IEnumerable<string> Describe(IReadOnlyList<DeviceRecord> before, IReadOnlyList<DeviceRecord> after)
    {
        var diff = Between(before, after);
        if (diff.IsEmpty)
        {
            yield return "No device or driver changes since the previous scan.";
            yield break;
        }
        yield return $"Since the previous scan: {diff.Added.Count} device(s) appeared, {diff.Removed.Count} disappeared, {diff.DriverChanged.Count} changed driver.";
        foreach (var d in diff.Added) yield return $"  + {Label(d)}  {Driver(d)}";
        foreach (var d in diff.Removed) yield return $"  - {Label(d)}  {Driver(d)}";
        foreach (var (was, now) in diff.DriverChanged) yield return $"  ~ {Label(now)}  {Driver(was)}  ->  {Driver(now)}";

        static string Label(DeviceRecord d) => d.Name.Length > 0 ? d.Name : d.InstanceId;
        static string Driver(DeviceRecord d) =>
            d.HasProblem ? $"problem code {d.ProblemCode}"
            : d.DriverVersion.Length == 0 ? "no driver"
            : $"{d.DriverVersion} ({d.DriverInf})";
    }
}
