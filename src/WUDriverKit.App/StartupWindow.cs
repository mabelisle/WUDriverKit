using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace WUDriverKit.App;

/// <summary>
/// The small window shown while the app starts. Built in code and kept plain so it is on screen as early as the
/// runtime allows; the main window and the library come after it.
/// </summary>
public sealed class StartupWindow : Window
{
    private readonly TextBlock _status = new() { Foreground = new SolidColorBrush(Color.FromRgb(0x55, 0x55, 0x55)), TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 6, 0, 10) };

    public StartupWindow()
    {
        Title = "WUDriverKit";
        Width = 460;
        SizeToContent = SizeToContent.Height;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ShowInTaskbar = true;
        Topmost = true;
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 12;
        Background = Brushes.White;

        var panel = new StackPanel { Margin = new Thickness(20, 16, 20, 18) };
        panel.Children.Add(new TextBlock { Text = "WUDriverKit", FontSize = 18, FontWeight = FontWeights.SemiBold });
        panel.Children.Add(_status);
        panel.Children.Add(new ProgressBar { IsIndeterminate = true, Height = 4, BorderThickness = new Thickness(0) });
        Content = new Border { BorderBrush = new SolidColorBrush(Color.FromRgb(0x0B, 0x5C, 0xAD)), BorderThickness = new Thickness(1), Child = panel };
        _status.Text = "Starting...";
    }

    /// <summary>Completes once the window has actually been drawn, so the slow work that follows does not start in front of a blank screen.</summary>
    public Task Painted() => Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle).Task;

    /// <summary>Shows what is being done; callable from any thread.</summary>
    public void Say(string status)
    {
        Log.Detail("startup: " + status);
        if (Dispatcher.CheckAccess()) _status.Text = status;
        else Dispatcher.BeginInvoke(() => _status.Text = status);
    }
}
