namespace NodeDir.Core;

internal static class NullNode
{
    public const string Id = "null";

    public static NodeDefinition Definition { get; } = new(Id, "Null", "Pass the connected value or selection through unchanged",
        null, PortType.String, [], Evaluate,
        PrimaryInput: new("input", "Input", PortType.String, AcceptsAnyType: true),
        PrimaryOutput: new("result", "Result", PortType.String))
    { ForwardsInput = true };

    private static NodeResult Evaluate(NodeContext context) => context.Input is { } input
        ? input.AsSelection().WithoutNotice() with { Warning = null, SelectionEpoch = context.FileSelectionEpoch }
        : new([], "Connect an input to Null.");
}
