namespace NodeDir.Core;

internal static class CompareNode
{
    internal const string Id = "compare";
    private const string Type = "type", Condition = "condition", DefaultCondition = "InputA == InputB";

    public static NodeDefinition Definition { get; } = new NodeDefinition(Id, "Compare",
        "Evaluate an NCalc condition with typed InputA and InputB, e.g. InputA >= 1 and InputA < 10. Text ignores case.",
        null, PortType.Boolean, [NodeTypes.Selector(Type, "TYPE") with { DefaultValue = "Number", Optional = true },
            Operand(ValueOperation.Left, "INPUT A"), Operand(ValueOperation.Right, "INPUT B"),
            new(Condition, "CONDITION", PortType.String, DefaultCondition, Connectable: false, Optional: true)], Evaluate)
    {
        ReferencedInputs = parameters =>
        {
            try { return Inputs(NativeExpression.Parse(parameters.GetValueOrDefault(Condition, DefaultCondition))); }
            catch (FormatException) { return []; } // Diagnose at runtime if the node is demanded.
        }
    };

    private static NodeParameter Operand(string id, string label) =>
        ValueOperation.Operand(id, label, PortType.Number) with { TypeSelector = Type };

    private static NodeResult Evaluate(NodeContext context)
    {
        var expression = NativeExpression.Parse(context.Value(Condition), context.CancellationToken);
        var ids = Inputs(expression);
        var attribute = expression.Names.FirstOrDefault(name => name is not ("InputA" or "InputB"));
        return ValueOperation.Apply(context, ids, (values, _, row) =>
        {
            if (row is null && attribute is not null)
                throw new FormatException($"Unknown Compare operand [{attribute}]. Use InputA or InputB, or attach the attribute to an unambiguous file row.");
            return expression.EvaluateBoolean(name => name switch
            {
                "InputA" => values[0],
                "InputB" => values[^1],
                _ => ExpressionReferences.ReadAttribute(name, row)
            }, context.CancellationToken);
        });
    }

    // Keep Input A first when both sides are wired, even if the expression starts with B.
    private static string[] Inputs(NativeExpression expression) =>
        new[] { ("InputA", ValueOperation.Left), ("InputB", ValueOperation.Right) }
            .Where(operand => expression.Names.Contains(operand.Item1)).Select(operand => operand.Item2).ToArray();
}
