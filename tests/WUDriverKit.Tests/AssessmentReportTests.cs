using WUDriverKit.Export;
using WUDriverKit.Library;

namespace WUDriverKit.Tests;

public sealed class AssessmentReportTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("wuk-assess-").FullName;
    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void Reports_only_create_new_html_files()
    {
        var store = new LibraryStore(_root);
        store.SaveInfo(new LibraryInfo());
        Assert.Throws<ArgumentException>(() => AssessmentReport.Save(store, store.PathOf("devices.json")));
        var path = store.PathOf("report.html");
        File.WriteAllText(path, "previous");
        Assert.Throws<IOException>(() => AssessmentReport.Save(store, path));
        Assert.Equal("previous", File.ReadAllText(path));
    }

    [Fact]
    public void A_cancelled_report_leaves_no_file()
    {
        var store = new LibraryStore(_root);
        store.SaveInfo(new LibraryInfo());
        var path = store.PathOf("report.html");
        Assert.Throws<OperationCanceledException>(() => AssessmentReport.Save(store, path, new CancellationToken(true)));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void A_problem_on_a_device_with_an_installed_driver_is_still_visible_alongside_its_extension()
    {
        var store = new LibraryStore(_root);
        store.SaveInfo(new LibraryInfo { Model = "Reference" });
        store.SaveDevices([new DeviceRecord
        {
            InstanceId = "device", Name = "Audio", DriverInf = "oem22.inf", DriverVersion = "2.1.3.0", ProblemCode = 10,
            Extensions = [new InstalledExtension { InfName = "audioext.inf", Version = "1.1.4.3" }],
        }]);
        store.SaveCatalogQueries([new CatalogQuery { InstanceId = "device", Capped = true }]);
        var path = store.PathOf("all.html");
        AssessmentReport.Save(store, path);
        var html = File.ReadAllText(path);
        Assert.Contains("problem code 10", html);
        Assert.Contains("Results capped", html);
        Assert.Contains("2.1.3.0", html);
        Assert.Contains("1.1.4.3", html);
        Assert.Contains("Devices: 1 · Extensions: 1", html);
    }

    [Fact]
    public void Report_shows_saved_problems_and_failed_checks_without_creating_a_bundle()
    {
        var store = new LibraryStore(Path.Combine(_root, "library"));
        store.SaveInfo(new LibraryInfo { Model = "Edge & Co", MachineName = "PRIVATEHOST" });
        store.SaveScan(new ScanResult { ScannedUtc = DateTime.UtcNow, SearchError = "Offline <error>" });
        store.SaveDevices([new DeviceRecord { InstanceId = "private-id", Name = "<script>bad</script>", ProblemCode = 28 }]);
        store.SaveCatalogQueries([new CatalogQuery { InstanceId = "private-id", LastError = "Timeout & retry" }]);
        var before = Directory.GetFiles(store.Root, "*", SearchOption.AllDirectories).Order().ToArray();
        var path = Path.Combine(_root, "report.html");
        AssessmentReport.Save(store, path);
        var html = File.ReadAllText(path);
        Assert.Contains("Edge &amp; Co", html);
        Assert.Contains("&lt;script&gt;bad", html);
        Assert.Contains("problem code 28", html);
        Assert.Contains("Offline &lt;error&gt;", html);
        Assert.Contains("Timeout &amp; retry", html);
        Assert.DoesNotContain("<script>", html);
        Assert.DoesNotContain("PRIVATEHOST", html);
        Assert.DoesNotContain("private-id", html);
        Assert.Equal(before, Directory.GetFiles(store.Root, "*", SearchOption.AllDirectories).Order().ToArray());
    }
}
