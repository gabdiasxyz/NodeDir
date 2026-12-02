namespace NodeDir.Core;

internal static class ForLoopOutNode
{
    public const string Id = "for-loop-out";

    public static NodeDefinition Definition { get; } = new(Id, "For Loop Out", "Optionally return the last successful result; leave Result unwired for effects only",
        PortType.String, PortType.String, [], ForEachInNode.RequiresScope,
        PrimaryInput: new(ForEachOutNode.Result, "Result", PortType.String),
        PrimaryOutput: new(ForEachOutNode.Result, "Result", PortType.String),
        ExtraOutputs: [new(ForEachOutNode.Failures, "Failures", PortType.IterationFailures)]);
}
