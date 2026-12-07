using System.IO;
using System.Windows;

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
            TerminalOutput.Clear();
    }

    private void AppendTerminal(ProjectTab tab, string text)
    {
        tab.TerminalTranscript.Append(text);
        if (_active != tab)
            return;
        TerminalOutput.AppendText(text);
        TerminalOutput.ScrollToEnd();
    }

    private void AppendTerminalLine(ProjectTab tab, string text) => AppendTerminal(tab, text + Environment.NewLine);

    private void ShowTerminal()
    {
        TerminalOutput.Text = _active?.TerminalTranscript.ToString() ?? "";
        TerminalOutput.ScrollToEnd();
    }
}
