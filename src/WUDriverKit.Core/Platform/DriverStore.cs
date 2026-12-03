using System.Security.Cryptography;
using WUDriverKit.Packages;

namespace WUDriverKit.Platform;

/// <summary>A third-party driver package staged in the Windows driver store.</summary>
/// <param name="StagedOn">When the package entered the driver store (creation time of its oemNN.inf).</param>
public sealed record StorePackage(string OemInf, string Folder, InfFile Inf, DateTime? StagedOn = null);

public interface IDriverStore
{
    List<StorePackage> GetThirdPartyPackages();
}

/// <summary>
/// Finds third-party packages without pnputil (whose output is localized): each %windir%\INF\oemNN.inf is a copy
/// of the INF inside its FileRepository folder, so they are paired by content hash.
/// </summary>
public sealed class DriverStore : IDriverStore
{
    private readonly string _infFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF");
    private readonly string _repository = Path.Combine(Environment.SystemDirectory, "DriverStore", "FileRepository");

    public List<StorePackage> GetThirdPartyPackages()
    {
        var byHash = new Dictionary<string, string>();
        foreach (var folder in Directory.GetDirectories(_repository))
            foreach (var inf in Directory.GetFiles(folder, "*.inf"))
                byHash.TryAdd(Hash(inf), inf);

        var packages = new List<StorePackage>();
        foreach (var oem in Directory.GetFiles(_infFolder, "oem*.inf"))
        {
            if (!byHash.TryGetValue(Hash(oem), out var original))
            {
                Log.Detail($"driver store: no FileRepository match for {Path.GetFileName(oem)}");
                continue;
            }
            packages.Add(new StorePackage(Path.GetFileName(oem), Path.GetDirectoryName(original)!, InfFile.Load(original),
                File.GetCreationTime(oem)));
        }
        return packages;
    }

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}
