namespace NodeDir.Core;

internal static class ThrowMessageNode
{
    public const string Id = "throw-message";
    private const string Severity = "severity", Message = "message";

    public static NodeDefinition Definition { get; } = new(Id, "Throw Message", "Report a message, warning or error without changing the input",
        null, PortType.String,
        [new(Severity, "SEVERITY", PortType.Number, "0", Choices: Array.AsReadOnly(new[] { "Message", "Warning", "Error" })),
         new(Message, "MESSAGE", PortType.String, "")], Evaluate,
        PrimaryInput: new("input", "Input", PortType.String, AcceptsAnyType: true),
        PrimaryOutput: new("result", "Result", PortType.String))
    { ForwardsInput = true, ReportsNotice = true };

    private static NodeResult Evaluate(NodeContext context)
    {
        var severity = (NoticeSeverity)Definition.Parameters[0].ChoiceIndex(context.Value(Severity));
        var input = context.Input?.AsSelection() ?? new NodeResult([]);
        return input with
        {
            Notice = new(severity, context.Value(Message)),
            SelectionEpoch = context.FileSelectionEpoch
        };
    }
}
