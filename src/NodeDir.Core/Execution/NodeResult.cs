namespace NodeDir.Core;

public sealed class PreviewDeferredException(string message, Exception? cause = null) : IOException(message, cause);

public sealed record IterationFailure(int Index, string Name, NodeResult OriginalItem, string Reason);
public sealed record LoopIteration(int Index, string Name, NodeResult OriginalItem, NodeResult? Output,
    IterationFailure? Failure, IReadOnlyDictionary<int, NodeResult> Nodes);

public enum NoticeSeverity { Message, Warning, Error }

public sealed record WorkflowNotice(NoticeSeverity Severity, string Message)
{
    public string Prefix => Severity switch
    {
        NoticeSeverity.Warning => "WARNING:",
        NoticeSeverity.Error => "ERROR:",
        _ => ""
    };
    public string DisplayText => Prefix is { Length: > 0 } prefix ? $"{prefix} {Message}" : Message;
}

public sealed record NodeDiagnostic(string Path, string Reason, bool Skipped);
public sealed record NodeEffect(string Action, string Verb, int Succeeded, IReadOnlyList<NodeDiagnostic> Diagnostics);
public sealed record ValueRow(string SourcePath, IComparable? Value)
{
    public string DisplayValue => Value is null ? "Missing" : TypedValue.Format(Value);
}
public sealed record ValueSeries(string Name, IReadOnlyList<ValueRow> Rows)
{
    // Every row comes from the same file selection, including after a positional zip.
    internal int SourceEpoch { get; init; }
}

public sealed record FileGroup(string Name, NodeResult Selection)
{
    internal static StringComparer NameComparer { get; } = StringComparer.OrdinalIgnoreCase;
    internal int Epoch { get; init; }
}

public sealed record NodeResult(IReadOnlyList<string> Files, string? Error = null, string? Warning = null, string? Scalar = null)
{
    // For a multi-output node this is the status of the primary output, not all ports.
    public bool IsInactive { get; init; }
    public WorkflowNotice? Notice { get; init; }
    internal NodeResult WithoutNotice() => Notice is null ? this : this with { Notice = null };
    internal static NodeResult Inactive { get; } = new([]) { IsInactive = true };

    internal NodeResult AsSelection() => this with
    {
        Effect = null, InvalidatedPaths = [], PlannedRemovals = [], PlannedRemovalAttributes = [], Children = null,
        Ports = new Dictionary<string, NodeResult>(), Iterations = [], IsIterationInspection = false
            };
    public IReadOnlyList<IterationFailure> IterationFailures { get; init; } = [];
    public IReadOnlyList<LoopIteration> Iterations { get; init; } = [];
    public bool IsIterationInspection { get; internal init; }
    public IReadOnlyList<FileGroup> Groups { get; init; } = [];
    internal int? SelectionEpoch { get; init; }
    public ValueSeries? Series { get; init; }
    public bool PreviewDeferred { get; init; }
    public IReadOnlySet<string>? PlannedFiles { get; init; }
    public IReadOnlyList<string> PlannedRemovals { get; init; } = [];
    internal IReadOnlyList<IReadOnlyList<KeyValuePair<string, string>>> PlannedRemovalAttributes { get; init; } = [];
    public NodeEffect? Effect { get; init; }
    public IReadOnlyList<string> InvalidatedPaths { get; init; } = [];
    public IReadOnlyDictionary<string, NodeResult> Ports { get; init; } = new Dictionary<string, NodeResult>();
    public IReadOnlyDictionary<int, NodeResult>? Children { get; init; }
    internal IReadOnlyDictionary<string, string>? RelatedFiles { get; init; }
    internal IReadOnlyDictionary<string, string>? RelatedFileRoots { get; init; }
    internal IReadOnlyDictionary<string, FileIdentity.CopyWitness>? CopyWitnesses { get; init; }
    internal IReadOnlySet<string>? PlannedRelatedSources { get; init; }
    internal int? RelatedEpoch { get; init; }
    // Different source files may have reused the same destination at different epochs.
    internal IReadOnlyDictionary<string, int>? RelatedSourceEpochs { get; init; }
    internal IReadOnlyDictionary<string, IReadOnlyDictionary<string, IComparable>>? Attributes { get; init; }
    internal FileRowAttributes? RowAttributes { get; init; }
    // One entry per file occurrence: the same file may arrive from more than one root.
    internal IReadOnlyList<string?>? FileRoots { get; init; }

    internal NodeResult WithFileRoot(string root) => this with { FileRoots = Enumerable.Repeat(root, Files.Count).ToArray() };
    internal string? FileRootAt(int row) => row < 0 ? null : FileRoots?[row];
    internal string?[]? SelectFileRoots(IReadOnlyList<int> rows) => FileRoots is null ? null : rows.Select(FileRootAt).ToArray();

    internal int? RelatedEpochFor(string source) => RelatedSourceEpochs?.TryGetValue(source, out var epoch) == true
        ? epoch : RelatedEpoch;

    internal bool HasAttribute(string name) => RowAttributes?.ContainsKey(name) == true || Attributes?.ContainsKey(name) == true;

    internal IComparable? AttributeAt(string name, int row) => RowAttributes?.Get(name, row)
        ?? Attributes?.GetValueOrDefault(name)?.GetValueOrDefault(Files[row]);

    public IEnumerable<KeyValuePair<string, string>> AttributesAt(int row) => FormatAttributes(Files[row], row);

    internal NodeResult SelectRows(IReadOnlyList<int> rows) => this with
    {
        Files = rows.Select(row => Files[row]).ToArray(), RowAttributes = RowAttributes?.Select(rows), FileRoots = SelectFileRoots(rows)
    };

    public IEnumerable<KeyValuePair<string, string>> AttributesFor(string path, int? plannedRemovalIndex = null)
    {
        if (plannedRemovalIndex is { } index && index >= 0 && index < PlannedRemovalAttributes.Count)
        {
            foreach (var attribute in PlannedRemovalAttributes[index])
                yield return attribute;
            yield break;
        }
        foreach (var attribute in FormatAttributes(path, null))
            yield return attribute;
    }

    private IEnumerable<KeyValuePair<string, string>> FormatAttributes(string path, int? row)
    {
        if (Attributes is not null)
            foreach (var (name, values) in Attributes)
                if (values.TryGetValue(path, out var value))
                    yield return new(name, TypedValue.Format(row is { } index ? RowAttributes?.Get(name, index) ?? value : value));
        if (row is { } occurrence && RowAttributes is not null)
            foreach (var (name, values) in RowAttributes)
                if (Attributes?.GetValueOrDefault(name)?.ContainsKey(path) != true && values.TryGetValue(occurrence, out var value))
                    yield return new(name, TypedValue.Format(value));
    }

    public IEnumerable<NodeResult> DescendantsAndSelf()
    {
        if (IsIterationInspection)
            yield break;
        yield return this;
        foreach (var iteration in Iterations)
            foreach (var node in iteration.Nodes.Values)
                foreach (var result in node.DescendantsAndSelf())
                    yield return result;
        if (Children is not null)
            foreach (var child in Children.Values)
                foreach (var result in child.DescendantsAndSelf())
                    yield return result;
    }
}
