using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;

namespace NodeDir.Desktop;

public partial class MainWindow
{
    private GridLength _previewSplit = new(1, GridUnitType.Star);
    private GridLength _terminalSplit = new(1, GridUnitType.Star);

    private void ToggleOutputPane(object sender, RoutedEventArgs e)
    {
        // GridSplitter stores the adjusted ratio in the two star-sized rows.
        if (OutputDivider.IsEnabled)
        {
            _previewSplit = PreviewPaneRow.Height;
            _terminalSplit = TerminalPaneRow.Height;
        }

        var preview = PreviewPaneToggle.IsChecked == true;
        var terminal = TerminalPaneToggle.IsChecked == true;
        var split = preview && terminal;
        PreviewPaneRow.Height = preview ? (split ? _previewSplit : new(1, GridUnitType.Star)) : GridLength.Auto;
        TerminalPaneRow.Height = terminal ? (split ? _terminalSplit : new(1, GridUnitType.Star)) : GridLength.Auto;
        PreviewPaneBody.Visibility = preview ? Visibility.Visible : Visibility.Collapsed;
        if (ReferenceEquals(sender, TerminalPaneToggle) && !TerminalOutput.Selection.IsEmpty)
            TerminalOutput.Selection.Select(TerminalOutput.Selection.Start, TerminalOutput.Selection.Start);
        TerminalOutput.Visibility = terminal ? Visibility.Visible : Visibility.Collapsed;
        OutputDividerRow.Height = new(split ? 7 : 0);
        OutputDivider.Visibility = split ? Visibility.Visible : Visibility.Collapsed;
        OutputDivider.IsEnabled = split;
    }

    private static string FormatRunReport(GraphData snapshot, IReadOnlyDictionary<int, NodeResult> results,
        IReadOnlyList<WorkflowNotice> notices)
    {
        using var writer = new StringWriter();
        // Keep diagnostics and standard output in emission order in the desktop transcript.
        new RunReport(writer, writer).Write(snapshot, results, notices);
        return writer.ToString();
    }

    private void ClearTerminal(ProjectTab tab)
    {
        tab.TerminalTranscript.Clear();
        if (_active == tab)
            ShowTerminal();
    }

    private void AppendTerminal(ProjectTab tab, string text) => AppendTerminal(tab, new TerminalEntry(text));

    private void AppendTerminal(ProjectTab tab, TerminalEntry entry)
    {
        // Status and the next execution start on a fresh line even if the child did not emit one.
        if (tab.TerminalTranscript.Count > 0 && tab.TerminalTranscript[^1].Tool?.NeedsBreak == true)
            entry = entry with { Text = Environment.NewLine + entry.Text };
        tab.TerminalTranscript.Add(entry);
        if (_active != tab)
            return;
        RenderTerminalEntry(entry);
        TerminalOutput.ScrollToEnd();
    }

    private void AppendTerminalLine(ProjectTab tab, string text) => AppendTerminal(tab, text + Environment.NewLine);

    private static string ToolOutputHeader(RunToolExecution execution) => $"{execution.Label}: output{Environment.NewLine}";

    private void AppendToolOutput(ProjectTab tab, Dictionary<RunToolExecution, ToolTerminalOutput> output,
        RunToolInvocation invocation, string text, bool isError)
    {
        var execution = invocation.Execution;
        if (!output.TryGetValue(execution, out var group))
        {
            output.Add(execution, group = new());
            AppendTerminal(tab, new TerminalEntry(ToolOutputHeader(execution), group));
        }
        var changedLine = group.Append(invocation, text, isError);
        if (_active == tab && _visibleTool?.Output == group)
        {
            using (TerminalOutput.DeclareChangeBlock())
                _visibleTool.Update(changedLine);
            TerminalOutput.ScrollToEnd();
        }
    }

    private void ShowTerminal()
    {
        using (TerminalOutput.DeclareChangeBlock())
        {
            _visibleTool = null;
            _longestAsciiLine = 0;
            TerminalOutput.Document.MinPageWidth = 0;
            TerminalOutput.Document.Blocks.Clear();
            TerminalOutput.Document.Blocks.Add(new Paragraph { Margin = new Thickness(0) });
            if (_active is { } tab)
                foreach (var entry in tab.TerminalTranscript)
                    RenderTerminalEntry(entry);
        }
        TerminalOutput.ScrollToEnd();
    }

    private void RefreshTerminalTypography()
    {
        var document = TerminalOutput.Document;
        var start = document.ContentStart.GetOffsetToPosition(TerminalOutput.Selection.Start);
        var end = document.ContentStart.GetOffsetToPosition(TerminalOutput.Selection.End);
        var x = TerminalOutput.HorizontalOffset;
        var y = TerminalOutput.VerticalOffset;
        ShowTerminal();
        if (document.ContentStart.GetPositionAtOffset(start) is { } from && document.ContentStart.GetPositionAtOffset(end) is { } to)
            TerminalOutput.Selection.Select(from, to);
        TerminalOutput.ScrollToHorizontalOffset(x);
        TerminalOutput.ScrollToVerticalOffset(y);
    }

    private readonly record struct TerminalEntry(string Text, ToolTerminalOutput? Tool = null);
    private VisibleToolOutput? _visibleTool;
    private int _longestAsciiLine;

    // RichTextBox wraps at its page width. Keep the old TextBox's horizontal scroll behavior.
    private void FitTerminalLine(string line)
    {
        if (line.All(ch => ch is >= ' ' and <= '~'))
        {
            if (line.Length <= _longestAsciiLine) return;
            _longestAsciiLine = line.Length;
        }
        var document = TerminalOutput.Document;
        var typeface = new Typeface(document.FontFamily, document.FontStyle, document.FontWeight, document.FontStretch);
        var text = new FormattedText(line, CultureInfo.CurrentUICulture, document.FlowDirection, typeface, document.FontSize,
            document.Foreground, VisualTreeHelper.GetDpi(TerminalOutput).PixelsPerDip);
        var width = Math.Ceiling(text.WidthIncludingTrailingWhitespace) + 2;
        document.MinPageWidth = Math.Min(1_000_000, Math.Max(document.MinPageWidth, width));
    }

    private void RenderTerminalEntry(TerminalEntry entry)
    {
        var inlines = ((Paragraph)TerminalOutput.Document.Blocks.FirstBlock!).Inlines;
        if (entry.Text.Length > 0)
        {
            var lines = entry.Text.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                if (i > 0) inlines.Add(new LineBreak());
                var line = i < lines.Length - 1 && lines[i].EndsWith('\r') ? lines[i][..^1] : lines[i];
                if (line.Length > 0)
                {
                    FitTerminalLine(line);
                    inlines.Add(new Run(line));
                }
            }
        }
        if (entry.Tool is { } tool)
        {
            var muted = (SolidColorBrush)FindResource("Muted");
            var span = new Span { Foreground = muted };
            inlines.Add(span);
            var surface = ((SolidColorBrush)FindResource("SurfaceRecessed")).Color;
            var text = ((SolidColorBrush)FindResource("UiText")).Color;
            _visibleTool = new(tool, span, muted.Color, surface, text, FitTerminalLine);
            _visibleTool.Update();
        }
    }

    private sealed class VisibleToolOutput(ToolTerminalOutput output, Span span, Color muted, Color surface, Color textColor,
        Action<string> fitLine)
    {
        private readonly List<Span> _rows = [];
        private LineBreak? _trailingBreak;
        public ToolTerminalOutput Output => output;

        public void Update(int? changedLine = null)
        {
            if (changedLine is { } index)
            {
                var inlines = _rows[index].Inlines;
                inlines.Clear();
                Render(inlines, output.Lines[index]);
            }
            if (_trailingBreak is not null)
            {
                span.Inlines.Remove(_trailingBreak);
                _trailingBreak = null;
            }
            for (; _rows.Count < output.Lines.Count;)
            {
                if (_rows.Count > 0)
                    span.Inlines.Add(new LineBreak());
                var row = new Span();
                Render(row.Inlines, output.Lines[_rows.Count]);
                _rows.Add(row);
                span.Inlines.Add(row);
            }
            if (output.Lines.Count > 0 && output.Lines[^1].Terminated)
                span.Inlines.Add(_trailingBreak = new LineBreak());
        }

        private void Render(InlineCollection inlines, ToolTerminalOutput.Line line)
        {
            if (line.Cells.Count == 0) return;
            var text = line.GetText();
            fitLine(text);
            var offset = 0;
            for (var column = 0; column < line.Cells.Count;)
            {
                var start = offset;
                var foreground = line.Cells[column].Foreground;
                do
                {
                    offset += line.Cells[column++].Text?.Length ?? 0;
                } while (column < line.Cells.Count && line.Cells[column].Foreground == foreground);
                if (start == offset) continue;
                var run = new Run(text[start..offset]);
                if (foreground is { } color)
                {
                    // Soften the ANSI palette without losing its hue or making dark colors illegible.
                    var softened = Color.FromRgb(Dim(color.R, muted.R), Dim(color.G, muted.G), Dim(color.B, muted.B));
                    if (VisualScheme.Luminance(surface) > VisualScheme.Luminance(textColor))
                        softened = VisualSchemeResources.ContrastingColor(surface, textColor, softened, 4.5);
                    var brush = new SolidColorBrush(softened);
                    brush.Freeze();
                    run.Foreground = brush;
                }
                inlines.Add(run);
            }
            static byte Dim(byte channel, byte gray) => (byte)((channel * 2 + gray * 2) / 5);
        }
    }
}
