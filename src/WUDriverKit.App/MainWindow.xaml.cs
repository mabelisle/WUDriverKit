using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;

namespace WUDriverKit.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm = new();
    private DeviceRowViewModel? _checkAnchor;

    public MainWindow()
    {
        InitializeComponent();
        FitToScreen();
        DataContext = _vm;
        _vm.PickFolder = PickFolder;
        _vm.ConfirmInstall = plan => new InstallPreview(plan, _vm.IsAdministrator) { Owner = this }.ShowDialog() == true;
        _vm.Remember = LastLibrary.Write;
        _vm.EditQuery = (row, target) =>
        {
            var dialog = new QueryDialog(row, target) { Owner = this };
            return dialog.ShowDialog() == true ? (dialog.Query, dialog.PreferNewest, dialog.IgnoreRelease, dialog.SearchNow) : null;
        };
        _vm.PropertyChanged += (_, e) =>
        {
            // Column headers are not in the visual tree, so bind them by hand.
            if (e.PropertyName is nameof(MainViewModel.InstalledHeader) or null) InstalledColumn.Header = _vm.InstalledHeader;
        };
        _vm.LogChanged += () => { if (LogList.Items.Count > 0) LogList.ScrollIntoView(LogList.Items[^1]); };
    }

    /// <summary>
    /// A freshly imaged laptop has no display driver yet and runs at 1024x768 or less: centring the designed size there
    /// puts the title bar above the screen. Shrink to the work area and place the window inside it.
    /// </summary>
    private void FitToScreen()
    {
        var area = SystemParameters.WorkArea;
        MinWidth = Math.Min(MinWidth, area.Width);
        MinHeight = Math.Min(MinHeight, area.Height);
        Width = Math.Min(Width, area.Width);
        Height = Math.Min(Height, area.Height);
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = area.Left + (area.Width - Width) / 2;
        Top = area.Top + (area.Height - Height) / 2;
    }

    /// <summary>Opens the library named on the command line, else the last one; called before the window is shown.</summary>
    public async Task OpenStartupLibraryAsync(Action<string> status)
    {
        var args = Environment.GetCommandLineArgs().Skip(1).ToList();
        var fromArgs = args.FirstOrDefault(a => !a.StartsWith("--"));
        if (fromArgs is not null && new WUDriverKit.Library.LibraryStore(fromArgs).Exists)
        {
            // A library named on the command line (scripts, diagnostics, the elevated relaunch) is opened but not remembered:
            // the remembered one stays whatever the user last opened through the menu.
            _vm.Remember = null;
            try { await _vm.LoadAsync(new WUDriverKit.Library.LibraryStore(fromArgs), status); }
            finally { _vm.Remember = LastLibrary.Write; }
            return;
        }
        var last = LastLibrary.Read();
        if (last is not null && new WUDriverKit.Library.LibraryStore(last).Exists)
        {
            await _vm.LoadAsync(new WUDriverKit.Library.LibraryStore(last), status);
            return;
        }
        // Nothing to reopen: the start panel offers New and Open.
    }

    private string? PickFolder(string title)
    {
        var dialog = new OpenFolderDialog { Title = title, Multiselect = false };
        if (LastLibrary.Read() is { } last && Directory.Exists(last)) dialog.InitialDirectory = Path.GetDirectoryName(last);
        if (dialog.ShowDialog(this) != true) return null;
        return dialog.FolderName;
    }

    private void Chip_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string tag } && Enum.TryParse<RowFilter>(tag, out var filter))
            _vm.Filter = filter;
    }

    private void CheckAll_Click(object sender, RoutedEventArgs e)
    {
        _checkAnchor = null;
        _vm.CheckAllVisibleCommand.Execute(sender is CheckBox { IsChecked: true });
    }

    private void RowCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { DataContext: DeviceRowViewModel row, IsChecked: bool isChecked })
            SetRowChecked(row, isChecked, (Keyboard.Modifiers & ModifierKeys.Shift) != 0);
    }

    private void SetRowChecked(DeviceRowViewModel row, bool isChecked, bool extend)
    {
        row.IsChecked = isChecked;
        if (extend && _checkAnchor is not null)
        {
            var first = Grid.Items.IndexOf(_checkAnchor);
            var last = Grid.Items.IndexOf(row);
            if (first >= 0 && last >= 0)
            {
                for (var i = Math.Min(first, last); i <= Math.Max(first, last); i++)
                    if (Grid.Items[i] is DeviceRowViewModel item) item.IsChecked = isChecked;
                return;
            }
        }
        _checkAnchor = row;
    }

    private void Grid_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is DataGrid grid && e.OriginalSource is DependencyObject source)
            _vm.Selected = (ItemsControl.ContainerFromElement(grid, source) as DataGridRow)?.Item as DeviceRowViewModel;
    }

    private void Exit_Click(object sender, RoutedEventArgs e) => Close();

    private void Help_Click(object sender, RoutedEventArgs e) => new HelpWindow { Owner = this }.Show();

    protected override void OnKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.F1) { Help_Click(this, e); e.Handled = true; }
        base.OnKeyDown(e);
    }

    private void OpenLogs_Click(object sender, RoutedEventArgs e) =>
        MainViewModel.OpenInExplorer(Path.GetDirectoryName(Log.FilePath)!);

    /// <summary>Remembers the last library so the app reopens on it.</summary>
    private static class LastLibrary
    {
        private static readonly string File_ = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WUDriverKit", "last-library.txt");

        public static string? Read()
        {
            // The tool was called UpdateCatalogKit until 2026-09-20; its remembered library still counts.
            var before = File_.Replace("WUDriverKit", "UpdateCatalogKit");
            try { return File.Exists(File_) ? File.ReadAllText(File_).Trim() : File.Exists(before) ? File.ReadAllText(before).Trim() : null; }
            catch (IOException) { return null; }
        }

        public static void Write(string path)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(File_)!);
                File.WriteAllText(File_, path);
            }
            catch (IOException) { /* remembering the last library is a convenience; the app works without it */ }
        }
    }
}
