namespace NodeDir.Core;

internal static class ForEachMetadataNode
{
    public const string Id = "for-each-metadata", Index = "index", Total = "total", Name = "name";

    public static NodeDefinition Definition { get; } = new(Id, "For Each Metadata", "Zero-based Index, Total iterations and current item Name",
        null, PortType.Number, [], ForEachInNode.RequiresScope, PrimaryOutput: new(Index, "Index", PortType.Number),
        ExtraOutputs: [new(Total, "Total", PortType.Number), new(Name, "Name", PortType.String)]);
}
