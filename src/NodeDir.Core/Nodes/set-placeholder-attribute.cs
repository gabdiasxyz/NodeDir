namespace NodeDir.Core;

internal static class SetPlaceholderAttributeNode
{
    public static NodeDefinition Definition { get; } = new("set-placeholder-attribute", "Set Placeholder Attribute",
        "Attach a typed value to Watch Folder placeholders in Preview only", PortType.Files, PortType.Files,
        SetAttributeNode.Parameters, context => SetAttributeNode.Evaluate(context, samplesOnly: true))
    { PreviewOnlyParameters = true, FileRowTemplates = SetAttributeNode.FileRowTemplates };
}
