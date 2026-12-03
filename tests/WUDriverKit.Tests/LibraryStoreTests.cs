using WUDriverKit.Library;

namespace WUDriverKit.Tests;

public sealed class LibraryStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "uck-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    /// <summary>package.json names an INF by file name only; the Intel graphics package carries four IntcDAud.inf, one per
    /// DisplayAudio\&lt;version&gt; subfolder (Edge Gateway 5200, 2026-10-08), and the user looked for the audio driver in vain.</summary>
    [Fact]
    public void A_bundled_inf_is_found_inside_its_package_by_name_and_version()
    {
        var store = new LibraryStore(_root);
        var package = new PackageRecord { Folder = "Display - Intel Corporation - Intel UHD Graphics 630 - 31.0.101.2140" };
        var folder = store.PathOf(Path.Combine("Drivers", package.Folder));
        Write(Path.Combine(folder, "iigd_dch.inf"), "04/11/2025,31.0.101.2140");
        Write(Path.Combine(folder, "DisplayAudio", "10.26", "IntcDAud.inf"), "04/29/2024,10.26.0.14");
        Write(Path.Combine(folder, "DisplayAudio", "10.27", "IntcDAud.inf"), "04/29/2024,10.27.0.14");

        Assert.Equal(@"DisplayAudio\10.27\IntcDAud.inf", store.InfPathIn(package, new PackageInf { FileName = "IntcDAud.inf", Version = "10.27.0.14" }));
        Assert.Equal("iigd_dch.inf", store.InfPathIn(package, new PackageInf { FileName = "iigd_dch.inf", Version = "31.0.101.2140" }));
        // Not there, or no copy carries that version: the file name alone, never a guess.
        Assert.Equal("IntcDAud.inf", store.InfPathIn(package, new PackageInf { FileName = "IntcDAud.inf", Version = "11.1.0.23" }));
        Assert.Equal("HdBusExt.inf", store.InfPathIn(package, new PackageInf { FileName = "HdBusExt.inf", Version = "31.0.101.2140" }));
    }

    private static void Write(string path, string driverVer)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, $"[Version]\r\nSignature=\"$WINDOWS NT$\"\r\nDriverVer = {driverVer}\r\n");
    }
}
