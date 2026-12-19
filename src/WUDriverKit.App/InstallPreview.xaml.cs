using System.Windows;
using WUDriverKit.Capture;
using WUDriverKit.Platform;

namespace WUDriverKit.App;

/// <summary>Review selected packages and local advisories before elevation or installation.</summary>
public partial class InstallPreview : Window
{
    public InstallPreview(InstallPlan plan, bool administrator)
    {
        InitializeComponent();
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        Summary.Text = $"{plan.PackageCount} package(s) for {plan.Ready.Count} row(s) · {plan.Skipped.Count} skipped";
        Changes.Text = plan.Preview;
        var health = InstallHealth.Read();
        var action = plan.Ready.Count == 0 ? "Nothing to install."
            : administrator ? "Running as administrator. Select Install to proceed on this PC."
            : "Administrator rights required. After reopening, select the rows again and review before installing.";
        Readiness.Text = $"{health.Space}\n{health.Restart}\n{action}";
        ContinueButton.Content = administrator ? "Install" : "Reopen as administrator…";
        ContinueButton.IsEnabled = plan.Ready.Count > 0;
    }

    private void Continue_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
