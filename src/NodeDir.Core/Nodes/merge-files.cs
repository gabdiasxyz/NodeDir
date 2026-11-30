namespace NodeDir.Core;

internal static class MergeFilesNode
{
    private const string SecondInput = "files-b";

    public static NodeDefinition Definition { get; } = new("merge-files", "Merge Files", "Append Files B after Files A, preserving order and duplicates",
        PortType.Files, PortType.Files, [], Evaluate, ExtraInputs: [new(SecondInput, "Files B", PortType.Files)], FileInputLabel: "Files A");

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.Input is not { } first || context.ExtraInputs?.GetValueOrDefault(SecondInput) is not { } second)
            return new([], "Connect file lists to Files A and Files B.");

        var firstFiles = context.ReadFiles();
        var secondFiles = second.Files;
        var selection = FileSelectionUnion.Combine([first with { Files = firstFiles }, second], context.CancellationToken);
        return selection with { Warning = context.Selection(firstFiles, [], second.Warning).Warning };
    }
}

internal static class FileSelectionUnion
{
    public static NodeResult Combine(IReadOnlyList<NodeResult> selections, CancellationToken cancellationToken)
    {
        var planned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var related = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var witnesses = new Dictionary<string, FileIdentity.CopyWitness>(StringComparer.OrdinalIgnoreCase);
        var plannedRelated = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var relatedEpochs = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var attributes = new Dictionary<string, Dictionary<string, IComparable>>(StringComparer.OrdinalIgnoreCase);
        var files = new List<string>();
        foreach (var input in selections)
        {
            files.AddRange(input.Files);
            Collect(input, input.Files);
        }

        return new(files)
        {
            PlannedFiles = planned,
            RelatedFiles = related.Count > 0 ? related : null,
            CopyWitnesses = witnesses,
            PlannedRelatedFiles = plannedRelated,
            RelatedEpoch = null,
            RelatedEpochs = relatedEpochs,
            Attributes = attributes.ToDictionary(pair => pair.Key, pair => (IReadOnlyDictionary<string, IComparable>)pair.Value, StringComparer.OrdinalIgnoreCase)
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
                if (input.CopyWitnesses?.TryGetValue(file, out var witness) == true)
                    witnesses.Add(file, witness);
                if (input.PlannedRelatedFiles?.Contains(destination) == true)
                    plannedRelated.Add(destination);
                if ((input.RelatedEpochs?.GetValueOrDefault(destination) ?? input.RelatedEpoch) is { } epoch)
                    relatedEpochs[destination] = Math.Min(epoch, relatedEpochs.GetValueOrDefault(destination, epoch));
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