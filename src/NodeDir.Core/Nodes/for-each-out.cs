namespace NodeDir.Core;

internal static class ForEachOutNode
{
    public const string Id = "for-each-out", Result = "result", Failures = "failures", Mode = "mode";

    public static NodeDefinition Definition { get; } = new(Id, "For Each Out", "Collect successful iterations or return the last successful feedback result",
        PortType.Files, PortType.Files, [ForEachInNode.Kind, new(Mode, "MODE", PortType.String, "Collect", Connectable: false,
            Choices: Array.AsReadOnly(new[] { "Collect", "Feedback" }), Optional: true)], ForEachInNode.RequiresScope,
        PrimaryInput: new(Result, "Result", PortType.Files, ResolveType: ForEachInNode.SelectionType),
        PrimaryOutput: new(Result, "Result", PortType.Files, ResolveType: ForEachInNode.SelectionType),
        ExtraOutputs: [new(Failures, "Failures", PortType.IterationFailures)]);
}
