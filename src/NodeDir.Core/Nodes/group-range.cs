namespace NodeDir.Core;

internal static class GroupRangeNode
{
    public static NodeDefinition Definition { get; } = new("group-range", "GroupRange", "Group Range", "\uE71D", "Select by position",
        PortType.Files, PortType.Files, [new("value", "START INDEX", PortType.Integer, "0"), new("end", "END INDEX", PortType.Integer, "2")], Evaluate);

    private static NodeResult Evaluate(NodeContext context)
    {
        if (!int.TryParse(context.Value("value"), out var start) || !int.TryParse(context.Value("end"), out var end) || start < 0 || end < start)
            return new([], "Use zero-based indices with end greater than or equal to start.");
        var files = context.ReadFiles();
        return context.Selection(files, GroupRange(files, start, end));
    }

    /// <summary>Selects existing items between zero-based inclusive indices without reordering the input.</summary>
    public static IReadOnlyList<T> GroupRange<T>(IReadOnlyList<T> items, int start, int end)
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