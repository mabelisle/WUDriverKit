using System.ComponentModel;
using System.Runtime.CompilerServices;
using WUDriverKit.Library;
using WUDriverKit.Packages;

namespace WUDriverKit.App;

/// <summary>A <see cref="DeviceView"/> with the strings the grid shows and a checkbox.</summary>
public sealed class DeviceRowViewModel(DeviceView view) : INotifyPropertyChanged
{
    private bool _isChecked;

    public DeviceView View { get; } = view;

    public event PropertyChangedEventHandler? PropertyChanged;

    public bool IsChecked
    {
        get => _isChecked;
        set { if (_isChecked != value) { _isChecked = value; Notify(); } }
    }

    public string Name => View.IsExtension ? View.Name + "  · extension" : View.Name;
    public string NameColor => View.IsExtension ? "#666666" : "#000000";
    public string Class => View.Class;
    public string Installed => View.ComesWithWindows
        ? (View.Device.DriverInf.Length > 0 ? Cell(View.Installed) + " · Windows" : "none needed")
        : Cell(View.Installed);
    /// <summary>Version only, unless this line was decided by date; then the date is shown too.</summary>
    private string Cell(VersionInfo? v) => View.DecidedByDate ? ShowLong(v) : Show(v);
    public string InstalledTip => Tip(View.Installed) + (View.ComesWithWindows ? "  (driver that ships with Windows)" : "")
        + (!View.IsExtension && View.Installed is not null && View.Device.DriverInstalledUtc is { } on ? $"  ·  installed {on.ToLocalTime():yyyy-MM-dd HH:mm}" : "");
    public string LibraryTip => Tip(View.Library);
    public string WindowsUpdateTip => Tip(View.WindowsUpdate);
    public string CatalogTip => Tip(View.Catalog) + (View.CatalogQuery is { Capped: true } ? "  (result list capped at 1000)" : "");
    private static string Tip(VersionInfo? v) => v is null ? "" : $"{v.Version}  {(LibraryTidy.RealDate(v.Date) is { } d ? d.ToString("yyyy-MM-dd") : "")}  {v.Title}".Trim();
    public string InstalledWeight => Weight("Installed");
    public string LibraryWeight => Weight("Library");
    public string WindowsUpdateWeight => Weight("WindowsUpdate");
    public string CatalogWeight => Weight("Catalog");
    private string Weight(string source) => View.NewestSources.Contains(source) ? "Bold" : "Normal";
    public string Library => Cell(View.Library);
    public string SavedFrom => View.HeldSource switch
    {
        "Laptop" or "DriverStore" => "Laptop",
        "WindowsUpdate" => "Windows Update",
        "Catalog" => "MS Catalog",
        "Folder" => "Folder (imported)",
        "" => "",
        var other => other,
    };
    public string WindowsUpdate => Cell(View.WindowsUpdate) + (View.WindowsUpdate?.Optional == true ? " (optional)" : "");
    /// <summary>A pencil marks a search string the user typed; "?" a capped result list; "!" a failed search.</summary>
    public string Catalog => (View.CatalogQuery is { EditedByUser: true } ? "\u270E " : "")
        + (View.CatalogQuery is { LastError.Length: > 0 } && View.Catalog is null ? "! search failed" : Cell(View.Catalog))
        + (View.CatalogQuery is { Capped: true } && View.Catalog is not null ? " ?" : "");
    public string Status => View.Status switch
    {
        DeviceStatus.NewerOnWindowsUpdate => "newer on Windows Update",
        DeviceStatus.NewerOnCatalog => "newer on MS Catalog",
        DeviceStatus.NewerInLibrary => "newer in library",
        DeviceStatus.NotInLibrary => "not in library",
        DeviceStatus.UpToDate => "up to date",
        DeviceStatus.ComesWithWindows => "comes with Windows",
        DeviceStatus.NoDriver => "no driver",
        DeviceStatus.CheckFailed => "check failed",
        _ => "",
    };
    public string StatusColor => View.Status switch
    {
        DeviceStatus.NewerOnWindowsUpdate or DeviceStatus.NewerOnCatalog => "#256B1F",
        DeviceStatus.NewerInLibrary => "#0B5CAD",
        DeviceStatus.NotInLibrary or DeviceStatus.NoDriver or DeviceStatus.CheckFailed => "#9A4A00",
        DeviceStatus.ComesWithWindows => "#888888",
        _ => "#444444",
    };
    public string StatusDetail => View.StatusDetail;

    public bool NeedsAttention => View.Status is DeviceStatus.NewerOnWindowsUpdate or DeviceStatus.NewerOnCatalog
        or DeviceStatus.NewerInLibrary or DeviceStatus.NotInLibrary or DeviceStatus.NoDriver or DeviceStatus.CheckFailed;
    public bool IsFirmware => View.Class.Equals("Firmware", StringComparison.OrdinalIgnoreCase) || View.Held?.IsFirmware == true;

    public bool Matches(string search) =>
        search.Length == 0
        || View.Name.Contains(search, StringComparison.OrdinalIgnoreCase)
        || View.Class.Contains(search, StringComparison.OrdinalIgnoreCase)
        || View.Device.HardwareIds.Any(id => id.Contains(search, StringComparison.OrdinalIgnoreCase))
        || (View.Held?.Folder.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false)
        || Installed.Contains(search, StringComparison.OrdinalIgnoreCase);

    /// <summary>Cells show the version only; the date is on the tooltip and in the detail pane (it made every column twice as wide).</summary>
    public static string Show(VersionInfo? v) =>
        v is null ? "" : v.Version.Length == 0 ? (LibraryTidy.RealDate(v.Date) is { } d0 ? d0.ToString("yyyy-MM-dd") : v.Title) : v.Version;

    public static string ShowLong(VersionInfo? v) =>
        v is null ? "" : v.Version.Length == 0 ? (LibraryTidy.RealDate(v.Date) is { } d0 ? d0.ToString("yyyy-MM-dd") : v.Title)
        : LibraryTidy.RealDate(v.Date) is { } d ? $"{v.Version}  ({d:yyyy-MM-dd})" : $"{v.Version}  (no date)";

    private void Notify([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
