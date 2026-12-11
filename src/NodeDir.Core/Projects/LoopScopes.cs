namespace NodeDir.Core;

// Invisible pairing is persisted; membership follows wires from In and Metadata until Out.
// Incoming dependencies are not members, even if placed between the loop cards.
internal sealed record LoopScope(int In, int Out, int Metadata, HashSet<int> Members, int? RepeatCount, bool HasWiredCount)
{
    public string InputId => RepeatCount.HasValue ? ForLoopInNode.Value : ForEachInNode.Items;
    public bool MayIterate => HasWiredCount || RepeatCount != 0;
}

internal static class LoopScopes
{
    public static bool IsBoundary(string kind) => kind is ForEachInNode.Id or ForEachOutNode.Id or ForEachMetadataNode.Id
        or ForLoopInNode.Id or ForLoopOutNode.Id or ForLoopMetadataNode.Id;

    public static LoopScope[] Analyze(GraphData graph, bool validateIterations = true)
    {
        var pairs = graph.Nodes.Select((node, index) => (node, index)).Where(entry => entry.node.LoopId.HasValue)
            .GroupBy(entry => entry.node.LoopId).ToArray();
        if (pairs.Length == 0)
            return [];

        var outgoing = graph.Links.ToLookup(link => link.From, link => link.To);
        var wiredCounts = graph.Links.Where(link => link.Target == ForLoopInNode.Iterations).Select(link => link.To).ToHashSet();
        var owners = new Dictionary<int, int>();
        var scopes = new List<LoopScope>();
        foreach (var pair in pairs)
        {
            var cards = pair.ToLookup(entry => entry.node.Kind, entry => entry.index);
            var counted = cards.Contains(ForLoopInNode.Id);
            var startCards = cards[counted ? ForLoopInNode.Id : ForEachInNode.Id].ToArray();
            var endCards = cards[counted ? ForLoopOutNode.Id : ForEachOutNode.Id].ToArray();
            var metaCards = cards[counted ? ForLoopMetadataNode.Id : ForEachMetadataNode.Id].ToArray();
            if (pair.Key == Guid.Empty || pair.Count() != 3 || startCards.Length != 1 || endCards.Length != 1 || metaCards.Length != 1)
                throw new InvalidDataException("Each loop must have one linked In, Out and Metadata card of the same loop kind.");
            var start = startCards[0];
            var end = endCards[0];
            var metadata = metaCards[0];
            if (!counted && ForEachInNode.SelectionType(graph.Nodes[start].Parameters) != ForEachInNode.SelectionType(graph.Nodes[end].Parameters))
                throw new InvalidDataException("Loop In and Out must have the same item type.");
            int? repeatCount = null;
            if (counted)
            {
                if (!ForLoopInNode.TryCount(graph.Nodes[start], out var count) && validateIterations)
                    throw new InvalidDataException($"For Loop In: {ForLoopInNode.InvalidCount}");
                repeatCount = count;
            }

            var members = new HashSet<int> { end };
            var pending = new Stack<int>([start, metadata]);
            while (pending.TryPop(out var index))
            {
                if (!members.Add(index))
                    continue;
                var node = graph.Nodes[index];
                if ((node.LoopId.HasValue && index != start && index != metadata) || node.Network?.HasLoops == true)
                    throw new InvalidDataException("Nested or overlapping loops are not supported. Connect blocks through their Out cards.");
                if (node.Kind == GraphPorts.Output)
                    throw new InvalidDataException("Return through the loop's Out before connecting to a subnet Output.");
                foreach (var target in outgoing[index])
                    pending.Push(target);
            }
            foreach (var index in members)
                if (!owners.TryAdd(index, end))
                    throw new InvalidDataException("Overlapping loops are not supported.");
            scopes.Add(new(start, end, metadata, members, repeatCount, counted && wiredCounts.Contains(start)));
        }

        // Collapsing each scope to its Out must still leave a DAG. This catches an Out
        // feeding its own body indirectly, or a body feeding its In's collection.
        int Owner(int index) => owners.GetValueOrDefault(index, index);
        var edges = new List<(int From, int To)>();
        foreach (var link in graph.Links)
        {
            var from = Owner(link.From);
            var to = Owner(link.To);
            if (from != to)
                edges.Add((from, to));
            else if (owners.ContainsKey(link.To) && (link.From == from || graph.Nodes[link.To].Kind is ForEachInNode.Id or ForLoopInNode.Id))
                throw CyclicScope();
        }
        var downstream = edges.ToLookup(edge => edge.From, edge => edge.To);
        var incoming = new int[graph.Nodes.Length];
        foreach (var edge in edges)
            incoming[edge.To]++;
        var queue = new Queue<int>(Enumerable.Range(0, incoming.Length).Where(index => incoming[index] == 0));
        while (queue.TryDequeue(out var index))
            foreach (var target in downstream[index])
                if (--incoming[target] == 0)
                    queue.Enqueue(target);
        if (incoming.Any(count => count != 0))
            throw CyclicScope();
        return scopes.ToArray();
    }

    private static InvalidDataException CyclicScope() => new("A loop cannot use its own output to compute its input or body.");
}
