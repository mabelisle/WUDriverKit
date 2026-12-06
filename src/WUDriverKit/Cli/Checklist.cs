namespace WUDriverKit.Cli;

/// <summary>Selection state for a checklist whose first row is "Select all". Row 0 is that header; items start at row 1.</summary>
public sealed class ChecklistState(IReadOnlyList<bool> initiallyChecked)
{
    private readonly bool[] _checked = initiallyChecked.ToArray();

    public int Cursor { get; private set; }
    public int RowCount => _checked.Length + 1;
    public bool AllChecked => _checked.Length > 0 && _checked.All(c => c);
    public int CheckedCount => _checked.Count(c => c);

    public bool IsChecked(int item) => _checked[item];

    public void Move(int delta) => Cursor = Math.Clamp(Cursor + delta, 0, RowCount - 1);

    public void MoveTo(int row) => Cursor = Math.Clamp(row, 0, RowCount - 1);

    public void Toggle()
    {
        if (Cursor == 0)
        {
            var target = !AllChecked;
            Array.Fill(_checked, target);
        }
        else _checked[Cursor - 1] = !_checked[Cursor - 1];
    }

    public List<int> CheckedIndexes() => Enumerable.Range(0, _checked.Length).Where(i => _checked[i]).ToList();
}

public sealed record ChecklistItem(string Text, string Detail, bool Checked, long SizeBytes = 0);

/// <summary>Console checklist: arrows move, space toggles, A toggles all, Enter confirms, Esc cancels.</summary>
public static class Checklist
{
    /// <summary>Displays an interactive checklist and waits for the user to confirm or cancel.</summary>
    /// <returns>Indexes of the chosen items, or null when cancelled.</returns>
    public static List<int>? Show(string title, IReadOnlyList<ChecklistItem> items)
    {
        var state = new ChecklistState(items.Select(i => i.Checked).ToList());
        Console.WriteLine();
        Console.WriteLine(title);
        Console.WriteLine("  Up/Down move   Space toggle   A select all/none   Enter confirm   Esc cancel");

        // Header + item rows + a detail line and a count line.
        var visibleRows = Math.Max(3, Math.Min(state.RowCount, Console.WindowHeight - 6));
        var top = 0;
        var origin = ReserveLines(visibleRows + 2);
        var cursorWasVisible = OperatingSystem.IsWindows() && Console.CursorVisible;
        Console.CursorVisible = false;
        try
        {
            while (true)
            {
                if (state.Cursor < top) top = state.Cursor;
                if (state.Cursor >= top + visibleRows) top = state.Cursor - visibleRows + 1;
                Render(state, items, origin, top, visibleRows);

                switch (Console.ReadKey(intercept: true).Key)
                {
                    case ConsoleKey.UpArrow: state.Move(-1); break;
                    case ConsoleKey.DownArrow: state.Move(1); break;
                    case ConsoleKey.PageUp: state.Move(-visibleRows); break;
                    case ConsoleKey.PageDown: state.Move(visibleRows); break;
                    case ConsoleKey.Home: state.MoveTo(0); break;
                    case ConsoleKey.End: state.MoveTo(state.RowCount - 1); break;
                    case ConsoleKey.Spacebar: state.Toggle(); break;
                    case ConsoleKey.A: state.MoveTo(0); state.Toggle(); break;
                    case ConsoleKey.Enter:
                        Console.SetCursorPosition(0, origin + visibleRows + 2);
                        return state.CheckedIndexes();
                    case ConsoleKey.Escape:
                        Console.SetCursorPosition(0, origin + visibleRows + 2);
                        return null;
                }
            }
        }
        finally
        {
            Console.CursorVisible = cursorWasVisible;
        }
    }

    private static int ReserveLines(int count)
    {
        for (var i = 0; i < count; i++) Console.WriteLine();
        return Console.CursorTop - count;
    }

    private static void Render(ChecklistState state, IReadOnlyList<ChecklistItem> items, int origin, int top, int visibleRows)
    {
        var width = Math.Max(20, Console.WindowWidth - 1);
        for (var line = 0; line < visibleRows; line++)
        {
            var row = top + line;
            var text = row >= state.RowCount ? ""
                : row == 0 ? $"[{(state.AllChecked ? 'x' : ' ')}] Select all"
                : $"[{(state.IsChecked(row - 1) ? 'x' : ' ')}] {items[row - 1].Text}";
            WriteLine(origin + line, (row == state.Cursor ? "> " : "  ") + text, width, highlight: row == state.Cursor);
        }
        var detail = state.Cursor == 0 ? "" : "    " + items[state.Cursor - 1].Detail;
        WriteLine(origin + visibleRows, detail, width, highlight: false);
        var bytes = state.CheckedIndexes().Sum(i => items[i].SizeBytes);
        var total = items.Any(i => i.SizeBytes > 0) ? $" - {FormatSize(bytes)} to download" : "";
        WriteLine(origin + visibleRows + 1, $"  {state.CheckedCount} of {items.Count} selected{total}", width, highlight: false);
    }

    public static string FormatSize(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):F1} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):F1} MB",
        _ => $"{Math.Max(1, bytes / 1024)} KB",
    };

    private static void WriteLine(int top, string text, int width, bool highlight)
    {
        Console.SetCursorPosition(0, top);
        if (highlight) (Console.ForegroundColor, Console.BackgroundColor) = (ConsoleColor.Black, ConsoleColor.Gray);
        Console.Write(text.Length > width ? text[..width] : text.PadRight(width));
        if (highlight) Console.ResetColor();
    }
}
