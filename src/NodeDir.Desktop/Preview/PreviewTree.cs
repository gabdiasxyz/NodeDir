using System.IO;

namespace NodeDir.Desktop;

internal sealed record PreviewRow(string Prefix, string Name, bool IsPlanned = false, bool IsRemoved = false, string Suffix = "", bool IsPlaceholder = false)
{
    public string Text => Prefix + Name;
}

internal static class PreviewTree
{
    public static IReadOnlyList<PreviewRow> Format(NodeResult result)
    {
        var files = Enumerable.Range(0, result.Files.Count).Where(result.IsFileVisibleAt).ToArray();
        var removals = Enumerable.Range(0, result.PlannedRemovals.Count).Where(result.IsRemovalVisibleAt).ToArray();
        return Format(
            files.Select(index => result.Files[index]).ToArray(), null,
            removals.Select(index => result.PlannedRemovals[index]).ToArray(), (path, index, removed) =>
            {
                var values = removed ? result.AttributesFor(path, removals[index]) : result.AttributesAt(files[index]);
                var attributes = string.Join(" ; ", values.Select(a => $"{a.Key} = {Display(a.Value)}"));
                return attributes.Length == 0 ? "" : $" ( {attributes} )";
            }, index => result.IsFilePlannedAt(files[index]), index => files[index] + 1,
            (index, removed) => removed ? result.IsPlaceholderRemovalAt(removals[index]) : result.IsPlaceholderAt(files[index]));
    }

    public static string Display(string value) => value.Length == 0 ? "\"\"" : value;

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
            yield return new("", result.ScalarName is { } name ? $"{name} = {Display(scalar)}" : Display(scalar));
        else if (result.Series is { } series)
        {
            if (series.Rows.Count == 0)
                yield return new("", "No per-file values");
            foreach (var row in series.Rows.Where(row => row.IsPlaceholderVisible).OrderByDescending(row => row.IsPlaceholder))
                yield return new("", $"{series.Name} = {Display(row.DisplayValue)} (From: {Path.GetFileName(row.SourcePath)})",
                    IsPlaceholder: row.IsPlaceholder);
        }
    }

    // Paths may include planned outputs that do not exist yet.
    public static IReadOnlyList<PreviewRow> Format(IReadOnlyList<string> paths, IReadOnlySet<string>? planned = null,
        IReadOnlyList<string>? removals = null, Func<string, int, bool, string>? suffix = null,
        Func<int, bool>? plannedAt = null, Func<int, int>? displayPosition = null, Func<int, bool, bool>? placeholderAt = null)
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
            lines.Add(new("", "Output order is numbered:"));
        foreach (var row in rows)
        {
            var isOutput = row.Position > 0 && row.Position <= outputCount;
            var isRemoval = row.Position > outputCount;
            lines.Add(new(reordered && isOutput ? $"{row.Prefix}[{displayPosition?.Invoke(row.Position - 1) ?? row.Position}] " : row.Prefix, row.Name,
                isOutput && (plannedAt?.Invoke(row.Position - 1) ?? planned?.Contains(paths[row.Position - 1])) == true, IsRemoved: isRemoval,
                Suffix: row.Position == 0 ? "" : suffix?.Invoke(paths[row.Position - 1], isRemoval ? row.Position - outputCount - 1 : row.Position - 1, isRemoval) ?? "",
                IsPlaceholder: row.Position != 0 && IsPlaceholder(row.Position - 1)));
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
