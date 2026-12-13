using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;

namespace NodeDir.Desktop;

public partial class MainWindow
{
    private const string ProjectFilter = "NodeDir project (*.ndir)|*.ndir";
    private readonly ObservableCollection<ProjectTab> _projects = [];
    private readonly ObservableCollection<object> _selectedNodes = [];
    private readonly ObservableCollection<object> _selectedLinks = [];
    private readonly DispatcherTimer _autosave = new();
    private readonly HashSet<ProjectTab> _autosaveSuppressed = [];
    private bool _autosaveDueAfterCloseDecision;
    private bool _confirmingClose;
    private ProjectTab? _active;
    private int _nextUntitled = 2;
    private (GraphData Data, string SourceFolder, bool HasParentFields, HashSet<string> WiredDefaults)? _clipboard;

    private void ConfigureWorkspace()
    {
        Editor.SelectedItems = _selectedNodes;
        Editor.SelectedConnections = _selectedLinks;
        ConfigureWireMarquee();
        ProjectTabs.ItemsSource = _projects;
        _autosave.Tick += (_, _) => AutosaveDue();
        Closing += CloseWindowWithDebug;
        Closed += (_, _) =>
        {
            _autosaveDueAfterCloseDecision = false;
            _autosave.Stop();
        };
        UpdateShortcutLabels();
    }

    private void AutosaveDue()
    {
        // Modal dialogs pump the dispatcher, but must not write before the user's decision.
        if (_confirmingClose || _closingDebug)
        {
            _autosaveDueAfterCloseDecision = true;
            return;
        }
        if ((_openingAdministratorProject && _administratorTransferTab is null) || _projects.Any(tab => tab.DebugPending))
            return;
        _autosaveDueAfterCloseDecision = false;
        if (_administratorTransferTab is not { Dirty: true })
            _autosave.Stop();
        if (_runElevation.IsElevated)
            return; // Do not perform automatic filesystem writes in the administrator editor.
        foreach (var tab in _projects.Where(t => t != _administratorTransferTab && !t.Closing && t.Dirty && t.Options.Autosave && t.Path is not null &&
                     !_autosaveSuppressed.Contains(t)).ToArray())
            SaveProject(tab, reportError: false);
    }

    private void ResumeAutosaveAfterCloseDecision()
    {
        if (!_autosaveDueAfterCloseDecision || _confirmingClose || _closingDebug)
            return;
        // Let the caller remove accepted tabs or mark them Closing before checking eligibility again.
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (_autosaveDueAfterCloseDecision)
                AutosaveDue();
        }, DispatcherPriority.Background);
    }

    private void AddProject(ProjectTab tab)
    {
        tab.MarkSaved(tab.Name);
        _projects.Add(tab);
        ProjectTabs.SelectedItem = tab;
        ProjectTabs.ScrollIntoView(tab);
    }

    private void SwitchProject(object sender, SelectionChangedEventArgs e)
    {
        if (e.Source != ProjectTabs || _switching)
            return;
        if (_active is not null)
        {
            _active.Selection = _selectionOrder.ToArray();
            if (_active.Selection.Length == 0 && LastSelectedNode is { } selected)
                _active.Selection = [selected];
            _active.Viewport = Editor.ViewportLocation;
            _active.Zoom = Editor.ViewportZoom;
            _active.Visited = true;
        }
        ResetEditGrouping();
        _switching = true;
        try
        {
            _active = ProjectTabs.SelectedItem as ProjectTab;
            _selectionOrder.Clear();
            _selectedNodes.Clear();
            _selectedLinks.Clear();
            BindCanvas();
            if (_active is { } current)
            {
                foreach (var node in current.Selection.Where(current.Canvas.Nodes.Contains))
                {
                    _selectedNodes.Add(node);
                    _selectionOrder.Add(node);
                }
                if (current.Selection.Length == 1 && Editor.SelectedItem is null)
                    Editor.SelectedItem = current.Selection[0];
            }
            Editor.ViewportZoom = _active?.Zoom ?? 1;
            Editor.ViewportLocation = _active?.Viewport ?? default;
        }
        finally { _switching = false; }
        ReloadProjectMenu.IsEnabled = _active?.Path is not null;
        UpdateSubnetNavigation();
        InvalidatePreview();
        ShowTerminal();

        QueueAutomaticPreview();
        ShowPreview();
        if (IsLoaded && _active is { Visited: false, Options.FitOnOpen: true } tab)
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => { if (_active == tab) FitOnOpen(); });
    }

    private void FitOnOpen()
    {
        if (_active?.Options.FitOnOpen == true && Editor.ActualWidth > 0)
            Editor.FitToScreen();
    }

    private void OpenProjects()
    {
        var dialog = new OpenFileDialog { Filter = ProjectFilter, Multiselect = true };
        if (dialog.ShowDialog(this) == true)
            OpenProjects(dialog.FileNames);
    }

    internal void OpenProjects(IEnumerable<string> paths)
    {
        var failures = new List<string>();
        foreach (var path in paths)
        {
            try { OpenProject(path); }
            catch (Exception error) when (IsDocumentError(error))
            {
                failures.Add($"Could not open {Path.GetFileName(path)}: {error.Message}");
            }
        }
        ReportErrors("Open Project", failures);
    }

    internal void OpenProject(string path)
    {
        path = Core.ProjectFile.NormalizeProjectPath(path);
        if (FindProject(path) is { } existing)
        {
            ProjectTabs.SelectedItem = existing;
            return;
        }
        AddProject(LoadProjectTab(path));
    }

    private static ProjectTab LoadProjectTab(string path)
    {
        using var document = OpenProjectRead(path);
        return LoadProjectTab(path, ReadFingerprint(document));
    }

    private static ProjectTab LoadProjectTab(string path, string fingerprint)
    {
        var (graph, options) = ProjectFile.Load(path, out var subnetExport);
        return new ProjectTab(Path.GetFileNameWithoutExtension(path), graph)
            { Path = path, SavedFingerprint = fingerprint, Options = options, IsSubnetExport = subnetExport, PreviewAuthorized = false };
    }

    // Keep the same file readable and stable while the project loader validates it by path.
    private static FileStream OpenProjectRead(string path) => File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);

    private static string ReadFingerprint(Stream document) => Convert.ToHexString(SHA256.HashData(document));

    private void ReloadProject()
    {
        const string title = "Reload Project";
        if (_active is not { Path: { } path } tab || _confirmingClose || _openingAdministratorProject ||
            _confirmingAdministratorRun || _confirmingRunTool || _openWithPrompt.CurrentCount == 0 || _awaitingRunConsent)
            return;
        if (tab.Watcher is not null)
        {
            ReportError(title, "Stop Watch before reloading the project.");
            return;
        }
        if (tab.Journal is not null || tab.DebugPending || tab.DebugRestoring)
        {
            ReportError(title, "Disable Debug Mode before reloading the project.");
            return;
        }
        if (tab.Dirty || PendingFocusedFieldEdit() is not null)
        {
            ReportError(title, "This project has unsaved changes. Undo them before reloading, or use Save Project As to keep them in a copy and reopen the original.");
            return;
        }

        ProjectTab loaded;
        try
        {
            using var document = OpenProjectRead(path);
            var fingerprint = ReadFingerprint(document);
            if (!tab.OriginalMissing && fingerprint == tab.SavedFingerprint)
                return;
            loaded = LoadProjectTab(path, fingerprint);
        }
        catch (Exception error) when (IsDocumentError(error) || error is FormatException)
        {
            if (error is FileNotFoundException or DirectoryNotFoundException) tab.OriginalMissing = true;
            ReportError(title, $"Could not reload {Path.GetFileName(path)}: {error.Message}");
            return;
        }

        var root = tab.Subnets.FirstOrDefault();
        var viewport = root?.Viewport ?? Editor.ViewportLocation;
        var zoom = root?.Zoom ?? Editor.ViewportZoom;
        tab.Graph = loaded.Graph;
        tab.Options = loaded.Options;
        tab.IsSubnetExport = loaded.IsSubnetExport;
        tab.SavedFingerprint = loaded.SavedFingerprint;
        tab.OriginalMissing = false;
        tab.PreviewAuthorized = false;
        tab.Revision = Guid.NewGuid();
        tab.ImportContext = Guid.NewGuid();
        tab.Undo.Clear();
        tab.Redo.Clear();
        tab.Subnets.Clear();
        tab.Selection = [];
        tab.SaveError = tab.DebugError = tab.WatchError = tab.WatchSummary = null;
        tab.TerminalTranscript.Clear();
        tab.MarkSaved(tab.Name);
        _autosaveSuppressed.Remove(tab);
        _refresh.Stop();
        InvalidatePreview();
        ShowCanvas(null, viewport, zoom);
        ShowTerminal();
    }

    private ProjectTab? FindProject(string path) => _projects.FirstOrDefault(t =>
        string.Equals(t.Path, path, StringComparison.OrdinalIgnoreCase));

    private bool SaveProject(ProjectTab tab, bool saveAs = false, bool reportError = true)
    {
        if (tab == _administratorTransferTab)
            return false;
        if (_projects.Any(project => project.DebugPending))
        {
            if (reportError) ReportErrors("Save Project", ["Undo pending Debug Mode file operations before saving."]);
            return false;
        }
        var path = tab.Path;
        if (saveAs || path is null)
        {
            var dialog = new SaveFileDialog { Filter = ProjectFilter, DefaultExt = ".ndir", AddExtension = true,
                FileName = tab.Name, OverwritePrompt = true };
            if (_showDestinationFileDialog(dialog) != true)
                return false;
            path = dialog.FileName;
        }
        try
        {
            path = Core.ProjectFile.NormalizeProjectPath(path);
            if (!string.Equals(Path.GetExtension(path), ".ndir", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Project files must use the .ndir extension.");
            if (FindProject(path) is { } existing && existing != tab)
                throw new InvalidDataException("That project is already open in another tab.");
            var sameSlot = tab.Path is { } originalPath &&
                (string.Equals(path, originalPath, StringComparison.OrdinalIgnoreCase) ||
                    Core.ProjectFile.IsSameNormalizedProjectSlot(path, originalPath));
            if (sameSlot) path = tab.Path!;
            var previousFolder = ProjectFolder(tab);
            var targetFolder = Path.GetDirectoryName(path)!;
            var moving = !string.Equals(previousFolder, targetFolder, StringComparison.OrdinalIgnoreCase);
            var undo = moving ? RebaseHistory(tab.Undo, previousFolder, targetFolder) : null;
            var redo = moving ? RebaseHistory(tab.Redo, previousFolder, targetFolder) : null;
            GraphData working = null!;
            // Use the project writer's lock so cooperating processes cannot update the
            // slot between the stale check, save, and capture of the new fingerprint.
            Core.ProjectFile.WithNormalizedWriteLock(path, () =>
            {
                var mode = Core.ProjectSaveMode.CreateOrOverwrite;
                if (sameSlot)
                {
                    if (!tab.OriginalMissing)
                    {
                        try
                        {
                            using var document = OpenProjectRead(path);
                            if (ReadFingerprint(document) != tab.SavedFingerprint)
                                throw new IOException("The project file changed outside NodeDir. Use Reload Project or save a copy with Save Project As.");
                        }
                        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
                        {
                            tab.OriginalMissing = true;
                        }
                    }
                    if (tab.OriginalMissing && !saveAs)
                        throw new IOException("The original project is missing or has been replaced. Use Save Project As to recover it, or Reload Project if it has returned.");
                    mode = tab.OriginalMissing ? Core.ProjectSaveMode.CreateNew : Core.ProjectSaveMode.ReplaceExisting;
                }
                working = Core.ProjectFile.Save(path, tab.Graph.CaptureData(), tab.Options, previousFolder,
                    preserveAlias: mode == Core.ProjectSaveMode.ReplaceExisting, subnetExport: tab.IsSubnetExport,
                    mode, out var fingerprint);
                tab.SavedFingerprint = fingerprint;
                tab.OriginalMissing = false;
            });
            if (undo is not null && redo is not null)
            {
                _applyingSavedPaths = true;
                try { working.ApplyWorkingPaths(tab.Graph); }
                finally { _applyingSavedPaths = false; }
                ApplyRebasedHistory(tab, undo, redo);
            }
            tab.SaveError = null;
            tab.Path = path;
            tab.MarkSaved(Path.GetFileNameWithoutExtension(path));
            _autosaveSuppressed.Remove(tab);
            if (tab == _active)
            {
                ReloadProjectMenu.IsEnabled = true;
                ShowPreview();
            }
            return true;
        }
        catch (Exception error) when (IsDocumentError(error))
        {
            if (reportError)
                ReportError("Save Project", error);
            else
            {
                tab.SaveError = $"Autosave failed ({tab.Name}): {error.Message}";
                if (tab == _active)
                    ShowPreview();
            }
            return false;
        }
    }

    private static bool IsDocumentError(Exception error) => error is IOException or UnauthorizedAccessException or
        ArgumentException or NotSupportedException or JsonException or InvalidDataException;

    private void MarkDirty()
    {
        if (_switching || _active is not { } tab)
            return;
        tab.UpdateDirty();
        _autosaveSuppressed.Remove(tab);
        if (tab.Dirty && tab.Options.Autosave && tab.Path is not null)
        {
            _autosaveDueAfterCloseDecision = false;
            _autosave.Stop();
            _autosave.Start();
        }
    }

    // Some fields update on focus loss; explicit commands can run without moving focus.
    private System.Windows.Data.BindingExpression? PendingFocusedFieldEdit() =>
        Editor.IsKeyboardFocusWithin && Keyboard.FocusedElement is TextBox { DataContext: NodeField } text &&
        text.GetBindingExpression(TextBox.TextProperty) is { IsDirty: true } binding ? binding : null;

    private void CommitFocusedFieldEdit()
    {
        PendingFocusedFieldEdit()?.UpdateSource();
    }

    private bool ConfirmClose(IEnumerable<ProjectTab> tabs, bool quitting = false)
    {
        if (_confirmingClose)
            return false;
        _confirmingClose = true;
        try
        {
            if (_active is { } tab && tabs.Contains(tab))
                CommitFocusedFieldEdit();
            return tabs.All(tab => ConfirmCloseTab(tab, quitting));
        }
        finally
        {
            _confirmingClose = false;
            ResumeAutosaveAfterCloseDecision();
        }
    }

    private bool ConfirmCloseTab(ProjectTab tab, bool quitting)
    {
        if (!tab.Dirty)
            return true;
        var action = quitting ? "Quit" : "Close";
        return MessageDialog.Confirm(this, quitting ? "Quit NodeDir" : "Close Project",
            $"Save changes to {tab.Name}?", $"Save and {action}", $"Discard and {action}") switch
        {
            MessageChoice.Primary => SaveProject(tab),
            MessageChoice.Secondary => true,
            _ => false
        };
    }

    private void CloseProjectTab(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ProjectTab tab })
            CloseProject(tab);
    }

    private void CloseProject() => CloseProject(_active);

    private async void CloseProject(ProjectTab? tab) => await CloseProjectAsync(tab);

    private async Task<bool> CloseProjectAsync(ProjectTab? tab, bool transferred = false)
    {
        if (tab is null || _closingDebug || tab.DebugRestoring || tab.Closing || _confirmingClose)
            return false;
        if (transferred)
        {
            // Only an already-saved, idle source can be removed after acknowledgment.
            if (tab != _administratorTransferTab || tab.Dirty || tab.Journal is not null || tab.DebugPending || tab.Watcher is not null)
                return false;
        }
        else if (_running || tab == _administratorTransferTab ||
            (tab.DebugPending && !await RestoreDebug(tab)) || !ConfirmClose([tab]))
            return false;
        if (tab.Watcher is { } session)
        {
            // Keep the tab attached until the worker stops owning its executable snapshot.
            // Debug arming in other tabs relies on seeing every still-draining watcher.
            tab.Closing = true;
            session.SnapshotInvalidated = true;
            var drain = session.StopAndDrain();
            ShowPreview();
            await drain;
            if (_watchWindowClosed) return false;
        }
        var wasActive = tab == _active;
        var index = _projects.IndexOf(tab);
        _autosaveSuppressed.Remove(tab);
        if (!_projects.Remove(tab)) return false;
        if (wasActive && _projects.Count > 0)
            ProjectTabs.SelectedIndex = Math.Min(index, _projects.Count - 1);
        return true;
    }

    private NodeCard[] SelectedNodes() => _selectedNodes.OfType<NodeCard>().Where(_graph.Nodes.Contains).ToArray() is { Length: > 0 } nodes
        ? nodes : Editor.SelectedItem is NodeCard single && _graph.Nodes.Contains(single) ? [single] : [];

    private void CopyNodes(bool cut)
    {
        try
        {
            var nodes = _graph.IncludeSelectedLoopBodies(SelectedNodes());
            if (nodes.Length == 0)
                return;
            var sourceFolder = ProjectFolder(_active);
            var data = _graph.CaptureClipboardData(nodes);
            if (_active?.Subnets.LastOrDefault()?.Subnet is { } parent)
                data = CaptureClipboardParentFields(data, parent);
            var hasParentFields = _graph.Depth > 0 && data.Nodes.Any(node => node.Port?.Parameter is not null);
            // A default with an unselected supplier is still wired in the source.
            var wiredDefaults = hasParentFields
                ? _graph.Links.Where(link => link.To.Id is InputNode.SetDefault or InputNode.DefaultValue)
                    .Select(link => link.To.Node.Boundary).OfType<BoundaryPort>().Select(port => port.Id).ToHashSet()
                : [];
            data = ResolveClipboardPaths(data, sourceFolder, sourceFolder, _graph.Depth, hasParentFields);
            if (cut)
                DeleteNodes(nodes);
            _clipboard = (data, sourceFolder, hasParentFields, wiredDefaults);
        }
        catch (Exception error) when (IsDocumentError(error)) { ReportError(cut ? "Cut Nodes" : "Copy Nodes", error); }
    }

    private static GraphData CaptureClipboardParentFields(GraphData data, NodeCard parent)
    {
        var saved = parent.CaptureNode();
        var templates = new ParameterReferences.Values(saved, GraphPorts.Describe(saved).Parameters);
        return data with { Nodes = data.Nodes.Select(CaptureField).ToArray() };

        SavedNode CaptureField(SavedNode node)
        {
            if (node.Port is not { Parameter: { } parameter } port)
                return node;
            // A wire does not replace the stored literal. Do not capture the supplier or
            // rebind references to other fields that happen to have the same name on paste.
            if (templates.ReferencedParameterIds(port.Id).Any())
                throw new InvalidDataException($"'{port.Label}' references another parent field. Use a literal value before copying it.");
            return node with { Port = port with { Parameter = parameter with { DefaultValue = saved.Parameters[port.Id] } } };
        }
    }

    private static GraphData ResolveClipboardPaths(GraphData data, string source, string target, int depth, bool hasParentFields,
        HashSet<string>? rootWiredDefaults = null)
    {
        if (!hasParentFields)
            return Core.ProjectFile.ResolveWorkingPaths(data, source, depth, target);

        // Model the enclosing Subnet fields as well as the Input nodes' local defaults
        // so both are rebased using their own path semantics.
        var fields = data.Nodes.Where(node => node.Port?.Parameter is not null)
            .ToDictionary(node => node.Port!.Id, node => node.Port!.Parameter!.DefaultValue);
        var wrapper = new SavedNode(GraphPorts.Subnet, 0, 0, fields, Name: "Clipboard", Network: data);
        var rebased = Core.ProjectFile.ResolveWorkingPaths(new([wrapper], []), source, Math.Max(0, depth - 1), target).Nodes[0];
        var network = rebased.Network! with { Nodes = rebased.Network.Nodes.Select(node =>
            node.Port is { Parameter: { } parameter } port
                ? node with { Port = port with { Parameter = parameter with { DefaultValue = rebased.Parameters[port.Id] } } }
                : node).ToArray() };
        return rootWiredDefaults is null ? network : ExposeClipboardDefaultsAtRoot(rebased, network, rootWiredDefaults);
    }

    private static GraphData ExposeClipboardDefaultsAtRoot(SavedNode wrapper, GraphData data, HashSet<string> wiredDefaults)
    {
        // A disabled local default does not override the parent literal.
        var inherited = data with { Nodes = data.Nodes.Select(node =>
            node.Port is { Parameter: { } parameter } port && !wiredDefaults.Contains(port.Id) &&
            node.Parameters.GetValueOrDefault(InputNode.SetDefault) != "true"
                ? node with { Port = port with { Parameter = null, DefaultFromPromotion = port.Type == PortType.String }, Parameters = new(node.Parameters)
                    { [InputNode.SetDefault] = "true", [InputNode.DefaultValue] = parameter.DefaultValue } }
                : node).ToArray() };
        var converted = Core.ProjectFile.ConvertClipboardRootFolders(wrapper, inherited);
        // Local literals already use Input semantics. Strip their metadata only after
        // the parent-folder conversion so it cannot replace them with a parent value.
        return converted with { Nodes = converted.Nodes.Select(node =>
            node.Port is { Parameter: not null } port && !wiredDefaults.Contains(port.Id) &&
            node.Parameters.GetValueOrDefault(InputNode.SetDefault) == "true"
                ? node with { Port = port with { Parameter = null } }
                : node).ToArray() };
    }

    private void PasteNodes()
    {
        if (_active is null || _clipboard is not { Data.Nodes.Length: > 0 } clipboard)
            return;
        var (data, sourceFolder, hasParentFields, wiredDefaults) = clipboard;
        var anchor = Editor.ViewportLocation + new Vector(48, 80);
        var origin = new Point(data.Nodes.Min(n => n.X), data.Nodes.Min(n => n.Y));
        NodeCard[] inserted;
        var before = CaptureEdit();
        try
        {
            var targetFolder = ProjectFolder(_active);
            if (hasParentFields)
                data = ResolveClipboardPaths(data, sourceFolder, targetFolder, _graph.Depth, hasParentFields,
                    rootWiredDefaults: _graph.Depth == 0 ? wiredDefaults : null);
            // Boundary IDs are interface identities, not transferable links to the original parent.
            var loopIds = data.Nodes.Select(node => node.LoopId).OfType<Guid>().Distinct().ToDictionary(id => id, _ => Guid.NewGuid());
            // Save Subnet can expose this canvas's inputs as a standalone CLI interface.
            var inputNames = _graph.Nodes.Where(node => node.Definition.Id == GraphPorts.Input)
                .Select(node => ProjectInputs.Name(node.Boundary!.Label)).ToHashSet(StringComparer.Ordinal);
            data = data with { Nodes = data.Nodes.Select(n => n.Port is { } p ? NewBoundaryIdentity(n, p, inputNames)
                : n.LoopId is { } id ? n with { LoopId = loopIds[id] } : n).ToArray() };
            if (hasParentFields)
                data.ValidateAtDepth(_graph.Depth);
            else
                data = Core.ProjectFile.ResolveWorkingPaths(data, sourceFolder, _graph.Depth, targetFolder);
            inserted = data.Insert(_graph, anchor - origin);
        }
        catch (Exception error) when (IsDocumentError(error))
        {
            ReportError("Paste Nodes", error);
            return;
        }
        Editor.SelectedItem = null;
        foreach (var node in inserted)
            _selectedNodes.Add(node);
        CommitEdit(before);
    }

    private static SavedNode NewBoundaryIdentity(SavedNode node, BoundaryPort port, HashSet<string> inputNames)
    {
        var id = WorkflowGraph.NewPortId();
        var label = port.Label;
        if (node.Kind == GraphPorts.Input)
        {
            var originalName = ProjectInputs.Name(label);
            for (var suffix = 2; !inputNames.Add(ProjectInputs.Name(label)); suffix++)
            {
                label = $"{port.Label} {suffix}";
                // An unmatched '(' in the original can hide a suffix from CLI name normalization.
                if (ProjectInputs.Name(label) == originalName)
                    label = $"{suffix} {port.Label}";
            }
        }
        return node with { Port = port with { Id = id, Label = label,
            Parameter = port.Parameter is { } p ? p with { Id = id, Label = label } : null } };
    }

    private void DeleteSelection()
    {
        var nodes = SelectedNodes();
        var links = _selectedLinks.OfType<NodeLink>().Where(_graph.Links.Contains).ToArray();
        if (nodes.Length == 0 && links.Length == 0)
            return;

        var before = CaptureEdit();
        try { _graph.RemoveNodes(nodes); }
        catch (InvalidDataException error) { ReportError("Delete Selection", error); return; }
        Editor.UnselectAllConnections();
        foreach (var link in links)
            _graph.Remove(link);
        CommitEdit(before);
    }

    private void DeleteNodes(NodeCard[] nodes)
    {
        if (nodes.Length == 0)
            return;
        var before = CaptureEdit();
        _graph.RemoveNodes(nodes);
        CommitEdit(before);
    }

    private static string ProjectFolder(ProjectTab? tab) => tab?.Path is { } path
        ? Path.GetDirectoryName(path)! : Environment.CurrentDirectory;

    private sealed class ProjectTab(string name, WorkflowGraph graph) : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        public string Name { get; private set; } = name;
        public string Title => Dirty ? Name + " *" : Name;
        public string? Path { get; set; }
        public string? SavedFingerprint { get; set; }
        public bool OriginalMissing { get; set; }
        public bool IsSubnetExport { get; set; }
        public WorkflowGraph Graph { get; set; } = graph;
        public List<HistorySnapshot> Undo { get; } = [];
        public List<HistorySnapshot> Redo { get; } = [];
        public Guid Revision { get; set; }
        public Guid ImportContext { get; set; }
        private Guid _savedRevision;
        private ProjectOptions _savedOptions = new();
        public List<SubnetFrame> Subnets { get; } = [];
        public WorkflowGraph Canvas => Subnets.LastOrDefault()?.Subnet.Network ?? Graph;
        public ProjectOptions Options { get; set; } = new();
        public bool PreviewAuthorized { get; set; } = true;
        public WatchSession? Watcher { get; set; }
        public bool Closing { get; set; }
        public DebugFileJournal? Journal { get; set; }
        public bool DebugPending { get; set; }
        public bool DebugRestoring { get; set; }
        public string? DebugError { get; set; }
        public string? WatchError { get; set; }
        public string? WatchSummary { get; set; }
        public List<TerminalEntry> TerminalTranscript { get; } = [];

        public bool Dirty { get; private set; }
        public bool Visited { get; set; }
        public double Zoom { get; set; } = 1;
        public Point Viewport { get; set; }
        public NodeCard[] Selection { get; set; } = [];
        public string? SaveError { get; set; }

        public void UpdateDirty()
        {
            var dirty = Revision != _savedRevision || Options != _savedOptions;
            // There is nothing left to autosave once both graph and options match the saved state.
            if (!dirty)
                SaveError = null;
            if (Dirty == dirty)
                return;
            Dirty = dirty;
            PropertyChanged?.Invoke(this, new(nameof(Title)));
        }

        public void MarkSaved(string savedName)
        {
            _savedRevision = Revision;
            _savedOptions = Options;
            if (!Dirty && Name == savedName)
                return;
            Name = savedName;
            Dirty = false;
            PropertyChanged?.Invoke(this, new(nameof(Title)));
        }
    }
}
