using WUDriverKit.Library;

namespace WUDriverKit.WindowsUpdate;

public interface IWindowsUpdateClient
{
    /// <summary>Asks Microsoft's public update service which drivers and firmware apply to this machine.</summary>
    List<DriverOffer> SearchDriverOffers();

    /// <summary>Downloads an offer from the last search and copies its payload files (CABs) into the folder. Requires administrator rights.</summary>
    void DownloadTo(DriverOffer offer, string folder, Action<DownloadProgress>? onProgress = null);

    /// <summary>Successful installs from this machine's Windows Update history, newest first.</summary>
    List<DriverHistoryEntry> GetUpdateHistory();
}

public sealed record DownloadProgress(int Percent, long BytesDone, long BytesTotal, string Stage = "downloading");

/// <summary>Late-bound Windows Update Agent COM client.</summary>
public sealed class WuaClient : IWindowsUpdateClient
{
    private const int ServerSelectionWindowsUpdate = 2;
    private const int ResultSucceeded = 2;
    private const int ResultSucceededWithErrors = 3;

    private readonly Dictionary<string, object> _updates = new(StringComparer.OrdinalIgnoreCase);
    private dynamic? _session;

    private dynamic Session => _session ??= Create("Microsoft.Update.Session");

    public List<DriverOffer> SearchDriverOffers()
    {
        Session.ClientApplicationID = "WUDriverKit";
        dynamic searcher = Session.CreateUpdateSearcher();
        searcher.ServerSelection = ServerSelectionWindowsUpdate;
        searcher.Online = true;
        dynamic result = searcher.Search("IsInstalled=0 and Type='Driver'");

        _updates.Clear();
        var offers = new List<DriverOffer>();
        foreach (dynamic update in result.Updates)
        {
            var offer = new DriverOffer
            {
                UpdateId = (string)update.Identity.UpdateID,
                RevisionNumber = (int)update.Identity.RevisionNumber,
                Title = (string)update.Title,
                DriverClass = (string?)update.DriverClass ?? "",
                DriverProvider = (string?)update.DriverProvider ?? "",
                DriverManufacturer = (string?)update.DriverManufacturer ?? "",
                DriverModel = (string?)update.DriverModel ?? "",
                DriverHardwareId = ((string?)update.DriverHardwareID ?? "").ToUpperInvariant(),
                DriverVerDate = update.DriverVerDate is DateTime date ? date.Date : null,
                MaxDownloadSizeBytes = Convert.ToInt64(update.MaxDownloadSize),
                AutoSelect = (bool)update.AutoSelectOnWebSites,
                BrowseOnly = (bool)update.BrowseOnly,
                IsDownloaded = (bool)update.IsDownloaded,
            };
            offers.Add(offer);
            _updates[offer.UpdateId] = update;
            Log.Detail($"offer {offer.UpdateId} rev {offer.RevisionNumber} | {offer.Title} | {offer.DriverClass} | {offer.DriverHardwareId} | auto={offer.AutoSelect} browseOnly={offer.BrowseOnly}");
        }
        return offers.OrderBy(o => o.DriverClass).ThenBy(o => o.Title).ToList();
    }

    public void DownloadTo(DriverOffer offer, string folder, Action<DownloadProgress>? onProgress = null)
    {
        if (!_updates.TryGetValue(offer.UpdateId, out var found))
            throw new InvalidOperationException($"'{offer.Title}' is not part of the last Windows Update search.");
        dynamic update = found;

        if (!(bool)update.EulaAccepted) update.AcceptEula();
        if (!(bool)update.IsDownloaded)
        {
            dynamic collection = Create("Microsoft.Update.UpdateColl");
            collection.Add(update);
            dynamic downloader = Session.CreateUpdateDownloader();
            downloader.Updates = collection;
            dynamic result = Download(downloader, offer, onProgress);
            var code = (int)result.ResultCode;
            var hresult = (int)result.GetUpdateResult(0).HResult;
            Log.Detail($"download {offer.UpdateId} result={code} hresult=0x{hresult:X8}");
            if (code is not (ResultSucceeded or ResultSucceededWithErrors))
                throw new InvalidOperationException(
                    $"Windows Update could not download '{offer.Title}' (result {code}, 0x{hresult:X8}).");
        }

        else Log.Detail($"download {offer.UpdateId} skipped: already in the Windows Update cache");

        Directory.CreateDirectory(folder);
        using var copying = new CancellationTokenSource();
        var watcher = onProgress is null ? Task.CompletedTask : WatchCopy(folder, offer.MaxDownloadSizeBytes, onProgress, copying.Token);
        try
        {
            var bundled = (int)update.BundledUpdates.Count;
            if (bundled == 0) update.CopyFromCache(folder, false);
            else foreach (dynamic child in update.BundledUpdates) child.CopyFromCache(folder, false);
        }
        finally
        {
            copying.Cancel();
            watcher.Wait();
        }
    }

    /// <summary>CopyFromCache blocks without reporting anything, so progress is read from the bytes arriving in the folder.</summary>
    private static Task WatchCopy(string folder, long expectedBytes, Action<DownloadProgress> onProgress, CancellationToken stop) =>
        Task.Run(() =>
        {
            const string stage = "copying from the Windows Update cache";
            while (!stop.IsCancellationRequested)
            {
                long copied = 0;
                try { copied = new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length); }
                catch (IOException) { /* files are still being written; the next poll counts them */ }
                catch (UnauthorizedAccessException) { /* same: progress is an estimate, the copy itself reports failure */ }
                // The expected size is Windows Update's estimate; never claim completion before the copy returns.
                var percent = expectedBytes > 0 ? (int)Math.Min(99, copied * 100 / expectedBytes) : 0;
                onProgress(new DownloadProgress(percent, copied, Math.Max(expectedBytes, copied), stage));
                stop.WaitHandle.WaitOne(250);
            }
        });

    /// <summary>Downloads asynchronously so progress can be polled; falls back to the blocking call if that is refused.</summary>
    private static dynamic Download(dynamic downloader, DriverOffer offer, Action<DownloadProgress>? onProgress)
    {
        if (onProgress is null) return downloader.Download();
        dynamic job;
        try
        {
            var callback = new IgnoredDownloadCallback();
            job = downloader.BeginDownload(callback, callback, null);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Detail($"async download unavailable for {offer.UpdateId} (0x{ex.HResult:X8} {ex.Message}); using blocking download");
            return downloader.Download();
        }

        while (!(bool)job.IsCompleted)
        {
            dynamic progress = job.GetProgress();
            onProgress(new DownloadProgress((int)progress.PercentComplete,
                Convert.ToInt64(progress.TotalBytesDownloaded), Convert.ToInt64(progress.TotalBytesToDownload)));
            Thread.Sleep(200);
        }
        return downloader.EndDownload(job);
    }

    public List<DriverHistoryEntry> GetUpdateHistory()
    {
        const int operationInstall = 1;
        dynamic searcher = Session.CreateUpdateSearcher();
        var count = (int)searcher.GetTotalHistoryCount();
        var entries = new List<DriverHistoryEntry>();
        if (count == 0) return entries;
        foreach (dynamic entry in searcher.QueryHistory(0, count))
        {
            if ((int)entry.Operation != operationInstall) continue;
            if ((int)entry.ResultCode is not (ResultSucceeded or ResultSucceededWithErrors)) continue;
            entries.Add(new DriverHistoryEntry(
                (string)entry.UpdateIdentity.UpdateID, (string?)entry.Title ?? "", entry.Date is DateTime date ? date : null));
        }
        Log.Detail($"update history: {entries.Count} successful installs of {count} entries");
        return entries;
    }

    private static dynamic Create(string progId)
    {
        var type = Type.GetTypeFromProgID(progId)
            ?? throw new InvalidOperationException("Windows Update Agent is not available on this machine.");
        return Activator.CreateInstance(type)!;
    }
}
