using System.Runtime.InteropServices;

namespace NodeDir.Core;

public static class WorkflowRunner
{
    public static string DefaultFolder => Path.GetPathRoot(Environment.SystemDirectory) ?? Path.GetFullPath("/");

    public static IReadOnlyDictionary<int, NodeResult> Run(GraphData graph, string defaultFolder, string pathBase,
        CancellationToken cancellationToken = default) => Evaluate(graph, defaultFolder, pathBase, execute: true, cancellationToken);

    public static IReadOnlyDictionary<int, NodeResult> Preview(GraphData graph, string defaultFolder, string pathBase,
        CancellationToken cancellationToken = default) => Evaluate(graph, defaultFolder, pathBase, execute: false, cancellationToken);

    private static IReadOnlyDictionary<int, NodeResult> Evaluate(GraphData graph, string defaultFolder,
        string pathBase, bool execute, CancellationToken cancellationToken)
    {
        var settings = graph.Nodes.Select(node => new Settings(NodeRegistry.Get(node.Kind), node.Parameters, node.VariableType)).ToArray();
        var inputs = graph.Links.ToDictionary(link => (link.To, link.Target), link => link.From);
        var results = new Dictionary<int, NodeResult>();
        var pathKeys = new FileEntryKeys();
        var plannedPaths = execute ? null : new PathReservations(pathKeys);
        // A cached path may now name a different file if another branch renamed into it.
        var lastMove = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var changedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var resultEpochs = new Dictionary<int, int>();
        var epoch = 0;
        var deferredMutation = false;
        const string afterDeferred = "An earlier file operation could not be planned. Use Run to see the updated files.";
        var pending = new Stack<EvaluationFrame>();
        var active = new bool[settings.Length];
        for (var node = 0; node < settings.Length; node++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (results.ContainsKey(node))
                continue;
            Push(node);
            // Suspend each node at its next input; resolve files before scalar parameters,
            // depth-first, so that independent branches observe effects in saved node order.
            while (pending.TryPeek(out var frame))
            {
                var definition = settings[frame.Node].Definition;
                if (frame.NextInput == definition.Parameters.Count)
                {
                    Complete(EvaluateReadyNode(frame));
                    continue;
                }
                var parameter = frame.NextInput < 0 ? null : definition.Parameters[frame.NextInput];
                if ((parameter is null && !definition.HasFileInput) ||
                    !inputs.TryGetValue((frame.Node, parameter?.Id ?? NodeDefinition.FilesPort), out var source))
                {
                    frame.NextInput++;
                    continue;
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (!results.TryGetValue(source, out var input))
                {
                    Push(source);
                    continue;
                }
                if (input.Error is not null)
                    Complete(UpstreamError(frame.Node, source, input));
                else if (parameter is null)
                {
                    frame.FileInput = input;
                    frame.FileInputEpoch = resultEpochs[source];
                }
                else if (input.Scalar is { } scalar)
                    frame.Parameters[parameter.Id] = scalar;
                else
                    Complete(new([], $"No value for {parameter.Label}."));
                frame.NextInput++;
            }
        }
        return results;

        void Push(int node)
        {
            if (active[node])
                throw new InvalidDataException("The project contains a connection cycle.");
            active[node] = true;
            pending.Push(new(node, new(settings[node].Parameters)));
        }

        void Complete(NodeResult result)
        {
            var frame = pending.Pop();
            active[frame.Node] = false;
            results.Add(frame.Node, result);
        }

        NodeResult EvaluateReadyNode(EvaluationFrame frame)
        {
            var node = frame.Node;
            var data = settings[node];
            var fileInput = frame.FileInput;
            // Even a cached selection may name an entry changed by the unplanned mutation.
            if (deferredMutation && fileInput is { Files.Count: > 0 })
                return Defer(node, afterDeferred);
            cancellationToken.ThrowIfCancellationRequested();
            var inputEpoch = frame.FileInputEpoch;
            Predicate<string>? isCurrent = fileInput is null ? null : path => lastMove.GetValueOrDefault(pathKeys.GetKey(path)) <= inputEpoch;
            NodeResult result;
            try
            {
                result = data.Definition.Evaluate(new NodeContext(defaultFolder, pathBase, frame.Parameters, fileInput,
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
            return result;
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

        NodeResult Defer(int node, string message)
        {
            deferredMutation |= settings[node].Definition.HasEffects;
            return new([], message) { PreviewDeferred = true };
        }

        NodeResult UpstreamError(int node, int source, NodeResult input) => input.PreviewDeferred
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

    private sealed class EvaluationFrame(int node, Dictionary<string, string> parameters)
    {
        public int Node { get; } = node;
        public Dictionary<string, string> Parameters { get; } = parameters;
        public int NextInput { get; set; } = -1; // The file port precedes parameter indices.
        public NodeResult? FileInput { get; set; }
        public int FileInputEpoch { get; set; }
    }
}
