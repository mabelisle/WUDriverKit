namespace WUDriverKit.Library;

/// <summary>The Catalog entry a search settled on for a device: the newest x64 driver whose details list one of the device's IDs.</summary>
public sealed record CatalogMatch
{
    public string UpdateId { get; init; } = "";
    public string Title { get; init; } = "";
    public string Products { get; init; } = "";
    public string Provider { get; init; } = "";
    public string Class { get; init; } = "";
    public string Version { get; init; } = "";
    public DateTime? Date { get; init; }
    public long SizeBytes { get; init; }
    public List<string> HardwareIds { get; init; } = [];
    /// <summary>Which of the device's IDs the details page listed.</summary>
    public string MatchedHardwareId { get; init; } = "";
    /// <summary>
    /// True when the listed ID is one of the device's hardware IDs (an OEM-targeted build, e.g. with the SUBSYS); false when it
    /// is only a compatible ID (a generic vendor build). Windows ranks a hardware-ID match above a compatible-ID match whatever
    /// the versions, so the two are kept apart.
    /// </summary>
    public bool IsHardwareIdMatch { get; init; }
}

/// <summary>
/// Per-device Catalog search state, saved as catalog-queries.json in the library. A string the user typed is never
/// overwritten by the tool; a guessed one is regenerated when the device changes.
/// </summary>
public sealed record CatalogQuery
{
    public string InstanceId { get; init; } = "";
    public string DeviceName { get; init; } = "";
    /// <summary>"Driver" or "Extension"; extensions are separate search streams like everywhere else.</summary>
    public string Kind { get; init; } = "Driver";
    public string Query { get; init; } = "";
    public bool EditedByUser { get; init; }
    public DateTime? EditedUtc { get; init; }
    public DateTime? LastSearchedUtc { get; init; }
    /// <summary>Rows the search returned on the pages read (before any filtering).</summary>
    public int ResultCount { get; init; }
    /// <summary>Details pages opened, and how many of them listed one of the device's IDs.</summary>
    public int DetailsRead { get; init; }
    public int DetailsMatched { get; init; }
    /// <summary>Driver rows left out because every release tag they carry is newer than the library's ("24H2 and later" seen from 21H2).</summary>
    public int NewerReleaseRows { get; init; }
    /// <summary>The entry the row shows: the best hardware-ID match, or the best compatible-ID match when there is none
    /// (or when <see cref="PreferNewest"/> asks for the newest regardless).</summary>
    public CatalogMatch? Match { get; init; }
    /// <summary>The best match of the other kind, when it exists and differs from <see cref="Match"/>.</summary>
    public CatalogMatch? Alternate { get; init; }
    /// <summary>User choice: show the newest version even when it is only a generic (compatible-ID) build.</summary>
    public bool PreferNewest { get; init; }
    /// <summary>
    /// User choice (2026-10-08): keep entries tagged only for a Windows release newer than the library's, which the search
    /// otherwise drops (WindowsTarget.Applies). Such a build may not install: the I225-IT's 2.1.5.x lists the device for
    /// build 22000 and up only, and the Edge Gateway 5200 runs 20348.
    /// </summary>
    public bool IgnoreRelease { get; init; }
    /// <summary>The query that produced the match hit the Catalog's 1000-result cap: the set was an arbitrary subset and a newer entry may exist.</summary>
    public bool Capped { get; init; }
    /// <summary>Non-empty when the last search could not be completed; the row then reads "check failed", never "up to date".</summary>
    public string LastError { get; init; } = "";

    public string Key => InstanceId + "|" + Kind;
}
