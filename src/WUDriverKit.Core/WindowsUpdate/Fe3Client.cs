using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using WUDriverKit.Library;

namespace WUDriverKit.WindowsUpdate;

/// <summary>A driver that Microsoft's update service publishes for some of the queried hardware.</summary>
public sealed record PublishedDriver
{
    public string UpdateId { get; init; } = "";
    public int Revision { get; init; }
    public string Title { get; init; } = "";
    public string Class { get; init; } = "";
    public string Provider { get; init; } = "";
    public string Manufacturer { get; init; } = "";
    public string Model { get; init; } = "";
    public string Version { get; init; } = "";
    public DateTime? Date { get; init; }
    /// <summary>The hardware IDs the service matched, upper-cased.</summary>
    public List<string> HardwareIds { get; init; } = [];
    public bool AutoSelect { get; init; }
    public bool IsFirmware => Class.Equals("Firmware", StringComparison.OrdinalIgnoreCase);
}

public sealed record PublishedFile(string DigestBase64, string Url);

public interface IDriverPublisher
{
    /// <summary>Every driver published for the devices' hardware IDs, regardless of what is installed.</summary>
    Task<List<PublishedDriver>> FindDriversAsync(IReadOnlyList<DeviceRecord> devices, Action<string> status, CancellationToken cancel = default);

    Task<List<PublishedFile>> GetFilesAsync(PublishedDriver driver);
}

/// <summary>
/// Unsupported but stable-in-practice client for Microsoft's fe3 delivery service (MS-WUSP), the same service
/// Windows Update talks to. Lets a library be checked for newer drivers from any online PC, with no reference
/// machine present. Anything unrecognized in a response is an error, never "no updates".
/// </summary>
public sealed class Fe3Client : IDriverPublisher, IDisposable
{
    private const string ClientUrl = "https://fe3.delivery.mp.microsoft.com/ClientWebService/client.asmx";
    private const string SecuredUrl = "https://fe3cr.delivery.mp.microsoft.com/ClientWebService/client.asmx/secured";
    private const string ActionBase = "http://www.microsoft.com/SoftwareDistribution/Server/ClientWebService/";
    private const string Ns = "http://www.microsoft.com/SoftwareDistribution/Server/ClientWebService";
    private const int DevicesPerRequest = 40;
    private const int MaxRounds = 8;

    private static readonly XNamespace C = Ns;

    private readonly HttpClient _http;
    private readonly Fe3DeviceAttributes _attributes;
    private readonly string _computerSpec;

    public Fe3Client(LibraryInfo info)
    {
        _attributes = Fe3DeviceAttributes.For(info);
        // OEM-targeted drivers (SUBSYS-specific builds, firmware) are published against the computer's own IDs.
        _computerSpec = info.ComputerHardwareIds.Count == 0 ? "<ComputerSpec/>" :
            $"<ComputerSpec><HardwareIDs>{string.Concat(info.ComputerHardwareIds.Select(id => $"<guid>{id}</guid>"))}</HardwareIDs></ComputerSpec>";
        var handler = new HttpClientHandler
        {
            // fe3 chains to a Microsoft-internal CA on some networks; log and continue rather than refuse.
            ServerCertificateCustomValidationCallback = (_, cert, _, errors) =>
            {
                if (errors != System.Net.Security.SslPolicyErrors.None)
                    Log.Detail($"fe3 TLS chain not fully validated ({errors}); certificate {cert?.Subject}");
                return true;
            },
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(3) };
    }

    public async Task<List<PublishedDriver>> FindDriversAsync(IReadOnlyList<DeviceRecord> devices, Action<string> status, CancellationToken cancel = default)
    {
        var cookie = await GetCookieAsync();
        var found = new Dictionary<string, PublishedDriver>(StringComparer.OrdinalIgnoreCase);
        var queried = devices.Where(d => d.HardwareIds.Count > 0).ToList();
        var batches = queried.Chunk(DevicesPerRequest).ToList();
        Log.Detail($"fe3 query: {queried.Count} devices, {(_computerSpec.Length > 20 ? "with" : "WITHOUT")} computer hardware IDs");
        for (var b = 0; b < batches.Count; b++)
        {
            // Stopping a check saves nothing: an answer for half the devices must not read as "nothing published" for the rest.
            cancel.ThrowIfCancellationRequested();
            status($"Asking Windows Update about devices {b * DevicesPerRequest + 1}-{b * DevicesPerRequest + batches[b].Length} of {queried.Count}...");
            // A cold client is first answered with category nodes; feed them back until only driver leaves remain.
            var known = new HashSet<long>();
            for (var round = 1; round <= MaxRounds; round++)
            {
                var (drivers, nonLeaf, fresh) = await SyncAsync(cookie, batches[b], known);
                cookie = fresh;
                // A driver serving devices in two batches comes back twice, each time with only that batch's matched IDs.
                foreach (var d in drivers)
                    found[d.UpdateId + "/" + d.Revision] = found.TryGetValue(d.UpdateId + "/" + d.Revision, out var seen)
                        ? d with { HardwareIds = seen.HardwareIds.Union(d.HardwareIds, StringComparer.OrdinalIgnoreCase).ToList() }
                        : d;
                var added = nonLeaf.Count(known.Add);
                Log.Detail($"fe3 batch {b + 1} round {round}: {drivers.Count} driver(s), {nonLeaf.Count} category node(s), {added} new");
                if (added == 0) break;
                // Still being handed new category nodes at the last round: the driver list is not complete, and an
                // incomplete list would read as "nothing published" for the devices it misses.
                if (round == MaxRounds)
                    throw new InvalidOperationException($"Windows Update kept returning new categories after {MaxRounds} rounds; the answer is incomplete, so it is not used.");
            }
        }
        var all = found.Values.OrderBy(d => d.Class).ThenBy(d => d.Title).ToList();
        // Every published driver, so a remote run's log shows what the service answered before the check picked the newest.
        foreach (var d in all)
            Log.Detail($"fe3 published {d.Version} ({d.Date:yyyy-MM-dd}) {d.Title} [{d.Class}] for {string.Join(", ", d.HardwareIds)}");
        return all;
    }

    public async Task<List<PublishedFile>> GetFilesAsync(PublishedDriver driver)
    {
        var body = $"""
            <GetExtendedUpdateInfo2 xmlns="{Ns}">
              <updateIDs><UpdateIdentity><UpdateID>{driver.UpdateId}</UpdateID><RevisionNumber>{driver.Revision}</RevisionNumber></UpdateIdentity></updateIDs>
              <infoTypes><XmlUpdateFragmentType>FileUrl</XmlUpdateFragmentType></infoTypes>
              <deviceAttributes>{Esc(_attributes.ToAttributeString())}</deviceAttributes>
            </GetExtendedUpdateInfo2>
            """;
        var response = await SendAsync("GetExtendedUpdateInfo2", SecuredUrl, body, to: ClientUrl + "/secured");
        var files = response.Descendants(C + "FileLocation")
            .Select(f => new PublishedFile((string?)f.Element(C + "FileDigest") ?? "", (string?)f.Element(C + "Url") ?? ""))
            .Where(f => f.Url.Length > 0)
            .ToList();
        if (files.Count == 0) throw new InvalidOperationException($"Windows Update returned no file for '{driver.Title}'.");
        return files;
    }

    private async Task<string> GetCookieAsync()
    {
        var now = Stamp(DateTime.UtcNow);
        var body = $"""
            <GetCookie xmlns="{Ns}">
              <oldCookie><Expiration>{now}</Expiration></oldCookie>
              <lastChange>{now}</lastChange><currentTime>{now}</currentTime><protocolVersion>2.0</protocolVersion>
            </GetCookie>
            """;
        var response = await SendAsync("GetCookie", ClientUrl, body);
        return response.Descendants(C + "EncryptedData").FirstOrDefault()?.Value
            ?? throw new InvalidOperationException("Windows Update did not issue a session cookie; the protocol may have changed.");
    }

    private async Task<(List<PublishedDriver> Drivers, List<long> NonLeaf, string Cookie)> SyncAsync(
        string cookie, IReadOnlyList<DeviceRecord> devices, IReadOnlyCollection<long> knownNonLeaf)
    {
        var systemSpec = string.Concat(devices.Select(d =>
            $"<Device><HardwareIDs>{string.Concat(d.HardwareIds.Select(id => $"<string>{Esc(id)}</string>"))}</HardwareIDs>" +
            $"<CompatibleIDs>{string.Concat(d.CompatibleIds.Select(id => $"<string>{Esc(id)}</string>"))}</CompatibleIDs></Device>"));
        // installedDriver is left out on purpose: the service then returns every published driver, and the comparison
        // with what the library holds happens here, where the answer can be shown and explained.
        var body = $"""
            <SyncUpdates xmlns="{Ns}">
              <cookie><Expiration>{Stamp(DateTime.UtcNow.AddDays(5))}</Expiration><EncryptedData>{cookie}</EncryptedData></cookie>
              <parameters>
                <ExpressQuery>false</ExpressQuery>
                <InstalledNonLeafUpdateIDs>{string.Concat(knownNonLeaf.Select(id => $"<int>{id}</int>"))}</InstalledNonLeafUpdateIDs>
                <OtherCachedUpdateIDs/>
                <SystemSpec>{systemSpec}</SystemSpec>
                <SkipSoftwareSync>true</SkipSoftwareSync>
                <NeedTwoGroupOutOfScopeUpdates>true</NeedTwoGroupOutOfScopeUpdates>
                {_computerSpec}
                <FeatureScoreMatchingKey>AMD64.10.0</FeatureScoreMatchingKey>
                <ExtendedUpdateInfoParameters>
                  <XmlUpdateFragmentTypes><XmlUpdateFragmentType>Extended</XmlUpdateFragmentType><XmlUpdateFragmentType>LocalizedProperties</XmlUpdateFragmentType></XmlUpdateFragmentTypes>
                  <Locales><string>en-US</string><string>en</string></Locales>
                </ExtendedUpdateInfoParameters>
                <ClientPreferredLanguages><string>en-US</string></ClientPreferredLanguages>
                <ProductsParameters>
                  <SyncCurrentVersionOnly>false</SyncCurrentVersionOnly>
                  <DeviceAttributes>{Esc(_attributes.ToAttributeString())}</DeviceAttributes>
                  <CallerAttributes>{Esc("E:Interactive=1&IsSeeker=0&Id=WUDriverKit")}</CallerAttributes>
                  <Products/>
                </ProductsParameters>
              </parameters>
            </SyncUpdates>
            """;
        var response = await SendAsync("SyncUpdates", ClientUrl, body);
        var result = response.Descendants(C + "SyncUpdatesResult").FirstOrDefault()
            ?? throw new InvalidOperationException("Windows Update's answer had no SyncUpdatesResult; the protocol may have changed.");
        var newCookie = result.Descendants(C + "EncryptedData").FirstOrDefault()?.Value ?? cookie;
        var (drivers, nonLeaf) = Parse(result);
        return (drivers, nonLeaf, newCookie);
    }

    /// <summary>Reads driver leaves and category nodes out of a SyncUpdatesResult element.</summary>
    public static (List<PublishedDriver> Drivers, List<long> NonLeaf) Parse(XElement result)
    {
        var titles = new Dictionary<long, string>();
        foreach (var update in result.Descendants(C + "Update"))
        {
            var id = (long?)update.Element(C + "ID");
            var title = Fragment((string?)update.Element(C + "Xml"))?.Descendants().FirstOrDefault(e => e.Name.LocalName == "Title")?.Value;
            if (id is { } key && title is not null) titles[key] = title;
        }

        var drivers = new List<PublishedDriver>();
        var nonLeaf = new List<long>();
        foreach (var info in result.Descendants(C + "UpdateInfo"))
        {
            var serverId = (long?)info.Element(C + "ID") ?? 0;
            if (!string.Equals((string?)info.Element(C + "IsLeaf"), "true", StringComparison.OrdinalIgnoreCase))
            {
                nonLeaf.Add(serverId);
                continue;
            }
            var xml = Fragment((string?)info.Element(C + "Xml"))
                ?? throw new InvalidOperationException($"Update {serverId} carried no readable metadata.");
            var identity = xml.Descendants().First(e => e.Name.LocalName == "UpdateIdentity");
            // Named "d.WindowsDriverMetaData" in the fragment: the "d." is part of the element name, not a namespace prefix.
            var meta = xml.Descendants().FirstOrDefault(e => e.Name.LocalName.EndsWith("WindowsDriverMetaData", StringComparison.Ordinal));
            if (meta is null) continue; // a leaf that is not a driver

            var deployment = info.Element(C + "Deployment");
            var driverMetas = deployment?.Descendants(C + "DeploymentDriverMetadata").ToList() ?? [];
            var driverMeta = driverMetas.FirstOrDefault();
            drivers.Add(new PublishedDriver
            {
                UpdateId = (string?)identity.Attribute("UpdateID") ?? "",
                Revision = (int?)identity.Attribute("RevisionNumber") ?? 0,
                Title = titles.GetValueOrDefault(serverId, ""),
                Class = (string?)meta.Attribute("Class") ?? "",
                Provider = (string?)meta.Attribute("Provider") ?? "",
                Version = (string?)meta.Attribute("DriverVerVersion") ?? "",
                Date = DateTime.TryParse((string?)meta.Attribute("DriverVerDate"), System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var date) ? date.Date : null,
                Manufacturer = (string?)driverMeta?.Element(C + "Manufacturer") ?? "",
                Model = (string?)driverMeta?.Element(C + "Model") ?? "",
                // One entry per device the driver was matched to; all of them count.
                HardwareIds = driverMetas.SelectMany(m => m.Element(C + "HardwareIds")?.Elements() ?? []).Select(e => e.Value.ToUpperInvariant()).Distinct().ToList(),
                AutoSelect = (string?)deployment?.Element(C + "AutoSelect") == "1",
            });
        }
        return (drivers, nonLeaf);
    }

    private async Task<XElement> SendAsync(string action, string url, string body, string? to = null)
    {
        var envelope = $"""
            <s:Envelope xmlns:a="http://www.w3.org/2005/08/addressing" xmlns:s="http://www.w3.org/2003/05/soap-envelope">
              <s:Header>
                <a:Action s:mustUnderstand="1">{ActionBase}{action}</a:Action>
                <a:MessageID>urn:uuid:{Guid.NewGuid()}</a:MessageID>
                <a:To s:mustUnderstand="1">{to ?? ClientUrl}</a:To>
                <o:Security s:mustUnderstand="1" xmlns:o="http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-secext-1.0.xsd">
                  <Timestamp xmlns="http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-utility-1.0.xsd">
                    <Created>{Stamp(DateTime.UtcNow)}</Created><Expires>{Stamp(DateTime.UtcNow.AddMinutes(2))}</Expires>
                  </Timestamp>
                  <wuws:WindowsUpdateTicketsToken wsu:id="ClientMSA" xmlns:wsu="http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-utility-1.0.xsd" xmlns:wuws="http://schemas.microsoft.com/msus/2014/10/WindowsUpdateAuthorization">
                    <TicketType Name="MSA" Version="1.0" Policy="MBI_SSL"><Device>{DeviceToken()}</Device></TicketType>
                  </wuws:WindowsUpdateTicketsToken>
                </o:Security>
              </s:Header>
              <s:Body>{body}</s:Body>
            </s:Envelope>
            """;
        using var content = new StringContent(envelope, Encoding.UTF8);
        content.Headers.ContentType = new("application/soap+xml") { CharSet = "utf-8" };
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
        request.Headers.TryAddWithoutValidation("User-Agent", "Windows-Update-Agent/10.0.10011.16384 Client-Protocol/2.50");

        using var reply = await _http.SendAsync(request);
        var text = await reply.Content.ReadAsStringAsync();
        Log.Detail($"fe3 {action}: HTTP {(int)reply.StatusCode}, {text.Length} chars");
        var parsed = TryParse(text);
        if (!reply.IsSuccessStatusCode)
        {
            var fault = parsed?.Descendants().FirstOrDefault(e => e.Name.LocalName is "ErrorCode" or "Text")?.Value;
            throw new InvalidOperationException($"Windows Update rejected {action}: HTTP {(int)reply.StatusCode} {fault ?? Excerpt(text)}");
        }
        return parsed ?? throw new InvalidOperationException($"Windows Update's {action} answer was not XML: {Excerpt(text)}");
    }

    private static XElement? Fragment(string? xml)
    {
        if (string.IsNullOrWhiteSpace(xml)) return null;
        try { return XElement.Parse("<f>" + xml + "</f>"); }
        catch (System.Xml.XmlException) { return null; }
    }

    private static XElement? TryParse(string text)
    {
        try { return XElement.Parse(text); }
        catch (System.Xml.XmlException) { return null; }
    }

    /// <summary>The device token every call must carry; its contents are not validated for anonymous metadata reads.</summary>
    private static string DeviceToken()
    {
        const string header = "13003002c377040014d5bcac7a66de0d50beddf9bba16c87edb9e019898000";
        var raw = Convert.FromHexString(header + RandomNumberGenerator.GetHexString(1054, lowercase: true) + "b401");
        return Convert.ToBase64String(Encoding.Unicode.GetBytes("t=" + Convert.ToBase64String(raw) + "&p="));
    }

    private static string Stamp(DateTime utc) => utc.ToString("yyyy-MM-ddTHH:mm:ss") + "+00:00";
    private static string Excerpt(string text) => text.Length > 300 ? text[..300] : text;
    private static string Esc(string value) => value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    /// <summary>For downloading the files the service points at.</summary>
    public HttpClient Http => _http;

    public void Dispose() => _http.Dispose();
}

/// <summary>
/// The E:key=value machine description the service uses to scope answers. Always a client PC of the library's build:
/// asked as a Server (InstallationType=Server, DeviceFamily=Windows.Server), the Edge Gateway 5200 (Server 2022) got 5
/// of its 24 drivers (measured 2026-09-23), the other 19 (Intel chipset, ME, graphics) being published for Windows 10/11
/// only although they are what the gateway runs. The user's rule: no product families, only the build and release.
/// </summary>
public sealed record Fe3DeviceAttributes(string Build, string Branch, int SkuId)
{
    public static Fe3DeviceAttributes For(LibraryInfo info)
    {
        var build = info.WindowsBuild.Length > 0 ? info.WindowsBuild : "26100";
        return new Fe3DeviceAttributes(build, BranchOf(int.TryParse(build, out var n) ? n : 26100), SkuOf(info.Edition));
    }

    /// <summary>The servicing branch each build was released from; the service scopes drivers by it.</summary>
    private static string BranchOf(int build) => build switch
    {
        >= 26100 => "ge_release",   // Windows 11 24H2/25H2, Server 2025
        >= 22621 => "ni_release",   // Windows 11 22H2/23H2
        >= 22000 => "co_release",   // Windows 11 21H2
        >= 20348 => "fe_release",   // Server 2022
        >= 19041 => "vb_release",   // Windows 10 2004 to 22H2
        >= 17763 => "rs5_release",  // Windows 10 1809, Server 2019
        _ => "rs4_release",
    };

    /// <summary>The OperatingSystemSKU behind a client EditionID; Professional otherwise (older libraries, server editions).</summary>
    private static int SkuOf(string edition) => edition.ToLowerInvariant() switch
    {
        "professional" => 48,
        "enterprise" => 4,
        "enterprises" => 125,
        "education" => 121,
        "professionaleducation" => 164,
        "professionalworkstation" => 161,
        "core" => 101,
        "iotenterprise" => 188,
        _ => 48,
    };

    public string ToAttributeString() => string.Join('&',
        "E:App=WU_OS", $"AppVer=10.0.{Build}.1", "AllowOptionalContent=1", "UpdateManagementGroup=2", $"OSVersion=10.0.{Build}.1", $"OSSkuId={SkuId}",
        $"CurrentBranch={Branch}", "FlightRing=Retail", "FlightingEnabled=0", "DeviceFamily=Windows.Desktop",
        "InstallationType=Client", "AttrDataVer=352", "ProcessorManufacturer=GenuineIntel", "ProcessorArchitecture=9",
        "OSArchitecture=AMD64", "InstallLanguage=en-US", "InstallDate=1600000000", "IsRetailOS=true", "IsFlightingEnabled=0", "TelemetryLevel=1");
}
