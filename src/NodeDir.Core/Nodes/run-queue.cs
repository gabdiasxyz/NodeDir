namespace NodeDir.Core;

internal static class RunQueueNode
{
    public const string Id = "run-queue";
    public const string OrderParameter = "value";

    public static NodeDefinition Definition { get; } = new(Id, "RunQueue", "Run Queue",
        "Run this file branch in ascending queue order",
        PortType.Files, PortType.Files, [new(OrderParameter, "QUEUE ORDER", PortType.Integer, "0", Connectable: false)], Evaluate);

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.Input is not { } input)
            return new([], "Connect a file selection to Run Queue.");
        // Forward the selection, not the upstream node's effects or diagnostics.
        return new(input.Files) { PlannedFiles = input.PlannedFiles };
    }
}
