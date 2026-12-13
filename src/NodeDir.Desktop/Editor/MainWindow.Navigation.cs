using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace NodeDir.Desktop;

public partial class MainWindow
{
    private NodeCard[] _findMatches = [];
    private int _findIndex;
    private INotifyCollectionChanged? _findNodes;

    private bool CanFindNode => _active is not null && Editor.IsEnabled && _dragEdit is null &&
        !Editor.IsDragging && !Editor.IsSelecting && !Editor.IsPanning && !Editor.IsMouseCaptureWithin &&
        !Editor.IsCutting && !Editor.IsPushingItems && _pendingWire is null && _paletteRequest is null && !NodePalette.IsOpen;

    private void ShowFindNode()
    {
        if (!CanFindNode)
            return;
        if (_findNodes is null)
        {
            _findNodes = _graph.Nodes;
            _findNodes.CollectionChanged += FindNodesChanged;
            FindNodeBar.Visibility = Visibility.Visible;
            FindPrevious.IsEnabled = FindNext.IsEnabled = false;
        }
        FindNodeQuery.Focus();
        FindNodeQuery.SelectAll();
    }

    private void FindCanvasChanged(object sender, DependencyPropertyChangedEventArgs e) => CloseFindNode();
    private void FindNodesChanged(object? sender, NotifyCollectionChangedEventArgs e) => CloseFindNode();
    private void DismissFindNode(object sender, RoutedEventArgs e) => CloseFindNode(restoreFocus: true);

    private void CloseFindNode(bool restoreFocus = false)
    {
        if (_findNodes is null)
            return;
        _findNodes.CollectionChanged -= FindNodesChanged;
        _findNodes = null;
        if (restoreFocus)
            Editor.FocusWithoutNavigation(Editor);
        FindNodeBar.Visibility = Visibility.Collapsed;
        FindNodeQuery.Clear();
        FindNodeStatus.Text = "";
        _findMatches = [];
    }

    private bool HandleFindNodeKey(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None &&
            (FindNodeBar.IsKeyboardFocusWithin || (Editor.IsKeyboardFocusWithin && CanFindNode &&
                e.OriginalSource is not (System.Windows.Controls.Primitives.TextBoxBase or ComboBox))))
            CloseFindNode(restoreFocus: true);
        else if (FindNodeQuery.IsKeyboardFocused && e.Key == Key.Enter && Keyboard.Modifiers is ModifierKeys.None or ModifierKeys.Shift)
            RevealMatch(Keyboard.Modifiers == ModifierKeys.Shift ? -1 : 1);
        else
            return false;
        e.Handled = true;
        return true;
    }

    private void FindNodeTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_findNodes is null)
            return;
        var query = FindNodeQuery.Text.Trim();
        _findMatches = query.Length == 0 ? [] : _graph.Nodes.Where(node =>
            node.Definition.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        FindPrevious.IsEnabled = FindNext.IsEnabled = _findMatches.Length > 0;
        FindNodeStatus.Text = query.Length == 0 ? "" : "No results";
        _findIndex = 0;
        RevealMatch(0);
    }

    private void StepFindNode(object sender, RoutedEventArgs e)
    {
        FindNodeQuery.Focus();
        RevealMatch(sender == FindPrevious ? -1 : 1);
    }

    private void RevealMatch(int step)
    {
        if (_findMatches.Length == 0 || !CanFindNode)
            return;
        _findIndex = (_findIndex + step + _findMatches.Length) % _findMatches.Length;
        FindNodeStatus.Text = $"{_findIndex + 1} of {_findMatches.Length}";
        var node = _findMatches[_findIndex];
        _selectedLinks.Clear();
        // Reassigning the primary item alone leaves any secondary selections intact.
        if (_selectedNodes.Count > 1)
            _selectedNodes.Clear();
        Editor.SelectedItem = node;
        Editor.UpdateLayout();
        if (Editor.ItemContainerGenerator.ContainerFromItem(node) is FrameworkElement card)
            Editor.ViewportLocation = node.Location + new Vector(
                (card.ActualWidth - Editor.ActualWidth / Editor.ViewportZoom) / 2,
                (card.ActualHeight - Editor.ActualHeight / Editor.ViewportZoom) / 2);
    }
}
