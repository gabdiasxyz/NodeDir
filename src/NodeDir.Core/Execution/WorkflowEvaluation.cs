using System.Runtime.InteropServices;

namespace NodeDir.Core;

internal sealed partial class WorkflowEvaluation(string defaultFolder, string pathBase, bool execute, CancellationToken token,
    Action<WorkflowNotice>? reportNotice = null, WatchRun? watch = null, string watchPlaceholders = WorkflowRunner.DefaultWatchPlaceholders,
    DebugFileJournal? journal = null, OpenWithAuthorization? openWith = null, RunToolAuthorization? runTool = null)
{
    private readonly FileEntryKeys _keys = new();
    private PathReservations? _preview;
    private Action<string>? _checkWatchDestination;

    private static readonly object InitialFileGeneration = new();
    private readonly Dictionary<string, FileChange> _fileChanges = new(StringComparer.OrdinalIgnoreCase);
    private sealed record FileChange(int Epoch, bool ChangesContents, FileChange? Previous);
    private readonly HashSet<string> _changedFolders = new(StringComparer.OrdinalIgnoreCase);
    private int _epoch;
    private bool _deferredMutation;
    private readonly HashSet<string> _deferredFileChanges = new(StringComparer.OrdinalIgnoreCase);
    private const string LocalPreviewOnly = "A branch-local Preview value may differ on Run. Use Run to see this outcome.";
    internal const string AfterDeferred = "An earlier file operation could not be planned. Use Run to see the updated files.";

    public IReadOnlyDictionary<int, NodeResult> Evaluate(GraphData graph, ScalarPreviewCache? cache = null)
    {
        graph.Validate();
        int[] previewTriggers = !execute && !WatchWorkflow.ContainsNestedWatcher(graph)
            ? WatchIndices(graph).ToArray() : [];
        var previewWatchEvents = previewTriggers.Length > 0;
        var hasRouting = graph.HasConditionalRouting;
        var conditional = hasRouting || HasWiredInputDefaults(graph) || watch is not null || previewWatchEvents ||
            execute && graph.HasPreviewOnlyParameters;
        Plan? watchPaths = null;
        _preview = execute ? null : new(_keys);
        _checkWatchDestination = watch is not null ? watch.CheckDestination : null;
        if (!execute && WatchWorkflow.ContainsWatcher(graph))
        {
            var resolver = new WorkflowEvaluation(defaultFolder, pathBase, execute: false, token);
            watchPaths = resolver.ResolveWatchPaths(graph);
            var watched = WatchPaths(watchPaths).Select(path => path.Key).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (watched.Length != 0)
                _checkWatchDestination = new WatchRun(-1, NodeResult.Inactive, watched).CheckDestination;
        }
        var plan = Compile(graph, token, conditional, includePreviewParameters: !execute, watchPreview: previewWatchEvents,
            watchPaths: watchPaths, watchEvent: watch is not null || previewWatchEvents);
        if (previewWatchEvents)
            return PreviewWatchEvents(graph, plan, previewTriggers, hasRouting, watchPaths!);
        var reuse = !execute && !conditional && !graph.HasLoops && cache is not null
            ? new ScalarPass(cache, graph.Nodes.Length) : null;
        var results = conditional || graph.HasLoops ? RunConditional(new(plan, watchNode: watch?.Node))
            : Run(plan, new Dictionary<string, Signal>(), reuse: reuse).Results;
        reuse?.Publish();
        if (execute && _fileChanges.Count > 0)
            RunReport.ProjectNamedSelections(graph, results, IsCurrent);
        return results;
    }

    private static bool HasWiredInputDefaults(GraphData graph) =>
        graph.Links.Any(link => graph.Nodes[link.To].Kind == GraphPorts.Input) ||
        graph.Nodes.Any(node => node.Network is { } child && HasWiredInputDefaults(child));

    private static IEnumerable<int> WatchIndices(GraphData graph) =>
        Enumerable.Range(0, graph.Nodes.Length).Where(index => graph.Nodes[index].Kind == WatchFolderNode.Id);

    private static Plan Compile(GraphData graph, CancellationToken token, bool conditional = false,
        bool includePreviewParameters = true, bool watchPreview = false, bool resolvingWatchPaths = false, Plan? watchPaths = null,
        bool root = true, IReadOnlySet<string>? enclosingWires = null, bool watchEvent = false)
    {
        token.ThrowIfCancellationRequested();
        var loopTypes = GraphPorts.ResolveInferredTypes(graph);
        var incoming = graph.Links.ToLookup(link => link.To);
        var nodes = graph.Nodes.Select((node, index) =>
        {
            var definition = GraphPorts.Describe(node);
            var type = loopTypes.GetValueOrDefault(index, PortType.String);
            var inputs = GraphPorts.Inputs(node, type);
            var savedWatchPaths = watchPaths?.Nodes[index];
            var child = node.Network is { } network
                ? Compile(network, token, conditional, includePreviewParameters, watchPreview, resolvingWatchPaths, savedWatchPaths?.Child,
                    root: false, enclosingWires: incoming[index].Select(link => link.Target).ToHashSet(), watchEvent: watchEvent) : null;
            var settings = new Settings(node, definition, inputs, GraphPorts.Outputs(node, type), child) { WatchPath = savedWatchPaths?.WatchPath };
            if (includePreviewParameters && node.Kind == RunToolNode.Id)
                inputs = inputs.Where(port => port.Id == definition.InputId).ToArray();
            else if (settings.ReferencedParameters is { } referenced)
            {
                var wired = incoming[index].Select(link => link.Target).ToHashSet();
                var needed = referenced.SelectMany(id => settings.ParameterValues.WiredDependencies(id, wired.Contains)).ToHashSet();
                if (root && (node.Kind is CompareNode.Id or BuildStringNode.Id) && referenced.Length != 0)
                {
                    // A selected authored root literal can refer to sibling parameters.
                    // Never parse overrides, wired defaults, or Build String's local Input literals.
                    var parameters = new Dictionary<string, string>(node.Parameters);
                    var authored = new HashSet<string>();
                    var switched = new HashSet<string>();
                    foreach (var link in incoming[index])
                    {
                        var source = graph.Nodes[link.From];
                        if (source is not { Kind: GraphPorts.Input, CliInput: null, Port.Type: PortType.String } ||
                            incoming[link.From].Any(input => input.Target == InputNode.DefaultValue))
                            continue;
                        if (node.Kind == BuildStringNode.Id && (!source.Port.DefaultFromPromotion ||
                            !definition.Parameters.Any(parameter => parameter.Id == link.Target && settings.ParameterValues.FormatsInputDefault(parameter))))
                            continue;
                        var toggle = incoming[link.From].Any(input => input.Target == InputNode.SetDefault);
                        if (!toggle && source.Parameters.GetValueOrDefault(InputNode.SetDefault) != "true")
                            continue;
                        authored.Add(link.Target);
                        if (toggle) switched.Add(link.Target);
                        parameters[link.Target] = source.Parameters.GetValueOrDefault(InputNode.DefaultValue, "");
                    }
                    if (authored.Count != 0)
                    {
                        var values = new ParameterReferences.Values(node with { Parameters = parameters }, definition.Parameters);
                        needed = referenced.SelectMany(id => values.WiredDependencies(id, wired.Contains, authored.Contains)).ToHashSet();
                        if (node.Kind == BuildStringNode.Id && needed.Overlaps(switched))
                        {
                            bool AlwaysAuthored(string id) => authored.Contains(id) && !switched.Contains(id);
                            // Stop at switched operands until their literal is selected. Use the
                            // same parser for each possible continuation, including chained references.
                            var entries = referenced.SelectMany(id => values.WiredDependencies(id, wired.Contains, AlwaysAuthored)).Distinct().ToArray();
                            if (entries.Length < needed.Count)
                            {
                                var continuations = switched.Where(needed.Contains).ToDictionary(id => id, id => values.WiredDependencies(id,
                                    wired.Contains, other => other == id || AlwaysAuthored(other)).Where(other => other != id).ToArray());
                                settings = settings with { SwitchedBuildStringInputs = new(entries, continuations) };
                            }
                        }
                        else if (node.Kind == CompareNode.Id && referenced is [var operand] && switched.Contains(operand) && needed.SingleOrDefault(id => id != operand) is { } sibling)
                            settings = settings with { SwitchedCompareDependency = (operand, sibling) };
                    }
                }
                inputs = inputs.Where(port => referenced.Contains(port.Id) || needed.Contains(port.Id)).ToArray();
            }
            if (child is { DormantInputs.Count: > 0 })
            {
                var wired = incoming[index].Select(link => link.Target).ToHashSet();
                var needed = inputs.Where(port => !child.DormantInputs.Contains(port.Id))
                    .SelectMany(port => settings.ParameterValues.WiredDependencies(port.Id, wired.Contains)).ToHashSet();
                inputs = inputs.Where(port => !child.DormantInputs.Contains(port.Id) || needed.Contains(port.Id)).ToArray();
            }
            return settings with { Inputs = inputs };
        }).ToArray();
        var referencedLinks = graph.Links.Where(link => nodes[link.To].Inputs.Any(port => port.Id == link.Target)).ToArray();
        var excluded = includePreviewParameters && !watchPreview ? [] : referencedLinks.Where(link =>
            nodes[link.To].Definition.PreviewOnlyParameters && nodes[link.To].Inputs.Any(port => port.Id == link.Target && port.Parameter is not null)).ToHashSet();
        var loops = LoopScopes.Analyze(graph);
        // A folder operand belongs to startup, not to trigger activation, queue order,
        // or the work requested on each arrival. Keep its suppliers out of runtime roots
        // when their only consumers were startup operands.
        var watchLinks = resolvingWatchPaths ? [] : referencedLinks.Where(link => nodes[link.To].Node.Kind == WatchFolderNode.Id).ToHashSet();
        var runtimeLinks = referencedLinks.Where(link => !excluded.Contains(link) && !watchLinks.Contains(link)).ToArray();
        // Ownership is separate from dependency traversal. Removing a dormant wire
        // must not promote its supplier (or that supplier's inputs) to a Run root.
        var dormantLinks = graph.Links.Where(link => watchLinks.Contains(link) ||
            ((nodes[link.To].Node.Kind == CompareNode.Id || BuildStringNode.HasDynamicInputs(nodes[link.To].Node.Kind)) &&
             !nodes[link.To].Inputs.Any(port => port.Id == link.Target)) ||
            nodes[link.To].Child?.DormantInputs.Contains(link.Target) == true &&
            !nodes[link.To].Inputs.Any(port => port.Id == link.Target)).ToHashSet();
        // Propagate dormancy through Input boundaries, but not preview-only exclusions:
        // Watch Preview can still inspect those parameters and demand their suppliers.
        var dormantSuppliers = dormantLinks.Count == 0 ? []
            : UnusedSuppliers(dormantLinks, referencedLinks.Where(link => !watchLinks.Contains(link)).ToArray(), nodes.Length, loops, token).ToHashSet();
        var dormantInputs = dormantSuppliers.Select(index => nodes[index].Node).Where(node => node.Kind == GraphPorts.Input)
            .Select(node => node.Port!.Id).ToHashSet();
        var previewSuppliers = excluded.Count == 0 ? dormantSuppliers
            : UnusedSuppliers(excluded.Concat(dormantLinks), runtimeLinks, nodes.Length, loops, token).ToHashSet();
        bool IsScheduled(SavedLink link) => !previewSuppliers.Contains(link.From) && !previewSuppliers.Contains(link.To);
        var runtime = excluded.Count == 0 && dormantLinks.Count == 0 ? graph : graph with
        {
            Links = graph.Links.Except(dormantLinks).Where(link => !excluded.Contains(link) && IsScheduled(link)).ToArray()
        };
        var scheduledLinks = runtimeLinks.Where(IsScheduled).ToArray();
        var inputs = (watchPreview ? runtimeLinks.Where(link => !dormantSuppliers.Contains(link.From) && !dormantSuppliers.Contains(link.To))
            : scheduledLinks).ToDictionary(link => (link.To, link.Target));
        var previewInputs = includePreviewParameters ? excluded.ToDictionary(link => (link.To, link.Target)) : [];
        var savedOrder = Enumerable.Range(0, nodes.Length);
        // These links still establish ownership and possible Watch reach. Only
        // the queue planner distinguishes them from unconditional dependencies.
        var switchedLinks = resolvingWatchPaths ? [] : scheduledLinks.Where(link => nodes[link.To].SwitchedBuildStringInputs is { } template &&
            !template.Entries.Contains(link.Target)).ToHashSet();
        var producers = runtime.Links.Select(link => link.From).ToHashSet();
        var demandOnly = new HashSet<int>();
        HashSet<string> loopDemandInputs = [];
        if (!resolvingWatchPaths)
        {
            var loopSeeds = loops.Where(loop => loop.HasWiredCount).Select(loop => loop.In)
                .Concat(scheduledLinks.Where(link => nodes[link.To].Child?.LoopDemandInputs.Contains(link.Target) == true)
                    .Select(link => link.To)).Distinct().ToArray();
            if (conditional || loopSeeds.Length > 0)
                demandOnly = DemandOnlyNodes(runtime, scheduledLinks, loops, loopSeeds, conditional, !root || watchEvent,
                    token, out loopDemandInputs);
        }

        var queue = resolvingWatchPaths ? null : RunQueueSchedule.Plan(runtime with { Links = scheduledLinks }, token, conditional,
            watchEvent, loops, enclosingWires, switchedLinks, demandOnly, producers);
        var roots = (queue?.Roots.Concat(savedOrder) ?? savedOrder).ToArray();
        var outerRoots = loops.Length > 0 && queue is not null ? queue.OuterRoots.Concat(savedOrder).ToArray() : roots;
        return new(nodes, inputs, roots, outerRoots, producers, queue, loops, demandOnly, previewSuppliers, previewInputs, dormantInputs,
            loopDemandInputs);
    }

    private static IEnumerable<int> UnusedSuppliers(IEnumerable<SavedLink> ignoredLinks, SavedLink[] activeLinks,
        int nodeCount, LoopScope[] loops, CancellationToken token)
    {
        // Suppress suppliers whose remaining consumers are all skipped, without
        // making a shared producer (or the destination's siblings) demand-only.
        var edges = activeLinks.Select(link => (link.From, link.To)).Concat(LoopBoundaryEdges(loops)).ToArray();
        var incoming = edges.ToLookup(edge => edge.To, edge => edge.From);
        var consumers = new int[nodeCount];
        foreach (var edge in edges)
            consumers[edge.From]++;
        var pending = new Queue<int>(ignoredLinks.Select(link => link.From));
        var skipped = new HashSet<int>();
        while (pending.TryDequeue(out var index))
        {
            token.ThrowIfCancellationRequested();
            if (consumers[index] != 0 || !skipped.Add(index))
                continue;
            yield return index;
            foreach (var supplier in incoming[index])
                if (--consumers[supplier] == 0)
                    pending.Enqueue(supplier);
        }
    }

    private static IEnumerable<(int From, int To)> LoopBoundaryEdges(LoopScope[] loops) => loops.SelectMany(loop =>
        new[] { (From: loop.In, To: loop.Out), (From: loop.Metadata, To: loop.Out) });

    private static HashSet<int> DemandOnlyNodes(GraphData graph, SavedLink[] scheduledLinks, LoopScope[] loops, int[] loopSeeds,
        bool conditional, bool selectiveOutputs, CancellationToken token, out HashSet<string> loopDemandInputs)
    {
        // A route can suppress suppliers as well as its own downstream consumers. Keep
        // their connected component demand-driven, without reordering independent roots.
        var edges = graph.Links.Select(link => (link.From, link.To)).Concat(LoopBoundaryEdges(loops));
        var neighbors = edges.SelectMany(edge => new[] { edge, (From: edge.To, To: edge.From) })
            .ToLookup(edge => edge.From, edge => edge.To);
        // HasConditionalOutputs includes subnets with routing inside them. Ordinary
        // subnets only need demand scheduling when connected to another seed.
        // At the root, a named output in an ordinary run is just an observer.
        var seeds = conditional ? Enumerable.Range(0, graph.Nodes.Length).Where(index =>
            GraphData.HasConditionalOutputs(graph.Nodes[index]) ||
            graph.Nodes[index].Kind == GraphPorts.Input || selectiveOutputs && graph.Nodes[index].Kind == GraphPorts.Output)
            .Concat(graph.Links.Except(scheduledLinks).Select(link => link.To))
            .Concat(SharedWatchDependents(graph, scheduledLinks, token)) : [];
        // A dynamically zero or invalid count must not schedule a VALUE-only supplier
        // as an eager root. Shared suppliers remain available to other consumers.
        var demandOnly = new HashSet<int>();
        Visit(loopSeeds);
        // A wired parent supplier must remain demand-only too if this component
        // reaches it through an Input boundary. Keep these seeds separate from routing.
        loopDemandInputs = demandOnly.Select(index => graph.Nodes[index]).Where(node => node.Kind == GraphPorts.Input && node.CliInput is null)
            .Select(node => node.Port!.Id).ToHashSet();
        Visit(seeds);
        return demandOnly;

        void Visit(IEnumerable<int> roots)
        {
            var pending = new Queue<int>(roots);
            while (pending.TryDequeue(out var index))
            {
                token.ThrowIfCancellationRequested();
                if (demandOnly.Add(index))
                    foreach (var neighbor in neighbors[index])
                        pending.Enqueue(neighbor);
            }
        }
    }

    private static IEnumerable<int> SharedWatchDependents(GraphData graph, SavedLink[] links, CancellationToken token)
    {
        var watchers = WatchIndices(graph).ToArray();
        if (watchers.Length < 2)
            yield break;
        // Where triggers meet, an arrival can deactivate a required input. Keep those
        // components demand-driven, but do not reorder independent eager Watch branches.
        var outgoing = links.ToLookup(link => link.From, link => link.To);
        var first = new Dictionary<int, int>();
        var shared = new HashSet<int>();
        var pending = new Queue<(int Node, int Watcher)>(watchers.Select(index => (index, index)));
        while (pending.TryDequeue(out var item))
        {
            token.ThrowIfCancellationRequested();
            var (node, watcher) = item;
            if (!first.TryAdd(node, watcher))
            {
                if (first[node] == watcher || !shared.Add(node))
                    continue;
                yield return node;
            }
            foreach (var target in outgoing[node])
                pending.Enqueue((target, watcher));
        }
    }

    internal static void ValidateCollapseOrder(GraphData original, GraphData candidate, int[] selected)
    {
        var before = Compile(original, default);
        var after = Compile(candidate, default);
        var position = selected[0];
        var remaining = Enumerable.Range(0, before.Nodes.Length).Except(selected).ToArray();
        var expanded = StaticOrder(after).SelectMany(index => index == position
            // Existing subnets are unchanged and execute as units. Ignore only the new boundaries.
            ? StaticOrder(after.Nodes[position].Child!).Where(inner => inner < selected.Length).Select(inner => selected[inner])
            : new[] { remaining[index < position ? index : index - 1] });
        if (!StaticOrder(before).SequenceEqual(expanded))
            throw new InvalidDataException("Collapsing these nodes would change the workflow execution order. Select a different group.");
        if (MayReorderFileOperationsAfterInputError(before, selected))
            throw new InvalidDataException("Collapsing these nodes could change the workflow execution order after an upstream error. Select a different group.");
    }

    private static bool MayReorderFileOperationsAfterInputError(Plan plan, int[] selected)
    {
        var inside = selected.ToHashSet();
        var hasWrites = plan.Nodes.Any(HasEffects);
        var groupsFileOperations = selected.Length > 1 && selected.Length < plan.Nodes.Length &&
            selected.Any(node => IsOrderSensitive(plan.Nodes[node]));
        var pending = new Stack<(int Node, bool ConsumerInside)>();
        for (var node = 0; node < plan.Nodes.Length; node++)
        {
            var data = plan.Nodes[node];
            var consumerInside = inside.Contains(node);
            if (!data.ShortCircuitsInputs || (!consumerInside && !groupsFileOperations))
                continue;
            // A failed first (or later) connected input can skip every following dependency.
            foreach (var port in data.Inputs.Where(port => plan.Links.ContainsKey((node, port.Id))).Skip(1))
                pending.Push((plan.Links[(node, port.Id)].From, consumerInside));
        }

        // The wrapper eagerly resolves crossing inputs, including those feeding a skipped
        // dependency inside the selection. It also groups fallback roots: even if a consumer
        // skips a selected dependency, another selected node can run the whole group earlier.
        var visited = new HashSet<(int, bool)>();
        while (pending.TryPop(out var item))
        {
            if (!visited.Add(item))
                continue;
            var (node, consumerInside) = item;
            var data = plan.Nodes[node];
            if (inside.Contains(node)
                ? groupsFileOperations && (!consumerInside || IsOrderSensitive(data))
                : consumerInside && IsOrderSensitive(data))
                return true;
            foreach (var port in data.Inputs)
                if (plan.Links.TryGetValue((node, port.Id), out var source))
                    pending.Push((source.From, consumerInside));
        }
        return false;

        static bool HasEffects(Settings data) => data.Child is { } child
            ? child.Nodes.Any(HasEffects)
            : data.Definition.HasEffects;

        // Caching a read on the other side of an intervening write can change later effects.
        bool IsOrderSensitive(Settings data) => data.Child is { } child
            ? child.Nodes.Any(IsOrderSensitive)
            : data.Definition.ReportsNotice || data.Definition.HasEffects || (hasWrites && data.Node.Kind is "goto" or CompareFoldersNode.Id or "filter-by-extension" or "sort" or "select-range" or "distinct-files"
                or CheckApplicationNode.Id or "read-property" or HashFilesNode.Id or ReadTextNode.Id or "file-set-operations" or "group-set-operations" or "select-group" or FlattenGroupsNode.Id);
    }

    // Follow the same roots and port-ordered DFS as Run, without evaluating any nodes.
    private static IEnumerable<int> StaticOrder(Plan plan)
    {
        var completed = new bool[plan.Nodes.Length];
        var pending = new Stack<Frame>();
        foreach (var root in plan.Roots)
        {
            if (completed[root])
                continue;
            pending.Push(new(root));
            while (pending.TryPeek(out var frame))
            {
                var inputs = plan.Nodes[frame.Node].Inputs;
                if (frame.Next == inputs.Length)
                {
                    pending.Pop();
                    completed[frame.Node] = true;
                    yield return frame.Node;
                }
                else if (plan.Links.TryGetValue((frame.Node, inputs[frame.Next++].Id), out var source) && !completed[source.From])
                    pending.Push(new(source.From));
            }
        }
    }

    private NetworkResult Run(Plan plan, IReadOnlyDictionary<string, Signal> external, Predicate<int>? includeRoot = null,
        string reportPrefix = "", IReadOnlyDictionary<string, Signal>? incoming = null, ScalarPass? reuse = null)
    {
        var results = new Dictionary<int, NodeResult>();
        var values = new Dictionary<(int, string), Signal>();
        var exports = new Dictionary<string, Signal>();
        var pending = new Stack<Frame>();
        foreach (var node in plan.Roots)
        {
            token.ThrowIfCancellationRequested();
            if (results.ContainsKey(node) || plan.PreviewSuppliers.Contains(node) || includeRoot?.Invoke(node) == false)
                continue;
            Push(node);
            while (pending.TryPeek(out var frame))
            {
                token.ThrowIfCancellationRequested();
                var data = plan.Nodes[frame.Node];
                if (frame.Next == data.Inputs.Length)
                {
                    EvaluateReady(frame, data);
                    continue;
                }
                var port = data.Inputs[frame.Next];
                if (plan.Links.TryGetValue((frame.Node, port.Id), out var source))
                {
                    if (!results.ContainsKey(source.From))
                    {
                        Push(source.From);
                        continue;
                    }
                    var signal = values[(source.From, source.Source)];
                    if (signal.Result.Error is { } error && data.ShortCircuitsInputs && !data.UsesRowSequence(port.Id, signal))
                    {
                        var name = plan.Nodes[source.From].Definition.Name;
                        Complete(data, signal.Result.PreviewDeferred ? Defer(data, $"{name}: {error}")
                            : new([], $"Fix the upstream node: {name}. {error}"), _epoch);
                        continue;
                    }
                    frame.Inputs.Add(port.Id, signal);
                }
                frame.Next++;
            }
        }
        return new(results, exports);

        void Push(int node) => pending.Push(new(node));

        void Complete(Settings data, NodeResult result, int epoch, Dictionary<string, Signal>? outputs = null, MutationAncestry? ancestry = null,
            ParameterReferences.Part[]? template = null, bool scalarRenderFailed = false, InputDefaultSource defaultSource = InputDefaultSource.None)
        {
            var frame = pending.Pop();
            results.Add(frame.Node, scalarRenderFailed ? result with { Error = null } : result);
            for (var i = 0; i < data.Outputs.Length; i++)
            {
                var port = data.Outputs[i];
                var ordinary = i == 0 ? result : result.Ports.GetValueOrDefault(port.Id) ?? new NodeResult([], result.Error, result.Warning)
                { PreviewDeferred = result.PreviewDeferred };
                values.Add((frame.Node, port.Id), outputs?.GetValueOrDefault(port.Id) ?? new(ordinary.WithoutNotice().WithoutPreviewEffects(), epoch,
                    ancestry, template, scalarRenderFailed, defaultSource));
            }
        }

        void EvaluateReady(Frame frame, Settings data)
        {
            var node = data.Node;
            if (node.Kind == GraphPorts.Input)
            {
                var id = node.Port!.Id;
                var signal = node.CliInput is { } cli ? new Signal(cli, 0) : incoming?.GetValueOrDefault(id) ??
                    (node.Parameters.GetValueOrDefault(InputNode.SetDefault) == "true" ? InputLiteral(node)
                        : external.GetValueOrDefault(id) ?? RequiredInput(node));
                Complete(data, signal.Result.AsSelection(), signal.Epoch, ancestry: signal.Ancestry, template: signal.Template,
                    scalarRenderFailed: signal.ScalarRenderFailed, defaultSource: signal.DefaultSource);
                return;
            }
            if (node.Kind == GraphPorts.Output)
            {
                var signal = frame.Inputs.GetValueOrDefault(GraphPorts.Boundary) ?? new(new([], $"Connect {node.Port!.Label} to Output."), _epoch);
                exports.Add(node.Port!.Id, signal);
                Complete(data, OutputSelection(node, signal), signal.Epoch);
                return;
            }
            if (data.Child is { } child)
            {
                var bindings = new Dictionary<string, Signal>(frame.Inputs);
                foreach (var port in data.Inputs)
                    if (!bindings.ContainsKey(port.Id))
                        bindings.Add(port.Id, ResolveBinding(data, port, frame.Inputs));
                var inner = Run(child, bindings, reportPrefix: reportPrefix + RunReport.NodeLabel(data.Definition.Name, frame.Node) + " / ",
                    incoming: frame.Inputs);
                var primary = data.Outputs.FirstOrDefault() is { } first ? inner.Exports[first.Id].Result : new NodeResult([]);
                var result = SubnetResult(primary, inner.Results, inner.Exports);
                Complete(data, result, _epoch, inner.Exports);
                return;
            }

            var eligible = reuse?.Eligible(plan, frame, node) == true;
            if (eligible && reuse!.Reuse(frame, node) is { } cached)
            {
                Complete(data, cached, _epoch);
                return;
            }
            var evaluated = EvaluateOperator(plan, frame.Node, frame.Inputs, reportPrefix);
            if (eligible)
                reuse!.Remember(frame, node, evaluated.Result);
            Complete(data, evaluated.Result, evaluated.Epoch, ancestry: evaluated.Ancestry, template: evaluated.Template);
        }
    }

    private static NodeResult OutputSelection(SavedNode output, Signal signal)
    {
        var selection = signal.Result.AsSelection();
        // Only the recorded Output uses this snapshot epoch; the exported signal stays unchanged.
        return output.Port!.Type == PortType.Files ? selection with { SelectionEpoch = signal.Epoch } : selection;
    }

    private Signal InputLiteral(SavedNode node) => ParseInputLiteral(node.Port!,
        node.Parameters.GetValueOrDefault(InputNode.DefaultValue, "")) with
    {
        DefaultSource = node.Port!.Type != PortType.String ? InputDefaultSource.None :
            node.Port.DefaultFromPromotion ? InputDefaultSource.PromotedField : InputDefaultSource.LocalLiteral
    };

    private static Signal RequiredInput(SavedNode node) => new(new([], $"Input '{node.Port!.Label}' requires a value."), 0);

    private Signal ParseInputLiteral(BoundaryPort port, string text)
    {
        var epoch = port.Type.IsFileFlow() ? _epoch : 0;
        return new(ProjectInputs.Parse(port, text, pathBase, cli: false,
            deferSelection: _preview is null ? null : InputPreviewDeferral, snapshotEpoch: epoch), epoch);
    }

    private string? InputPreviewDeferral(string path)
    {
        // Input paths are literal and, if accepted, already name ordinary local entries.
        // Compare with the planning ledger without probing or enumerating the operand here.
        if (_deferredMutation || _deferredFileChanges.Contains(path) || _deferredFileChanges.Any(file =>
            string.Equals(Path.GetDirectoryName(file), path, StringComparison.OrdinalIgnoreCase)))
            return AfterDeferred;
        if (_changedFolders.Contains(path))
            return "An earlier node plans changes in this folder. Use Run to see the updated files.";
        return _preview!.ContainsResolvedFile(path) || _preview.IsResolvedVacated(path)
            ? "An earlier node plans changes to this path. Use Run to see the updated files." : null;
    }

    private NodeResult SubnetResult(NodeResult primary, Dictionary<int, NodeResult> results, Dictionary<string, Signal> exports)
    {
        var summarize = PreviewFileEffects.Summarize(results.Values);
        return summarize(primary) with
        {
            // Keep child effects out of the wrapper; reporting walks actual operators once.
            Effect = null, InvalidatedPaths = [], Children = results,
            PlannedRemovals = _preview is null ? [] : results.Values.Where(output => !output.IsInspection)
                .SelectMany(output => output.PlannedRemovals).ToArray(),
            PreviewRemovalOccurrences = _preview is null ? null : results.Values.Where(output => !output.IsInspection)
                .SelectMany(output => output.PreviewRemovalOccurrences ?? Enumerable.Repeat<PreviewFileOccurrence?>(null, output.PlannedRemovals.Count)).ToArray(),
            PlannedRemovalAttributes = _preview is null ? [] : results.Values.Where(output => !output.IsInspection)
                .SelectMany(output => output.PlannedRemovalAttributes).ToArray(),
            PlaceholderRemovals = _preview is null ? null : results.Values.Where(output => !output.IsInspection)
                .SelectMany(output => output.PlaceholderRemovals ?? Enumerable.Repeat<PlaceholderFile?>(null, output.PlannedRemovals.Count)).ToArray(),
            Ports = exports.ToDictionary(pair => pair.Key, pair => summarize(pair.Value.Result))
        };
    }

    private Signal EvaluateOperator(Plan plan, int index, IReadOnlyDictionary<string, Signal> inputs, string reportPrefix, MutationAncestry? gateAncestry = null)
    {
        var data = plan.Nodes[index];
        var node = data.Node;
        if (data.WatchPath?.Error is { } pathError)
            return new(new([], pathError) { PreviewDeferred = data.WatchPath.Deferred }, _epoch);
        var file = inputs.GetValueOrDefault(data.Definition.InputId);
        var isQueue = node.Kind == RunQueueNode.Id;
        var previewRunTool = !execute && node.Kind == RunToolNode.Id;
        var toolExecution = execute && node.Kind == RunToolNode.Id ? new RunToolExecution(reportPrefix + RunReport.NodeLabel(data.Definition.Name, index)) : null;
        if (!execute && !previewRunTool && (data.Definition.HasEffects || node.Kind == BranchNode.Id) &&
            inputs.Any(input => input.Value.Result.HasLocalPreviewValues && (data.Definition.HasEffects || input.Key == BranchNode.Condition)))
            return new(Defer(data, LocalPreviewOnly), _epoch);

        if (!data.Definition.ForwardsInput && !isQueue && node.Kind != BranchNode.Id &&
            (_deferredMutation && (node.Kind == CreateFolderNode.Id || inputs.Values.Any(signal => signal.Result.Files.Count > 0)) ||
             _deferredFileChanges.Count > 0 && inputs.Values.Any(signal => AffectedByBoundedChange(signal.Result))))
        {
            return new(Defer(data, AfterDeferred), _epoch);
        }
        var localPreview = !execute && inputs.Values.Any(signal => signal.Result.HasLocalPreviewValues);
        var bindings = new OperatorParameterBindings(data, inputs);
        if (bindings.BindWiredValues() is { } wiredError)
            return new(MarkIfLocal(new([], wiredError)), _epoch);
        var ancestry = execute ? null : MutationAncestry.Combine(inputs.Values, gateAncestry);
        var observe = !execute && (!data.Definition.HasEffects || previewRunTool);
        HashSet<int>? ancestorEpochs = null;
        Func<string, int, bool> isCurrent = observe ? IsCurrentForObservation : IsCurrent;
        Signal evaluated;
        try
        {
            // Validate wired values before the Debug guard, but resolve templates only after it.
            if (execute && journal is not null && data.Definition.HasEffects && !DebugFileJournal.SupportsEffect(data.Definition.Id))
                throw journal.Refuse($"{data.Definition.Name} cannot run in Debug Mode because its effects are not reversible.");
            IReadOnlyDictionary<string, ParameterReferences.Part[]> templates = new Dictionary<string, ParameterReferences.Part[]>();
            List<string> templateWarnings = [];
            if (!previewRunTool && bindings.BindTemplates(token, out templates, out templateWarnings) is { } templateError)
                return new(MarkIfLocal(new([], templateError)), _epoch);
            var selection = observe && file is not null ? file.Result with { SelectionEpoch = file.Epoch } : file?.Result;
            var result = data.Definition.Evaluate(new(defaultFolder, pathBase, bindings.Parameters, selection, _preview, token,
                file is null ? null : path => isCurrent(path, file.Epoch), node.VariableType, execute ? null : ReadPreviewFolder)
            {
                WatchPlaceholders = watchPlaceholders,
                WatchSelection = watch is not null && node.Kind == WatchFolderNode.Id ? watch.Selection : null,
                WatchPreviewFolder = data.WatchPath?.Location,
                CheckWatchDestination = _checkWatchDestination,
                PublishStagedFile = watch?.PublishStagedFile,
                Journal = execute ? journal : null,
                OpenWith = execute ? openWith : null,
                RunTool = execute ? runTool : null,
                ToolExecution = toolExecution,
                ValueTypes = bindings.ResolveValueTypes(plan, index),
                SeriesInputs = bindings.SeriesInputs,
                StringTemplates = templates,
                RowTemplates = bindings.RowTemplates,
                FileSelectionEpoch = file?.Epoch ?? _epoch,
                FileGeneration = FileGenerationAt,
                CurrentEpoch = _epoch,
                IsCurrentAtEpoch = IsCurrent,
                IsVisibleAtEpoch = observe ? isCurrent : null,
                PreviewMembersUncertain = execute ? null : PreviewMembersUncertain,
                ChangedBetweenEpochs = observe ? ChangedBetweenEpochs : null,
                HasAncestorContentChange = observe ? path => LatestObservedChange(path)?.ChangesContents == true : null,
                FileKey = _keys.GetKey,
                IsPreviewTreeEmpty = execute ? null : IsPreviewFolderEmpty,
                OutputTypes = data.Outputs.ToDictionary(p => p.Id, p => p.Type),
                ExtraInputs = data.Definition.ExtraInputs?.Where(port => inputs.ContainsKey(port.Id))
                    .ToDictionary(port => port.Id, port => port.Type == PortType.Files
                        ? CurrentSelection(inputs[port.Id], isCurrent, observe) : inputs[port.Id].Result)
            });
            if (toolExecution is not null)
                result = result with { ToolExecution = toolExecution };
            if (templateWarnings.Count > 0)
            {
                if (result.Warning is { } warning) templateWarnings.Add(warning);
                result = result with { Warning = string.Join("\n", templateWarnings) };
            }
            if (!execute && data.Definition.HasEffects && result.PreviewDeferred)
            {
                if (result.DeferredMutationPaths is { } paths)
                    foreach (var path in paths)
                        _deferredFileChanges.Add(_keys.GetKey(path));
                else
                    _deferredMutation = true;
            }
            if (localPreview)
                result = MarkLocalPreview(result);
            if (_preview is not null)
                result = PreviewFileEffects.IdentifyOutputs(result);
            if (result.InvalidatedPaths.Count > 0)
            {
                _epoch++;
                if (!execute)
                    ancestry = new(_epoch, ancestry is null ? [] : [ancestry]);
                foreach (var path in result.InvalidatedPaths)
                {
                    var key = _keys.GetKey(path);
                    var previous = _fileChanges.GetValueOrDefault(key);
                    if (previous?.Epoch == _epoch)
                        continue;
                    _fileChanges[key] = new(_epoch, !execute && _preview!.HasPlannedContentChange(key), previous);
                }
            }
            if (!execute && result.Effect is not null)
                foreach (var path in result.InvalidatedPaths.Concat(result.Files.Where((path, row) => !result.IsPlaceholderAt(row) && result.PlannedFiles?.Contains(path) == true)))
                    _changedFolders.Add(_keys.GetFolderKey(Path.GetDirectoryName(path)!));
            if (result.Ports.Count > 0)
                result = result with { Ports = result.Ports.ToDictionary(pair => pair.Key,
                    pair => pair.Value is { RelatedFiles: not null, RelatedEpoch: null, RelatedSourceEpochs: null }
                        ? pair.Value with { RelatedEpoch = _epoch } : pair.Value) };
            var forwardedTemplate = data.Definition.ForwardsInput && result.Scalar is { } scalar && scalar == file?.Result.Scalar
                ? file.Template : null;
            evaluated = new(result, result.SelectionEpoch ?? (isQueue ? file?.Epoch ?? _epoch : _epoch), ancestry, forwardedTemplate);
        }
        catch (PreviewDeferredException error) when (!execute)
        {
            return new(Defer(data, error.Message), _epoch);
        }
        catch (Exception error) when (error is FormatException or ArithmeticException)
        {
            return new(MarkIfLocal(new([], error.Message) { ToolExecution = toolExecution }), _epoch);
        }
        catch (Exception error) when (IsFileError(error))
        {
            return new(MarkIfLocal(new([], error.GetBaseException().Message) { ToolExecution = toolExecution }), _epoch);
        }
        if (execute && evaluated.Result.Notice is { } notice)
            reportNotice?.Invoke(notice);
        return evaluated;

        NodeResult MarkIfLocal(NodeResult result) => localPreview ? MarkLocalPreview(result) : result;

        bool IsCurrentForObservation(string path, int epoch)
        {
            var visible = LatestObservedChange(path, epoch) is null;
            localPreview |= visible && !IsCurrent(path, epoch);
            return visible;
        }

        bool ChangedBetweenEpochs(string path, int after, int through)
        {
            if (after >= through)
                return false;
            for (var change = _fileChanges.GetValueOrDefault(_keys.GetKey(path)); change is not null && change.Epoch > after; change = change.Previous)
                if (change.Epoch <= through)
                    return true;
            return false;
        }

        FileChange? LatestObservedChange(string path, int after = 0)
        {
            if (ancestry is null || _fileChanges.GetValueOrDefault(_keys.GetKey(path)) is not { } change || change.Epoch <= after)
                return null;
            ancestorEpochs ??= ancestry.CollectEpochs();
            for (; change is not null && change.Epoch > after; change = change.Previous)
                if (ancestorEpochs.Contains(change.Epoch))
                    return change;
            return null;
        }
    }

    private NodeResult CurrentSelection(Signal signal, Func<string, int, bool>? isCurrent = null, bool preserveEpoch = false)
    {
        var result = signal.Result;
        isCurrent ??= IsCurrent;
        var rows = Enumerable.Range(0, result.Files.Count).Where(row => result.IsPlaceholderAt(row) || isCurrent(result.Files[row], result.FileEpochAt(row, signal.Epoch))).ToArray();
        return result.SelectRows(rows) with { SelectionEpoch = preserveEpoch ? signal.Epoch : result.SelectionEpoch, Warning = rows.Length < result.Files.Count
            ? "Some selected files were already renamed by an earlier node." : null };
    }

    private bool IsCurrent(string file, int epoch) => (_fileChanges.GetValueOrDefault(_keys.GetKey(file))?.Epoch ?? 0) <= epoch;

    private object FileGenerationAt(string path, int epoch)
    {
        if (_fileChanges.Count == 0)
            return InitialFileGeneration;
        // A still-visible Preview row can precede a later mutation on a sibling branch.
        var change = _fileChanges.GetValueOrDefault(_keys.GetKey(path));
        while (change is not null && change.Epoch > epoch)
            change = change.Previous;
        return change ?? InitialFileGeneration;
    }

    private IReadOnlyList<string> ReadPreviewFolder(string folder)
    {
        if (_deferredMutation)
            throw new PreviewDeferredException(AfterDeferred);
        if ((_changedFolders.Count > 0 || _preview!.HasPlannedFolders) &&
            IsPreviewFolderEmpty(_keys.GetFolderKey(folder), maxDepth: 0))
            return [];
        return FileNodes.ListFolder(folder);
    }

    private bool IsPreviewFolderEmpty(string key, int maxDepth)
    {
        if (_deferredMutation)
            throw new PreviewDeferredException(AfterDeferred);
        var prefix = Path.EndsInDirectorySeparator(key) ? key : key + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (_changedFolders.Contains(key) || (maxDepth > 0 && _changedFolders.Any(folder =>
            folder.StartsWith(prefix, comparison) && folder.AsSpan(prefix.Length).Count(Path.DirectorySeparatorChar) < maxDepth)))
            throw new PreviewDeferredException("An earlier node plans changes in this folder. Use Run to see the updated files.");
        var preview = _preview!;
        return preview.IsPlannedFolder(key) && (preview.IsResolvedVacated(key) || FileSafety.ReadAttributes(key) is null);
    }

    private static NodeResult MarkLocalPreview(NodeResult result) => (result is { Error: { } error, PreviewDeferred: false }
        ? result with { Error = $"{error} {LocalPreviewOnly}", PreviewDeferred = true } : result).AsLocalPreview();

    private bool AffectedByBoundedChange(NodeResult selection) =>
        selection.Files.Where((_, row) => !selection.IsPlaceholderAt(row)).Any(Affected) ||
        selection.RelatedFiles?.Values.Any(Affected) == true ||
        selection.Series?.Rows.Any(row => !row.IsPlaceholder && Affected(row.SourcePath)) == true;

    private bool Affected(string path) => _deferredFileChanges.Contains(_keys.GetKey(path));

    private bool PreviewMembersUncertain(NodeResult selection) =>
        _deferredMutation && selection.Files.Count > 0 || _deferredFileChanges.Count > 0 && AffectedByBoundedChange(selection);

    private NodeResult Defer(Settings data, string error)
    {
        _deferredMutation |= data.Definition.HasEffects;
        return new([], error) { PreviewDeferred = true };
    }

    private static bool IsFileError(Exception error) => error switch
    {
        AggregateException group => group.Flatten().InnerExceptions.All(IsFileError),
        ExternalException => true,
        _ => FileSafety.IsFileError(error)
    };

    private sealed record Settings(SavedNode Node, NodeDefinition Definition, GraphPort[] Inputs, GraphPort[] Outputs, Plan? Child)
    {
        public ParameterReferences.Values ParameterValues { get; } = new(Node, Definition.Parameters);
        public string[]? ReferencedParameters { get; } = Definition.ReferencedInputs?.Invoke(Node.Parameters);
        public (string Operand, string Dependency)? SwitchedCompareDependency { get; init; }
        public SwitchedTemplateInputs? SwitchedBuildStringInputs { get; init; }
        public bool ShortCircuitsInputs => Child is null && Node.Kind != GraphPorts.Output;
        public bool UsesRowSequence(string id, Signal signal) => signal.ScalarRenderFailed &&
            (Definition.RowSequenceExpressions?.Contains(id) == true ||
                signal.Template is { } template && ParameterReferences.HasAttributes(template)) &&
            Definition.Parameters.Any(parameter => parameter.Id == id && ParameterValues.Formats(parameter));
        public WatchPath? WatchPath { get; set; }
    }
    private sealed record Plan(Settings[] Nodes, Dictionary<(int, string), SavedLink> Links, int[] Roots,
        int[] OuterRoots, HashSet<int> Producers, RunQueueSchedule.Schedule? Queue, LoopScope[] Loops, HashSet<int> DemandOnly,
        HashSet<int> PreviewSuppliers, Dictionary<(int, string), SavedLink> PreviewLinks, HashSet<string> DormantInputs,
        HashSet<string> LoopDemandInputs)
    {
        public Dictionary<int, LoopScope> Owners { get; } = Loops.SelectMany(loop => loop.Members.Select(node => (node, loop)))
            .ToDictionary(entry => entry.node, entry => entry.loop);
        public Dictionary<string, int> OutputNodes { get; } = Nodes.Select((data, index) => (data.Node, index))
            .Where(entry => entry.Node.Kind == GraphPorts.Output).ToDictionary(entry => entry.Node.Port!.Id, entry => entry.index);
        private int[]? _outerTerminals;
        private readonly Dictionary<int, int[]> _loopTerminals = [];
        private readonly Dictionary<(int Scope, bool Watch), Dictionary<int, HashSet<int>>> _supplierPrefixes = [];
        private ILookup<int, int>? _consumers;

        public Dictionary<int, HashSet<int>> SupplierPrefixes(LoopScope? loop, bool watchEvent, CancellationToken token)
        {
            var key = (loop?.Out ?? -1, watchEvent);
            if (_supplierPrefixes.TryGetValue(key, out var prefixes))
                return prefixes;
            prefixes = [];
            var queue = Queue!;
            var pending = new Queue<(int Node, int Order)>();
            // The Files chain keeps its own queue order. Carry any earlier scalar
            // supplier's slot through later consumers without advancing their values.
            // Arrival terminals can own suppliers even outside a routed component.
            var candidates = loop?.Members ?? (watchEvent ? Enumerable.Range(0, Nodes.Length) : DemandOnly);
            foreach (var node in candidates)
            {
                token.ThrowIfCancellationRequested();
                var data = Nodes[node];
                if (!CanVisit(node) || data.Node.Kind == BranchNode.Id || !data.Inputs.Any(port => port.Type.IsFileFlow() && Links.ContainsKey((node, port.Id))))
                    continue;
                foreach (var port in data.Inputs)
                    if (!port.Type.IsFileFlow() && Links.TryGetValue((node, port.Id), out var link) &&
                        (loop?.Members.Contains(link.From) == true ? queue.Priorities : queue.OuterPriorities)[link.From] is { } order)
                        pending.Enqueue((node, order));
            }
            if (pending.Count > 0)
                _consumers ??= Links.Values.ToLookup(link => link.From, link => link.To);
            while (pending.TryDequeue(out var visit))
            {
                token.ThrowIfCancellationRequested();
                var (node, order) = visit;
                if (!CanVisit(node) || (loop is null ? queue.OuterPriorities : queue.Priorities)[node] <= order)
                    continue;
                if (!prefixes.TryGetValue(node, out var orders))
                    prefixes.Add(node, orders = []);
                if (orders.Add(order))
                    foreach (var consumer in _consumers![node])
                        pending.Enqueue((consumer, order));
            }
            return _supplierPrefixes[key] = prefixes;

            bool CanVisit(int node)
            {
                if (loop is null ? Owners.ContainsKey(node) : !loop.Members.Contains(node) || node == loop.In || node == loop.Metadata)
                    return false;
                var data = Nodes[node];
                // The runtime gate must select this route before a partial visit
                // can reach its payload, regardless of how the condition is supplied.
                return RunQueueSchedule.CanForwardPrefix(data.Node, data.Definition, allowBranch: loop is null);
            }
        }

        public int[] Terminals(LoopScope? loop)
        {
            if (loop is null)
                return _outerTerminals ??= OuterRoots.Where(index => !PreviewSuppliers.Contains(index) && (!DemandOnly.Contains(index) || !Producers.Contains(index)) &&
                    Nodes[index].Node.Kind != GraphPorts.Input && (!Owners.TryGetValue(index, out var owner) || owner.Out == index))
                    .Distinct().ToArray();
            // Body operators run only when reached by an active terminal. Out is the local
            // return boundary even when its result is connected on the parent canvas.
            return _loopTerminals.TryGetValue(loop.Out, out var terminals) ? terminals
                : _loopTerminals[loop.Out] = Roots.Where(index => index == loop.Out || (loop.Members.Contains(index) &&
                    index != loop.In && index != loop.Metadata && !Producers.Contains(index) && !PreviewSuppliers.Contains(index))).Distinct().ToArray();
        }
    }
    private sealed record Signal(NodeResult Result, int Epoch, MutationAncestry? Ancestry = null,
        ParameterReferences.Part[]? Template = null, bool ScalarRenderFailed = false, InputDefaultSource DefaultSource = InputDefaultSource.None);
    private enum InputDefaultSource { None, LocalLiteral, PromotedField }

    // Follow the signals actually consumed, including across subnet ports and active routes.
    // This is separate from row epochs and the shared filesystem state used by every writer.
    private sealed class MutationAncestry(int? epoch, MutationAncestry[] parents)
    {
        public static MutationAncestry? Combine(IEnumerable<Signal> signals, MutationAncestry? gate = null) =>
            Combine(signals.Select(signal => signal.Ancestry).Append(gate));

        public static MutationAncestry? Combine(IEnumerable<MutationAncestry?> parents)
        {
            var inputs = parents.OfType<MutationAncestry>().Distinct().ToArray();
            return inputs.Length switch { 0 => null, 1 => inputs[0], _ => new(null, inputs) };
        }

        public HashSet<int> CollectEpochs()
        {
            var epochs = new HashSet<int>();
            var visited = new HashSet<MutationAncestry>();
            var pending = new Stack<MutationAncestry>();
            pending.Push(this);
            while (pending.TryPop(out var current))
                if (visited.Add(current))
                {
                    if (current.Epoch is { } id)
                        epochs.Add(id);
                    foreach (var parent in current.Parents)
                        pending.Push(parent);
                }
            return epochs;
        }

        private int? Epoch { get; } = epoch;
        private MutationAncestry[] Parents { get; } = parents;
    }
    private sealed record NetworkResult(Dictionary<int, NodeResult> Results, Dictionary<string, Signal> Exports);
    private sealed class Frame(int node)
    {
        public int Node { get; } = node;
        public int Next { get; set; }
        public Dictionary<string, Signal> Inputs { get; } = new();
    }
}
