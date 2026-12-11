using static NodeDir.Core.ParameterReferences;

namespace NodeDir.Core;

internal sealed class StringExpression
{
    private const string RowIndex = "Row Index";

    internal readonly record struct Program(StringExpression Expression, Part[][] Arguments, PortType?[]? ArgumentTypes = null);

    private readonly NativeExpression? _expression;
    private readonly string? _error;
    private readonly IReadOnlyDictionary<string, int>? _slots;

    private StringExpression(NativeExpression expression)
    {
        _expression = expression;
        _slots = expression.Names.Select((name, index) => (name, index))
            .ToDictionary(slot => slot.name, slot => slot.index, StringComparer.Ordinal);
    }
    private StringExpression(string error) => _error = error;

    internal static (int End, Program Program) Parse(string text, int start)
    {
        var end = text.Length;
        try
        {
            var close = NativeExpression.Boundary(text, start + 2, template: true);
            end = close + 1;
            var expression = NativeExpression.Parse(text.AsSpan(start + 2, close - start - 2));
            // These slots drive discovery, promotion, occurrence binding, and evaluation.
            var arguments = expression.Names.Select(name => new Part[]
            {
                name == RowIndex ? new(PartKind.Sequence, "#") : new(PartKind.Reference, name)
            }).ToArray();
            return (end, new(new(expression), arguments));
        }
        catch (FormatException error)
        {
            return (end, new(new($"String expression at character {start + 1}: {error.Message}"), []));
        }
    }

    internal string Evaluate(Func<int, IComparable> argument, PortType?[]? argumentTypes, CancellationToken token)
    {
        if (_expression is not { } expression) throw new FormatException(_error);
        var result = expression.Evaluate(name =>
        {
            var index = _slots![name];
            var value = argument(index);
            if (value is not string text) return value;
            if (name == RowIndex) return TypedValue.Parse(text, PortType.Number);
            var type = argumentTypes?[index];
            return type is PortType.Number or PortType.Boolean ? TypedValue.Parse(text, type.Value) : text;
        }, token);
        return result is IComparable value ? TypedValue.Format(value) :
            throw new FormatException("A string expression must return a scalar value.");
    }
}
