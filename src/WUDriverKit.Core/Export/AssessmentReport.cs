using System.Net;
using System.Text;
using WUDriverKit.Library;
using WUDriverKit.Packages;

namespace WUDriverKit.Export;

/// <summary>A printable snapshot of the entire saved grid, without copying or re-verifying packages.</summary>
public static class AssessmentReport
{
    /// <summary>Write a new standalone HTML file. Do not replace a previous report or library data.</summary>
    public static void Save(LibraryStore store, string path, CancellationToken cancel = default)
    {
        if (!Path.GetExtension(path).Equals(".html", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose a new .html file for the report.", nameof(path));
        cancel.ThrowIfCancellationRequested();
        var info = store.LoadInfo() ?? throw new InvalidOperationException($"No library at {store.Root}.");
        var scan = store.LoadLastScan();
        var check = store.LoadLastCheck();
        var rows = DeviceViewBuilder.Build(store.LoadDevices(), store.LoadPackages(), scan, check,
            store.LoadCatalogQueries(), store.LoadSuperseded());
        var html = new StringBuilder("""
            <!doctype html><html lang="en"><meta charset="utf-8"><title>WUDriverKit · Driver assessment</title>
            <style>
            body{font:15px/1.45 'Segoe UI',sans-serif;color:#182f42;margin:3%}h1{margin:0}
            table{width:100%;border-collapse:collapse;font-size:14px}th,td{text-align:left;padding:.55em;vertical-align:top;
            border-bottom:1px solid #c7d4df;overflow-wrap:anywhere}th{background:#eaf2fb}small{display:block;color:#486076}
            strong{color:#92400e}tr{break-inside:avoid}@media print{@page{size:landscape}table{font-size:10pt}}
            </style><body><b>WUDriverKit · Driver assessment</b>
            """);
        html.Append($"<h1>{E(info.Manufacturer)} {E(info.Model)}</h1><p>{E(info.Target.Description)} · Build {E(info.WindowsBuild)}</p>");
        html.Append($"<p>Last scan: {When(scan?.ScannedUtc)} · Last online library check: {When(check?.CheckedUtc)}</p>");
        if (scan?.SearchError is { Length: > 0 } error)
            html.Append($"<p><strong>Windows Update at scan: {E(error)}</strong></p>");
        static bool Review(DeviceView row) => row.NeedsAttention || (!row.IsExtension && row.Device.HasProblem)
            || row.CatalogQuery is { LastError.Length: > 0 } or { Capped: true };
        html.Append($"<h2>Devices: {rows.Count(r => !r.IsExtension)} · Extensions: {rows.Count(r => r.IsExtension)} · Rows to review: {rows.Count(Review)}</h2>");
        html.Append("<p>Saved results only. Checks can be partial or out of date. A dash means no saved version, not proof that no update exists. Packages have not been reverified.</p>");
        html.Append("<table><thead><tr><th>Device</th><th>Installed</th><th>Library</th><th>Windows Update</th><th>MS Catalog</th><th>Assessment</th></tr></thead><tbody>");
        foreach (var row in rows.OrderByDescending(Review).ThenBy(r => r.Status).ThenBy(r => r.Name))
        {
            cancel.ThrowIfCancellationRequested();
            html.Append($"<tr><td>{E(row.Name)}<small>{E(row.Class)} · {E(row.Kind)}</small></td>");
            html.Append($"<td>{VersionCell(row.Installed)}</td><td>{VersionCell(row.Library)}<small>{E(row.HeldSource)}</small></td>");
            html.Append($"<td>{VersionCell(row.WindowsUpdate)}</td><td>{VersionCell(row.Catalog)}");
            if (row.CatalogQuery is { } query)
            {
                if (query.LastError.Length > 0) html.Append($"<small><strong>{E(query.LastError)}</strong></small>");
                if (query.Capped) html.Append("<small><strong>Results capped</strong></small>");
                if (query.LastSearchedUtc is { } date) html.Append($"<small>Searched {When(date)}</small>");
            }
            var label = row.Status == DeviceStatus.UpToDate ? "no newer version recorded" : row.StatusLabel;
            html.Append($"</td><td><b>{E(label)}</b><small>{E(row.StatusDetail)}</small>");
            if (!row.IsExtension && row.Device.HasProblem && row.Status != DeviceStatus.NoDriver)
                html.Append($"<strong>Windows problem code {row.Device.ProblemCode}</strong>");
            html.Append("</td></tr>");
        }
        html.Append("</tbody></table></body></html>");
        cancel.ThrowIfCancellationRequested();
        var temporary = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, Path.GetRandomFileName());
        var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (output)
            using (var writer = new StreamWriter(output)) writer.Write(html.ToString());
            cancel.ThrowIfCancellationRequested();
            File.Move(temporary, path);
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }

    private static string E(string value) => WebUtility.HtmlEncode(value);
    private static string When(DateTime? utc) => utc?.ToString("yyyy-MM-dd HH:mm 'UTC'") ?? "not recorded";
    private static string VersionCell(VersionInfo? v) => v is null ? "—" : E(v.Version) +
        (LibraryTidy.RealDate(v.Date) is { } date ? $"<small>{date:yyyy-MM-dd}</small>" : "");
}
