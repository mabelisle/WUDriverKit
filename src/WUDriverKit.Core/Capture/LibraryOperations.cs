using WUDriverKit.Library;
using WUDriverKit.Packages;
using WUDriverKit.Platform;
using WUDriverKit.WindowsUpdate;

namespace WUDriverKit.Capture;

/// <summary>What an operation reports while it runs: a line for the log, a stage label, download progress.</summary>
/// <param name="Cancel">Set when the user pressed Stop; long operations stop between items and keep what they have.</param>
public sealed record OperationReporter(Action<string> Status, Action<string> Stage, Action<DownloadProgress> Progress, CancellationToken Cancel = default);

/// <summary>Outcome of any action on a set of rows, in the terms the window shows.</summary>
public sealed record ActionOutcome(List<PackageRecord> Added, List<PackageRecord> AlreadyPresent, List<(string Row, string Reason)> Failed, List<string> Skipped)
{
    /// <summary>Packages tidy retired right after this action, typically a saved driver that a held package already covers.</summary>
    public List<string> Retired { get; init; } = [];

    // Zero counts other than "added" are left out: "already in library 0" beside a skipped row read as the reason for the skip.
    public string Summary => $"Added {Added.Count}" + (AlreadyPresent.Count > 0 ? $", already in library {AlreadyPresent.Count}" : "") +
                             (Failed.Count > 0 ? $", failed {Failed.Count}" : "") +
                             (Skipped.Count > 0 ? $", skipped {Skipped.Count}" : "") + (Retired.Count > 0 ? $", retired {Retired.Count}" : "");
}

/// <summary>
/// The actions the desktop app offers on rows, built on the same services as the CLI verbs.
/// Every action ends with tidy so a newer package retires the one it replaces.
/// </summary>
public sealed class LibraryOperations(LibraryStore store)
{
    private PackageBuilder Packages => new(new ExpandCabExtractor());

    /// <summary>Asks Windows Update (fe3) what is published for some or all of the library's devices and saves the merged check.</summary>
    public async Task<CheckResult> CheckWindowsUpdateAsync(IReadOnlyList<DeviceRecord> subset, OperationReporter report)
    {
        var info = store.LoadInfo() ?? throw new InvalidOperationException("The library has no library.json.");
        var devices = store.LoadDevices();
        using var fe3 = new Fe3Client(info);
        var published = await fe3.FindDriversAsync(subset, report.Status, report.Cancel);
        var fresh = CheckService.Compare(subset, store.LoadPackages(), published, store.LoadSuperseded());

        // A check on a few devices must not forget what an earlier check said about the others.
        var previous = store.LoadLastCheck();
        var queried = subset.Select(d => d.InstanceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var kept = previous?.Rows.Where(r => !queried.Contains(r.InstanceId)).ToList() ?? [];
        var merged = fresh with
        {
            Rows = kept.Concat(fresh.Rows).ToList(),
            DevicesQueried = subset.Count == devices.Count ? fresh.DevicesQueried : (previous?.DevicesQueried ?? 0),
            DevicesWithoutPublishedDriver = subset.Count == devices.Count ? fresh.DevicesWithoutPublishedDriver
                : (previous?.DevicesWithoutPublishedDriver ?? []).Where(n => !subset.Any(d => d.Name == n)).Concat(fresh.DevicesWithoutPublishedDriver).Distinct().Order().ToList(),
        };
        store.SaveCheck(merged);
        report.Status($"Windows Update publishes {published.Count} driver(s) for the {subset.Count} device(s) asked about.");
        return merged;
    }

    /// <summary>Downloads, from any online PC, the newest published driver for each row through fe3.</summary>
    public async Task<ActionOutcome> FetchFromWindowsUpdateAsync(IReadOnlyList<DeviceView> rows, OperationReporter report)
    {
        var info = store.LoadInfo() ?? throw new InvalidOperationException("The library has no library.json.");
        var devices = store.LoadDevices();
        var check = store.LoadLastCheck();
        var checkRows = new List<CheckRow>();
        var skipped = new List<string>();
        foreach (var row in rows)
        {
            // The row shows one published update; that update is what gets downloaded. A device can have several
            // extension rows, so "the device's extension" would not say which.
            var mine = check?.Rows.Where(r => r.InstanceId.Equals(row.Device.InstanceId, StringComparison.OrdinalIgnoreCase) && r.Kind == row.Kind).ToList() ?? [];
            var match = mine.FirstOrDefault(r => r.Newest.UpdateId.Equals(row.WindowsUpdate?.UpdateId, StringComparison.OrdinalIgnoreCase))
                        ?? (row.IsExtension ? null : mine.FirstOrDefault());
            if (match is null) skipped.Add($"{row.Name}: not covered by a Windows Update check yet (Check > Windows Update first)");
            else if (row.Held is not null && row.Held.UpdateIds.Contains(match.Newest.UpdateId, StringComparer.OrdinalIgnoreCase))
                skipped.Add($"{row.Name}: the library already holds {match.Newest.Version}");
            else checkRows.Add(match);
        }
        if (checkRows.Count == 0) return new ActionOutcome([], [], [], skipped);

        using var fe3 = new Fe3Client(info);
        var outcome = await new FetchService(fe3, Packages, fe3.Http)
            .RunAsync(store, devices, checkRows, report.Status, report.Progress, report.Stage, report.Cancel);
        var retired = Tidy(report);
        return new ActionOutcome(outcome.Added, outcome.AlreadyPresent, outcome.Failed.Select(f => (f.Row.DeviceName, f.Reason)).ToList(), skipped) { Retired = retired };
    }

    /// <summary>Searches the Catalog for the given devices and merges the outcome into catalog-queries.json.</summary>
    public async Task<List<CatalogQuery>> CheckCatalogAsync(IReadOnlyList<Catalog.CatalogTarget> targets, OperationReporter report)
    {
        var info = store.LoadInfo() ?? throw new InvalidOperationException("The library has no library.json.");
        var existing = store.LoadCatalogQueries();
        using var client = new Catalog.CatalogClient();
        var updated = await new Catalog.CatalogCheckService(client, info.Target).CheckAsync(targets, existing, report);
        var merged = existing.Where(q => !updated.Any(u => u.Key == q.Key)).Concat(updated).ToList();
        store.SaveCatalogQueries(merged);
        var matched = updated.Count(q => q.Match is not null);
        var failed = updated.Count(q => q.LastError.Length > 0);
        report.Status($"MS Catalog: {updated.Count} item(s) searched, {matched} matched, {updated.Count - matched - failed} without a match, {failed} failed." +
                      (report.Cancel.IsCancellationRequested ? " Stopped by you; results so far are kept." : ""));
        return merged;
    }

    /// <summary>Stores a search string the user typed (or clears it back to guessing when empty) without searching.</summary>
    /// <param name="ignoreRelease">Keep entries tagged only for a newer Windows release; null keeps the saved choice.</param>
    public void SetCatalogQuery(DeviceRecord device, string query, bool preferNewest = false, string kind = "Driver", bool? ignoreRelease = null)
    {
        var queries = store.LoadCatalogQueries();
        var existing = queries.FirstOrDefault(q => q.InstanceId.Equals(device.InstanceId, StringComparison.OrdinalIgnoreCase) && q.Kind == kind);
        var trimmed = query.Trim();
        var record = (existing ?? new CatalogQuery { InstanceId = device.InstanceId, Kind = kind, DeviceName = device.Name }) with
        {
            Query = trimmed, EditedByUser = trimmed.Length > 0, EditedUtc = trimmed.Length > 0 ? DateTime.UtcNow : null, PreferNewest = preferNewest,
            IgnoreRelease = ignoreRelease ?? existing?.IgnoreRelease ?? false,
        };
        // Re-pick between the two recorded matches without searching again.
        if (record.Match is not null || record.Alternate is not null)
        {
            var specific = record.Match?.IsHardwareIdMatch == true ? record.Match : record.Alternate?.IsHardwareIdMatch == true ? record.Alternate : null;
            var generic = record.Match?.IsHardwareIdMatch == false ? record.Match : record.Alternate?.IsHardwareIdMatch == false ? record.Alternate : null;
            var shown = preferNewest && generic is not null && specific is not null && LibraryTidy.CompareAge(generic.Version, generic.Date, specific.Version, specific.Date) > 0
                ? generic : specific ?? generic;
            record = record with { Match = shown, Alternate = shown == specific ? generic : specific };
        }
        store.SaveCatalogQueries(queries.Where(q => q.Key != record.Key).Append(record));
    }

    /// <summary>Downloads, from any online PC, the Catalog entry each row's search settled on.</summary>
    public async Task<ActionOutcome> FetchFromCatalogAsync(IReadOnlyList<DeviceView> rows, OperationReporter report)
    {
        var devices = store.LoadDevices();
        var ready = new List<DeviceView>();
        var skipped = new List<string>();
        foreach (var row in rows)
        {
            // Extension rows of one device share the device's Catalog search; the match belongs to the row that shows it.
            var match = row.Catalog is null ? null : row.CatalogQuery?.Match;
            if (match is null) skipped.Add($"{row.Name}: no MS Catalog match yet (Check > MS Catalog, or right-click > Search MS Catalog for this device)");
            else if (row.Held is not null && row.Held.UpdateIds.Contains(match.UpdateId, StringComparer.OrdinalIgnoreCase))
                skipped.Add($"{row.Name}: the library already holds {match.Version}");
            else ready.Add(row);
        }
        if (ready.Count == 0) return new ActionOutcome([], [], [], skipped);

        using var client = new Catalog.CatalogClient();
        var outcome = await new Catalog.CatalogFetchService(client, Packages, client.Http)
            .RunAsync(store, devices, ready, report.Status, report.Progress, report.Stage, report.Cancel);
        var retired = Tidy(report);
        return new ActionOutcome(outcome.Added, outcome.AlreadyPresent, outcome.Failed.Select(f => (f.Row.Name, f.Reason)).ToList(), skipped) { Retired = retired };
    }

    /// <summary>
    /// On the laptop: the agent first, then the online service for the rows the agent has no offer for. The agent only
    /// offers what it would install, so a device already on the newest driver gets nothing from it, while the service
    /// publishes that same driver to anyone who asks with the hardware IDs.
    /// </summary>
    public async Task<ActionOutcome> DownloadOnLaptopAsync(IReadOnlyList<DeviceView> rows, OperationReporter report)
    {
        var unoffered = new List<DeviceView>();
        var agent = await Task.Run(() => DownloadThroughAgent(rows, report, unoffered));
        if (unoffered.Count == 0 || report.Cancel.IsCancellationRequested) return agent;

        report.Status($"Windows Update offers nothing to install for {unoffered.Count} row(s); asking the online service for what it publishes...");
        var service = await FetchFromWindowsUpdateAsync(unoffered, report);
        return new ActionOutcome(
            agent.Added.Concat(service.Added).ToList(), agent.AlreadyPresent.Concat(service.AlreadyPresent).ToList(),
            agent.Failed.Concat(service.Failed).ToList(), agent.Skipped.Concat(service.Skipped).ToList())
        { Retired = agent.Retired.Concat(service.Retired).ToList() };
    }

    /// <summary>On the laptop itself, with admin rights: downloads the rows' offers through the Windows Update Agent (OEM targeting, cache reuse).</summary>
    /// <param name="unoffered">When given, rows the agent has no offer for are put here instead of being reported as skipped.</param>
    public ActionOutcome DownloadThroughAgent(IReadOnlyList<DeviceView> rows, OperationReporter report, List<DeviceView>? unoffered = null)
    {
        if (!Diagnostics.IsAdministrator())
            throw new InvalidOperationException("Downloading through the Windows Update Agent needs administrator rights.");
        var wua = new WuaClient();
        report.Status("Asking Windows Update which drivers apply (this can take a few minutes)...");
        var offers = wua.SearchDriverOffers();
        var devices = store.LoadDevices();
        var wanted = new List<DriverOffer>();
        var skipped = new List<string>();
        foreach (var row in rows)
        {
            var ids = row.Device.HardwareIds.Concat(row.Device.CompatibleIds).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var mine = offers.Where(o => ids.Contains(o.DriverHardwareId) && o.DriverClass.Equals("Extension", StringComparison.OrdinalIgnoreCase) == row.IsExtension).ToList();
            // An extension row is one of possibly several extensions of the device: only the very update the row shows
            // is its offer. The agent does not offer what is already installed; such a row goes to the online service.
            var newest = row.IsExtension
                ? mine.FirstOrDefault(o => o.UpdateId.Equals(row.WindowsUpdate?.UpdateId, StringComparison.OrdinalIgnoreCase))
                : OfferSelector.SelectNewest(mine).Select(c => c.Offer).FirstOrDefault();
            if (newest is null && unoffered is not null) unoffered.Add(row);
            else if (newest is null) skipped.Add($"{row.Name}: Windows Update offers nothing for it right now");
            else if (row.Held is not null && row.Held.UpdateIds.Contains(newest.UpdateId, StringComparer.OrdinalIgnoreCase))
                skipped.Add($"{row.Name}: the library already holds {newest.Title}");
            else if (!wanted.Any(w => w.UpdateId == newest.UpdateId)) wanted.Add(newest);
        }
        if (wanted.Count == 0) return new ActionOutcome([], [], [], skipped);

        var outcome = new DownloadService(wua, Packages).Run(store, devices, wanted, report.Status, report.Progress, report.Stage, report.Cancel);
        var retired = Tidy(report);
        return new ActionOutcome(outcome.Added, outcome.AlreadyPresent, outcome.Failed.Select(f => (f.Offer.Title, f.Reason)).ToList(), skipped) { Retired = retired };
    }

    /// <summary>On the laptop itself, with admin rights: installs the rows' library packages with pnputil, then rereads the devices.</summary>
    public (List<InstallResult> Results, List<string> Skipped) InstallFromLibrary(IReadOnlyList<DeviceView> rows, OperationReporter report)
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
        var results = ready.Count == 0 ? [] : new InstallService(new PnpInventory()).Install(store, ready, report);
        return (results, skipped);
    }

    /// <summary>
    /// Takes the rows' held packages out of the library (moved to History\Removed, never deleted). A package is removed
    /// whole: one that serves several devices or carries several INFs leaves all of their rows.
    /// </summary>
    public (List<PackageRecord> Removed, List<string> Skipped) RemoveFromLibrary(IReadOnlyList<DeviceView> rows)
    {
        var skipped = rows.Where(r => r.Held is null).Select(r => $"{r.Name}: nothing in the library for it").ToList();
        var removed = new List<PackageRecord>();
        foreach (var package in rows.Where(r => r.Held is not null).Select(r => r.Held!).DistinctBy(p => p.Folder, StringComparer.OrdinalIgnoreCase))
        {
            store.Remove(package);
            Log.Info($"  - {(package.IsFirmware ? "Firmware" : "Drivers")}\\{package.Folder}  (moved to History\\Removed)");
            removed.Add(package);
        }
        return (removed, skipped);
    }

    /// <summary>From any PC: adds the drivers found in a folder the user chose (an extracted vendor download).</summary>
    public ActionOutcome ImportFromFolder(string folder, OperationReporter report)
    {
        var outcome = new ImportService(Packages).Run(store, folder, report.Status, report.Cancel);
        return outcome with { Retired = Tidy(report) };
    }

    /// <summary>On the laptop itself: copies the rows' installed drivers out of the driver store.</summary>
    public ActionOutcome SaveFromLaptop(IReadOnlyList<DeviceView> rows, OperationReporter report)
    {
        report.Status("Reading the driver store...");
        var devices = store.LoadDevices();
        var candidates = CollectService.FindCandidates(new DriverStore().GetThirdPartyPackages(), devices, MachineInfo.OsInstalledOn());
        var selected = new List<CollectCandidate>();
        var skipped = new List<string>();
        foreach (var row in rows)
        {
            var mine = candidates.Where(c => c.InUse && c.Devices.Any(d => d.InstanceId.Equals(row.Device.InstanceId, StringComparison.OrdinalIgnoreCase))
                                           && (c.Reason == "extension") == row.IsExtension
                                           // an extension row stands for one INF of possibly several on the device
                                           && (!row.IsExtension || c.Package.Inf.ExtensionKey.Equals(row.ExtensionKey, StringComparison.OrdinalIgnoreCase)
                                                                 || c.Package.Inf.FileName.Equals(row.ExtensionKey, StringComparison.OrdinalIgnoreCase))).ToList();
            if (mine.Count == 0)
                skipped.Add(row.ComesWithWindows ? $"{row.Name}: its driver comes with Windows; nothing to save" : $"{row.Name}: no third-party driver in use in the driver store");
            foreach (var c in mine.Where(c => !selected.Contains(c))) selected.Add(c);
        }
        if (selected.Count == 0) return new ActionOutcome([], [], [], skipped);

        List<DriverHistoryEntry> history;
        try { history = new WuaClient().GetUpdateHistory(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Detail("update history unavailable: " + ex);
            history = [];
        }
        var outcome = new CollectService(Packages).Run(store, selected, history, report.Status, report.Cancel);
        var retired = Tidy(report);
        return new ActionOutcome(outcome.Added, outcome.AlreadyPresent, outcome.Failed.Select(f => (f.Candidate.Package.Inf.FileName, f.Reason)).ToList(), skipped) { Retired = retired };
    }

    private List<string> Tidy(OperationReporter report)
    {
        var tidy = LibraryTidy.Run(store);
        var retired = new List<string>();
        foreach (var s in tidy.Superseded)
        {
            var line = $"{s.Package.Folder}: already covered by {s.ReplacedBy.Folder} (same INFs at the same or a newer version, same hardware); kept under History\\Superseded";
            report.Status("Retired " + line);
            retired.Add(line);
        }
        foreach (var o in tidy.Overlaps)
            report.Status($"Partial overlap kept for you to judge: {o.First.Folder} and {o.Second.Folder} share {string.Join(", ", o.SharedInfs)}");
        return retired;
    }
}
