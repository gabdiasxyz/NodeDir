namespace NodeDir.Core;

public static class ListNodes
{
    public static IReadOnlyList<T> GroupRange<T>(IReadOnlyList<T> items, int start, int end) => GroupRangeNode.GroupRange(items, start, end);
}
