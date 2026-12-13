namespace NodeDir.Core;

internal sealed partial class WorkflowEvaluation
{
    // Value requests execute operators. Gate requests only trace activation, except when they
    // need the value of a Branch condition. Both use the same cache, schedule and mutation epoch.
    private Dictionary<int, NodeResult> RunConditional(Scope network, Predicate<int>? includeRoot = null)
    {
        var terminals = network.Terminals.Where(terminal =>
            (network.EventNodes is null || network.EventNodes.Contains(terminal)) && includeRoot?.Invoke(terminal) != false);
        foreach (var request in network.ScheduleTerminals(terminals, token))
            if (CanDemandArrivalTerminal(network, request.Node))
                Resolve(request);
        Finish(network);
        return network.Results;
    }

    private bool CanDemandArrivalTerminal(Scope scope, int terminal) => scope.EventNodes is null ||
        HasArrivalSource(new(scope, terminal));

    private bool HasArrivalSource(Request terminal)
    {
        // EventNodes is an over-approximation. In particular it cannot know which
        // binding a wired Set Default selects. Trace event ownership separately
        // from activation: a static Input may still be needed by another terminal.
        var pending = new Stack<(Request Source, Request? CheckToggle)>();
        var seen = new HashSet<Request>();
        Push(terminal);
        while (pending.TryPop(out var frame))
        {
            token.ThrowIfCancellationRequested();
            var (source, checkToggle) = frame;
            var (scope, index, port, _) = source;
            var data = scope.Plan.Nodes[index];
            if (checkToggle is { } toggle)
            {
                var gate = toggle with { Kind = RequestKind.Gate };
                // A static effect is not authorized just to discover whether a
                // fallback is watched. A previously demanded value may be reused.
                if (MayExecuteEffect(gate, probeArrival: true))
                    continue;
                Resolve(gate);
                if (gate.Active && !gate.Uncertain)
                {
                    if (MayExecuteEffect(toggle, probeArrival: true))
                        continue;
                    Resolve(toggle);
                }
                if (InputToggleIsUncertain(toggle))
                {
                    // Keep possible arrival routes so the normal Preview gate can
                    // defer, rather than treating an inspection-only value as a choice.
                    PushInputBinding(scope, index, false);
                    PushInputBinding(scope, index, true);
                }
                else if (TryReadInputToggle(toggle, out var enabled))
                    PushInputBinding(scope, index, enabled);
                continue;
            }
            if (scope.EventNodes?.Contains(index) != true || !seen.Add(source) ||
                scope.KnownInactive(index, port ?? NodeGate))
                continue;
            if (scope.WatchTrigger == index)
                return true;

            if (data.Node.Kind == GraphPorts.Input)
            {
                if (data.Node.CliInput is not null)
                    continue;
                if (scope.ParentSource(data.Node.Port!.Id) is { } incoming)
                    Push(incoming);
                else if (scope.Source(index, InputNode.SetDefault) is { } wired)
                {
                    pending.Push((source, wired));
                    Push(wired); // The toggle can itself depend on the arrival.
                }
                else
                    PushInputBinding(scope, index, data.Node.Parameters.GetValueOrDefault(InputNode.SetDefault) == "true");
            }
            else if (port is not null && data.Child is not null)
            {
                var child = scope.Child(index);
                Push(new(child, child.OutputNodes[port]));
            }
            else if (scope.IsIterationSeed(index))
                return true; // This event-reachable iteration has already been entered and seeded.
            else
            {
                if (scope.OwnsLoopOut(index) is { } loop)
                    foreach (var member in loop.Members)
                        Push(new(scope, member));
                var selected = data.SwitchedBuildStringInputs is { } template
                    ? ArrivalTemplateInputs(scope, index, template) : null;
                foreach (var input in selected is null ? data.Inputs.Select(port => port.Id) : selected)
                    if (scope.Source(index, input) is { } upstream)
                    {
                        if (data.SwitchedCompareDependency is { } choice && input == choice.Dependency)
                        {
                            var gate = scope.Source(index, choice.Operand)!.Value with { Kind = RequestKind.Gate };
                            if (MayExecuteEffect(gate, probeArrival: true))
                                continue;
                            Resolve(gate);
                            if (!gate.Uncertain && !scope.UsesSwitchedCompareDependency(index))
                                continue;
                        }
                        Push(upstream);
                    }
            }
        }
        return false;

        void Push(Request source) => pending.Push((source, null));

        IEnumerable<string> ArrivalTemplateInputs(Scope scope, int index, SwitchedTemplateInputs template)
        {
            var selected = new HashSet<string>();
            foreach (var id in template.Walk(selected.Contains, token))
            {
                yield return id;
                if (!template.Continuations.ContainsKey(id) || scope.Source(index, id) is not { } source)
                    continue;
                var gate = source with { Kind = RequestKind.Gate };
                if (MayExecuteEffect(gate, probeArrival: true))
                    continue;
                Resolve(gate);
                if (gate.Uncertain || Scope.SelectsAuthoredLiteral(source))
                    selected.Add(id);
            }
        }

        void PushInputBinding(Scope scope, int index, bool enabled)
        {
            if (enabled)
            {
                if (scope.Source(index, InputNode.DefaultValue) is { } fallback)
                    Push(fallback);
            }
            else
                foreach (var (_, binding) in scope.ParentParameterSources(scope.Plan.Nodes[index].Node.Port!.Id))
                    Push(binding);
        }
    }

    private static bool TryReadInputToggle(Request toggle, out bool enabled)
    {
        enabled = false;
        return !toggle.Active || toggle.Signal.Result is { Error: null, Series: null, IsInactive: false, Scalar: { } scalar } &&
            bool.TryParse(scalar, out enabled);
    }

    private static bool InputToggleIsUncertain(Request toggle) =>
        (toggle with { Kind = RequestKind.Gate }).Uncertain || toggle.Active &&
        toggle.Signal.Result is { HasLocalPreviewValues: true } or { PreviewDeferred: true };

    private IReadOnlyDictionary<int, NodeResult> PreviewWatchEvents(GraphData graph, Plan plan, int[] triggers, bool hasRouting, Plan watchPaths)
    {
        var eventResults = new Dictionary<int, NodeResult>();
        var eventNodes = new HashSet<int>();
        foreach (var trigger in triggers)
        {
            var scope = new Scope(plan, watchNode: trigger);
            eventNodes.UnionWith(scope.EventNodes!);
            ResetSimulation();
            foreach (var (index, result) in RunConditional(scope))
                eventResults[index] = eventResults.TryGetValue(index, out var earlier)
                    ? MergeWatchPreviews(plan.Nodes[index], earlier, result) : result;
        }
        // Keep disconnected/static branches inspectable, but never lend their reservations
        // to an arrival. A supplier demanded by an arrival is inspected in that context.
        var standalone = StandaloneNodes(plan, eventNodes);
        ResetSimulation();
        var results = standalone.Count == 0 ? [] : PreviewStandalone();
        foreach (var (index, result) in eventResults)
            if (HasActiveOutput(plan.Nodes[index], result) || !results.ContainsKey(index))
                results[index] = result;
        return results;

        Dictionary<int, NodeResult> PreviewStandalone()
        {
            // Wired Input defaults are conditional even without a Branch or Split.
            var conditional = hasRouting || HasWiredInputDefaults(graph);
            // Keep routed Watch Preview's inspection links, but a standalone scope
            // does not schedule arrival prefixes and needs ordinary queue priorities.
            var standalonePlan = Compile(graph, token, conditional, watchPreview: hasRouting, watchPaths: watchPaths);
            return conditional || graph.HasLoops ? RunConditional(new(standalonePlan), standalone.Contains)
                : Run(standalonePlan, new Dictionary<string, Signal>(), standalone.Contains).Results;
        }

        void ResetSimulation()
        {
            token.ThrowIfCancellationRequested();
            // Every simulation starts from the same disk, with no effects from its peers.
            _preview = new(_keys);
            _fileChanges.Clear();
            _changedFolders.Clear();
            _epoch = 0;
            _deferredMutation = false;
            _deferredFileChanges.Clear();
        }
    }

    private static bool HasActiveOutput(Settings data, NodeResult result) =>
        ((data.Child is null || data.Outputs.Length == 0) && !result.IsInactive) || result.Ports.Values.Any(port => !port.IsInactive);

    private static NodeResult MergeWatchPreviews(Settings data, NodeResult earlier, NodeResult current)
    {
        if (!HasActiveOutput(data, earlier))
            return current;
        if (!HasActiveOutput(data, current))
            return earlier;

        // IsInactive describes only the primary output. Keep an unambiguous arm
        // inspectable, but never combine claims for the same port across arrivals.
        if (data.Child is not null && data.Outputs.Length > 0)
        {
            var exports = earlier.Ports.Keys.Union(current.Ports.Keys).ToDictionary(id => id,
                id => MergeOutput(earlier.Ports.GetValueOrDefault(id), current.Ports.GetValueOrDefault(id))!);
            return (exports.GetValueOrDefault(data.Outputs[0].Id) ?? new([])) with
            {
                Ports = exports, IsPreviewInspection = earlier.IsPreviewInspection && current.IsPreviewInspection
            };
        }
        var result = MergeOutput(earlier, current)!;
        return data.Outputs.Length <= 1 ? result : result with
        {
            Ports = data.Outputs.Skip(1).ToDictionary(port => port.Id,
                port => MergeOutput(PortResult(earlier, port.Id), PortResult(current, port.Id))!)
        };

        static NodeResult PortResult(NodeResult result, string id) => result.Ports.GetValueOrDefault(id) ??
            new([], result.Error, result.Warning) { IsInactive = result.IsInactive, PreviewDeferred = result.PreviewDeferred };

        static NodeResult? MergeOutput(NodeResult? earlier, NodeResult? current) =>
            earlier is null || earlier.IsInactive ? current ?? earlier : current is null || current.IsInactive ? earlier
                : new([], "Preview depends on which Watch Folder receives a file.")
                { PreviewDeferred = true, IsPreviewInspection = earlier.IsPreviewInspection && current.IsPreviewInspection };
    }

    private HashSet<int> StandaloneNodes(Plan plan, HashSet<int> eventNodes)
    {
        // A static supplier used only by an event is not a standalone branch. Seed
        // the inspection from static terminals, then keep their possible dependencies.
        var pending = new Queue<int>(plan.OuterRoots.Where(index => !plan.Producers.Contains(index) &&
            !plan.PreviewSuppliers.Contains(index) && !eventNodes.Contains(index)).Distinct());
        var standalone = new HashSet<int>();
        var incoming = plan.Links.Values.ToLookup(link => link.To, link => link.From);
        while (pending.TryDequeue(out var index))
        {
            token.ThrowIfCancellationRequested();
            if (standalone.Add(index))
                foreach (var supplier in incoming[index])
                    pending.Enqueue(supplier);
        }
        return standalone;
    }

    internal static void ValidateWatchStructure(GraphData graph, int[] watchNodes, CancellationToken token)
    {
        var plan = Compile(graph, token, conditional: true, includePreviewParameters: false, watchEvent: true);
        foreach (var watcher in watchNodes)
            Validate(new(plan, watchNode: watcher));

        void Validate(Scope scope)
        {
            foreach (var index in scope.EventNodes!)
            {
                token.ThrowIfCancellationRequested();
                var data = scope.Plan.Nodes[index];
                if (data.Child is null)
                    continue;
                var child = scope.Child(index);
                if (child.OutputNodes.Values.Any(output => !child.EventNodes!.Contains(output)))
                    throw new InvalidDataException($"Every output of watched subnet '{data.Definition.Name}' must depend on the Watch Folder input. Move static outputs to a separate subnet.");
                Validate(child);
            }
        }
    }

    private void Resolve(Request initial)
    {
        var work = new Stack<IEnumerator<Request>>();
        Stack<(Scope Scope, int Priority, int Depth)>? prefixes = null;
        Push(initial);
        while (work.TryPeek(out var step))
        {
            token.ThrowIfCancellationRequested();
            if (step.MoveNext())
                Push(step.Current);
            else
                Pop();
        }

        void Pop()
        {
            if (prefixes is not null && prefixes.TryPeek(out var prefix) && prefix.Depth == work.Count)
                prefixes.Pop();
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
            {
                if (request.ArrivalPrefix is null && prefixes is { Count: > 0 } && request.Priority is { } priority)
                    foreach (var prefix in prefixes)
                        if (prefix.Scope == request.Scope && priority > prefix.Priority)
                        {
                            // A gate or a nested supplier can ask for later work too. Leave
                            // it for normal demand; resolved prerequisites stay cached.
                            while (work.Count >= prefix.Depth)
                                Pop();
                            return;
                        }
                work.Push(ResolveValue(request).GetEnumerator());
                if (request.ArrivalPrefix is { } cutoff)
                    (prefixes ??= new()).Push((request.Scope, cutoff, work.Count));
            }
        }
    }

    private void Finish(Scope scope)
    {
        token.ThrowIfCancellationRequested();
        scope.RecordInactiveNodes();
        foreach (var (index, result) in scope.InspectionResults)
            scope.Results.TryAdd(index, result);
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
        var uncertain = false;
        List<MutationAncestry?>? dependencies = execute || probeOnly ? null : [];
        if (request.StartupExport is { } export)
        {
            yield return export;
            dependencies?.Add(export.ObservedGate);
            active = export.Activation;
            uncertain = export.Uncertain;
        }
        else if (data.Node.Kind == WatchFolderNode.Id && scope.EventNodes is { } eventNodes && !eventNodes.Contains(index))
            active = false;
        else if (output != NodeGate)
        {
            var nodeGate = new Request(scope, index, NodeGate, kind);
            // A wired choice can rule out this arm before the payload gate asks
            // for an effectful inner condition. Never run effects to make that probe.
            if (!probeOnly && data.Node.Kind == BranchNode.Id && scope.Source(index, data.Definition.InputId) is not null &&
                scope.Source(index, BranchNode.Condition) is { } choice && GateMayExecuteEffect(nodeGate) && !MayExecuteEffect(choice))
            {
                yield return choice;
                if (choice.Signal.Result is { Error: null, Series: null, IsInactive: false, HasLocalPreviewValues: false,
                        PreviewDeferred: false, Scalar: { } value } && bool.TryParse(value, out var selected) &&
                    selected != (output == BranchNode.True))
                {
                    dependencies?.Add(choice.Signal.Ancestry);
                    Complete(false);
                    yield break;
                }
            }
            yield return nodeGate;
            dependencies?.Add(nodeGate.ObservedGate);
            active = nodeGate.Activation;
            uncertain = nodeGate.Uncertain;
            if (uncertain)
            {
                Complete(true);
                yield break;
            }
            if (active != false && data.Node.Kind == BranchNode.Id && scope.Source(index, data.Definition.InputId) is not null)
            {
                if (scope.Source(index, BranchNode.Condition) is { } condition)
                {
                    if (probeOnly)
                        active = null;
                    else
                    {
                        yield return condition;
                        dependencies?.Add(condition.Signal.Ancestry);
                        var result = condition.Signal.Result;
                        // Publish the Branch diagnostic without demanding the payload.
                        uncertain = result.HasLocalPreviewValues || result.PreviewDeferred;
                        if (uncertain)
                            yield return new(scope, index);
                        // A failed or non-scalar condition is an error on either output, not a choice.
                        if (!uncertain &&
                            result is { Error: null, Series: null, Scalar: { } scalar } && bool.TryParse(scalar, out var chosen))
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
                    var signal = scope.Values[(index, output!)];
                    dependencies?.Add(signal.Ancestry);
                    var result = signal.Result;
                    uncertain = result.HasLocalPreviewValues;
                    active = uncertain || !result.IsInactive && (result.Error is null || result.PreviewDeferred);
                }
            }
            else if (active != false && data.Child is not null)
            {
                var child = scope.Child(index);
                var outputNode = child.OutputNodes[output!];
                if (scope.EventNodes?.Contains(index) == true && child.EventNodes?.Contains(outputNode) != true)
                    active = false;
                else
                {
                    var boundary = new Request(child, outputNode, NodeGate, kind);
                    yield return boundary;
                    dependencies?.Add(boundary.ObservedGate);
                    active &= boundary.Activation;
                    uncertain |= boundary.Uncertain;
                }
            }
        }
        else if (scope.OwnsLoopOut(index) is { } loop)
        {
            var input = loop.HasWiredCount ? ForLoopInNode.Iterations : loop.InputId;
            if (loop.MayIterate && scope.Source(loop.In, input) is { } source)
            {
                var gate = source with { Kind = kind };
                yield return gate;
                dependencies?.Add(gate.ObservedGate);
                active = gate.Activation;
                uncertain = gate.Uncertain;
                if (loop.HasWiredCount && active != false && !uncertain && scope.Source(loop.In, loop.InputId) is { } value)
                {
                    // VALUE only gates the loop if the count requires trips. The
                    // runtime request below reuses this count from the outer cache.
                    if (probeOnly)
                        active = null;
                    else
                    {
                        yield return source;
                        var count = source.Signal;
                        dependencies?.Add(count.Ancestry);
                        if (count.Result.IsInactive)
                            active = false;
                        else if (ForLoopInNode.TryCount(count.Result, out var trips) && trips > 0)
                        {
                            var valueGate = value with { Kind = kind };
                            yield return valueGate;
                            dependencies?.Add(valueGate.ObservedGate);
                            active = valueGate.Activation;
                            uncertain = valueGate.Uncertain;
                        }
                    }
                }
            }
        }
        else if (scope.IsIterationSeed(index))
            active = true;
        else if (data.Node.Kind == GraphPorts.Input)
        {
            if (data.Node.CliInput is not null)
            {
                Complete(true);
                yield break;
            }
            var id = data.Node.Port!.Id;
            var supplied = scope.ParentSource(id) is not null;
            var enabled = !supplied && data.Node.Parameters.GetValueOrDefault(InputNode.SetDefault) == "true";
            if (!supplied && scope.Source(index, InputNode.SetDefault) is { } toggle)
            {
                var toggleGate = toggle with { Kind = kind };
                yield return toggleGate;
                dependencies?.Add(toggleGate.ObservedGate);
                uncertain = toggleGate.Uncertain;
                if (toggleGate.Activation != false)
                {
                    if (probeOnly || uncertain)
                    {
                        Complete(probeOnly ? null : true);
                        yield break;
                    }
                    yield return toggle;
                    dependencies?.Add(toggle.Signal.Ancestry);
                    var value = toggle.Signal.Result;
                    if (value.HasLocalPreviewValues || value.PreviewDeferred)
                    {
                        uncertain = true;
                        Complete(true);
                        yield break;
                    }
                    if (value is not { Error: null, Series: null, Scalar: { } scalar } || !bool.TryParse(scalar, out enabled))
                    {
                        Complete(true); // Report the invalid Boolean at the Input, not as an inactive arm.
                        yield break;
                    }
                }
                else enabled = false;
            }
            var sources = enabled
                ? scope.Source(index, InputNode.DefaultValue) is { } fallback ? [fallback with { Kind = kind }] : Array.Empty<Request>()
                : scope.ParentParameterSources(id).Select(binding => binding.Source with { Kind = kind });
            foreach (var source in probeOnly ? sources : sources.OrderBy(GateMayExecuteEffect))
            {
                yield return source;
                dependencies?.Add(source.ObservedGate);
                active &= source.Activation;
                uncertain |= source.Uncertain;
                if (active == false)
                    break;
            }
        }
        else if (data.SwitchedBuildStringInputs is { } template)
        {
            var selected = new HashSet<string>();
            foreach (var id in template.Walk(selected.Contains, token, probeOnly ? null : MayRunEffect))
            {
                if (scope.Source(index, id) is not { } input)
                    continue;
                var gate = input with { Kind = kind };
                if (uncertain && GateMayExecuteEffect(gate))
                    break;
                yield return gate;
                dependencies?.Add(gate.ObservedGate);
                active &= gate.Activation;
                uncertain |= gate.Uncertain;
                if (active == false)
                    break;
                if (template.Continuations.ContainsKey(id))
                {
                    if (probeOnly)
                        active = null; // An unprobed continuation may contain an inactive gate.
                    else if (Scope.SelectsAuthoredLiteral(input))
                        selected.Add(id);
                }
            }

            bool MayRunEffect(string id) => scope.Source(index, id) is { } source && GateMayExecuteEffect(source with { Kind = kind });
        }
        else
        {
            var sources = new List<(GraphPort Port, Request Source)>();
            var switched = data.SwitchedCompareDependency;
            var useSwitchedDependency = false;
            if (switched is { } choice && !probeOnly)
            {
                // Resolve Set Default before visiting the sibling's gate, which
                // might require values from effectful operators.
                var gate = scope.Source(index, choice.Operand)!.Value with { Kind = kind };
                yield return gate;
                useSwitchedDependency = scope.UsesSwitchedCompareDependency(index);
            }
            foreach (var port in data.Inputs)
                if ((port.Id != switched?.Dependency || useSwitchedDependency) && scope.Source(index, port.Id) is { } source)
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
                    if (uncertain && GateMayExecuteEffect(source))
                        break;
                    yield return source;
                    dependencies?.Add(source.ObservedGate);
                    if (source.Uncertain)
                        uncertain = true;
                    else
                        active |= source.Activation;
                    if (active == true)
                    {
                        uncertain = false;
                        break;
                    }
                }
                if (uncertain)
                    active = true;
            }
            else
            {
                // Operation matters only when both selections are present and active. With
                // one missing wire, let the operator report its normal configuration error.
                if (selections.Length == 2)
                {
                    var watchSelections = selections.Where(input => input.Source.Scope.WatchNodes?.Contains(input.Source.Node) == true).ToArray();
                    if (watchSelections.Length > 0)
                    {
                        foreach (var (_, source) in watchSelections)
                        {
                            yield return source;
                            dependencies?.Add(source.ObservedGate);
                        }
                        if (watchSelections.All(input => input.Source.Activation == false))
                        {
                            Complete(false);
                            yield break;
                        }
                    }
                    foreach (var (_, source) in selections.Except(watchSelections))
                    {
                        yield return source;
                        dependencies?.Add(source.ObservedGate);
                    }
                    var left = selections[0].Source.Activation;
                    var right = selections[1].Source.Activation;
                    if ((left == false || right == false) && scope.EventNodes?.Contains(index) == true &&
                        !selections.Any(input => input.Source.Activation != false &&
                            input.Source.Scope.EventNodes?.Contains(input.Source.Node) == true &&
                            (probeOnly || HasArrivalSource(input.Source with { Kind = RequestKind.Value }))))
                    {
                        // Forwarding one selection ignores Operation. A trigger wired only
                        // to that unused parameter cannot activate a static selection.
                        Complete(false);
                        yield break;
                    }
                    active = left | right;
                    uncertain = selections.Any(input => input.Source.Uncertain);
                    if (left is null || right is null)
                        active = null; // The operation may still be required.
                }
                if (!uncertain && (selections.Length != 2 || selections.All(input => input.Source.Activation == true)))
                    foreach (var (port, source) in ordered)
                    {
                        if (selections.Length == 2 && port.Type.IsFileFlow())
                            continue;
                        if (uncertain && GateMayExecuteEffect(source))
                            break;
                        yield return source;
                        dependencies?.Add(source.ObservedGate);
                        uncertain |= source.Uncertain;
                        if (!data.Definition.MergeInactiveSelections || !port.Type.IsFileFlow())
                            active &= source.Activation;
                        if (active == false)
                            break;
                    }
            }
        }
        Complete(active);

        void Complete(bool? result)
        {
            if (probeOnly)
                scope.ProbeGates.Add((index, output!), result);
            else
            {
                scope.Gates.Add((index, output!), result == true);
                if (dependencies is not null && MutationAncestry.Combine(dependencies) is { } ancestry)
                    scope.GateAncestry.Add((index, output!), ancestry);
                if (result == true && uncertain)
                    scope.UncertainGates.Add((index, output!));
            }
        }
    }

    private bool GateMayExecuteEffect(Request source) =>
        !source.Scope.Gates.ContainsKey((source.Node, source.Port!)) &&
        !(source.Scope.ProbeGates.TryGetValue((source.Node, source.Port!), out var known) && known.HasValue) &&
        MayExecuteEffect(source);

    private bool MayExecuteEffect(Request request, bool unresolvedOnly = false, bool probeArrival = false)
    {
        Dictionary<Request, bool>? unresolved = unresolvedOnly || probeArrival ? [] : null;
        Dictionary<Request, bool> Cache(Request entry) => unresolved ?? entry.Scope.EffectDependencies;
        // Memoize by scope, node and kind. For an arrival probe, check dependencies
        // in order so a checked, effect-free selector can narrow the remaining walk.
        var pending = new Stack<(Request Request, IEnumerator<Request>? Dependencies, Request? Awaiting)>();
        pending.Push((request, null, null));
        while (pending.TryPop(out var frame))
        {
            token.ThrowIfCancellationRequested();
            var current = frame.Request;
            var cache = Cache(current);
            if (frame.Dependencies is { } dependencies)
            {
                var hasEffect = frame.Awaiting is { } checkedDependency && Cache(checkedDependency)[checkedDependency];
                if (hasEffect || !dependencies.MoveNext())
                {
                    dependencies.Dispose();
                    cache.Add(current, hasEffect);
                }
                else
                {
                    var next = dependencies.Current;
                    pending.Push((current, dependencies, next));
                    if (!Cache(next).ContainsKey(next))
                        pending.Push((next, null, null));
                }
                continue;
            }
            if (cache.ContainsKey(current))
                continue;
            if (unresolved is not null && (current.Kind == RequestKind.Value ? current.Scope.HasValue(current.Node, current.Port)
                : current.Scope.IsGateResolved(current.Node, current.Port!, current.Kind == RequestKind.Probe)))
            {
                cache.Add(current, false);
                continue;
            }
            var data = current.Scope.Plan.Nodes[current.Node];
            if (current.Kind == RequestKind.Value && data.Child is null &&
                (data.Definition.HasEffects || data.Definition.ReportsNotice || current.Scope.OwnsLoopOut(current.Node) is not null))
            {
                cache.Add(current, true);
                continue;
            }
            pending.Push((current, EffectDependencies(current, selectInputBinding: probeArrival).GetEnumerator(), null));
        }
        return Cache(request)[request];
    }

    // Selecting bindings requires a depth-first caller that checks each yielded
    // request before resuming this iterator; only then may it resolve a selector.
    private IEnumerable<Request> EffectDependencies(Request request, bool selectInputBinding)
    {
        if (request.StartupExport is { } export)
        {
            yield return export;
            yield break;
        }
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

        if (data.Node.Kind == GraphPorts.Input)
        {
            if (data.Node.CliInput is not null) yield break;
            if (selectInputBinding && scope.ParentSource(data.Node.Port!.Id) is null)
            {
                var enabled = data.Node.Parameters.GetValueOrDefault(InputNode.SetDefault) == "true";
                if (scope.Source(index, InputNode.SetDefault) is { } selector)
                {
                    // Advance only after the yielded request is proven safe or already resolved.
                    var gate = selector with { Kind = RequestKind.Gate };
                    yield return gate;
                    Resolve(gate);
                    if (gate.Active && !gate.Uncertain)
                    {
                        yield return selector;
                        Resolve(selector);
                    }
                    if (InputToggleIsUncertain(selector) || !TryReadInputToggle(selector, out enabled))
                        yield break;
                }
                if (enabled)
                {
                    if (scope.Source(index, InputNode.DefaultValue) is { } selectedFallback)
                        yield return selectedFallback with { Kind = kind };
                }
                else
                    foreach (var (_, binding) in scope.ParentParameterSources(data.Node.Port.Id))
                        yield return binding with { Kind = kind };
                yield break;
            }
            foreach (var (_, external) in scope.ParentParameterSources(data.Node.Port!.Id))
                yield return external with { Kind = kind };
            if (scope.ParentSource(data.Node.Port.Id) is null)
            {
                if (scope.Source(index, InputNode.SetDefault) is { } toggle)
                    yield return toggle;
                if (scope.Source(index, InputNode.DefaultValue) is { } fallback &&
                    (data.Node.Parameters.GetValueOrDefault(InputNode.SetDefault) == "true" || scope.Source(index, InputNode.SetDefault) is not null))
                    yield return fallback with { Kind = kind };
            }
            yield break;
        }
        if (scope.OwnsLoopOut(index) is { } loop)
        {
            if (loop.HasWiredCount && scope.Source(loop.In, ForLoopInNode.Iterations) is { } count)
            {
                yield return count with { Kind = kind };
                if (scope.Source(loop.In, loop.InputId) is { } value)
                {
                    if (kind != RequestKind.Probe)
                        yield return count; // The selected trip count can affect the VALUE gate.
                    yield return value with { Kind = kind };
                }
            }
            else if (loop.MayIterate && scope.Source(loop.In, loop.InputId) is { } source)
                yield return source with { Kind = kind };
            yield break;
        }
        if (scope.IsIterationSeed(index))
            yield break;
        if (selectInputBinding && data.SwitchedBuildStringInputs is { } template)
        {
            var selected = new HashSet<string>();
            foreach (var id in template.Walk(selected.Contains, token))
                if (scope.Source(index, id) is { } source)
                {
                    if (template.Continuations.ContainsKey(id))
                    {
                        var gate = source with { Kind = RequestKind.Gate };
                        yield return gate;
                        Resolve(gate);
                        if (Scope.SelectsAuthoredLiteral(source))
                            selected.Add(id);
                    }
                    yield return source with { Kind = kind };
                }
            yield break;
        }
        var ignoreOperation = data.Definition.MergeInactiveSelections &&
            data.Inputs.Any(input => !input.Type.IsFileFlow() && scope.Source(index, input.Id) is not null) &&
            HasProvablyInactiveSelection(scope, index, data.Inputs);
        foreach (var input in data.Inputs)
            if ((!ignoreOperation || input.Type.IsFileFlow()) && scope.Source(index, input.Id) is { } source)
            {
                if (selectInputBinding && data.SwitchedCompareDependency is { } choice && input.Id == choice.Dependency)
                {
                    var gate = scope.Source(index, choice.Operand)!.Value with { Kind = RequestKind.Gate };
                    yield return gate;
                    Resolve(gate);
                    if (gate.Uncertain || !scope.UsesSwitchedCompareDependency(index))
                        continue;
                }
                yield return source with { Kind = kind };
            }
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
        if (scope.WatchStartup)
            ValidateWatchRequest(request); // Keep the no-effects invariant at the evaluation boundary too.
        if (request.StartupExport is { } export)
        {
            yield return export;
            scope.Values.Add((index, output!), export.Scope.Exports[output!]);
            yield break;
        }
        var gate = new Request(scope, index, NodeGate, RequestKind.Gate);
        // Do not run a gate's effects speculatively just to find earlier work.
        if (request.ArrivalPrefix is not null && (request.TemplatePrefix || scope.Iteration is not null || scope.EventNodes is null) &&
            MayExecuteEffect(gate, unresolvedOnly: true))
            yield break;
        yield return gate;
        var gateAncestry = scope.GateAncestry.GetValueOrDefault((index, NodeGate));
        if (!scope.IsActive(index, NodeGate))
        {
            if (request.ArrivalPrefix is null)
                Complete(new(NodeResult.Inactive, _epoch));
            yield break;
        }
        if (scope.UncertainGates.Contains((index, NodeGate)))
        {
            if (request.ArrivalPrefix is not null)
                yield break;
            // Preserve a diagnostic but do not execute other suppliers whose demand is unknown.
            _deferredMutation |= MayExecuteEffect(request, unresolvedOnly: true);
            var deferred = Defer(data, LocalPreviewOnly);
            Complete(new(deferred with { Ports = data.Outputs.Skip(data.Child is null ? 1 : 0)
                .ToDictionary(port => port.Id, _ => deferred) }, _epoch));
            yield break;
        }
        if (_inspectingPreviewParameter && data.Definition.HasEffects && !scope.IsPreviewSupplier(index))
        {
            if (request.ArrivalPrefix is null)
                Complete(new(Defer(data, UncertainPreviewParameter), _epoch));
            yield break;
        }

        if (data.Node.Kind == GraphPorts.Input)
        {
            var id = data.Node.Port!.Id;
            if (data.Node.CliInput is { } cli)
            {
                Complete(new(cli, 0));
                yield break;
            }
            if (scope.ParentSource(id) is { } external)
            {
                yield return external;
                Complete(external.Signal with { Result = external.Signal.Result.AsSelection() });
                yield break;
            }
            var enabled = data.Node.Parameters.GetValueOrDefault(InputNode.SetDefault) == "true";
            Signal? toggleSignal = null;
            if (scope.Source(index, InputNode.SetDefault) is { } toggle)
            {
                yield return toggle with { Kind = RequestKind.Gate };
                if (toggle.Active)
                {
                    yield return toggle;
                    toggleSignal = toggle.Signal;
                    if (toggleSignal.Result is { Error: null, Series: null, HasLocalPreviewValues: false, Scalar: { } scalar } &&
                        bool.TryParse(scalar, out var flag)) enabled = flag;
                    else
                    {
                        Complete(new(new([], toggleSignal.Result.Error ?? "Set Default requires a scalar Boolean."), _epoch));
                        yield break;
                    }
                }
                else enabled = false;
            }
            if (enabled)
            {
                if (scope.Source(index, InputNode.DefaultValue) is { } fallback)
                {
                    yield return fallback with { Kind = RequestKind.Gate };
                    if (!fallback.Active)
                    {
                        Complete(new(NodeResult.Inactive, _epoch));
                        yield break;
                    }
                    yield return fallback;
                    Complete(fallback.Signal with { Result = fallback.Signal.Result.AsSelection(),
                        Ancestry = MutationAncestry.Combine(new[] { fallback.Signal.Ancestry, toggleSignal?.Ancestry }),
                        DefaultSource = InputDefaultSource.None });
                }
                else Complete(InputLiteral(data.Node) with { Ancestry = toggleSignal?.Ancestry });
            }
            else if (scope.Parent is null)
                Complete(RequiredInput(data.Node));
            else
            {
                var parent = scope.Parent.Plan.Nodes[scope.ParentIndex];
                var port = parent.Inputs.Single(port => port.Id == id);
                var bindings = new Dictionary<string, Signal>();
                foreach (var (parameter, source) in scope.ParentParameterSources(id))
                {
                    yield return source;
                    bindings.Add(parameter, source.Signal);
                }
                Complete(ResolveBinding(parent, port, bindings));
            }
            yield break;
        }

        if (data.Child is not null)
        {
            var child = scope.Child(index);
            if (output is not null && scope.OpenSubnets.Contains(index))
                yield return new(child, child.OutputNodes[output]);
            else
                foreach (var terminal in child.ScheduleTerminals(child.DemandedTerminals(output), token))
                    if ((output is not null && child.Plan.Nodes[terminal.Node].Node.Kind == GraphPorts.Output) ||
                        CanDemandArrivalTerminal(child, terminal.Node))
                        yield return terminal;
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
            (!data.Definition.MergeInactiveSelections || hasSelectionPair && !merge))
        {
            // Demand the earlier supplier first, keeping each value bound to its original
            // input ID. At a set join, only the selection suppliers compete for priority.
            orderedInputs = data.Inputs.OrderBy(port =>
            {
                var priority = !hasSelectionPair || port.Type.IsFileFlow() ? scope.Source(index, port.Id)?.Priority : null;
                return (!priority.HasValue, priority);
            });
        }
        var selectedTemplateInputs = data.SwitchedBuildStringInputs?.Walk(id => scope.Source(index, id) is { } source &&
            Scope.SelectsAuthoredLiteral(source), token).ToHashSet();
        foreach (var port in orderedInputs)
        {
            if (selectedTemplateInputs?.Contains(port.Id) == false)
                continue;
            if (port.Id == data.SwitchedCompareDependency?.Dependency && !scope.UsesSwitchedCompareDependency(index))
                continue;
            if ((merge && !port.Type.IsFileFlow()) || scope.Source(index, port.Id) is not { } source || !source.Active)
                continue;
            if (request.TemplatePrefix)
            {
                var order = request.ArrivalPrefix!.Value;
                // The gate has selected the authored continuation by now. Do
                // not demand unrelated inputs or finish this node in the early slot.
                if (data.SwitchedBuildStringInputs is { } template && !template.Entries.Contains(port.Id) && source.Priority == order)
                    yield return source;
                else if (source.Scope == scope && scope.TemplatePrefixes(source.Node)?.Contains(order) == true)
                    yield return source with { ArrivalPrefix = order, TemplatePrefix = true };
                continue;
            }
            if (request.ArrivalPrefix is { } cutoff)
            {
                if (source.Scope == scope && scope.SupplierOrders(source.Node)?.Contains(cutoff) == true)
                {
                    // Visit the earlier suppliers behind this input without resolving its value.
                    yield return source with { ArrivalPrefix = cutoff };
                    continue;
                }
                if (source.Priority is not { } priority || priority > cutoff)
                {
                    if (scope.Iteration is not null || scope.EventNodes is null)
                        continue; // A later input can still carry an earlier partial visit.
                    yield break;
                }
            }
            yield return source;
            var signal = source.Signal;
            if (signal.Result.Error is { } error && data.ShortCircuitsInputs && !data.UsesRowSequence(port.Id, signal))
            {
                if (request.ArrivalPrefix is not null)
                    yield break;
                var name = scope.Plan.Nodes[source.Node].Definition.Name;
                Complete(new(signal.Result.PreviewDeferred ? Defer(data, $"{name}: {error}")
                    : new([], $"Fix the upstream node: {name}. {error}"), _epoch));
                yield break;
            }
            if (data.Node.Kind == BranchNode.Id && port.Id == BranchNode.Condition && signal.Result.HasLocalPreviewValues)
            {
                Complete(new(Defer(data, LocalPreviewOnly), _epoch));
                yield break;
            }
            if (data.Node.Kind == BranchNode.Id && port.Id == BranchNode.Condition && signal.Result.Series is not null)
            {
                Complete(new(new([], "Branch does not support Boolean lists. Use Split for per-file conditions."), _epoch));
                yield break;
            }
            inputs.Add(port.Id, signal);
        }
        if (request.ArrivalPrefix is not null)
            yield break;
        var hasDisplayOverride = false;
        foreach (var port in data.Inputs)
            if (scope.Plan.PreviewLinks.TryGetValue((index, port.Id), out var previewLink))
            {
                Signal signal;
                if (_inspectingPreviewParameter)
                {
                    // A nested read-only supplier can reuse this private scope. Do not
                    // introduce speculative file operations into that shared snapshot.
                    var supplier = new Request(scope, previewLink.From, previewLink.Source);
                    if (MayExecuteEffect(supplier))
                    {
                        Complete(new(Defer(data, UncertainPreviewParameter), _epoch));
                        yield break;
                    }
                    yield return supplier with { Kind = RequestKind.Gate };
                    if (!supplier.Active)
                        continue;
                    yield return supplier;
                    signal = supplier.Signal;
                }
                else
                    signal = InspectPreviewParameter(scope, previewLink);
                if (signal.Result.IsInactive)
                    continue; // This arrival does not supply a display override.
                if (signal.Result.Error is { } error)
                {
                    var name = scope.Plan.Nodes[previewLink.From].Definition.Name;
                    Complete(new(Defer(data, $"Preview-only input from {name}: {error}"), _epoch));
                    yield break;
                }
                inputs.Add(port.Id, signal);
                hasDisplayOverride = true;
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
        {
            var evaluated = EvaluateOperator(scope.Plan, index, inputs, scope.ReportPrefix, gateAncestry);
            Complete(hasDisplayOverride && evaluated.Result.Error is { } error && !evaluated.Result.PreviewDeferred
                ? new(Defer(data, $"Cannot apply the Preview-only input: {error}"), _epoch) : evaluated);
        }

        void Complete(Signal signal)
        {
            if (gateAncestry is not null)
                signal = signal with { Ancestry = MutationAncestry.Combine(new[] { signal.Ancestry, gateAncestry }) };
            var result = signal.Result;
            if (data.Node.Kind == GraphPorts.Output)
            {
                scope.Exports.Add(data.Node.Port!.Id, signal);
                result = OutputSelection(data.Node, signal);
            }
            // An Input only transports this template; report the scalar error at actual scalar consumers.
            scope.Results.Add(index, data.Node.Kind == GraphPorts.Input && signal.ScalarRenderFailed ? result with { Error = null } : result);
            for (var i = 0; i < data.Outputs.Length; i++)
            {
                var id = data.Outputs[i].Id;
                var value = i == 0 ? result : result.Ports.GetValueOrDefault(id) ?? new NodeResult([], result.Error, result.Warning)
                    { PreviewDeferred = result.PreviewDeferred, IsInactive = result.IsInactive };
                if (scope.OwnsLoopOut(index) is not null && i == 0)
                    value = value.AsSelection();
                scope.Values.Add((index, id), signal with { Result = value.WithoutNotice().WithoutPreviewEffects(),
                    Epoch = value.SelectionEpoch ?? signal.Epoch, Template = i == 0 ? signal.Template : null,
                    ScalarRenderFailed = i == 0 && signal.ScalarRenderFailed,
                    DefaultSource = i == 0 ? signal.DefaultSource : InputDefaultSource.None });
            }
        }
    }

    private const string NodeGate = "";
    private const string UncertainPreviewParameter = "This Preview-only parameter depends on a file operation that cannot be inspected in this context. Its downstream Preview cannot be planned safely.";
    private bool _inspectingPreviewParameter;

    private Signal InspectPreviewParameter(Scope liveScope, SavedLink link)
    {
        if (liveScope.Values.TryGetValue((link.From, link.Source), out var liveValue))
            return liveValue;

        // Inspect at this point in the arrival, with a private filesystem simulation
        // and caches. No speculative value or mutation can enter the real plan.
        var inspection = new WorkflowEvaluation(defaultFolder, pathBase, false, token, watchPlaceholders: watchPlaceholders)
        {
            _preview = _preview!.Snapshot(),
            _epoch = _epoch,
            _deferredMutation = _deferredMutation,
            _checkWatchDestination = _checkWatchDestination,
            _inspectingPreviewParameter = true
        };

        foreach (var (path, change) in _fileChanges)
            inspection._fileChanges.Add(path, change);
        inspection._changedFolders.UnionWith(_changedFolders);
        inspection._deferredFileChanges.UnionWith(_deferredFileChanges);

        var chain = new Stack<Scope>();
        for (Scope? current = liveScope; current is not null; current = current.Parent)
            chain.Push(current);
        var original = chain.Pop();
        var root = new Scope(original.Plan, watchNode: original.WatchTrigger, basis: original);
        var scope = root;
        while (chain.TryPop(out var next))
            scope = scope.Child(next.ParentIndex);

        var source = new Request(scope, link.From, link.Source);
        inspection.Resolve(source with { Kind = RequestKind.Gate });
        if (source.Active)
            inspection.Resolve(source);
        inspection.Finish(root);
        for (Scope? current = scope, live = liveScope; current is not null; current = current.Parent, live = live!.Parent)
            foreach (var (index, result) in current.Results)
                if (current.IsPreviewSupplier(index))
                    live!.InspectionResults.TryAdd(index, result with { IsPreviewInspection = true });
        return source.Active ? source.Signal : new(NodeResult.Inactive, _epoch);
    }

    private enum RequestKind { Value, Gate, Probe }

    private readonly record struct Request(Scope Scope, int Node, string? Port = null, RequestKind Kind = RequestKind.Value)
    {
        public int? ArrivalPrefix { get; init; }
        public bool TemplatePrefix { get; init; }
        public int? Priority => Scope.QueuePriorities?[Node];
        // A named startup request follows the export boundary, not the subnet's
        // aggregate activation or its sibling terminals.
        public Request? StartupExport
        {
            get
            {
                if (!Scope.WatchStartup || Port is not { Length: > 0 } || Scope.Plan.Nodes[Node].Child is null)
                    return null;
                var child = Scope.Child(Node);
                return new(child, child.OutputNodes[Port], Kind == RequestKind.Value ? null : NodeGate, Kind);
            }
        }
        public bool? Activation => Kind == RequestKind.Probe ? Scope.ProbeGates[(Node, Port!)] : Active;
        public bool Active => Scope.IsActive(Node, Port!);
        public MutationAncestry? ObservedGate => Kind == RequestKind.Gate ? Scope.GateAncestry.GetValueOrDefault((Node, Port!)) : null;
        public bool Uncertain => Kind == RequestKind.Gate && Scope.UncertainGates.Contains((Node, Port!));
        public Signal Signal => Scope.Values[(Node, Port!)];
    }

    private sealed record SwitchedTemplateInputs(string[] Entries, Dictionary<string, string[]> Continuations)
    {
        public IEnumerable<string> Walk(Predicate<string> selectsLiteral, CancellationToken token, Predicate<string>? mayRunEffect = null)
        {
            var pending = new PriorityQueue<string, (bool MayRunEffect, int Order)>();
            var seen = new HashSet<string>();
            var order = 0;
            foreach (var entry in Entries) Push(entry);
            while (pending.TryDequeue(out var id, out _))
            {
                token.ThrowIfCancellationRequested();
                yield return id;
                if (Continuations.TryGetValue(id, out var next) && selectsLiteral(id))
                    foreach (var dependency in next)
                        Push(dependency);
            }

            void Push(string id)
            {
                if (seen.Add(id)) pending.Enqueue(id, (mayRunEffect?.Invoke(id) == true, order++));
            }
        }
    }

    private sealed class Scope(Plan plan, Scope? parent = null, int parentIndex = -1, Scope? outer = null,
        LoopScope? iteration = null, int? watchNode = null, Scope? basis = null, bool watchStartup = false, string reportPrefix = "")
    {
        public HashSet<int>? EventNodes { get; } = watchNode is { } root ? EventReach(plan, [root])
            : parent?.EventNodes is { } parentNodes ? EventReach(plan, BoundarySeeds(plan, parent, parentIndex, parentNodes), parent, parentIndex) : outer?.EventNodes;
        public HashSet<int>? WatchNodes { get; } = watchNode.HasValue ? EventReach(plan,
            Enumerable.Range(0, plan.Nodes.Length).Where(index => plan.Nodes[index].Node.Kind == WatchFolderNode.Id))
            : parent?.WatchNodes is { } watchNodes ? EventReach(plan, BoundarySeeds(plan, parent, parentIndex, watchNodes), parent, parentIndex) : outer?.WatchNodes;

        private static IEnumerable<int> BoundarySeeds(Plan plan, Scope parent, int parentIndex, HashSet<int> nodes) =>
            Enumerable.Range(0, plan.Nodes.Length).Where(index =>
                plan.Nodes[index].Node is { Kind: GraphPorts.Input, CliInput: null, Port: { } port } &&
                ParameterSources(parent, parentIndex, port.Id).Any(binding => nodes.Contains(binding.Source.Node)));

        private static HashSet<int> EventReach(Plan plan, IEnumerable<int> seeds, Scope? parent = null, int parentIndex = -1)
        {
            var outgoing = plan.Links.Values.Where(IsPossibleEventLink).ToLookup(link => link.From, link => link.To);

            // Plan links still own their suppliers, but an overridden or statically
            // disabled fallback is not a dependency that can trigger a batch.
            bool IsPossibleEventLink(SavedLink link)
            {
                var target = plan.Nodes[link.To].Node;
                return target.Kind != GraphPorts.Input || (target.CliInput is null &&
                    parent?.Source(parentIndex, target.Port!.Id) is null &&
                    (link.Target != InputNode.DefaultValue || target.Parameters.GetValueOrDefault(InputNode.SetDefault) == "true" ||
                        plan.Links.ContainsKey((link.To, InputNode.SetDefault))));
            }
            var todo = new Queue<int>(seeds);
            var reached = new HashSet<int>();
            while (todo.TryDequeue(out var index))
                if (reached.Add(index))
                {
                    if (plan.Owners.TryGetValue(index, out var loop))
                    {
                        // Out invokes the body with both iteration seeds, including branches
                        // that consume only metadata and never feed the Result input.
                        if (index == loop.Out)
                        {
                            todo.Enqueue(loop.In);
                            todo.Enqueue(loop.Metadata);
                        }
                        else
                            todo.Enqueue(loop.Out);
                    }
                    foreach (var dependent in outgoing[index])
                        todo.Enqueue(dependent);
                }
            return reached;
        }

        public Plan Plan { get; } = plan;
        public Scope? Parent { get; } = parent;
        public Scope? Outer { get; } = outer;
        public int ParentIndex { get; } = parentIndex;
        public string ReportPrefix { get; } = parent is null ? reportPrefix
            : parent.ReportPrefix + RunReport.NodeLabel(parent.Plan.Nodes[parentIndex].Definition.Name, parentIndex) + " / ";
        public int? WatchTrigger { get; } = watchNode;
        // Keep already-resolved selections, including per-occurrence sample identity.
        // Never publish new values from this private copy back to the active scope.
        public Dictionary<int, NodeResult> Results { get; } = basis is null ? [] : new(basis.Results);
        public Dictionary<int, NodeResult> InspectionResults { get; } = [];
        public Dictionary<(int, string), Signal> Values { get; } = basis is null ? [] : new(basis.Values);
        public Dictionary<string, Signal> Exports { get; } = basis is null ? [] : new(basis.Exports);
        public Dictionary<Request, bool> EffectDependencies { get; } = [];
        public Dictionary<(int, string), bool> Gates { get; } = basis is null ? [] : new(basis.Gates);
        public Dictionary<(int, string), MutationAncestry> GateAncestry { get; } = basis is null ? [] : new(basis.GateAncestry);
        public HashSet<(int, string)> UncertainGates { get; } = basis is null ? [] : new(basis.UncertainGates);
        public Dictionary<(int, string), bool?> ProbeGates { get; } = basis is null ? [] : new(basis.ProbeGates);
        public bool IsGateResolved(int node, string port, bool probeOnly) => probeOnly
            ? ProbeGates.ContainsKey((node, port)) : Gates.ContainsKey((node, port));
        public Dictionary<string, int> OutputNodes => Plan.OutputNodes;
        public int[] Terminals => Plan.Terminals(Iteration);

        private Dictionary<int, HashSet<int>>? _supplierPrefixes;
        public HashSet<int>? SupplierOrders(int node) => _supplierPrefixes?.GetValueOrDefault(node);

        public IEnumerable<Request> ScheduleTerminals(IEnumerable<int> terminals, CancellationToken token)
        {
            if (QueuePriorities is null)
                return terminals.Select(index => new Request(this, index));
            if (Iteration is not null || EventNodes is null)
                _supplierPrefixes = Plan.SupplierPrefixes(Iteration, token);
            if (Iteration is null && EventNodes is null && _supplierPrefixes?.Count == 0 && Plan.Queue?.TemplatePrefixes.Count is not > 0)
                return terminals.Select(index => new Request(this, index));

            return terminals.SelectMany(Steps).OrderBy(request =>
            {
                var priority = request.ArrivalPrefix ?? request.Priority;
                // OuterRoots was sorted by each terminal's full priority, not by
                // its supplier slots. Break queued ties by saved terminal index.
                var savedOrder = priority.HasValue && Iteration is null && EventNodes is null && _supplierPrefixes?.Count > 0
                    ? request.Node : 0;
                return (!priority.HasValue, priority, savedOrder);
            });

            IEnumerable<Request> Steps(int index)
            {
                var request = new Request(this, index);
                var data = Plan.Nodes[index];
                if (TemplatePrefixes(index) is { } templateOrders)
                    foreach (var order in templateOrders)
                        if (!(request.Priority <= order))
                            yield return request with { ArrivalPrefix = order, TemplatePrefix = true };
                if (SupplierOrders(index) is { } supplierOrders)
                    foreach (var order in supplierOrders)
                        yield return request with { ArrivalPrefix = order };
                // In Watch, an early scalar supplier may not be visited as a root.
                if (Iteration is null && EventNodes is not null && RunQueueSchedule.CanSplitSuppliers(data.Node, data.Definition) &&
                    data.Inputs.Any(port => port.Type.IsFileFlow() && Source(index, port.Id) is not null))
                    foreach (var earlier in data.Inputs.Where(port => !port.Type.IsFileFlow())
                        .Select(port => Source(index, port.Id)?.Priority).OfType<int>().Where(order => !(request.Priority <= order)).Distinct())
                        yield return request with { ArrivalPrefix = earlier };
                yield return request;
            }
        }
        public HashSet<int>? TemplatePrefixes(int node) => Plan.Queue?.TemplatePrefixes.GetValueOrDefault(node);
        public int?[]? QueuePriorities => Iteration is null ? Plan.Queue?.OuterPriorities : Plan.Queue?.Priorities;
        public LoopScope? Iteration { get; } = iteration;
        public bool IsIterationSeed(int node) => Iteration is { } loop && (node == loop.In || node == loop.Metadata);
        public LoopScope? OwnsLoopOut(int node) => Iteration is null && Plan.Owners.GetValueOrDefault(node) is { } loop && loop.Out == node ? loop : null;
        public Dictionary<int, Scope> Children { get; } = [];
        public HashSet<int> OpenSubnets { get; } = basis is null ? [] : new(basis.OpenSubnets);

        public bool WatchStartup { get; } = watchStartup || parent?.WatchStartup == true;

        public IEnumerable<int> DemandedTerminals(string? output) => Terminals.Where(node =>
        {
            var candidate = Plan.Nodes[node].Node;
            if (output is not null && candidate.Kind == GraphPorts.Output && candidate.Port!.Id != output)
                return false;
            if (EventNodes is null)
                return true;
            if (Parent?.EventNodes?.Contains(ParentIndex) == true)
                return EventNodes.Contains(node);
            // A static subnet may provide a requested value, but its independent terminals
            // are not part of this event and must not repeat with every arrival.
            return output is not null && candidate.Kind == GraphPorts.Output;
        });
        public Scope Child(int index) => Children.TryGetValue(index, out var child) ? child
            : Children[index] = new(Plan.Nodes[index].Child!, this, index, basis: basis?.Children.GetValueOrDefault(index));
        public Request? Source(int index, string port) => Plan.Links.TryGetValue((index, port), out var link)
            ? new(Iteration is null || Iteration.Members.Contains(link.From) ? this : Outer!, link.From, link.Source) : null;
        public bool UsesSwitchedCompareDependency(int index)
        {
            // Called only after resolving the promoted operand's gate. Invalid,
            // inactive and Preview-deferred switches do not select a literal.
            var (operand, _) = Plan.Nodes[index].SwitchedCompareDependency!.Value;
            return SelectsAuthoredLiteral(Source(index, operand)!.Value);
        }
        public static bool SelectsAuthoredLiteral(Request source)
        {
            var input = source with { Kind = RequestKind.Gate };
            var toggle = input.Scope.Source(input.Node, InputNode.SetDefault)!.Value;
            return input.Active && !input.Uncertain && TryReadInputToggle(toggle, out var enabled) && enabled;
        }
        public Request? ParentSource(string port) => Parent?.Source(ParentIndex, port);
        public IEnumerable<(string Id, Request Source)> ParentParameterSources(string port) => Parent is { } enclosing
            ? ParameterSources(enclosing, ParentIndex, port) : [];
        private static IEnumerable<(string Id, Request Source)> ParameterSources(Scope enclosing, int index, string port) =>
            enclosing.Plan.Nodes[index].ParameterValues.WiredDependencies(port, id => enclosing.Source(index, id) is not null)
                .Select(id => (id, enclosing.Source(index, id)!.Value));
        public bool IsActive(int index, string port) => Gates[(index, port)];
        public bool HasValue(int node, string? port) => port is null ? Results.ContainsKey(node) : Values.ContainsKey((node, port));
        public bool IsPreviewSupplier(int node) => Plan.PreviewSuppliers.Contains(node) || Parent?.IsPreviewSupplier(ParentIndex) == true;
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
