namespace NodeDir.Core;

internal sealed partial class WorkflowEvaluation
{
    // One generation per editor graph. Readers never see a partially evaluated snapshot.
    internal sealed class ScalarPreviewCache
    {
        internal sealed record Entry(SavedNode Node, Dictionary<string, NodeResult>? Inputs, NodeResult Result);
        internal Entry?[] Entries = [];
    }

    private sealed class ScalarPass(ScalarPreviewCache cache, int count)
    {
        private readonly ScalarPreviewCache.Entry?[] _previous = Volatile.Read(ref cache.Entries);
        private readonly ScalarPreviewCache.Entry?[] _current = new ScalarPreviewCache.Entry?[count];

        internal void Publish() => Interlocked.CompareExchange(ref cache.Entries, _current, _previous);

        internal bool Eligible(Plan plan, Frame frame, SavedNode node)
        {
            // No file reads, dynamic expressions, series or inherited branch state.
            if (node.Kind is not ("variable" or "add" or "subtract" or "multiply" or "divide" or "modulo"
                or "min" or "max" or "abs" or "floor" or "and" or "or" or "not"))
                return false;
            foreach (var value in node.Parameters.Values)
                if (value.Contains("$(", StringComparison.Ordinal) || value.Contains('{'))
                    return false;
            foreach (var port in frame.Inputs.Keys)
                if (_current[plan.Links[(frame.Node, port)].From] is null)
                    return false;
            return true;
        }

        internal NodeResult? Reuse(Frame frame, SavedNode node)
        {
            if (frame.Node >= _previous.Length || _previous[frame.Node] is not { } old ||
                old.Node.Kind != node.Kind || old.Node.VariableType != node.VariableType ||
                old.Node.Parameters.Count != node.Parameters.Count || (old.Inputs?.Count ?? 0) != frame.Inputs.Count)
                return null;
            foreach (var (key, value) in node.Parameters)
                if (old.Node.Parameters.GetValueOrDefault(key) != value)
                    return null;
            foreach (var (port, input) in frame.Inputs)
                if (!ReferenceEquals(old.Inputs!.GetValueOrDefault(port), input.Result))
                    return null;
            _current[frame.Node] = old;
            return old.Result;
        }

        internal void Remember(Frame frame, SavedNode node, NodeResult result)
        {
            if (result is { Scalar: not null, Error: null, Warning: null, Series: null, PreviewDeferred: false })
                _current[frame.Node] = new(node, frame.Inputs.Count == 0 ? null :
                    frame.Inputs.ToDictionary(pair => pair.Key, pair => pair.Value.Result), result);
        }
    }
}
