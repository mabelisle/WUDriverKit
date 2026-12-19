using System.Windows;
using WUDriverKit.Catalog;
using WUDriverKit.Library;

namespace WUDriverKit.App;

public partial class QueryDialog : Window
{
    public QueryDialog(DeviceView row, WindowsTarget target)
    {
        InitializeComponent();
        var q = row.CatalogQuery;
        DeviceText.Text = $"{row.Name}   ({row.Device.HardwareIds.FirstOrDefault() ?? row.Device.InstanceId})";
        QueryBox.Text = q is { EditedByUser: true } ? q.Query : "";
        GuessText.Text = "Suggested MS Catalog searches include " + string.Join("  |  ", CatalogCheckService.GuessQueries(row.Device, target).Take(4));
        OutcomeText.Text = q is null ? "Not searched yet."
            : q.LastError.Length > 0 ? $"Last search failed: {q.LastError}"
            : q.Match is { } m ? $"Last search ({q.LastSearchedUtc?.ToLocalTime():yyyy-MM-dd HH:mm}) with '{q.Query}': {q.ResultCount} rows, {q.DetailsRead} details read, {q.DetailsMatched} listed this device; newest {m.Version} ({m.Date:yyyy-MM-dd}){(q.Capped ? " — result list capped at 1000, a newer entry may exist" : "")}"
            : $"Last search ({q.LastSearchedUtc?.ToLocalTime():yyyy-MM-dd HH:mm}) with '{q.Query}': {q.ResultCount} rows" +
              (q.NewerReleaseRows > 0 ? $" ({q.NewerReleaseRows} left out as for a Windows release newer than {target.Release} only)" : "") +
              $", {q.DetailsRead} details read, none listed this device." + (DeviceViewBuilder.CappedWithoutMatch(row.Device, q) is { } hint ? $" Not a \"no\": {hint}." : "");
        PreferNewestBox.IsChecked = q?.PreferNewest == true;
        IgnoreReleaseBox.IsChecked = q?.IgnoreRelease == true;
        IgnoreReleaseText.Text = $"Ignore the Windows release: also keep entries tagged only for releases newer than {target.Release} (\"22H2 and later\", \"24H2 and later\")";
        // Measured 2026-10-08: the I225-IT's 2.1.5.x builds list the device for build 22000 and up only; the gateway runs 20348.
        IgnoreReleaseNote.Text = $"Such a build often lists its devices only for that release's build number, and then cannot install on {target.Description} (build {target.Build}).";
        AlternateText.Text = q?.Alternate is { } alt
            ? $"Both kinds were found: {Kind(q.Match!)} {q.Match!.Version} ({q.Match.Date:yyyy-MM-dd}) via {q.Match.MatchedHardwareId}, and {Kind(alt)} {alt.Version} ({alt.Date:yyyy-MM-dd}) via {alt.MatchedHardwareId}."
            : q?.Match is { } only ? $"Only one kind was found: {Kind(only)} {only.Version} via {only.MatchedHardwareId}." : "";
        QueryBox.Focus();
        QueryBox.SelectAll();
    }

    private static string Kind(CatalogMatch m) => m.IsHardwareIdMatch ? "the model-specific build" : "the generic build";

    public bool PreferNewest => PreferNewestBox.IsChecked == true;
    public bool IgnoreRelease => IgnoreReleaseBox.IsChecked == true;
    public string Query => QueryBox.Text.Trim();
    public bool SearchNow { get; private set; }

    private void Save_Click(object sender, RoutedEventArgs e) => DialogResult = true;

    private void SearchNow_Click(object sender, RoutedEventArgs e)
    {
        SearchNow = true;
        DialogResult = true;
    }
}
