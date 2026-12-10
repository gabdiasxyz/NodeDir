using System.Globalization;

namespace NodeDir.Core;

internal static class RunQueueSchedule
{
    internal sealed record Schedule(int[] Roots, int?[] Priorities, int[] OuterRoots, int?[] OuterPriorities);

    public static Schedule? Plan(GraphData graph, CancellationToken token, bool conditional, LoopScope[] loops)
    {
        if (!graph.Nodes.Any(node => node.Kind == RunQueueNode.Id))
            return null;

        // Keep the original links for terminal ownership. An Input whose fallback
        // cannot be selected must not inherit priority from that fallback's suppliers.
        var targets = graph.Links.Select(link => (link.To, link.Target)).ToHashSet();
        bool CarriesPriority(SavedLink link)
        {
            var target = graph.Nodes[link.To];
            return target.Kind != GraphPorts.Input || (target.CliInput is null &&
                (link.Target != InputNode.DefaultValue || target.Parameters.GetValueOrDefault(InputNode.SetDefault) == "true" ||
                    targets.Contains((link.To, InputNode.SetDefault))));
        }
        var priorityGraph = graph with { Links = graph.Links.Where(CarriesPriority).ToArray() };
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
        var priorities = demandOrdered ? ContinueThroughValues(priorityGraph, filePriorities, joins ?? [], [], token) : filePriorities;
        var roots = Roots(priorities, demandOrdered);
        if (loops.Length == 0)
            return new(roots, priorities, roots, priorities);

        // The outer evaluator opens a loop at Out, even when no Result wire leads
        // there. Include body demand in that priority without changing local order.
        var outerPriorities = ContinueThroughValues(priorityGraph, filePriorities, joins ?? [], loops, token);
        return new(roots, priorities, Roots(outerPriorities, true), outerPriorities);

        int[] Roots(int?[] order, bool includeValueNodes) => Enumerable.Range(0, count)
            .Where(i => (fileNodes[i] && !hasFileConsumer[i]) || (includeValueNodes && order[i].HasValue))
            .OrderBy(i => !order[i].HasValue).ThenBy(i => order[i]).ToArray();
    }

    // Conditional evaluation starts at actual consumers, which may end in scalar outputs.
    // Carry priority along those demand paths too. A scalar fan-in may have independent
    // queues; use the earliest priority, without overriding an explicit file-chain order
    // or treating that fan-in as a file-branch conflict.
    private static int?[] ContinueThroughValues(GraphData graph, int?[] filePriorities, HashSet<int> joins,
        LoopScope[] loops, CancellationToken token)
    {
        var priorities = filePriorities.ToArray();
        var loopEdges = loops.Where(loop => loop.RepeatCount != 0)
            .SelectMany(loop => loop.Members.Where(member => member != loop.Out).Select(member => (From: member, To: loop.Out)));
        var edges = graph.Links.Select(link => (link.From, link.To)).Concat(loopEdges).ToArray();
        var outgoing = edges.ToLookup(link => link.From, link => link.To);
        var loopEnds = loops.Select(loop => loop.Out).ToHashSet();
        var incoming = new int[priorities.Length];
        foreach (var link in edges)
            incoming[link.To]++;
        var ready = new Queue<int>(Enumerable.Range(0, priorities.Length).Where(index => incoming[index] == 0));
        while (ready.TryDequeue(out var node))
        {
            token.ThrowIfCancellationRequested();
            foreach (var next in outgoing[node])
            {
                if ((filePriorities[next] is null || loopEnds.Contains(next)) && !joins.Contains(next) && priorities[node] is { } priority &&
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
