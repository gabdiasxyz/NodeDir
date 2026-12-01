using System.Collections.ObjectModel;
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
        var definition = NodeRegistry.Get(kind);
        return AddSaved(new(kind, location.X, location.Y, definition.Parameters.ToDictionary(p => p.Id, p => p.DefaultValue)), default);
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
            if (visited.Add(node))
                foreach (var link in _links.Where(link => link.To.Node == node))
                    pending.Push(link.From.Node);
        }

        return Incoming(to)?.From != from;
    }

    public bool Connect(NodePort first, NodePort second)
    {
        if (!CanConnect(first, second))
            return false;
        var (from, to) = first.IsOutput ? (first, second) : (second, first);
        var previous = Incoming(to);
        if (previous is not null)
            _links.Remove(previous);
        AddLink(new(from, to));
        return true;
    }

    public bool Disconnect(NodePort port) => RemoveLinks(link => link.From == port || link.To == port);
    public bool Remove(NodeLink link)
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

    private void NodeSettingChanging(object? sender, NodeField? field) => SettingChanging?.Invoke(sender, field);

    private void NodeTypesChanged(object? sender, EventArgs e)
    {
        if (sender is NodeCard node)
            RemoveLinks(link => (link.From.Node == node || link.To.Node == node) && !link.To.AcceptsSource(link.From));
    }

    public void Remove(NodeCard node)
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
            Remove(link);
        return links.Length > 0;
    }

    // Capture editable settings on the UI thread; evaluation only uses that snapshot.
    public Func<IReadOnlyDictionary<NodeCard, NodeResult>> Capture(string defaultFolder, CancellationToken cancellationToken = default, string? pathBase = null) =>
        Capture(defaultFolder, cancellationToken, pathBase, execute: false);

    internal Func<IReadOnlyDictionary<NodeCard, NodeResult>> CaptureRun(string defaultFolder, CancellationToken cancellationToken, string pathBase) =>
        Capture(defaultFolder, cancellationToken, pathBase, execute: true);

    private Func<IReadOnlyDictionary<NodeCard, NodeResult>> Capture(string defaultFolder, CancellationToken cancellationToken, string? pathBase, bool execute)
    {
        var cards = _nodes.ToArray();
        var snapshot = this.CaptureData(cards);
        var baseFolder = pathBase ?? Environment.CurrentDirectory;
        return () => (execute
            ? WorkflowRunner.Run(snapshot, defaultFolder, baseFolder, cancellationToken)
            : WorkflowRunner.Preview(snapshot, defaultFolder, baseFolder, cancellationToken))
            .ToDictionary(pair => cards[pair.Key], pair => pair.Value);
    }
}
