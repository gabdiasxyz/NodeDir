using System.Globalization;

namespace NodeDir.Core;

internal static class RunQueueSchedule
{
    public static int[]? Plan(GraphData graph, IReadOnlyDictionary<(int, string), int> inputs, CancellationToken token)
    {
        if (!graph.Nodes.Any(node => node.Kind == RunQueueNode.Id))
            return null;

        var count = graph.Nodes.Length;
        var isSource = new bool[count];
        var predecessors = new int[count];
        Array.Fill(predecessors, -1);
        foreach (var ((target, port), source) in inputs)
        {
            token.ThrowIfCancellationRequested();
            if (port != NodeDefinition.FilesPort)
                continue;
            predecessors[target] = source;
            isSource[source] = true;
        }
        bool IsActiveMarker(int node) => graph.Nodes[node].Kind == RunQueueNode.Id &&
            (predecessors[node] >= 0 || isSource[node]);
        if (!Enumerable.Range(0, count).Any(IsActiveMarker))
            return null;

        var orders = new (int Node, int Value)?[count];
        var seen = new bool[count];
        var resolved = new bool[count];
        var pending = new Stack<int>();
        var terminals = new List<int>();
        for (var node = 0; node < count; node++)
        {
            token.ThrowIfCancellationRequested();
            if (NodeRegistry.Get(graph.Nodes[node].Kind).OutputType != PortType.Files)
                continue;
            if (!isSource[node])
                terminals.Add(node);

            // Each file node has at most one file predecessor. Resolve each prefix once,
            // then inherit its priority on each outgoing path without enumerating the paths.
            var current = node;
            while (current >= 0 && !resolved[current])
            {
                token.ThrowIfCancellationRequested();
                if (seen[current])
                    throw new InvalidDataException("The project contains a connection cycle.");
                seen[current] = true;
                pending.Push(current);
                current = predecessors[current];
            }
            var order = current >= 0 ? orders[current] : null;
            while (pending.TryPop(out current))
            {
                token.ThrowIfCancellationRequested();
                if (IsActiveMarker(current))
                {
                    var value = ReadOrder(graph.Nodes[current], current);
                    if (order is { } previous && previous.Value != value)
                        throw new InvalidDataException($"Conflicting Queue Order values on the same file branch: " +
                            $"Run Queue (node {previous.Node + 1}) has {previous.Value} and Run Queue (node {current + 1}) has {value}. " +
                            "Use the same order or remove one of the markers.");
                    order ??= (current, value);
                }
                orders[current] = order;
                resolved[current] = true;
            }
        }

        // OrderBy is stable: equal priorities and unmarked branches keep saved terminal order.
        return terminals.OrderBy(node => !orders[node].HasValue).ThenBy(node => orders[node]?.Value).ToArray();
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
