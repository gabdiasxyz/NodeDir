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
        var removals = PreviewFileEffects.VisibleRemovals(result, displayedSelections ?? [result]);
        return Format(result.Files, result, removals);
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
    public static IReadOnlyList<PreviewRow> Format(IReadOnlyList<string> paths) => Format(paths, null, []);

    private static IReadOnlyList<PreviewRow> Format(IReadOnlyList<string> paths, NodeResult? result, int[] removals)
    {
        var display = result?.PreviewDisplayRows;
        var roots = new Folder("");
        Folder? previousFolder = null;
        Folder? previousParent = null;
        ReadOnlyMemory<char> previousPrefix = default;
        ReadOnlyMemory<char> previousDirectory = default;

        // Insert samples first, retaining source indices even when hidden rows leave gaps.
        var hasSamples = display is not null || result?.Placeholders is not null || result?.PlaceholderRemovals is not null;
        if (hasSamples)
            Insert(true);
        Insert(false);

        void Insert(bool sample)
        {
            var count = display?.Count ?? paths.Count;
            for (var i = 0; i < count; i++)
            {
                var row = display?[i];
                if (hasSamples && ((row?.IsPlaceholder ?? result!.IsPlaceholderAt(i)) != sample ||
                    !(row?.IsVisible ?? result!.IsFileVisibleAt(i))))
                    continue;
                Add(row?.Path ?? paths[i], i, false, sample);
            }
            foreach (var i in removals)
                if (result!.IsPlaceholderRemovalAt(i) == sample)
                    Add(result.PlannedRemovals[i], i, true, sample);
        }

        void Add(string path, int index, bool removal, bool sample)
        {
            var root = Path.GetPathRoot(path.AsSpan());
            var relative = path.AsSpan(root.Length).TrimEnd(@"\/");
            if (relative.IsEmpty)
                throw new ArgumentOutOfRangeException(nameof(path));
            var nameStart = relative.LastIndexOfAny('\\', '/') + 1;
            var directory = path.AsMemory(0, root.Length + nameStart);
            // Consecutive siblings can skip every dictionary lookup, including the root.
            if (previousFolder is null || !directory.Span.SequenceEqual(previousDirectory.Span))
            {
                // Interleaved folders often share a parent. Reuse it only at a full path boundary.
                var parents = relative[..nameStart].TrimEnd(@"\/");
                var split = parents.LastIndexOfAny('\\', '/') + 1;
                var prefix = path.AsMemory(0, root.Length + split);
                if (previousParent is null || !prefix.Span.SequenceEqual(previousPrefix.Span))
                {
                    root = root.TrimEnd(@"\/");
                    var parent = roots.GetFolder(root.Contains('\\') ? root.ToString().Replace('\\', '/') : root);
                    var ancestors = parents[..split];
                    foreach (var range in ancestors.SplitAny(@"\/"))
                        if (!ancestors[range].IsEmpty)
                            parent = parent.GetFolder(ancestors[range]);
                    previousParent = parent;
                    previousPrefix = prefix;
                }
                previousFolder = parents.IsEmpty ? previousParent : previousParent.GetFolder(parents[split..]);
                previousDirectory = directory;
            }
            previousFolder.Children.Add(new(relative[nameStart..].ToString(), null, index, removal, sample));
        }

        var first = roots;
        while (first.Children is [{ Subfolder: { } next }])
            first = next;

        // Count final rows and detect interleaved output before writing any numbered prefixes.
        var lastIndex = -1;
        var reordered = false;
        var rowCount = 0;
        void Measure(Folder folder)
        {
            rowCount += folder.Children.Count;
            foreach (var child in folder.Children)
            {
                if (child.Subfolder is { } subfolder)
                    Measure(subfolder);
                else if (!child.Removal)
                {
                    reordered |= child.Index < lastIndex;
                    lastIndex = child.Index;
                }
            }
        }

        Measure(first);
        var lines = new List<PreviewRow>(rowCount + (first == roots ? 0 : 1) + (reordered ? 1 : 0));
        if (reordered)
            lines.Add(new("", display is null ? "Output order is numbered:" : "Preview order is numbered:"));
        if (first == roots)
        {
            foreach (var root in roots.Children)
                Render(root.Subfolder!);
        }
        else
            Render(first);
        return lines;

        void Render(Folder root)
        {
            lines.Add(new("", root.Name + "/"));
            AddChildren(root, "");
        }

        void AddChildren(Folder folder, string indent)
        {
            var branch = indent + "├─ ";
            var remaining = folder.Children.Count;
            foreach (var child in folder.Children)
            {
                var last = --remaining == 0;
                var prefix = last ? indent + "└─ " : branch;
                if (child.Subfolder is { } subfolder)
                {
                    lines.Add(new(prefix, child.Name));
                    AddChildren(subfolder, indent + (last ? "   " : "│  "));
                    continue;
                }
                var index = child.Index;
                if (reordered && !child.Removal)
                    prefix = $"{prefix}[{index + 1}] ";
                var source = child.Removal ? null : display?[index];
                var effect = child.Removal ? PreviewFileEffect.Removed : source?.Effect ?? result?.PreviewEffectAt(index);
                var line = new PreviewRow(prefix, child.Name, effect == PreviewFileEffect.Destination,
                    effect == PreviewFileEffect.Removed, IsPlaceholder: child.Sample) { IsChanged = effect == PreviewFileEffect.Changed };
                if (child.Removal)
                    line = WithFileAttributes(line, result!.AttributesFor(result.PlannedRemovals[index], index));
                else if (source is not null)
                    line = WithFileAttributes(line, source.Attributes);
                else if (result?.Attributes is not null || result?.RowAttributes is not null)
                    line = WithFileAttributes(line, result.AttributesAt(index));
                lines.Add(line);
            }
        }
    }

    private readonly record struct Entry(string Name, Folder? Subfolder, int Index = 0, bool Removal = false, bool Sample = false);

    private sealed class Folder(string name)
    {
        public string Name { get; } = name;
        private readonly Dictionary<string, Folder> folders = new(StringComparer.OrdinalIgnoreCase);
        public List<Entry> Children { get; } = [];

        public Folder GetFolder(ReadOnlySpan<char> segment)
        {
            if (!folders.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(segment, out var folder))
            {
                var key = segment.ToString();
                folders.Add(key, folder = new Folder(key));
                Children.Add(new(key + "/", folder));
            }
            return folder;
        }
    }
}
