namespace NodeDir.Core;

public static class SubnetTemplate
{
    public const string MoveTemplateId = "move";
    public const string MovePaletteId = "template:" + MoveTemplateId;
    public const string HasFilesTemplateId = "has-files";
    public const string HasFilesPaletteId = "template:" + HasFilesTemplateId;
    public const string SplitByAttributePresencePaletteId = "template:split-by-attribute-presence";
    public const string FindDuplicatesTemplateId = "find-duplicates";
    public const string FindDuplicatesPaletteId = "template:" + FindDuplicatesTemplateId;
    public const string GoRecursiveTemplateId = "go-recursive";
    public const string GoRecursivePaletteId = "template:" + GoRecursiveTemplateId;

    public const string OpenFilesByExtensionPaletteId = "template:open-files-by-extension";
    public const string OpenFirstFilePaletteId = "template:open-first-file";
    public const string FilterByNamePaletteId = "template:filter-by-name";
    public const string FilterBySizePaletteId = "template:filter-by-size";
    public const string FilterByTextPaletteId = "template:filter-by-text";

    public static NodeDefinition MovePaletteEntry { get; } = new(MovePaletteId, "Move", "Move files using an editable subnet",
        null, PortType.Files, [], _ => throw new InvalidOperationException("Insert the subnet template first."));

    public static NodeDefinition HasFilesPaletteEntry { get; } = new(HasFilesPaletteId, "Has Files", "Check whether a file selection is nonempty",
        PortType.Files, PortType.Boolean, [], _ => throw new InvalidOperationException("Insert the subnet template first."));

    public static NodeDefinition FindDuplicatesPaletteEntry { get; } = new(FindDuplicatesPaletteId, "Find Duplicates", "Select copies with identical file contents without deleting anything",
        PortType.Files, PortType.Files, [], _ => throw new InvalidOperationException("Insert the subnet template first."));

    public static NodeDefinition GoRecursivePaletteEntry { get; } = new(GoRecursivePaletteId, "Go Recursive", "Read files from a local folder up to a maximum subfolder depth",
        null, PortType.Files, [], _ => throw new InvalidOperationException("Insert the subnet template first."));

    private sealed record Template(NodeDefinition Entry, string Resource);
    private static readonly Dictionary<string, Template> Templates = new[]
    {
        new Template(MovePaletteEntry, "move"),

        new Template(new(OpenFilesByExtensionPaletteId, "Open Files by Extension", "Hand off files with one extension, such as .pdf, to a local application",
            PortType.Files, PortType.Files, [], _ => throw new InvalidOperationException("Insert the subnet template first.")), "open-files-by-extension"),
        new Template(new(OpenFirstFilePaletteId, "Open First File", "Hand off only the first file in the selection to a local application",
            PortType.Files, PortType.Files, [], _ => throw new InvalidOperationException("Insert the subnet template first.")), "open-first-file"),
        new Template(HasFilesPaletteEntry, "has-files"),
        new Template(new(SplitByAttributePresencePaletteId, "Split by Attribute Presence", "Separate files with a named attribute from those without it",
            PortType.Files, PortType.Files, [], _ => throw new InvalidOperationException("Insert the subnet template first.")), "split-by-attribute-presence"),
        new Template(FindDuplicatesPaletteEntry, "find-duplicates"),
        new Template(GoRecursivePaletteEntry, "go-recursive"),
        FileFilter(FilterByNamePaletteId, "Filter by Name", "Match a literal substring in the normalized filename (including extension), ignoring case"),
        FileFilter(FilterBySizePaletteId, "Filter by Size", "Match files at or above the minimum size in bytes; missing sizes go to Unmatched"),
        FileFilter(FilterByTextPaletteId, "Filter by Text", "Match a literal substring in file contents, ignoring case; unreadable files go to Unmatched"),
        Condition("is-blank", "Is Blank", "Check whether text is empty or contains only whitespace", "is-blank"),
        Condition("all-true", "All True", "Return one Boolean: false if any real value is false; true for an empty list", "all-true"),
        Text("prepend-text", "Prepend Text", "Add a prefix before each text value", "prepend-text"),
        Text("append-text", "Append Text", "Add a suffix after each text value", "append-text"),
        Text("trim-whitespace", "Trim Whitespace", "Remove whitespace at the start and end only", "trim-whitespace"),
        new Template(new("template:edit-json-file", "Edit JSON File", "Replace an existing JSON field and overwrite the selected files only on Run",
            PortType.Files, PortType.Files, [], _ => throw new InvalidOperationException("Insert the subnet template first.")), "edit-json-file"),
        new Template(new("template:check-json-syntax", "Check JSON Syntax", "Separate well-formed JSON files from malformed files without writing",
            PortType.Files, PortType.Files, [], _ => throw new InvalidOperationException("Insert the subnet template first.")), "check-json-syntax")
    }.ToDictionary(template => template.Entry.Id);

    internal static IEnumerable<NodeDefinition> PaletteEntries => Templates.Values.Select(template => template.Entry);
    internal static bool IsPaletteEntry(string id) => Templates.ContainsKey(id);
    internal static SavedNode Instantiate(string id) => Load(Templates[id].Resource);
    internal static string? PaletteIconId(string? templateId) => templateId is not null && IsPaletteEntry("template:" + templateId)
        ? "template:" + templateId : null;

    private static Template Condition(string id, string name, string description, string resource) =>
        new(new("template:" + id, name, description, null, PortType.Boolean, [],
            _ => throw new InvalidOperationException("Insert the subnet template first.")), resource);

    private static Template Text(string id, string name, string description, string resource) =>
        new(new("template:" + id, name, description, null, PortType.String, [],
            _ => throw new InvalidOperationException("Insert the subnet template first.")), resource);

    private static Template FileFilter(string paletteId, string name, string description) =>
        new(new(paletteId, name, description, PortType.Files, PortType.Files, [],
            _ => throw new InvalidOperationException("Insert the subnet template first.")), paletteId["template:".Length..]);

    public static SavedNode Move() => Load("move");
    public static SavedNode HasFiles() => Load("has-files");
    public static SavedNode FindDuplicates() => Load("find-duplicates");
    public static SavedNode GoRecursive() => Load("go-recursive");

    private static SavedNode Load(string resourceId)
    {
        using var resource = typeof(SubnetTemplate).Assembly.GetManifestResourceStream($"NodeDir.{resourceId}.ndir")
            ?? throw new InvalidOperationException($"The {resourceId} subnet template is missing.");
        using var reader = new StreamReader(resource);
        return ProjectFile.Parse(reader.ReadToEnd()).Graph.Nodes.Single();
    }
}
