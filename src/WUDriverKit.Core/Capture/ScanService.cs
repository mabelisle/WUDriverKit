using WUDriverKit.Library;
using WUDriverKit.Packages;
using WUDriverKit.Platform;
using WUDriverKit.WindowsUpdate;

namespace WUDriverKit.Capture;

public sealed record ScanOutcome(LibraryStore Store, LibraryInfo Info, List<DeviceRecord> Devices, ScanResult Scan)
{
    /// <summary>Set when Windows Update did not answer: the devices were saved, the offers are unknown (not none).</summary>
    public string? WindowsUpdateError => Scan.SearchError;
}

/// <summary>Read-only look at this machine: devices, installed drivers, and what Windows Update offers.</summary>
public sealed class ScanService(IMachineInfo machine, IPnpInventory pnp, IWindowsUpdateClient wua, IDriverStore? driverStore = null)
{
    public ScanOutcome Run(string? libraryPath, string librariesRoot, Action<string> status)
    {
        status("Detecting machine...");
        var detected = machine.Detect();
        var store = new LibraryStore(libraryPath ?? Path.Combine(librariesRoot, LibraryStore.FolderNameFor(detected)));
        var info = store.LoadInfo() ?? detected;
        // A library created by an older version lacks the computer hardware IDs; fill them in from this machine.
        if (info.ComputerHardwareIds.Count == 0 && detected.ComputerHardwareIds.Count > 0)
            info = info with { ComputerHardwareIds = detected.ComputerHardwareIds };
        if (info.MachineName.Length == 0)
            info = info with { MachineName = detected.MachineName };
        // A scan from another computer of the same model replaces the saved devices with this computer's, so the name
        // follows the scan: it must say whose installed versions the library shows. Another model's library is left alone,
        // and so is one whose model is unknown: two computers that report no model are not known to be alike.
        else if (detected.MachineName.Length > 0 && info.Model.Length > 0 && info.IsSameModel(detected)
                 && !info.MachineName.Equals(detected.MachineName, StringComparison.OrdinalIgnoreCase))
        {
            status($"This library was last scanned on {info.MachineName}; it now follows {detected.MachineName}, the same model.");
            info = info with { MachineName = detected.MachineName };
        }
        store.SaveInfo(info);

        status("Reading devices...");
        var devices = pnp.GetPresentDevices();
        if (driverStore is not null) devices = WithExtensions(devices, driverStore.GetThirdPartyPackages());
        store.SaveDevices(devices);

        status("Asking Windows Update which drivers apply (this can take a few minutes)...");
        List<DriverOffer> offers;
        try { offers = wua.SearchDriverOffers(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The devices are what a library needs (the laptop-free check works from their hardware IDs), so an offline
            // PC still gets one. The failure is saved with the scan: an unanswered search is never "nothing offered".
            Log.Detail($"Windows Update search failed: HRESULT 0x{ex.HResult:X8}{Environment.NewLine}{ex}");
            var failed = new ScanResult { ScannedUtc = DateTime.UtcNow, SearchError = DescribeSearchFailure(ex) };
            store.SaveScan(failed);
            return new ScanOutcome(store, info, devices, failed);
        }
        var scan = new ScanResult { ScannedUtc = DateTime.UtcNow, Offers = offers };
        store.SaveScan(scan);
        return new ScanOutcome(store, info, devices, scan);
    }

    /// <summary>Says in plain words why the Windows Update search failed; the network codes all mean "not reachable from here".</summary>
    public static string DescribeSearchFailure(Exception ex)
    {
        var code = $"0x{ex.HResult:X8}";
        var unreachable = (uint)ex.HResult is 0x8024402C or 0x80072EE7 or 0x80072EFD or 0x80072EE2 or 0x8024401C or 0x80240438 or 0x8024402F;
        return unreachable
            ? $"Windows Update could not be reached ({code}): this PC looks offline or Windows Update is blocked."
            : $"The Windows Update search failed ({code}): {ex.Message}";
    }

    /// <summary>Extensions are not a device's driver, so PnP does not report them; match the store's extension INFs by hardware ID.</summary>
    public static List<DeviceRecord> WithExtensions(IReadOnlyList<DeviceRecord> devices, IReadOnlyList<StorePackage> storePackages)
    {
        var extensions = storePackages.Where(p => p.Inf.Class.Equals("Extension", StringComparison.OrdinalIgnoreCase)).ToList();
        if (extensions.Count == 0) return devices.ToList();
        return devices.Select(d =>
        {
            var mine = extensions
                .Where(p => d.HardwareIds.Concat(d.CompatibleIds).Any(p.Inf.Supports))
                // One per ExtensionId, as Windows applies them: a file name reused under another ID is another extension.
                .GroupBy(p => p.Inf.ExtensionKey, StringComparer.OrdinalIgnoreCase)
                .Select(g => LibraryTidy.Newest(g, p => p.Inf.Version, p => p.Inf.Date)!)
                .Select(p => new InstalledExtension { InfName = p.Inf.FileName, ExtensionId = p.Inf.ExtensionId, OemInf = p.OemInf, Provider = p.Inf.Provider, Version = p.Inf.Version, Date = p.Inf.Date })
                .ToList();
            return mine.Count == 0 ? d : d with { Extensions = mine };
        }).ToList();
    }
}
