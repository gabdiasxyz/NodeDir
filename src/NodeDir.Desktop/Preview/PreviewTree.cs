using System.IO;

namespace NodeDir.Desktop;

internal sealed record PreviewRow(string Prefix, string Name, bool IsPlanned = false, bool IsRemoved = false, string Suffix = "", bool IsPlaceholder = false)
{
    public string Text => Prefix + Name;
    public IReadOnlyList<PreviewInline>? Inline { get; init; }
    public bool IsAttributeSuffix { get; init; }
    public bool IsChanged { get; init; }
}

internal sealed record PreviewInline(string Text, PreviewAttribute? Attribute = null);

internal sealed record PreviewAttribute(string? Filename, string Name, string Value)
{
    public string Header => Filename is null ? $"attribute: {Name}" : $"{Filename}, attribute: {Name}";
    public string AccessibleName => Filename is null ? $"View {Name}" : $"View {Name} from {Filename}";
}

internal static class PreviewTree
{
    private const int InlineLimit = 40;

    public static IReadOnlyList<PreviewRow> Format(NodeResult result, IEnumerable<NodeResult>? displayedSelections = null)
    {
        var display = result.PreviewDisplayRows;
        var files = Enumerable.Range(0, display?.Count ?? result.Files.Count)
            .Where(index => display?[index].IsVisible ?? result.IsFileVisibleAt(index)).ToArray();
        var removals = PreviewFileEffects.VisibleRemovals(result, displayedSelections ?? [result]);
        return Format(
            files.Select(index => display?[index].Path ?? result.Files[index]).ToArray(),
            removals.Select(index => result.PlannedRemovals[index]).ToArray(), (path, index, removed, row) =>
            {
                var values = removed ? result.AttributesFor(path, removals[index])
                    : display?[files[index]].Attributes ?? result.AttributesAt(files[index]);
                if (!removed)
                {
                    var effect = display?[files[index]].Effect ?? result.PreviewEffectAt(files[index]);
                    row = row with { IsChanged = effect == PreviewFileEffect.Changed, IsPlanned = effect == PreviewFileEffect.Destination,
                        IsRemoved = effect == PreviewFileEffect.Removed };
                }
                return WithFileAttributes(row, values);
            }, index => files[index] + 1,
            (index, removed) => removed ? result.IsPlaceholderRemovalAt(removals[index])
                : display?[files[index]].IsPlaceholder ?? result.IsPlaceholderAt(files[index]),
            display is null ? "Output order" : "Preview order");
    }

    private static string Display(string value) => value.Length == 0 ? "\"\"" : value;

    private static string DisplayInline(string value) => Display(value)
        .Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t").Replace("\0", "\\0")
        .Replace("\u0085", "\\u0085").Replace("\u2028", "\\u2028").Replace("\u2029", "\\u2029");

    private static PreviewInline AttributeValue(string? filename, string name, string value) => value.Length > InlineLimit
        ? new("[View]", new(filename, name, value)) : new(DisplayInline(value));

    private static PreviewRow WithFileAttributes(PreviewRow row, IEnumerable<KeyValuePair<string, string>> values)
    {
        using var attributes = values.GetEnumerator();
        if (!attributes.MoveNext())
            return row;

        var parts = new List<PreviewInline>();
        do
        {
            var (name, value) = attributes.Current;
            parts.Add(new($"{(parts.Count == 0 ? " ( " : " ; ")}{name} = "));
            parts.Add(AttributeValue(row.Name, name, value));
        }
        while (attributes.MoveNext());
        parts.Add(new(" )"));
        return parts.Any(part => part.Attribute is not null)
            ? row with { Inline = parts, IsAttributeSuffix = true }
            : row with { Suffix = string.Concat(parts.Select(part => part.Text)) };
    }

    private static PreviewRow NamedValue(string name, string value, string? filename = null, bool isPlaceholder = false)
    {
        var part = AttributeValue(filename, name, value);
        var source = filename is null ? "" : $" (From: {filename})";
        return part.Attribute is null ? new("", $"{name} = {part.Text}{source}", IsPlaceholder: isPlaceholder)
            : new("", $"{name} = ", IsPlaceholder: isPlaceholder) { Inline = [part, new(source)] };
    }

    public static IEnumerable<PreviewRow> Groups(NodeResult result)
    {
        var first = true;
        foreach (var group in result.Groups)
        {
            var rows = Format(group.Selection);
            if (rows.Count == 0 && (group.Selection.Files.Count != 0 || group.Selection.PlannedRemovals.Count != 0))
                continue;
            if (!first)
                yield return new("", "");
            first = false;
            yield return new("", $"group: {group.Name}");
            foreach (var row in rows)
                yield return row;
        }
    }

    public static IEnumerable<PreviewRow> Failures(NodeResult result)
    {
        if (result.Error is { } error)
            yield return new("", error);
        foreach (var failure in result.IterationFailures)
        {
            var name = failure.Name.Length == 0 ? "" : $" ({failure.Name})";
            yield return new("", $"Iteration {failure.Index}{name}: {failure.Reason}");
            foreach (var row in Groups(failure.OriginalItem).Concat(Format(failure.OriginalItem)).Concat(Values(failure.OriginalItem)))
                yield return row;
        }
    }

    public static IEnumerable<PreviewRow> Values(NodeResult result)
    {
        if (result.Error is { } error)
            yield return new("", error);
        else if (result.Scalar is { } scalar)
            yield return result.ScalarName is { } name ? NamedValue(name, scalar) : new("", Display(scalar));
        else if (result.Series is { } series)
        {
            if (series.Rows.Count == 0)
                yield return new("", "No per-file values");
            foreach (var row in series.Rows.Where(row => row.IsPlaceholderVisible).OrderByDescending(row => row.IsPlaceholder))
                yield return NamedValue(series.Name, row.DisplayValue, Path.GetFileName(row.SourcePath), row.IsPlaceholder);
        }
    }

    // Paths may include planned outputs that do not exist yet.
    public static IReadOnlyList<PreviewRow> Format(IReadOnlyList<string> paths) => Format(paths, null, null, null, null);

    private static IReadOnlyList<PreviewRow> Format(IReadOnlyList<string> paths,
        IReadOnlyList<string>? removals, Func<string, int, bool, PreviewRow, PreviewRow>? decorate,
        Func<int, int>? displayPosition, Func<int, bool, bool>? placeholderAt, string orderLabel = "Output order")
    {
        var outputCount = paths.Count;
        if (removals is { Count: > 0 })
            paths = [.. paths, .. removals];
        var roots = new Folder("");
        var indices = Enumerable.Range(0, paths.Count);
        bool IsPlaceholder(int index) => index < outputCount
            ? placeholderAt?.Invoke(index, false) == true
            : placeholderAt?.Invoke(index - outputCount, true) == true;
        // Insert samples first, retaining original positions for output numbering and row metadata.
        foreach (var index in placeholderAt is null ? indices : indices.Where(IsPlaceholder).Concat(indices.Where(index => !IsPlaceholder(index))))
        {
            var path = paths[index];
            var root = Path.GetPathRoot(path)!;
            var folder = roots.GetFolder(root.Replace('\\', '/').TrimEnd('/'));
            var parts = path[root.Length..].Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
            foreach (var part in parts.AsSpan(0, parts.Length - 1))
                folder = folder.GetFolder(part);
            folder.Children.Add(new(parts[^1], Position: index + 1));
        }

        var rows = new List<(string Prefix, string Name, int Position)>();
        foreach (var root in roots.Folders.Values)
        {
            var common = root;
            while (roots.Folders.Count == 1 && common.Children is [{ Subfolder: { } next }])
                common = next;
            rows.Add(("", common.Name + "/", 0));
            AddChildren(common, "", rows);
        }

        // A single branch per folder can group files that were interleaved in the node output.
        var position = 0;
        var reordered = rows.Any(row => row.Position > 0 && row.Position <= outputCount && row.Position != ++position);
        var lines = new List<PreviewRow>(rows.Count + (reordered ? 1 : 0));
        if (reordered)
            lines.Add(new("", $"{orderLabel} is numbered:"));
        foreach (var row in rows)
        {
            var isOutput = row.Position > 0 && row.Position <= outputCount;
            var isRemoval = row.Position > outputCount;
            var line = new PreviewRow(reordered && isOutput ? $"{row.Prefix}[{displayPosition?.Invoke(row.Position - 1) ?? row.Position}] " : row.Prefix, row.Name,
                IsRemoved: isRemoval,
                IsPlaceholder: row.Position != 0 && IsPlaceholder(row.Position - 1));
            lines.Add(row.Position == 0 || decorate is null ? line
                : decorate(paths[row.Position - 1], isRemoval ? row.Position - outputCount - 1 : row.Position - 1, isRemoval, line));
        }
        return lines;
    }

    private static void AddChildren(Folder folder, string indent, List<(string Prefix, string Name, int Position)> rows)
    {
        var remaining = folder.Children.Count;
        foreach (var child in folder.Children)
        {
            var last = --remaining == 0;
            rows.Add((indent + (last ? "└─ " : "├─ "), child.Name, child.Position));
            if (child.Subfolder is { } subfolder)
                AddChildren(subfolder, indent + (last ? "   " : "│  "), rows);
        }
    }

    private readonly record struct Entry(string Name, Folder? Subfolder = null, int Position = 0);

    private sealed class Folder(string name)
    {
        public string Name { get; } = name;
        public Dictionary<string, Folder> Folders { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<Entry> Children { get; } = [];

        public Folder GetFolder(string name)
        {
            if (!Folders.TryGetValue(name, out var folder))
            {
                Folders.Add(name, folder = new Folder(name));
                Children.Add(new(name + "/", folder));
            }
            return folder;
        }
    }
}
