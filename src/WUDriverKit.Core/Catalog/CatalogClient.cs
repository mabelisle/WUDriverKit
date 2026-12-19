using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace WUDriverKit.Catalog;

/// <summary>One row of a Catalog search result page.</summary>
public sealed record CatalogResult(string UpdateId, string Title, string Products, string Classification, DateTime? LastUpdated, string Version, long SizeBytes)
{
    public bool IsDriver => Classification.StartsWith("Drivers", StringComparison.OrdinalIgnoreCase);
}

/// <summary>A page of Microsoft Update Catalog results and the Catalog's reported pagination information.</summary>
/// <param name="Empty">The Catalog answered with its page shell but neither results nor a "no results" notice: it could not
/// handle the query (non-ASCII characters, braced GUIDs). Not the same as "nothing found".</param>
/// <param name="Total">The result count the Catalog prints. It caps result sets at 1000 *before* sorting, so a capped
/// set is an arbitrary subset and its first page is not necessarily the newest; <see cref="Capped"/> says so.</param>
public sealed record CatalogPage(List<CatalogResult> Results, int PageNumber, int PageCount, bool Empty = false, int Total = 0)
{
    public const int Cap = 1000;
    public bool Capped => Total >= Cap;
}

/// <summary>What the update's details page states; the hardware IDs are the only reliable applicability signal.</summary>
public sealed record CatalogDetail(string UpdateId, string Architecture, List<string> HardwareIds, string Provider, string Model, string Class, string Version, DateTime? VersionDate)
{
    public bool IsX64 => Regex.IsMatch(Architecture, @"\b(AMD64|x64)\b", RegexOptions.IgnoreCase);
}

public sealed record CatalogFile(string Url, string Sha256Base64, string Sha1Base64, string FileName);

/// <summary>The Catalog answered with something this code does not understand (changed layout, captcha, error page). Never "no updates".</summary>
public sealed class CatalogFormatException(string message) : Exception(message);

internal sealed class CatalogThrottledException(TimeSpan? retryAfter)
    : Exception("Microsoft Update Catalog is limiting search requests. " +
        (retryAfter is { } delay && delay > MinimumCooldown
            ? $"Wait at least {Math.Ceiling(delay.TotalSeconds)} seconds before trying again."
            : "Wait a few minutes before trying again."))
{
    internal static readonly TimeSpan MinimumCooldown = TimeSpan.FromMinutes(2);
    internal TimeSpan RetryAfter { get; } = retryAfter.GetValueOrDefault();
    internal TimeSpan Cooldown(TimeSpan minimum) => RetryAfter > minimum ? RetryAfter : minimum;
}

/// <summary>
/// The search index still lists the entry but its details page says "The update requested could not be found. It may no
/// longer be available" (seen 2026-09-23 on the Edge Gateway 5200 library, three Intel chipset entries). The entry is
/// skipped, not the device.
/// </summary>
public sealed class CatalogEntryGoneException(string updateId) : Exception($"The MS Catalog no longer has entry {updateId} (its details page says it may no longer be available).")
{
    public string UpdateId { get; } = updateId;
}

public interface ICatalogClient
{
    Task<CatalogPage> SearchAsync(string query, int page = 0, CancellationToken cancel = default);
    Task<CatalogDetail> GetDetailAsync(string updateId, CancellationToken cancel = default);
    Task<List<CatalogFile>> GetFilesAsync(string updateId);
}

/// <summary>Reads catalog.update.microsoft.com the way a browser does; the parsers are static so fixtures can test them.</summary>
public sealed class CatalogClient : ICatalogClient, IDisposable
{
    private const string Base = "https://www.catalog.update.microsoft.com/";
    private static readonly CatalogSearchPacer SharedSearchPacer = new(TimeSpan.FromSeconds(5));
    private readonly CatalogSearchPacer _searchPacer;
    private readonly HttpClient _http;

    public CatalogClient(HttpClient? http = null)
        : this(http, SharedSearchPacer)
    {
    }

    internal CatalogClient(HttpClient? http, CatalogSearchPacer searchPacer)
    {
        _searchPacer = searchPacer;
        _http = http ?? new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All }) { Timeout = TimeSpan.FromSeconds(90) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) WUDriverKit");
        _http.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en-US,en;q=0.9");
    }

    public HttpClient Http => _http;

    internal static Uri SearchUri(string query, int page = 0) =>
        new($"{Base}Search.aspx?q={Uri.EscapeDataString(query)}&p={page}");

    public async Task<CatalogPage> SearchAsync(string query, int page = 0, CancellationToken cancel = default)
    {
        var html = await GetAsync(SearchUri(query, page).AbsoluteUri, isSearch: true, cancel);
        return ParseSearch(html);
    }

    public async Task<CatalogDetail> GetDetailAsync(string updateId, CancellationToken cancel = default) =>
        ParseDetail(updateId, await GetAsync($"{Base}ScopedViewInline.aspx?updateid={updateId}", isSearch: false, cancel));

    public async Task<List<CatalogFile>> GetFilesAsync(string updateId)
    {
        var id = Guid.Parse(updateId).ToString();
        var json = $"[{{\"size\":0,\"updateID\":\"{id}\",\"uidInfo\":\"{id}\"}}]";
        using var content = new FormUrlEncodedContent([new KeyValuePair<string, string>("updateIDs", json)]);
        using var response = await _http.PostAsync(Base + "DownloadDialog.aspx", content);
        response.EnsureSuccessStatusCode();
        return ParseDownloadDialog(await response.Content.ReadAsStringAsync());
    }

    private async Task<string> GetAsync(string url, bool isSearch, CancellationToken cancel)
    {
        Exception? last = null;
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                if (isSearch) await _searchPacer.WaitAsync(cancel);
                using var response = await _http.GetAsync(url, cancel);
                Log.Detail($"catalog GET {url}: HTTP {(int)response.StatusCode}");
                var retryAfter = response.Headers.RetryAfter;
                var retryDelay = retryAfter?.Delta ?? (retryAfter?.Date - DateTimeOffset.UtcNow);
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                    throw new CatalogThrottledException(retryDelay);

                var html = await response.Content.ReadAsStringAsync(cancel);
                if (Regex.IsMatch(Text(html), @"\bToo many search requests\s*\.\s*Please wait a few minutes and try again\b", RegexOptions.IgnoreCase))
                    throw new CatalogThrottledException(retryDelay);

                response.EnsureSuccessStatusCode();
                Challenge(html);
                return html;
            }
            catch (CatalogThrottledException ex)
            {
                _searchPacer.Defer(ex.Cooldown(CatalogThrottledException.MinimumCooldown));
                throw;
            }
            catch (HttpRequestException ex) { last = ex; }
            catch (TaskCanceledException ex) when (!cancel.IsCancellationRequested) { last = ex; }
            if (attempt < 3) await Task.Delay(TimeSpan.FromSeconds(2 * attempt), cancel);
        }
        throw new CatalogFormatException($"The MS Catalog did not answer after 3 attempts: {last?.Message}");
    }

    /// <summary>A captcha or error page must surface as an error, never as an empty result.</summary>
    internal static void Challenge(string html)
    {
        if (Regex.IsMatch(html, @"captcha|Error Number:|encountered an error", RegexOptions.IgnoreCase))
            throw new CatalogFormatException("The MS Catalog returned an error or a challenge page instead of results.");
    }

    internal static CatalogPage ParseSearch(string html)
    {
        var rows = Regex.Matches(html, @"<tr\b[^>]*\bid=""([0-9a-f-]{36})_R\d+""[^>]*>(.*?)</tr>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        var noResults = Regex.IsMatch(html, @"ctl00_catalogBody_noResults|did not find any results", RegexOptions.IgnoreCase);
        if (rows.Count == 0 && !noResults)
        {
            if (html.Contains("ctl00_catalogBody_ResultsHeaderTable", StringComparison.Ordinal))
                return new CatalogPage([], 0, 0, Empty: true);
            throw new CatalogFormatException("Unrecognized MS Catalog search page; refusing to report no results.");
        }

        var results = new List<CatalogResult>();
        foreach (Match row in rows)
        {
            var cells = Regex.Matches(row.Groups[2].Value, @"<td\b[^>]*>(.*?)</td>", RegexOptions.Singleline);
            if (cells.Count < 7) throw new CatalogFormatException("The MS Catalog search columns changed.");
            var id = row.Groups[1].Value;
            var sizeText = Element(row.Value, id + "_originalSize");
            var title = Text(cells[1].Groups[1].Value);
            var version = Text(cells[5].Groups[1].Value);
            // Intel chipset rows print "n/a" here and the version only in the title ("INTEL - System - 10.1.7.4", seen
            // 2026-10-08). With their 1968 dates, "n/a" ranked as version 0 and the row could be pruned unread. The
            // details page states the real version; this one only orders the rows before details are opened.
            if (!System.Version.TryParse(version, out _) && Regex.Match(title, @"\s-\s(\d+(?:\.\d+){1,3})$") is { Success: true } inTitle)
                version = inTitle.Groups[1].Value;
            results.Add(new CatalogResult(
                id,
                title,
                Text(cells[2].Groups[1].Value),
                Text(cells[3].Groups[1].Value),
                ParseDate(Text(cells[4].Groups[1].Value)),
                version,
                long.TryParse(sizeText, out var size) ? size : 0));
        }

        var paging = Regex.Match(html, @"([\d,]+)\s*\(page\s+(\d+)\s+of\s+(\d+)\)", RegexOptions.IgnoreCase);
        var total = paging.Success ? int.Parse(paging.Groups[1].Value.Replace(",", "")) : rows.Count;
        var pageNumber = paging.Success ? int.Parse(paging.Groups[2].Value) : 1;
        var pageCount = paging.Success ? int.Parse(paging.Groups[3].Value) : (rows.Count > 0 ? 1 : 0);
        return new CatalogPage(results, pageNumber, pageCount, Total: total);
    }

    internal static CatalogDetail ParseDetail(string updateId, string html)
    {
        var architecture = Regex.Replace(Element(html, "archDiv", "div"), @"^Architecture:\s*", "");
        if (architecture.Length == 0 && Regex.IsMatch(html, @"The update requested could not be found", RegexOptions.IgnoreCase))
            throw new CatalogEntryGoneException(updateId);
        if (architecture.Length == 0)
            throw new CatalogFormatException($"The details page for {updateId} has no architecture; the MS Catalog layout may have changed.");

        var ids = new List<string>();
        var start = html.IndexOf("id=\"driverhwIDs\"", StringComparison.Ordinal);
        if (start >= 0)
        {
            var tail = html[start..];
            var next = tail.IndexOf("id=\"driverupdateIDs\"", StringComparison.Ordinal);
            if (next >= 0) tail = tail[..next];
            ids = Regex.Matches(tail, @"<div\b[^>]*\bstyle=[""'][^""']*padding-bottom:\s*0\.3em;?[^""']*[""'][^>]*>(.*?)</div>", RegexOptions.Singleline)
                .Select(m => Text(m.Groups[1].Value).ToUpperInvariant())
                .Where(s => s.Length > 0).Distinct().ToList();
        }

        return new CatalogDetail(updateId, architecture, ids,
            Element(html, "ScopedViewHandler_driverProvider"),
            Element(html, "ScopedViewHandler_driverModel"),
            Element(html, "ScopedViewHandler_driverClass"),
            Element(html, "ScopedViewHandler_version"),
            ParseDate(Element(html, "ScopedViewHandler_versionDate")));
    }

    internal static List<CatalogFile> ParseDownloadDialog(string html)
    {
        var records = new SortedDictionary<int, Dictionary<string, string>>();
        foreach (Match m in Regex.Matches(html, @"downloadInformation\[0\]\.files\[(\d+)\]\.(url|digest|sha256|fileName)\s*=\s*'([^']*)'"))
        {
            var index = int.Parse(m.Groups[1].Value);
            if (!records.TryGetValue(index, out var record)) records[index] = record = [];
            record[m.Groups[2].Value] = WebUtility.HtmlDecode(m.Groups[3].Value);
        }
        if (records.Count == 0) throw new CatalogFormatException("No download files were listed; the MS Catalog download dialog may have changed.");

        var files = new List<CatalogFile>();
        foreach (var record in records.Values)
        {
            var url = record.GetValueOrDefault("url", "");
            if (url.Length == 0) throw new CatalogFormatException("A download file has no URL; refusing an incomplete payload list.");
            var uri = new Uri(Regex.Replace(url, "^http:", "https:"));
            if (!uri.Host.EndsWith("download.windowsupdate.com", StringComparison.OrdinalIgnoreCase))
                throw new CatalogFormatException($"Unexpected download host {uri.Host}; refusing.");
            files.Add(new CatalogFile(uri.AbsoluteUri, record.GetValueOrDefault("sha256", ""), record.GetValueOrDefault("digest", ""), record.GetValueOrDefault("fileName", "")));
        }
        return files;
    }

    private static string Element(string html, string id, string tag = "span")
    {
        var m = Regex.Match(html, $@"<{tag}\b[^>]*\bid=[""']{Regex.Escape(id)}[""'][^>]*>(.*?)</{tag}>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        return m.Success ? Text(m.Groups[1].Value) : "";
    }

    private static string Text(string fragment)
    {
        var stripped = Regex.Replace(fragment, @"(?is)<script\b.*?</script>", "");
        stripped = Regex.Replace(stripped, @"<[^>]+>", " ");
        return Regex.Replace(WebUtility.HtmlDecode(stripped), @"\s+", " ").Trim();
    }

    /// <summary>The Catalog prints US dates ("6/7/2026").</summary>
    internal static DateTime? ParseDate(string text) =>
        DateTime.TryParseExact(text.Trim(), ["M/d/yyyy", "MM/dd/yyyy", "yyyy-MM-dd"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d.Date : null;

    public void Dispose() => _http.Dispose();
}
