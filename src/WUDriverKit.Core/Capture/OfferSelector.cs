using System.Text.RegularExpressions;
using WUDriverKit.Library;
using WUDriverKit.Packages;
using WUDriverKit.Platform;

namespace WUDriverKit.Capture;

public sealed record OfferChoice(DriverOffer Offer, List<DriverOffer> Superseded);

/// <summary>Windows Update lists several versions for one device; keep only the newest per hardware ID and class.</summary>
public static partial class OfferSelector
{
    public static List<OfferChoice> SelectNewest(IEnumerable<DriverOffer> offers) =>
        offers
            // Extensions of one device share its hardware ID, class and often the driver model too: Windows tells them
            // apart by the ExtensionId inside the INF, which an offer does not state. Eight "Intel(R) UHD Graphics"
            // extension offers were eight extensions, all wanted; so an extension offer never beats another one.
            .GroupBy(o => (o.DriverHardwareId.ToUpperInvariant(), o.DriverClass.ToUpperInvariant(),
                           o.DriverClass.Equals("Extension", StringComparison.OrdinalIgnoreCase) ? o.UpdateId.ToUpperInvariant() : ""))
            .Select(group =>
            {
                // Date first, as Windows ranks drivers; the version only breaks ties (vendors renumber), a placeholder date is
                // no date (LibraryTidy.CompareAge). The best is picked pairwise, then the rest keep their order behind it.
                var best = LibraryTidy.Newest(group.OrderByDescending(o => o.RevisionNumber), o => VersionOf(o.Title).ToString(), o => o.DriverVerDate);
                var ranked = group.OrderByDescending(o => ReferenceEquals(o, best)).ToList();
                return new OfferChoice(ranked[0], ranked.Skip(1).ToList());
            })
            .OrderBy(c => c.Offer.DriverClass).ThenBy(c => c.Offer.Title)
            .ToList();

    /// <summary>
    /// What this machine already has for the offer's target, as "version (date)", or null when nothing comparable is installed.
    /// Windows Update's optional list is not filtered against installed drivers, so it keeps offering older versions.
    /// </summary>
    public static (string Version, DateTime? Date)? InstalledCounterpart(DriverOffer offer,
        IReadOnlyList<DeviceRecord> devices, IReadOnlyList<StorePackage> storePackages)
    {
        if (offer.DriverClass.Equals("Extension", StringComparison.OrdinalIgnoreCase))
        {
            // An extension is not a device's main driver; its installed counterpart is in the store. A device can have
            // several extensions and the offer names neither its INF nor its ExtensionId, so only an equal version
            // identifies the counterpart; otherwise there is none to compare with and the offer counts as new. A lone
            // installed extension is no exception: an older offer can be a different extension under the same file name.
            var extension = storePackages
                .Where(p => p.Inf.Class.Equals("Extension", StringComparison.OrdinalIgnoreCase) && p.Inf.Supports(offer.DriverHardwareId))
                .FirstOrDefault(p => Parse(p.Inf.Version) == VersionOf(offer.Title) && VersionOf(offer.Title) != new Version(0, 0));
            return extension is null ? null : (extension.Inf.Version, extension.Inf.Date);
        }
        var device = devices
            .Where(d => d.DriverVersion.Length > 0 && (d.HardwareIds.Contains(offer.DriverHardwareId, StringComparer.OrdinalIgnoreCase) || d.CompatibleIds.Contains(offer.DriverHardwareId, StringComparer.OrdinalIgnoreCase)))
            .ToList();
        var newest = LibraryTidy.Newest(device, d => d.DriverVersion, d => d.DriverDate);
        return newest is null ? null : (newest.DriverVersion, newest.DriverDate);
    }

    /// <summary>Date first, as Windows ranks drivers; the version breaks ties.</summary>
    public static bool IsNewerThan(DriverOffer offer, (string Version, DateTime? Date)? installed) =>
        installed is null || CompareToInstalled(offer, installed.Value) > 0;

    /// <summary>Compares an offer with the installed driver by date when both dates are known, then by version.</summary>
    /// <returns>Positive when the offer is newer than the installed driver, zero when it is the same, negative when older.</returns>
    public static int CompareToInstalled(DriverOffer offer, (string Version, DateTime? Date) installed)
    {
        if (offer.DriverVerDate is { } offered && installed.Date is { } current && offered.Date != current.Date)
            return offered.Date.CompareTo(current.Date);
        return VersionOf(offer.Title).CompareTo(Parse(installed.Version));
    }

    private static Version Parse(string value) => Version.TryParse(value, out var v) ? v : new Version(0, 0);

    /// <summary>Windows Update titles end with the driver version: "... Driver Update (32.0.101.7088)", or in the older style "Intel Corporation - Extension - 31.0.101.5081".</summary>
    public static Version VersionOf(string title)
    {
        var match = TitleVersion().Match(title);
        return match.Success && Version.TryParse(match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value, out var version) ? version : new Version(0, 0);
    }

    // The dash style only with a full four-part driver version: "Dell Inc. - Firmware - 1.49.0" states a marketing
    // version that is not the INF's (0.1.49.0), and reading it as one would make the offer look newer than what is held.
    [GeneratedRegex(@"(?:\((\d+(?:\.\d+){1,3})\)|\s-\s(\d+(?:\.\d+){3}))\s*$")]
    private static partial Regex TitleVersion();
}
