using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Nodify;

namespace NodeDir.Desktop;

public partial class MainWindow
{
    private sealed record PaletteRequest(WorkflowGraph Canvas, Point Offset, Point Location, Connector? Wire, NodePort? Output);
    private PaletteRequest? _paletteRequest;
    private readonly DispatcherTimer _paletteRelease = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(20) };
    private PaletteFolder? _paletteFolder;
    private static readonly PaletteBack PaletteBackRow = new();

    private void ConfigureNodePalette()
    {
        _paletteRelease.Tick += (_, _) => TryShowNodePalette();
        NodePalette.Closed += (_, _) =>
        {
            if (!NodePalette.IsOpen && !_paletteRelease.IsEnabled)
            {
                CancelPaletteWire();
                _paletteRequest = null;
            }
        };
        Deactivated += (_, _) => CancelDeferredPalette();
        Closed += (_, _) => CancelDeferredPalette();
    }

    internal void OpenNodePalette(Point point)
    {
        if (_active is null || _running || NodePalette.IsOpen || _paletteRequest is not null)
            return;
        var wire = _pendingWire;
        var output = wire is { IsPendingConnection: true, DataContext: NodePort { IsOutput: true } port } &&
            OwnsOutput(_graph, port) ? port : null;
        // A drag already in progress must not complete on mouse-up while opening the palette.
        // Resume the visual once the popup can safely take capture.
        if (output is null || wire!.IsMouseCaptured)
            CancelPendingWire();
        _paletteRequest = new(_graph, point, Editor.ViewportLocation + (Vector)point / Editor.ViewportZoom,
            output is null ? null : wire, output);
        TryShowNodePalette();
    }

    private void TryShowNodePalette()
    {
        if (_paletteRequest is not { } request || request.Canvas != _graph || _running)
        {
            CancelDeferredPalette();
            return;
        }
        // A StaysOpen=False Popup competes with Nodify for mouse capture. Wait until the
        // current press has ended and the editor has processed its release before opening it.
        if (IsMouseButtonDown())
        {
            _paletteRelease.Start();
            return;
        }
        _paletteRelease.Stop();
        if (Editor.IsMouseCaptureWithin || Editor.IsDragging || Editor.IsSelecting || Editor.IsPanning ||
            Editor.IsCutting || Editor.IsPushingItems || _dragEdit is not null)
        {
            CancelDeferredPalette();
            return;
        }
        if (request.Wire is { } wire && request.Output is { } output && OwnsOutput(_graph, output) &&
            ReferenceEquals(wire.DataContext, output))
        {
            if (!wire.IsPendingConnection)
                wire.BeginConnecting();
            if (wire.IsPendingConnection)
                wire.UpdatePendingConnection(request.Location);
        }
        NodePalette.HorizontalOffset = request.Offset.X;
        NodePalette.VerticalOffset = request.Offset.Y;
        _paletteFolder = null;
        if (NodeSearch.Text.Length == 0)
            UpdateNodeMatches();
        else
            NodeSearch.Clear();
        NodePalette.IsOpen = true;
        // Let the opening key finish routing before passing focus to the popup.
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (NodePalette.IsOpen && ReferenceEquals(request, _paletteRequest))
            {
                // Leave the editor via a canvas focus target so Nodify doesn't take focus back from search.
                if (Editor.IsKeyboardFocusWithin)
                    FocusCanvasNode(Editor.SelectedItem as NodeCard);
                Keyboard.Focus(NodeSearch);
                NodeSearch.Select(0, 0);
            }
        });
    }

    private static bool IsMouseButtonDown() => Mouse.LeftButton == MouseButtonState.Pressed ||
        Mouse.RightButton == MouseButtonState.Pressed || Mouse.MiddleButton == MouseButtonState.Pressed ||
        // Once the connector releases capture outside the window, WPF may no longer report mouse state.
        (Mouse.PrimaryDevice.ActiveSource is null &&
            (GetAsyncKeyState(0x01 /* VK_LBUTTON */) < 0 || GetAsyncKeyState(0x02 /* VK_RBUTTON */) < 0 ||
                GetAsyncKeyState(0x04 /* VK_MBUTTON */) < 0));

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern short GetAsyncKeyState(int key);

    private bool CancelDeferredPalette()
    {
        _paletteRelease.Stop();
        if (NodePalette.IsOpen || _paletteRequest is null)
            return false;
        CancelPaletteWire();
        _paletteRequest = null;
        return true;
    }

    private void CloseNodePalette()
    {
        _paletteRelease.Stop();
        CancelPaletteWire();
        _paletteRequest = null;
        NodePalette.IsOpen = false;
    }

    private void CancelPaletteWire()
    {
        if (_paletteRequest?.Wire is { } wire && ReferenceEquals(wire, _pendingWire))
            CancelPendingWire();
    }

    private void SearchNodes(object sender, TextChangedEventArgs e) => UpdateNodeMatches();

    private void UpdateNodeMatches(PaletteFolder? returnTo = null)
    {
        if (NodeMatches is null || NodeSearch is null)
            return;
        var terms = NodeSearch.Text.Split(' ', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (terms.Length > 0)
        {
            NodeMatches.ItemsSource = NodePaletteCatalog.Nodes.Where(node => IsAvailable(node) && terms.All(term =>
                node.Name.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                node.Description.Contains(term, StringComparison.OrdinalIgnoreCase))).ToArray();
            NodeMatches.SelectedIndex = NodeMatches.Items.Count == 0 ? -1 : 0;
        }
        else if (_paletteFolder is { } folder)
        {
            NodeMatches.ItemsSource = new object[] { PaletteBackRow }.Concat(folder.Nodes.Where(IsAvailable)).ToArray();
            NodeMatches.SelectedIndex = 1;
            NodeMatches.ScrollIntoView(PaletteBackRow);
            return;
        }
        else
        {
            NodeMatches.ItemsSource = NodePaletteCatalog.Folders.Where(folder => folder.Nodes.Any(IsAvailable)).ToArray();
            NodeMatches.SelectedIndex = returnTo is null ? 0 : NodeMatches.Items.IndexOf(returnTo);
        }
        if (NodeMatches.SelectedItem is { } selected)
            NodeMatches.ScrollIntoView(selected);
    }

    private bool IsAvailable(NodeDefinition node) => _graph.Depth > 0 || node.Id is not (GraphPorts.Input or GraphPorts.Output);

    private void ChoosePaletteRow(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement row)
            ActivatePaletteRow(row.DataContext);
    }

    private void ActivatePaletteRow(object? row)
    {
        switch (row)
        {
            case PaletteFolder folder:
                _paletteFolder = folder;
                UpdateNodeMatches();
                break;
            case PaletteBack:
                ReturnToPaletteFolders();
                break;
            case NodeDefinition node:
                InsertPaletteNode(node);
                break;
        }
    }

    private void ReturnToPaletteFolders()
    {
        var folder = _paletteFolder;
        _paletteFolder = null;
        UpdateNodeMatches(folder);
    }

    private void SelectHoveredPaletteRow(object sender, MouseEventArgs e)
    {
        if (sender is ListBoxItem item)
            item.IsSelected = true;
    }

    private void PaletteKey(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape when NodeSearch.Text.Length > 0:
                NodeSearch.Clear();
                break;
            case Key.Back when _paletteFolder is not null && NodeSearch.Text.Length == 0:
            case Key.Escape when _paletteFolder is not null:
                ReturnToPaletteFolders();
                break;
            case Key.Escape:
                CloseNodePalette();
                FocusCanvasNode(Editor.SelectedItem as NodeCard);
                break;
            case Key.Enter:
                ActivatePaletteRow(NodeMatches.SelectedItem);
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
        if (_active is null || _paletteRequest is not { } request || request.Canvas != _graph)
            return;
        CloseNodePalette();
        var before = CaptureEdit();
        NodeCard? selected;
        if (definition.Id is SubnetTemplate.MovePaletteId or SubnetTemplate.HasFilesPaletteId or SubnetTemplate.FindDuplicatesPaletteId or SubnetTemplate.GoRecursivePaletteId)
        {
            if (_graph.Depth >= GraphData.MaxSubnetDepth)
                return;
            var template = definition.Id switch
            {
                SubnetTemplate.MovePaletteId => SubnetTemplate.Move(),
                SubnetTemplate.HasFilesPaletteId => SubnetTemplate.HasFiles(),
                SubnetTemplate.FindDuplicatesPaletteId => SubnetTemplate.FindDuplicates(),
                _ => SubnetTemplate.GoRecursive()
            };
            try { selected = _graph.AddSaved(template, (Vector)request.Location); }
            catch (System.IO.InvalidDataException error) { ReportError("Add Node", error); return; }
        }
        else if (definition.Id is NodePaletteCatalog.ForEachFile or NodePaletteCatalog.ForEachGroup or NodePaletteCatalog.ForLoop)
        {
            try { selected = _graph.AddLoop(definition.Id, request.Location); }
            catch (System.IO.InvalidDataException error) { ReportError("Add Node", error); return; }
        }
        else if (definition.Id is GraphPorts.Input or GraphPorts.Output)
            selected = CreateBoundary(definition.Id, request.Location);
        else
            selected = _graph.Add(definition.Id, request.Location);
        if (selected is null)
            return;
        if (request.Output is { } output && selected.Inputs.FirstOrDefault(input => _graph.CanConnect(output, input)) is { } target)
            _graph.Connect(output, target);
        Editor.SelectedItem = selected;
        FocusCanvasNode(selected);
        CommitEdit(before);
    }

    private void FocusCanvasNode(NodeCard? node)
    {
        Editor.UpdateLayout();
        var container = node is null ? null : Editor.ItemContainerGenerator.ContainerFromItem(node) as UIElement;
        Editor.FocusWithoutNavigation(container ?? Editor);
    }
}
