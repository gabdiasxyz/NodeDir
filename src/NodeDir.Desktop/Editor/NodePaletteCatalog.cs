namespace NodeDir.Desktop;

internal sealed record PaletteFolder(string Name, IReadOnlyList<NodeDefinition> Nodes)
{
    public string Id => "palette-folder";
}

internal sealed class PaletteBack
{
    public string Name => "Back to folders";
    public string Id => "palette-back";
}

internal static class NodePaletteCatalog
{
    internal const string ForEachFile = "for-each-file", ForEachGroup = "for-each-group", ForLoop = "for-loop";

    internal static IReadOnlyList<NodeDefinition> LoopEntries { get; } =
    [
        ForEachInNode.Definition with { Id = ForEachFile, Name = "For Each File", Description = "Process an ordered selection one file at a time" },
        ForEachInNode.Definition with { Id = ForEachGroup, Name = "For Each Group", Description = "Process named file groups one group at a time" },
        ForLoopInNode.Definition with { Id = ForLoop, Name = "For Loop", Description = "Repeat a block a fixed number of times with an optional typed input" }
    ];

    public static IReadOnlyList<NodeDefinition> Nodes { get; } =
        [..NodeRegistry.All.Where(node => !LoopScopes.IsBoundary(node.Id)), .. SubnetTemplate.PaletteEntries, .. LoopEntries];

    private static readonly Dictionary<string, NodeDefinition> ById = Nodes.ToDictionary(node => node.Id);

    public static IReadOnlyList<PaletteFolder> Folders { get; } =
    [
        Folder("Files", "goto", SelectFilesNode.Id, NodeKind.WatchFolder, "placeholder-visibility", SubnetTemplate.GoRecursivePaletteId, "filter-by-extension",
            SubnetTemplate.FilterByNamePaletteId, SubnetTemplate.FilterBySizePaletteId, SubnetTemplate.FilterByTextPaletteId,
            "sort", "select-range", "count-files", "distinct-files", "file-set-operations", JoinByAttributeNode.Id, "compare-folders", SubnetTemplate.FindDuplicatesPaletteId, "zip", "unzip", SubnetTemplate.PrepareHandoffPaletteId),
        Folder("File Operations", "build-path", "create-folder", WriteTextFileNode.Id, "copy", SubnetTemplate.CopyMissingFilesPaletteId, "rename", "replace-text", "open-with", "run-tool", SubnetTemplate.OpenFilesByExtensionPaletteId, SubnetTemplate.OpenFirstFilePaletteId, "remove", SubnetTemplate.MovePaletteId),
        MediaFolder("Archives", "rar", "unrar"),
        MediaFolder("Images", "compress-image", "resize-image", "crop-image", "convert-image", "rotate-image", "flip-image", "change-colorspace-image", "strip-image-metadata"),
        MediaFolder("PDF", "image-to-pdf", "docs-to-pdf", "extract-pdf-page", "combine-pdf", "extract-pdf-text", "ocr-pdf", "rotate-pdf", "compress-pdf"),
        MediaFolder("Audio and Video", "convert-audio", "convert-video", "extract-audio", "remove-audio-silence", "extract-frame",
            "add-subtitles", "transcribe-audio", "trim-media", "normalize-audio", "mute-video"),
        Folder("File Groups", "group", SubnetTemplate.SelectFileGroupPaletteId, "select-group", "group-by-attribute", "rename-group", "group-set-operations", "flatten-groups"),
        Folder("Attributes", "read-property", "read-text", "read-attribute", "has-attribute", "attribute-to-value", "rename-attribute", "set-attribute", "default-attribute", "set-placeholder-attribute", "remove-attribute", "hash-files"),
        Folder("Logic", "add", "subtract", "multiply", "divide", "modulo", "min", "max", "abs", "floor", "aggregate"),
        Folder("Conditional", "compare", "split", CheckApplicationNode.Id, SubnetTemplate.SplitByAttributePresencePaletteId, "branch", "contains", "starts-with", "ends-with", "regex-match",
            "template:is-blank", "is-string", "is-number", "is-bool", "and", "or", "not",
            "any-true", "template:all-true", SubnetTemplate.HasFilesPaletteId),
        Folder("String", "build-string", "concat", "regex", "replace-match", "regex-replace", "format-string", "trim-string",
            "template:prepend-text", "template:append-text", "template:trim-whitespace"),
        Folder("JSON", "edit-json", "extract-json-field", "validate-json", "template:edit-json-file", "template:check-json-syntax"),
        Folder("Utilities", "variable", "convert", "run-queue", NullNode.Id, ThrowMessageNode.Id),
        Folder("Loops", ForEachFile, ForEachGroup, ForLoop, OnFailureNode.Id),
        Folder("Subnet", GraphPorts.Input, GraphPorts.Output),
    ];

    internal static NodeDefinition[] Search(string[] terms)
    {
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        var phrase = string.Join(' ', terms);
        var matches = new List<(NodeDefinition Node, int Rank)>();
        foreach (var node in Nodes)
        {
            var rank = MatchRank(node);
            if (rank >= 0)
                matches.Add((node, rank));
        }
        // Stable ordering keeps the catalog's order within each tier.
        return matches.OrderBy(match => match.Rank).Select(match => match.Node).ToArray();

        int MatchRank(NodeDefinition node)
        {
            if (node.Name.Equals(phrase, comparison)) return 0;
            if (node.Name.StartsWith(phrase, comparison)) return 1;
            var nameOnly = true;
            foreach (var term in terms)
            {
                if (node.Name.Contains(term, comparison)) continue;
                if (!node.Description.Contains(term, comparison)) return -1;
                nameOnly = false;
            }
            return nameOnly ? 2 : 3;
        }
    }

    private static PaletteFolder Folder(string name, params string[] ids) => new(name, ids.Select(id => ById[id]).ToArray());
    private static PaletteFolder MediaFolder(string name, params string[] ids) => Folder(name, ids.Select(id => "template:" + id).ToArray());
}
