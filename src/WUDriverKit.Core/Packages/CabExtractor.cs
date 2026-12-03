using System.Diagnostics;

namespace WUDriverKit.Packages;

public interface ICabExtractor
{
    void Extract(string cabPath, string destination);
}

/// <summary>Extracts CABs with the expand.exe that ships with Windows.</summary>
public sealed class ExpandCabExtractor : ICabExtractor
{
    public void Extract(string cabPath, string destination)
    {
        Directory.CreateDirectory(destination);
        var expand = Path.Combine(Environment.SystemDirectory, "expand.exe");
        var start = new ProcessStartInfo(expand)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("-F:*");
        start.ArgumentList.Add(cabPath);
        start.ArgumentList.Add(destination);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start expand.exe.");
        var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"expand.exe failed ({process.ExitCode}) for {Path.GetFileName(cabPath)}: {output.Trim()}");
    }
}
