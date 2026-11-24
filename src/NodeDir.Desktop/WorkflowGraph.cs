using System.Collections.ObjectModel;
using System.IO;
using System.Globalization;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using NodeDir.Core;

namespace NodeDir.Desktop;

public sealed record NodeResult(IReadOnlyList<string> Files, string? Error = null, string? Warning = null, string? Scalar = null);

public sealed class WorkflowGraph
{
    private readonly ObservableCollection<NodeCard> _nodes = [];
    private readonly ObservableCollection<NodeLink> _links = [];
    public ReadOnlyObservableCollection<NodeCard> Nodes { get; }
    public ReadOnlyObservableCollection<NodeLink> Links { get; }

    public WorkflowGraph()
    {
        Nodes = new(_nodes);
        Links = new(_links);
    }

    public NodeCard Add(NodeKind kind, Point location = default)
    {
        var node = new NodeCard(NodeDefinition.All.Single(definition => definition.Kind == kind)) { Location = location };
        Attach(node);
        return node;
    }

    public bool CanConnect(NodePort first, NodePort second)
    {
        var (from, to) = first.IsOutput ? (first, second) : (second, first);
        if (from != from.Node.Output || to.IsOutput || from.Type != to.Type || to.Node.Port(to.Slot) != to ||
            !_nodes.Contains(from.Node) || !_nodes.Contains(to.Node))
            return false;

        for (NodeCard? node = from.Node; node is not null; node = Incoming(node.Input)?.From.Node)
            if (node == to.Node)
                return false;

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
            node.PropertyChanged -= staged.NodeChanged;
            Attach(node);
        }
        foreach (var link in staged.Links)
            AddLink(link);
        return nodes;
    }

    private void Attach(NodeCard node)
    {
        node.PropertyChanged += NodeChanged;
        _nodes.Add(node);
    }

    private void NodeChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is NodeCard node && e.PropertyName == nameof(NodeCard.VariableType))
            RemoveLinks(link => link.From.Node == node && link.From.Type != link.To.Type);
    }

    public void Remove(NodeCard node)
    {
        RemoveLinks(link => link.From.Node == node || link.To.Node == node);
        node.PropertyChanged -= NodeChanged;
        _nodes.Remove(node);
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
    public Func<IReadOnlyDictionary<NodeCard, NodeResult>> Capture(string defaultFolder, CancellationToken cancellationToken = default, string? pathBase = null)
    {
        var inputs = _links.ToDictionary(link => (link.To.Node, link.To.Slot), link => link.From.Node);
        var settings = _nodes.ToDictionary(node => node,
            node => new Settings(node.Definition.Kind, node.Value, node.End, node.Descending, node.VariableType));
        return () => Evaluate(settings, inputs, defaultFolder, pathBase ?? Environment.CurrentDirectory, cancellationToken);
    }

    private static IReadOnlyDictionary<NodeCard, NodeResult> Evaluate(Dictionary<NodeCard, Settings> settings,
        Dictionary<(NodeCard, PortSlot), NodeCard> inputs, string defaultFolder, string pathBase, CancellationToken cancellationToken)
    {
        var results = new Dictionary<NodeCard, NodeResult>();
        foreach (var node in settings.Keys)
            EvaluateNode(node);
        return results;

        NodeResult EvaluateNode(NodeCard node)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (results.TryGetValue(node, out var cached))
                return cached;
            var data = settings[node];
            if (data.Kind == NodeKind.Variable)
                return results[node] = ReadVariable(data);
            IReadOnlyList<string>? files = null;
            foreach (var slot in new[] { PortSlot.Files, PortSlot.Value, PortSlot.End, PortSlot.Descending })
            {
                if (!inputs.TryGetValue((node, slot), out var source))
                    continue;
                var input = EvaluateNode(source);
                if (input.Error is not null)
                    return results[node] = new([], $"Fix the upstream node: {settings[source].KindName}. {input.Error}");
                switch (slot)
                {
                    case PortSlot.Files: files = input.Files; break;
                    case PortSlot.Value: data = data with { Value = input.Scalar! }; break;
                    case PortSlot.End: data = data with { End = input.Scalar! }; break;
                    case PortSlot.Descending: data = data with { Descending = input.Scalar == "true" }; break;
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            return results[node] = Run(data, files, defaultFolder, pathBase);
        }
    }

    private static NodeResult ReadVariable(Settings settings) => settings.VariableType switch
    {
        PortType.String => new([], Scalar: settings.Value),
        PortType.Integer when int.TryParse(settings.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) =>
            new([], Scalar: number.ToString(CultureInfo.InvariantCulture)),
        PortType.Boolean when bool.TryParse(settings.Value, out var value) => new([], Scalar: value ? "true" : "false"),
        _ => new([], $"Enter a valid {settings.VariableType.ToString().ToLowerInvariant()} value.")
    };

    private static NodeResult Run(Settings settings, IReadOnlyList<string>? files, string defaultFolder, string pathBase)
    {
        var workflow = files is null ? new FileWorkflow(defaultFolder) : new FileWorkflow(defaultFolder, files);
        var value = settings.Value.Trim();
        string? warning = null;
        try
        {
            switch (settings.Kind)
            {
                case NodeKind.GoTo:
                    workflow.GoTo(value.Length == 0 ? defaultFolder : Path.GetFullPath(value, pathBase));
                    break;
                case NodeKind.Scan:
                    if (!FileNodes.IsExtension(value))
                        return new([], "Enter a file extension such as .jpg.");
                    workflow.Scan(value);
                    break;
                case NodeKind.Sort:
                    var (missing, empty) = workflow.Sort(value, settings.Descending);
                    warning = string.Join("\n", new[]
                    {
                        Warning(missing, "Some files do not provide this property"),
                        Warning(empty, "Some files are empty")
                    }.OfType<string>());
                    break;
                case NodeKind.GroupRange:
                    if (!int.TryParse(value, out var start) || !int.TryParse(settings.End, out var end) || start < 0 || end < start)
                        return new([], "Use zero-based indices with end greater than or equal to start.");
                    workflow.GroupRange(start, end);
                    break;
            }
            return new(workflow.Files, Warning: warning);
        }
        catch (Exception error) when (IsFileError(error))
        {
            return new([], error.GetBaseException().Message);
        }
    }

    private static bool IsFileError(Exception error) => error switch
    {
        AggregateException group => group.Flatten().InnerExceptions.All(IsFileError),
        IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
            or ExternalException or System.Security.SecurityException => true,
        _ => false
    };

    private static string? Warning(IReadOnlyList<string> files, string prefix) => files.Count == 0 ? null :
        $"{prefix}: {string.Join(", ", files.Select(Path.GetExtension).Select(ext => ext is "" ? "[no extension]" : ext)
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))}";

    private sealed record Settings(NodeKind Kind, string Value, string End, bool Descending, PortType VariableType)
    {
        public string KindName => NodeDefinition.All.Single(definition => definition.Kind == Kind).Name;
    }
}
