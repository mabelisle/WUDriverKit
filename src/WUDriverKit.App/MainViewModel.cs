using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Data;
using WUDriverKit.Capture;
using WUDriverKit.Library;
using WUDriverKit.Packages;
using WUDriverKit.Platform;
using WUDriverKit.WindowsUpdate;

namespace WUDriverKit.App;

public enum RowFilter { All, NeedsAttention, NewerAvailable, NotInLibrary, InLibrary, VendorDrivers, ComesWithWindows, Firmware, Extensions }

public sealed partial class MainViewModel : INotifyPropertyChanged
{
    private LibraryStore? _store;
    private LibraryInfo? _info;
    private readonly LibraryInfo _thisPc = new MachineInfo().Detect();
    private RowFilter _filter = RowFilter.All;
    private string _search = "";
    private DeviceRowViewModel? _selected;
    private string _busyMessage = "";
    private bool _isBusy;

    public event PropertyChangedEventHandler? PropertyChanged;

    public MainViewModel()
    {
        Rows = [];
        RowsView = CollectionViewSource.GetDefaultView(Rows);
        RowsView.Filter = o => o is DeviceRowViewModel r && Passes(r);
        Log.InfoSink = line => System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => { LogLines.Add(line); LogChanged?.Invoke(); });
        OpenLibraryCommand = new RelayCommand(OpenLibrary, () => !IsBusy);
        NewLibraryCommand = new RelayCommand(NewLibrary, () => !IsBusy);
        RescanCommand = new RelayCommand(Rescan, () => !IsBusy && _store is not null && (IsThisPc || CanAdoptThisPc));
        OpenFolderCommand = new RelayCommand(() => { if (_store is not null) OpenInExplorer(_store.Root); }, () => _store is not null);
        OpenPackageFolderCommand = new RelayCommand(() =>
        {
            if (Selected?.View.Held is { } p && _store is not null)
                OpenInExplorer(_store.PathOf(Path.Combine(p.IsFirmware ? "Firmware" : "Drivers", p.Folder)));
        }, () => Selected?.View.Held is not null);
        CopyHardwareIdsCommand = new RelayCommand(() =>
        {
            if (Selected is { } s) System.Windows.Clipboard.SetText(string.Join(Environment.NewLine, s.View.Device.HardwareIds.Concat(s.View.Device.CompatibleIds)));
        }, () => Selected is not null);
        CheckAllVisibleCommand = new RelayCommand(p => { foreach (var r in RowsView.Cast<DeviceRowViewModel>()) r.IsChecked = p is true; });
        InitActions();
    }

    public ObservableCollection<DeviceRowViewModel> Rows { get; }
    public ICollectionView RowsView { get; }
    public ObservableCollection<string> LogLines { get; } = [];
    public event Action? LogChanged;

    public RelayCommand OpenLibraryCommand { get; }
    public RelayCommand NewLibraryCommand { get; }
    public RelayCommand RescanCommand { get; }
    public RelayCommand OpenFolderCommand { get; }
    public RelayCommand OpenPackageFolderCommand { get; }
    public RelayCommand CopyHardwareIdsCommand { get; }
    public RelayCommand CheckAllVisibleCommand { get; }

    public Func<string, string?>? PickFolder { get; set; }
    /// <summary>Called with the library path whenever one is opened, so the app can reopen it next time.</summary>
    public Action<string>? Remember { get; set; }

    public bool HasLibrary => _store is not null;
    public bool ShowStartPanel => !HasLibrary;
    public string WindowTitle => _info is null ? "WUDriverKit" : $"{_info.Manufacturer} {_info.Model} — WUDriverKit";
    public string Headline => _info is null ? "No library open" : $"{_info.Manufacturer} {_info.Model} — {_info.Target.Description}";
    public string Subline
    {
        get
        {
            if (_store is null || _info is null) return "File > Open library, or New library from this PC.";
            var scan = _store.LoadLastScan();
            var packages = Rows.Select(r => r.View.Held).OfType<PackageRecord>().DistinctBy(p => p.Folder).Count();
            var last = scan is null ? "never scanned" : $"last scan {scan.ScannedUtc.ToLocalTime():yyyy-MM-dd HH:mm}" + (scan.SearchError is null ? "" : " (Windows Update not reached)");
            return $"{_store.Root}  ·  {packages} packages  ·  {last}";
        }
    }

    public bool IsThisPc => _info is not null && _info.IsSameMachine(_thisPc);
    /// <summary>
    /// This PC is the library's model under another computer name: a second laptop of the same type. A rescan makes the
    /// library follow it (ScanService records the name), which is what turns the laptop-only actions on here.
    /// </summary>
    public bool CanAdoptThisPc => _info is { Model.Length: > 0 } && !IsThisPc && _info.IsSameModel(_thisPc);
    public bool ShowOtherPcBanner => _store is not null && (!IsThisPc || !_info!.MachineNameKnown);
    public string OtherPcBanner
    {
        get
        {
            if (_info is null || _store is null) return "";
            var scan = _store.LoadLastScan();
            var when = scan is null ? "its last scan" : $"its last scan on {scan.ScannedUtc.ToLocalTime():yyyy-MM-dd}";
            if (!_info.MachineNameKnown)
                return $"This library was scanned by an older version that did not record the laptop's computer name. This PC is a {_thisPc.Manufacturer} {_thisPc.Model} ({_thisPc.MachineName}), " +
                       "the same model, so it is treated as the laptop: if it is, run File > Rescan this PC once to record the name; if it is not, do not use the laptop-only actions here.";
            if (CanAdoptThisPc)
                return $"Library for {_info.Manufacturer} {_info.Model}, scanned on {_info.MachineName}. This PC ({_thisPc.MachineName}) is the same model. " +
                       $"Installed versions are from {when} on {_info.MachineName}; to save from this PC or install on it, choose Use this PC, which rescans it.";
            return $"Library for {_info.Manufacturer} {_info.Model} ({_info.MachineName}). This PC is {_thisPc.Manufacturer} {_thisPc.Model} ({_thisPc.MachineName}). " +
                   $"Installed versions are from {when}; rescan, save from laptop and install are unavailable here.";
        }
    }
    public string InstalledHeader
    {
        get
        {
            var scan = _store?.LoadLastScan();
            return scan is null || IsThisPc ? "Installed" : $"Installed ({scan.ScannedUtc.ToLocalTime():yyyy-MM-dd})";
        }
    }

    public RowFilter Filter
    {
        get => _filter;
        set { _filter = value; Notify(); RowsView.Refresh(); Notify(nameof(Footer)); }
    }

    public string Search
    {
        get => _search;
        set { _search = value; Notify(); RowsView.Refresh(); Notify(nameof(Footer)); }
    }

    public DeviceRowViewModel? Selected
    {
        get => _selected;
        set { _selected = value; Notify(); Notify(nameof(Detail)); }
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set { _isBusy = value; Notify(); }
    }

    public string BusyMessage
    {
        get => _busyMessage;
        private set { _busyMessage = value; Notify(); }
    }

    public int Count(RowFilter f) => Rows.Count(r => Passes(r, f, ""));
    public string ChipAll => $"All ({Count(RowFilter.All)})";
    public string ChipAttention => $"Needs attention ({Count(RowFilter.NeedsAttention)})";
    public string ChipNewer => $"Newer available ({Count(RowFilter.NewerAvailable)})";
    public string ChipNotInLibrary => $"Not in library ({Count(RowFilter.NotInLibrary)})";
    public string ChipInLibrary => $"In library ({Count(RowFilter.InLibrary)})";
    public string ChipVendor => $"Vendor drivers ({Count(RowFilter.VendorDrivers)})";
    public string ChipWindows => $"Comes with Windows ({Count(RowFilter.ComesWithWindows)})";
    public string ChipFirmware => $"Firmware ({Count(RowFilter.Firmware)})";
    public string ChipExtensions => $"Extensions ({Count(RowFilter.Extensions)})";

    public string Detail
    {
        get
        {
            if (Selected is not { } s) return "";
            var v = s.View;
            var d = v.Device;
            var lines = new List<string>();
            if (v.IsExtension)
            {
                // Same device, second driver stream: name the extension INF and the ID it applies through, not the base driver's match.
                var inf = v.Installed?.Title.Length > 0 ? v.Installed.Title : v.Library?.Title.EndsWith(".inf", StringComparison.OrdinalIgnoreCase) == true ? v.Library.Title : v.Held?.InfFiles.FirstOrDefault() ?? "";
                var others = Rows.Count(r => r.View.IsExtension && r.View.Device.InstanceId == d.InstanceId) - 1;
                var via = v.Held?.SupportedHardwareIds.FirstOrDefault(id => d.HardwareIds.Concat(d.CompatibleIds).Contains(id, StringComparer.OrdinalIgnoreCase))
                          ?? v.Held?.MatchedHardwareId ?? "";
                lines.Add($"Extension for {d.Name}  ·  extension INF {(inf.Length > 0 ? inf : "(unknown)")}{(via.Length > 0 ? $"  ·  applies through {via}" : "")}");
                lines.Add($"{d.InstanceId}   (an extension only adds settings on top of the base driver, which has its own row" +
                          (others > 0 ? $"; this device has {others} other extension(s), each in force at the same time and each with its own row)" : ")"));
                if (inf.Length == 0)
                    lines.Add("Windows Update publishes this extension but does not say which INF it is; once downloaded it joins the row of the INF it contains.");
            }
            else
            {
                lines.Add(v.Name);
                // "matched on" alone read as a Catalog match; it is the hardware ID Windows picked the installed driver by.
                lines.Add($"{d.InstanceId}" + (d.MatchingDeviceId.Length > 0 ? $"   installed driver matched on {d.MatchingDeviceId}" : ""));
            }
            lines.Add("");
            if (v.ComesWithWindows)
                lines.Add($"Installed        {DeviceRowViewModel.ShowLong(v.Installed)}  ·  {d.DriverInf}  ·  {d.DriverProvider}  ·  comes with Windows");
            else if (v.Installed is { } i)
                lines.Add($"Installed        {DeviceRowViewModel.ShowLong(i)}  ·  {i.Inf}  ·  {i.Provider}");
            else if (!v.IsExtension)
                lines.Add(d.HasProblem ? $"Installed        nothing (problem code {d.ProblemCode})" : "Installed        nothing");
            // Windows keeps one install time per device; an extension is applied as part of that same device install.
            if (!v.IsExtension && v.Installed is not null && d.DriverInstalledUtc is { } installedOn)
                lines.Add($"                 installed on this device {installedOn.ToLocalTime():yyyy-MM-dd HH:mm}");
            if (v.Held is { } p)
            {
                var size = FolderSize(p);
                var package = $"{(p.IsFirmware ? "Firmware" : "Drivers")}\\{p.Folder}  ·  {size}  ·  saved from {s.SavedFrom} on {p.AddedUtc.ToLocalTime():yyyy-MM-dd}" +
                              (p.OfferTitle.Length > 0 ? $"  ·  \"{p.OfferTitle}\"" : "");
                // Name the INF that serves this row when the package has several: Intel Display Audio is served by the
                // graphics package's DisplayAudio\10.27\IntcDAud.inf, and the folder name alone read as the graphics driver.
                if (v.HeldInf is { } inf && p.Infs.Count > 1)
                {
                    lines.Add($"Local library    {DeviceRowViewModel.ShowLong(v.Library)}  ·  {_store!.InfPathIn(p, inf)}, one of the {p.Infs.Count} INFs in this package:");
                    lines.Add($"                 {package}");
                }
                else
                    lines.Add($"Local library    {package}");
            }
            else
                lines.Add("Local library    nothing");
            if (v.WindowsUpdate is { } w)
                lines.Add($"Windows Update   {DeviceRowViewModel.ShowLong(w)}  ·  \"{w.Title}\"" + (w.SizeBytes > 0 ? $"  ·  {Cli.Format(w.SizeBytes)}" : "") +
                          (w.Optional ? "  ·  optional" : "") + (w.SeenUtc is { } seen ? $"  ·  checked {seen.ToLocalTime():yyyy-MM-dd}" : ""));
            else
                lines.Add("Windows Update   nothing published (or not checked yet)");
            if (v.CatalogQuery is { } q)
            {
                var how = q.EditedByUser ? $"search string typed by you on {q.EditedUtc?.ToLocalTime():yyyy-MM-dd}: '{q.Query}'" : $"guessed search string '{q.Query}'";
                var when = q.LastSearchedUtc is { } t ? $"checked {t.ToLocalTime():yyyy-MM-dd}" : "not searched yet";
                lines.Add(v.Catalog is { } c
                    ? $"MS Catalog       {DeviceRowViewModel.ShowLong(c)}  ·  \"{c.Title}\"" + (c.SizeBytes > 0 ? $"  ·  {Cli.Format(c.SizeBytes)}" : "") + $"  ·  {when}" + (q.Capped ? "  ·  result list capped at 1000, a newer entry may exist" : "")
                    : q.LastError.Length > 0 ? $"MS Catalog       search failed: {q.LastError}"
                    : q.Match is { } elsewhere ? $"MS Catalog       the entry found ({elsewhere.Version}) belongs to another extension row of this device  ·  {when}"
                    : $"MS Catalog       nothing listed for this device's IDs  ·  {when} ({q.ResultCount} rows" +
                      (q.NewerReleaseRows > 0 ? $", {q.NewerReleaseRows} left out as for a newer Windows release only" : "") + $", {q.DetailsRead} details read)");
                if (v.Catalog is not null && q.Match is { } cm)
                    lines.Add($"                 {(cm.IsHardwareIdMatch ? "model-specific build (lists this exact hardware ID)" : "generic build (lists a compatible ID only)")}" +
                              (q.Alternate is { } alt ? $"  ·  also found: {(alt.IsHardwareIdMatch ? "model-specific" : "generic")} {alt.Version} ({alt.Date:yyyy-MM-dd}) via {alt.MatchedHardwareId}{(alt.IsHardwareIdMatch ? "; Windows would install that one first" : "; Edit MS Catalog search to prefer the newest")}" : ""));
                lines.Add($"                 {how}{(q.IgnoreRelease ? "  ·  Windows release ignored (entries for newer releases kept)" : "")}  ·  right-click > Edit MS Catalog search to change it");
            }
            else
                lines.Add("MS Catalog       not searched yet  ·  Check > MS Catalog, or right-click > Search MS Catalog for this device");
            if (v.StatusDetail.Length > 0) { lines.Add(""); lines.Add("Status           " + v.StatusDetail); }
            lines.Add("");
            lines.Add("Hardware IDs     " + string.Join("   ", d.HardwareIds));
            if (d.CompatibleIds.Count > 0) lines.Add("Compatible IDs   " + string.Join("   ", d.CompatibleIds));
            return string.Join(Environment.NewLine, lines);
        }
    }

    public string Footer
    {
        get
        {
            // The buttons act on the checked rows that are visible; say so when the filter hides some.
            var all = Rows.Count(r => r.IsChecked);
            var visible = RowsView.Cast<DeviceRowViewModel>().Count(r => r.IsChecked);
            return all == 0 ? "" : all == visible ? $"{all} checked" : $"{visible} checked ({all - visible} more hidden by the filter are left alone)";
        }
    }

    public void OpenLibrary()
    {
        var folder = PickFolder?.Invoke("Select the library folder");
        if (folder is null) return;
        var store = new LibraryStore(folder);
        if (!store.Exists)
        {
            // Picking the folder that holds the libraries is an easy mistake; accept it when there is exactly one inside.
            var inside = Directory.GetDirectories(folder).Where(d => new LibraryStore(d).Exists).ToList();
            if (inside.Count == 1) store = new LibraryStore(inside[0]);
            else
            {
                System.Windows.MessageBox.Show($"No library.json in\n{folder}\n\nPick a library folder (it holds library.json and devices.json), or create one with File > New library from this PC.",
                    "Not a library folder", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
                return;
            }
        }
        Load(store);
    }

    public void NewLibrary()
    {
        var folder = PickFolder?.Invoke($"Select where to keep libraries (a '{LibraryStore.FolderNameFor(_thisPc)}' folder is created inside)");
        if (folder is null) return;
        var target = Path.Combine(folder, LibraryStore.FolderNameFor(_thisPc));
        RunScan(target);
    }

    private void Rescan()
    {
        if (CanAdoptThisPc && System.Windows.MessageBox.Show(
                $"This library was scanned on {_info!.MachineName}. This PC ({_thisPc.MachineName}) is the same model.\n\n" +
                $"Rescanning replaces the saved devices and installed versions with this PC's, and the library then follows {_thisPc.MachineName}. " +
                "The packages in the library are not touched.\n\nUse this PC and rescan now?",
                "Use this PC for the library", System.Windows.MessageBoxButton.OKCancel, System.Windows.MessageBoxImage.Question) != System.Windows.MessageBoxResult.OK)
            return;
        RunScan(_store!.Root);
    }

    private async void RunScan(string libraryPath)
    {
        var previous = _store is not null && _store.Root.Equals(Path.GetFullPath(libraryPath), StringComparison.OrdinalIgnoreCase) ? _store.LoadDevices() : null;
        await RunAsync("Scanning this PC", report => Task.Run(() =>
        {
            var outcome = new ScanService(new MachineInfo(), new PnpInventory(), new WuaClient(), new DriverStore()).Run(libraryPath, ".", report.Status);
            report.Status(outcome.WindowsUpdateError is null
                ? $"Scan finished: {outcome.Devices.Count} devices, {outcome.Scan.Offers.Count} driver update(s) offered by Windows Update."
                : $"Scan finished: {outcome.Devices.Count} devices. {outcome.WindowsUpdateError}");
            if (previous is not null)
                foreach (var line in ScanDiff.Describe(previous, outcome.Devices)) report.Status(line);
            return outcome;
        }), outcome =>
        {
            Load(outcome.Store);
            if (outcome.WindowsUpdateError is { } error)
                System.Windows.MessageBox.Show($"{error}\n\nThe {outcome.Devices.Count} devices and their hardware IDs were saved, so the library is usable: " +
                    "copy it to an online PC and use Check > Windows Update there, or scan again once this PC is connected.",
                    "Scanned without Windows Update", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
        });
    }

    public void Load(LibraryStore store) => Show(store, Read(store, _ => { }));

    /// <summary>Opens a library with the reading done off the UI thread, saying what it is doing (the startup window shows it).</summary>
    public async Task LoadAsync(LibraryStore store, Action<string> status)
    {
        var read = await Task.Run(() => Read(store, status));
        status("Filling the device list...");
        Show(store, read);
    }

    /// <summary>The slow, UI-free half of opening a library. Everything that can throw (unreadable JSON) happens here, before any field changes: no half-opened library.</summary>
    private static (LibraryInfo? Info, List<DeviceView> Views) Read(LibraryStore store, Action<string> status)
    {
        var name = Path.GetFileName(store.Root);
        status($"Opening {name}: reading the packages...");
        // Fills in metadata older package.json files lack (fingerprint, per-INF hardware IDs); a one-time cost per package.
        LibraryTidy.Refresh(store);
        var info = store.LoadInfo();
        status($"Opening {name}: comparing devices, library, Windows Update and MS Catalog...");
        var views = DeviceViewBuilder.Build(store).OrderBy(v => v.Status).ThenBy(v => v.Class).ThenBy(v => v.Device.Name).ThenBy(v => v.Kind).ToList();
        return (info, views);
    }

    private void Show(LibraryStore store, (LibraryInfo? Info, List<DeviceView> Views) read)
    {
        var (info, views) = read;
        static string KeyOf(DeviceView v) => v.Device.InstanceId + "|" + v.Kind + "|" + v.ExtensionKey;
        var sameLibrary = _store is not null && _store.Root.Equals(store.Root, StringComparison.OrdinalIgnoreCase);
        var wasChecked = sameLibrary ? Rows.Where(r => r.IsChecked).Select(r => KeyOf(r.View)).ToHashSet() : [];
        var wasSelected = sameLibrary && Selected is { } previous ? KeyOf(previous.View) : null;

        _store = store;
        _info = info;
        Remember?.Invoke(store.Root);
        Rows.Clear();
        foreach (var view in views)
        {
            var row = new DeviceRowViewModel(view) { IsChecked = wasChecked.Contains(KeyOf(view)) };
            row.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(DeviceRowViewModel.IsChecked)) Notify(nameof(Footer)); };
            Rows.Add(row);
        }
        Selected = wasSelected is null ? null : Rows.FirstOrDefault(r => KeyOf(r.View) == wasSelected);
        if (_filter == RowFilter.All) Filter = RowFilter.All; else RowsView.Refresh();
        foreach (var name in new[] { nameof(HasLibrary), nameof(ShowStartPanel), nameof(WindowTitle), nameof(Headline), nameof(Subline), nameof(IsThisPc), nameof(CanAdoptThisPc), nameof(ShowOtherPcBanner),
                     nameof(OtherPcBanner), nameof(InstalledHeader), nameof(ChipAll), nameof(ChipAttention), nameof(ChipNewer), nameof(ChipNotInLibrary),
                     nameof(ChipInLibrary), nameof(ChipVendor), nameof(ChipWindows), nameof(ChipFirmware), nameof(ChipExtensions), nameof(Footer), nameof(CanActOnLaptop), nameof(LaptopOnlyReason) })
            Notify(name);
        Log.Info($"Opened {store.Root}: {Rows.Count} rows.");
    }

    private bool Passes(DeviceRowViewModel r) => Passes(r, _filter, _search);

    private static bool Passes(DeviceRowViewModel r, RowFilter filter, string search)
    {
        if (!r.Matches(search)) return false;
        return filter switch
        {
            RowFilter.All => true,
            RowFilter.NeedsAttention => r.NeedsAttention,
            RowFilter.NewerAvailable => r.View.Status is DeviceStatus.NewerOnWindowsUpdate or DeviceStatus.NewerOnCatalog or DeviceStatus.NewerInLibrary,
            RowFilter.NotInLibrary => r.View.Status is DeviceStatus.NotInLibrary,
            RowFilter.InLibrary => r.View.Held is not null,
            RowFilter.VendorDrivers => !r.View.ComesWithWindows,
            RowFilter.ComesWithWindows => r.View.ComesWithWindows,
            RowFilter.Firmware => r.IsFirmware,
            RowFilter.Extensions => r.View.IsExtension,
            _ => true,
        };
    }

    private string FolderSize(PackageRecord p)
    {
        try
        {
            var folder = _store!.PathOf(Path.Combine(p.IsFirmware ? "Firmware" : "Drivers", p.Folder));
            return Cli.Format(new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length));
        }
        catch (IOException) { return "?"; }
    }

    /// <summary>
    /// Opens a folder through the shell. Passing the path to explorer.exe as an argument breaks on a comma
    /// ("Dell, Inc."): Explorer reads it as a separator and opens Documents instead.
    /// </summary>
    public static void OpenInExplorer(string folder)
    {
        if (!Directory.Exists(folder))
        {
            System.Windows.MessageBox.Show($"This folder does not exist:\n{folder}", "WUDriverKit", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
            return;
        }
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(folder) { UseShellExecute = true });
    }

    private void Notify([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    /// <summary>Byte counts the way the CLI shows them.</summary>
    private static class Cli
    {
        public static string Format(long bytes) => bytes switch
        {
            >= 1L << 30 => $"{bytes / (double)(1L << 30):0.0} GB",
            >= 1L << 20 => $"{bytes / (double)(1L << 20):0} MB",
            >= 1L << 10 => $"{bytes / (double)(1L << 10):0} KB",
            _ => $"{bytes} B",
        };
    }
}
