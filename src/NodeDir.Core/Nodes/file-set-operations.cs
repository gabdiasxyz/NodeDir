namespace NodeDir.Core;

internal static class FileSetOperationsNode
{
    private const string SecondInput = "files-b";

    public static NodeDefinition Definition { get; } = new("file-set-operations", "File Set Operations", "Combine or compare ordered file lists by path",
        PortType.Files, PortType.Files, [OrderedSetOperation.Parameter], Evaluate, ExtraInputs: [new(SecondInput, "Files B", PortType.Files)],
        FileInputLabel: "Files A", MergeInactiveSelections: true);

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.Input is not { } first || context.ExtraInputs?.GetValueOrDefault(SecondInput) is not { } second)
            return new([], "Connect file lists to Files A and Files B.");

        var current = first.SelectRows(context.ReadFileRows());
        var key = context.FileKey ?? new FileEntryKeys().GetKey;
        var token = context.CancellationToken;
        var operation = OrderedSetOperation.Read(context);
        var (a, b) = OrderedSetOperation.Select(operation, Rows(current), Rows(second), row => Identity(row.Result, row.Index, key),
            StringComparer.OrdinalIgnoreCase, token);
        var left = current.SelectRows(a.Select(row => row.Index).ToArray());
        var right = second.SelectRows(b.Select(row => row.Index).ToArray());
        var selection = operation == SetOperation.Append
            ? MarkDuplicates(FileSelectionCombiner.CombineRows([left, right], token, context.ObservesPreviewSelection), key, token)
            : left.Placeholders is not null || right.Placeholders is not null
                ? FileSelectionCombiner.CombineRows([left, right], token, context.ObservesPreviewSelection)
                : FileSelectionCombiner.Combine([left, right], token, context.ObservesPreviewSelection);
        if (operation is SetOperation.Union or SetOperation.Intersection)
            selection = MergeCommonAttributes(selection, left, second, key, token);
        return selection with { Warning = context.Selection(current.Files, [], second.Warning).Warning };
    }

    private static (NodeResult Result, int Index)[] Rows(NodeResult result) => Enumerable.Range(0, result.Files.Count)
        .Select(index => (result, index)).ToArray();

    private static string Identity(NodeResult result, int row, Func<string, string> key) => result.IsPlaceholderAt(row)
        ? "\0" + result.Files[row] : key(result.Files[row]);

    private static NodeResult MarkDuplicates(NodeResult result, Func<string, string> key, CancellationToken token)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var marked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var flags = new Dictionary<int, IComparable>();
        var markedReal = false;
        for (var i = 0; i < result.Files.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var identity = Identity(result, i, key);
            var duplicateRow = !seen.Add(identity) && marked.Add(identity);
            flags.Add(i, duplicateRow);
            markedReal |= duplicateRow && !result.IsPlaceholderAt(i);
        }
        const string duplicate = "Duplicate";
        if (marked.Count == 0 && !result.HasAttribute(duplicate))
            return result;
        var attributes = FileAttributeValues.Copy(result);
        attributes.Remove(duplicate);
        var rows = result.RowAttributes?.Without(duplicate);
        if (marked.Count > 0)
        {
            rows ??= new();
            if (!markedReal)
                foreach (var row in flags.Keys.Where(row => !result.IsPlaceholderAt(row)).ToArray())
                    flags.Remove(row);
            rows.Add(duplicate, flags, syntheticOnly: !markedReal);
        }
        return result with { Attributes = attributes, RowAttributes = rows };
    }

    private static NodeResult MergeCommonAttributes(NodeResult result, NodeResult left, NodeResult right,
        Func<string, string> key, CancellationToken token)
    {
        var aRows = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var row = 0; row < left.Files.Count; row++)
        {
            token.ThrowIfCancellationRequested();
            aRows.Add(Identity(left, row, key), row);
        }
        if (aRows.Count == 0 || right.Files.Count == 0)
            return result;

        var attributes = FileAttributeValues.Copy(result);
        var rowAttributes = result.Placeholders is null ? null : result.RowAttributes ?? new();
        var rightNames = (right.Attributes?.Keys ?? []).Concat(right.RowAttributes?.Keys.AsEnumerable() ?? [])
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var additions = rightNames.ToDictionary(name => name, _ => new Dictionary<string, IComparable>(StringComparer.OrdinalIgnoreCase),
            StringComparer.OrdinalIgnoreCase);
        for (var row = 0; row < right.Files.Count; row++)
        {
            token.ThrowIfCancellationRequested();
            if (!aRows.TryGetValue(Identity(right, row, key), out var target))
                continue;
            foreach (var name in rightNames)
            {
                if (left.AttributeAt(name, target) is not null || right.AttributeAt(name, row) is not { } value)
                    continue;
                if (rowAttributes is null)
                    additions[name].TryAdd(left.Files[target], value);
                else
                {
                    if (!rowAttributes.TryGetValue(name, out var values))
                        rowAttributes.Add(name, values = [], syntheticOnly: result.IsPlaceholderAt(target));
                    else if (!result.IsPlaceholderAt(target))
                        rowAttributes.DeclareReal(name);
                    values.TryAdd(target, value);
                }
            }
        }
        foreach (var (name, values) in additions)
        {
            if (values.Count == 0)
                continue;
            if (attributes.TryGetValue(name, out var existing))
                foreach (var (path, value) in existing)
                    values.TryAdd(path, value);
            attributes[name] = values;
        }
        return result with { Attributes = attributes, RowAttributes = rowAttributes ?? result.RowAttributes };
    }
}

internal static class FileSelectionCombiner
{
    public static NodeResult CombineRows(IEnumerable<NodeResult> selections, CancellationToken token, bool preserveEpochs = false) =>
        Combine(selections.Select(selection => UseRowAttributes(selection, token)).ToArray(), token, preserveEpochs);

    // Repeated paths can carry distinct attributes or an absent value in different selections.
    private static NodeResult UseRowAttributes(NodeResult selection, CancellationToken token)
    {
        var rows = new FileRowAttributes();
        foreach (var name in (selection.Attributes?.Keys ?? []).Concat(selection.RowAttributes?.Keys.AsEnumerable() ?? [])
            .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var values = new Dictionary<int, IComparable>();
            for (var index = 0; index < selection.Files.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                if (selection.AttributeAt(name, index) is { } value)
                    values.Add(index, value);
            }
            rows.Add(name, values, syntheticOnly: !selection.HasRealAttribute(name));
        }
        return selection with { RowAttributes = rows, Attributes = null };
    }

    public static NodeResult Combine(IReadOnlyList<NodeResult> selections, CancellationToken cancellationToken, bool preserveEpochs = false)
    {
        var planned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var related = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var relatedRoots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var relatedOccurrences = new Dictionary<string, PreviewFileOccurrence>(StringComparer.OrdinalIgnoreCase);
        var witnesses = new Dictionary<string, FileIdentity.CopyWitness>(StringComparer.OrdinalIgnoreCase);
        var plannedRelatedSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var relatedEpochs = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var attributes = new Dictionary<string, Dictionary<string, IComparable>>(StringComparer.OrdinalIgnoreCase);
        var files = new List<string>();
        List<int>? fileEpochs = preserveEpochs ? [] : null;
        var roots = selections.Any(input => input.FileRoots is not null) ? new List<string?>() : null;
        FileRowAttributes? rows = null;
        var placeholders = selections.Any(input => input.Placeholders is not null) ? new List<PlaceholderFile?>() : null;
        var occurrences = placeholders is null ? null : new HashSet<object>();
        var fileOccurrences = new List<object?>();
        var previewOccurrences = selections.Any(input => input.PreviewOccurrences is not null) ? new List<PreviewFileOccurrence?>() : null;
        var seenPreviewOccurrences = previewOccurrences is null ? null : new Dictionary<PreviewFileOccurrence, int>();
        var firstByPath = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var seenOccurrences = new HashSet<object>();
        var hasFileOccurrences = false;
        foreach (var input in selections)
        {
            if (input.RowAttributes is { } overrides)
            {
                rows ??= new();
                foreach (var (name, values) in overrides)
                {
                    if (!rows.TryGetValue(name, out var merged))
                        rows.Add(name, merged = [], syntheticOnly: !overrides.ContainsRealKey(name));
                    else if (overrides.ContainsRealKey(name))
                        rows.DeclareReal(name);
                    foreach (var (row, value) in values)
                        merged.Add(files.Count + row, value);
                }
            }
            if (placeholders is not null)
                for (var row = 0; row < input.Files.Count; row++)
                {
                    var sample = input.PlaceholderAt(row);
                    // Append can repeat the exact same upstream sample. Keep separate series slots.
                    if (sample is not null && !occurrences!.Add(sample.Occurrence))
                        sample = sample with { Occurrence = new() };
                    placeholders.Add(sample);
                }
            for (var row = 0; row < input.Files.Count; row++)
            {
                if (input.IsPlaceholderAt(row))
                {
                    fileOccurrences.Add(null);
                    continue;
                }
                var occurrence = input.FileOccurrenceAt(row);
                var path = input.Files[row];
                if (!firstByPath.TryAdd(path, fileOccurrences.Count))
                {
                    fileOccurrences[firstByPath[path]] ??= new();
                    occurrence ??= new();
                }
                // An Append may repeat the very same upstream row.
                if (occurrence is not null && !seenOccurrences.Add(occurrence))
                    occurrence = new();
                hasFileOccurrences |= occurrence is not null;
                fileOccurrences.Add(occurrence);
            }
            if (previewOccurrences is not null)
                for (var row = 0; row < input.Files.Count; row++)
                {
                    var occurrence = input.PreviewOccurrenceAt(row);
                    if (occurrence is not null && !seenPreviewOccurrences!.TryAdd(occurrence, previewOccurrences.Count))
                    {
                        var first = seenPreviewOccurrences[occurrence];
                        if (ReferenceEquals(previewOccurrences[first], occurrence))
                            previewOccurrences[first] = new(occurrence);
                        occurrence = new(occurrence);
                    }
                    previewOccurrences.Add(occurrence);
                }
            files.AddRange(input.Files);
            if (fileEpochs is not null)
                for (var row = 0; row < input.Files.Count; row++)
                    fileEpochs.Add(input.FileEpochAt(row, input.SelectionEpoch!.Value));
            if (roots is not null)
                roots.AddRange(input.FileRoots ?? Enumerable.Repeat<string?>(null, input.Files.Count));
            Collect(input, input.Files);
        }

        return new(files)
        {
            PlannedFiles = planned,
            RelatedFiles = related.Count > 0 ? related : null,
            RelatedFileRoots = relatedRoots.Count > 0 ? relatedRoots : null,
            RelatedPreviewOccurrences = relatedOccurrences.Count > 0 ? relatedOccurrences : null,
            CopyWitnesses = witnesses,
            PlannedRelatedSources = plannedRelatedSources,
            RelatedSourceEpochs = relatedEpochs,
            Attributes = attributes.ToDictionary(pair => pair.Key, pair => (IReadOnlyDictionary<string, IComparable>)pair.Value, StringComparer.OrdinalIgnoreCase),
            RowAttributes = rows, FileRoots = roots, Placeholders = placeholders,
            FileOccurrences = hasFileOccurrences ? fileOccurrences : null, PreviewOccurrences = previewOccurrences, FileEpochs = fileEpochs
        };

        void Collect(NodeResult input, IReadOnlyList<string> files)
        {
            for (var row = 0; row < files.Count; row++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (input.IsPlaceholderAt(row))
                    continue;
                var file = files[row];
                if (input.PlannedFiles?.Contains(file) == true)
                    planned.Add(file);
                if (input.RelatedFiles?.GetValueOrDefault(file) is not { } destination || !related.TryAdd(file, destination))
                    continue;
                if (input.RelatedFileRoots?.GetValueOrDefault(file) is { } root)
                    relatedRoots.Add(file, root);
                if (input.RelatedPreviewOccurrences?.GetValueOrDefault(file) is { } occurrence)
                    relatedOccurrences.Add(file, occurrence);
                if (input.CopyWitnesses?.TryGetValue(file, out var witness) == true)
                    witnesses.Add(file, witness);
                if (input.PlannedRelatedSources?.Contains(file) == true)
                    plannedRelatedSources.Add(file);
                if (input.RelatedEpochFor(file) is { } epoch)
                    relatedEpochs.Add(file, epoch);
            }
            if (input.Attributes is not { } source)
                return;
            foreach (var (name, values) in source)
            {
                if (!attributes.TryGetValue(name, out var merged))
                    attributes.Add(name, merged = new(StringComparer.OrdinalIgnoreCase));
                foreach (var file in files)
                    if (values.TryGetValue(file, out var value))
                        merged.TryAdd(file, value);
            }
        }
    }
}