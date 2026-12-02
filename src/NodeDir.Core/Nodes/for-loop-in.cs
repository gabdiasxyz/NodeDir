namespace NodeDir.Core;

internal static class ForLoopInNode
{
    public const string Id = "for-loop-in", Value = "value", Iterations = "iterations";

    internal static bool IsValuePort(string kind, string port) => kind == Id && port == Value;

    internal static bool TryCount(SavedNode node, out int count) =>
        TypedValue.TryIndex(node.Parameters.GetValueOrDefault(Iterations, "1"), out count);

    public static NodeDefinition Definition { get; } = new(Id, "For Loop In", "Repeat with the same optional input; provide the previous successful result separately",
        null, PortType.String, [new(Value, "VALUE", PortType.String, "", AcceptsSeries: true, Optional: true, AcceptsAnyValueType: true),
            new(Iterations, "ITERATIONS", PortType.Number, "1", Connectable: false, Optional: true)],
        ForEachInNode.RequiresScope, PrimaryOutput: new(ForEachInNode.Item, "Item", PortType.String),
        ExtraOutputs: [new(ForEachInNode.Previous, "Previous", PortType.String)]);
}
