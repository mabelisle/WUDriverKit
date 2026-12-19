using System.Net;
using System.Net.Http.Headers;
using WUDriverKit.Capture;
using WUDriverKit.Catalog;
using WUDriverKit.Library;

namespace WUDriverKit.Tests;

/// <summary>Parsers run against pages saved from catalog.update.microsoft.com on 2026-09-19.</summary>
public sealed class CatalogTests
{
    private static WindowsTarget Win11(string release) => WindowsTarget.For(release == "25H2" ? "26200" : "26100", release, "Client");

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    [Fact]
    public void Search_page_yields_rows_with_ids_titles_products_dates_versions_and_sizes()
    {
        var page = CatalogClient.ParseSearch(Fixture("catalog-search.html"));

        Assert.Equal(25, page.Results.Count);
        Assert.Equal(1, page.PageNumber);
        Assert.Equal(7, page.PageCount);
        Assert.Equal(167, page.Total);
        Assert.False(page.Capped);
        var first = page.Results[0];
        Assert.Equal("1975dcc6-b6fc-46a1-a494-b3f7809387f1", first.UpdateId);
        Assert.Equal("Intel Corporation Bluetooth Driver Update (24.40.10.8)", first.Title);
        Assert.Contains("Vibranium", first.Products);
        Assert.True(first.IsDriver);
        Assert.Equal(new DateTime(2026, 6, 7), first.LastUpdated);
        Assert.Equal("24.40.10.8", first.Version);
        Assert.Equal(3136163, first.SizeBytes);
    }

    /// <summary>Saved 2026-10-08 ('PCI\VEN_8086&amp;DEV_1901 21H2'): most Intel chipset rows print "n/a" in the Version column
    /// and carry the version only at the end of the title.</summary>
    [Fact]
    public void A_row_without_a_version_takes_it_from_the_title()
    {
        var page = CatalogClient.ParseSearch(Fixture("catalog-search-noversion.html"));

        var row = page.Results.Single(r => r.UpdateId == "eea6a2ad-a813-48aa-b2fd-f703611c89c5");
        Assert.Equal("INTEL - System - 10.1.7.4", row.Title);
        Assert.Equal("10.1.7.4", row.Version);
        Assert.All(page.Results, r => Assert.Equal("10.1.7.4", r.Version));
    }

    [Fact]
    public void Details_page_yields_architecture_hardware_ids_and_driver_fields()
    {
        var detail = CatalogClient.ParseDetail("298a737f-5b75-4289-8937-51c0f291d66b", Fixture("catalog-detail.html"));

        Assert.True(detail.IsX64);
        Assert.Equal(["USB\\VID_8087&PID_0025&REV_0001", "USB\\VID_8087&PID_0025&REV_0002"], detail.HardwareIds);
        Assert.Equal("Intel Corporation", detail.Provider);
        Assert.Equal("Intel(R) Wireless Bluetooth(R)", detail.Model);
        Assert.Equal("24.40.10.8", detail.Version);
        Assert.Equal(new DateTime(2026, 6, 8), detail.VersionDate);
    }

    [Fact]
    public void Download_dialog_yields_the_cab_with_both_checksums()
    {
        var file = Assert.Single(CatalogClient.ParseDownloadDialog(Fixture("catalog-download.html")));
        Assert.StartsWith("https://catalog.s.download.windowsupdate.com/", file.Url);
        Assert.EndsWith(".cab", file.Url);
        Assert.Equal("/JGmsOhU+sDuFg5g+NUwxj8VQsef54jrThi4sSnLdEs=", file.Sha256Base64);
        Assert.Equal("IhVebq6IshlE79o4bnTCUdSwKBg=", file.Sha1Base64);
    }

    [Fact]
    public void An_empty_shell_page_is_flagged_and_a_no_results_page_is_not()
    {
        Assert.True(CatalogClient.ParseSearch(Fixture("catalog-empty.html")).Empty);
        var none = CatalogClient.ParseSearch(Fixture("catalog-noresults.html"));
        Assert.False(none.Empty);
        Assert.Empty(none.Results);
    }

    private static readonly CatalogPage EmptyShell = new([], 0, 0, Empty: true);
    private static readonly CatalogPage NoResults = new([], 1, 0);

    private static CatalogCheckService FastChecks(FakeCatalog client) =>
        new(client) { Pause = TimeSpan.Zero, EmptyPageRetryDelay = TimeSpan.Zero, CatalogRecoveryDelay = TimeSpan.Zero, ThrottleCooldown = TimeSpan.Zero };

    [Theory]
    [InlineData(HttpStatusCode.OK, "<main>Too many <strong>search requests</strong>.<br>Please wait a few minutes and try again.</main>", 0)]
    [InlineData(HttpStatusCode.TooManyRequests, "", 180)]
    public async Task An_explicit_rate_limit_defers_new_searches_across_clients(HttpStatusCode status, string body, int seconds)
    {
        using var throttled = new HttpResponseMessage(status) { Content = new StringContent(body) };
        if (seconds > 0) throttled.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds));
        var pacer = new CatalogSearchPacer(TimeSpan.Zero);
        var handler = new CatalogResponses(throttled);
        using var client = new CatalogClient(new HttpClient(handler), pacer);
        var ex = await Assert.ThrowsAsync<CatalogThrottledException>(() => client.SearchAsync("first"));
        Assert.Equal(TimeSpan.FromSeconds(Math.Max(120, seconds)), ex.Cooldown(CatalogThrottledException.MinimumCooldown));

        var nextHandler = new CatalogResponses();
        using var nextClient = new CatalogClient(new HttpClient(nextHandler), pacer);
        using var cancellation = new CancellationTokenSource();
        var nextRequest = nextClient.SearchAsync("second", cancel: cancellation.Token);
        Assert.False(nextRequest.IsCompleted);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => nextRequest);
        Assert.Equal(1, handler.RequestCount);
        Assert.Equal(0, nextHandler.RequestCount);
    }

    [Fact]
    public async Task The_search_pacer_spaces_requests_and_does_not_delay_the_first()
    {
        var interval = TimeSpan.FromMilliseconds(80);
        var pacer = new CatalogSearchPacer(interval);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.True(pacer.WaitAsync(default).IsCompletedSuccessfully);
        await pacer.WaitAsync(default);
        Assert.True(clock.Elapsed >= interval);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task The_batch_waits_out_every_limit_and_resumes(int refusals)
    {
        var fake = new FakeCatalog();
        fake.SearchFailures["interrupted"] = new Queue<Exception>(Enumerable.Range(0, refusals)
            .Select(_ => new CatalogThrottledException(null)));
        fake.SearchFailures["later"] = new Queue<Exception>([new CatalogThrottledException(null)]);
        var second = I225 with { InstanceId = "second" };
        var third = I225 with { InstanceId = "third" };
        var statuses = new List<string>();

        var results = await FastChecks(fake).CheckAsync([new(I225, "Driver"), new(second, "Driver"), new(third, "Driver")],
            [Typed(I225, "working"), Typed(second, "interrupted"), Typed(third, "later")],
            new OperationReporter(statuses.Add, _ => { }, _ => { }));

        // A second limit later in the same run ("later") is waited out too: the run used to stop there.
        string[] expected = ["working", .. Enumerable.Repeat("interrupted", refusals + 1), "later", "later"];
        Assert.Equal(expected, fake.Searches.Select(s => s.Query));
        Assert.Equal(3, results.Count);
        Assert.All(results, r => Assert.Equal("", r.LastError));
        Assert.Equal(refusals + 1, statuses.Count(s => s.Contains("then resuming")));
        Assert.Equal(refusals > 1, statuses.Any(s => s.Contains($"({refusals} times in a row)")));
        Assert.DoesNotContain(statuses, s => s.Contains("check stopped"));
    }

    [Fact]
    public async Task Stop_during_a_catalog_cooldown_keeps_completed_rows_and_cancels_the_retry()
    {
        var fake = new FakeCatalog();
        fake.SearchFailures["interrupted"] = new Queue<Exception>([new CatalogThrottledException(TimeSpan.FromMinutes(2))]);
        var second = I225 with { InstanceId = "second" };
        using var cancellation = new CancellationTokenSource();
        var report = new OperationReporter(s => { if (s.Contains("then resuming")) cancellation.Cancel(); }, _ => { }, _ => { }, cancellation.Token);

        var results = await FastChecks(fake).CheckAsync([new(I225, "Driver"), new(second, "Driver")],
            [Typed(I225, "working"), Typed(second, "interrupted")], report);

        Assert.Equal("working", Assert.Single(results).Query);
        Assert.Equal(["working", "interrupted"], fake.Searches.Select(s => s.Query));
    }

    private sealed class CatalogResponses(params HttpResponseMessage[] responses) : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _responses = new(responses);
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            return Task.FromResult(_responses.Dequeue());
        }
    }

    [Fact]
    public async Task An_empty_search_is_retried_and_a_recognized_zero_is_reused_only_within_the_batch()
    {
        var second = I225 with { InstanceId = "second" };
        var fake = new FakeCatalog();
        fake.Responses[("shared query", 0)] = new Queue<CatalogPage>([EmptyShell, NoResults]);
        var service = FastChecks(fake);
        var report = new OperationReporter(_ => { }, _ => { }, _ => { });
        CatalogTarget[] targets = [new(I225, "Driver"), new(second, "Driver")];
        CatalogQuery[] saved = [Typed(I225, "shared query"), Typed(second, "shared query")];

        var results = await service.CheckAsync(targets, saved, report);

        Assert.Equal(2, results.Count);
        Assert.All(results, row => Assert.Equal("", row.LastError));
        Assert.Equal([("shared query", 0), ("shared query", 0)], fake.Searches);

        await service.CheckAsync(targets, saved, report);
        Assert.Equal(3, fake.Searches.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_batch_pauses_and_retries_then_stops_only_if_the_working_search_still_returns_a_shell(bool recovers)
    {
        var second = I225 with { InstanceId = "second" };
        var third = I225 with { InstanceId = "third" };
        var fake = new FakeCatalog();
        fake.Responses[("working", 0)] = new Queue<CatalogPage>([NoResults, EmptyShell, recovers ? NoResults : EmptyShell]);
        fake.Responses[("interrupted", 0)] = new Queue<CatalogPage>([EmptyShell, EmptyShell, NoResults]);
        var statuses = new List<string>();

        var results = await FastChecks(fake).CheckAsync([new(I225, "Driver"), new(second, "Driver"), new(third, "Driver")],
            [Typed(I225, "working"), Typed(second, "interrupted"), Typed(third, "later")],
            new OperationReporter(statuses.Add, _ => { }, _ => { }));

        Assert.Contains(statuses, s => s.Contains("Waiting"));
        var expected = new List<string> { "working", "interrupted", "interrupted", "working", "working" };
        if (recovers) expected.AddRange(["interrupted", "later"]);
        Assert.Equal(expected, fake.Searches.Select(s => s.Query));
        Assert.Equal(recovers ? 3 : 1, results.Count);
        Assert.All(results, result => Assert.Equal("", result.LastError));
        Assert.Equal(!recovers, statuses.Any(s => s.Contains("2 of 3 items")));
    }

    [Fact]
    public async Task Stopping_during_Catalog_recovery_keeps_the_completed_rows()
    {
        using var cancellation = new CancellationTokenSource();
        var second = I225 with { InstanceId = "second" };
        var fake = new FakeCatalog();
        fake.Responses[("working", 0)] = new Queue<CatalogPage>([NoResults, EmptyShell]);
        fake.Pages["interrupted"] = EmptyShell;
        var report = new OperationReporter(status => { if (status.Contains("Waiting")) cancellation.Cancel(); },
            _ => { }, _ => { }, cancellation.Token);

        var results = await FastChecks(fake).CheckAsync([new(I225, "Driver"), new(second, "Driver")],
            [Typed(I225, "working"), Typed(second, "interrupted")], report);

        Assert.Equal("working", Assert.Single(results).Query);
        Assert.Equal(["working", "interrupted", "interrupted", "working"], fake.Searches.Select(s => s.Query));
    }

    [Fact]
    public async Task An_empty_later_page_is_reported_after_retrying_that_page()
    {
        const string query = @"PCI\VEN_8086&DEV_0D9F&REV_03";
        var fake = new FakeCatalog();
        fake.PageLists[query] = [NewerOnly(1, 2, "a"), EmptyShell];
        var service = new CatalogCheckService(fake, WindowsTarget.For("20348", "21H2"))
            { Pause = TimeSpan.Zero, EmptyPageRetryDelay = TimeSpan.Zero };

        var result = await service.CheckOneAsync(I225, Typed(I225, query), [query]);

        Assert.Contains("on page 2", result.LastError);
        Assert.Equal([0, 1, 1, 0], fake.Searches.Select(s => s.Page));
    }

    [Theory]
    [InlineData("Intel (R) & graphics #1", true, false, false, "?q=Intel%20%28R%29%20%26%20graphics%20%231&p=0")]
    [InlineData("previous match", false, true, false, "?q=previous%20match&p=0")]
    [InlineData("failed string  |  another guess", false, false, false, "?q=PCI%5CVEN_8086%26DEV_51F1%2024H2&p=0")]
    [InlineData("", false, false, true, "?q=PCI%5CVEN_8086%26DEV_51F1&p=0")]
    public void Browser_search_encodes_the_saved_or_best_guessed_query(string savedQuery, bool edited, bool matched, bool ignoreRelease, string expected)
    {
        var device = new DeviceRecord { Name = "Intel Wi-Fi", HardwareIds = [@"PCI\VEN_8086&DEV_51F1"] };
        var saved = new CatalogQuery { Query = savedQuery, EditedByUser = edited, Match = matched ? new CatalogMatch() : null, IgnoreRelease = ignoreRelease };

        var uri = CatalogCheckService.BrowserSearchUri(device, saved, Win11("24H2"));

        Assert.Equal("https://www.catalog.update.microsoft.com/Search.aspx" + expected, uri?.AbsoluteUri);
    }

    [Fact]
    public void Browser_search_falls_back_to_the_device_name_when_there_is_no_id()
    {
        var uri = CatalogCheckService.BrowserSearchUri(new DeviceRecord { Name = "Intel device" }, null, Win11("24H2"));

        Assert.Equal("?q=Intel%20device&p=0", uri?.Query);
        Assert.Null(CatalogCheckService.BrowserSearchUri(new DeviceRecord(), null, Win11("24H2")));
    }

    /// <summary>Seen 2026-09-23 on the Edge Gateway 5200: the search index lists an entry whose details page says it is gone.</summary>
    [Fact]
    public void A_details_page_for_a_removed_entry_is_reported_as_gone_not_as_a_layout_change() =>
        Assert.Throws<CatalogEntryGoneException>(() => CatalogClient.ParseDetail("0115f0e4-68f1-4afd-a56d-0f3a36b63169", Fixture("catalog-detail-gone.html")));

    [Fact]
    public async Task A_removed_entry_is_skipped_and_the_next_row_can_still_match()
    {
        var device = new DeviceRecord { InstanceId = @"PCI\GMM", Name = "Intel(R) Gaussian Mixture Model - 1911", HardwareIds = [@"PCI\VEN_8086&DEV_1911"] };
        var fake = new FakeCatalog();
        fake.Pages[@"PCI\VEN_8086&DEV_1911 25H2"] = new CatalogPage(
            [Row("gone", "2.0.0.0", new DateTime(2026, 7, 1)), Row("live", "1.0.0.0", new DateTime(2026, 6, 1))], 1, 1, Total: 2);
        fake.Gone.Add("gone");
        fake.Details["live"] = Detail("live", "1.0.0.0", @"PCI\VEN_8086&DEV_1911");

        var service = new CatalogCheckService(fake, Win11("25H2")) { Pause = TimeSpan.Zero };
        var result = await service.CheckOneAsync(device, null, CatalogCheckService.GuessQueries(device, Win11("25H2")));

        Assert.Equal("", result.LastError);
        Assert.Equal("live", result.Match!.UpdateId);
    }

    [Fact]
    public void An_unrecognised_page_is_an_error_not_an_empty_result() =>
        Assert.Throws<CatalogFormatException>(() => CatalogClient.ParseSearch("<html><body>Service unavailable</body></html>"));

    [Fact]
    public void Guesses_put_the_release_qualified_id_first_and_strip_revision_and_braces()
    {
        var device = new DeviceRecord
        {
            Name = "Intel® Wireless Bluetooth®",
            HardwareIds = [@"USB\VID_8087&PID_0026&REV_0002", @"USB\VID_8087&PID_0026"],
            CompatibleIds = [@"{DEA5AE2A-D1FD-438A-A091-CBD484788436}\ISH_MINIPORT"],
        };
        var guesses = CatalogCheckService.GuessQueries(device, Win11("25H2"));
        Assert.Equal(@"USB\VID_8087&PID_0026 25H2", guesses[0]);
        Assert.Equal(@"USB\VID_8087&PID_0026 24H2", guesses[1]);
        Assert.Equal(@"USB\VID_8087&PID_0026", guesses[2]);
        Assert.Contains(@"DEA5AE2A-D1FD-438A-A091-CBD484788436\ISH_MINIPORT 25H2", guesses);
        Assert.Equal("Intel(R) Wireless Bluetooth(R)", guesses[^1]);
        // The full first hardware ID, revision included, is the last ID guess: a fallback for when the broader strings are cut at 1000.
        Assert.Equal(@"USB\VID_8087&PID_0026&REV_0002", guesses[^2]);
    }

    /// <summary>
    /// On a Server 2022 library an entry published for a Server wins over a client one. Until 2026-10-08 the tie went to the
    /// entry tagged 21H2 whatever the product; then the I225-IT's "Windows - Client, version 21H2" build turned out to list
    /// the device for build 22000 and up only (the user's choice that day: Server entries first).
    /// </summary>
    [Fact]
    public async Task On_a_server_library_the_entry_published_for_a_server_wins_a_tie()
    {
        var device = new DeviceRecord { InstanceId = @"PCI\NIC", Name = "Intel(R) Ethernet", HardwareIds = [@"PCI\VEN_8086&DEV_15FC"] };
        var fake = new FakeCatalog();
        fake.Pages[@"PCI\VEN_8086&DEV_15FC 21H2"] = new CatalogPage(
        [
            Row("server", "1.2.3.4", new DateTime(2026, 7, 1), "Windows Server 2019 and later, Servicing Drivers"),
            Row("win11", "1.2.3.4", new DateTime(2026, 7, 1), "Windows - Client, version 21H2 and later, Servicing Drivers"),
        ], 1, 1, Total: 2);
        fake.Details["win11"] = Detail("win11", "1.2.3.4", @"PCI\VEN_8086&DEV_15FC");
        fake.Details["server"] = Detail("server", "1.2.3.4", @"PCI\VEN_8086&DEV_15FC");
        var target = WindowsTarget.For("20348", "21H2", "Server");

        var service = new CatalogCheckService(fake, target) { Pause = TimeSpan.Zero };
        var result = await service.CheckOneAsync(device, null, CatalogCheckService.GuessQueries(device, target));

        Assert.Equal("server", result.Match!.UpdateId);
    }

    /// <summary>
    /// Page 3 of 'PCI\VEN_8086&amp;DEV_0D9F&amp;REV_03' (2026-10-08): seven 2.1.5.3 rows tagged "Windows - Client, version 21H2"
    /// (2025-03-10, an INF for build 22000 and up) above 1.1.4.45 tagged "Windows - Server, version 21H2" (2025-03-01, an INF
    /// for 17763 and up). Date first picked 2.1.5.3, which cannot install on the gateway; the Server build must win, and be read.
    /// </summary>
    [Fact]
    public async Task On_a_server_library_an_older_server_entry_beats_a_newer_client_one()
    {
        const string query = @"PCI\VEN_8086&DEV_0D9F&REV_03";
        var fake = new FakeCatalog();
        fake.Pages[query] = new CatalogPage(
            Enumerable.Range(0, 7).Select(i => Row($"client{i}", "2.1.5.3", new DateTime(2025, 3, 10), "Windows - Client, version 21H2 and later, Servicing Drivers"))
                .Append(Row("server", "1.1.4.45", new DateTime(2025, 3, 1), "Windows - Server, version 21H2 and later, Servicing Drivers")).ToList(), 1, 1, Total: 8);
        for (var i = 0; i < 7; i++) fake.Details[$"client{i}"] = Detail($"client{i}", "2.1.5.3", @"PCI\VEN_8086&DEV_0D9F&REV_03");
        fake.Details["server"] = Detail("server", "1.1.4.45", @"PCI\VEN_8086&DEV_0D9F&REV_03");
        var service = new CatalogCheckService(fake, WindowsTarget.For("20348", "21H2")) { Pause = TimeSpan.Zero };

        var result = await service.CheckOneAsync(I225, Typed(I225, query), [query]);

        Assert.Equal("1.1.4.45", result.Match!.Version);
        Assert.Equal("server", fake.DetailsRequested[0]);   // opened first, not after the client rows
    }

    /// <summary>A client library is not affected: a Server entry has no precedence there.</summary>
    [Fact]
    public async Task On_a_client_library_a_server_entry_has_no_precedence()
    {
        var device = new DeviceRecord { InstanceId = @"PCI\NIC", Name = "Intel(R) Ethernet", HardwareIds = [@"PCI\VEN_8086&DEV_15FC"] };
        var fake = new FakeCatalog();
        fake.Pages[@"PCI\VEN_8086&DEV_15FC 24H2"] = new CatalogPage(
        [
            Row("client", "2.0.0.0", new DateTime(2026, 7, 1), "Windows 11 Client, version 24H2 and later, Servicing Drivers"),
            Row("server", "1.0.0.0", new DateTime(2026, 1, 1), "Windows - Server, version 21H2 and later, Servicing Drivers"),
        ], 1, 1, Total: 2);
        fake.Details["client"] = Detail("client", "2.0.0.0", @"PCI\VEN_8086&DEV_15FC");
        fake.Details["server"] = Detail("server", "1.0.0.0", @"PCI\VEN_8086&DEV_15FC");
        var target = Win11("24H2");

        var service = new CatalogCheckService(fake, target) { Pause = TimeSpan.Zero };
        var result = await service.CheckOneAsync(device, null, CatalogCheckService.GuessQueries(device, target));

        Assert.Equal("client", result.Match!.UpdateId);
    }

    /// <summary>Measured 2026-09-23 (Realtek PCIe GbE, Windows 10 library): the Windows 11-only 1168.x build must not beat the Windows 10 build.</summary>
    [Fact]
    public async Task On_a_windows_10_22H2_library_an_entry_tagged_24H2_and_later_is_not_a_candidate()
    {
        var device = new DeviceRecord { InstanceId = @"PCI\NIC", Name = "Realtek PCIe GbE Family Controller", HardwareIds = [@"PCI\VEN_10EC&DEV_8168&SUBSYS_0C971028"] };
        var fake = new FakeCatalog();
        fake.Pages[@"PCI\VEN_10EC&DEV_8168&SUBSYS_0C971028 22H2"] = new CatalogPage(
            [Row("win10", "10.79.1003.2025", new DateTime(2025, 10, 3), "Windows 10, Vibranium and later, Servicing Drivers")], 1, 1, Total: 1);
        fake.Pages[@"PCI\VEN_10EC&DEV_8168&SUBSYS_0C971028"] = new CatalogPage(
        [
            Row("win11", "1168.29.202.2026", new DateTime(2026, 2, 2), "Windows 11 Client, version 24H2 and later, Servicing Drivers"),
            Row("win10", "10.79.1003.2025", new DateTime(2025, 10, 3), "Windows 10, Vibranium and later, Servicing Drivers"),
        ], 1, 1, Total: 2);
        fake.Details["win11"] = Detail("win11", "1168.29.202.2026", @"PCI\VEN_10EC&DEV_8168&SUBSYS_0C971028");
        fake.Details["win10"] = Detail("win10", "10.79.1003.2025", @"PCI\VEN_10EC&DEV_8168&SUBSYS_0C971028");
        var target = WindowsTarget.For("19045", "22H2", "Client");

        var service = new CatalogCheckService(fake, target) { Pause = TimeSpan.Zero };
        var result = await service.CheckOneAsync(device, null, CatalogCheckService.GuessQueries(device, target));

        Assert.Equal("win10", result.Match!.UpdateId);
        Assert.DoesNotContain("win11", fake.DetailsRequested);   // never worth a details request
    }

    /// <summary>
    /// Measured 2026-10-08 (I225-IT on the Edge Gateway 5200, Server 2022 21H2): 'PCI\VEN_8086&amp;DEV_0D9F&amp;REV_03' lists
    /// 676 rows newest first; pages 1 and 2 are all tagged 22H2/24H2/25H2 and later, and the Server 21H2 build (1.1.4.45,
    /// whose INF targets build 17763 and up) is on page 3. Reading page 1 only reported "nothing listed".
    /// </summary>
    private static readonly DeviceRecord I225 = new()
    {
        InstanceId = @"PCI\I225", Name = "Intel(R) Ethernet Controller (3) I225-IT", HardwareIds = [@"PCI\VEN_8086&DEV_0D9F&SUBSYS_00008086&REV_03"],
        CompatibleIds = [@"PCI\VEN_8086&DEV_0D9F&REV_03", @"PCI\VEN_8086&DEV_0D9F"], DriverInf = "oem26.inf", DriverVersion = "1.1.4.42",
    };

    private static CatalogPage NewerOnly(int number, int count, string prefix) => new(
        Enumerable.Range(0, 2).Select(i => Row($"{prefix}{i}", "2.1.5.10", new DateTime(2025, 12, 28), i == 0
            ? "Windows 11 Client, version 22H2 and later, Servicing Drivers" : "Windows 11 Client, version 24H2 and later, Servicing Drivers")).ToList(),
        number, count, Total: count * 2);

    private static CatalogQuery Typed(DeviceRecord device, string query) =>
        new() { InstanceId = device.InstanceId, Kind = "Driver", Query = query, EditedByUser = true };

    [Fact]
    public async Task When_a_page_lists_only_entries_for_newer_releases_the_next_page_is_read()
    {
        const string query = @"PCI\VEN_8086&DEV_0D9F&REV_03";
        var fake = new FakeCatalog();
        fake.PageLists[query] =
        [
            NewerOnly(1, 3, "a"), NewerOnly(2, 3, "b"),
            new CatalogPage([Row("server", "1.1.4.45", new DateTime(2025, 3, 1), "Windows - Server, version 21H2 and later, Servicing Drivers")], 3, 3, Total: 5),
        ];
        fake.Details["server"] = Detail("server", "1.1.4.45", @"PCI\VEN_8086&DEV_0D9F&REV_03");
        var service = new CatalogCheckService(fake, WindowsTarget.For("20348", "21H2")) { Pause = TimeSpan.Zero };

        var result = await service.CheckOneAsync(I225, Typed(I225, query), [query]);

        Assert.Equal("server", result.Match!.UpdateId);
        Assert.Equal([0, 1, 2], fake.Searches.Select(s => s.Page));
        Assert.Equal(4, result.NewerReleaseRows);
        Assert.Equal("", result.LastError);
    }

    [Fact]
    public async Task Pages_left_unread_after_only_newer_release_entries_are_a_doubt_not_nothing_listed()
    {
        const string query = @"PCI\VEN_8086&DEV_0D9F&REV_03";
        var fake = new FakeCatalog();
        fake.PageLists[query] = [NewerOnly(1, 3, "a"), NewerOnly(2, 3, "b"), NewerOnly(3, 3, "c")];
        var service = new CatalogCheckService(fake, WindowsTarget.For("20348", "21H2")) { Pause = TimeSpan.Zero, MaxPagesPerQuery = 2 };

        var result = await service.CheckOneAsync(I225, Typed(I225, query), [query]);

        Assert.Null(result.Match);
        Assert.Equal(2, fake.Searches.Count);
        Assert.Contains("newer", result.LastError);
        Assert.Contains("21H2", result.LastError);
    }

    [Fact]
    public async Task When_every_page_lists_only_newer_release_entries_nothing_applies_and_that_is_an_answer()
    {
        const string query = @"PCI\VEN_8086&DEV_0D9F&REV_03";
        var fake = new FakeCatalog();
        fake.PageLists[query] = [NewerOnly(1, 2, "a"), NewerOnly(2, 2, "b")];
        var service = new CatalogCheckService(fake, WindowsTarget.For("20348", "21H2")) { Pause = TimeSpan.Zero };

        var result = await service.CheckOneAsync(I225, Typed(I225, query), [query]);

        Assert.Null(result.Match);
        Assert.Equal("", result.LastError);
        Assert.Equal(4, result.NewerReleaseRows);
        Assert.Empty(fake.DetailsRequested);
    }

    [Fact]
    public async Task A_complete_id_search_confirms_the_known_build_without_reading_older_rows_or_searching_release_variants()
    {
        const string id = @"ACPI\INTC1078";
        var device = new DeviceRecord { InstanceId = id, HardwareIds = [id], DriverVersion = "2.3", Name = "Intel device" };
        var fake = new FakeCatalog();
        fake.Pages[id] = new CatalogPage([
            Row("current", "2.3", new DateTime(2026, 7, 1)), Row("old", "2.0", new DateTime(2026, 3, 1))
        ], 1, 1, Total: 2);
        fake.Details["current"] = Detail("current", "2.3", id);
        var target = Win11("25H2");
        var result = await new CatalogCheckService(fake, target) { Pause = TimeSpan.Zero }
            .CheckOneAsync(device, null, CatalogCheckService.GuessQueries(device, target));

        Assert.Equal("2.3", result.Match!.Version);
        Assert.Equal([(id, 0)], fake.Searches);
        Assert.Equal(["current"], fake.DetailsRequested);
    }

    [Theory]
    [InlineData(2, 26)]
    [InlineData(40, 1000)]
    public async Task Finding_an_installed_version_on_a_partial_id_search_keeps_the_release_search_for_a_newer_driver(int pages, int total)
    {
        const string id = @"ACPI\INTC1078";
        var device = new DeviceRecord { InstanceId = id, HardwareIds = [id], DriverVersion = "2.3" };
        var fake = new FakeCatalog();
        fake.Pages[id] = new CatalogPage([Row("installed", "2.3", new DateTime(2026, 5, 1))], 1, pages, Total: total);
        fake.Pages[id + " 24H2"] = new CatalogPage([Row("new", "2.4", new DateTime(2026, 6, 1))], 1, 1, Total: 1);
        fake.Details["installed"] = Detail("installed", "2.3", id);
        fake.Details["new"] = Detail("new", "2.4", id);
        var target = Win11("24H2");
        var result = await new CatalogCheckService(fake, target) { Pause = TimeSpan.Zero }
            .CheckOneAsync(device, null, CatalogCheckService.GuessQueries(device, target));

        Assert.Equal("new", result.Match!.UpdateId);
        Assert.Contains((id + " 24H2", 0), fake.Searches);
    }

    [Fact]
    public async Task A_repeated_update_does_not_consume_the_next_querys_detail_budget()
    {
        const string id = @"PCI\VEN_8086&DEV_1234";
        var device = new DeviceRecord { InstanceId = id, HardwareIds = [id], CompatibleIds = [@"PCI\CC_0300"] };
        var duplicate = Row("other-device", "3.0", new DateTime(2026, 7, 1));
        var mine = Row("mine", "2.0", new DateTime(2026, 6, 1));
        var fake = new FakeCatalog();
        fake.Pages[id] = new CatalogPage([duplicate, mine], 1, 1, Total: 2);
        fake.Pages[id + " 24H2"] = fake.Pages[id];
        fake.Details["other-device"] = Detail("other-device", "3.0", @"PCI\OTHER");
        fake.Details["mine"] = Detail("mine", "2.0", @"PCI\CC_0300", id);
        var target = Win11("24H2");
        var result = await new CatalogCheckService(fake, target) { Pause = TimeSpan.Zero, MaxDetailsPerQuery = 1 }
            .CheckOneAsync(device, null, [id + " 24H2", id]);

        Assert.Equal("mine", result.Match!.UpdateId);
        Assert.True(result.Match.IsHardwareIdMatch);
        Assert.Equal(["other-device", "mine"], fake.DetailsRequested);
    }

    /// <summary>The user's choice (2026-10-08), per device in the Edit Catalog search dialog: keep the entries the release filter drops.</summary>
    [Fact]
    public async Task A_device_set_to_ignore_the_release_keeps_entries_for_newer_releases()
    {
        const string query = @"PCI\VEN_8086&DEV_0D9F&REV_03";
        var fake = new FakeCatalog();
        fake.PageLists[query] = [NewerOnly(1, 2, "a"), NewerOnly(2, 2, "b")];
        fake.Details["a0"] = Detail("a0", "2.1.5.10", @"PCI\VEN_8086&DEV_0D9F&REV_03");
        fake.Details["a1"] = Detail("a1", "2.1.5.10", @"PCI\VEN_8086&DEV_0D9F&REV_03");
        var service = new CatalogCheckService(fake, WindowsTarget.For("20348", "21H2")) { Pause = TimeSpan.Zero };

        var result = await service.CheckOneAsync(I225, Typed(I225, query) with { IgnoreRelease = true }, [query]);

        Assert.Equal("2.1.5.10", result.Match!.Version);
        Assert.Equal(0, result.NewerReleaseRows);
        Assert.Single(fake.Searches);
        Assert.True(result.IgnoreRelease);
    }

    private sealed class FakeCatalog : ICatalogClient
    {
        public Dictionary<string, CatalogPage> Pages { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, CatalogDetail> Details { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> DetailsRequested { get; } = [];
        public HashSet<string> Gone { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>A query's result pages in order (page 0 first), for searches that span more than one page.</summary>
        public Dictionary<string, List<CatalogPage>> PageLists { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<(string Query, int Page)> Searches { get; } = [];
        public Dictionary<(string Query, int Page), Queue<CatalogPage>> Responses { get; } = [];
        public Dictionary<string, Queue<Exception>> SearchFailures { get; } = [];

        public Task<CatalogPage> SearchAsync(string query, int page = 0, CancellationToken cancel = default)
        {
            Searches.Add((query, page));
            if (SearchFailures.TryGetValue(query, out var errors) && errors.TryDequeue(out var error)) throw error;
            if (Responses.TryGetValue((query, page), out var responses) && responses.TryDequeue(out var response))
                return Task.FromResult(response);
            if (PageLists.TryGetValue(query, out var list)) return Task.FromResult(page < list.Count ? list[page] : new CatalogPage([], page + 1, list.Count));
            return Task.FromResult(Pages.TryGetValue(query, out var p) ? p : new CatalogPage([], 1, 0));
        }

        public Task<CatalogDetail> GetDetailAsync(string updateId, CancellationToken cancel = default)
        {
            DetailsRequested.Add(updateId);
            if (Gone.Contains(updateId)) throw new CatalogEntryGoneException(updateId);
            return Task.FromResult(Details[updateId]);
        }

        public Task<List<CatalogFile>> GetFilesAsync(string updateId) => Task.FromResult(new List<CatalogFile>());
    }

    private static CatalogResult Row(string id, string version, DateTime date, string products = "Windows 11 Client, version 22H2 and later") =>
        new(id, $"Intel Corporation Bluetooth Driver Update ({version})", products, "Drivers (Other Hardware)", date, version, 100);

    private static CatalogDetail Detail(string id, string version, params string[] ids) =>
        new(id, "AMD64", ids.ToList(), "Intel Corporation", "Intel(R) Wireless Bluetooth(R)", "OtherHardware", version, null);

    private static readonly DeviceRecord DockAdapter = new()
    {
        InstanceId = @"USB\VID_0BDA&PID_8153\1", Name = "Realtek USB GbE Family Controller",
        HardwareIds = [@"USB\VID_0BDA&PID_8153&REV_3111", @"USB\VID_0BDA&PID_8153"], DriverInf = "rtucx21x64.inf", DriverVersion = "11.4.211.2022",
    };

    /// <summary>Measured 2026-09-21: the strings without the revision were cut at 1000 and showed other revisions only.</summary>
    [Fact]
    public async Task The_revision_guess_finds_a_device_the_broader_strings_were_cut_short_of()
    {
        var fake = new FakeCatalog();
        var cut = new CatalogPage([Row("other-rev", "1153.22.113.2026", new DateTime(2026, 2, 1))], 40, 0, Total: 1000);
        fake.Pages[@"USB\VID_0BDA&PID_8153 24H2"] = cut;
        fake.Pages[@"USB\VID_0BDA&PID_8153"] = cut;
        fake.Pages[@"USB\VID_0BDA&PID_8153&REV_3111"] = new CatalogPage([Row("mine", "1153.22.20.113", new DateTime(2026, 1, 13))], 40, 0, Total: 1000);
        fake.Details["other-rev"] = Detail("other-rev", "1153.22.113.2026", @"USB\VID_0BDA&PID_8153&REV_3100");
        fake.Details["mine"] = Detail("mine", "1153.22.20.113", @"USB\VID_0BDA&PID_8153&REV_3111");

        var service = new CatalogCheckService(fake, Win11("24H2")) { Pause = TimeSpan.Zero };
        var result = await service.CheckOneAsync(DockAdapter, null, CatalogCheckService.GuessQueries(DockAdapter, Win11("24H2")));

        Assert.Equal("mine", result.Match!.UpdateId);
        Assert.Equal(@"USB\VID_0BDA&PID_8153&REV_3111", result.Query);
    }

    /// <summary>The user's word (2026-09-22): "all" means all. A bulk check that skipped devices on drivers shipped with Windows ended at "[17/139]" and read as a stopped run.</summary>
    [Fact]
    public async Task A_device_on_an_inbox_driver_is_searched_like_any_other()
    {
        var fake = new FakeCatalog();
        var service = new CatalogCheckService(fake, Win11("24H2")) { Pause = TimeSpan.Zero };
        var report = new WUDriverKit.Capture.OperationReporter(_ => { }, _ => { }, _ => { });
        Assert.False(DockAdapter.IsThirdPartyDriver);

        Assert.Single(await service.CheckAsync([new CatalogTarget(DockAdapter, "Driver")], [], report));
    }

    /// <summary>Only a row with nothing to search for is left out, and the counter runs over the rows that are searched.</summary>
    [Fact]
    public async Task The_progress_counter_counts_only_the_rows_that_are_searched()
    {
        var fake = new FakeCatalog();
        var service = new CatalogCheckService(fake, Win11("24H2")) { Pause = TimeSpan.Zero };
        var statuses = new List<string>();
        var report = new WUDriverKit.Capture.OperationReporter(statuses.Add, _ => { }, _ => { });
        var nothingToSearch = new DeviceRecord { InstanceId = @"SWD\PRINTENUM\1", Name = "é", HardwareIds = [@"SWD\PRINTENUM\{GUID}"] };
        List<CatalogTarget> targets = [new(nothingToSearch, "Driver"), new(DockAdapter, "Driver"), new(nothingToSearch, "Driver"), new(DockAdapter, "Driver")];

        await service.CheckAsync(targets, [], report);

        Assert.Equal(["[1/2] MS Catalog: Realtek USB GbE Family Controller", "[2/2] MS Catalog: Realtek USB GbE Family Controller"], statuses.Where(s => s.StartsWith('[')));
    }

    [Fact]
    public async Task The_newest_entry_whose_details_list_the_device_wins_and_the_release_build_is_preferred_on_a_tie()
    {
        var device = new DeviceRecord { InstanceId = @"USB\X", Name = "Intel(R) Wireless Bluetooth(R)", HardwareIds = [@"USB\VID_8087&PID_0026&REV_0002"] };
        var fake = new FakeCatalog();
        fake.Pages[@"USB\VID_8087&PID_0026 25H2"] = new CatalogPage(
        [
            Row("other-pid", "24.40.11.1", new DateTime(2026, 7, 1)),
            Row("win10", "24.40.11.1", new DateTime(2026, 7, 1), "Windows 10, Vibranium and later"),
            Row("win11", "24.40.11.1", new DateTime(2026, 7, 1), "Windows 11 Client, version 25H2 and later"),
            Row("older", "24.40.10.8", new DateTime(2026, 6, 7)),
        ], 1, 1, Total: 4);
        fake.Details["other-pid"] = Detail("other-pid", "24.40.11.1", "USB\\VID_8087&PID_0025&REV_0002");
        fake.Details["win10"] = Detail("win10", "24.40.11.1", "USB\\VID_8087&PID_0026&REV_0002");
        fake.Details["win11"] = Detail("win11", "24.40.11.1", "USB\\VID_8087&PID_0026&REV_0002");
        fake.Details["older"] = Detail("older", "24.40.10.8", "USB\\VID_8087&PID_0026&REV_0002");

        var service = new CatalogCheckService(fake, Win11("25H2")) { Pause = TimeSpan.Zero };
        var result = await service.CheckOneAsync(device, null, CatalogCheckService.GuessQueries(device, Win11("25H2")));

        Assert.Equal("win11", result.Match!.UpdateId);
        Assert.Equal("USB\\VID_8087&PID_0026&REV_0002", result.Match.MatchedHardwareId);
        Assert.Null(result.Alternate);   // "older" is the same kind of match, so it is not an alternate
        Assert.False(result.Capped);
        Assert.Equal("", result.LastError);
    }

    /// <summary>Iris Xe on the Latitude 3420: Dell's 7085 lists the SUBSYS, Intel's generic 7088 lists only VEN/DEV. Windows installs Dell's.</summary>
    [Fact]
    public async Task A_hardware_id_match_outranks_a_newer_compatible_id_match_and_the_other_is_kept_as_alternate()
    {
        var device = new DeviceRecord
        {
            InstanceId = @"PCI\GPU", Name = "Intel(R) Iris(R) Xe Graphics",
            HardwareIds = [@"PCI\VEN_8086&DEV_9A49&SUBSYS_0B601028&REV_01", @"PCI\VEN_8086&DEV_9A49&SUBSYS_0B601028"],
            CompatibleIds = [@"PCI\VEN_8086&DEV_9A49&REV_01", @"PCI\VEN_8086&DEV_9A49"],
        };
        var fake = new FakeCatalog();
        fake.Pages[@"PCI\VEN_8086&DEV_9A49&SUBSYS_0B601028 25H2"] = new CatalogPage([Row("dell", "32.0.101.7085", new DateTime(2026, 3, 2))], 1, 1, Total: 1);
        fake.Pages[@"PCI\VEN_8086&DEV_9A49 25H2"] = new CatalogPage([Row("intel", "32.0.101.7088", new DateTime(2026, 6, 16)), Row("dell", "32.0.101.7085", new DateTime(2026, 3, 2))], 1, 1, Total: 2);
        fake.Details["dell"] = Detail("dell", "32.0.101.7085", "PCI\\VEN_8086&DEV_9A49&SUBSYS_0B601028");
        fake.Details["intel"] = Detail("intel", "32.0.101.7088", "PCI\\VEN_8086&DEV_9A49");

        var service = new CatalogCheckService(fake, Win11("25H2")) { Pause = TimeSpan.Zero };
        var result = await service.CheckOneAsync(device, null, CatalogCheckService.GuessQueries(device, Win11("25H2")));

        Assert.Equal("dell", result.Match!.UpdateId);
        Assert.True(result.Match.IsHardwareIdMatch);
        Assert.Equal("intel", result.Alternate!.UpdateId);
        Assert.False(result.Alternate.IsHardwareIdMatch);

        var preferNewest = await service.CheckOneAsync(device, result with { PreferNewest = true }, CatalogCheckService.GuessQueries(device, Win11("25H2")));
        Assert.Equal("intel", preferNewest.Match!.UpdateId);
        Assert.Equal("dell", preferNewest.Alternate!.UpdateId);
    }

    [Fact]
    public async Task A_user_query_is_the_only_one_tried_and_a_broken_page_is_reported_not_swallowed()
    {
        var device = new DeviceRecord { InstanceId = @"USB\X", Name = "Thing", HardwareIds = [@"USB\VID_1&PID_2"] };
        var fake = new FakeCatalog();
        fake.Pages["my words"] = new CatalogPage([], 0, 0, Empty: true);
        var previous = new CatalogQuery { InstanceId = @"USB\X", Kind = "Driver", Query = "my words", EditedByUser = true };

        var result = await FastChecks(fake).CheckOneAsync(device, previous, ["my words"]);

        Assert.Contains("empty page", result.LastError);
        Assert.True(result.EditedByUser);
        Assert.Equal("my words", result.Query);
        Assert.Equal([("my words", 0), ("my words", 0)], fake.Searches);
    }

    [Fact]
    public async Task No_listing_of_the_device_ids_means_no_match_and_clears_an_older_one()
    {
        var device = new DeviceRecord { InstanceId = @"USB\X", Name = "Thing", HardwareIds = [@"USB\VID_1&PID_2"] };
        var fake = new FakeCatalog();
        fake.Pages[@"USB\VID_1&PID_2"] = new CatalogPage([Row("a", "1.0", new DateTime(2026, 1, 1))], 1, 1, Total: 1);
        fake.Details["a"] = Detail("a", "1.0", "USB\\VID_9&PID_9");
        var previous = new CatalogQuery { InstanceId = @"USB\X", Kind = "Driver", Match = new CatalogMatch { UpdateId = "stale" } };

        var result = await new CatalogCheckService(fake) { Pause = TimeSpan.Zero }.CheckOneAsync(device, previous, [@"USB\VID_1&PID_2"]);

        Assert.Null(result.Match);
        Assert.Equal(1, result.DetailsRead);
        Assert.Equal("", result.LastError);
    }

    [Fact]
    public void Rows_report_newer_on_catalog_and_a_failed_search()
    {
        var device = new DeviceRecord { InstanceId = @"USB\X", Name = "BT", Class = "Bluetooth", HardwareIds = [@"USB\VID_1&PID_2"], DriverInf = "oem1.inf", DriverVersion = "1.0", DriverDate = new DateTime(2025, 1, 1) };
        var held = new PackageRecord { Folder = "Bluetooth - X - BT - 1.0", Class = "Bluetooth", Version = "1.0", Date = new DateTime(2025, 1, 1), AppliesTo = [new PackageDevice { InstanceId = @"USB\X" }] };
        var newer = new CatalogQuery { InstanceId = @"USB\X", Kind = "Driver", Match = new CatalogMatch { UpdateId = "c1", Version = "2.0", Date = new DateTime(2026, 1, 1) } };
        var failed = new CatalogQuery { InstanceId = @"USB\X", Kind = "Driver", LastError = "captcha" };

        Assert.Equal(DeviceStatus.NewerOnCatalog, Assert.Single(DeviceViewBuilder.Build([device], [held], null, null, [newer])).Status);
        Assert.Equal(DeviceStatus.CheckFailed, Assert.Single(DeviceViewBuilder.Build([device], [held], null, null, [failed])).Status);
        Assert.Equal(DeviceStatus.UpToDate, Assert.Single(DeviceViewBuilder.Build([device], [held], null, null, [])).Status);
    }
}
