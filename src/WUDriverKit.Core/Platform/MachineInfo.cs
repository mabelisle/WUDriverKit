using Microsoft.Win32;
using WUDriverKit.Library;

namespace WUDriverKit.Platform;

public interface IMachineInfo
{
    LibraryInfo Detect();
}

public sealed class MachineInfo : IMachineInfo
{
    public LibraryInfo Detect()
    {
        using var bios = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
        using var windows = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
        using var system = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\SystemInformation");
        var release = windows?.GetValue("DisplayVersion") as string ?? "";
        return new LibraryInfo
        {
            Manufacturer = ShortManufacturer(bios?.GetValue("SystemManufacturer") as string ?? "Unknown"),
            Model = (bios?.GetValue("SystemProductName") as string ?? "Unknown").Trim(),
            WindowsRelease = release,
            WindowsBuild = windows?.GetValue("CurrentBuild") as string ?? "",
            TargetRelease = release,
            InstallationType = windows?.GetValue("InstallationType") as string ?? "",
            Edition = windows?.GetValue("EditionID") as string ?? "",
            CreatedUtc = DateTime.UtcNow,
            ToolVersion = typeof(MachineInfo).Assembly.GetName().Version?.ToString(3) ?? "",
            MachineName = Environment.MachineName,
            ComputerHardwareIds = (system?.GetValue("ComputerHardwareIds") as string[] ?? [])
                .Select(id => id.Trim('{', '}').ToLowerInvariant()).Where(id => id.Length > 0).ToList(),
        };
    }

    /// <summary>When Windows setup finished on this machine (local time), or null if unknown.</summary>
    public static DateTime? OsInstalledOn()
    {
        using var windows = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
        return windows?.GetValue("InstallDate") is int seconds
            ? DateTimeOffset.FromUnixTimeSeconds((uint)seconds).LocalDateTime
            : null;
    }

    internal static string ShortManufacturer(string name)
    {
        var trimmed = name.Trim();
        foreach (var suffix in new[] { " Inc.", " Inc", " Corporation", " Corp.", " Co., Ltd." })
            if (trimmed.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return trimmed[..^suffix.Length].Trim();
        return trimmed;
    }
}
