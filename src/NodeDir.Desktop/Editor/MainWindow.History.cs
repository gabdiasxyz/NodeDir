using System.Collections.Specialized;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace NodeDir.Desktop;

public partial class MainWindow
{
    private int _undoDepth = 5;
    private WorkflowGraph? _boundCanvas;
    private TextBox? _editingText;
    private bool _applyingSavedPaths;
    private DragEdit? _dragEdit;

    public ICommand StartDragCommand { get; }
    public ICommand FinishDragCommand { get; }
    internal Func<IInputElement, Point> ResizePointerPosition { get; init; } = Mouse.GetPosition;

    // These identities only match the live view to rebuilt snapshots; they are not saved to disk.
    // Key by reference so recreating a wire between the same ports does not inherit its identity.
    private static readonly ConditionalWeakTable<NodeLink, object> HistoryLinkIds = new();
    private sealed record HistorySnapshot(GraphData Data, Guid[] NodeIds, object[] LinkIds, Guid Revision, Guid ImportContext);
    private sealed record DragEdit(HistorySnapshot? Before, (NodeCard Node, Point Location)[] Positions,
        Thumb? ResizeHandle = null, NodeCard? ResizeNode = null, double WidthBefore = 0, double ResizeStartX = 0);

    private HistorySnapshot? CaptureEdit() => _undoDepth > 0 && _active is { } tab
        ? CaptureHistory(tab) : null;

    private static HistorySnapshot CaptureHistory(ProjectTab tab) => new(
        tab.Graph.CaptureHistoryData(tab.Undo.LastOrDefault()?.Data ?? tab.Redo.LastOrDefault()?.Data),
        HistoryNodes(tab.Graph).Select(node => node.HistoryId).ToArray(),
        HistoryLinks(tab.Graph).Select(HistoryLinkIds.GetOrCreateValue).ToArray(), tab.Revision, tab.ImportContext);

    private static IEnumerable<NodeLink> HistoryLinks(WorkflowGraph graph) => graph.Links.Concat(
        HistoryNodes(graph).Where(node => node.Network is not null).SelectMany(node => node.Network!.Links));

    private static IEnumerable<NodeCard> HistoryNodes(WorkflowGraph graph)
    {
        foreach (var node in graph.Nodes)
        {
            yield return node;
            if (node.Network is { } child)
                foreach (var nested in HistoryNodes(child))
                    yield return nested;
        }
    }

    private void CommitEdit(HistorySnapshot? before)
    {
        StopWatcherForEdit();
        _editingText = null;
        RecordEdit(before);
        GraphEdited();
    }

    private void RecordEdit(HistorySnapshot? before)
    {
        if (_active is not { } tab)
            return;
        tab.Revision = Guid.NewGuid();
        if (before is not null && _undoDepth > 0)
            tab.Undo.Add(before);
        TrimHistory(tab.Undo);
        tab.Redo.Clear();
        UpdateHistoryMenu();
    }

    private void SetUndoDepth(int depth)
    {
        _undoDepth = depth;
        ResetEditGrouping();
        foreach (var tab in _projects)
        {
            TrimHistory(tab.Undo);
            TrimHistory(tab.Redo);
        }
        UpdateHistoryMenu();
    }

    private void TrimHistory(List<HistorySnapshot> entries)
    {
        if (entries.Count > _undoDepth)
            entries.RemoveRange(0, entries.Count - _undoDepth);
    }

    private static List<HistorySnapshot> RebaseHistory(List<HistorySnapshot> entries, string sourceFolder, string targetFolder)
    {
        var rebased = new List<HistorySnapshot>(entries.Count);
        foreach (var entry in entries)
        {
            try
            {
                rebased.Add(entry with { Data = Core.ProjectFile.ResolveWorkingPaths(entry.Data, sourceFolder, targetBase: targetFolder) });
            }
            catch (Exception error) when (IsDocumentError(error) || error is FormatException)
            {
                // Keep the valid snapshots on either side of an unsafe snapshot, but never
                // replay the unsafe one under a different base. The save reports the omission.
            }
        }
        return rebased;
    }

    private void ApplyRebasedHistory(ProjectTab tab, List<HistorySnapshot> undo, List<HistorySnapshot> redo)
    {
        var omitted = tab.Undo.Count != undo.Count || tab.Redo.Count != redo.Count;
        tab.Undo.Clear();
        tab.Undo.AddRange(undo);
        tab.Redo.Clear();
        tab.Redo.AddRange(redo);
        if (tab == _active)
            ResetEditGrouping();
        UpdateHistoryMenu();
        if (omitted)
            ReportNotices("Save Project", [new(NoticeSeverity.Warning,
                "Some Undo or Redo steps were skipped because their paths or settings could not be carried to the new project folder.")]);
    }

    private void UpdateHistoryMenu()
    {
        UndoMenu.IsEnabled = _active is { Undo.Count: > 0 };
        RedoMenu.IsEnabled = _active is { Redo.Count: > 0 };
    }

    private void RestoreHistory(bool redo)
    {
        if (_active is not { } tab || _dragEdit is not null)
            return;
        var source = redo ? tab.Redo : tab.Undo;
        var destination = redo ? tab.Undo : tab.Redo;
        if (source.Count == 0)
            return;

        // Recreate the live graph without the file validator (which can reject unfinished literals).
        var target = source[^1];
        var graph = new WorkflowGraph();
        target.Data.Insert(graph, default);
        foreach (var (node, id) in HistoryNodes(graph).Zip(target.NodeIds))
            node.HistoryId = id;
        // Wire order binds IDs to this one snapshot; selection is matched by ID, not index.
        foreach (var (link, id) in HistoryLinks(graph).Zip(target.LinkIds))
            HistoryLinkIds.Add(link, id);

        destination.Add(CaptureHistory(tab));
        TrimHistory(destination);
        source.RemoveAt(source.Count - 1);
        // A pending autosave from the earlier edit must not save a history operation.
        _autosaveSuppressed.Add(tab);

        var viewport = Editor.ViewportLocation;
        var zoom = Editor.ViewportZoom;
        var selection = OrderedSelection().Select(node => node.HistoryId).ToArray();
        var selectedLinks = _selectedLinks.OfType<NodeLink>().ToHashSet<NodeLink>(ReferenceEqualityComparer.Instance);
        var linkSelection = tab.Canvas.Links.Where(selectedLinks.Contains).Select(HistoryLinkIds.GetOrCreateValue).ToHashSet();
        var frames = tab.Subnets.ToArray();
        StopWatcherForEdit();
        tab.Graph = graph;
        tab.Revision = target.Revision;
        // History must not implicitly authorize evaluation across a file import.
        if (tab.ImportContext != target.ImportContext)
            tab.PreviewAuthorized = false;
        tab.ImportContext = target.ImportContext;
        tab.Subnets.Clear();
        foreach (var frame in frames)
        {
            if (tab.Canvas.Nodes.FirstOrDefault(node => node.HistoryId == frame.Subnet.HistoryId && node.Network is not null) is not { } subnet)
            {
                viewport = frame.Viewport;
                zoom = frame.Zoom;
                break;
            }
            tab.Subnets.Add(frame with { Parent = tab.Canvas, Subnet = subnet });
        }
        tab.Selection = [];
        tab.LinkSelection = [];
        tab.UpdateDirty();
        // Restoring an edit invalidates results but must not initiate filesystem reads.
        _refresh.Stop();
        InvalidatePreview();
        var byId = tab.Canvas.Nodes.ToDictionary(node => node.HistoryId);
        var surviving = selection.Select(id => byId.GetValueOrDefault(id)).OfType<NodeCard>().ToArray();
        var survivingLinks = linkSelection.Count == 0 ? [] : tab.Canvas.Links
            .Where(link => linkSelection.Contains(HistoryLinkIds.GetOrCreateValue(link))).ToArray();
        RestoreCanvas(surviving, survivingLinks, viewport, zoom);
        UpdateSubnetNavigation();
        ShowPreview();
        Editor.Focus();
    }

    private NodeCard[] OrderedSelection() => _selectionOrder.Count > 0 ? _selectionOrder.ToArray() : SelectedNodes();

    private void RestoreCanvas(NodeCard[] nodes, NodeLink[] links, Point viewport, double zoom)
    {
        ResetEditGrouping();
        _switching = true;
        try
        {
            _selectionOrder.Clear();
            _selectedNodes.Clear();
            _selectedLinks.Clear();
            BindCanvas();
            foreach (var node in nodes.Where(_graph.Nodes.Contains))
            {
                _selectedNodes.Add(node);
                _selectionOrder.Add(node);
            }
            if (_selectionOrder.Count == 1 && Editor.SelectedItem is null)
                Editor.SelectedItem = _selectionOrder[0];
            foreach (var link in links.Where(_graph.Links.Contains))
                _selectedLinks.Add(link);
            Editor.ViewportZoom = zoom;
            Editor.ViewportLocation = viewport;
        }
        finally { _switching = false; }
    }

    private void BindCanvas()
    {
        CloseNodePalette();
        CancelPendingWire();
        if (_boundCanvas is not null)
        {
            _boundCanvas.SettingChanging -= BeforeSettingEdit;
            ((INotifyCollectionChanged)_boundCanvas.Nodes).CollectionChanged -= CheckPendingOutput;
        }
        _boundCanvas = _graph;
        _boundCanvas.SettingChanging += BeforeSettingEdit;
        ((INotifyCollectionChanged)_boundCanvas.Nodes).CollectionChanged += CheckPendingOutput;
        DataContext = _boundCanvas;
        LoopOutlines.Bind(Editor, _boundCanvas);
        UpdateHistoryMenu();
    }

    private void BeforeSettingEdit(object? sender, NodeField? field)
    {
        if (_running || _switching || _applyingSavedPaths || _active is null)
            return;
        StopWatcherForEdit();
        var text = field is not null && Keyboard.FocusedElement is TextBox candidate && ReferenceEquals(candidate.DataContext, field)
            ? candidate : null;
        if (text is not null && ReferenceEquals(text, _editingText))
        {
            // A save can finish while this focused edit continues. Advance the dirty revision
            // without splitting the gesture into more undo steps.
            _active.Revision = Guid.NewGuid();
            return;
        }
        RecordEdit(CaptureEdit());
        _editingText = text;
    }

    private void EndTextEdit(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (ReferenceEquals(e.OldFocus, _editingText))
            _editingText = null;
    }

    private void ResetEditGrouping()
    {
        _editingText = null;
        _dragEdit?.ResizeNode?.CancelWidthPreview();
        _dragEdit = null;
    }

    private void NodeResizeStarted(object sender, DragStartedEventArgs e)
    {
        e.Handled = true;
        if (_running || _switching || CloseEditsLocked || _active is null || _dragEdit is not null ||
            sender is not Thumb { DataContext: NodeCard node } handle || !_graph.Nodes.Contains(node))
            return;
        _editingText = null;
        _dragEdit = new(CaptureEdit(), [], handle, node, node.Width, ResizePointerGraphX());
    }

    // The Thumb moves as the card widens. Sample against the editor, not the Thumb's last layout.
    private double ResizePointerGraphX() => Editor.ViewportLocation.X + ResizePointerPosition(Editor).X / Editor.ViewportZoom;

    private void NodeResizeDelta(object sender, DragDeltaEventArgs e)
    {
        e.Handled = true;
        if (_dragEdit is { ResizeNode: { } node } edit && ReferenceEquals(edit.ResizeHandle, sender) && _graph.Nodes.Contains(node))
            node.PreviewWidth(edit.WidthBefore + (ResizePointerGraphX() - edit.ResizeStartX));
    }

    private void NodeResizeCompleted(object sender, DragCompletedEventArgs e)
    {
        e.Handled = true;
        if (_dragEdit is not { ResizeNode: { } node } edit || !ReferenceEquals(edit.ResizeHandle, sender))
            return;
        _dragEdit = null;
        if (e.Canceled || !_graph.Nodes.Contains(node))
            node.CancelWidthPreview();
        else
        {
            node.PreviewWidth(edit.WidthBefore + (ResizePointerGraphX() - edit.ResizeStartX));
            if (node.CommitWidthPreview())
            {
                RecordEdit(edit.Before);
                MarkDirty();
            }
        }
    }

    private void StartDrag()
    {
        if (_running || _switching || _active is null || _dragEdit is not null)
            return;
        _editingText = null;
        _dragEdit = new(CaptureEdit(), _graph.Nodes.Select(node => (node, node.Location)).ToArray());
    }

    private void FinishDrag()
    {
        if (_dragEdit?.ResizeHandle is not null)
            return;
        var drag = _dragEdit;
        _dragEdit = null;
        if (drag is not null && drag.Positions.Any(position => position.Node.Location != position.Location))
        {
            RecordEdit(drag.Before);
            MarkDirty();
        }
    }
}
