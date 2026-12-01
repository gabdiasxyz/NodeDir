using System.Text.RegularExpressions;

namespace NodeDir.Core;

internal static partial class CompareNode
{
    private const string Type = "type", Condition = "condition", DefaultCondition = "InputA == InputB";
    private const string UnmatchingTypes = "Unmatching types";

    public static NodeDefinition Definition { get; } = new NodeDefinition("compare", "Compare",
        "Compare InputA, InputB or typed literals, e.g. InputA != 1. Text ignores case.",
        null, PortType.Boolean, [NodeTypes.Selector(Type, "TYPE") with { DefaultValue = "Number", Optional = true },
            Operand(ValueOperation.Left, "INPUT A"), Operand(ValueOperation.Right, "INPUT B"),
            new(Condition, "CONDITION", PortType.String, DefaultCondition, Connectable: false, Optional: true)], Evaluate)
    {
        ReferencedInputs = parameters => Parse(parameters.GetValueOrDefault(Condition, DefaultCondition))?.Inputs ?? []
    };

    private static NodeParameter Operand(string id, string label) =>
        ValueOperation.Operand(id, label, PortType.Number) with { TypeSelector = Type };

    private static NodeResult Evaluate(NodeContext context)
    {
        var expression = Parse(context.Value(Condition));
        if (expression is null)
            return new([], "Use OPERAND OPERATOR OPERAND. Operators: ==, !=, >, >=, <, <=.");

        var (left, op, right) = expression;
        var type = left.GetPortType(context.ValueTypes);
        if (type != right.GetPortType(context.ValueTypes) || (type != PortType.Boolean && (left.Negated || right.Negated)))
            return new([], UnmatchingTypes);

        var ids = expression.Inputs;
        return ValueOperation.Apply(context, ids, values =>
        {
            var a = left.Resolve(ids, values);
            var b = right.Resolve(ids, values);
            var order = (a, b) switch
            {
                (string x, string y) => StringComparer.OrdinalIgnoreCase.Compare(x, y),
                (decimal x, decimal y) => x.CompareTo(y),
                (bool x, bool y) => x.CompareTo(y),
                _ => throw new FormatException(UnmatchingTypes)
            };
            return op switch
            {
                "==" => order == 0, "!=" => order != 0, "<" => order < 0, "<=" => order <= 0,
                ">" => order > 0, _ => order >= 0
            };
        });
    }

    private static Expression? Parse(string condition)
    {
        var match = ConditionPattern().Match(condition);
        if (!match.Success || ParseOperand(match.Groups[1].Value, match.Groups[2].Value) is not { } left ||
            ParseOperand(match.Groups[4].Value, match.Groups[5].Value) is not { } right)
            return null;
        return new(left, match.Groups[3].Value, right);
    }

    private static Term? ParseOperand(string negation, string token) => token switch
    {
        "InputA" => new(ValueOperation.Left, null, null, negation.Length > 0),
        "InputB" => new(ValueOperation.Right, null, null, negation.Length > 0),
        _ when token[0] is '\'' or '"' => new(null, token[1..^1], PortType.String, negation.Length > 0),
        _ when TypedValue.TryNumber(token, out var number) => new(null, number, PortType.Number, negation.Length > 0),
        _ when bool.TryParse(token, out var flag) => new(null, flag, PortType.Boolean, negation.Length > 0),
        _ => null
    };

    private const string OperandPattern = "(!?)\\s*(\"[^\"\\r\\n]*\"|'[^'\\r\\n]*'|[A-Za-z0-9.+-]+)";
    [GeneratedRegex(@"\A\s*" + OperandPattern + @"\s*(==|!=|<=|>=|<|>)\s*" + OperandPattern + @"\s*\z", RegexOptions.NonBacktracking)]
    private static partial Regex ConditionPattern();

    private sealed record Expression(Term Left, string Operator, Term Right)
    {
        // Keep Input A as the first series source when both sides are wired, even if the expression starts with B.
        public string[] Inputs { get; } = new[] { ValueOperation.Left, ValueOperation.Right }
            .Where(id => Left.Input == id || Right.Input == id).ToArray();
    }

    private readonly record struct Term(string? Input, IComparable? Literal, PortType? LiteralType, bool Negated)
    {
        public PortType GetPortType(IReadOnlyDictionary<string, PortType> types) => LiteralType ?? types[Input!];

        public IComparable Resolve(string[] ids, IComparable[] values)
        {
            var value = Input is null ? Literal! : values[Array.IndexOf(ids, Input)];
            return !Negated ? value : value is bool flag ? !flag : throw new FormatException(UnmatchingTypes);
        }
    }
}
