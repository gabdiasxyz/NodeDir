namespace NodeDir.Core;

public static class ListNodes
{
    public static IReadOnlyList<T> SelectRange<T>(IReadOnlyList<T> items, int start, int end) => SelectRangeNode.SelectRange(items, start, end);
}
