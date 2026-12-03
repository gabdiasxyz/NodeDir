namespace NodeDir.Core;

// Most attributes still belong to a path. An overlay preserves values that differ between
// occurrences of that path in an ordered selection, such as the Append duplicate marker.
internal sealed class FileRowAttributes() : Dictionary<string, Dictionary<int, IComparable>>(StringComparer.OrdinalIgnoreCase)
{
    private readonly HashSet<string> _syntheticOnly = new(StringComparer.OrdinalIgnoreCase);

    public bool ContainsRealKey(string name) => ContainsKey(name) && !_syntheticOnly.Contains(name);

    public void Add(string name, Dictionary<int, IComparable> values, bool syntheticOnly)
    {
        Add(name, values);
        if (syntheticOnly)
            _syntheticOnly.Add(name);
    }

    public void DeclareReal(string name) => _syntheticOnly.Remove(name);

    public IComparable? Get(string name, int row) => this.GetValueOrDefault(name)?.GetValueOrDefault(row);

    public FileRowAttributes Select(IReadOnlyList<int> rows)
    {
        var result = new FileRowAttributes();
        foreach (var (name, values) in this)
        {
            var selected = new Dictionary<int, IComparable>();
            for (var row = 0; row < rows.Count; row++)
                if (values.TryGetValue(rows[row], out var value))
                    selected.Add(row, value);
            result.Add(name, selected, _syntheticOnly.Contains(name));
        }
        return result;
    }

    public FileRowAttributes? Without(string name)
    {
        if (!ContainsKey(name))
            return this;
        if (Count == 1)
            return null;
        var result = new FileRowAttributes();
        foreach (var entry in this)
            if (!Comparer.Equals(entry.Key, name))
                result.Add(entry.Key, entry.Value, _syntheticOnly.Contains(entry.Key));
        return result;
    }

    // For path-only transforms that preserve the relative order of identical paths.
    public static int[] Match(IReadOnlyList<string> sources, IReadOnlyList<string> outputs)
    {
        var indices = new Dictionary<string, Queue<int>>(StringComparer.OrdinalIgnoreCase);
        for (var row = 0; row < sources.Count; row++)
        {
            var path = sources[row];
            if (!indices.TryGetValue(path, out var rows))
                indices.Add(path, rows = new());
            rows.Enqueue(row);
        }
        return outputs.Select(path => indices.TryGetValue(path, out var rows) && rows.TryDequeue(out var row) ? row : -1).ToArray();
    }
}
