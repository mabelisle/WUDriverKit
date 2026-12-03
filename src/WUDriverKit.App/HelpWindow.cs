using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace WUDriverKit.App;

/// <summary>Shows docs/HELP.md (embedded at build time), so the app and GitHub share one help text.</summary>
public sealed class HelpWindow : Window
{
    public HelpWindow()
    {
        Title = "WUDriverKit help";
        Width = 820;
        Height = 700;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Content = new FlowDocumentScrollViewer { Document = Render(LoadText()), VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }

    private static string LoadText()
    {
        using var stream = typeof(HelpWindow).Assembly.GetManifestResourceStream("HELP.md");
        if (stream is null) return "# Help\n\nThe help text is missing from this build.";
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>The small part of Markdown the help uses: #/##/### headings, "- " and "1. " lists, paragraphs, **bold** and `code`.</summary>
    private static FlowDocument Render(string markdown)
    {
        var document = new FlowDocument { FontFamily = new FontFamily("Segoe UI"), FontSize = 13, PagePadding = new Thickness(24, 16, 24, 24), TextAlignment = TextAlignment.Left };
        List? list = null;
        foreach (var raw in markdown.Replace("\r", "").Split('\n'))
        {
            var line = raw.TrimEnd();
            var numbered = Regex.Match(line, @"^\d+\.\s+(.*)$");
            if (line.StartsWith("- ") || numbered.Success)
            {
                var style = numbered.Success ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc;
                if (list is null || list.MarkerStyle != style)
                    document.Blocks.Add(list = new List { MarkerStyle = style, Margin = new Thickness(0, 0, 0, 10), Padding = new Thickness(22, 0, 0, 0) });
                var item = new Paragraph { Margin = new Thickness(0, 0, 0, 4) };
                AddInlines(item, numbered.Success ? numbered.Groups[1].Value : line[2..]);
                list.ListItems.Add(new ListItem(item));
                continue;
            }
            list = null;
            if (line.Length == 0) continue;

            var level = line.TakeWhile(c => c == '#').Count();
            if (level is >= 1 and <= 3 && line.Length > level && line[level] == ' ')
            {
                document.Blocks.Add(new Paragraph(new Run(line[(level + 1)..]))
                {
                    FontSize = level switch { 1 => 22, 2 => 17, _ => 14 },
                    FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(0, level == 1 ? 0 : 14, 0, 6),
                });
                continue;
            }
            var paragraph = new Paragraph { Margin = new Thickness(0, 0, 0, 10) };
            AddInlines(paragraph, line);
            document.Blocks.Add(paragraph);
        }
        return document;
    }

    private static void AddInlines(Paragraph paragraph, string text)
    {
        foreach (var part in Regex.Split(text, @"(\*\*[^*]+\*\*|`[^`]+`)"))
        {
            if (part.Length == 0) continue;
            if (part.StartsWith("**") && part.EndsWith("**") && part.Length > 4)
                paragraph.Inlines.Add(new Run(part[2..^2]) { FontWeight = FontWeights.SemiBold });
            else if (part.StartsWith('`') && part.EndsWith('`') && part.Length > 2)
                paragraph.Inlines.Add(new Run(part[1..^1]) { FontFamily = new FontFamily("Consolas"), Background = new SolidColorBrush(Color.FromRgb(0xF0, 0xF0, 0xF0)) });
            else
                paragraph.Inlines.Add(new Run(part));
        }
    }
}
