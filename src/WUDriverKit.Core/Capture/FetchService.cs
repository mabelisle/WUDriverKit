using System.Security.Cryptography;
using WUDriverKit.Library;
using WUDriverKit.Packages;
using WUDriverKit.WindowsUpdate;

namespace WUDriverKit.Capture;

public sealed record FetchFailure(CheckRow Row, string Reason);

public sealed record FetchOutcome(List<PackageRecord> Added, List<PackageRecord> AlreadyPresent, List<FetchFailure> Failed);

/// <summary>Downloads drivers that check found, from any online PC, and files them through the same package pipeline as download.</summary>
public sealed class FetchService(IDriverPublisher publisher, PackageBuilder packages, HttpClient http)
{
    public async Task<FetchOutcome> RunAsync(LibraryStore store, IReadOnlyList<DeviceRecord> devices, IReadOnlyList<CheckRow> rows,
        Action<string> status, Action<DownloadProgress>? onProgress = null, Action<string>? onStage = null, CancellationToken cancel = default)
    {
        var outcome = new FetchOutcome([], [], []);
        // Several devices can point at the same driver; download it once.
        var wanted = rows.GroupBy(r => r.Newest.UpdateId + "/" + r.Newest.Revision, StringComparer.OrdinalIgnoreCase).ToList();
        for (var i = 0; i < wanted.Count; i++)
        {
            if (cancel.IsCancellationRequested) break;   // what was downloaded so far is kept
            var group = wanted[i];
            var driver = group.First().Newest;
            status($"[{i + 1}/{wanted.Count}] {driver.Title}");
            var payload = store.PathOf(Path.Combine("Cache", "wu", Guid.NewGuid().ToString("N")[..8]));
            try
            {
                Directory.CreateDirectory(payload);
                var files = await publisher.GetFilesAsync(driver);
                for (var f = 0; f < files.Count; f++)
                    await DownloadAsync(files[f], Path.Combine(payload, files.Count == 1 ? "payload.cab" : $"payload{f + 1}.cab"), onProgress);

                onStage?.Invoke("unpacking and checking signatures...");
                var (package, isNew) = packages.Build(store, SeedFor(driver, group.Select(r => r.InstanceId), devices), payload);
                (isNew ? outcome.Added : outcome.AlreadyPresent).Add(package);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log.Detail($"fetch failed for {driver.UpdateId} '{driver.Title}': {ex}");
                outcome.Failed.Add(new FetchFailure(group.First(), ex.Message));
            }
            finally
            {
                onStage?.Invoke("");
                PackageBuilder.DeleteQuietly(payload);
            }
        }
        return outcome;
    }

    private async Task DownloadAsync(PublishedFile file, string target, Action<DownloadProgress>? onProgress)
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

    /// <summary>The service states each file's digest; a download that does not match it is never accepted.</summary>
    private static void Verify(PublishedFile file, string path)
    {
        if (file.DigestBase64.Length == 0) throw new InvalidOperationException("Windows Update gave no digest for the file; refusing an unverifiable download.");
        var expected = Convert.FromBase64String(file.DigestBase64);
        using var stream = File.OpenRead(path);
        var actual = expected.Length == 32 ? SHA256.HashData(stream) : SHA1.HashData(stream);
        if (!actual.AsSpan().SequenceEqual(expected))
            throw new InvalidOperationException("The downloaded file does not match the digest Windows Update published for it.");
        Log.Detail($"digest verified ({(expected.Length == 32 ? "SHA-256" : "SHA-1")}) for {Path.GetFileName(path)}");
    }

    private static PackageSeed SeedFor(PublishedDriver driver, IEnumerable<string> instanceIds, IReadOnlyList<DeviceRecord> devices)
    {
        var ids = instanceIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new PackageSeed
        {
            Source = "WindowsUpdate",
            NameHint = driver.Model,
            PublishedModel = driver.Model,
            HardwareIdHint = driver.HardwareIds.FirstOrDefault() ?? "",
            Title = driver.Title,
            TitleSource = "WindowsUpdatePublished",
            UpdateId = driver.UpdateId,
            OfferedAsOptional = !driver.AutoSelect,
            IsFirmware = driver.IsFirmware,
            FallbackProvider = driver.Provider,
            FallbackClass = driver.Class,
            FallbackVersion = driver.Version,
            FallbackDate = driver.Date,
            AppliesTo = devices.Where(d => ids.Contains(d.InstanceId)).Select(PackageSeed.ToPackageDevice).ToList(),
            PresentDevices = devices,
        };
    }
}
