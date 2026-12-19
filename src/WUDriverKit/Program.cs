using WUDriverKit.Capture;
using WUDriverKit.Catalog;
using WUDriverKit.Cli;
using WUDriverKit.Export;
using WUDriverKit.Library;
using WUDriverKit.Packages;
using WUDriverKit.Platform;
using WUDriverKit.WindowsUpdate;

namespace WUDriverKit;

public static class Program
{
    private const string LibrariesRoot = "Library";

    public static int Main(string[] args)
    {
        Log.InfoSink = Console.WriteLine;
        Log.ErrorSink = ex =>
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.Error.WriteLine("Error: " + ex.Message);
            Console.ResetColor();
            Console.Error.WriteLine("Details were written to " + Log.FilePath);
        };
        try
        {
            Diagnostics.LogEnvironment(args);
            return args.Length == 0 ? Menu() : Run(args[0].ToLowerInvariant(), args[1..]);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Error(ex);
            return 1;
        }
    }

    private static int Menu()
    {
        while (true)
        {
            Console.WriteLine();
            Console.WriteLine("WUDriverKit");
            Console.WriteLine("  1) Scan this laptop      (read-only: devices + what Windows Update offers)");
            Console.WriteLine("  2) Download offered drivers into the library (no install; needs admin)");
            Console.WriteLine("  3) Collect installed drivers into the library (in use, added after Windows was installed)");
            Console.WriteLine("  4) Check library for newer drivers and download them (from any online PC; no admin needed)");
            Console.WriteLine("  0) Exit");
            Console.Write("> ");
            try
            {
                switch (Console.ReadLine()?.Trim())
                {
                    case "1": Run("scan", []); break;
                    case "2": Run("download", []); break;
                    case "3": Run("collect", []); break;
                    case "4": Run("check", ["--fetch"]); break;
                    case "0" or null: return 0;
                    default: Console.WriteLine("Type one of the numbers above."); break;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log.Error(ex);
            }
        }
    }

    private static int Run(string verb, string[] args)
    {
        switch (verb)
        {
            case "scan":
                return Scan(Option(args, "--library")).Outcome.WindowsUpdateError is null ? 0 : 1;
            case "download":
                return Download(Option(args, "--library"), selectAll: args.Contains("--all", StringComparer.OrdinalIgnoreCase));
            case "collect":
                return Collect(Option(args, "--library"), selectAll: args.Contains("--all", StringComparer.OrdinalIgnoreCase),
                    includePreinstalled: args.Contains("--include-preinstalled", StringComparer.OrdinalIgnoreCase));
            case "check":
                return Check(Option(args, "--library"),
                    fetch: args.Contains("--fetch", StringComparer.OrdinalIgnoreCase),
                    selectAll: args.Contains("--all", StringComparer.OrdinalIgnoreCase),
                    verbose: args.Contains("--verbose", StringComparer.OrdinalIgnoreCase),
                    device: Option(args, "--device"));
            case "tidy":
                Tidy(new LibraryStore(Option(args, "--library") ?? FindOnlyLibrary()));
                return 0;
            case "probe-download":
                return ProbeDownload();
            case "inf" when args.Length > 0:
                return InspectInfs(args[0]);
            case "report":
                var path = Option(args, "--to") ?? throw new InvalidOperationException("Specify --to <new-file.html>.");
                AssessmentReport.Save(new LibraryStore(Option(args, "--library") ?? FindOnlyLibrary()), path);
                Log.Info($"Saved assessment report: {Path.GetFullPath(path)}");
                return 0;
            case "rows":
                return Rows(Option(args, "--library"));
            case "import" when args.Length > 0:
                return Import(Option(args, "--library"), args[0]);
            case "remove" when args.Length > 0:
                return Remove(Option(args, "--library"), args[0]);
            case "export":
                return Export(Option(args, "--library"), Option(args, "--to"));
            case "verify" when args.Length > 0:
                return VerifyBundle(args[0]);
            case "catalog":
                return CatalogCheck(Option(args, "--library"), Option(args, "--device"), Option(args, "--query"), args.Contains("--fetch", StringComparer.OrdinalIgnoreCase));
            default:
                Console.WriteLine("Usage: WUDriverKit.Cli <verb> [--library <path>]      (no verb: a menu)");
                Console.WriteLine("  scan                         this PC's devices and what Windows Update offers it (read-only)");
                Console.WriteLine("  download [--all]             save the offered drivers into the library without installing (administrator)");
                Console.WriteLine("  collect [--all] [--include-preinstalled]");
                Console.WriteLine("                               copy installed third-party drivers from the driver store;");
                Console.WriteLine("                               --include-preinstalled adds those that came with the OS deployment");
                Console.WriteLine("  check [--fetch] [--all] [--device <text>] [--verbose]");
                Console.WriteLine("                               from any online PC: what Windows Update publishes for the library's devices;");
                Console.WriteLine("                               --fetch downloads what you pick (--all: every newer one; --device: that device's)");
                Console.WriteLine("  catalog [--device <text>] [--query <q>] [--fetch]");
                Console.WriteLine("                               search the Update Catalog; --query sets the search string of the --device given");
                Console.WriteLine("  import <folder>              add the drivers found in a folder (an extracted vendor download) that serve the library's devices");
                Console.WriteLine("  remove <text>                take the one package whose folder name contains <text> out of the library (moved to History\\Removed)");
                Console.WriteLine("  export [--to <folder>]       build the SCCM bundle: one folder per package, index, ADD/REMOVE/KEEP list, manifest");
                Console.WriteLine("  verify <bundle folder>       check a copied bundle: every file against the manifest, every package as Windows will");
                Console.WriteLine("  report --to <new-file.html>  save all rows and check results without copying packages or going online");
                Console.WriteLine("  rows                         the desktop app's rows as text");
                Console.WriteLine("  tidy                         retire packages a newer one fully replaces");
                Console.WriteLine("  inf <file-or-folder>         what the INF parser reads, missing files, signature check");
                Console.WriteLine("  probe-download               exercise the Windows Update Agent download path with the smallest offer");
                Console.WriteLine("--all (or redirected input/output) skips the interactive checklist.");
                return verb is "help" or "--help" or "-h" ? 0 : 2;
        }
    }

    private static (ScanOutcome Outcome, WuaClient Wua) Scan(string? libraryPath)
    {
        var wua = new WuaClient();
        var outcome = new ScanService(new MachineInfo(), new PnpInventory(), wua, new DriverStore()).Run(libraryPath, LibrariesRoot, Log.Info);
        var (store, info, devices, scan) = outcome;
        var searchError = outcome.WindowsUpdateError;

        Log.Info("");
        Log.Info($"{info.Manufacturer} {info.Model} - {info.Target.Description} (build {info.WindowsBuild})");
        Log.Info($"Library: {store.Root}");
        Log.Info("");

        var problems = devices.Where(d => d.HasProblem).ToList();
        Log.Info($"Devices: {devices.Count} present, " +
            $"{devices.Count(d => d.IsThirdPartyDriver)} on third-party drivers, {problems.Count} with problems");
        foreach (var d in problems)
            Log.Info($"  ! code {d.ProblemCode,-3} {(d.Name.Length > 0 ? d.Name : d.InstanceId)}  [{d.HardwareIds.FirstOrDefault()}]");

        Log.Info("");
        if (searchError is not null)
        {
            Log.Info(searchError);
            Log.Info("The devices were saved; what Windows Update offers is unknown. Run 'check' from an online PC, or scan again once connected.");
            return (outcome, wua);
        }
        Log.Info($"Windows Update offers {scan.Offers.Count} driver update(s):");
        var storePackages = new DriverStore().GetThirdPartyPackages();
        foreach (var o in scan.Offers)
        {
            var have = OfferSelector.InstalledCounterpart(o, devices, storePackages);
            var flag = o.IsFirmware ? "FW " : o.AutoSelect ? "   " : "opt";
            var verdict = have is not { } current ? "nothing installed" : OfferSelector.CompareToInstalled(o, current) switch
            {
                > 0 => $"newer than installed {current.Version}",
                0 => $"same as installed {current.Version}",
                _ => $"OLDER than installed {current.Version}",
            };
            Log.Info($"  {flag} {o.DriverClass,-16} {o.Title}  [{Checklist.FormatSize(o.MaxDownloadSizeBytes)}]");
            Log.Info($"      {DeviceNameFor(o, devices)}");
            Log.Info($"      {o.DriverVerDate:yyyy-MM-dd}  {o.DriverHardwareId}  ({verdict})");
        }
        if (scan.Offers.Count == 0) Log.Info("  (nothing - this machine is converged)");
        return (outcome, wua);
    }

    private static int Download(string? libraryPath, bool selectAll = false)
    {
        if (!Diagnostics.IsAdministrator())
            throw new InvalidOperationException(
                "Downloading through Windows Update needs administrator rights. Start WUDriverKit from an elevated prompt.");

        var (outcome, wua) = Scan(libraryPath);
        if (outcome.WindowsUpdateError is not null) return 1;
        if (outcome.Scan.Offers.Count == 0) return 0;
        LibraryTidy.Refresh(outcome.Store);

        var selected = ChooseOffers(outcome.Scan.Offers, outcome.Devices, selectAll);
        if (selected.Count == 0)
        {
            Log.Info("Nothing selected.");
            return 0;
        }

        Log.Info("");
        Log.Info($"Downloading {selected.Count} driver(s) (nothing will be installed)...");
        var bar = new ProgressBar();
        var result = new DownloadService(wua, new PackageBuilder(new ExpandCabExtractor()))
            .Run(outcome.Store, outcome.Devices, selected,
                status: line => { bar.Clear(); Log.Info(line); },
                onProgress: p => bar.Report(p.Percent, p.BytesDone, p.BytesTotal, p.Stage),
                onStage: stage => { if (stage.Length > 0) bar.Message(stage); else bar.Clear(); });

        Log.Info("");
        Log.Info($"Added {result.Added.Count}, already in library {result.AlreadyPresent.Count}, failed {result.Failed.Count}");
        foreach (var p in result.Added)
        {
            Log.Info($"  + {(p.IsFirmware ? "Firmware" : "Drivers")}\\{p.Folder}");
            foreach (var d in p.AppliesTo) Log.Info($"      applies to: {d.Name} (installed {d.InstalledVersion})");
        }
        foreach (var p in result.AlreadyPresent) Log.Info($"  = already in library: {p.Folder}");
        foreach (var f in result.Failed) Log.Info($"  ! FAILED {f.Offer.Title}: {f.Reason}");
        Tidy(outcome.Store);
        return result.Failed.Count == 0 ? 0 : 1;
    }

    private static List<DriverOffer> ChooseOffers(List<DriverOffer> offers, List<DeviceRecord> devices, bool selectAll)
    {
        var storePackages = new DriverStore().GetThirdPartyPackages();
        var installed = offers.ToDictionary(o => o.UpdateId, o => OfferSelector.InstalledCounterpart(o, devices, storePackages));
        var useful = offers.Where(o => OfferSelector.IsNewerThan(o, installed[o.UpdateId])).ToList();
        var newest = OfferSelector.SelectNewest(useful).Select(c => c.Offer.UpdateId).ToHashSet();
        foreach (var o in offers)
            Log.Detail($"offer check {o.Title} | installed {installed[o.UpdateId]?.Version ?? "(none)"} {installed[o.UpdateId]?.Date:yyyy-MM-dd} | preselected={newest.Contains(o.UpdateId)}");

        if (selectAll || Console.IsInputRedirected || Console.IsOutputRedirected)
            return offers.Where(o => newest.Contains(o.UpdateId)).ToList();

        var items = offers.Select(o =>
        {
            var have = installed[o.UpdateId];
            // "old": older than what is installed, or a newer offer exists. "same": exactly the installed version.
            var tag = newest.Contains(o.UpdateId) ? (o.IsFirmware ? "FW" : "")
                : have is { } current && OfferSelector.CompareToInstalled(o, current) == 0 ? "same" : "old";
            var detail = $"{DeviceNameFor(o, devices)} - installed {have?.Version ?? "nothing"}" +
                $"{(have?.Date is { } date ? $" ({date:yyyy-MM-dd})" : "")} - offered {o.DriverVerDate:yyyy-MM-dd} - {o.DriverHardwareId}";
            return new ChecklistItem($"{tag,-4} {Checklist.FormatSize(o.MaxDownloadSizeBytes),9}  {o.DriverClass,-16} {o.Title}",
                detail, newest.Contains(o.UpdateId), o.MaxDownloadSizeBytes);
        }).ToList();

        var chosen = Checklist.Show("Select the drivers to download:", items);
        Log.Detail(chosen is null ? "selection cancelled" : "selected: " + string.Join(", ", chosen.Select(i => offers[i].Title)));
        return chosen is null ? [] : chosen.Select(i => offers[i]).ToList();
    }

    private static string DeviceNameFor(DriverOffer offer, IReadOnlyList<DeviceRecord> devices)
    {
        var names = devices
            .Where(d => d.HardwareIds.Contains(offer.DriverHardwareId) || d.CompatibleIds.Contains(offer.DriverHardwareId))
            .Select(d => d.Name).Where(n => n.Length > 0).Distinct().ToList();
        return names.Count switch
        {
            0 => offer.DriverModel.Length > 0 ? offer.DriverModel + " (not present)" : "(no present device)",
            1 => names[0],
            _ => $"{names[0]} (+{names.Count - 1} more)",
        };
    }

    private static int Collect(string? libraryPath, bool selectAll, bool includePreinstalled = false)
    {
        Log.Info("Detecting machine...");
        var detected = new MachineInfo().Detect();
        var store = new LibraryStore(libraryPath ?? Path.Combine(LibrariesRoot, LibraryStore.FolderNameFor(detected)));
        if (!store.Exists) store.SaveInfo(detected);
        LibraryTidy.Refresh(store);

        Log.Info("Reading devices and the driver store...");
        var devices = new PnpInventory().GetPresentDevices();
        store.SaveDevices(devices);
        var osInstalledOn = MachineInfo.OsInstalledOn();
        var all = CollectService.FindCandidates(new DriverStore().GetThirdPartyPackages(), devices, osInstalledOn);
        // Only drivers a present device actually uses are offered; leftovers in the store are never collected.
        var candidates = all.Where(c => c.InUse && (includePreinstalled || c.AddedAfterInstall)).ToList();
        Log.Info($"Library: {store.Root}");
        Log.Info($"Windows installed {osInstalledOn:yyyy-MM-dd HH:mm}. Driver store holds {all.Count} third-party package(s): " +
            $"{all.Count(c => !c.AddedAfterInstall)} came with the deployment, {all.Count(c => c.AddedAfterInstall)} were added afterwards.");
        Log.Info(includePreinstalled
            ? $"Offering the {candidates.Count} in use by present devices, deployment drivers included."
            : $"Offering the {candidates.Count} that were added afterwards and are in use. (--include-preinstalled adds the deployment drivers)");
        foreach (var c in candidates)
            Log.Detail($"candidate {c.Package.OemInf} {c.Package.Inf.FileName} {c.Package.Inf.Version} | staged {c.Package.StagedOn:yyyy-MM-dd HH:mm} added={c.AddedAfterInstall} | {c.Reason} | {string.Join("; ", c.Devices.Select(d => d.Name))}");

        List<CollectCandidate> selected;
        if (selectAll || Console.IsInputRedirected || Console.IsOutputRedirected)
            selected = candidates;
        else
        {
            var items = candidates.Select(c =>
            {
                var inf = c.Package.Inf;
                var name = c.Devices.FirstOrDefault()?.Name ?? inf.FileName;
                var more = c.Devices.Count > 1 ? $" (+{c.Devices.Count - 1} more)" : "";
                return new ChecklistItem(
                    $"{c.Package.StagedOn:yyyy-MM-dd} {inf.Class,-16} {inf.Provider} - {name} - {inf.Version}",
                    $"installed {c.Package.StagedOn:yyyy-MM-dd} - {c.Reason}{more} - {inf.FileName} ({c.Package.OemInf})", c.InUse);
            }).ToList();
            var chosen = Checklist.Show("Select the installed drivers to collect:", items);
            selected = chosen is null ? [] : chosen.Select(i => candidates[i]).ToList();
        }
        if (selected.Count == 0)
        {
            Log.Info("Nothing selected.");
            return 0;
        }

        List<DriverHistoryEntry> history;
        try { history = new WuaClient().GetUpdateHistory(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Detail("update history unavailable: " + ex);
            history = [];
        }

        Log.Info("");
        var result = new CollectService(new PackageBuilder(new ExpandCabExtractor())).Run(store, selected, history, Log.Info);
        Log.Info("");
        Log.Info($"Added {result.Added.Count}, already in library {result.AlreadyPresent.Count}, failed {result.Failed.Count}");
        foreach (var p in result.Added) Log.Info($"  + {(p.IsFirmware ? "Firmware" : "Drivers")}\\{p.Folder}");
        foreach (var f in result.Failed) Log.Info($"  ! FAILED {f.Candidate.Package.Inf.FileName}: {f.Reason}");
        Tidy(store);
        return result.Failed.Count == 0 ? 0 : 1;
    }

    private static void Tidy(LibraryStore store)
    {
        var tidy = LibraryTidy.Run(store);
        if (tidy.Superseded.Count > 0)
        {
            Log.Info("");
            Log.Info($"Retired {tidy.Superseded.Count} package(s) that a newer one fully replaces (moved to History\\Superseded):");
            foreach (var s in tidy.Superseded) Log.Info($"  - {s.Package.Folder}\n      replaced by {s.ReplacedBy.Folder}");
        }
        if (tidy.Overlaps.Count > 0)
        {
            Log.Info("");
            Log.Info($"{tidy.Overlaps.Count} partial overlap(s) left for you to judge (both kept):");
            foreach (var o in tidy.Overlaps)
                Log.Info($"  ~ {o.First.Folder}\n    {o.Second.Folder}\n      share {string.Join(", ", o.SharedInfs)}");
        }
        Log.Info("");
        Log.Info($"Library now holds {store.LoadPackages().Count} active package(s).");
    }

    /// <summary>Diagnostic: downloads the smallest offer to a temp folder with progress, to test the Windows Update download path.</summary>
    private static int ProbeDownload()
    {
        var wua = new WuaClient();
        Log.Info("Searching Windows Update...");
        var offer = wua.SearchDriverOffers().OrderBy(o => o.IsDownloaded).ThenBy(o => o.MaxDownloadSizeBytes).FirstOrDefault();
        if (offer is null)
        {
            Log.Info("No offers to probe with.");
            return 0;
        }
        var folder = Path.Combine(Path.GetTempPath(), "uck-probe-" + Guid.NewGuid().ToString("N")[..8]);
        Log.Info($"Probing with '{offer.Title}' ({Checklist.FormatSize(offer.MaxDownloadSizeBytes)}), admin={Diagnostics.IsAdministrator()}, already cached={offer.IsDownloaded}");
        var ticks = 0;
        try
        {
            wua.DownloadTo(offer, folder, p => { ticks++; Log.Detail($"probe progress {p.Percent}% {p.BytesDone}/{p.BytesTotal}"); });
            Log.Info($"Download path OK: {ticks} progress reading(s), {Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Length} file(s) copied.");
            return 0;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Info($"Download path failed after {ticks} progress reading(s): 0x{ex.HResult:X8} {ex.Message}");
            return 1;
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    private static int Check(string? libraryPath, bool fetch, bool selectAll, bool verbose, string? device = null)
    {
        var store = new LibraryStore(libraryPath ?? FindOnlyLibrary());
        var info = store.LoadInfo() ?? throw new InvalidOperationException($"No library at {store.Root}. Run scan or collect first.");
        var devices = store.LoadDevices();
        if (devices.Count == 0) throw new InvalidOperationException("The library has no devices.json; run scan on the laptop first.");
        LibraryTidy.Refresh(store);
        var packages = store.LoadPackages();

        Log.Info($"{info.Manufacturer} {info.Model} - {info.Target.Description} - {packages.Count} packages held, {devices.Count} devices known");
        if (info.ComputerHardwareIds.Count == 0)
            Log.Info("Note: no computer hardware IDs in this library (run scan on the laptop once with this version); model-specific drivers may be missed.");
        using var fe3 = new Fe3Client(info);
        var published = fe3.FindDriversAsync(devices, Log.Info).GetAwaiter().GetResult();
        var result = CheckService.Compare(devices, packages, published, store.LoadSuperseded());
        store.SaveCheck(result);

        var newer = result.Rows.Where(r => r.Verdict == CheckVerdict.NewerAvailable).ToList();
        var missing = result.Rows.Where(r => r.Verdict == CheckVerdict.NotInLibrary).ToList();
        var current = result.Rows.Count(r => r.Verdict == CheckVerdict.UpToDate);
        var toInstall = result.Rows.Where(r => r.HeldNewerThanInstalled).ToList();
        var scannedOn = store.LoadLastScan()?.ScannedUtc.ToLocalTime();

        Log.Info("");
        Log.Info("Compared with the library (what download and collect saved), not with the laptop.");
        if (newer.Count == 0 && missing.Count == 0)
            Log.Info($"Library is up to date: Windows Update publishes nothing newer than the {current} driver(s) held.");
        else
            Log.Info($"{newer.Count} newer driver(s) available, {missing.Count} published for hardware with nothing held, {current} up to date.");

        PrintRows("NEWER THAN THE LIBRARY", newer);
        PrintRows("PUBLISHED, NOT IN THE LIBRARY", missing);
        if (toInstall.Count > 0)
        {
            Log.Info("");
            Log.Info($"IN THE LIBRARY, NOT YET INSTALLED ON THE LAPTOP (as of its last scan{(scannedOn is { } t ? $" on {t:yyyy-MM-dd}" : "")}):");
            foreach (var r in toInstall)
                Log.Info($"  {r.DeviceName,-52} installed {Show(r.InstalledVersion, r.InstalledDate),-28} library {Show(r.HeldVersion, r.HeldDate)}");
        }
        if (verbose)
            PrintRows("UP TO DATE", result.Rows.Where(r => r.Verdict == CheckVerdict.UpToDate).ToList());
        else if (current > 0)
            Log.Info($"({current} up to date, {result.DevicesWithoutPublishedDriver.Count} devices with no published driver; --verbose lists them)");
        Log.Detail($"check saved to History/check-{result.CheckedUtc:yyyyMMdd-HHmmss}.json");

        // --device names what to fetch outright, whatever its verdict (diagnostics, or fetching again).
        var candidates = device is null ? newer.Concat(missing).ToList()
            : result.Rows.Where(r => r.DeviceName.Contains(device, StringComparison.OrdinalIgnoreCase)).ToList();
        if (!fetch) return 0;
        if (candidates.Count == 0)
        {
            Log.Info(device is null ? "Nothing to download." : $"Windows Update publishes nothing for a device named like '{device}'.");
            return device is null ? 0 : 1;
        }

        // Wanted without asking: anything newer than what is held, and every published extension the library lacks.
        // Windows Update installs each published extension of a device (one per ExtensionId), so a missing one is not
        // optional the way a vendor driver for a device that runs on an inbox driver is.
        bool Wanted(CheckRow r) => r.Verdict == CheckVerdict.NewerAvailable || r.Kind == "Extension";
        List<CheckRow> chosen;
        if (device is not null)
            chosen = candidates;
        else if (selectAll || Console.IsInputRedirected || Console.IsOutputRedirected)
            chosen = candidates.Where(Wanted).ToList();
        else
        {
            var items = candidates.Select(r => new ChecklistItem(
                $"{(r.Verdict == CheckVerdict.NewerAvailable ? "new " : "none")} {r.Newest.Class,-16} {r.DeviceName}{(r.Kind == "Extension" ? " [extension]" : "")}",
                $"{r.Newest.Title} - library {Show(r.HeldVersion, r.HeldDate)} -> {Show(r.Newest.Version, r.Newest.Date)}",
                Wanted(r))).ToList();
            var picked = Checklist.Show("Select the drivers to download into the library:", items);
            chosen = picked is null ? [] : picked.Select(i => candidates[i]).ToList();
        }
        if (chosen.Count == 0)
        {
            Log.Info("Nothing selected.");
            return 0;
        }

        Log.Info("");
        var bar = new ProgressBar();
        var outcome = new FetchService(fe3, new PackageBuilder(new ExpandCabExtractor()), fe3.Http)
            .RunAsync(store, devices, chosen,
                status: line => { bar.Clear(); Log.Info(line); },
                onProgress: p => bar.Report(p.Percent, p.BytesDone, p.BytesTotal, "downloading"),
                onStage: stage => { if (stage.Length > 0) bar.Message(stage); else bar.Clear(); })
            .GetAwaiter().GetResult();

        Log.Info("");
        Log.Info($"Added {outcome.Added.Count}, already in library {outcome.AlreadyPresent.Count}, failed {outcome.Failed.Count}");
        foreach (var p in outcome.Added) Log.Info($"  + {(p.IsFirmware ? "Firmware" : "Drivers")}\\{p.Folder}");
        foreach (var f in outcome.Failed) Log.Info($"  ! FAILED {f.Row.DeviceName}: {f.Reason}");
        Tidy(store);
        return outcome.Failed.Count == 0 ? 0 : 1;

        static void PrintRows(string heading, List<CheckRow> rows)
        {
            if (rows.Count == 0) return;
            Log.Info("");
            Log.Info(heading + ":");
            foreach (var r in rows)
            {
                var kind = r.Kind == "Extension" ? " [extension]" : "";
                var optional = r.Newest.AutoSelect ? "" : "  (optional)";
                Log.Info($"  {r.DeviceName}{kind}");
                var installed = r.Kind == "Driver" ? $"installed {Show(r.InstalledVersion, r.InstalledDate),-28} " : "";
                Log.Info($"      {installed}library {Show(r.HeldVersion, r.HeldDate),-28} ->  {Show(r.Newest.Version, r.Newest.Date)}{optional}");
            }
        }

        static string Show(string version, DateTime? date) =>
            version.Length == 0 ? "nothing" : date is { } d ? $"{version} ({d:yyyy-MM-dd})" : version;
    }

    private static string FindOnlyLibrary()
    {
        var libraries = Directory.Exists(LibrariesRoot)
            ? Directory.GetDirectories(LibrariesRoot).Where(d => File.Exists(Path.Combine(d, "library.json"))).ToList()
            : [];
        return libraries.Count switch
        {
            1 => libraries[0],
            0 => throw new InvalidOperationException($"No library found under {Path.GetFullPath(LibrariesRoot)}; pass --library <path>."),
            _ => throw new InvalidOperationException($"Several libraries under {Path.GetFullPath(LibrariesRoot)}; pass --library <path>."),
        };
    }

    /// <summary>Catalog search for the library's devices (or those whose name contains --device), recorded in catalog-queries.json.</summary>
    private static int CatalogCheck(string? libraryPath, string? deviceFilter, string? query, bool fetch)
    {
        var store = new LibraryStore(libraryPath ?? FindOnlyLibrary());
        var info = store.LoadInfo() ?? throw new InvalidOperationException($"No library at {store.Root}.");
        var devices = store.LoadDevices()
            .Where(d => deviceFilter is null || d.Name.Contains(deviceFilter, StringComparison.OrdinalIgnoreCase) || d.InstanceId.Contains(deviceFilter, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var existing = store.LoadCatalogQueries();
        if (query is not null && deviceFilter is null)
            throw new InvalidOperationException("--query sets a device's search string; name the device with --device <text>.");
        if (query is not null)
            existing = existing.Where(q => q.Kind != "Driver" || !devices.Any(d => d.InstanceId.Equals(q.InstanceId, StringComparison.OrdinalIgnoreCase)))
                .Concat(devices.Select(d => new CatalogQuery { InstanceId = d.InstanceId, DeviceName = d.Name, Query = query, EditedByUser = query.Length > 0, EditedUtc = query.Length > 0 ? DateTime.UtcNow : null })).ToList();
        using var client = new CatalogClient();
        var service = new CatalogCheckService(client, info.Target);
        // Ctrl+C stops the search instead of killing the process, so the devices already searched are saved.
        // A second Ctrl+C is left to Windows and ends the process at once.
        using var stop = new CancellationTokenSource();
        ConsoleCancelEventHandler onCtrlC = (_, e) =>
        {
            if (stop.IsCancellationRequested) return;
            e.Cancel = true;
            stop.Cancel();
            Log.Info("Stopping the MS Catalog search; results so far are kept. Press Ctrl+C again to quit at once.");
        };
        Console.CancelKeyPress += onCtrlC;
        var report = new OperationReporter(Log.Info, _ => { }, _ => { }, stop.Token);
        var targets = devices.Select(d => new CatalogTarget(d, "Driver"))
            .Concat(devices.Where(d => d.Extensions.Count > 0).Select(d => new CatalogTarget(d, "Extension"))).ToList();
        List<CatalogQuery> updated;
        try { updated = service.CheckAsync(targets, existing, report).GetAwaiter().GetResult(); }
        finally { Console.CancelKeyPress -= onCtrlC; }
        var merged = existing.Where(q => !updated.Any(u => u.Key == q.Key)).Concat(updated).ToList();
        store.SaveCatalogQueries(merged);
        Log.Info("");
        foreach (var q in updated)
        {
            var outcome = q.LastError.Length > 0 ? "FAILED " + q.LastError
                : q.Match is { } m ? $"{m.Version} ({m.Date:yyyy-MM-dd}) {m.UpdateId} [{m.Products}] via {m.MatchedHardwareId}{(m.IsHardwareIdMatch ? "" : " (generic)")}"
                  + (q.Alternate is { } alt ? $"  |  also {(alt.IsHardwareIdMatch ? "OEM" : "generic")} {alt.Version} ({alt.Date:yyyy-MM-dd}) via {alt.MatchedHardwareId}" : "")
                : "no match";
            Log.Info($"{q.DeviceName + (q.Kind == "Extension" ? " (ext)" : ""),-50} {(q.EditedByUser ? "user " : "guess")} '{q.Query}'  rows {q.ResultCount} details {q.DetailsRead}/{q.DetailsMatched}  ->  {outcome}");
        }
        if (stop.IsCancellationRequested)
        {
            Log.Info($"Stopped by you: {updated.Count} of {targets.Count} item(s) searched and saved{(fetch ? "; nothing was downloaded" : "")}.");
            return 1;
        }
        if (!fetch) return 0;

        var rows = DeviceViewBuilder.Build(store).Where(r => r.Status == DeviceStatus.NewerOnCatalog || (r.Status == DeviceStatus.NotInLibrary && r.Catalog is not null))
            .Where(r => devices.Any(d => d.InstanceId.Equals(r.Device.InstanceId, StringComparison.OrdinalIgnoreCase))).ToList();
        Log.Info("");
        Log.Info($"Downloading {rows.Count} MS Catalog driver(s)...");
        var bar = new ProgressBar();
        var result = new LibraryOperations(store).FetchFromCatalogAsync(rows, new OperationReporter(
            line => { bar.Clear(); Log.Info(line); },
            stage => { if (stage.Length > 0) bar.Message(stage); else bar.Clear(); },
            p => bar.Report(p.Percent, p.BytesDone, p.BytesTotal, "downloading"))).GetAwaiter().GetResult();
        Log.Info("");
        Log.Info(result.Summary);
        foreach (var p in result.Added) Log.Info($"  + {(p.IsFirmware ? "Firmware" : "Drivers")}\\{p.Folder}");
        foreach (var (row, reason) in result.Failed) Log.Info($"  ! FAILED {row}: {reason}");
        foreach (var sk in result.Skipped) Log.Info($"  skipped {sk}");
        return result.Failed.Count == 0 ? 0 : 1;
    }

    /// <summary>Diagnostic: the rows the desktop app builds from a library, as text.</summary>
    /// <summary>Bundles go beside the folder that holds the libraries, never inside it (a bundle is not a library).</summary>
    private static string DefaultBundleRoot(LibraryStore store) =>
        Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(store.Root)!) ?? store.Root, "Bundles");

    private static int Export(string? libraryPath, string? destination)
    {
        var store = new LibraryStore(libraryPath ?? FindOnlyLibrary());
        LibraryTidy.Refresh(store);
        try
        {
            var result = new BundleExporter().Export(store, destination ?? DefaultBundleRoot(store), Log.Info);
            Log.Info("");
            Log.Info(File.ReadAllText(Path.Combine(result.BundlePath, "Changes.txt")).TrimEnd());
            Log.Info("");
            Log.Info($"After copying it, check the copy:  WUDriverKit.Cli verify \"<copied folder>\"");
            return 0;
        }
        catch (BundleProblemException ex)
        {
            Log.Info(ex.Message);
            return 1;
        }
    }

    /// <summary>Adds the drivers found under a folder to the library; exit 1 when one failed or nothing was usable.</summary>
    private static int Import(string? libraryPath, string folder)
    {
        var store = new LibraryStore(libraryPath ?? FindOnlyLibrary());
        if (!store.Exists) throw new InvalidOperationException($"No library at {store.Root}.");
        var outcome = new LibraryOperations(store).ImportFromFolder(folder, new OperationReporter(Log.Info, _ => { }, _ => { }));
        Log.Info("");
        Log.Info(outcome.Summary);
        foreach (var p in outcome.Added) Log.Info($"  + {(p.IsFirmware ? "Firmware" : "Drivers")}\\{p.Folder}");
        foreach (var p in outcome.AlreadyPresent) Log.Info($"  = already in library: {p.Folder}");
        foreach (var (row, reason) in outcome.Failed) Log.Info($"  ! FAILED {row}: {reason}");
        foreach (var s in outcome.Skipped) Log.Info($"  skipped {s}");
        return outcome.Failed.Count > 0 || outcome.Added.Count + outcome.AlreadyPresent.Count == 0 ? 1 : 0;
    }

    private static int Remove(string? libraryPath, string text)
    {
        var store = new LibraryStore(libraryPath ?? FindOnlyLibrary());
        var matches = store.LoadPackages().Where(p => p.Folder.Contains(text, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count != 1)
        {
            Log.Info(matches.Count == 0 ? $"No package folder contains '{text}'." : $"{matches.Count} packages contain '{text}'; be more specific:");
            foreach (var p in matches) Log.Info("  " + p.Folder);
            return 1;
        }
        var moved = store.Remove(matches[0]);
        Log.Info($"Removed {matches[0].Folder}");
        Log.Info($"  now in {moved}  (move it back into {(matches[0].IsFirmware ? "Firmware" : "Drivers")} to undo)");
        return 0;
    }

    private static int VerifyBundle(string bundlePath)
    {
        var result = new BundleVerifier().Verify(Path.GetFullPath(bundlePath));
        Log.Info($"{result.BundleName}: {result.FilesChecked} file(s) in {result.PackagesChecked} package(s) checked.");
        foreach (var (title, list) in new[] { ("MISSING", result.Missing), ("CHANGED (content differs from the manifest)", result.Changed),
                     ("NOT IN THE MANIFEST", result.Extra), ("WINDOWS WOULD REFUSE", result.NotInstallable) })
        {
            if (list.Count == 0) continue;
            Log.Info("");
            Log.Info($"{title} ({list.Count}):");
            foreach (var item in list) Log.Info("  " + item);
        }
        Log.Info("");
        if (result.OverPathLimit.Count > 0)
            Log.Info($"WARNING: {result.OverPathLimit.Count} file(s) have a full path over 259 characters here; Explorer and the SCCM wizard cannot open them. Move the bundle to a shorter folder.");
        Log.Info(result.Ok ? "The bundle is intact: every file matches the manifest and every package is covered by its signed catalog."
                           : "The bundle is NOT intact. Copy it again (another USB stick or port if it repeats) and verify once more.");
        return result.Ok ? 0 : 1;
    }

    private static int Rows(string? libraryPath)
    {
        var store = new LibraryStore(libraryPath ?? FindOnlyLibrary());
        LibraryTidy.Refresh(store);
        foreach (var v in DeviceViewBuilder.Build(store).OrderBy(v => v.Status).ThenBy(v => v.Class).ThenBy(v => v.Device.Name))
        {
            static string S(VersionInfo? x) => x is null ? "-" : x.Version.Length > 0 ? x.Version : x.Date?.ToString("yyyy-MM-dd") ?? "?";
            Log.Info($"{v.Status,-22} {v.Class,-20} {(v.IsExtension ? "  ext " : "")}{v.Name,-48} inst {(v.ComesWithWindows ? "inbox" : S(v.Installed)),-18} lib {S(v.Library),-18} {v.HeldSource,-14} wu {S(v.WindowsUpdate),-18} {v.StatusDetail}");
        }
        return 0;
    }

    private static int InspectInfs(string path)
    {
        var files = File.Exists(path) ? [path] : Directory.GetFiles(path, "*.inf", SearchOption.AllDirectories);
        var failed = 0;
        foreach (var file in files)
        {
            try
            {
                var inf = InfFile.Load(file);
                Log.Info($"{inf.FileName} | {inf.Provider} | {inf.Class} | {inf.Version} | {inf.Date:yyyy-MM-dd} | {inf.HardwareIds.Count} hardware IDs");
                if (files.Length == 1)
                    foreach (var (id, decoration) in inf.HardwareIds) Log.Info($"    {id}  [{decoration}]");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                failed++;
                Log.Info($"{Path.GetFileName(file)} | PARSE FAILED: {ex.Message}");
            }
        }
        if (Directory.Exists(path))
        {
            var missing = PackageBuilder.MissingFiles(path);
            foreach (var entry in missing) Log.Info("  missing: " + entry);
            Log.Info($"{missing.Count} referenced file(s) missing");
            var uncovered = 0;
            foreach (var folder in Directory.GetFiles(path, "*.cat", SearchOption.AllDirectories).Select(Path.GetDirectoryName).Distinct())
                foreach (var entry in CatalogVerifier.FindUncoveredFiles(folder!))
                {
                    uncovered++;
                    Log.Info($"  not in signed catalog: {Path.GetRelativePath(path, folder!)}\\{entry}");
                }
            Log.Info($"{uncovered} file(s) fail the signature check");
        }
        Log.Info($"{files.Length} INF file(s), {failed} failed");
        return failed == 0 ? 0 : 1;
    }

    private static string? Option(string[] args, string name)
    {
        var index = Array.FindIndex(args, a => a.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (index < 0) return null;
        if (index + 1 >= args.Length || args[index + 1].StartsWith("--"))
            throw new InvalidOperationException($"{name} needs a value.");
        return args[index + 1];
    }
}
