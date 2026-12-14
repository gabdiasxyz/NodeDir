using System.Globalization;

namespace NodeDir.Core;

internal static class RunQueueSchedule
{
    internal sealed record Schedule(int[] Roots, int?[] Priorities, int[] OuterRoots, int?[] OuterPriorities,
        Dictionary<int, HashSet<int>> TemplatePrefixes);

    // Routing and scope boundaries keep their specialized activation and demand rules.
    internal static bool CanSplitSuppliers(SavedNode node, NodeDefinition definition) => node.Network is null &&
        node.Kind is not (BranchNode.Id or GraphPorts.Input) && !definition.MergeInactiveSelections;

    internal static bool CanForwardPrefix(SavedNode node, NodeDefinition definition, bool allowBranch) =>
        node.Kind == BranchNode.Id ? allowBranch : CanSplitSuppliers(node, definition) && !definition.GatesOutputsByResult;

    public static Schedule? Plan(GraphData graph, CancellationToken token, bool conditional, bool watchEvent, LoopScope[] loops,
        IReadOnlySet<string>? enclosingWires, HashSet<SavedLink> switchedLinks, HashSet<int> demandOnly, HashSet<int> producers)
    {
        if (!graph.Nodes.Any(node => node.Kind == RunQueueNode.Id))
            return null;

        // Keep the original links for terminal ownership. An Input whose fallback
        // cannot be selected must not inherit priority from that fallback's suppliers.
        var targets = graph.Links.Select(link => (link.To, link.Target)).ToHashSet();
        bool CarriesPriority(SavedLink link)
        {
            var target = graph.Nodes[link.To];
            // A direct enclosing wire, like a CLI binding, wins before the local selector is read.
            return target.Kind != GraphPorts.Input || (target.CliInput is null && enclosingWires?.Contains(target.Port!.Id) != true &&
                (link.Target != InputNode.DefaultValue || target.Parameters.GetValueOrDefault(InputNode.SetDefault) == "true" ||
                    targets.Contains((link.To, InputNode.SetDefault))));
        }
        var priorityGraph = graph with { Links = graph.Links.Where(link => CarriesPriority(link) && !switchedLinks.Contains(link)).ToArray() };
        var count = graph.Nodes.Length;
        var outgoing = graph.Nodes.Select(_ => new List<int>()).ToArray();
        var hasFileConsumer = new bool[count];
        var incoming = new int[count];
        var loopTypes = GraphPorts.ResolveInferredTypes(graph);
        var fileNodes = graph.Nodes.Select((node, index) => GraphPorts.Outputs(node, loopTypes.GetValueOrDefault(index, PortType.String))
            .Any(port => port.Type.IsFileFlow())).ToArray();
        var fileInputs = graph.Nodes.Select((node, index) => GraphPorts.Inputs(node, loopTypes.GetValueOrDefault(index, PortType.String)).Where(port => port.Type.IsFileFlow())
            .Select(port => port.Id).ToHashSet()).ToArray();
        foreach (var link in graph.Links)
        {
            token.ThrowIfCancellationRequested();
            if (!fileInputs[link.To].Contains(link.Target))
                continue;
            hasFileConsumer[link.From] = true;
            if (!CarriesPriority(link))
                continue;
            outgoing[link.From].Add(link.To);
            incoming[link.To]++;
            fileNodes[link.To] = true;
        }
        bool IsActiveMarker(int node) => graph.Nodes[node].Kind == RunQueueNode.Id &&
            (incoming[node] > 0 || outgoing[node].Count > 0);
        var orders = new (int Node, int Value)?[count];
        var active = false;
        for (var node = 0; node < count; node++)
            if (IsActiveMarker(node))
            {
                active = true;
                orders[node] = (node, ReadOrder(graph.Nodes[node], node));
            }
        if (!active)
            return null;

        // Watch arrivals, loop bodies and reachable routed prefixes can visit a
        // scalar supplier without lending its slot to an unqueued Files chain.
        var loopMembers = loops.SelectMany(loop => loop.Members).ToHashSet();
        var routed = new HashSet<int>();
        if (conditional && !watchEvent && demandOnly.Count > 0)
        {
            // Every consumer path must support a partial visit before its suppliers
            // can be split. The evaluator still checks whether each route is active.
            var remainingConsumers = new int[count];
            foreach (var link in priorityGraph.Links)
                remainingConsumers[link.From]++;
            var sources = priorityGraph.Links.ToLookup(link => link.To, link => link.From);
            var pending = new Queue<int>(demandOnly.Where(node => !producers.Contains(node)));
            while (pending.TryDequeue(out var node))
            {
                token.ThrowIfCancellationRequested();
                if (loopMembers.Contains(node) || !demandOnly.Contains(node) ||
                    !CanForwardPrefix(graph.Nodes[node], GraphPorts.Describe(graph.Nodes[node]), allowBranch: true))
                    continue;
                routed.Add(node);
                foreach (var source in sources[node])
                    if (--remainingConsumers[source] == 0)
                        pending.Enqueue(source);
            }
        }
        var separateFileOrder = incoming.Select((links, index) => links != 0 && (watchEvent || loopMembers.Contains(index) || routed.Contains(index)) &&
            CanSplitSuppliers(graph.Nodes[index], GraphPorts.Describe(graph.Nodes[index]))).ToArray();
        var joins = conditional ? ConditionalJoins(priorityGraph, incoming, token) : null;
        var ready = new Queue<int>(Enumerable.Range(0, count).Where(i => incoming[i] == 0));
        while (ready.TryDequeue(out var node))
        {
            token.ThrowIfCancellationRequested();
            foreach (var next in outgoing[node])
            {
                if (joins?.Contains(next) != true && orders[node] is { } order)
                {
                    if (orders[next] is { } other && other.Value != order.Value)
                        throw new InvalidDataException("Conflicting Queue Order values on the same file branch: " +
                            $"Run Queue (node {order.Node + 1}) has {order.Value} and Run Queue (node {other.Node + 1}) has {other.Value}. " +
                            "Use the same order or remove one of the markers.");
                    orders[next] ??= order;
                }
                if (--incoming[next] == 0)
                    ready.Enqueue(next);
            }
        }
        // Stable terminal order breaks ties. A subnet's own markers schedule its local graph.
        var filePriorities = orders.Select(order => order?.Value).ToArray();
        // A loop body is demand-evaluated even without conditional routing. Its
        // scalar terminals must inherit queue orders, independently of the outer Out.
        var demandOrdered = conditional || loops.Length > 0;
        var valueDemand = !demandOrdered || watchEvent ? null : demandOnly.Concat(loopMembers).ToHashSet();
        var priorities = demandOrdered
            ? ContinueThroughValues(priorityGraph, filePriorities, fileInputs, separateFileOrder, joins ?? [], [], valueDemand, token)
            : filePriorities;
        var templatePrefixes = BuildTemplatePrefixes();
        var roots = Roots(priorities, demandOrdered);
        if (loops.Length == 0)
            return new(roots, priorities, roots, priorities, templatePrefixes);

        // The outer evaluator opens a loop at Out, even when no Result wire leads
        // there. Include body demand in that priority without changing local order.
        // A Result consumer can open the loop. Carry the loop's priority along
        // that demand path without changing the order of disconnected components.
        if (valueDemand is not null)
        {
            var dependents = priorityGraph.Links.ToLookup(link => link.From, link => link.To);
            var loopConsumers = new HashSet<int>();
            var pendingConsumers = new Queue<int>(loops.Select(loop => loop.Out));
            while (pendingConsumers.TryDequeue(out var consumer))
            {
                token.ThrowIfCancellationRequested();
                if (!loopConsumers.Add(consumer))
                    continue;
                valueDemand.Add(consumer);
                foreach (var next in dependents[consumer])
                    pendingConsumers.Enqueue(next);
            }
        }
        var outerPriorities = ContinueThroughValues(priorityGraph, filePriorities, fileInputs, separateFileOrder, joins ?? [], loops, valueDemand, token);
        return new(roots, priorities, Roots(outerPriorities, true), outerPriorities, templatePrefixes);

        Dictionary<int, HashSet<int>> BuildTemplatePrefixes()
        {
            var prefixes = new Dictionary<int, HashSet<int>>();
            if (switchedLinks.Count == 0)
                return prefixes;

            // A possible continuation owns its supplier, but does not lend its
            // order to the other operands. Schedule a supplier-only visit instead.
            var consumers = priorityGraph.Links.Concat(switchedLinks).ToLookup(link => link.From, link => link.To);
            var pending = new Queue<(int Node, int Order)>();
            foreach (var link in switchedLinks)
                if (priorities[link.From] is { } order)
                    pending.Enqueue((link.To, order));
            while (pending.TryDequeue(out var item))
            {
                token.ThrowIfCancellationRequested();
                var (node, order) = item;
                var consumerNode = graph.Nodes[node];
                // Prefixes only follow ordinary value demand in this scope. A
                // scope-opening or routing operator must retain its normal demand.
                if (priorities[node] <= order || consumerNode.Network is not null ||
                    consumerNode.Kind is GraphPorts.Input or BranchNode.Id or ForEachOutNode.Id ||
                    GraphPorts.Describe(consumerNode).MergeInactiveSelections)
                    continue;
                if (!prefixes.TryGetValue(node, out var orders))
                    prefixes.Add(node, orders = []);
                if (orders.Add(order))
                    foreach (var consumer in consumers[node])
                        pending.Enqueue((consumer, order));
            }
            return prefixes;
        }

        int[] Roots(int?[] order, bool includeValueNodes) => Enumerable.Range(0, count)
            .Where(i => (fileNodes[i] && !hasFileConsumer[i]) || (includeValueNodes && order[i].HasValue))
            .OrderBy(i => !order[i].HasValue).ThenBy(i => order[i]).ToArray();
    }

    // Conditional evaluation starts at actual consumers, which may end in scalar outputs.
    // Carry priority along those demand paths too. A scalar fan-in may have independent
    // queues; use the earliest priority without promoting an independently scheduled
    // Files chain (including one with no marker) or treating that fan-in as a conflict.
    private static int?[] ContinueThroughValues(GraphData graph, int?[] filePriorities,
        HashSet<string>[] fileInputs, bool[] separateFileOrder, HashSet<int> joins,
        LoopScope[] loops, HashSet<int>? valueDemand, CancellationToken token)
    {
        var priorities = filePriorities.ToArray();
        var loopEdges = loops.Where(loop => loop.MayIterate)
            .SelectMany(loop => loop.Members.Where(member => member != loop.Out)
                .Select(member => (From: member, To: loop.Out, CarriesPriority: true)));
        var edges = graph.Links.Select(link => (link.From, link.To,
            CarriesPriority: (valueDemand?.Contains(link.To) != false && !separateFileOrder[link.To]) ||
                fileInputs[link.To].Contains(link.Target))).Concat(loopEdges).ToArray();
        var outgoing = edges.ToLookup(link => link.From);
        var loopEnds = loops.Select(loop => loop.Out).ToHashSet();
        var countSuppliers = (from loop in loops where loop.HasWiredCount
                              join link in graph.Links.Where(link => link.Target == ForLoopInNode.Iterations) on loop.In equals link.To
                              select (loop.Out, link.From)).ToDictionary(pair => pair.Out, pair => pair.From);
        var countFloors = countSuppliers.Count == 0 ? null : new int?[priorities.Length];
        var incoming = new int[priorities.Length];
        foreach (var link in edges)
            incoming[link.To]++;
        var ready = new Queue<int>(Enumerable.Range(0, priorities.Length).Where(index => incoming[index] == 0));
        while (ready.TryDequeue(out var node))
        {
            token.ThrowIfCancellationRequested();
            // The count must resolve before VALUE or the body can be demanded.
            // Carry its queue bound to Result consumers too: they can open the loop.
            if (countFloors is not null && countSuppliers.TryGetValue(node, out var supplier) &&
                priorities[supplier] is { } countOrder && !(countFloors[node] >= countOrder))
                countFloors[node] = countOrder;
            var floor = countFloors?[node];
            if (priorities[node] < floor)
                priorities[node] = floor;
            foreach (var (_, next, carriesPriority) in outgoing[node])
            {
                if (floor.HasValue && !(countFloors![next] >= floor))
                    countFloors[next] = floor;
                if ((carriesPriority && filePriorities[next] is null || loopEnds.Contains(next)) &&
                    !joins.Contains(next) && priorities[node] is { } priority &&
                    (priorities[next] is null || priority < priorities[next]))
                    priorities[next] = priority;
                if (--incoming[next] == 0)
                    ready.Enqueue(next);
            }
        }
        return priorities;
    }

    // At a conditional set join there is no single inherited order: either arm (or both)
    // can reach the join. To set a priority for the merged chain, put a marker after it.
    private static HashSet<int> ConditionalJoins(GraphData graph, int[] fileInputs, CancellationToken token)
    {
        var outgoing = graph.Links.ToLookup(link => link.From, link => link.To);
        var pending = new Queue<int>(Enumerable.Range(0, graph.Nodes.Length).Where(index =>
            graph.Nodes[index].Kind == GraphPorts.Input || GraphData.HasConditionalOutputs(graph.Nodes[index])));
        var visited = new HashSet<int>();
        var joins = new HashSet<int>();
        while (pending.TryDequeue(out var node))
        {
            token.ThrowIfCancellationRequested();
            if (!visited.Add(node))
                continue;
            if (fileInputs[node] == 2 && GraphPorts.Describe(graph.Nodes[node]).MergeInactiveSelections)
                joins.Add(node);
            foreach (var next in outgoing[node])
                pending.Enqueue(next);
        }
        return joins;
    }

    private static int ReadOrder(SavedNode node, int index)
    {
        var literal = node.Parameters[RunQueueNode.OrderParameter].AsSpan().Trim();
        var digits = literal.Length > 0 && literal[0] is '+' or '-' ? literal[1..] : literal;
        if (digits.Length == 0 || digits.ContainsAnyExceptInRange('0', '9') ||
            !int.TryParse(literal, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value))
            throw new InvalidDataException($"Run Queue (node {index + 1}): Queue Order must be a signed 32-bit integer.");
        return value;
    }
}
