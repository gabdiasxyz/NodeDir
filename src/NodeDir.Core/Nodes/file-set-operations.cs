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
        var (a, b) = OrderedSetOperation.Select(operation, Rows(current), Rows(second), row => key(row.Path),
            StringComparer.OrdinalIgnoreCase, token);
        var left = current.SelectRows(a.Select(row => row.Index).ToArray());
        var right = second.SelectRows(b.Select(row => row.Index).ToArray());
        var selection = operation == SetOperation.Append
            ? MarkDuplicates(FileSelectionCombiner.CombineRows([left, right], token), key, token)
            : FileSelectionCombiner.Combine([left, right], token);
        if (operation is SetOperation.Union or SetOperation.Intersection)
            selection = MergeCommonAttributes(selection, left, second, key, token);
        return selection with { Warning = context.Selection(current.Files, [], second.Warning).Warning };
    }

    private static (string Path, int Index)[] Rows(NodeResult result) => result.Files.Select((path, index) => (path, index)).ToArray();

    private static NodeResult MarkDuplicates(NodeResult result, Func<string, string> key, CancellationToken token)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var marked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var flags = new Dictionary<int, IComparable>();
        for (var i = 0; i < result.Files.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var identity = key(result.Files[i]);
            flags.Add(i, !seen.Add(identity) && marked.Add(identity));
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
            rows.Add(duplicate, flags);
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
            aRows.Add(key(left.Files[row]), row);
        }
        if (aRows.Count == 0 || right.Files.Count == 0)
            return result;

        var attributes = FileAttributeValues.Copy(result);
        var rightNames = (right.Attributes?.Keys ?? []).Concat(right.RowAttributes?.Keys.AsEnumerable() ?? [])
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var additions = rightNames.ToDictionary(name => name, _ => new Dictionary<string, IComparable>(StringComparer.OrdinalIgnoreCase),
            StringComparer.OrdinalIgnoreCase);
        for (var row = 0; row < right.Files.Count; row++)
        {
            token.ThrowIfCancellationRequested();
            if (!aRows.TryGetValue(key(right.Files[row]), out var target))
                continue;
            foreach (var name in rightNames)
            {
                if (left.AttributeAt(name, target) is not null || right.AttributeAt(name, row) is not { } value)
                    continue;
                additions[name].TryAdd(left.Files[target], value);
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
        return result with { Attributes = attributes };
    }
}

internal static class FileSelectionCombiner
{
    public static NodeResult CombineRows(IEnumerable<NodeResult> selections, CancellationToken token) =>
        Combine(selections.Select(selection => UseRowAttributes(selection, token)).ToArray(), token);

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
            rows.Add(name, values);
        }
        return selection with { RowAttributes = rows, Attributes = null };
    }

    public static NodeResult Combine(IReadOnlyList<NodeResult> selections, CancellationToken cancellationToken)
    {
        var planned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var related = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var relatedRoots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var witnesses = new Dictionary<string, FileIdentity.CopyWitness>(StringComparer.OrdinalIgnoreCase);
        var plannedRelatedSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var relatedEpochs = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var attributes = new Dictionary<string, Dictionary<string, IComparable>>(StringComparer.OrdinalIgnoreCase);
        var files = new List<string>();
        var roots = selections.Any(input => input.FileRoots is not null) ? new List<string?>() : null;
        FileRowAttributes? rows = null;
        foreach (var input in selections)
        {
            if (input.RowAttributes is { } overrides)
            {
                rows ??= new();
                foreach (var (name, values) in overrides)
                {
                    if (!rows.TryGetValue(name, out var merged))
                        rows.Add(name, merged = []);
                    foreach (var (row, value) in values)
                        merged.Add(files.Count + row, value);
                }
            }
            files.AddRange(input.Files);
            if (roots is not null)
                roots.AddRange(input.FileRoots ?? Enumerable.Repeat<string?>(null, input.Files.Count));
            Collect(input, input.Files);
        }

        return new(files)
        {
            PlannedFiles = planned,
            RelatedFiles = related.Count > 0 ? related : null,
            RelatedFileRoots = relatedRoots.Count > 0 ? relatedRoots : null,
            CopyWitnesses = witnesses,
            PlannedRelatedSources = plannedRelatedSources,
            RelatedSourceEpochs = relatedEpochs,
            Attributes = attributes.ToDictionary(pair => pair.Key, pair => (IReadOnlyDictionary<string, IComparable>)pair.Value, StringComparer.OrdinalIgnoreCase),
            RowAttributes = rows, FileRoots = roots
        };

        void Collect(NodeResult input, IReadOnlyList<string> files)
        {
            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (input.PlannedFiles?.Contains(file) == true)
                    planned.Add(file);
                if (input.RelatedFiles?.GetValueOrDefault(file) is not { } destination || !related.TryAdd(file, destination))
                    continue;
                if (input.RelatedFileRoots?.GetValueOrDefault(file) is { } root)
                    relatedRoots.Add(file, root);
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