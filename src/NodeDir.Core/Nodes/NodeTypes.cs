namespace NodeDir.Core;

internal static class NodeTypes
{
    public static IReadOnlyList<string> Choices { get; } = Array.AsReadOnly(new[] { "String", "Number", "Boolean" });

    public static NodeParameter Selector(string id, string label) =>
        new(id, label, PortType.String, "String", Connectable: false, Choices: Choices);

    public static PortType Selected(IReadOnlyDictionary<string, string> parameters, string id, string fallback = "String") =>
        parameters.GetValueOrDefault(id, fallback) switch
        {
            "Number" => PortType.Number,
            "Boolean" => PortType.Boolean,
            _ => PortType.String
        };
}
