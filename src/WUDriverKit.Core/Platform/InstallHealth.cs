using Microsoft.Win32;

namespace WUDriverKit.Platform;

/// <summary>Read-only advisories. Neither the disk threshold nor the two restart markers prove readiness.</summary>
public sealed record InstallHealth(string Space, string Restart)
{
    private const long GiB = 1024L * 1024 * 1024;

    public static InstallHealth Read() => Read(
        () => new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory)!).AvailableFreeSpace,
        path =>
        {
            using var key = Registry.LocalMachine.OpenSubKey(path);
            return key is not null;
        });

    internal static InstallHealth Read(Func<long> availableBytes, Func<string, bool> markerExists)
    {
        var free = Probe(availableBytes);
        var servicing = Probe(() => markerExists(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending"));
        var update = Probe(() => markerExists(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired"));
        var space = free is null ? "System drive space unknown."
            : $"{(free < 2 * GiB ? "Low space: " : "")}{free.Value / (double)GiB:0.0} GiB available on the system drive.";
        var restart = servicing == true || update == true ? "Windows restart pending. Restart before installing if possible."
            : servicing is null || update is null ? "Pending restart status unknown." : "No pending restart detected by Windows Update or servicing.";
        return new InstallHealth(space, restart);
    }

    private static T? Probe<T>(Func<T> read) where T : struct
    {
        try { return read(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }
}
