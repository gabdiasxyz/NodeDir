namespace NodeDir.Core;

internal sealed partial class WorkflowEvaluation
{
    // Value requests execute operators. Gate requests only trace activation, except when they
    // need the value of a Branch condition. Both use the same cache, schedule and mutation epoch.
    private IReadOnlyDictionary<int, NodeResult> RunConditional(Plan plan)
    {
        var network = new Scope(plan);
        foreach (var terminal in network.Terminals)
            Resolve(new(network, terminal));
        Finish(network);
        return network.Results;
    }

    private void Resolve(Request initial)
    {
        var work = new Stack<IEnumerator<Request>>();
        Push(initial);
        while (work.TryPeek(out var step))
        {
            token.ThrowIfCancellationRequested();
            if (step.MoveNext())
                Push(step.Current);
            else
                work.Pop().Dispose();
        }

        void Push(Request request)
        {
            if (request.Kind != RequestKind.Value)
            {
                if (!request.Scope.IsGateResolved(request.Node, request.Port!, request.Kind == RequestKind.Probe))
                    work.Push(ResolveGate(request).GetEnumerator());
            }
            else if (!request.Scope.HasValue(request.Node, request.Port))
                work.Push(ResolveValue(request).GetEnumerator());
        }
    }

    private void Finish(Scope scope)
    {
        token.ThrowIfCancellationRequested();
        scope.RecordInactiveNodes();
        foreach (var (index, child) in scope.Children)
        {
            Finish(child);
            // Gate-only visits don't open a subnet. For an opened subnet, publish only
            // evaluated exports and any port already proven inactive, without new work.
            if (!scope.OpenSubnets.Contains(index))
                continue;
            foreach (var (id, output) in child.OutputNodes)
                if (child.Results.GetValueOrDefault(output)?.IsInactive == true || scope.KnownInactive(index, id))
                    child.Exports.TryAdd(id, new(NodeResult.Inactive, _epoch));
            var first = scope.Plan.Nodes[index].Outputs.FirstOrDefault();
            var primary = first is null ? null : child.Exports.GetValueOrDefault(first.Id)?.Result;
            scope.Results[index] = SubnetResult(primary ?? new([]), child.Results, child.Exports);
        }
    }

    private IEnumerable<Request> ResolveGate(Request request)
    {
        var (scope, index, output, kind) = request;
        var probeOnly = kind == RequestKind.Probe;
        var data = scope.Plan.Nodes[index];
        if (!probeOnly)
        {
            // A literal gate can prove an arm inactive without evaluating another arm's
            // dynamic condition. First trace only structure and literal choices, without I/O.
            yield return request with { Kind = RequestKind.Probe };
            if (scope.ProbeGates[(index, output!)] is { } known &&
                (!known || output != NodeGate || data.Child is not null))
            {
                scope.Gates.Add((index, output!), known);
                yield break;
            }
        }

        bool? active = true;
        if (output != NodeGate)
        {
            var nodeGate = new Request(scope, index, NodeGate, kind);
            yield return nodeGate;
            active = nodeGate.Activation;
            if (active != false && data.Node.Kind == BranchNode.Id && scope.Source(index, data.Definition.InputId) is not null)
            {
                if (scope.Source(index, BranchNode.Condition) is { } condition)
                {
                    if (probeOnly)
                        active = null;
                    else
                    {
                        yield return condition;
                        var result = condition.Signal.Result;
                        // A failed or non-scalar condition is an error on either output, not a choice.
                        if (result is { Error: null, Series: null, Scalar: { } scalar } && bool.TryParse(scalar, out var chosen))
                            active = chosen == (output == BranchNode.True);
                    }
                }
                else
                    active &= (data.Node.Parameters.GetValueOrDefault(BranchNode.Condition) == "true") == (output == BranchNode.True);
            }
            else if (active != false && data.Definition.GatesOutputsByResult)
            {
                if (probeOnly)
                    active = null;
                else
                {
                    // Some outputs are present only after their typed payload is known.
                    yield return new(scope, index);
                    var result = scope.Values[(index, output!)].Result;
                    active = !result.IsInactive && (result.Error is null || result.PreviewDeferred);
                }
            }
            else if (active != false && data.Child is not null)
            {
                var child = scope.Child(index);
                var boundary = new Request(child, child.OutputNodes[output!], NodeGate, kind);
                yield return boundary;
                active &= boundary.Activation;
            }
        }
        else if (scope.OwnsLoopOut(index) is { } loop)
        {
            if (loop.RepeatCount != 0 && scope.Source(loop.In, loop.InputId) is { } source)
            {
                var collection = source with { Kind = kind };
                yield return collection;
                active = collection.Activation;
            }
        }
        else if (scope.IsIterationSeed(index))
            active = true;
        else if (data.Node.Kind == GraphPorts.Input)
        {
            if (scope.ParentSource(data.Node.Port!.Id) is { } source)
            {
                source = source with { Kind = kind };
                yield return source;
                active = source.Activation;
            }
        }
        else
        {
            var sources = new List<(GraphPort Port, Request Source)>();
            foreach (var port in data.Inputs)
                if (scope.Source(index, port.Id) is { } source)
                    sources.Add((port, source with { Kind = kind }));
            // Resolve gates that cannot execute a mutation before gates that might. The
            // latter may be unnecessary once a required input proves inactive.
            var ordered = !probeOnly && sources.Count > 1
                ? sources.OrderBy(input => GateMayExecuteEffect(input.Source)) : sources.AsEnumerable();
            var selections = data.Definition.MergeInactiveSelections
                ? ordered.Where(input => input.Port.Type.IsFileFlow()).ToArray() : [];
            if (data.Child is not null)
            {
                active = sources.Count == 0;
                foreach (var (_, source) in ordered)
                {
                    yield return source;
                    active |= source.Activation;
                    if (active == true)
                        break;
                }
            }
            else
            {
                // Operation matters only when both selections are present and active. With
                // one missing wire, let the operator report its normal configuration error.
                if (selections.Length == 2)
                {
                    foreach (var (_, source) in selections)
                        yield return source;
                    var left = selections[0].Source.Activation;
                    var right = selections[1].Source.Activation;
                    active = left | right;
                    if (left is null || right is null)
                        active = null; // The operation may still be required.
                }
                if (selections.Length != 2 || selections.All(input => input.Source.Activation == true))
                    foreach (var (port, source) in ordered)
                    {
                        if (selections.Length == 2 && port.Type.IsFileFlow())
                            continue;
                        yield return source;
                        if (!data.Definition.MergeInactiveSelections || !port.Type.IsFileFlow())
                            active &= source.Activation;
                        if (active == false)
                            break;
                    }
            }
        }
        if (probeOnly)
            scope.ProbeGates.Add((index, output!), active);
        else
            scope.Gates.Add((index, output!), active == true);
    }

    private bool GateMayExecuteEffect(Request source) =>
        !source.Scope.Gates.ContainsKey((source.Node, source.Port!)) &&
        !(source.Scope.ProbeGates.TryGetValue((source.Node, source.Port!), out var known) && known.HasValue) &&
        MayExecuteEffect(source);

    private bool MayExecuteEffect(Request request)
    {
        // Walk without evaluating operators. Memoize by scope, node and request kind
        // so this also works for deep or heavily shared graphs.
        var pending = new Stack<(Request Request, Request[]? Dependencies)>();
        pending.Push((request, null));
        while (pending.TryPop(out var frame))
        {
            token.ThrowIfCancellationRequested();
            var current = frame.Request;
            var cache = current.Scope.EffectDependencies;
            if (cache.ContainsKey(current))
                continue;
            if (frame.Dependencies is { } dependencies)
            {
                cache.Add(current, dependencies.Any(dependency => dependency.Scope.EffectDependencies[dependency]));
                continue;
            }
            var data = current.Scope.Plan.Nodes[current.Node];
            if (current.Kind == RequestKind.Value && data.Child is null &&
                (data.Definition.HasEffects || data.Definition.ReportsNotice || current.Scope.OwnsLoopOut(current.Node) is not null))
            {
                cache.Add(current, true);
                continue;
            }
            var next = EffectDependencies(current).ToArray();
            pending.Push((current, next));
            foreach (var dependency in next)
                if (!dependency.Scope.EffectDependencies.ContainsKey(dependency))
                    pending.Push((dependency, null));
        }
        return request.Scope.EffectDependencies[request];
    }

    private IEnumerable<Request> EffectDependencies(Request request)
    {
        var (scope, index, port, kind) = request;
        var data = scope.Plan.Nodes[index];
        if (kind == RequestKind.Value)
        {
            yield return new(scope, index, NodeGate, RequestKind.Gate);
            if (data.Child is not null)
            {
                var child = scope.Child(index);
                foreach (var terminal in child.DemandedTerminals(port))
                    yield return new(child, terminal);
                yield break;
            }
        }
        else if (port != NodeGate)
        {
            yield return new(scope, index, NodeGate, RequestKind.Gate);
            if (data.Node.Kind == BranchNode.Id && scope.Source(index, BranchNode.Condition) is { } condition)
                yield return condition;
            if (data.Definition.GatesOutputsByResult)
                yield return new(scope, index);
            if (data.Child is not null)
            {
                var child = scope.Child(index);
                yield return new(child, child.OutputNodes[port!], NodeGate, RequestKind.Gate);
            }
            yield break;
        }

        if (data.Node.Kind == GraphPorts.Input && scope.ParentSource(data.Node.Port!.Id) is { } external)
            yield return external with { Kind = kind };
        if (scope.OwnsLoopOut(index) is { } loop)
        {
            if (loop.RepeatCount != 0 && scope.Source(loop.In, loop.InputId) is { } source)
                yield return source with { Kind = kind };
            yield break;
        }
        if (scope.IsIterationSeed(index))
            yield break;
        var ignoreOperation = data.Definition.MergeInactiveSelections &&
            data.Inputs.Any(input => !input.Type.IsFileFlow() && scope.Source(index, input.Id) is not null) &&
            HasProvablyInactiveSelection(scope, index, data.Inputs);
        foreach (var input in data.Inputs)
            if ((!ignoreOperation || input.Type.IsFileFlow()) && scope.Source(index, input.Id) is { } source)
                yield return source with { Kind = kind };
    }

    private bool HasProvablyInactiveSelection(Scope scope, int index, GraphPort[] inputs)
    {
        var selections = inputs.Where(input => input.Type.IsFileFlow()).Select(input => scope.Source(index, input.Id)).ToArray();
        if (selections.Length != 2 || selections[0] is not { } left || selections[1] is not { } right)
            return false;
        return ProbeInactive(left) || ProbeInactive(right);

        bool ProbeInactive(Request source)
        {
            // Branch conditions may lead here from outside the original gate probe. Trace
            // their selection gates structurally; a probe never evaluates values or effects.
            if (!source.Scope.IsGateResolved(source.Node, source.Port!, probeOnly: true))
                Resolve(source with { Kind = RequestKind.Probe });
            return source.Scope.ProbeGates[(source.Node, source.Port!)] == false;
        }
    }

    private IEnumerable<Request> ResolveValue(Request request)
    {
        var (scope, index, output, _) = request;
        var data = scope.Plan.Nodes[index];
        yield return new(scope, index, NodeGate, RequestKind.Gate);
        if (!scope.IsActive(index, NodeGate))
        {
            Complete(new(NodeResult.Inactive, _epoch));
            yield break;
        }

        if (data.Node.Kind == GraphPorts.Input)
        {
            var id = data.Node.Port!.Id;
            if (scope.ParentSource(id) is { } external)
            {
                yield return external;
                Complete(external.Signal with { Result = external.Signal.Result.AsSelection() });
            }
            else
            {
                var parent = scope.Parent!.Plan.Nodes[scope.ParentIndex];
                var port = parent.Inputs.Single(port => port.Id == id);
                Complete(new(port.Parameter is null ? new([], $"Connect {port.Label} to {parent.Definition.Name}.")
                    : new([], Scalar: parent.Node.Parameters[id]), _epoch));
            }
            yield break;
        }

        if (data.Child is not null)
        {
            var child = scope.Child(index);
            if (output is not null && scope.OpenSubnets.Contains(index))
                yield return new(child, child.OutputNodes[output]);
            else
                foreach (var terminal in child.DemandedTerminals(output))
                    yield return new(child, terminal);
            if (output is not null)
                scope.Values.Add((index, output), child.Exports[output]);
            scope.OpenSubnets.Add(index);
            scope.Results.TryAdd(index, new([]));
            yield break;
        }

        if (scope.OwnsLoopOut(index) is { } loop)
        {
            foreach (var step in ResolveLoop(scope, loop, Complete))
                yield return step;
            yield break;
        }

        var inputs = new Dictionary<string, Signal>();
        // Use the absence-aware path only for a fully wired pair. An unwired selection is still a configuration error.
        var selectionPorts = data.Definition.MergeInactiveSelections ? data.Inputs.Where(port => port.Type.IsFileFlow()).ToArray() : [];
        var hasSelectionPair = selectionPorts.Length == 2 && selectionPorts.All(port => scope.Source(index, port.Id) is not null);
        var merge = hasSelectionPair && selectionPorts.Any(port => !scope.Source(index, port.Id)!.Value.Active);
        // Check the condition before touching Branch payload, including an invalid scalar/series condition.
        IEnumerable<GraphPort> orderedInputs = data.Inputs;
        if (data.Node.Kind == BranchNode.Id)
            orderedInputs = data.Inputs.OrderBy(port => port.Id != BranchNode.Condition);
        else if (scope.QueuePriorities is not null && data.Inputs.Length > 1 &&
            (hasSelectionPair && !merge || data.Inputs.All(port => !port.Type.IsFileFlow())))
        {
            // Demand the earlier supplier first, keeping each value bound to its original
            // input ID. At a set join, only the selection suppliers compete for priority.
            orderedInputs = data.Inputs.OrderBy(port =>
            {
                var priority = (!hasSelectionPair || port.Type.IsFileFlow()) && scope.Source(index, port.Id) is { } source
                    ? source.Scope.QueuePriorities?[source.Node] : null;
                return (!priority.HasValue, priority);
            });
        }
        foreach (var port in orderedInputs)
        {
            if ((merge && !port.Type.IsFileFlow()) || scope.Source(index, port.Id) is not { } source || !source.Active)
                continue;
            yield return source;
            var signal = source.Signal;
            if (signal.Result.Error is { } error && data.ShortCircuitsInputs)
            {
                var name = scope.Plan.Nodes[source.Node].Definition.Name;
                Complete(new(signal.Result.PreviewDeferred ? Defer(data, $"{name}: {error}")
                    : new([], $"Fix the upstream node: {name}. {error}"), _epoch));
                yield break;
            }
            if (data.Node.Kind == BranchNode.Id && port.Id == BranchNode.Condition && signal.Result.Series is not null)
            {
                Complete(new(new([], "CONDITION requires a scalar value, not a per-file series."), _epoch));
                yield break;
            }
            inputs.Add(port.Id, signal);
        }
        if (data.Node.Kind == GraphPorts.Output)
            Complete(inputs.GetValueOrDefault(GraphPorts.Boundary) ?? new(new([], $"Connect {data.Node.Port!.Label} to Output."), _epoch));
        else if (scope.Iteration?.Out == index)
            Complete(inputs.GetValueOrDefault(ForEachOutNode.Result) ?? new(new([]), _epoch));
        else if (merge)
        {
            var live = inputs.Values.Single();
            Complete(live with { Result = live.Result.AsSelection() });
        }
        else
            Complete(EvaluateOperator(scope.Plan, index, inputs));

        void Complete(Signal signal)
        {
            var result = signal.Result;
            if (data.Node.Kind == GraphPorts.Output)
            {
                scope.Exports.Add(data.Node.Port!.Id, signal);
                result = result.AsSelection();
            }
            scope.Results.Add(index, result);
            for (var i = 0; i < data.Outputs.Length; i++)
            {
                var id = data.Outputs[i].Id;
                var value = i == 0 ? result : result.Ports.GetValueOrDefault(id) ?? new NodeResult([], result.Error, result.Warning)
                    { PreviewDeferred = result.PreviewDeferred, IsInactive = result.IsInactive };
                if (scope.OwnsLoopOut(index) is not null && i == 0)
                    value = value.AsSelection();
                scope.Values.Add((index, id), new(value.WithoutNotice(), value.SelectionEpoch ?? signal.Epoch));
            }
        }
    }

    private const string NodeGate = "";

    private enum RequestKind { Value, Gate, Probe }

    private readonly record struct Request(Scope Scope, int Node, string? Port = null, RequestKind Kind = RequestKind.Value)
    {
        public bool? Activation => Kind == RequestKind.Probe ? Scope.ProbeGates[(Node, Port!)] : Active;
        public bool Active => Scope.IsActive(Node, Port!);
        public Signal Signal => Scope.Values[(Node, Port!)];
    }

    private sealed class Scope(Plan plan, Scope? parent = null, int parentIndex = -1, Scope? outer = null, LoopScope? iteration = null)
    {
        public Plan Plan { get; } = plan;
        public Scope? Parent { get; } = parent;
        public int ParentIndex { get; } = parentIndex;
        public Dictionary<int, NodeResult> Results { get; } = [];
        public Dictionary<(int, string), Signal> Values { get; } = [];
        public Dictionary<string, Signal> Exports { get; } = [];
        public Dictionary<Request, bool> EffectDependencies { get; } = [];
        public Dictionary<(int, string), bool> Gates { get; } = [];
        public Dictionary<(int, string), bool?> ProbeGates { get; } = [];
        public bool IsGateResolved(int node, string port, bool probeOnly) => probeOnly
            ? ProbeGates.ContainsKey((node, port)) : Gates.ContainsKey((node, port));
        public Dictionary<string, int> OutputNodes => Plan.OutputNodes;
        public int[] Terminals => Plan.Terminals(Iteration);
        public int?[]? QueuePriorities => Iteration is null ? Plan.Queue?.OuterPriorities : Plan.Queue?.Priorities;
        public LoopScope? Iteration { get; } = iteration;
        public bool IsIterationSeed(int node) => Iteration is { } loop && (node == loop.In || node == loop.Metadata);
        public LoopScope? OwnsLoopOut(int node) => Iteration is null && Plan.Owners.GetValueOrDefault(node) is { } loop && loop.Out == node ? loop : null;
        public Dictionary<int, Scope> Children { get; } = [];
        public HashSet<int> OpenSubnets { get; } = [];

        public IEnumerable<int> DemandedTerminals(string? output) => output is null ? Terminals
            : Terminals.Where(node => Plan.Nodes[node].Node.Kind != GraphPorts.Output || Plan.Nodes[node].Node.Port!.Id == output);
        public Scope Child(int index) => Children.TryGetValue(index, out var child) ? child
            : Children[index] = new(Plan.Nodes[index].Child!, this, index);
        public Request? Source(int index, string port) => Plan.Links.TryGetValue((index, port), out var link)
            ? new(Iteration is null || Iteration.Members.Contains(link.From) ? this : outer!, link.From, link.Source) : null;
        public Request? ParentSource(string port) => Parent?.Source(ParentIndex, port);
        public bool IsActive(int index, string port) => Gates[(index, port)];
        public bool HasValue(int node, string? port) => port is null ? Results.ContainsKey(node) : Values.ContainsKey((node, port));
        public bool KnownInactive(int node, string port) => Gates.TryGetValue((node, port), out var active) ? !active
            : ProbeGates.TryGetValue((node, port), out var probe) && probe == false;

        public void RecordInactiveNodes()
        {
            foreach (var ((index, port), active) in Gates)
                if (port == NodeGate && !active)
                    Results.TryAdd(index, NodeResult.Inactive);
            foreach (var ((index, port), active) in ProbeGates)
                if (port == NodeGate && active == false)
                    Results.TryAdd(index, NodeResult.Inactive);
        }

    }
}
