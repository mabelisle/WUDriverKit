using System.Diagnostics;
using WUDriverKit.Library;
using WUDriverKit.Platform;

namespace WUDriverKit.Capture;

public sealed record InstallResult(DeviceView Row, PackageRecord Package, bool Succeeded, bool RebootNeeded, string Message);

/// <summary>
/// Installs a library package on this PC with pnputil: the driver goes into the driver store and every matching
/// device is updated to it. Windows still applies its own ranking, so an older or generic package may be staged
/// without becoming the active driver; the rescan afterwards shows what actually happened.
/// </summary>
public sealed class InstallService(IPnpInventory pnp)
{
    private const int ErrorSuccessRebootRequired = 3010;
    private const int ErrorNoMoreItems = 259;   // pnputil: staged, but no device took it (already current, or outranked)

    public List<InstallResult> Install(LibraryStore store, IReadOnlyList<DeviceView> rows, OperationReporter report)
    {
        if (!Diagnostics.IsAdministrator())
            throw new InvalidOperationException("Installing drivers needs administrator rights.");
        var results = new List<InstallResult>();
        // One package can serve several checked rows (chipset); install it once.
        foreach (var group in rows.Where(r => r.Held is not null).GroupBy(r => r.Held!.Folder, StringComparer.OrdinalIgnoreCase))
        {
            if (report.Cancel.IsCancellationRequested) break;
            var row = group.First();
            var package = row.Held!;
            var folder = store.PathOf(Path.Combine(package.IsFirmware ? "Firmware" : "Drivers", package.Folder));
            var infs = InfsOf(folder);
            if (infs.Count == 0)
            {
                results.Add(new InstallResult(row, package, false, false, "no INF in the package folder"));
                continue;
            }
            report.Status($"Installing {package.Folder} ({string.Join(", ", infs.Select(Path.GetFileName))})");
            foreach (var inf in infs)
            {
                var (code, output) = Run(inf);
                Log.Detail($"pnputil /add-driver \"{inf}\" /install -> {code}{Environment.NewLine}{output}");
                var (ok, reboot, message) = code switch
                {
                    0 => (true, false, "installed"),
                    ErrorSuccessRebootRequired => (true, true, "installed; a restart is needed to finish"),
                    ErrorNoMoreItems => (true, false, "added to the driver store, but no device switched to it (already current, or Windows ranks the current driver higher)"),
                    _ => (false, false, $"pnputil returned {code}: {LastLine(output)}"),
                };
                results.Add(new InstallResult(row, package, ok, reboot, $"{Path.GetFileName(inf)}: {message}"));
                report.Status($"  {Path.GetFileName(inf)}: {message}");
            }
        }

        if (results.Count > 0)
        {
            report.Status("Rereading the devices...");
            var devices = pnp.GetPresentDevices();
            devices = ScanService.WithExtensions(devices, new DriverStore().GetThirdPartyPackages());
            store.SaveDevices(devices);
        }
        return results;
    }

    /// <summary>
    /// Every INF of the package, wherever it sits. Packages keep their subfolders (a Realtek component package holds
    /// RealtekASIO_15\RealtekASIO.inf beside a root RealtekService.inf); looking only at the top installed one of three.
    /// </summary>
    public static List<string> InfsOf(string packageFolder) =>
        Directory.Exists(packageFolder)
            ? Directory.GetFiles(packageFolder, "*.inf", SearchOption.AllDirectories).Order(StringComparer.OrdinalIgnoreCase).ToList()
            : [];

    private static (int Code, string Output) Run(string inf)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "pnputil.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        start.ArgumentList.Add("/add-driver");
        start.ArgumentList.Add(inf);
        start.ArgumentList.Add("/install");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("pnputil could not be started.");
        var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output.Trim());
    }

    private static string LastLine(string output) =>
        output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "";
}
