using System.Windows;

namespace WUDriverKit.App;

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // First thing on screen: a small window saying what is going on. Building the main window and reading the
        // library take seconds on a slow laptop, and an app that shows nothing looks like one that did not start.
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var startup = new StartupWindow();
        startup.Show();
        await startup.Painted();

        Diagnostics.LogEnvironment(e.Args);
        DispatcherUnhandledException += (_, args) =>
        {
            Log.Error(args.Exception);
            MessageBox.Show(args.Exception.Message + "\n\nDetails were written to " + Log.FilePath, "WUDriverKit", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };

        startup.Say("Preparing the main window...");
        await startup.Painted();
        var window = new MainWindow();
        MainWindow = window;
        try
        {
            await window.OpenStartupLibraryAsync(startup.Say);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // An unreadable library must not keep the app from opening: show the empty window and say why.
            Log.Error(ex);
            MessageBox.Show(ex.Message + "\n\nDetails were written to " + Log.FilePath, "WUDriverKit", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        startup.Say("Drawing the window...");
        window.ContentRendered += (_, _) => startup.Close();
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        window.Show();
    }
}
