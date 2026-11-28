namespace NodeDir.Core;

public sealed class PreviewDeferredException(string message, Exception? cause = null) : IOException(message, cause);

public sealed record NodeDiagnostic(string Path, string Reason, bool Skipped);
public sealed record NodeEffect(string Action, string Verb, int Succeeded, IReadOnlyList<NodeDiagnostic> Diagnostics);

public sealed record NodeResult(IReadOnlyList<string> Files, string? Error = null, string? Warning = null, string? Scalar = null)
{
    public bool PreviewDeferred { get; init; }
    public IReadOnlySet<string>? PlannedFiles { get; init; }
    public IReadOnlyList<string> PlannedRemovals { get; init; } = [];
    public NodeEffect? Effect { get; init; }
    public IReadOnlyList<string> InvalidatedPaths { get; init; } = [];
    public IReadOnlyDictionary<string, NodeResult> Ports { get; init; } = new Dictionary<string, NodeResult>();
    public IReadOnlyDictionary<int, NodeResult>? Children { get; init; }
    internal IReadOnlyDictionary<string, string>? RelatedFiles { get; init; }
    internal IReadOnlyDictionary<string, FileIdentity.CopyWitness>? CopyWitnesses { get; init; }
    internal IReadOnlySet<string>? PlannedRelatedFiles { get; init; }
    internal int? RelatedEpoch { get; init; }
    internal IReadOnlyDictionary<string, int>? RelatedEpochs { get; init; }
    internal IReadOnlyDictionary<string, IReadOnlyDictionary<string, IComparable>>? Attributes { get; init; }

    public IEnumerable<NodeResult> DescendantsAndSelf()
    {
        yield return this;
        if (Children is not null)
            foreach (var child in Children.Values)
                foreach (var result in child.DescendantsAndSelf())
                    yield return result;
    }
}
