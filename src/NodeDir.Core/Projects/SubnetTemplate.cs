namespace NodeDir.Core;

public static class SubnetTemplate
{
    public const string MoveTemplateId = "move";
    public const string MovePaletteId = "template:" + MoveTemplateId;
    public const string HasFilesTemplateId = "has-files";
    public const string HasFilesPaletteId = "template:" + HasFilesTemplateId;
    public static NodeDefinition MovePaletteEntry { get; } = new(MovePaletteId, "Move", "Move files using an editable subnet",
        null, PortType.Files, [], _ => throw new InvalidOperationException("Insert the subnet template first."));

    public static NodeDefinition HasFilesPaletteEntry { get; } = new(HasFilesPaletteId, "Has Files", "Check whether a file selection is nonempty",
        PortType.Files, PortType.Boolean, [], _ => throw new InvalidOperationException("Insert the subnet template first."));

    public static SavedNode Move() => Load("Move");
    public static SavedNode HasFiles() => Load("HasFiles");

    private static SavedNode Load(string resourceId)
    {
        using var resource = typeof(SubnetTemplate).Assembly.GetManifestResourceStream($"NodeDir.{resourceId}.ndir")
            ?? throw new InvalidOperationException($"The {resourceId} subnet template is missing.");
        using var reader = new StreamReader(resource);
        return ProjectFile.Parse(reader.ReadToEnd()).Graph.Nodes.Single();
    }
}
