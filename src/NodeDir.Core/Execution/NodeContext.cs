namespace NodeDir.Core;

public sealed class NodeContext(string defaultFolder, string pathBase, IReadOnlyDictionary<string, string> parameters,
    NodeResult? input, PathReservations? preview, CancellationToken cancellationToken, Predicate<string>? isCurrent = null,
    PortType variableType = PortType.String, Func<string, IReadOnlyList<string>>? listFolder = null,
    Predicate<string>? isRelatedCurrent = null)
{
    internal string WatchPlaceholders { get; init; } = WorkflowRunner.DefaultWatchPlaceholders;
    internal NodeResult? WatchSelection { get; init; }
    internal Action<string>? CheckWatchDestination { get; init; }
    public string DefaultFolder { get; } = defaultFolder;
    public string PathBase { get; } = pathBase;
    public NodeResult? Input { get; } = input;
    internal IReadOnlyDictionary<string, PortType> ValueTypes { get; init; } = new Dictionary<string, PortType>();
    internal IReadOnlyDictionary<string, ValueSeries> SeriesInputs { get; init; } = new Dictionary<string, ValueSeries>();
    internal int FileSelectionEpoch { get; init; }
    internal Func<string, string>? FileKey { get; init; }
    internal Func<string, int, bool>? IsPreviewTreeEmpty { get; init; }
    internal int CurrentEpoch { get; init; }
    internal Func<string, int, bool>? IsCurrentAtEpoch { get; init; }
    internal IReadOnlyDictionary<string, PortType> OutputTypes { get; init; } = new Dictionary<string, PortType>();
    internal IComparable ReadValue(string id) => TypedValue.Parse(Value(id), ValueTypes[id]);
    internal ValueSeries? ReadSeries(string id) => SeriesInputs.GetValueOrDefault(id);
    internal PortType SelectedType(string id) => NodeTypes.Selected(parameters, id);
    internal IReadOnlyDictionary<string, NodeResult>? ExtraInputs { get; init; }
    // A preview has a planning state. Only an explicit Run supplies no planning state.
    public PathReservations? Preview { get; } = preview;
    public CancellationToken CancellationToken { get; } = cancellationToken;
    public Predicate<string>? IsCurrent { get; } = isCurrent;
    internal bool IsRelatedCurrent(string source, string destination) =>
        (IsCurrentAtEpoch?.Invoke(destination, Input?.RelatedEpochFor(source) ?? FileSelectionEpoch)
            ?? isRelatedCurrent?.Invoke(destination)) != false;
    public PortType VariableType { get; } = variableType;
    public string Value(string id) => parameters[id];
    internal string Value(NodeParameter parameter) => parameters.GetValueOrDefault(parameter.Id, parameter.DefaultValue);

    internal IReadOnlyList<string> ReadFolder(string folder) => listFolder?.Invoke(folder) ?? GoToNode.ListFolder(folder);

    public IReadOnlyList<string> ReadFiles() => Input is null ? ReadFolder(DefaultFolder)
        : IsCurrent is null ? Input.Files : ReadFileRows().Select(row => Input.Files[row]).ToArray();

    internal int[] ReadFileRows() => Input is { } input
        ? Enumerable.Range(0, input.Files.Count).Where(row => input.IsPlaceholderAt(row) || IsCurrent?.Invoke(input.Files[row]) != false).ToArray()
        : [];

    internal NodeResult SelectionRows(IReadOnlyList<int> current, IReadOnlyList<int> output, params string?[] warnings) =>
        CreateSelection(current.Count, output.Select(row => Input!.Files[row]).ToArray(), output, warnings);

    public NodeResult Selection(IReadOnlyList<string> current, IReadOnlyList<string> output, params string?[] warnings) =>
        CreateSelection(current.Count, output, Input is not null && (Input.FileRoots is not null || Input.RowAttributes is not null || Input.FileOccurrences is not null)
            ? MatchRows(Input, current, output)
            : [], warnings);

    private int[] MatchRows(NodeResult input, IReadOnlyList<string> current, IReadOnlyList<string> output)
    {
        var rows = ReferenceEquals(input.Files, current) ? Enumerable.Range(0, current.Count).ToArray()
            : ReadFileRows();
        if (ReferenceEquals(current, output))
            return rows;
        return FileRowAttributes.Match(current, output).Select(row => row < 0 ? -1 : rows[row]).ToArray();
    }

    private NodeResult CreateSelection(int currentCount, IReadOnlyList<string> output, IReadOnlyList<int> rows, string?[] warnings)
    {
        var messages = warnings.OfType<string>();
        if (Input is not null && currentCount != Input.Files.Count)
            messages = messages.Prepend("Some selected files were already renamed by an earlier node.");
        var warning = string.Join("\n", messages);
        var result = new NodeResult(output, Warning: warning.Length == 0 ? null : warning)
        {
            PlannedFiles = Input?.PlannedFiles, RelatedFiles = Input?.RelatedFiles, RelatedFileRoots = Input?.RelatedFileRoots,
            PlannedRelatedSources = Input?.PlannedRelatedSources, RelatedEpoch = Input?.RelatedEpoch,
            RelatedSourceEpochs = Input?.RelatedSourceEpochs, CopyWitnesses = Input?.CopyWitnesses, Attributes = Input?.Attributes,
            RowAttributes = Input?.RowAttributes?.Select(rows), FileRoots = Input?.SelectFileRoots(rows),
            Placeholders = Input?.SelectPlaceholders(rows), FileOccurrences = Input?.SelectFileOccurrences(rows)
        };
        return Input is null && output.Count > 0 ? result.WithFileRoot(Path.GetFullPath(DefaultFolder)) : result;
    }
}
