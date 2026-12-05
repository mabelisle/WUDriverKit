using System.Net;
using System.Security.Cryptography;
using System.Text;
using WUDriverKit.Capture;
using WUDriverKit.Library;
using WUDriverKit.Packages;
using WUDriverKit.WindowsUpdate;

namespace WUDriverKit.Tests;

public sealed class FetchTests : IDisposable
{
    private const string Gpu = @"PCI\VEN_8086&DEV_9A49&SUBSYS_0B601028";

    private const string Inf = """
        [Version]
        Class = Display
        Provider = %Intel%
        DriverVer = 06/17/2026,32.0.101.7088
        [Manufacturer]
        %Intel% = Models,NTamd64
        [Models.NTamd64]
        %GPU% = Install, PCI\VEN_8086&DEV_9A49&SUBSYS_0B601028
        [Strings]
        Intel = "Intel Corporation"
        GPU = "Intel(R) Iris(R) Xe Graphics"
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "uck-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed class FakePublisher(string digest) : IDriverPublisher
    {
        public Task<List<PublishedDriver>> FindDriversAsync(IReadOnlyList<DeviceRecord> devices, Action<string> status, CancellationToken cancel = default) => Task.FromResult(new List<PublishedDriver>());
        public Task<List<PublishedFile>> GetFilesAsync(PublishedDriver driver) =>
            Task.FromResult(new List<PublishedFile> { new(digest, "http://dl.example/payload") });
    }

    /// <summary>Serves the INF text as the "CAB"; the fake extractor then writes it out as igdlh.inf.</summary>
    private sealed class FakeCdn(byte[] body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) });
    }

    private sealed class FakeCabs : ICabExtractor
    {
        public void Extract(string cabPath, string destination)
        {
            Directory.CreateDirectory(destination);
            File.WriteAllText(Path.Combine(destination, "igdlh.inf"), File.ReadAllText(cabPath));
        }
    }

    private static CheckRow Row() => new()
    {
        DeviceName = "Intel(R) Iris(R) Xe Graphics", InstanceId = @"PCI\X", Kind = "Driver", Verdict = CheckVerdict.NewerAvailable,
        Newest = new PublishedDriver
        {
            UpdateId = "73f7c345-7fbc-4be0-bcb3-81f29d1cd1f0", Revision = 1, Title = "Intel Corporation Display Driver Update (32.0.101.7088)",
            Class = "Video", Provider = "Intel Corporation", Model = "Intel(R) Iris(R) Xe Graphics", Version = "32.0.101.7088",
            Date = new DateTime(2026, 6, 17), HardwareIds = [Gpu], AutoSelect = true,
        },
    };

    private static readonly List<DeviceRecord> Devices =
        [new DeviceRecord { Name = "Intel(R) Iris(R) Xe Graphics", InstanceId = @"PCI\X", HardwareIds = [Gpu], DriverVersion = "32.0.101.7085" }];

    [Fact]
    public async Task Fetch_downloads_verifies_the_digest_and_files_the_package()
    {
        var body = Encoding.UTF8.GetBytes(Inf);
        var digest = Convert.ToBase64String(SHA1.HashData(body));
        var store = new LibraryStore(_root);
        using var http = new HttpClient(new FakeCdn(body));
        var service = new FetchService(new FakePublisher(digest), new PackageBuilder(new FakeCabs(), _ => []), http);

        var outcome = await service.RunAsync(store, Devices, [Row()], _ => { });

        var added = Assert.Single(outcome.Added);
        Assert.Equal("Display - Intel Corporation - Intel Iris Xe Graphics - 32.0.101.7088", added.Folder);
        Assert.Equal(["73f7c345-7fbc-4be0-bcb3-81f29d1cd1f0"], added.UpdateIds);
        Assert.Equal("WindowsUpdatePublished", added.TitleSource);
        Assert.Equal("32.0.101.7085", Assert.Single(added.AppliesTo).InstalledVersion);
        Assert.Empty(Directory.GetDirectories(store.PathOf(Path.Combine("Cache", "wu"))));
    }

    [Fact]
    public async Task A_download_that_does_not_match_the_published_digest_is_refused()
    {
        var body = Encoding.UTF8.GetBytes(Inf);
        var wrong = Convert.ToBase64String(SHA1.HashData(Encoding.UTF8.GetBytes("something else")));
        var store = new LibraryStore(_root);
        using var http = new HttpClient(new FakeCdn(body));
        var service = new FetchService(new FakePublisher(wrong), new PackageBuilder(new FakeCabs(), _ => []), http);

        var outcome = await service.RunAsync(store, Devices, [Row()], _ => { });

        Assert.Contains("does not match the digest", Assert.Single(outcome.Failed).Reason);
        Assert.Empty(store.LoadPackages());
    }

    /// <summary>The I225-IT's e2fn.inf 2.1.5.x (2026-10-08): models only for build 22000 and up, the library is Server 2022.</summary>
    private const string Win11OnlyInf = """
        [Version]
        Class = Net
        Provider = %Intel%
        DriverVer = 12/29/2025,2.1.5.10
        [Manufacturer]
        %Intel% = Intel, NTamd64.10.0.1..22000, NTamd64.10.0...22000
        [Intel.NTamd64.10.0.1..22000]
        %NIC% = I225, PCI\VEN_8086&DEV_9A49&SUBSYS_0B601028
        [Intel.NTamd64.10.0...22000]
        %NIC% = I225, PCI\VEN_8086&DEV_9A49&SUBSYS_0B601028
        [Strings]
        Intel = "Intel"
        NIC = "Intel(R) Ethernet Controller (3) I225-IT"
        """;

    private LibraryStore Server2022Library()
    {
        var store = new LibraryStore(_root);
        store.SaveInfo(new LibraryInfo { Manufacturer = "Dell EMC", Model = "Edge Gateway 5200", WindowsBuild = "20348", WindowsRelease = "21H2", InstallationType = "Server" });
        return store;
    }

    [Fact]
    public async Task A_package_that_lists_the_device_only_for_a_newer_build_is_refused()
    {
        var body = Encoding.UTF8.GetBytes(Win11OnlyInf);
        var store = Server2022Library();
        using var http = new HttpClient(new FakeCdn(body));
        var service = new FetchService(new FakePublisher(Convert.ToBase64String(SHA1.HashData(body))), new PackageBuilder(new FakeCabs(), _ => []), http);

        var outcome = await service.RunAsync(store, Devices, [Row()], _ => { });

        var reason = Assert.Single(outcome.Failed).Reason;
        Assert.Contains("Windows Server 2022", reason);
        Assert.Contains("22000", reason);
        Assert.Empty(store.LoadPackages());
    }

    [Fact]
    public async Task A_package_with_a_section_for_the_librarys_build_is_accepted()
    {
        var body = Encoding.UTF8.GetBytes(Win11OnlyInf.Replace("%Intel% = Intel, NTamd64.10.0.1..22000, NTamd64.10.0...22000", "%Intel% = Intel, NTamd64.10.0...17763, NTamd64.10.0...22000")
            .Replace("[Intel.NTamd64.10.0.1..22000]", "[Intel.NTamd64.10.0...17763]"));
        var store = Server2022Library();
        using var http = new HttpClient(new FakeCdn(body));
        var service = new FetchService(new FakePublisher(Convert.ToBase64String(SHA1.HashData(body))), new PackageBuilder(new FakeCabs(), _ => []), http);

        var outcome = await service.RunAsync(store, Devices, [Row()], _ => { });

        Assert.Empty(outcome.Failed);
        Assert.Single(outcome.Added);
    }

    [Fact]
    public async Task Two_devices_pointing_at_one_driver_download_it_once()
    {
        var body = Encoding.UTF8.GetBytes(Inf);
        var digest = Convert.ToBase64String(SHA1.HashData(body));
        var store = new LibraryStore(_root);
        using var http = new HttpClient(new FakeCdn(body));
        var service = new FetchService(new FakePublisher(digest), new PackageBuilder(new FakeCabs(), _ => []), http);

        var outcome = await service.RunAsync(store, Devices, [Row(), Row() with { InstanceId = @"PCI\Y", DeviceName = "Second GPU" }], _ => { });

        Assert.Single(outcome.Added);
        Assert.Empty(outcome.AlreadyPresent);
    }
}
