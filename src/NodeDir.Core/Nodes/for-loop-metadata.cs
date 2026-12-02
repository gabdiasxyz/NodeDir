namespace NodeDir.Core;

internal static class ForLoopMetadataNode
{
    public const string Id = "for-loop-metadata";

    public static NodeDefinition Definition { get; } = ForEachMetadataNode.Definition with
    {
        Id = Id, Name = "For Loop Metadata", Description = "Zero-based Index, Total iterations and an empty Name"
    };
}
