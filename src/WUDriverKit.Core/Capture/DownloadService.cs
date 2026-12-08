using WUDriverKit.Library;
using WUDriverKit.Packages;
using WUDriverKit.WindowsUpdate;

namespace WUDriverKit.Capture;

public sealed record DownloadFailure(DriverOffer Offer, string Reason);

public sealed record DownloadOutcome(List<PackageRecord> Added, List<PackageRecord> AlreadyPresent,
    List<DownloadFailure> Failed);

/// <summary>Saves the chosen offers into the library without installing anything.</summary>
public sealed class DownloadService(IWindowsUpdateClient wua, PackageBuilder packages)
{
    public DownloadOutcome Run(LibraryStore store, IReadOnlyList<DeviceRecord> devices,
        IReadOnlyList<DriverOffer> selected, Action<string> status,
        Action<DownloadProgress>? onProgress = null, Action<string>? onStage = null, CancellationToken cancel = default)
    {
        var outcome = new DownloadOutcome([], [], []);
        for (var i = 0; i < selected.Count; i++)
        {
            if (cancel.IsCancellationRequested) break;   // what was downloaded so far is kept
            var offer = selected[i];
            status($"[{i + 1}/{selected.Count}] {offer.Title} ({offer.MaxDownloadSizeBytes / 1048576.0:F1} MB)");
            var payload = store.PathOf(Path.Combine("Cache", "wu", Guid.NewGuid().ToString("N")[..8]));
            try
            {
                wua.DownloadTo(offer, payload, onProgress);
                onStage?.Invoke("unpacking and checking signatures (large drivers take a moment)...");
                var (package, isNew) = packages.Build(store, PackageSeed.FromOffer(offer, devices), payload);
                (isNew ? outcome.Added : outcome.AlreadyPresent).Add(package);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log.Detail($"download failed for {offer.UpdateId} '{offer.Title}': 0x{ex.HResult:X8} {ex}");
                outcome.Failed.Add(new DownloadFailure(offer, ex.Message));
            }
            finally
            {
                onStage?.Invoke("");
                PackageBuilder.DeleteQuietly(payload);
            }
        }
        return outcome;
    }
}
