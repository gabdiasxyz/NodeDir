namespace NodeDir.Desktop;

internal sealed class PreviewRunner
{
    // One blocked filesystem call must not stop the next preview; cap outstanding calls.
    private readonly SemaphoreSlim _workers = new(2);

    internal sealed record Output(IReadOnlyDictionary<NodeCard, NodeResult> Results, NodeCard? Selected,
        IReadOnlyList<PreviewRow>? Rows)
    {
        public IReadOnlyList<PreviewRow>? RowsFor(NodeCard node) => node == Selected ? Rows : null;
    }

    internal Task<Output> EvaluateAsync(Func<IReadOnlyDictionary<NodeCard, NodeResult>> evaluate,
        NodeCard? selected, CancellationToken cancellationToken)
    {
        // Read live port metadata on the dispatcher only. Complex outputs use the normal pane projection.
        var simple = selected is { LoopId: null, Outputs: [{ Type: PortType.Files }] } &&
            selected.Definition.Id is not (CompareFoldersNode.Id or JoinByAttributeNode.Id or "split");
        return RunAsync(token =>
        {
            var results = evaluate();
            token.ThrowIfCancellationRequested();
            var rows = simple && results.TryGetValue(selected!, out var result) &&
                result is { Error: null, Scalar: null, Series: null, Ports.Count: 0 }
                ? PreviewTree.Format(result) : null;
            return new Output(results, selected, rows);
        }, cancellationToken);
    }

    public async Task<T> RunAsync<T>(Func<CancellationToken, T> evaluate, CancellationToken cancellationToken)
    {
        await _workers.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var result = await Task.Run(() => evaluate(cancellationToken), cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
        finally
        {
            _workers.Release();
        }
    }
}