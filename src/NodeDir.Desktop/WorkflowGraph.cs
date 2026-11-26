using System.Collections.ObjectModel;
using System.IO;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;

namespace NodeDir.Desktop;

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

    public NodeCard Add(string kind, Point location = default)
    {
        var node = new NodeCard(NodeRegistry.Get(kind)) { Location = location };
        Attach(node);
        return node;
    }

    public bool CanConnect(NodePort first, NodePort second)
    {
        var (from, to) = first.IsOutput ? (first, second) : (second, first);
        if (from != from.Node.Output || to.IsOutput || from.Type != to.Type || to.Node.InputPort(to.Id) != to ||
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
    public Func<IReadOnlyDictionary<NodeCard, NodeResult>> Capture(string defaultFolder, CancellationToken cancellationToken = default, string? pathBase = null) =>
        Capture(defaultFolder, cancellationToken, pathBase, execute: false);

    internal Func<IReadOnlyDictionary<NodeCard, NodeResult>> CaptureRun(string defaultFolder, CancellationToken cancellationToken, string pathBase) =>
        Capture(defaultFolder, cancellationToken, pathBase, execute: true);

    private Func<IReadOnlyDictionary<NodeCard, NodeResult>> Capture(string defaultFolder, CancellationToken cancellationToken, string? pathBase, bool execute)
    {
        var inputs = _links.ToDictionary(link => (link.To.Node, link.To.Id), link => link.From.Node);
        var settings = _nodes.ToDictionary(node => node,
            node => new Settings(node.Definition, node.CaptureParameters(), node.VariableType));
        var baseFolder = pathBase ?? Environment.CurrentDirectory;
        return () => Evaluate(settings, inputs, defaultFolder, baseFolder, execute, cancellationToken);
    }

    private static IReadOnlyDictionary<NodeCard, NodeResult> Evaluate(Dictionary<NodeCard, Settings> settings,
        Dictionary<(NodeCard, string), NodeCard> inputs, string defaultFolder, string pathBase, bool execute, CancellationToken cancellationToken)
    {
        var results = new Dictionary<NodeCard, NodeResult>();
        var pathKeys = new FileEntryKeys();
        var plannedPaths = execute ? null : new PathReservations(pathKeys);
        // A cached path may now name a different file if another branch renamed into it.
        var lastMove = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var changedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var resultEpochs = new Dictionary<NodeCard, int>();
        var epoch = 0;
        var deferredMutation = false;
        const string afterDeferred = "An earlier file operation could not be planned. Use Run to see the updated files.";
        foreach (var node in settings.Keys)
            EvaluateNode(node);
        return results;

        NodeResult EvaluateNode(NodeCard node)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (results.TryGetValue(node, out var cached))
                return cached;
            var data = settings[node];
            var parameters = new Dictionary<string, string>(data.Parameters);
            NodeResult? fileInput = null;
            Predicate<string>? isCurrent = null;
            if (data.Definition.HasFileInput && inputs.TryGetValue((node, NodeDefinition.FilesPort), out var filesSource))
            {
                fileInput = EvaluateNode(filesSource);
                if (fileInput.Error is not null)
                    return results[node] = UpstreamError(node, filesSource, fileInput);
                var inputEpoch = resultEpochs[filesSource];
                isCurrent = path => lastMove.GetValueOrDefault(pathKeys.GetKey(path)) <= inputEpoch;
            }
            foreach (var parameter in data.Definition.Parameters)
            {
                if (!inputs.TryGetValue((node, parameter.Id), out var source))
                    continue;
                var input = EvaluateNode(source);
                if (input.Error is not null)
                    return results[node] = UpstreamError(node, source, input);
                if (input.Scalar is not { } scalar)
                    return results[node] = new([], $"No value for {parameter.Label}.");
                parameters[parameter.Id] = scalar;
            }
            // Even a cached selection may name an entry changed by the unplanned mutation.
            if (deferredMutation && fileInput is { Files.Count: > 0 })
                return results[node] = Defer(node, afterDeferred);
            cancellationToken.ThrowIfCancellationRequested();
            NodeResult result;
            try
            {
                result = data.Definition.Evaluate(new NodeContext(defaultFolder, pathBase, parameters, fileInput,
                    plannedPaths, cancellationToken, isCurrent, data.VariableType, execute ? null : ReadPreviewFolder));
                if (result.InvalidatedPaths.Count > 0)
                {
                    epoch++;
                    foreach (var path in result.InvalidatedPaths)
                        lastMove[pathKeys.GetKey(path)] = epoch;
                }
                if (!execute && result.Effect is not null)
                    foreach (var path in result.InvalidatedPaths.Concat(result.PlannedFiles?.AsEnumerable() ?? []))
                        changedFolders.Add(pathKeys.GetFolderKey(Path.GetDirectoryName(path)!));
            }
            catch (PreviewDeferredException error) when (!execute)
            {
                result = Defer(node, error.Message);
            }
            catch (Exception error) when (IsFileError(error))
            {
                result = new([], error.GetBaseException().Message);
            }
            resultEpochs[node] = epoch;
            return results[node] = result;
        }

        IReadOnlyList<string> ReadPreviewFolder(string folder)
        {
            if (deferredMutation)
                throw new PreviewDeferredException(afterDeferred);
            // A fresh listing would miss planned mutations before filtering, sorting, or indexing.
            if (changedFolders.Count > 0 && changedFolders.Contains(pathKeys.GetFolderKey(folder)))
                throw new PreviewDeferredException("An earlier node plans changes in this folder. Use Run to see the updated files.");
            return FileNodes.ListFolder(folder);
        }

        NodeResult Defer(NodeCard node, string message)
        {
            deferredMutation |= settings[node].Definition.HasEffects;
            return new([], message) { PreviewDeferred = true };
        }

        NodeResult UpstreamError(NodeCard node, NodeCard source, NodeResult input) => input.PreviewDeferred
            ? Defer(node, $"{settings[source].Definition.Name}: {input.Error}")
            : new([], $"Fix the upstream node: {settings[source].Definition.Name}. {input.Error}");
    }

    private static bool IsFileError(Exception error) => error switch
    {
        AggregateException group => group.Flatten().InnerExceptions.All(IsFileError),
        IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
            or ExternalException or System.Security.SecurityException => true,
        _ => false
    };

    private sealed record Settings(NodeDefinition Definition, Dictionary<string, string> Parameters, PortType VariableType);
}
