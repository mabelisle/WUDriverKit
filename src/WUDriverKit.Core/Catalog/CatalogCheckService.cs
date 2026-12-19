using System.Text.RegularExpressions;
using WUDriverKit.Capture;
using WUDriverKit.Library;
using WUDriverKit.Packages;

namespace WUDriverKit.Catalog;

/// <summary>
/// Finds, per device, the newest Catalog driver whose details page lists one of the device's hardware or compatible IDs.
/// Titles and search hits never establish applicability; only the details page does.
/// </summary>
/// <summary>What to search for: a device's base driver ("Driver") or its extension ("Extension").</summary>
public sealed record CatalogTarget(DeviceRecord Device, string Kind);

public sealed class CatalogCheckService(ICatalogClient client, WindowsTarget? target = null)
{
    /// <summary>Details pages opened per query before giving up; each is one HTTP request.</summary>
    public int MaxDetailsPerQuery { get; init; } = 8;
    /// <summary>Result pages (25 rows each) read per query while every driver row so far is for a newer Windows release.</summary>
    public int MaxPagesPerQuery { get; init; } = 6;
    public TimeSpan Pause { get; init; } = TimeSpan.FromMilliseconds(750);
    internal TimeSpan EmptyPageRetryDelay { get; init; } = TimeSpan.FromSeconds(5);
    internal TimeSpan CatalogRecoveryDelay { get; init; } = TimeSpan.FromSeconds(20);
    internal TimeSpan ThrottleCooldown { get; init; } = CatalogThrottledException.MinimumCooldown;

    private readonly Dictionary<string, CatalogDetail> _details = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string Query, int Page), CatalogPage> _searchPages = [];
    private (string Query, int Page)? _lastAnsweredSearch;
    /// <summary>Each refusal of the same request in a row doubles the wait, up to this; a longer wait the server itself asks for is still honoured.</summary>
    internal static readonly TimeSpan LongestThrottleCooldown = TimeSpan.FromMinutes(15);

    private sealed class CatalogSearchUnavailableException()
        : Exception("Microsoft Update Catalog is still returning empty pages for a search that worked earlier in this run.");

    /// <summary>Runs the search for each target (a device's base driver or its extension) and returns the updated query records.</summary>
    /// <remarks>Every target is searched, whatever driver it runs today: "all" means all (the user's word, 2026-09-22, after a bulk
    /// check that skipped devices on drivers shipped with Windows ended at "[17/139]" and read as a stopped run). Only a target
    /// with nothing to search for (no ID and no name) is left out.</remarks>
    public async Task<List<CatalogQuery>> CheckAsync(IReadOnlyList<CatalogTarget> targets, IReadOnlyList<CatalogQuery> existing, OperationReporter report)
    {
        _searchPages.Clear();
        _lastAnsweredSearch = null;

        // Decide what will be searched before searching anything, so the counter runs over the searched rows only.
        var searchable = new List<(DeviceRecord Device, string Kind, CatalogQuery? Previous, IReadOnlyList<string> Guesses)>();
        foreach (var (device, kind) in targets)
        {
            var previous = existing.FirstOrDefault(q => q.InstanceId.Equals(device.InstanceId, StringComparison.OrdinalIgnoreCase) && q.Kind == kind);
            var guesses = previous is { EditedByUser: true, Query.Length: > 0 } ? [previous.Query] : GuessQueries(device, target);
            if (guesses.Count == 0)
            {
                Log.Detail($"catalog: no searchable ID for {device.Name} ({device.InstanceId})");
                continue;
            }
            searchable.Add((device, kind, previous, guesses));
        }
        if (searchable.Count < targets.Count)
            Log.Info($"MS Catalog: searching {searchable.Count} of {targets.Count} rows; the rest have no ID or name to search for.");

        var results = new List<CatalogQuery>();
        for (var i = 0; i < searchable.Count; i++)
        {
            if (report.Cancel.IsCancellationRequested) break;
            var (device, kind, previous, guesses) = searchable[i];
            report.Status($"[{i + 1}/{searchable.Count}] MS Catalog: {device.Name}{(kind == "Extension" ? " (extension)" : "")}");
            try
            {
                results.Add(await CheckOneAsync(device, kind, previous, guesses, report));
            }
            catch (OperationCanceledException) when (report.Cancel.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is CatalogSearchUnavailableException or CatalogThrottledException)
            {
                var remaining = searchable.Count - i;
                report.Status($"MS Catalog check stopped. {ex.Message} Completed results are kept. {remaining} of {searchable.Count} items still need an MS Catalog check.");
                break;
            }
        }
        return results;
    }

    public Task<CatalogQuery> CheckOneAsync(DeviceRecord device, CatalogQuery? previous, IReadOnlyList<string> queries) =>
        CheckOneAsync(device, "Driver", previous, queries);

    /// <summary>Checks the Update Catalog for entries matching one device and package kind.</summary>
    /// <param name="kind">"Driver" accepts only non-Extension entries; "Extension" only Extension-class ones. Both list the same hardware IDs.</param>
    public Task<CatalogQuery> CheckOneAsync(DeviceRecord device, string kind, CatalogQuery? previous, IReadOnlyList<string> queries)
    {
        _searchPages.Clear();
        _lastAnsweredSearch = null;
        return CheckOneAsync(device, kind, previous, queries, report: null);
    }

    private async Task<CatalogQuery> CheckOneAsync(DeviceRecord device, string kind, CatalogQuery? previous, IReadOnlyList<string> queries, OperationReporter? report)
    {
        var cancel = report?.Cancel ?? CancellationToken.None;
        var wantExtension = kind == "Extension";
        var ids = device.HardwareIds.Concat(device.CompatibleIds).Select(id => id.ToUpperInvariant()).ToHashSet();
        var hardwareIds = device.HardwareIds.Select(id => id.ToUpperInvariant()).ToHashSet();
        var record = (previous ?? new CatalogQuery { InstanceId = device.InstanceId, Kind = kind }) with
        {
            DeviceName = device.Name, LastSearchedUtc = DateTime.UtcNow, ResultCount = 0, DetailsRead = 0, DetailsMatched = 0, NewerReleaseRows = 0, LastError = "", Capped = false,
        };
        // The user can switch the release filter off for a device (CatalogQuery.IgnoreRelease); the target still breaks ties.
        var releaseFilter = record.IgnoreRelease ? null : target;
        try
        {
            // Keep independent ID searches: a SUBSYS-specific query finds the OEM build while a vendor/device pair
            // can find a newer generic build. Release-qualified variants can reuse a complete search for the same ID.
            // Two bests are kept, as Windows ranks them: a match on one of the device's hardware IDs (OEM-targeted build)
            // and a match on a compatible ID only (generic vendor build).
            CatalogMatch? specific = null, generic = null;
            CatalogResult? specificRow = null, genericRow = null;
            var queriesUsed = new List<string>();
            var recognisedPages = 0;
            var anyCapped = false;
            string? newerOnly = null;
            CatalogMatch? best = null;
            var examined = new HashSet<CatalogResult>();
            var canOnlyMatchHardwareIds = hardwareIds.SetEquals(ids);
            var coveredIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var releaseWords = (target?.CatalogWords ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var (query, preview) in SearchOrder(queries, record.EditedByUser ? [] : releaseWords))
            {
                var space = query.IndexOf(' ');
                if (space > 0 && coveredIds.Contains(query[..space]) && releaseWords.Contains(query[(space + 1)..])) continue;
                if (queriesUsed.Contains(query, StringComparer.OrdinalIgnoreCase)) continue;
                var isNameGuess = !record.EditedByUser && query == queries[^1] && !LooksLikeId(query);
                if (isNameGuess && best is not null) break;
                // The revision guess is a fallback too: it costs a request per device and only pays when the broader
                // strings were cut at 1000 and showed nothing of this device.
                if (!record.EditedByUser && best is not null && query.Contains("&REV_", StringComparison.OrdinalIgnoreCase)) continue;
                // The bare ID query is often capped (an arbitrary sample), but it also finds entries that are not tagged with the
                // release word (Voice Clarity 1.0.4.x), so it always runs; pruning keeps it to the rows that could beat the best.
                var page = await SearchAsync(query, 0, report, cancel);
                var completePage = !page.Capped && page.PageNumber == 1 && page.PageCount == 1 && page.Total == page.Results.Count;
                // For a large result set, spend the detail budget on focused queries first. The bare search page
                // is cached for its normal turn afterwards. A failed preview is handled here only once.
                if (preview && !page.Empty && !completePage) continue;
                queriesUsed.Add(query);
                if (page.Empty)
                {
                    Log.Detail($"catalog '{query}': empty page after retry");
                    if (record.EditedByUser)
                        throw new CatalogFormatException($"The MS Catalog returned an empty page for '{query}' after retrying. Try again later or use plain ASCII without braces.");
                    continue;
                }
                recognisedPages++;
                anyCapped |= page.Capped;
                var (drivers, otherProduct) = Candidates(page, releaseFilter);
                record = record with { ResultCount = record.ResultCount + page.Results.Count, NewerReleaseRows = record.NewerReleaseRows + otherProduct };
                Log.Detail($"catalog '{query}': {page.Total} results ({page.PageCount} pages){(page.Capped ? " CAPPED" : "")}, {drivers.Count} drivers on the first page{(otherProduct > 0 ? $", {otherProduct} for a newer Windows release left out" : "")}");
                // The Catalog lists newest first, so for an older release the first pages can hold nothing but entries for
                // newer ones: 'PCI\VEN_8086&DEV_0D9F&REV_03' (I225-IT, Server 2022 21H2, 2026-10-08) showed 50 rows tagged
                // 22H2 and later before the Server 21H2 build on page 3. Read on while nothing has matched and no row could.
                var pagesRead = 1;
                while (drivers.Count == 0 && otherProduct > 0 && best is null && page.PageNumber < page.PageCount)
                {
                    if (pagesRead >= MaxPagesPerQuery)
                    {
                        newerOnly = $"the first {pagesRead} pages of '{query}' list only drivers for a Windows release newer than {target!.Release}, and " +
                                    $"{page.PageCount - pagesRead} more pages were not read; nothing is known. Add {target.Release} to the search (try '{query} {target.Release}')";
                        break;
                    }
                    page = await SearchAsync(query, pagesRead++, report, cancel);
                    if (page.Empty)
                        throw new CatalogFormatException($"The MS Catalog returned an empty page for '{query}' on page {pagesRead} after retrying.");
                    (drivers, otherProduct) = Candidates(page, releaseFilter);
                    record = record with { ResultCount = record.ResultCount + page.Results.Count, NewerReleaseRows = record.NewerReleaseRows + otherProduct };
                    Log.Detail($"catalog '{query}' page {page.PageNumber}: {drivers.Count} drivers{(otherProduct > 0 ? $", {otherProduct} for a newer Windows release left out" : "")}");
                }
                if (drivers.Count == 0) continue;

                var read = 0;
                foreach (var result in drivers)
                {
                    // A repeated row contributes the same result for this device and kind. A different product
                    // label for the same update still gets evaluated using the cached details.
                    if (examined.Contains(result)) continue;
                    if (canOnlyMatchHardwareIds && specificRow is not null && Version.TryParse(result.Version, out _) &&
                        (CompareRows(result, specificRow) < 0 || (CompareRows(result, specificRow) == 0 && !CouldPrefer(result, specific!))))
                    {
                        examined.Add(result);
                        continue;
                    }
                    // Skip a row that can beat neither best (or a same-age row that cannot improve either); rows are not in
                    // a strict order once placeholder dates are in play, so a row that cannot win is skipped, never a stop.
                    if (specificRow is not null && genericRow is not null)
                    {
                        var ageS = CompareRows(result, specificRow);
                        var ageG = CompareRows(result, genericRow);
                        if (ageS < 0 && ageG < 0) continue;
                        if (ageS <= 0 && ageG <= 0 && !CouldPrefer(result, specific!) && !CouldPrefer(result, generic!)) continue;
                    }
                    else if ((specificRow ?? genericRow) is { } onlyRow && CompareRows(result, onlyRow) <= 0 && read >= 3)
                        continue;                                 // the other kind may still exist below, but not at any cost
                    if (read >= MaxDetailsPerQuery) break;
                    CatalogDetail detail;
                    try { detail = await DetailAsync(result.UpdateId, report, cancel); }
                    catch (CatalogEntryGoneException gone)
                    {
                        // A stale index entry is the Catalog's problem, not a doubt about this device: the next row may still match.
                        Log.Detail($"catalog detail {result.UpdateId} {result.Version}: gone ({gone.Message})");
                        examined.Add(result);
                        read++;
                        continue;
                    }
                    examined.Add(result);
                    read++;
                    var matched = detail.HardwareIds.FirstOrDefault(hardwareIds.Contains) ?? detail.HardwareIds.FirstOrDefault(ids.Contains);
                    Log.Detail($"catalog detail {result.UpdateId} {result.Version} {result.Products}: arch {detail.Architecture}, {detail.HardwareIds.Count} IDs, match {matched ?? "-"}");
                    if (!detail.IsX64 || matched is null) continue;
                    if (detail.Class.Equals("Extension", StringComparison.OrdinalIgnoreCase) != wantExtension) continue;
                    record = record with { DetailsMatched = record.DetailsMatched + 1 };
                    var candidate = new CatalogMatch
                    {
                        UpdateId = result.UpdateId, Title = result.Title, Products = result.Products, Provider = detail.Provider, Class = detail.Class,
                        Version = detail.Version.Length > 0 ? detail.Version : result.Version, Date = detail.VersionDate ?? result.LastUpdated,
                        SizeBytes = result.SizeBytes, HardwareIds = detail.HardwareIds, MatchedHardwareId = matched,
                        IsHardwareIdMatch = hardwareIds.Contains(matched),
                    };
                    if (candidate.IsHardwareIdMatch)
                    {
                        if (specific is null || CompareRows(result, specificRow!) > 0 || (CompareRows(result, specificRow!) == 0 && Prefers(candidate, specific)))
                        {
                            (specific, specificRow) = (candidate, result);
                            record = record with { Query = query, Capped = page.Capped };
                        }
                    }
                    else if (generic is null || CompareRows(result, genericRow!) > 0 || (CompareRows(result, genericRow!) == 0 && Prefers(candidate, generic)))
                    {
                        (generic, genericRow) = (candidate, result);
                        if (specific is null) record = record with { Query = query, Capped = page.Capped };
                    }
                    best = specific ?? generic;
                }
                record = record with { DetailsRead = record.DetailsRead + read };
                // The release word only narrows this ID. A confirmed hit on a complete, fully examined page lets
                // us skip those searches even when the winning version was first discovered on this very page.
                if (best is not null && !record.EditedByUser && target is not null && space < 0 && LooksLikeId(query)
                    && completePage
                    && drivers.All(examined.Contains))
                    coveredIds.Add(query);
            }
            // Every guess answered with the empty shell page: the Catalog was never really asked.
            if (recognisedPages == 0 && queriesUsed.Count > 0)
                throw new CatalogFormatException("The MS Catalog returned an empty page for every search string after retrying. Try again later or edit the MS Catalog search.");
            // No match out of a truncated list is not "no match": the entry may sit in the part that was cut off.
            if (best is null) record = record with { Query = string.Join("  |  ", queriesUsed), Capped = anyCapped };
            // Nor is one out of pages left unread after nothing but newer-release entries.
            if (best is null && newerOnly is not null) record = record with { LastError = newerOnly };
            // Windows would install the hardware-ID match; the user may ask for the newest version instead.
            var shown = record.PreferNewest && generic is not null && specific is not null && LibraryTidy.CompareAge(generic.Version, generic.Date, specific.Version, specific.Date) > 0
                ? generic : specific ?? generic;
            var other = shown == specific ? generic : specific;
            if (other is not null && other.Version == shown!.Version && other.Date == shown.Date) other = null;
            // No match after every query is a result, not an error. The previous match, if any, no longer stands.
            return record with { Match = shown, Alternate = other };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException
                                   && !(ex is OperationCanceledException && cancel.IsCancellationRequested)
                                   && !((ex is CatalogSearchUnavailableException or CatalogThrottledException) && report is not null))
        {
            // One device's failure (a page that does not parse as expected included) must not lose the devices already
            // searched. The earlier match is dropped too: next to an error it would read as the current answer.
            Log.Detail($"catalog check failed for {device.Name}: {ex}");
            return record with { LastError = ex.Message, Match = null, Alternate = null };
        }
    }

    /// <summary>
    /// The page's driver rows that can serve this library, and how many were left out because every release tag they carry
    /// is newer than the library's ("25H2 and later" seen from 24H2): such an entry is not a candidate, however new. Nothing
    /// else in the Products column excludes an entry (WindowsTarget.Applies).
    /// </summary>
    private (List<CatalogResult> Drivers, int NewerRelease) Candidates(CatalogPage page, WindowsTarget? releaseFilter)
    {
        var newerRelease = page.Results.Count(r => r.IsDriver && releaseFilter is not null && !releaseFilter.Applies(r.Products));
        // Best first as far as a sort can say it (Server entries first on a Server library, then newest): a placeholder date
        // (1968, 1970) sorts last, so the loop that reads them never stops early; it only skips rows that cannot beat the
        // bests (CompareRows treats such a date as no date).
        var serverFirst = target is { IsServer: true };
        var drivers = page.Results.Where(r => r.IsDriver && (releaseFilter is null || releaseFilter.Applies(r.Products)))
            .OrderByDescending(r => serverFirst && WindowsTarget.IsServerEntry(r.Products))
            .ThenByDescending(r => LibraryTidy.RealDate(r.LastUpdated) ?? DateTime.MinValue).ThenByDescending(r => ParseVersion(r.Version)).ToList();
        return (drivers, newerRelease);
    }

    /// <summary>
    /// Positive when a beats b: on a Server library an entry published for a Server first (the user's choice, 2026-10-08,
    /// see WindowsTarget.IsServerEntry), then newer by date first then version, as everywhere else.
    /// </summary>
    private int CompareRows(CatalogResult a, CatalogResult b)
    {
        if (target is { IsServer: true } && WindowsTarget.IsServerEntry(a.Products) != WindowsTarget.IsServerEntry(b.Products))
            return WindowsTarget.IsServerEntry(a.Products) ? 1 : -1;
        return Packages.LibraryTidy.CompareAge(a.Version, a.LastUpdated, b.Version, b.LastUpdated);
    }

    /// <summary>A same-age row is worth a details request only if it could replace the best on the release preference.</summary>
    private bool CouldPrefer(CatalogResult row, CatalogMatch best) => PublishedForTarget(row.Products) && !PublishedForTarget(best.Products);

    /// <summary>Whether the Products column names the library's own product ("25H2", "Vibranium", "Server 2022").</summary>
    private bool PublishedForTarget(string products) =>
        target is { PreferredWord.Length: > 0 } && products.Contains(target.PreferredWord, StringComparison.OrdinalIgnoreCase);

    private static bool LooksLikeId(string query) => query.Contains('\\') || query.Contains('&') || query.Contains('_');

    // Keep OEM and generic searches in their usual order. Within each ID group try the bare ID first so a
    // complete page can answer all its release variants. Preserve the name and revision fallbacks at the end.
    private static IEnumerable<(string Query, bool Preview)> SearchOrder(IReadOnlyList<string> queries, HashSet<string> releaseWords)
    {
        var previewed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var query in queries)
        {
            var space = query.IndexOf(' ');
            if (space > 0 && releaseWords.Contains(query[(space + 1)..]) && LooksLikeId(query[..space])
                && queries.Contains(query[..space], StringComparer.OrdinalIgnoreCase) && previewed.Add(query[..space]))
                yield return (query[..space], true);
            yield return (query, false);
        }
    }

    private async Task<CatalogPage> SearchAsync(string query, int page, OperationReporter? report, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        var key = (query, page);
        if (_searchPages.TryGetValue(key, out var cached)) return cached;

        var result = await RequestSearchPageAsync(key, report, cancel);
        if (result.Empty)
        {
            Log.Detail($"catalog '{query}' page {page + 1}: empty page, retrying after {EmptyPageRetryDelay.TotalSeconds:g}s");
            await Task.Delay(EmptyPageRetryDelay, cancel);
            result = await RequestSearchPageAsync(key, report, cancel);

            // Some terms consistently return an empty shell. Confirm a run-wide problem with a search that answered earlier.
            if (result.Empty && _lastAnsweredSearch is { } answered && (await RequestSearchPageAsync(answered, report, cancel)).Empty)
            {
                report?.Status($"MS Catalog is returning empty pages for a previously working search. Waiting {CatalogRecoveryDelay.TotalSeconds:g} seconds before retrying.");
                await Task.Delay(CatalogRecoveryDelay, cancel);
                if ((await RequestSearchPageAsync(answered, report, cancel)).Empty)
                    throw new CatalogSearchUnavailableException();

                result = await RequestSearchPageAsync(key, report, cancel);
            }
        }

        if (!result.Empty)
        {
            _searchPages[key] = result;
            _lastAnsweredSearch = key;
        }
        return result;
    }

    private Task<CatalogPage> RequestSearchPageAsync((string Query, int Page) search, OperationReporter? report, CancellationToken cancel) =>
        RequestAsync(() => client.SearchAsync(search.Query, search.Page, cancel), report, cancel);

    private async Task<CatalogDetail> DetailAsync(string updateId, OperationReporter? report, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (_details.TryGetValue(updateId, out var cached)) return cached;
        var detail = await RequestAsync(() => client.GetDetailAsync(updateId, cancel), report, cancel);
        await Task.Delay(Pause, cancel);
        return _details[updateId] = detail;
    }

    private async Task<T> RequestAsync<T>(Func<Task<T>> request, OperationReporter? report, CancellationToken cancel)
    {
        // The limit is not an answer and not a failure: wait it out and ask again, as often as it takes (the user's
        // rule, 2026-12-07; a run used to give up at the second limit and leave the remaining rows unsearched). Only
        // Stop ends the wait. A request refused again right after its wait gets a longer one.
        for (var refusals = 1; ; refusals++)
        {
            cancel.ThrowIfCancellationRequested();
            try
            {
                return await request();
            }
            catch (CatalogThrottledException ex) when (report is not null)
            {
                // Never shorter than what the server asked for: the ceiling limits the doubling only.
                var asked = ex.Cooldown(ThrottleCooldown);
                var cooldown = asked;
                for (var i = 1; i < refusals && cooldown < LongestThrottleCooldown; i++) cooldown += cooldown;
                if (cooldown > LongestThrottleCooldown) cooldown = asked > LongestThrottleCooldown ? asked : LongestThrottleCooldown;
                report.Status($"Microsoft Update Catalog is limiting search requests{(refusals > 1 ? $" ({refusals} times in a row)" : "")}. " +
                              $"Waiting {Math.Ceiling(cooldown.TotalSeconds)} seconds, then resuming; Stop ends the check and keeps the completed results.");
                await Task.Delay(cooldown, cancel);
            }
        }
    }

    /// <summary>Same version and date: prefer the entry published for the library's Windows release.</summary>
    private bool Prefers(CatalogMatch candidate, CatalogMatch current) => PublishedForTarget(candidate.Products) && !PublishedForTarget(current.Products);

    public static Uri? BrowserSearchUri(DeviceRecord device, CatalogQuery? saved, WindowsTarget? target)
    {
        var query = saved is { Query.Length: > 0 } && (saved.EditedByUser || saved.Match is not null)
            ? saved.Query.Trim()
            : null;
        if (string.IsNullOrEmpty(query))
            query = GuessQueries(device, saved?.IgnoreRelease == true ? null : target).FirstOrDefault();
        return query is null ? null : CatalogClient.SearchUri(query);
    }

    /// <summary>
    /// The Catalog indexes hardware IDs, and searching one returns that device's drivers newest first. Try the most specific
    /// ID first (without the revision, which the Catalog lists separately), then the vendor/device pair, then the name.
    /// </summary>
    public static List<string> GuessQueries(DeviceRecord device, WindowsTarget? target = null)
    {
        // The Catalog caps result sets at 1000 before sorting, and a bare vendor/device ID matches every driver the vendor
        // ever published, so the first page becomes an arbitrary sample. Adding the release word ("25H2", then "24H2"; see
        // WindowsTarget.CatalogWords) keeps the set under the cap; the bare ID stays as a fallback for drivers published
        // only under an older product name.
        var queries = new List<string>();
        var ids = new List<string>();
        foreach (var id in device.HardwareIds.Concat(device.CompatibleIds))
        {
            var upper = id.ToUpperInvariant();
            if (upper.StartsWith("SWD\\") || upper.StartsWith("ROOT\\") || upper.StartsWith("HTREE\\") || upper.StartsWith("PRINTENUM\\")) continue;
            var noRev = Regex.Replace(upper, @"&REV_[0-9A-F]+", "");
            if (!ids.Contains(noRev)) ids.Add(noRev);
            var pair = Regex.Match(noRev, @"^(PCI\\VEN_[0-9A-F]{4}&DEV_[0-9A-F]{4}|USB\\VID_[0-9A-F]{4}&PID_[0-9A-F]{4}|HDAUDIO\\FUNC_[0-9A-F]{2}&VEN_[0-9A-F]{4}&DEV_[0-9A-F]{4}|ACPI\\[A-Z0-9]+$)");
            if (pair.Success && !ids.Contains(pair.Value)) ids.Add(pair.Value);
            if (ids.Count >= 2) break;
        }
        // Every query runs, and pruning keeps the extra ones to a few requests.
        var words = target?.CatalogWords ?? [];
        foreach (var id in ids)
        {
            foreach (var word in words) Add(id + " " + word);
            Add(id);
        }
        // Last ID guess, the full first hardware ID with its revision. The Catalog lists revisions separately and most
        // devices are found without it, but for a common chip the broader strings are cut at 1000 results before sorting:
        // 'USB\VID_0BDA&PID_8153' (with or without 24H2) showed eight entries for other revisions and no match, while
        // 'USB\VID_0BDA&PID_8153&REV_3111' put the right driver first.
        if (device.HardwareIds.FirstOrDefault(id => id.Contains("&REV_", StringComparison.OrdinalIgnoreCase)) is { } withRevision)
            Add(withRevision.ToUpperInvariant());
        // "Intel(R)" is fine; "Intel®" makes the Catalog return an empty page.
        var name = Regex.Replace(device.Name.Replace("®", "(R)").Replace("™", "(TM)"), @"[^ -~]", "");
        if (name.Trim().Length > 0) Add(name);
        return queries;

        void Add(string q)
        {
            // Braced GUIDs return an empty page rather than "no results"; the Catalog wants them as bare words.
            q = Regex.Replace(q, @"\{([0-9A-F-]{36})\}", "$1").Trim();
            if (q.Length > 0 && !queries.Contains(q, StringComparer.OrdinalIgnoreCase)) queries.Add(q);
        }
    }

    private static Version ParseVersion(string value) => Version.TryParse(value, out var v) ? v : new Version(0, 0);
}
