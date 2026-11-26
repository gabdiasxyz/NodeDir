using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace NodeDir.Desktop;

internal sealed class RegexHelpWindow : Window
{
    public RegexHelpWindow()
    {
        Title = "Regex Help";
        Width = 800;
        Height = 620;
        MinWidth = 420;
        MinHeight = 280;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Background = new SolidColorBrush(Color.FromRgb(22, 22, 22));
        Foreground = new SolidColorBrush(Color.FromRgb(240, 240, 240));
        var text = new FlowDocumentScrollViewer
        {
            Document = BuildGuide(),
            IsSelectionEnabled = false,
            Cursor = Cursors.Arrow,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxWidth = 800,
            Background = Brushes.Transparent,
            Foreground = Foreground,
            BorderThickness = new Thickness(0)
        };
        AutomationProperties.SetName(text, "Regex guide");
        Content = text;
    }

    private static FlowDocument BuildGuide()
    {
        var document = new FlowDocument
        {
            PagePadding = new Thickness(10, 18, 10, 18),
            TextAlignment = TextAlignment.Left,
            FontFamily = SystemFonts.MessageFontFamily,
            FontSize = 12
        };
        var codeFont = new FontFamily("Consolas");
        var codeBackground = new SolidColorBrush(Color.FromRgb(45, 47, 51));
        foreach (var section in Guide.ReplaceLineEndings("\n").Split("\n\n"))
        {
            var headingLevel = section.StartsWith("## ", StringComparison.Ordinal) ? 2
                : section.StartsWith("# ", StringComparison.Ordinal) ? 1 : 0;
            var body = headingLevel == 0 ? section : section[(headingLevel + 1)..];
            var paragraph = new Paragraph { Margin = new Thickness(0, 0, 0, 12) };
            if (headingLevel > 0)
                paragraph.FontSize = headingLevel == 1 ? 16 : 13;

            foreach (var line in body.Split('\n'))
            {
                if (paragraph.Inlines.Count > 0)
                    paragraph.Inlines.Add(new LineBreak());
                var content = line;
                if (line.StartsWith("Example:", StringComparison.Ordinal))
                {
                    paragraph.Inlines.Add(new Run("Example:") { FontWeight = FontWeights.Bold });
                    content = line["Example:".Length..];
                }
                var spans = content.Split('`');
                for (var i = 0; i < spans.Length; i++)
                {
                    if (spans[i].Length == 0)
                        continue;
                    var run = new Run(spans[i]);
                    if (headingLevel > 0)
                        run.FontWeight = FontWeights.Bold;
                    if (i % 2 != 0)
                    {
                        run.FontFamily = codeFont;
                        run.Background = codeBackground;
                    }
                    paragraph.Inlines.Add(run);
                }
            }
            document.Blocks.Add(paragraph);
        }
        return document;
    }

    private const string Guide = """
        # REGULAR EXPRESSIONS IN NODEDIR

        A regular expression (regex) describes the text you want to match. NodeDir uses .NET regex syntax. Type the pattern directly: use `\d+`, not `/\d+/` or a quoted programming-language string.

        ## Regex Pattern: What to match

        Plain text matches itself. A pattern can match part of the input; use `^` and `$` to anchor it to the start and end. Matching is case-sensitive by default; put `(?i)` at the start for case-insensitive matching.

        `.` matches one character other than a newline. Use `\.` to match a literal dot.
        `\d` matches a digit; `\s` matches whitespace. `[A-Z]` matches one uppercase ASCII letter.
        `+` means one or more; `*` means zero or more; `?` means optional; `{3}` means exactly three repetitions of the preceding element.
        `(abc)` captures a match; `(?<name>abc)` gives the capture a name; `cat|dog` matches either word.

        ## Replacement: What to put in its place

        Type the new text here, not another regex. Only the matched text is replaced; text outside the match stays as it was. If no part matches, there is no substitution.

        `$1`, `$2`, … insert numbered captures. `${name}` inserts a named capture. `$0` inserts the entire match. `$$` inserts a literal dollar sign. Use `${1}` when a digit immediately follows capture group 1: `${1}0` appends a zero, while `$10` refers to group 10 if it exists.

        Example: with input `draft-42`, pattern `^draft-(\d+)$` and replacement `final-$1` produce `final-42`.
        Example: with input `report 2025`, pattern `\s+` and replacement `_` produce `report_2025`.

        ## NUMBERING: `{#}`, `{##}`, `{###}`, …

        In Replacement, the NodeDir numbering marker inserts the item's position in the incoming selection, starting at 1. Use one to nine # characters inside braces. The count sets the minimum number of digits; leading zeros fill the extra places, and longer numbers are never cut off.

        `{#}` → `1`, `2`, `3`, …
        `{##}` → `01`, `02`, `03`, …
        `{###}` → `001`, `002`, `003`, …
        `{####}` → `0001`, `0002`, `0003`, …

        The marker is a NodeDir feature, not part of .NET regex syntax. Use it only in Replacement. It works alongside captures: `$1_{###}` might produce `report_007` for the seventh item. Items without a match still occupy their original positions; numbering does not compress the selection. If a pattern matches more than once within one item, each match uses the same item number.

        Start with a small selection and check Run Preview before applying changes.
        """;
}
