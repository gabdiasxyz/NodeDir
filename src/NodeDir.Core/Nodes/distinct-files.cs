namespace NodeDir.Core;

internal static class DistinctFilesNode
{
    public static NodeDefinition Definition { get; } = new("distinct-files", "Distinct Files", "Keep the first occurrence of each file entry",
        PortType.Files, PortType.Files, [], Evaluate);

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.Input is not { } input)
            return new([], "Connect a file selection to Distinct Files.");
        var current = context.ReadFileRows();
        var key = context.FileKey ?? new FileEntryKeys().GetKey;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var samples = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var output = new List<int>();
        foreach (var row in current)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (input.IsPlaceholderAt(row) ? samples.Add(input.Files[row]) : seen.Add(key(input.Files[row])))
                output.Add(row);
        }
        return context.SelectionRows(current, output);
    }
}
