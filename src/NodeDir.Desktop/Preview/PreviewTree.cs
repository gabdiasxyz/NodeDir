using System.IO;

namespace NodeDir.Desktop;

internal sealed record PreviewRow(string Prefix, string Name, bool IsPlanned = false)
{
    public string Text => Prefix + Name;
}

internal static class PreviewTree
{
    // Paths may include planned outputs that do not exist yet.
    public static IReadOnlyList<PreviewRow> Format(IReadOnlyList<string> paths, IReadOnlySet<string>? planned = null)
    {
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
        var reordered = rows.Any(row => row.Position != 0 && row.Position != ++position);
        var lines = new List<PreviewRow>(rows.Count + (reordered ? 1 : 0));
        if (reordered)
            lines.Add(new("", "Output order is numbered:"));
        foreach (var row in rows)
            lines.Add(new(reordered && row.Position != 0 ? $"{row.Prefix}[{row.Position}] " : row.Prefix, row.Name,
                row.Position != 0 && planned?.Contains(paths[row.Position - 1]) == true));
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
