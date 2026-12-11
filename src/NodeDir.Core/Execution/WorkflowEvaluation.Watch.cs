namespace NodeDir.Core;

internal sealed partial class WorkflowEvaluation
{
    private sealed record WatchPath((string Folder, string Key)? Location, string? Error = null, bool Deferred = false,
        bool NewFilesOnly = false, bool ProcessExistingFiles = false, bool WatchFileChanges = false);

    internal static FolderArrivalSource.Folder[] ArmWatchFolders(GraphData graph, string defaultFolder, string pathBase,
        int[] indices, CancellationToken token)
    {
        var resolver = new WorkflowEvaluation(defaultFolder, pathBase, execute: true, token);
        var plan = resolver.ResolveWatchPaths(graph);
        return indices.Select(index =>
        {
            var settings = plan.Nodes[index].WatchPath!;
            var (folder, key) = settings.Location!.Value;
            return new FolderArrivalSource.Folder(index, folder, key, settings.NewFilesOnly, settings.ProcessExistingFiles, settings.WatchFileChanges);
        }).ToArray();
    }

    internal static void ValidateCliInputDefaults(GraphData graph, string folder, bool exportedSubnet)
    {
        var data = exportedSubnet ? graph.Nodes[0].Network! : graph;
        var resolver = new WorkflowEvaluation(WorkflowRunner.DefaultFolder, folder, execute: false, default);
        Scope? scope = null;
        for (var index = 0; index < data.Nodes.Length; index++)
        {
            if (data.Nodes[index] is not { Kind: GraphPorts.Input, CliInput: null, Port: { } port } input)
                continue;
            var key = ProjectInputs.Name(port.Label);
            var enabled = input.Parameters.GetValueOrDefault(InputNode.SetDefault) == "true";
            if (data.Links.Any(link => link.To == index && link.Target == InputNode.SetDefault))
            {
                if (scope is null)
                {
                    resolver._preview = new(resolver._keys);
                    var plan = Compile(graph, default, conditional: true, includePreviewParameters: false, resolvingWatchPaths: true);
                    var root = new Scope(plan, watchStartup: true);
                    scope = exportedSubnet ? root.Child(0) : root;
                }
                var source = scope.Source(index, InputNode.SetDefault)!.Value;
                try
                {
                    // Runtime treats an inactive Set Default wire as off. Watch settings
                    // themselves still require an active, complete value.
                    enabled = bool.Parse(resolver.ResolveWatchOperand(source, "Set Default", "Boolean", inactiveValue: "false"));
                }
                catch (Exception error) when (error is FormatException || FileSafety.IsFileError(error))
                {
                    throw new InvalidDataException($"Cannot verify Set Default for '{key}' before effects. Supply '{key}' explicitly. {error.Message}", error);
                }
            }
            if (!enabled)
            {
                if (!exportedSubnet || port.Parameter is null)
                    throw new InvalidDataException($"Missing required project parameter '{key}'.");
            }
            else if (!data.Links.Any(link => link.To == index && link.Target == InputNode.DefaultValue) &&
                resolver.InputLiteral(input).Result.Error is { } error)
                throw new InvalidDataException(error);
        }
    }

    private Plan ResolveWatchPaths(GraphData graph)
    {
        // Use a private, pre-event snapshot. In Preview, suppliers themselves must
        // follow Preview read policy; only real startup inputs (not display overrides) apply.
        var preview = !execute;
        _preview = preview ? new(_keys) : null;
        var plan = Compile(graph, token, conditional: true, includePreviewParameters: false, resolvingWatchPaths: true);
        ResolveNetwork(new(plan, watchStartup: true));
        return plan;

        void ResolveNetwork(Scope scope)
        {
            for (var index = 0; index < scope.Plan.Nodes.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                var data = scope.Plan.Nodes[index];
                if (data.Child is not null)
                    ResolveNetwork(scope.Child(index));
                if (data.Node.Kind != WatchFolderNode.Id)
                    continue;
                var label = "FOLDER PATH";
                try
                {
                    string Operand(string id, string type) => scope.Source(index, id) is { } source
                        ? ResolveWatchOperand(source, label, type) : ParameterReferences.Format(data.ParameterValues.Resolve(id, _ => null), token: token);
                    var location = WatchFolderNode.ResolveFolder(Operand(WatchFolderNode.Folder, "String"), pathBase, preview);
                    label = "New Files Only";
                    var newOnly = bool.Parse(Operand(WatchFolderNode.NewFilesOnly, "Boolean"));
                    label = "Process Existing Files on Start";
                    var processExisting = newOnly && bool.Parse(Operand(WatchFolderNode.ProcessExistingFiles, "Boolean"));
                    label = "Watch File Changes";
                    var watchChanges = bool.Parse(Operand(WatchFolderNode.WatchFileChanges, "Boolean"));
                    data.WatchPath = new(location, NewFilesOnly: newOnly, ProcessExistingFiles: processExisting, WatchFileChanges: watchChanges);
                }
                catch (Exception error) when (preview && (error is FormatException || IsFileError(error)))
                {
                    data.WatchPath = new(null, error.Message, error is PreviewDeferredException);
                }
                catch (FormatException error)
                {
                    throw WatchOperandError($"could not be resolved: {error.Message}", label);
                }
            }
        }
    }

    private static IEnumerable<(string Folder, string Key)> WatchPaths(Plan plan)
    {
        foreach (var data in plan.Nodes)
        {
            if (data.WatchPath?.Location is { } location)
                yield return location;
            if (data.Child is { } child)
                foreach (var nested in WatchPaths(child))
                    yield return nested;
        }
    }

    private string ResolveWatchOperand(Request source, string label, string type, string? inactiveValue = null)
    {
        // Preflight just the requested value and its activation dependencies. A named
        // subnet export can provide a path without opening any of its other terminals.
        var gate = source with { Kind = RequestKind.Gate };
        var pending = new Stack<IEnumerator<Request>>();
        var seen = new HashSet<Request>();
        // Validate each yielded dependency before advancing its parent. A wired
        // Input selector can then be resolved safely before choosing its binding.
        try
        {
            pending.Push(((IEnumerable<Request>)[source, gate]).GetEnumerator());
            while (pending.TryPeek(out var step))
            {
                token.ThrowIfCancellationRequested();
                if (!step.MoveNext())
                {
                    pending.Pop().Dispose();
                    continue;
                }
                var request = step.Current;
                if (!seen.Add(request))
                    continue;
                ValidateWatchRequest(request, label);
                pending.Push(EffectDependencies(request, selectInputBinding: true).GetEnumerator());
            }
        }
        finally
        {
            while (pending.TryPop(out var step))
                step.Dispose();
        }

        Resolve(gate);
        if (gate.Active)
            Resolve(source);
        var result = ResolvedResult(source);
        if (result is not null)
        {
            if (result.PreviewDeferred)
                throw new PreviewDeferredException($"Watch Folder {label} could not be resolved: {result.Error ?? LocalPreviewOnly}");
            if (result.Error is { } error)
                throw WatchOperandError($"could not be resolved: {error}", label);
            if (result.Series is not null)
                throw WatchOperandError($"requires a scalar {type}, not a per-file series.", label);

            if (gate.Active && !gate.Uncertain && !result.IsInactive && !result.HasLocalPreviewValues && result.Scalar is { } scalar)
                return scalar;
        }
        // A result-gated supplier can close a gate on error too. Only a cleanly
        // inactive selector is equivalent to false; don't mask such errors upstream.
        if (inactiveValue is not null && !gate.Active && !gate.Uncertain && result?.HasLocalPreviewValues != true &&
            !seen.Any(request => request.Kind == RequestKind.Gate &&
                request.Scope.Gates.TryGetValue((request.Node, request.Port!), out var active) && !active &&
                ResolvedResult(request) is { Error: not null } or { PreviewDeferred: true } or { HasLocalPreviewValues: true }))
            return inactiveValue;
        throw WatchOperandError($"requires a complete scalar {type} value before monitoring can start.", label);

        static NodeResult? ResolvedResult(Request request) =>
            request.Scope.Values.TryGetValue((request.Node, request.Port!), out var value) ? value.Result : null;
    }

    private static void ValidateWatchRequest(Request request, string label = "startup input")
    {
        var data = request.Scope.Plan.Nodes[request.Node];
        if (data.Node.Kind == WatchFolderNode.Id)
            throw WatchOperandError("cannot depend on a Watch Folder trigger.", label);
        if (request.Scope.Plan.Owners.ContainsKey(request.Node))
            throw WatchOperandError("cannot depend on a loop iteration.", label);
        if (request.Kind == RequestKind.Value && data.Child is null && (data.Definition.HasEffects || data.Definition.ReportsNotice))
            throw WatchOperandError($"cannot depend on the effectful node '{data.Definition.Name}'.", label);
    }

    private static IOException WatchOperandError(string detail, string label) => new($"Watch Folder {label} {detail}");
}
