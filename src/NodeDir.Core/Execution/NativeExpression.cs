using System.Globalization;
using NCalc;
using NCalc.Exceptions;
using NCalc.Helpers;
using NCalc.Visitors;

namespace NodeDir.Core;

// NCalc owns the grammar and evaluation. This adapter bounds authored programs
// and accepts only primitive NodeDir data, never expressions as parameter values.
internal sealed class NativeExpression
{
    private const int MaxSource = 4096, MaxDepth = 32, MaxNodes = 256, MaxFragments = 512;
    internal const int MaxValueLength = 65536;
    private const long MaxPatternWork = 4 * 1024 * 1024;
    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;
    private static readonly ExpressionConfiguration TextOptions = ExpressionOptions.NoCache | ExpressionOptions.DecimalAsDefault |
        ExpressionOptions.OverflowProtection | ExpressionOptions.OrdinalStringComparer | ExpressionOptions.NoStringTypeCoercion;
    private static readonly ExpressionConfiguration ConditionOptions = new(TextOptions.Parsing, new()
    {
        Math = TextOptions.Evaluation.Math,
        NoStringTypeCoercion = true,
        StringComparer = StringComparer.OrdinalIgnoreCase
    }, cacheEnabled: false);

    private readonly LogicalExpression _tree;
    internal IReadOnlyList<string> Names { get; }

    private NativeExpression(LogicalExpression tree)
    {
        _tree = tree;
        var remaining = MaxNodes;
        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        Visit(tree, 1);
        Names = names.ToArray();

        void Visit(LogicalExpression item, int depth)
        {
            if (depth > MaxDepth) throw DepthError();
            if (--remaining < 0) throw new FormatException($"Expression exceeds {MaxNodes} syntax nodes.");
            switch (item)
            {
                case Identifier identifier when seen.Add(identifier.Name): names.Add(identifier.Name); break;
                case UnaryExpression unary: Visit(unary.Expression, depth + 1); break;
                case BinaryExpression binary:
                    Visit(binary.LeftExpression, depth + 1);
                    Visit(binary.RightExpression, depth + 1);
                    break;
                case TernaryExpression ternary:
                    Visit(ternary.LeftExpression, depth + 1);
                    Visit(ternary.MiddleExpression, depth + 1);
                    Visit(ternary.RightExpression, depth + 1);
                    break;
                case Function function: Visit(function.Parameters, depth + 1); break;
                case LogicalExpressionList list:
                    foreach (var child in list) Visit(child, depth + 1);
                    break;
            }
        }
    }

    internal static NativeExpression Parse(string source, CancellationToken token = default)
    {
        Boundary(source, 0, template: false);
        return Parse(source.AsSpan(), token);
    }

    internal static NativeExpression Parse(ReadOnlySpan<char> source, CancellationToken token = default)
    {
        try { return new(LogicalExpressionParser.Parse(source.ToString(), TextOptions.Parsing, Culture, token)); }
        catch (Exception error) when (error is NCalcException or ArithmeticException or ArgumentException or FormatException)
        { throw new FormatException($"Invalid NCalc expression: {error.Message}", error); }
    }

    // Find the end of the outer template, ignoring parentheses in NCalc's quoted
    // strings and delimited names/literals. The coarse fragment budget bounds parser
    // work before there is an AST; it does not recognize operators or rewrite text.
    internal static int Boundary(string source, int start, bool template)
    {
        if (!template && source.Length > MaxSource)
            throw new FormatException($"Expression exceeds {MaxSource} characters.");
        var depth = 0;
        var fragments = 0;
        var inWord = false;
        var closing = '\0';
        for (var i = start; i < source.Length; i++)
        {
            var c = source[i];
            if (i - start >= MaxSource && !(i - start == MaxSource && template && depth == 0 && closing == '\0' && c == ')'))
                throw new FormatException($"Expression exceeds {MaxSource} characters.");
            if (closing != '\0')
            {
                if (c == '\\' && closing is '\'' or '"' && i + 1 < source.Length) i++;
                else if (c == closing) closing = '\0';
                continue;
            }
            if (c == ')' && depth == 0 && template) return i;
            var word = char.IsLetterOrDigit(c) || c == '_';
            if (!char.IsWhiteSpace(c) && (!word || !inWord) && ++fragments > MaxFragments)
                throw new FormatException($"Expression exceeds {MaxFragments} source fragments.");
            inWord = word;
            closing = c switch { '[' => ']', '{' => '}', '\'' or '"' or '#' => c, _ => '\0' };
            if (c == '(' && ++depth > MaxDepth) throw DepthError();
            if (c != ')') continue;
            if (depth == 0) throw new FormatException("Unexpected ')' in NCalc expression.");
            depth--;
        }
        if (template) throw new FormatException("String expression is missing its closing ')'.");
        return source.Length;
    }

    private static FormatException DepthError() => new($"Expression nesting exceeds {MaxDepth} levels.");

    internal object? Evaluate(Func<string, IComparable?> parameter, CancellationToken token, bool condition = false)
    {
        token.ThrowIfCancellationRequested();
        var expression = new BoundedEvaluation(_tree, condition ? ConditionOptions : TextOptions);
        expression.EvaluateParameter += (name, args) =>
        {
            token.ThrowIfCancellationRequested();
            args.Result = parameter(name);
        };
        expression.EvaluateBinary += args =>
        {
            token.ThrowIfCancellationRequested();
            switch (args.BinaryExpression.Type)
            {
                case BinaryExpressionType.Plus or BinaryExpressionType.Minus or BinaryExpressionType.Times or
                    BinaryExpressionType.Div or BinaryExpressionType.Modulo:
                    var op = args.BinaryExpression.Type;
                    var first = args.LeftValue();
                    var second = args.RightValue();
                    // Keep NCalc's text concatenation with +, including chains that
                    // start with ''. Use an operator such as * to request a number.
                    if (!(op == BinaryExpressionType.Plus && (first is string || second is string)) &&
                        TryDecimalOperand(first, out var a) && TryDecimalOperand(second, out var b))
                    {
                        var math = TextOptions.Evaluation.Math;
                        args.Result = op switch
                        {
                            BinaryExpressionType.Plus => MathHelper.Add(a, b, math, Culture),
                            BinaryExpressionType.Minus => MathHelper.Subtract(a, b, math, Culture),
                            BinaryExpressionType.Times => MathHelper.Multiply(a, b, math, Culture),
                            BinaryExpressionType.Div => MathHelper.Divide(a, b, math, Culture),
                            _ => MathHelper.Modulo(a, b, math, Culture)
                        };
                    }
                    else if (op == BinaryExpressionType.Div &&
                             (second is 0d or 0f || TryDecimalOperand(second, out var divisor) && divisor == 0))
                        throw new DivideByZeroException();
                    else if (op == BinaryExpressionType.Plus &&
                             (long)((first as string)?.Length ?? 0) + ((second as string)?.Length ?? 0) > MaxValueLength)
                        throw ValueLengthError();
                    break;
                case BinaryExpressionType.Equal or BinaryExpressionType.NotEqual or BinaryExpressionType.Greater or
                    BinaryExpressionType.GreaterOrEqual or BinaryExpressionType.Lesser or BinaryExpressionType.LesserOrEqual:
                    var left = args.LeftValue();
                    var right = args.RightValue();
                    if (Family(left) != Family(right))
                    {
                        if (condition) throw new FormatException("Unmatching types");
                        if (args.BinaryExpression.Type is BinaryExpressionType.Equal or BinaryExpressionType.NotEqual)
                            args.Result = args.BinaryExpression.Type == BinaryExpressionType.NotEqual;
                        else throw new FormatException("Expression ordering requires values of matching types.");
                    }
                    break;
                case BinaryExpressionType.Like or BinaryExpressionType.NotLike:
                    var value = Convert.ToString(args.LeftValue(), Culture) ?? "";
                    var pattern = Convert.ToString(args.RightValue(), Culture) ?? "";
                    if ((long)Math.Max(1, value.Length) * Math.Max(1, pattern.Length) > MaxPatternWork)
                        throw new FormatException("Expression LIKE operands exceed the matching work limit.");
                    break;
            }
        };
        try { return BoundOutput(expression.Evaluate(token)); }
        catch (DivideByZeroException error) { throw new FormatException("Expression cannot divide by zero.", error); }
        catch (Exception error) when (error is NCalcException or ArithmeticException or ArgumentException)
        { throw new FormatException($"NCalc expression: {error.Message}", error); }
    }

    internal bool EvaluateBoolean(Func<string, IComparable?> parameter, CancellationToken token) =>
        Evaluate(parameter, token, condition: true) is bool flag ? flag :
            throw new FormatException("The NCalc condition must return a Boolean.");

    private static Type? Family(object? value) => value is int or uint or long or ulong or float or double or decimal
        ? typeof(decimal) : value?.GetType();

    // NCalc parses integral literals as CLR integers even with DecimalAsDefault.
    // Promote before the operation: integer division uses double, and other
    // arithmetic can overflow narrow types before yielding a result.
    private static bool TryDecimalOperand(object? value, out decimal number)
    {
        if (value is string text) return TypedValue.TryNumber(text, out number);
        if (value is decimal or int or long or uint or ulong)
        {
            number = Convert.ToDecimal(value, Culture);
            return true;
        }
        number = default;
        return false;
    }

    private static FormatException ValueLengthError() => new($"Expression value exceeds {MaxValueLength} characters.");

    private static object? BoundOutput(object? value) => value switch
    {
        string text when text.Length > MaxValueLength => throw ValueLengthError(),
        double number when !double.IsFinite(number) => throw new FormatException("Expression number is out of range."),
        _ => value
    };

    private sealed class BoundedEvaluation(LogicalExpression tree, ExpressionConfiguration options)
        : Expression(tree, options, cultureInfo: Culture)
    {
        protected override EvaluationVisitor CreateEvaluationVisitor(ExpressionContext context, CancellationToken cancellationToken = default) =>
            new BoundedVisitor(context, EvaluationOptions, cancellationToken);
    }

    private sealed class BoundedVisitor(ExpressionContext context, ExpressionEvaluationOptions options, CancellationToken token)
        : EvaluationVisitor(context, options, Culture, cancellationToken: token)
    {
        // These selectors forward an existing operand; the final output and any
        // operators which create text still have to pass the expression limits.
        public override object? Visit(BinaryExpression expression) => expression.Type == BinaryExpressionType.Coalesce
            ? base.Visit(expression) : BoundOutput(base.Visit(expression));

        public override object? Visit(UnaryExpression expression)
        {
            if (expression.Type != UnaryExpressionType.Negate)
                return base.Visit(expression);
            var operand = expression.Expression.Accept(this);
            if (TryDecimalOperand(operand, out var number))
                operand = number;
            return EvaluationHelper.Unary(expression, operand, TextOptions.Evaluation, Culture);
        }

        public override object? Visit(Function function)
        {
            CancellationToken.ThrowIfCancellationRequested();
            // EscapeLike can allocate up to twice its input length. Check the
            // original length before calling NCalc's native escaping helper.
            if (function.Identifier.Name == "EscapeLike" && function.Parameters.Count == 1)
            {
                var text = Convert.ToString(function.Parameters[0].Accept(this), Culture) ?? "";
                if (text.Length > MaxValueLength) throw ValueLengthError();
                return BoundOutput(LikeOperatorHelper.EscapeLike(text));
            }
            var result = base.Visit(function);
            return function.Identifier.Name is "if" or "ifs" ? result : BoundOutput(result);
        }
    }
}
