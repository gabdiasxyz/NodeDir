namespace NodeDir.Core;

internal static class FileAttributesMap
{
    internal static IReadOnlyDictionary<string, IReadOnlyDictionary<string, IComparable>>? Remap(
        NodeResult input, IEnumerable<KeyValuePair<string, string>> outputs)
    {
        if (input.Attributes is not { } attributes)
            return null;
        var paths = outputs.ToArray();
        var result = new Dictionary<string, IReadOnlyDictionary<string, IComparable>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, values) in attributes)
        {
            var remapped = new Dictionary<string, IComparable>(StringComparer.OrdinalIgnoreCase);
            foreach (var (source, output) in paths)
                if (values.TryGetValue(source, out var value))
                    remapped.TryAdd(output, value);
            result.Add(name, remapped);
        }
        return result;
    }
}