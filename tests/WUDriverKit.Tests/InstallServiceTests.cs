using WUDriverKit.Capture;

namespace WUDriverKit.Tests;

public sealed class InstallServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "uck-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    /// <summary>Seen with Realtek's SoftwareComponent package: only the root INF was installed, the ASIO one in a subfolder never was.</summary>
    [Fact]
    public void Infs_in_subfolders_are_installed_too()
    {
        Directory.CreateDirectory(Path.Combine(_root, "RealtekASIO_15"));
        Directory.CreateDirectory(Path.Combine(_root, "RealtekHSA_393"));
        File.WriteAllText(Path.Combine(_root, "RealtekService.inf"), "");
        File.WriteAllText(Path.Combine(_root, "RealtekASIO_15", "RealtekASIO.inf"), "");
        File.WriteAllText(Path.Combine(_root, "RealtekHSA_393", "RealtekHSA.inf"), "");
        File.WriteAllText(Path.Combine(_root, "realtekservice.cat"), "");

        var infs = InstallService.InfsOf(_root).Select(Path.GetFileName).ToList();

        Assert.Equal(["RealtekASIO.inf", "RealtekHSA.inf", "RealtekService.inf"], infs);
    }
}
