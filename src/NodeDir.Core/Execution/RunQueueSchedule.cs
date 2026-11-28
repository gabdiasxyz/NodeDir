using System.Globalization;

namespace NodeDir.Core;

internal static class RunQueueSchedule
{
    public static int[]? Plan(GraphData graph, CancellationToken token)
    {
        if (!graph.Nodes.Any(node => node.Kind == RunQueueNode.Id))
            return null;

        var count = graph.Nodes.Length;
        var outgoing = graph.Nodes.Select(_ => new List<int>()).ToArray();
        var incoming = new int[count];
        var fileNodes = graph.Nodes.Select(node => GraphPorts.Outputs(node).Any(port => port.Type == PortType.Files)).ToArray();
        var fileInputs = graph.Nodes.Select(node => GraphPorts.Inputs(node).Where(port => port.Type == PortType.Files)
            .Select(port => port.Id).ToHashSet()).ToArray();
        foreach (var link in graph.Links)
        {
            token.ThrowIfCancellationRequested();
            if (!fileInputs[link.To].Contains(link.Target))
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

        var ready = new Queue<int>(Enumerable.Range(0, count).Where(i => incoming[i] == 0));
        while (ready.TryDequeue(out var node))
        {
            token.ThrowIfCancellationRequested();
            foreach (var next in outgoing[node])
            {
                if (orders[node] is { } order)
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
        return Enumerable.Range(0, count).Where(i => fileNodes[i] && outgoing[i].Count == 0)
            .OrderBy(i => !orders[i].HasValue).ThenBy(i => orders[i]?.Value).ToArray();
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
