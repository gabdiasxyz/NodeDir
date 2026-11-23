namespace NodeDir.Core;

public static class ListNodes
{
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