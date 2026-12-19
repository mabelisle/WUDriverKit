using System.Diagnostics;
using System.IO;
using System.Windows;
using WUDriverKit.Capture;
using WUDriverKit.Catalog;
using WUDriverKit.Library;
using WUDriverKit.WindowsUpdate;

namespace WUDriverKit.App;

/// <summary>The actions on rows: checks, downloads, saves. One operation at a time, reported on the progress strip and the log.</summary>
public sealed partial class MainViewModel
{
    private CancellationTokenSource? _cancel;
    private int _progressPercent;
    public RelayCommand StopCommand { get; private set; } = null!;
    public bool CanStop => IsBusy && _cancel is { IsCancellationRequested: false };
    private string _progressText = "";
    private bool _progressKnown;

    public RelayCommand CheckWindowsUpdateAllCommand { get; private set; } = null!;
    public RelayCommand CheckWindowsUpdateRowCommand { get; private set; } = null!;
    public RelayCommand SaveFromLaptopCommand { get; private set; } = null!;
    public RelayCommand DownloadFromWindowsUpdateCommand { get; private set; } = null!;
    public RelayCommand RestartElevatedCommand { get; private set; } = null!;
    public RelayCommand CheckCatalogAllCommand { get; private set; } = null!;
    public RelayCommand CheckCatalogRowCommand { get; private set; } = null!;
    public RelayCommand OpenCatalogInBrowserCommand { get; private set; } = null!;
    public RelayCommand EditCatalogQueryCommand { get; private set; } = null!;
    public RelayCommand DownloadFromCatalogCommand { get; private set; } = null!;
    public RelayCommand InstallFromLibraryCommand { get; private set; } = null!;
    public RelayCommand ExportAssessmentCommand { get; private set; } = null!;
    public RelayCommand ExportBundleCommand { get; private set; } = null!;
    public RelayCommand ImportFromFolderCommand { get; private set; } = null!;
    public RelayCommand RemoveFromLibraryCommand { get; private set; } = null!;

    /// <summary>Set by the window: shows the query dialog for a row and returns (query, searchNow), or null when cancelled.</summary>
    public Func<DeviceView, WindowsTarget, (string Query, bool PreferNewest, bool IgnoreRelease, bool SearchNow)?>? EditQuery { get; set; }

    public Func<InstallPlan, bool>? ConfirmInstall { get; set; }
    public bool IsAdministrator { get; } = Diagnostics.IsAdministrator();
    public bool CanActOnLaptop => HasLibrary && IsThisPc;

    /// <summary>Why a laptop-only action is greyed, for tooltips.</summary>
    public string LaptopOnlyReason => !HasLibrary ? "Open a library first." : IsThisPc ? ""
        : CanAdoptThisPc ? "This PC is the same model under another computer name: choose Use this PC in the yellow banner (or File > Rescan this PC) first."
        : "Only on the laptop this library was scanned on, or another computer of the same model.";

    public int ProgressPercent { get => _progressPercent; private set { _progressPercent = value; Notify(); } }
    public string ProgressText { get => _progressText; private set { _progressText = value; Notify(); } }
    public bool ProgressKnown { get => _progressKnown; private set { _progressKnown = value; Notify(); } }

    private void InitActions()
    {
        // Parameter "checked" = the checked rows (bottom bar); anything else = the selected row (context menu).
        CheckWindowsUpdateAllCommand = new RelayCommand(() => CheckWindowsUpdate(Rows.Select(r => r.View.Device).DistinctBy(d => d.InstanceId).ToList()), () => HasLibrary && !IsBusy);
        // Parameter "checked" = the checked rows' devices; anything else = the selected row's device.
        CheckWindowsUpdateRowCommand = new RelayCommand(p => CheckWindowsUpdate(TargetDevices(p)), p => !IsBusy && TargetDevices(p).Count > 0);
        SaveFromLaptopCommand = new RelayCommand(p => SaveFromLaptop(Targets(p)), p => CanActOnLaptop && !IsBusy && Targets(p).Count > 0);
        DownloadFromWindowsUpdateCommand = new RelayCommand(p => DownloadFromWindowsUpdate(Targets(p)), p => HasLibrary && !IsBusy && Targets(p).Count > 0);
        RestartElevatedCommand = new RelayCommand(RestartElevated, () => !IsAdministrator && HasLibrary && !IsBusy);
        StopCommand = new RelayCommand(() => { _cancel?.Cancel(); BusyMessage = "Stopping..."; Notify(nameof(CanStop)); }, () => CanStop);
        CheckCatalogAllCommand = new RelayCommand(() => CheckCatalog(CatalogTargets(Rows.Select(r => r.View))), () => HasLibrary && !IsBusy);
        CheckCatalogRowCommand = new RelayCommand(p => CheckCatalog(CatalogTargets(Targets(p))), p => !IsBusy && Targets(p).Count > 0);
        OpenCatalogInBrowserCommand = new RelayCommand(OpenCatalogInBrowser, () => GetCatalogBrowserUri() is not null);
        EditCatalogQueryCommand = new RelayCommand(EditCatalogQuery, () => Selected is not null && !IsBusy);
        DownloadFromCatalogCommand = new RelayCommand(p => DownloadFromCatalog(Targets(p)), p => HasLibrary && !IsBusy && Targets(p).Count > 0);
        InstallFromLibraryCommand = new RelayCommand(p => InstallFromLibrary(Targets(p)), p => CanActOnLaptop && !IsBusy && Targets(p).Any(v => v.Held is not null));
        ExportAssessmentCommand = new RelayCommand(ExportAssessment, () => HasLibrary && !IsBusy);
        ExportBundleCommand = new RelayCommand(ExportBundle, () => HasLibrary && !IsBusy);
        ImportFromFolderCommand = new RelayCommand(ImportFromFolder, () => HasLibrary && !IsBusy);
        RemoveFromLibraryCommand = new RelayCommand(p => RemoveFromLibrary(Targets(p)), p => HasLibrary && !IsBusy && Targets(p).Any(v => v.Held is not null));
    }

    /// <summary>Takes the rows' packages out of the library after showing everything each package serves; they move to History\Removed.</summary>
    private void RemoveFromLibrary(List<DeviceView> rows)
    {
        if (_store is null) return;
        var packages = rows.Where(r => r.Held is not null).Select(r => r.Held!).DistinctBy(p => p.Folder).ToList();
        if (packages.Count == 0) return;
        // A package is removed whole: say which other rows lose it too (a multi-INF package serves several devices).
        var lines = packages.Select(p =>
        {
            var serves = Rows.Select(r => r.View).Where(v => v.Held?.Folder == p.Folder).Select(v => v.Name).Distinct().ToList();
            return $"  {p.Folder}" + (serves.Count > 1 ? $"\n      serves {serves.Count} rows: {string.Join(", ", serves.Take(6))}{(serves.Count > 6 ? ", ..." : "")}" : "");
        });
        if (MessageBox.Show($"Remove {packages.Count} package(s) from the library?\n\n{string.Join("\n", lines)}\n\n"
                + "They are moved to History\\Removed inside the library, not deleted; move a folder back into Drivers or Firmware to undo. "
                + "The next SCCM export lists them under REMOVE.", "Remove from library", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        try
        {
            Log.Info("");
            Log.Info($"Removing {packages.Count} package(s) from the library");
            new LibraryOperations(_store).RemoveFromLibrary(rows);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Error(ex);
            MessageBox.Show(ex.Message + "\n\nDetails were written to " + Log.FilePath, "WUDriverKit", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        Load(_store);
    }

    /// <summary>Builds the SCCM bundle from the active packages into a folder the user picks; the import itself stays manual.</summary>
    private void ImportFromFolder()
    {
        if (_store is null) return;
        var folder = PickFolder?.Invoke("Select the folder that holds the driver (its .inf file, or subfolders with one driver each)");
        if (folder is null) return;
        _ = RunAsync($"Importing drivers from {folder}",
            report => Task.Run(() => new LibraryOperations(_store!).ImportFromFolder(folder, report)),
            outcome => Finish(outcome));
    }

    private void ExportAssessment()
    {
        if (_store is not { } store) return;
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Save all library rows to a new assessment report", Filter = "HTML report (*.html)|*.html",
            FileName = $"Driver-assessment-{DateTime.Now:yyyyMMdd-HHmmss}.html", DefaultExt = ".html", OverwritePrompt = false,
        };
        if (dialog.ShowDialog() != true) return;
        var path = dialog.FileName;
        if (File.Exists(path))
        {
            MessageBox.Show("Choose a new name. Existing files are not replaced.", "Export assessment report");
            return;
        }
        _ = RunAsync("Exporting assessment report", report =>
        {
            Export.AssessmentReport.Save(store, path, report.Cancel);
            return Task.FromResult(path);
        }, saved => Log.Info($"Saved assessment report: {saved}"));
    }

    private void ExportBundle()
    {
        if (_store is null) return;
        // A bundle of a library that still lacks something deploys laptops that Windows Update will patch up afterwards.
        var open = Rows.Select(r => r.View).Where(v => v.Status is DeviceStatus.NewerOnWindowsUpdate or DeviceStatus.NewerOnCatalog or DeviceStatus.NotInLibrary or DeviceStatus.CheckFailed).ToList();
        if (open.Count > 0 && MessageBox.Show($"{open.Count} row(s) still need attention (something newer is published, not in the library, or a check failed):\n\n"
                + string.Join("\n", open.Take(12).Select(v => $"  {v.Name}  ·  {v.StatusDetail}")) + (open.Count > 12 ? $"\n  ... and {open.Count - 12} more" : "")
                + "\n\nExport the bundle anyway?", "Export SCCM bundle", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        var folder = PickFolder?.Invoke("Select where to create the bundle folder (keep the path short: SCCM and Explorer stop at 260 characters)");
        if (folder is null) return;
        var store = _store;
        _ = RunAsync("Exporting the SCCM bundle",
            report => Task.Run(() => new Export.BundleExporter().Export(store, folder, report.Status, cancel: report.Cancel)),
            result =>
            {
                Log.Info(File.ReadAllText(Path.Combine(result.BundlePath, "Changes.txt")).TrimEnd());
                OpenInExplorer(result.BundlePath);
            });
    }

    private static List<CatalogTarget> CatalogTargets(IEnumerable<DeviceView> rows) =>
        rows.Select(v => new CatalogTarget(v.Device, v.Kind)).DistinctBy(t => t.Device.InstanceId + "|" + t.Kind).ToList();

    private void CheckCatalog(List<CatalogTarget> targets) =>
        _ = RunAsync($"Searching the MS Catalog for {targets.Count} item(s)",
            report => new LibraryOperations(_store!).CheckCatalogAsync(targets, report),
            _ => Load(_store!));

    private Uri? GetCatalogBrowserUri() => Selected?.View is { } row
        ? CatalogCheckService.BrowserSearchUri(row.Device, row.CatalogQuery, _info?.Target)
        : null;

    private void OpenCatalogInBrowser()
    {
        if (GetCatalogBrowserUri() is not { } uri) return;
        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Log.Error(ex);
            MessageBox.Show($"Could not open Microsoft Update Catalog in your browser.\n\n{ex.Message}",
                "WUDriverKit", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void EditCatalogQuery()
    {
        if (Selected is not { } s || EditQuery is null || _info is null) return;
        var answer = EditQuery(s.View, _info.Target);
        if (answer is not { } a) return;
        new LibraryOperations(_store!).SetCatalogQuery(s.View.Device, a.Query, a.PreferNewest, s.View.Kind, a.IgnoreRelease);
        Log.Info(a.Query.Length > 0 ? $"MS Catalog search string for {s.View.Name} set to '{a.Query}'." : $"MS Catalog search string for {s.View.Name} cleared; the tool will guess.");
        if (a.SearchNow) CheckCatalog(CatalogTargets([s.View]));
        else Load(_store!);
    }

    private void InstallFromLibrary(List<DeviceView> rows)
    {
        var plan = InstallPlan.For(rows);
        if (ConfirmInstall?.Invoke(plan) != true || plan.Ready.Count == 0) return;
        if (!IsAdministrator)
        {
            RestartElevated();
            return;
        }
        _ = RunAsync($"Installing {plan.PackageCount} package(s) from the library",
            report => Task.Run(() => new LibraryOperations(_store!).InstallFromLibrary(rows, report)),
            outcome =>
            {
                var (results, skipped) = outcome;
                foreach (var r in results) Log.Info($"  {(r.Succeeded ? "+" : "!")} {r.Row.Name}: {r.Message}");
                foreach (var s in skipped) Log.Info($"  skipped {s}");
                Load(_store!);
                var reboot = results.Any(r => r.RebootNeeded);
                var failed = results.Count(r => !r.Succeeded);
                var text = $"Installed {results.Count(r => r.Succeeded)}, failed {failed}, skipped {skipped.Count}." + (reboot ? "\n\nA restart is needed to finish at least one installation." : "");
                if (failed > 0 || skipped.Count > 0 || reboot)
                    MessageBox.Show(text + "\n\n" + string.Join("\n", results.Where(r => !r.Succeeded).Select(r => $"FAILED {r.Row.Name}: {r.Message}").Concat(skipped.Select(s => "skipped " + s))),
                        "WUDriverKit", MessageBoxButton.OK, failed > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
            });
    }

    private void DownloadFromCatalog(List<DeviceView> rows) =>
        _ = RunAsync($"Downloading {rows.Count} driver(s) from the MS Catalog",
            report => new LibraryOperations(_store!).FetchFromCatalogAsync(rows, report),
            outcome => Finish(outcome));

    private List<DeviceRecord> TargetDevices(object? parameter) =>
        Targets(parameter).Select(v => v.Device).DistinctBy(d => d.InstanceId).ToList();

    private List<DeviceView> Targets(object? parameter) =>
        parameter is "checked" ? RowsView.Cast<DeviceRowViewModel>().Where(r => r.IsChecked).Select(r => r.View).ToList()
        : Selected is { } s ? [s.View] : [];

    private void CheckWindowsUpdate(List<DeviceRecord> devices) =>
        _ = RunAsync($"Checking Windows Update for {devices.Count} device(s)",
            report => new LibraryOperations(_store!).CheckWindowsUpdateAsync(devices, report),
            _ => Load(_store!));

    private void SaveFromLaptop(List<DeviceView> rows) =>
        _ = RunAsync($"Saving {rows.Count} driver(s) from this PC",
            report => Task.Run(() => new LibraryOperations(_store!).SaveFromLaptop(rows, report)),
            outcome => Finish(outcome));

    private void DownloadFromWindowsUpdate(List<DeviceView> rows)
    {
        if (IsThisPc)
        {
            if (!IsAdministrator)
            {
                var answer = MessageBox.Show(
                    "On the laptop itself, downloads go through the Windows Update Agent, which needs administrator rights.\n\n" +
                    "Restart WUDriverKit as administrator now? (You will need to check the rows again.)",
                    "Administrator rights needed", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (answer == MessageBoxResult.Yes) RestartElevated();
                return;
            }
            _ = RunAsync($"Downloading {rows.Count} driver(s) through the Windows Update Agent",
                report => new LibraryOperations(_store!).DownloadOnLaptopAsync(rows, report),
                outcome => Finish(outcome));
        }
        else
        {
            _ = RunAsync($"Downloading {rows.Count} driver(s) from Windows Update",
                report => new LibraryOperations(_store!).FetchFromWindowsUpdateAsync(rows, report),
                outcome => Finish(outcome));
        }
    }

    private void Finish(ActionOutcome outcome)
    {
        Log.Info(outcome.Summary);
        foreach (var p in outcome.Added) Log.Info($"  + {(p.IsFirmware ? "Firmware" : "Drivers")}\\{p.Folder}");
        foreach (var p in outcome.AlreadyPresent) Log.Info($"  = already in library: {p.Folder}");
        foreach (var (row, reason) in outcome.Failed) Log.Info($"  ! FAILED {row}: {reason}");
        foreach (var s in outcome.Skipped) Log.Info($"  skipped {s}");
        Load(_store!);
        if (outcome.Failed.Count > 0 || outcome.Skipped.Count > 0 || outcome.Retired.Count > 0)
            MessageBox.Show(outcome.Summary + "\n\n" + string.Join("\n", outcome.Failed.Select(f => $"FAILED {f.Row}: {f.Reason}").Concat(outcome.Skipped.Select(s => "skipped " + s)).Concat(outcome.Retired.Select(r => "retired " + r))),
                "WUDriverKit", MessageBoxButton.OK, outcome.Failed.Count > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
    }

    /// <summary>Runs one operation off the UI thread, feeding the progress strip and the log; errors go to the log and a message box.</summary>
    private async Task RunAsync<T>(string title, Func<OperationReporter, Task<T>> work, Action<T> then)
    {
        if (IsBusy) return;
        IsBusy = true;
        BusyMessage = title + "...";
        ProgressKnown = false;
        ProgressPercent = 0;
        ProgressText = "";
        Log.Info("");
        Log.Info(title);
        _cancel = new CancellationTokenSource();
        Notify(nameof(CanStop));
        var ui = Application.Current.Dispatcher;
        var report = new OperationReporter(Cancel: _cancel.Token,
            Status: line => ui.BeginInvoke(() => { BusyMessage = line; Log.Info(line); }),
            Stage: stage => ui.BeginInvoke(() => { ProgressKnown = false; ProgressText = stage; }),
            Progress: p => ui.BeginInvoke(() =>
            {
                ProgressKnown = p.BytesTotal > 0;
                ProgressPercent = p.Percent;
                ProgressText = p.BytesTotal > 0 ? $"{p.Stage} {Mb(p.BytesDone)} / {Mb(p.BytesTotal)} MB" : p.Stage;
            }));
        try
        {
            // Task.Run, not a bare await: the services' continuations would otherwise come back to the dispatcher and
            // unpack, hash and verify packages on the UI thread.
            var result = await Task.Run(() => work(report));
            then(result);
        }
        catch (OperationCanceledException) when (_cancel?.IsCancellationRequested == true)
        {
            // Stop on a check: a half-asked question is not an answer, so nothing was saved.
            Log.Info("Stopped; nothing was saved.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Error(ex);
            MessageBox.Show(ex.Message + "\n\nDetails were written to " + Log.FilePath, "WUDriverKit", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsBusy = false;
            BusyMessage = "";
            ProgressText = "";
            ProgressKnown = false;
            _cancel = null;
            Notify(nameof(CanStop));
            // WPF re-asks CanExecute only on input; without this the buttons stay grey until the next click.
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        }
    }

    private static string Mb(long bytes) => (bytes / 1048576.0).ToString("0.0");

    private void RestartElevated()
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot find the executable path.");
        // A trailing backslash would escape the closing quote and hand the elevated instance a path that does not exist.
        var library = _store?.Root.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
        try
        {
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, Verb = "runas", Arguments = library is null ? "" : $"\"{library}\"" });
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return;   // the UAC prompt was declined: stay as we are
        }
        Application.Current.Shutdown();
    }
}
