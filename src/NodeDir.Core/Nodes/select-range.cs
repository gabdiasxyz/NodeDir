namespace NodeDir.Core;

internal static class SelectRangeNode
{
    public static NodeDefinition Definition { get; } = new("select-range", "Select Range", "Select by position",
        PortType.Files, PortType.Files, [new("value", "START INDEX", PortType.Number, "0"), new("end", "END INDEX", PortType.Number, "2")], Evaluate);

    private static NodeResult Evaluate(NodeContext context)
    {
        if (!TypedValue.TryIndex(context.Value("value"), out var start) || !TypedValue.TryIndex(context.Value("end"), out var end) || end < start)
            return new([], "Use zero-based indices with end greater than or equal to start.");
        if (context.Input is null)
        {
            var files = context.ReadFiles();
            return context.Selection(files, SelectRange(files, start, end));
        }
        var rows = context.ReadFileRows();
        return context.SelectionRows(rows, SelectRange(rows, start, end));
    }

    /// <summary>Selects existing items between zero-based inclusive indices without reordering the input.</summary>
    public static IReadOnlyList<T> SelectRange<T>(IReadOnlyList<T> items, int start, int end)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        ArgumentOutOfRangeException.ThrowIfLessThan(end, start);

        var count = items.Count;
        if (start >= count)
            return [];

        var result = new T[Math.Min(end, count - 1) - start + 1];
        for (var i = 0; i < result.Length; i++)
            result[i] = items[start + i];

        return result;
    }
}