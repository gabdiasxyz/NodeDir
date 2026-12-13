using System.Collections.ObjectModel;
using System.IO;
using System.Windows;

namespace NodeDir.Desktop;

public sealed partial class WorkflowGraph
{
    private readonly ObservableCollection<NodeCard> _nodes = [];
    private readonly ObservableCollection<NodeLink> _links = [];
    private readonly Dictionary<NodePort, NodeLink> _incoming = [];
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
        var parameters = definition.Parameters.ToDictionary(p => p.Id, p => p.DefaultValue);
        if (kind == BuildStringNode.Id)
        {
            BuildStringNode.AddInput(parameters, 0);
            BuildStringNode.AddInput(parameters, 1);
        }
        return AddSaved(new(kind, location.X, location.Y, parameters), default);
    }

    public bool CanConnect(NodePort first, NodePort second)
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
            if (!visited.Add(node))
                continue;
            var inputs = node.Inputs;
            for (var i = 0; i < inputs.Count; i++)
                if (Incoming(inputs[i]) is { } link)
                    pending.Push(link.From.Node);
        }

        if (Incoming(to)?.From == from)
            return false;
        if (!_nodes.Any(node => node.LoopId.HasValue))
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

    public bool Connect(NodePort first, NodePort second)
    {
        if (!CanConnect(first, second))
            return false;
        var (from, to) = first.IsOutput ? (first, second) : (second, first);
        var previous = Incoming(to);
        if (previous is not null)
            RemoveLink(previous, replacing: true);
        var link = new NodeLink(from, to);
        AddLink(link);
        if (FeedsInferredPort(link))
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

    private bool RemoveLink(NodeLink link, bool replacing = false)
    {
        if (Incoming(link.To) != link)
            return false;
        _incoming.Remove(link.To);
        _links.Remove(link);
        if (!replacing)
            link.To.SetConnected(false);
        return true;
    }

    private void AddLink(NodeLink link)
    {
        _incoming.Add(link.To, link);
        _links.Add(link);
        link.To.SetConnected(true);
    }

    internal NodeCard[] InsertSnapshot(GraphData data, Vector offset)
    {
        // Validate once, not once per wire. Stage in isolation so a bad port cannot partially edit the canvas.
        if (!data.HasAcyclicTopology())
            throw new InvalidOperationException("Invalid or cyclic project connections.");
        var staged = new WorkflowGraph { Depth = Depth };
        foreach (var saved in data.Nodes)
            staged.AddSaved(saved, offset);
        staged.ApplyInferredPortTypes(data);
        foreach (var wire in data.Links)
        {
            var from = staged._nodes[wire.From].OutputPort(wire.Source);
            var to = staged._nodes[wire.To].InputPort(wire.Target);
            if (from is null || to is null || !to.AcceptsSource(from) || staged.Incoming(to) is not null)
                throw new InvalidOperationException("Could not attach a validated project connection.");
            staged.AddLink(new(from, to));
        }
        return Import(staged);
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

    private NodeLink? Incoming(NodePort port) => _incoming.GetValueOrDefault(port);

    private bool RemoveLinks(Func<NodeLink, bool> matches)
    {
        var links = _links.Where(matches).ToArray();
        foreach (var link in links)
            RemoveLink(link);
        if (links.Any(FeedsInferredPort))
            RefreshInferredPortTypes();
        return links.Length > 0;
    }

    private readonly WorkflowEvaluation.ScalarPreviewCache _previewCache = new();

    // Capture editable settings on the UI thread; evaluation only uses that snapshot.
    public Func<IReadOnlyDictionary<NodeCard, NodeResult>> Capture(string defaultFolder, CancellationToken cancellationToken = default,
        string? pathBase = null, string watchPlaceholders = WorkflowRunner.DefaultWatchPlaceholders)
    {
        var cards = _nodes.ToArray();
        var snapshot = this.CaptureData(cards);
        var baseFolder = pathBase ?? Environment.CurrentDirectory;
        return () => new WorkflowEvaluation(defaultFolder, baseFolder, execute: false, cancellationToken,
                watchPlaceholders: watchPlaceholders).Evaluate(snapshot, _previewCache)
            .ToDictionary(pair => cards[pair.Key], pair => pair.Value);
    }

    internal Func<IReadOnlyDictionary<NodeCard, NodeResult>> CaptureRun(string defaultFolder, CancellationToken cancellationToken, string pathBase,
        Action<WorkflowNotice>? reportNotice = null, DebugFileJournal? journal = null, GraphData? snapshot = null,
        OpenWithAuthorization? openWith = null, Action<IReadOnlyDictionary<int, NodeResult>>? reportResults = null, RunToolAuthorization? runTool = null)
    {
        var cards = _nodes.ToArray();
        snapshot ??= this.CaptureData(cards);
        return () =>
        {
            var results = WorkflowRunner.Run(snapshot, defaultFolder, pathBase, cancellationToken, reportNotice, journal, openWith, runTool);
            reportResults?.Invoke(results);
            return results.ToDictionary(pair => cards[pair.Key], pair => pair.Value);
        };
    }
}
