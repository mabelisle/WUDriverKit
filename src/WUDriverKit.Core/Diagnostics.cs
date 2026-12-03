using System.Security.Principal;
using Microsoft.Win32;

namespace WUDriverKit;

/// <summary>Records the facts needed to diagnose a run that happened on another machine.</summary>
public static class Diagnostics
{
    private static readonly (string Key, string Value)[] UpdatePolicies =
    [
        (@"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate", "WUServer"),
        (@"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate", "ExcludeWUDriversInQualityUpdate"),
        (@"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate", "DoNotConnectToWindowsUpdateInternetLocations"),
        (@"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate", "SetPolicyDrivenUpdateSourceForDriverUpdates"),
        (@"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU", "UseWUServer"),
        (@"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU", "NoAutoUpdate"),
        (@"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU", "AUOptions"),
        (@"SOFTWARE\Microsoft\Windows\CurrentVersion\DriverSearching", "SearchOrderConfig"),
        (@"SOFTWARE\Policies\Microsoft\Windows\DriverSearching", "SearchOrderConfig"),
        (@"SOFTWARE\Microsoft\Windows\CurrentVersion\Device Metadata", "PreventDeviceMetadataFromNetwork"),
    ];

    public static bool IsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    public static void LogEnvironment(string[] args)
    {
        Log.Detail($"WUDriverKit {typeof(Diagnostics).Assembly.GetName().Version} args: {string.Join(' ', args)}");
        Log.Detail($"OS {Environment.OSVersion} | machine {Environment.MachineName} | admin {IsAdministrator()} | cwd {Environment.CurrentDirectory}");
        foreach (var (key, value) in UpdatePolicies)
        {
            using var k = Registry.LocalMachine.OpenSubKey(key);
            Log.Detail($@"policy HKLM\{key}\{value} = {k?.GetValue(value) ?? "(not set)"}");
        }
    }
}
