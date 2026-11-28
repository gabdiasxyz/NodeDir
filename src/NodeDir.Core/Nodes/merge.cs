namespace NodeDir.Core;

internal static class MergeNode
{
    private const string SecondInput = "files-b";

    public static NodeDefinition Definition { get; } = new("merge", "Merge", "Append Files B after Files A, preserving order and duplicates",
        PortType.Files, PortType.Files, [], Evaluate, ExtraInputs: [new(SecondInput, "Files B", PortType.Files)], FileInputLabel: "Files A");

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.Input is not { } first || context.ExtraInputs?.GetValueOrDefault(SecondInput) is not { } second)
            return new([], "Connect file lists to Files A and Files B.");

        var firstFiles = context.ReadFiles();
        var secondFiles = second.Files;
        var result = context.Selection(firstFiles, [.. firstFiles, .. secondFiles], second.Warning);
        var planned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var related = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var witnesses = new Dictionary<string, FileIdentity.CopyWitness>(StringComparer.OrdinalIgnoreCase);
        var plannedRelated = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var relatedEpochs = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var attributes = new Dictionary<string, Dictionary<string, IComparable>>(StringComparer.OrdinalIgnoreCase);
        Collect(first, firstFiles);
        Collect(second, secondFiles);

        return result with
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
                context.CancellationToken.ThrowIfCancellationRequested();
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