namespace NodeDir.Core;

public sealed class NodeContext(string defaultFolder, string pathBase, IReadOnlyDictionary<string, string> parameters,
    NodeResult? input, PathReservations? preview, CancellationToken cancellationToken, Predicate<string>? isCurrent = null,
    PortType variableType = PortType.String, Func<string, IReadOnlyList<string>>? listFolder = null,
    Predicate<string>? isRelatedCurrent = null)
{
    internal string WatchPlaceholders { get; init; } = WorkflowRunner.DefaultWatchPlaceholders;
    internal NodeResult? WatchSelection { get; init; }
    internal (string Folder, string Key)? WatchPreviewFolder { get; init; }
    internal DebugFileJournal? Journal { get; init; }
    internal OpenWithAuthorization? OpenWith { get; init; }
    internal RunToolAuthorization? RunTool { get; init; }
    internal RunToolExecution? ToolExecution { get; init; }
    internal Action<string>? CheckWatchDestination { get; init; }
    internal Func<string, string, bool>? PublishStagedFile { get; init; }
    public string DefaultFolder { get; } = defaultFolder;
    public string PathBase { get; } = pathBase;
    public NodeResult? Input { get; } = input;
    internal IReadOnlyDictionary<string, PortType> ValueTypes { get; init; } = new Dictionary<string, PortType>();
    internal IReadOnlyDictionary<string, ValueSeries> SeriesInputs { get; init; } = new Dictionary<string, ValueSeries>();
    internal IReadOnlyDictionary<string, ParameterReferences.Part[]> StringTemplates { get; init; } = new Dictionary<string, ParameterReferences.Part[]>();
    internal IReadOnlyDictionary<string, ParameterReferences.RowTemplate> RowTemplates { get; init; } = new Dictionary<string, ParameterReferences.RowTemplate>();
    internal int FileSelectionEpoch { get; init; }
    internal Func<string, int, object?>? FileGeneration { get; init; }
    internal Func<string, string>? FileKey { get; init; }
    internal Func<string, int, bool>? IsPreviewTreeEmpty { get; init; }
    internal int CurrentEpoch { get; init; }
    internal Func<string, int, bool>? IsCurrentAtEpoch { get; init; }
    internal Func<string, int, bool>? IsVisibleAtEpoch { get; init; }
    internal Predicate<NodeResult>? PreviewMembersUncertain { get; init; }
    internal void CheckPreviewMembers(NodeResult selection)
    {
        if (PreviewMembersUncertain?.Invoke(selection) == true)
            throw new PreviewDeferredException(WorkflowEvaluation.AfterDeferred);
    }

    internal NodeResult FilterGroupMembers(FileGroup group, out bool hasStaleMembers)
    {
        var selection = group.Selection;
        CheckPreviewMembers(selection);
        var rows = group.SelectMemberRows(IsVisibleAtEpoch ?? IsCurrentAtEpoch, CancellationToken);
        hasStaleMembers = rows.Length != selection.Files.Count;
        return selection.SelectRows(rows);
    }

    internal Func<string, int, int, bool>? ChangedBetweenEpochs { get; init; }

    internal bool IsCurrentAssociation(string path, int valueEpoch, int selectionEpoch) =>
        (IsVisibleAtEpoch ?? IsCurrentAtEpoch)?.Invoke(path, valueEpoch) != false &&
        ChangedBetweenEpochs?.Invoke(path, valueEpoch, selectionEpoch) != true;
    internal Predicate<string>? HasAncestorContentChange { get; init; }
    internal IReadOnlyDictionary<string, PortType> OutputTypes { get; init; } = new Dictionary<string, PortType>();
    internal IComparable ReadValue(string id, int number = 0) => TypedValue.Parse(Value(id, number), ValueTypes[id]);
    internal ValueSeries? ReadSeries(string id) => SeriesInputs.GetValueOrDefault(id);
    internal PortType SelectedType(string id) => NodeTypes.Selected(parameters, id);
    internal IReadOnlyDictionary<string, NodeResult>? ExtraInputs { get; init; }
    // A preview has a planning state. Only an explicit Run supplies no planning state.
    public PathReservations? Preview { get; } = preview;
    public CancellationToken CancellationToken { get; } = cancellationToken;
    public Predicate<string>? IsCurrent { get; } = isCurrent;
    internal bool ObservesPreviewSelection => IsVisibleAtEpoch is not null;
    internal bool HasPlannedContentChange(string path, string? key = null) =>
        HasAncestorContentChange is { } observed ? observed(path) :
        Preview is { } planning && (key is null ? planning.HasPlannedContentChangeForPath(path) : planning.HasPlannedContentChange(key));
    internal bool HasPlannedContentChanges(NodeResult selection, IEnumerable<int> rows) =>
        Preview is not null && rows.Any(row => !selection.IsPlaceholderAt(row) && HasPlannedContentChange(selection.Files[row]));
    internal bool IsCurrentFile(int row, string? path = null)
    {
        path ??= Input!.Files[row];
        var check = IsVisibleAtEpoch ?? IsCurrentAtEpoch;
        return (check?.Invoke(path, Input!.FileEpochAt(row, FileSelectionEpoch)) ?? IsCurrent?.Invoke(path)) != false;
    }
    internal bool IsRelatedCurrent(string source, string destination) =>
        (IsCurrentAtEpoch?.Invoke(destination, Input?.RelatedEpochFor(source) ?? FileSelectionEpoch)
            ?? isRelatedCurrent?.Invoke(destination)) != false;
    public PortType VariableType { get; } = variableType;
    public string Value(string id) => parameters.TryGetValue(id, out var value) ? value : Value(id, 0);
    internal string Value(NodeParameter parameter, int number = 0, ExpressionRow? row = null) => HasSequence(parameter.Id)
        ? Value(parameter.Id, number, row) : parameters.GetValueOrDefault(parameter.Id, parameter.DefaultValue);
    internal string Value(string id, int number, ExpressionRow? row = null) => StringTemplates.TryGetValue(id, out var parts)
        ? ParameterReferences.Format(parts, number, CancellationToken, row) : parameters[id];
    internal bool HasSequence(string id) => StringTemplates.TryGetValue(id, out var parts) &&
        (ParameterReferences.HasSequence(parts) || ParameterReferences.HasAttributes(parts));
    internal bool HasAttributeReferences(string id) => StringTemplates.TryGetValue(id, out var parts) && ParameterReferences.HasAttributes(parts);
    internal bool HasSequenceExpression(string id) => StringTemplates.TryGetValue(id, out var parts) &&
        ParameterReferences.HasExpression(parts) && (ParameterReferences.HasSequence(parts) || ParameterReferences.HasAttributes(parts));
    private Dictionary<string, ParameterReferences.RowTemplate>? _seriesRowTemplates;

    internal string? ValueAt(string id, NodeResult selection, int row, int number, bool bindAttributes = true)
    {
        ExpressionRow? scope = bindAttributes ? new(selection, row, FileSelectionEpoch) : null;
        if (!RowTemplates.TryGetValue(id, out var template))
        {
            if (!SeriesInputs.TryGetValue(id, out var series))
                return Value(id, number, scope);
            _seriesRowTemplates ??= new(StringComparer.Ordinal);
            if (!_seriesRowTemplates.TryGetValue(id, out template))
            {
                template = new([new(ParameterReferences.PartKind.Row, id, series)]);
                _seriesRowTemplates.Add(id, template);
            }
        }
        var target = new ValueRow(selection.Files[row], null)
        {
            IsPlaceholder = selection.IsPlaceholderAt(row), PlaceholderOccurrence = selection.PlaceholderAt(row)?.Occurrence,
            FileOccurrence = selection.FileOccurrenceAt(row)
        };
        var parts = template.Bind(target, null, (series, value) => IsCurrentAssociation(target.SourcePath,
            value.FileEpoch ?? series.SourceEpoch, selection.FileEpochAt(row, FileSelectionEpoch)));
        return parts is null ? null : ParameterReferences.Format(parts, number, CancellationToken, scope);
    }
    internal int[] SequenceNumbers(NodeResult selection, IReadOnlyList<int>? rows = null)
    {
        var numbers = new int[rows?.Count ?? selection.Files.Count];
        var sequence = new ParameterReferences.Ordinals();
        for (var i = 0; i < numbers.Length; i++)
            numbers[i] = sequence.Next(selection.IsPlaceholderAt(rows?[i] ?? i));
        return numbers;
    }

    internal IReadOnlyList<string> ReadFolder(string folder) => listFolder?.Invoke(folder) ?? GoToNode.ListFolder(folder);

    public IReadOnlyList<string> ReadFiles() => Input is null ? ReadFolder(DefaultFolder)
        : IsCurrent is null ? Input.Files : ReadFileRows().Select(row => Input.Files[row]).ToArray();

    internal int[] ReadFileRows() => Input is { } input
        ? Enumerable.Range(0, input.Files.Count).Where(row => input.IsPlaceholderAt(row) || IsCurrentFile(row)).ToArray()
        : [];

    internal NodeResult SelectionRows(IReadOnlyList<int> current, IReadOnlyList<int> output, params string?[] warnings) =>
        CreateSelection(current.Count, output.Select(row => Input!.Files[row]).ToArray(), output, warnings);

    public NodeResult Selection(IReadOnlyList<string> current, IReadOnlyList<string> output, params string?[] warnings) =>
        CreateSelection(current.Count, output, Input is not null && (Input.FileRoots is not null || Input.RowAttributes is not null || Input.FileOccurrences is not null || Input.FileEpochs is not null || Input.PreviewOccurrences is not null)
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
            RelatedSourceEpochs = Input?.RelatedSourceEpochs, RelatedPreviewOccurrences = Input?.RelatedPreviewOccurrences, CopyWitnesses = Input?.CopyWitnesses, Attributes = Input?.Attributes,
            // Narrowing or reordering does not repair an incomplete input, or make a fresh one incomplete.
            HasDroppedStaleGroupMembers = Input?.HasDroppedStaleGroupMembers == true,
            RowAttributes = Input?.RowAttributes?.Select(rows), FileRoots = Input?.SelectFileRoots(rows),
            Placeholders = Input?.SelectPlaceholders(rows), FileOccurrences = Input?.SelectFileOccurrences(rows), FileEpochs = Input?.SelectFileEpochs(rows),
            PreviewOccurrences = Input?.SelectPreviewOccurrences(rows), SelectionEpoch = ObservesPreviewSelection ? Input?.SelectionEpoch : null
        };
        return Input is null && output.Count > 0 ? result.WithFileRoot(Path.GetFullPath(DefaultFolder)) : result;
    }
}
