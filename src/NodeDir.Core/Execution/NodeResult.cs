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
    public bool IsPlaceholder { get; init; }
    internal object? PlaceholderOccurrence { get; init; }
    internal object? FileOccurrence { get; init; }
    internal int? FileEpoch { get; init; }
    public bool IsPlaceholderVisible { get; init; } = true;
    public string DisplayValue => Value is null ? "Missing" : TypedValue.Format(Value);
}
public sealed record ValueSeries(string Name, IReadOnlyList<ValueRow> Rows)
{
    // Every row comes from the same file selection, including after a positional zip.
    internal int SourceEpoch { get; init; }
    internal Func<int, ExpressionRow?>? ExpressionRows { get; init; }
}

public sealed record FileGroup(string Name, NodeResult Selection)
{
    internal static StringComparer NameComparer { get; } = StringComparer.OrdinalIgnoreCase;
    internal int Epoch { get; init; }

    internal int[] SelectMemberRows(Func<string, int, bool>? isVisible, CancellationToken cancellationToken = default) =>
        Enumerable.Range(0, Selection.Files.Count).Where(row =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Selection.IsPlaceholderAt(row) ||
                isVisible?.Invoke(Selection.Files[row], Selection.FileEpochAt(row, Epoch)) != false;
        }).ToArray();
}

public sealed record NodeResult(IReadOnlyList<string> Files, string? Error = null, string? Warning = null, string? Scalar = null)
{
    // For a multi-output node this is the status of the primary output, not all ports.
    public bool IsInactive { get; init; }
    public WorkflowNotice? Notice { get; init; }
    public string? ScalarName { get; init; }
    internal NodeResult WithoutNotice() => Notice is null ? this : this with { Notice = null };
    internal static NodeResult Inactive { get; } = new([]) { IsInactive = true };

    internal NodeResult AsSelection() => this with
    {
        Effect = null, ToolExecution = null, PreviewEffects = null, PreviewDisplayRows = null, InvalidatedPaths = [], PlannedRemovals = [], PreviewRemovalOccurrences = null, PlannedRemovalAttributes = [], PlaceholderRemovals = null, Children = null,
        Ports = new Dictionary<string, NodeResult>(), Iterations = [], IsIterationInspection = false, IsPreviewInspection = false
            };
    public IReadOnlyList<IterationFailure> IterationFailures { get; init; } = [];
    public IReadOnlyList<LoopIteration> Iterations { get; init; } = [];
    public bool IsIterationInspection { get; internal init; }
    internal bool IsPreviewInspection { get; init; }
    internal bool IsInspection => IsIterationInspection || IsPreviewInspection;
    public IReadOnlyList<FileGroup> Groups { get; init; } = [];
    // The completed Run's named report is a view, not the selection supplied to consumers.
    internal IReadOnlyList<string>? NamedReportFiles { get; init; }
    internal IReadOnlyList<FileGroup>? NamedReportGroups { get; init; }
    // Group projections can retain live rows after dropping stale ones; a manifest must not certify that subset.
    internal bool HasDroppedStaleGroupMembers { get; init; }
    internal int? SelectionEpoch { get; init; }
    // Retained rows can belong to an older snapshot than successful in-place writes.
    internal IReadOnlyList<int>? FileEpochs { get; init; }
    internal int FileEpochAt(int row, int fallback) => FileEpochs?[row] ?? fallback;
    internal int[]? SelectFileEpochs(IReadOnlyList<int> rows) => FileEpochs is null ? null : rows.Select(row => FileEpochs[row]).ToArray();
    public ValueSeries? Series { get; init; }
    public bool PreviewDeferred { get; init; }
    // Null means the deferred writer's scope could not be bounded.
    internal IReadOnlyList<string>? DeferredMutationPaths { get; init; }
    // The local inspection can be displayed and transformed, but is not a Run prediction.
    internal bool HasLocalPreviewValues { get; init; }

    internal NodeResult AsLocalPreview() => this with
    {
        HasLocalPreviewValues = true,
        Ports = Ports.ToDictionary(pair => pair.Key, pair => pair.Value.AsLocalPreview())
    };
    public IReadOnlySet<string>? PlannedFiles { get; init; }
    public IReadOnlyList<string> PlannedRemovals { get; init; } = [];
    internal IReadOnlyList<IReadOnlyList<KeyValuePair<string, string>>> PlannedRemovalAttributes { get; init; } = [];
    internal IReadOnlyList<PreviewFileOccurrence?>? PreviewOccurrences { get; init; }
    internal IReadOnlyList<PreviewFileOccurrence?>? PreviewRemovalOccurrences { get; init; }
    internal IReadOnlyList<PreviewFileEffect>? PreviewEffects { get; init; }
    // Local display rows can include failed inputs that are not on the Files output.
    internal IReadOnlyList<PreviewFileRow>? PreviewDisplayRows { get; init; }
    internal PreviewFileOccurrence? PreviewOccurrenceAt(int row) => row < 0 ? null : PreviewOccurrences?[row];
    internal PreviewFileOccurrence?[]? SelectPreviewOccurrences(IReadOnlyList<int> rows) =>
        PreviewOccurrences is null ? null : rows.Select(PreviewOccurrenceAt).ToArray();
    public PreviewFileEffect PreviewEffectAt(int row) => PreviewEffects?[row] ?? PreviewFileEffect.None;

    internal NodeResult WithoutPreviewEffects() => PreviewEffects is null && PreviewDisplayRows is null && PlannedRemovals.Count == 0 ? this : this with
    {
        PreviewEffects = null, PreviewDisplayRows = null, PlannedRemovals = [], PreviewRemovalOccurrences = null, PlannedRemovalAttributes = [], PlaceholderRemovals = null,
        Groups = Groups.Select(group => group with { Selection = group.Selection.WithoutPreviewEffects() }).ToArray()
    };

    public NodeEffect? Effect { get; init; }
    internal RunToolExecution? ToolExecution { get; init; }
    public IReadOnlyList<string> InvalidatedPaths { get; init; } = [];
    public IReadOnlyDictionary<string, NodeResult> Ports { get; init; } = new Dictionary<string, NodeResult>();
    public IReadOnlyDictionary<int, NodeResult>? Children { get; init; }
    internal IReadOnlyDictionary<string, string>? RelatedFiles { get; init; }
    internal IReadOnlyDictionary<string, string>? RelatedFileRoots { get; init; }
    internal IReadOnlyDictionary<string, PreviewFileOccurrence>? RelatedPreviewOccurrences { get; init; }
    internal IReadOnlyDictionary<string, FileIdentity.CopyWitness>? CopyWitnesses { get; init; }
    internal IReadOnlySet<string>? PlannedRelatedSources { get; init; }
    internal int? RelatedEpoch { get; init; }
    // Different source files may have reused the same destination at different epochs.
    internal IReadOnlyDictionary<string, int>? RelatedSourceEpochs { get; init; }
    internal IReadOnlyDictionary<string, IReadOnlyDictionary<string, IComparable>>? Attributes { get; init; }
    internal FileRowAttributes? RowAttributes { get; init; }
    // One entry per file occurrence: the same file may arrive from more than one root.
    internal IReadOnlyList<string?>? FileRoots { get; init; }
    // An occurrence can be virtual even when its displayed path also occurs on disk.
    internal IReadOnlyList<PlaceholderFile?>? Placeholders { get; init; }
    public bool IsPlaceholderAt(int row) => row >= 0 && Placeholders?[row] is not null;
    internal PlaceholderFile? PlaceholderAt(int row) => row < 0 ? null : Placeholders?[row];
    internal PlaceholderFile?[]? SelectPlaceholders(IReadOnlyList<int> rows) => Placeholders is null ? null : rows.Select(PlaceholderAt).ToArray();
    internal IReadOnlyList<PlaceholderFile?>? PlaceholderRemovals { get; init; }
    public bool IsPlaceholderRemovalAt(int row) => PlaceholderRemovals?[row] is not null;
    public bool IsFileVisibleAt(int row) => PlaceholderAt(row)?.Visible != false;
    public bool IsRemovalVisibleAt(int row) => PlaceholderRemovals?[row]?.Visible != false;
    public bool IsFilePlannedAt(int row) => PlaceholderAt(row)?.Planned ?? (PlannedFiles?.Contains(Files[row]) == true);

    internal NodeResult WithFileRoot(string root) => this with { FileRoots = Enumerable.Repeat(root, Files.Count).ToArray() };
    // Duplicate real paths need a stable per-row identity after projections (e.g. Sort or Select Range).
    internal IReadOnlyList<object?>? FileOccurrences { get; init; }
    internal object? FileOccurrenceAt(int row) => row < 0 ? null : FileOccurrences?[row];
    internal object?[]? SelectFileOccurrences(IReadOnlyList<int> rows) =>
        FileOccurrences is null ? null : rows.Select(FileOccurrenceAt).ToArray();

    internal string? FileRootAt(int row) => row < 0 ? null : FileRoots?[row];
    internal string?[]? SelectFileRoots(IReadOnlyList<int> rows) => FileRoots is null ? null : rows.Select(FileRootAt).ToArray();

    internal int? RelatedEpochFor(string source) => RelatedSourceEpochs?.TryGetValue(source, out var epoch) == true
        ? epoch : RelatedEpoch;

    internal bool HasAttribute(string name) => RowAttributes?.ContainsKey(name) == true || Attributes?.ContainsKey(name) == true;

    internal bool HasRealAttribute(string name) => RowAttributes?.ContainsRealKey(name) == true || Attributes?.ContainsKey(name) == true;

    internal IComparable? AttributeAt(string name, int row) => RowAttributes?.Get(name, row)
        ?? Attributes?.GetValueOrDefault(name)?.GetValueOrDefault(Files[row]);

    public IEnumerable<KeyValuePair<string, string>> AttributesAt(int row) => FormatAttributes(Files[row], row);

    internal NodeResult SelectRows(IReadOnlyList<int> rows) => this with
    {
        Files = rows.Select(row => Files[row]).ToArray(), RowAttributes = RowAttributes?.Select(rows), FileRoots = SelectFileRoots(rows),
        Placeholders = SelectPlaceholders(rows), FileOccurrences = SelectFileOccurrences(rows), FileEpochs = SelectFileEpochs(rows),
        PreviewOccurrences = SelectPreviewOccurrences(rows), PreviewEffects = null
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
        if (IsInspection)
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
