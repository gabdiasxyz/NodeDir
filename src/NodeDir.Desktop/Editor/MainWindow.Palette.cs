using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace NodeDir.Desktop;

public partial class MainWindow
{
    private Point _paletteLocation;

    internal void OpenNodePalette(Point point)
    {
        if (_active is null)
            return;
        _paletteLocation = Editor.ViewportLocation + (Vector)point / Editor.ViewportZoom;
        NodePalette.HorizontalOffset = point.X;
        NodePalette.VerticalOffset = point.Y;
        if (NodeSearch.Text.Length == 0)
            UpdateNodeMatches();
        else
            NodeSearch.Clear();
        NodePalette.IsOpen = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (NodePalette.IsOpen)
            {
                NodeSearch.Focus();
                NodeSearch.Select(0, 0);
            }
        });
    }

    private void SearchNodes(object sender, TextChangedEventArgs e) => UpdateNodeMatches();

    private void UpdateNodeMatches()
    {
        if (NodeMatches is null || NodeSearch is null)
            return;
        var terms = NodeSearch.Text.Split(' ', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        NodeMatches.ItemsSource = NodeRegistry.All.Append(SubnetTemplate.MovePaletteEntry).Append(SubnetTemplate.HasFilesPaletteEntry)
            .Where(node => (_graph.Depth > 0 || node.Id is not (GraphPorts.Input or GraphPorts.Output)) && terms.All(term =>
            node.Name.Contains(term, StringComparison.OrdinalIgnoreCase) ||
            node.Description.Contains(term, StringComparison.OrdinalIgnoreCase))).ToArray();
        NodeMatches.SelectedIndex = NodeMatches.Items.Count == 0 ? -1 : 0;
    }

    private void ChooseNode(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: NodeDefinition node })
            InsertPaletteNode(node);
    }

    private void SelectHoveredNode(object sender, MouseEventArgs e)
    {
        if (sender is ListBoxItem item)
            item.IsSelected = true;
    }

    private void PaletteKey(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape: NodePalette.IsOpen = false; Editor.Focus(); break;
            case Key.Enter:
                if (NodeMatches.SelectedItem is NodeDefinition node)
                    InsertPaletteNode(node);
                break;
            case Key.Up or Key.Down:
                if (NodeMatches.Items.Count > 0)
                {
                    NodeMatches.SelectedIndex = Math.Clamp(NodeMatches.SelectedIndex + (e.Key == Key.Up ? -1 : 1), 0, NodeMatches.Items.Count - 1);
                    NodeMatches.ScrollIntoView(NodeMatches.SelectedItem);
                }
                break;
            default: return;
        }
        e.Handled = true;
    }

    private void InsertPaletteNode(NodeDefinition definition)
    {
        if (_active is null)
            return;
        NodePalette.IsOpen = false;
        var before = CaptureEdit();
        NodeCard? selected;
        if (definition.Id is SubnetTemplate.MovePaletteId or SubnetTemplate.HasFilesPaletteId)
        {
            if (_graph.Depth >= GraphData.MaxSubnetDepth)
                return;
            var template = definition.Id == SubnetTemplate.MovePaletteId ? SubnetTemplate.Move() : SubnetTemplate.HasFiles();
            selected = _graph.AddSaved(template, (Vector)_paletteLocation);
        }
        else if (definition.Id is GraphPorts.Input or GraphPorts.Output)
            selected = CreateBoundary(definition.Id, _paletteLocation);
        else
            selected = _graph.Add(definition.Id, _paletteLocation);
        if (selected is null)
            return;
        Editor.SelectedItem = selected;
        Editor.Focus();
        CommitEdit(before);
    }
}
