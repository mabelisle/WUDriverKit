namespace WUDriverKit.Cli;

/// <summary>A one-line console progress bar. Does nothing when output is redirected.</summary>
public sealed class ProgressBar
{
    private const int BarWidth = 30;
    private readonly bool _enabled = !Console.IsOutputRedirected;
    private string _last = "";

    public void Report(int percent, long bytesDone, long bytesTotal, string stage = "")
    {
        var text = Format(percent, bytesDone, bytesTotal, stage);
        if (!_enabled || text == _last) return;
        _last = text;
        Write(text);
    }

    public void Message(string text)
    {
        if (!_enabled) return;
        _last = text;
        Write("      " + text);
    }

    public void Clear()
    {
        if (!_enabled || _last.Length == 0) return;
        _last = "";
        Write("");
        Console.Write('\r');
    }

    public static string Format(int percent, long bytesDone, long bytesTotal, string stage = "")
    {
        percent = Math.Clamp(percent, 0, 100);
        var filled = percent * BarWidth / 100;
        var size = bytesTotal > 0 ? $"  {Checklist.FormatSize(bytesDone)} / {Checklist.FormatSize(bytesTotal)}" : "";
        return $"      [{new string('#', filled)}{new string('.', BarWidth - filled)}] {percent,3}%{size}{(stage.Length > 0 ? "  " + stage : "")}";
    }

    private static void Write(string text)
    {
        var width = Math.Max(20, Console.WindowWidth - 1);
        Console.Write('\r' + (text.Length > width ? text[..width] : text.PadRight(width)));
    }
}
