namespace WUDriverKit;

/// <summary>
/// Writes a log file beside the executable so runs on other machines can be diagnosed later,
/// and hands user-facing lines to whatever front end is attached (console, window, nothing).
/// </summary>
public static class Log
{
    private static readonly object Gate = new();
    private static string? _path;

    public static string FilePath => _path ??= CreatePath();

    /// <summary>Receives every <see cref="Info"/> line; the CLI prints it, the app shows it in its log panel.</summary>
    public static Action<string> InfoSink { get; set; } = _ => { };

    /// <summary>Receives errors after they were written to the file.</summary>
    public static Action<Exception> ErrorSink { get; set; } = _ => { };

    public static void Info(string message)
    {
        InfoSink(message);
        Write("INFO ", message);
    }

    public static void Detail(string message) => Write("DEBUG", message);

    public static void Error(Exception ex)
    {
        Write("ERROR", $"HRESULT 0x{ex.HResult:X8}{Environment.NewLine}{ex}");
        ErrorSink(ex);
    }

    private static void Write(string level, string message)
    {
        lock (Gate)
        {
            try { File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {level} {message}{Environment.NewLine}"); }
            catch (IOException) { /* a log line that cannot be written must never fail the operation being logged */ }
            catch (UnauthorizedAccessException) { /* same: logging is best effort */ }
        }
    }

    private static string CreatePath()
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "Logs");
        try { Directory.CreateDirectory(folder); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { folder = Path.GetTempPath(); }
        return Path.Combine(folder, $"WUDriverKit-{DateTime.Now:yyyyMMdd-HHmmss}.log");
    }
}
