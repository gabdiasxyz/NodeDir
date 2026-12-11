namespace NodeDir.Core;

internal static class SelectRangeNode
{
    public static NodeDefinition Definition { get; } = new("select-range", "Select Range", "Select by position",
        PortType.Files, PortType.Files, [new("value", "START INDEX", PortType.Number, "0"), new("end", "END INDEX", PortType.Number, "2"),
            new("interval", "INTERVAL", PortType.Number, "1", Optional: true)], Evaluate);

    private static NodeResult Evaluate(NodeContext context)
    {
        if (!TypedValue.TryIndex(context.Value("value"), out var start) || !TypedValue.TryIndex(context.Value("end"), out var end) || end < start)
            return new([], "Use zero-based indices with end greater than or equal to start.");
        if (!TypedValue.TryIndex(context.Value("interval"), out var interval) || interval == 0)
            return new([], "Interval must be a positive whole number.");
        if (context.Input is not { } input)
        {
            var files = context.ReadFiles();
            return context.Selection(files, SelectRange(files, start, end, interval));
        }
        var rows = context.ReadFileRows();
        IReadOnlyList<int> selected;
        if (input.Placeholders is null)
            selected = SelectRange(rows, start, end, interval);
        else
        {
            // Preview samples have their own positions; they never consume real slots.
            var real = SelectRange(rows.Where(row => !input.IsPlaceholderAt(row)).ToArray(), start, end, interval);
            var samples = SelectRange(rows.Where(input.IsPlaceholderAt).ToArray(), start, end, interval);
            selected = real.Concat(samples).Order().ToArray();
        }
        return context.SelectionRows(rows, selected) with { HasDroppedStaleGroupMembers = input.HasDroppedStaleGroupMembers };
    }

    /// <summary>Selects every interval-th item from start through end, preserving input order.</summary>
    public static IReadOnlyList<T> SelectRange<T>(IReadOnlyList<T> items, int start, int end, int interval = 1)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        ArgumentOutOfRangeException.ThrowIfLessThan(end, start);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(interval);

        var count = items.Count;
        if (start >= count)
            return [];

        var result = new T[(Math.Min(end, count - 1) - start) / interval + 1];
        for (var i = 0; i < result.Length; i++)
            result[i] = items[start + i * interval];

        return result;
    }
}