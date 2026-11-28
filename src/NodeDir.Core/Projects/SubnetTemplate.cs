namespace NodeDir.Core;

public static class SubnetTemplate
{
    public const string MoveTemplateId = "move";
    public const string MovePaletteId = "template:" + MoveTemplateId;
    public static NodeDefinition MovePaletteEntry { get; } = new(MovePaletteId, MovePaletteId, "Move", "Move files using an editable subnet",
        null, PortType.Files, [], _ => throw new InvalidOperationException("Insert the subnet template first."));

    public static SavedNode Move()
    {
        using var resource = typeof(SubnetTemplate).Assembly.GetManifestResourceStream("NodeDir.Move.ndir")
            ?? throw new InvalidOperationException("The Move subnet template is missing.");
        using var reader = new StreamReader(resource);
        return ProjectFile.Parse(reader.ReadToEnd()).Graph.Nodes.Single();
    }
}
