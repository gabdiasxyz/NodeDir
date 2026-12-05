using System.Collections.ObjectModel;
using System.IO;
using System.Windows;

namespace NodeDir.Desktop;

public sealed partial class WorkflowGraph
{
    private readonly ObservableCollection<NodeCard> _nodes = [];
    private readonly ObservableCollection<NodeLink> _links = [];
    public ReadOnlyObservableCollection<NodeCard> Nodes { get; }
    public ReadOnlyObservableCollection<NodeLink> Links { get; }
    internal event EventHandler<NodeField?>? SettingChanging;

    public WorkflowGraph()
    {
        Nodes = new(_nodes);
        Links = new(_links);
    }

    public NodeCard Add(string kind, Point location = default)
    {
        if (LoopScopes.IsBoundary(kind))
            throw new ArgumentException("Insert loop boundaries as a block.", nameof(kind));
        var definition = NodeRegistry.Get(kind);
        return AddSaved(new(kind, location.X, location.Y, definition.Parameters.ToDictionary(p => p.Id, p => p.DefaultValue)), default);
    }

    public bool CanConnect(NodePort first, NodePort second) => CanConnect(first, second, validateScope: true);

    private bool CanConnect(NodePort first, NodePort second, bool validateScope)
    {
        if (first is null || second is null)
            return false;
        var (from, to) = first.IsOutput ? (first, second) : (second, first);
        if (!from.IsOutput || from != from.Node.OutputPort(from.Id) || to.IsOutput || !to.AcceptsSource(from) || to.Node.InputPort(to.Id) != to ||
            !_nodes.Contains(from.Node) || !_nodes.Contains(to.Node))
            return false;

        var pending = new Stack<NodeCard>();
        var visited = new HashSet<NodeCard>();
        pending.Push(from.Node);
        while (pending.TryPop(out var node))
        {
            if (node == to.Node)
                return false;
            if (visited.Add(node))
                foreach (var link in _links.Where(link => link.To.Node == node))
                    pending.Push(link.From.Node);
        }

        if (Incoming(to)?.From == from)
            return false;
        if (!validateScope || !_nodes.Any(node => node.LoopId.HasValue))
            return true;
        var data = this.CaptureData();
        var target = _nodes.IndexOf(to.Node);
        var candidate = new SavedLink(_nodes.IndexOf(from.Node), target, from.Id, to.Id);
        try
        {
            LoopScopes.Analyze(data with { Links = [.. data.Links.Where(wire => wire.To != target || wire.Target != to.Id), candidate] },
                validateIterations: false);
            return true;
        }
        catch (InvalidDataException) { return false; }
    }

    public bool Connect(NodePort first, NodePort second) => Connect(first, second, validateScope: true);

    internal bool Connect(NodePort first, NodePort second, bool validateScope)
    {
        if (!CanConnect(first, second, validateScope))
            return false;
        var (from, to) = first.IsOutput ? (first, second) : (second, first);
        var previous = Incoming(to);
        if (previous is not null)
            _links.Remove(previous);
        var link = new NodeLink(from, to);
        AddLink(link);
        if (validateScope && FeedsInferredPort(link))
            RefreshInferredPortTypes();
        return true;
    }

    public bool Disconnect(NodePort port) => RemoveLinks(link => link.From == port || link.To == port);
    public bool Remove(NodeLink link)
    {
        if (!RemoveLink(link))
            return false;
        if (FeedsInferredPort(link))
            RefreshInferredPortTypes();
        return true;
    }

    private bool RemoveLink(NodeLink link)
    {
        if (!_links.Remove(link))
            return false;
        link.To.SetConnected(false);
        return true;
    }

    private void AddLink(NodeLink link)
    {
        _links.Add(link);
        link.To.SetConnected(true);
    }

    internal NodeCard[] Import(WorkflowGraph staged)
    {
        if (ParentNetwork is not null && staged.ContainsLoops)
            EnsureLoopInsertionAllowed();
        var nodes = staged.Nodes.ToArray();
        foreach (var node in nodes)
        {
            node.PortTypesChanged -= staged.NodeTypesChanged;
            node.SettingChanging -= staged.NodeSettingChanging;
            Attach(node);
        }
        foreach (var link in staged.Links)
            AddLink(link);
        return nodes;
    }

    private void Attach(NodeCard node, int? index = null)
    {
        // Imported cards may have been created in a temporary staging graph.
        if (node.Network is { } child)
            child.ParentNetwork = this;
        node.PortTypesChanged += NodeTypesChanged;
        node.SettingChanging += NodeSettingChanging;
        _nodes.Insert(index ?? _nodes.Count, node);
    }

    private void NodeSettingChanging(object? sender, NodeField? field)
    {
        SettingChanging?.Invoke(sender, field);
    }

    private void NodeTypesChanged(object? sender, EventArgs e)
    {
        if (sender is NodeCard node)
        {
            if (_links.Any(link => link.From.Node == node && FeedsInferredPort(link)))
                RefreshInferredPortTypes();
            RemoveLinks(link => (link.From.Node == node || link.To.Node == node) && !link.To.AcceptsSource(link.From));
        }
    }

    public void Remove(NodeCard node) => RemoveNodes([node]);

    internal void RemoveNodes(IEnumerable<NodeCard> selection)
    {
        foreach (var node in IncludeSelectedLoopBodies(selection))
            RemoveCard(node);
    }

    private void RemoveCard(NodeCard node)
    {
        RemoveLinks(link => link.From.Node == node || link.To.Node == node);
        node.PortTypesChanged -= NodeTypesChanged;
        node.SettingChanging -= NodeSettingChanging;
        if (_nodes.Remove(node) && node.Network is { } child)
            child.ParentNetwork = null;
    }

    private NodeLink? Incoming(NodePort port) => _links.FirstOrDefault(link => link.To == port);

    private bool RemoveLinks(Func<NodeLink, bool> matches)
    {
        var links = _links.Where(matches).ToArray();
        foreach (var link in links)
            RemoveLink(link);
        if (links.Any(FeedsInferredPort))
            RefreshInferredPortTypes();
        return links.Length > 0;
    }

    // Capture editable settings on the UI thread; evaluation only uses that snapshot.
    public Func<IReadOnlyDictionary<NodeCard, NodeResult>> Capture(string defaultFolder, CancellationToken cancellationToken = default,
        string? pathBase = null, string watchPlaceholders = WorkflowRunner.DefaultWatchPlaceholders) =>
        Capture(defaultFolder, cancellationToken, pathBase, execute: false, watchPlaceholders: watchPlaceholders);

    internal Func<IReadOnlyDictionary<NodeCard, NodeResult>> CaptureRun(string defaultFolder, CancellationToken cancellationToken, string pathBase,
        Action<WorkflowNotice>? reportNotice = null, DebugFileJournal? journal = null, GraphData? snapshot = null,
        OpenWithAuthorization? openWith = null) =>
        Capture(defaultFolder, cancellationToken, pathBase, execute: true, reportNotice, journal: journal,
            snapshot: snapshot, openWith: openWith);

    private Func<IReadOnlyDictionary<NodeCard, NodeResult>> Capture(string defaultFolder, CancellationToken cancellationToken, string? pathBase,
        bool execute, Action<WorkflowNotice>? reportNotice = null, string watchPlaceholders = WorkflowRunner.DefaultWatchPlaceholders,
        DebugFileJournal? journal = null, GraphData? snapshot = null, OpenWithAuthorization? openWith = null)
    {
        var cards = _nodes.ToArray();
        snapshot ??= this.CaptureData(cards);
        var baseFolder = pathBase ?? Environment.CurrentDirectory;
        return () => (execute
            ? WorkflowRunner.Run(snapshot, defaultFolder, baseFolder, cancellationToken, reportNotice, journal, openWith)
            : WorkflowRunner.Preview(snapshot, defaultFolder, baseFolder, cancellationToken, watchPlaceholders))
            .ToDictionary(pair => cards[pair.Key], pair => pair.Value);
    }
}
