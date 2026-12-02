using System.IO;

namespace NodeDir.Desktop;

internal sealed record PreviewRow(string Prefix, string Name, bool IsPlanned = false, bool IsRemoved = false, string Suffix = "")
{
    public string Text => Prefix + Name;
}

internal static class PreviewTree
{
    public static IReadOnlyList<PreviewRow> Format(NodeResult result) => Format(result.Files, result.PlannedFiles,
        result.PlannedRemovals, (path, index, removed) =>
                {
                    var values = removed ? result.AttributesFor(path, index) : result.AttributesAt(index);
                    var attributes = string.Join(" ; ", values.Select(a => $"{a.Key} = {Display(a.Value)}"));
            return attributes.Length == 0 ? "" : $" ( {attributes} )";
        });

    public static string Display(string value) => value.Length == 0 ? "\"\"" : value;

    public static IEnumerable<PreviewRow> Groups(NodeResult result)
    {
        for (var index = 0; index < result.Groups.Count; index++)
        {
            if (index > 0)
                yield return new("", "");
            var group = result.Groups[index];
            yield return new("", $"group: {group.Name}");
            foreach (var row in Format(group.Selection))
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
            yield return new("", Display(scalar));
        else if (result.Series is { } series)
        {
            if (series.Rows.Count == 0)
                yield return new("", "No per-file values");
            foreach (var row in series.Rows)
                yield return new("", $"{series.Name} = {Display(row.DisplayValue)} (From: {Path.GetFileName(row.SourcePath)})");
        }
    }

    // Paths may include planned outputs that do not exist yet.
    public static IReadOnlyList<PreviewRow> Format(IReadOnlyList<string> paths, IReadOnlySet<string>? planned = null,
        IReadOnlyList<string>? removals = null, Func<string, int, bool, string>? suffix = null)
    {
        var outputCount = paths.Count;
        if (removals is { Count: > 0 })
            paths = [.. paths, .. removals];
        var roots = new Folder("");
        for (var index = 0; index < paths.Count; index++)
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
            lines.Add(new(reordered && isOutput ? $"{row.Prefix}[{row.Position}] " : row.Prefix, row.Name,
                isOutput && planned?.Contains(paths[row.Position - 1]) == true, IsRemoved: isRemoval,
                Suffix: row.Position == 0 ? "" : suffix?.Invoke(paths[row.Position - 1], isRemoval ? row.Position - outputCount - 1 : row.Position - 1, isRemoval) ?? ""));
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
