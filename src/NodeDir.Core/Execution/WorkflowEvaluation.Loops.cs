namespace NodeDir.Core;

internal sealed partial class WorkflowEvaluation
{
    internal const string DeferredLoopOutcome = "Some loop outcomes could not be planned. Use Run to see the complete results.";

    private IEnumerable<Request> ResolveLoop(Scope outer, LoopScope loop, Action<Signal> complete)
    {
        var counted = loop.RepeatCount.HasValue;
        var source = outer.Source(loop.In, loop.InputId);
        if (!counted && (source is null || outer.Source(loop.Out, ForEachOutNode.Result) is null))
        {
            complete(new(new([], source is null ? "Connect Items to For Each In." : "Connect Result to For Each Out."), _epoch));
            yield break;
        }
        var empty = new Signal(new([]), _epoch);
        var repeatCount = loop.RepeatCount;
        MutationAncestry? countAncestry = null;
        if (loop.HasWiredCount)
        {
            if (outer.Source(loop.In, ForLoopInNode.Iterations) is not { } countSource)
            {
                Fail(ForLoopInNode.InvalidCount);
                yield break;
            }
            yield return countSource;
            var countSignal = countSource.Signal;
            var count = countSignal.Result;
            if (count.IsInactive)
            {
                complete(new(NodeResult.Inactive, _epoch));
                yield break;
            }
            if (count.HasLocalPreviewValues || count.PreviewDeferred)
            {
                Fail(count.Error ?? DeferredLoopOutcome, deferred: true);
                yield break;
            }
            if (!ForLoopInNode.TryCount(count, out var trips))
            {
                Fail(count.Error ?? (count.Series is null ? ForLoopInNode.InvalidCount :
                    "ITERATIONS requires a scalar value, not a per-file series."));
                yield break;
            }
            repeatCount = trips;
            countAncestry = countSignal.Ancestry;
        }
        var collection = empty;
        if (repeatCount != 0)
        {
            if (source is { } upstream)
            {
                yield return upstream;
                collection = upstream.Signal;
            }
            else if (counted)
                collection = ResolveBinding(outer.Plan.Nodes[loop.In], outer.Plan.Nodes[loop.In].Inputs.Single(port => port.Id == loop.InputId),
                    new Dictionary<string, Signal>());
        }
        if (collection.Result.Error is { } error)
        {
            Fail(error, collection.Result.PreviewDeferred);
            yield break;
        }

        var type = outer.Plan.Nodes[loop.In].Outputs[0].Type;
        var groups = type == PortType.FileGroups;
        var feedback = counted || outer.Plan.Nodes[loop.Out].Node.Parameters.GetValueOrDefault(ForEachOutNode.Mode) == "Feedback";
        var loopStart = _epoch;
        var localPreview = collection.Result.HasLocalPreviewValues;
        var total = repeatCount ?? (groups ? collection.Result.Groups.Count : collection.Result.Files.Count);
        if (countAncestry is not null)
            collection = collection with { Ancestry = MutationAncestry.Combine([collection.Ancestry, countAncestry]) };
        var countedInput = counted ? collection.Result.AsSelection() with { SelectionEpoch = collection.Epoch } : null;
        var seed = counted ? empty with { Result = new([], Scalar: DefaultSeed(type)) } : empty;
        Signal? lastSuccess = null;
        var previous = seed;
        var hasDeferredIteration = false;
        var successes = new List<Signal>();
        var failures = new List<IterationFailure>();
        var iterations = new List<LoopIteration>();
        var reportPrefix = outer.ReportPrefix + RunReport.NodeLabel(outer.Plan.Nodes[loop.Out].Definition.Name, loop.Out) + " / ";
        for (var index = 0; index < total; index++)
        {
            token.ThrowIfCancellationRequested();
            var group = !counted && groups ? collection.Result.Groups[index] : null;
            var name = counted ? "" : group?.Name ?? Path.GetFileName(collection.Result.Files[index]);
            var scope = new Scope(outer.Plan, outer: outer, iteration: loop, reportPrefix: reportPrefix + RunReport.IterationLabel(index, name) + " / ");
            var item = countedInput ?? (group is null
                ? collection.Result.SelectRows([index]).AsSelection() with { SelectionEpoch = collection.Epoch }
                : new NodeResult([]) { Groups = [group] });
            var itemSignal = collection with { Result = WithCollectionConfidence(item) };
            var itemPorts = new Dictionary<string, Signal> { [ForEachInNode.Previous] = feedback ? previous : empty };
            if (group is not null)
                itemPorts.Add(ForEachInNode.Files, new(WithCollectionConfidence(group.Selection.AsSelection()), group.Epoch, collection.Ancestry));
            Seed(scope, loop.In, ForEachInNode.Item, itemSignal, itemPorts);
            Seed(scope, loop.Metadata, ForEachMetadataNode.Index, Metadata(TypedValue.Format(index)), new()
            {
                [ForEachMetadataNode.Total] = Metadata(TypedValue.Format(total)),
                [ForEachMetadataNode.Name] = Metadata(name)
            });
            foreach (var request in scope.ScheduleTerminals(scope.Terminals, token))
                // Out is the required return value, even if it does not itself depend on the arrival.
                // Independently scheduled body effects need their own live path to the event.
                if (request.Node == loop.Out || outer.EventNodes?.Contains(loop.Out) != true || CanDemandArrivalTerminal(scope, request.Node))
                    yield return request;
            Finish(scope);
            foreach (var member in loop.Members)
                if (member != loop.Out)
                {
                    outer.Results.Remove(member);
                    if (scope.Results.TryGetValue(member, out var inspection))
                        outer.Results[member] = inspection with { IsIterationInspection = true };
                }

            var selected = scope.Values[(loop.Out, ForEachOutNode.Result)];
            var operations = scope.Results.Where(pair => pair.Key != loop.Out).ToDictionary();
            localPreview |= selected.Result.HasLocalPreviewValues || operations.Values.Any(operation =>
                operation.DescendantsAndSelf().Any(result => result.HasLocalPreviewValues));
            var reason = IterationError(selected.Result, operations.Where(pair => !scope.IsIterationSeed(pair.Key)).Select(pair => pair.Value),
                out var deferred);
            IterationFailure? failure = null;
            NodeResult? output = null;
            if (reason is not null)
            {
                failure = new(index, name, item, reason);
                failures.Add(failure);
            }
            else if (deferred)
            {
                hasDeferredIteration = true;
                if (feedback)
                    previous = new(new([], DeferredLoopOutcome) { PreviewDeferred = true }, _epoch);
            }
            else if (!selected.Result.IsInactive)
            {
                output = selected.Result.AsSelection() with { SelectionEpoch = selected.Epoch };
                previous = lastSuccess = selected with { Result = output };
                if (!feedback)
                    successes.Add(lastSuccess);
            }
            iterations.Add(new(index, name, item, output, failure, operations));
        }

        var result = feedback ? (lastSuccess ?? empty).Result : CollectIterations(successes, loopStart, groups);
        localPreview |= result.HasLocalPreviewValues;
        // Keep confirmed outputs available for inspection, but don't use an incomplete
        // selection (or an unknown feedback value) as though it were the Run result.
        if (feedback ? previous.Result.PreviewDeferred : hasDeferredIteration)
            result = result with { Error = DeferredLoopOutcome, PreviewDeferred = true };
        var operationsInOrder = iterations.SelectMany(iteration => iteration.Nodes.Values).ToArray();
        var combined = PreviewFileEffects.Summarize(operationsInOrder)(result) with
        {
            Iterations = iterations,
            PlannedRemovals = operationsInOrder.SelectMany(value => value.PlannedRemovals).ToArray(),
            PlannedRemovalAttributes = operationsInOrder.SelectMany(value => value.PlannedRemovalAttributes).ToArray(),
            PreviewRemovalOccurrences = _preview is null ? null : operationsInOrder
                .SelectMany(value => value.PreviewRemovalOccurrences ?? Enumerable.Repeat<PreviewFileOccurrence?>(null, value.PlannedRemovals.Count)).ToArray(),
            PlaceholderRemovals = _preview is null ? null : operationsInOrder
                .SelectMany(value => value.PlaceholderRemovals ?? Enumerable.Repeat<PlaceholderFile?>(null, value.PlannedRemovals.Count)).ToArray(),
            Ports = new Dictionary<string, NodeResult>
            {
                [ForEachOutNode.Failures] = new([]) { IterationFailures = failures, PreviewDeferred = hasDeferredIteration }
            }
        };
        complete(new(localPreview ? combined.AsLocalPreview() : combined, feedback ? (lastSuccess ?? empty).Epoch : _epoch,
            feedback ? lastSuccess?.Ancestry : MutationAncestry.Combine(successes),
            combined.Error is null && feedback ? lastSuccess?.Template : null));

        NodeResult WithCollectionConfidence(NodeResult value) => collection.Result.HasLocalPreviewValues ? value.AsLocalPreview() : value;

        Signal Metadata(string value) => new(new([], Scalar: value)
        { HasLocalPreviewValues = collection.Result.HasLocalPreviewValues }, loopStart, collection.Ancestry);

        void Fail(string error, bool deferred = false)
        {
            _deferredMutation |= loop.HasWiredCount && deferred;
            complete(new(new([], $"{outer.Plan.Nodes[loop.In].Definition.Name}: {error}") { PreviewDeferred = deferred }, _epoch));
        }
    }

    private static string? DefaultSeed(PortType type) => type switch
    {
        PortType.String => "", PortType.Number => "0", PortType.Boolean => "false", _ => null
    };

    private static void Seed(Scope scope, int index, string primary, Signal signal, Dictionary<string, Signal> ports)
    {
        scope.Values.Add((index, primary), signal);
        foreach (var (id, port) in ports)
            scope.Values.Add((index, id), port);
        scope.Results.Add(index, signal.Result with { Ports = ports.ToDictionary(pair => pair.Key, pair => pair.Value.Result) });
    }

    private static string? IterationError(NodeResult selected, IEnumerable<NodeResult> operations, out bool deferred)
    {
        deferred = selected.PreviewDeferred;
        if (!deferred && selected.Error is { } selectedError)
            return selectedError;
        foreach (var result in operations.SelectMany(operation => operation.DescendantsAndSelf()))
        {
            deferred |= result.PreviewDeferred;
            if (!result.PreviewDeferred && result.Error is { } error)
                return error;
            foreach (var port in result.Ports.Values.Where(port => !port.IsInactive))
            {
                deferred |= port.PreviewDeferred;
                if (!port.PreviewDeferred && port.Error is { } portError)
                    return portError;
            }
            // An attempted filesystem operation that could not produce its result (including
            // a collision) is not the deliberate inactivity of an unchosen Branch output.
            if (result.Effect?.Diagnostics.FirstOrDefault(item => !item.Skipped || result.Scalar is null) is { } diagnostic)
                return $"{diagnostic.Path}: {diagnostic.Reason}";
        }
        return null;
    }

    private NodeResult CollectIterations(List<Signal> successes, int loopStart, bool groups)
    {
        var warning = false;
        var localPreview = false;
        Func<string, int, bool>? isCurrent = _preview is null ? null : IsCurrentInLoop;
        var result = groups
            ? new NodeResult([]) { Groups = successes.SelectMany(success => success.Result.Groups).Select(CollectGroup).ToArray() }
            : FileSelectionCombiner.CombineRows(successes.Select(CollectFiles), token, preserveEpochs: _preview is not null);
        return result with
        {
            HasLocalPreviewValues = localPreview,
            Warning = warning ? "Some iteration outputs were changed or removed by a later iteration." : null
        };

        bool IsCurrentInLoop(string path, int epoch)
        {
            var globallyCurrent = IsCurrent(path, epoch);
            var currentInLoop = IsCurrent(path, Math.Max(epoch, loopStart));
            localPreview |= !globallyCurrent && currentInLoop;
            return currentInLoop;
        }

        NodeResult CollectFiles(Signal success)
        {
            var current = CurrentSelection(success, isCurrent, preserveEpoch: _preview is not null);
            warning |= current.Files.Count != success.Result.Files.Count;
            return current;
        }

        FileGroup CollectGroup(FileGroup group)
        {
            token.ThrowIfCancellationRequested();
            var current = CurrentSelection(new(group.Selection, group.Epoch), isCurrent);
            if (current.Files.Count == group.Selection.Files.Count)
                return group;
            warning = true;
            // Keep the named group and its stale-member marker even when no rows survive.
            return group with { Selection = current with { Warning = group.Selection.Warning, HasDroppedStaleGroupMembers = true } };
        }
    }
}
