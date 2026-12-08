using System.Security.Cryptography;
using WUDriverKit.Capture;
using WUDriverKit.Library;
using WUDriverKit.Packages;
using WUDriverKit.WindowsUpdate;

namespace WUDriverKit.Catalog;

public sealed record CatalogFetchFailure(DeviceView Row, string Reason);

public sealed record CatalogFetchOutcome(List<PackageRecord> Added, List<PackageRecord> AlreadyPresent, List<CatalogFetchFailure> Failed);

/// <summary>Downloads the Catalog entry a row's search settled on and files it through the package pipeline.</summary>
public sealed class CatalogFetchService(ICatalogClient client, PackageBuilder packages, HttpClient http)
{
    public async Task<CatalogFetchOutcome> RunAsync(LibraryStore store, IReadOnlyList<DeviceRecord> devices, IReadOnlyList<DeviceView> rows,
        Action<string> status, Action<DownloadProgress>? onProgress = null, Action<string>? onStage = null, CancellationToken cancel = default)
    {
        var outcome = new CatalogFetchOutcome([], [], []);
        // Several devices can settle on the same Catalog entry (chipset packages); download it once.
        var wanted = rows.Where(r => r.CatalogQuery?.Match is not null)
            .GroupBy(r => r.CatalogQuery!.Match!.UpdateId, StringComparer.OrdinalIgnoreCase).ToList();
        for (var i = 0; i < wanted.Count; i++)
        {
            if (cancel.IsCancellationRequested) break;
            var group = wanted[i];
            var match = group.First().CatalogQuery!.Match!;
            status($"[{i + 1}/{wanted.Count}] {match.Title}");
            var payload = store.PathOf(Path.Combine("Cache", "catalog", Guid.NewGuid().ToString("N")[..8]));
            try
            {
                Directory.CreateDirectory(payload);
                var files = await client.GetFilesAsync(match.UpdateId);
                for (var f = 0; f < files.Count; f++)
                    await DownloadAsync(files[f], Path.Combine(payload, files.Count == 1 ? "payload.cab" : $"payload{f + 1}.cab"), onProgress);

                onStage?.Invoke("unpacking and checking signatures...");
                var (package, isNew) = packages.Build(store, SeedFor(match, group.Select(r => r.Device.InstanceId), devices), payload);
                (isNew ? outcome.Added : outcome.AlreadyPresent).Add(package);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log.Detail($"catalog fetch failed for {match.UpdateId} '{match.Title}': {ex}");
                outcome.Failed.Add(new CatalogFetchFailure(group.First(), ex.Message));
            }
            finally
            {
                onStage?.Invoke("");
                PackageBuilder.DeleteQuietly(payload);
            }
        }
        return outcome;
    }

    private async Task DownloadAsync(CatalogFile file, string target, Action<DownloadProgress>? onProgress)
    {
        using var response = await http.GetAsync(file.Url, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        var total = response.Content.Headers.ContentLength ?? 0;
        await using (var input = await response.Content.ReadAsStreamAsync())
        await using (var output = File.Create(target))
        {
            var buffer = new byte[1 << 16];
            long done = 0;
            var lastReport = DateTime.MinValue;
            int read;
            while ((read = await input.ReadAsync(buffer)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read));
                done += read;
                if (onProgress is not null && (DateTime.UtcNow - lastReport).TotalMilliseconds > 200)
                {
                    lastReport = DateTime.UtcNow;
                    onProgress(new DownloadProgress(total > 0 ? (int)(done * 100 / total) : 0, done, total));
                }
            }
        }
        Verify(file, target);
    }

    /// <summary>The download dialog states SHA-256 (and SHA-1) for each file; a download that matches neither is never accepted.</summary>
    private static void Verify(CatalogFile file, string path)
    {
        var expected = file.Sha256Base64.Length > 0 ? file.Sha256Base64 : file.Sha1Base64;
        if (expected.Length == 0) throw new InvalidOperationException("The MS Catalog gave no checksum for the file; refusing an unverifiable download.");
        var bytes = Convert.FromBase64String(expected);
        using var stream = File.OpenRead(path);
        var actual = bytes.Length == 32 ? SHA256.HashData(stream) : SHA1.HashData(stream);
        if (!actual.AsSpan().SequenceEqual(bytes))
            throw new InvalidOperationException("The downloaded file does not match the checksum the MS Catalog published for it.");
        Log.Detail($"checksum verified ({(bytes.Length == 32 ? "SHA-256" : "SHA-1")}) for {Path.GetFileName(path)}");
    }

    private static PackageSeed SeedFor(CatalogMatch match, IEnumerable<string> instanceIds, IReadOnlyList<DeviceRecord> devices)
    {
        var ids = instanceIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new PackageSeed
        {
            Source = "Catalog",
            NameHint = devices.FirstOrDefault(d => ids.Contains(d.InstanceId))?.Name ?? match.Title,
            HardwareIdHint = match.MatchedHardwareId,
            Title = match.Title,
            TitleSource = "Catalog",
            UpdateId = match.UpdateId,
            FallbackProvider = match.Provider,
            FallbackClass = match.Class,
            FallbackVersion = match.Version,
            FallbackDate = match.Date,
            AppliesTo = devices.Where(d => ids.Contains(d.InstanceId)).Select(PackageSeed.ToPackageDevice).ToList(),
            PresentDevices = devices,
        };
    }
}
