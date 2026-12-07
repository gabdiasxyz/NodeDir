using System.Text;
using static NodeDir.Core.ParameterReferences;

namespace NodeDir.Core;

// Parse only authored characters. Slots carry template parts as data, never as tokens.
internal sealed class StringExpression
{
    private const int MaxLength = 4096, MaxTokens = 256, MaxDepth = 32;
    internal const int MaxValueLength = 65536;
    internal readonly record struct Program(StringExpression Expression, Part[][] Arguments, PortType?[]? ArgumentTypes = null);
    private readonly record struct Instruction(string? Operator = null, IComparable? Literal = null, int Slot = -1);
    private readonly record struct Operand(IComparable Value, string? Raw = null)
    {
        internal string Text => Raw ?? TypedValue.Format(Value);
    }

    private readonly List<Instruction> _instructions = [];
    private string? _error;

    internal static (int End, Program Program) Parse(string text, int start)
    {
        var expression = new StringExpression();
        var arguments = new List<Part[]>();
        var position = start + 2;
        try
        {
            Read(0, 0);
            SkipSpace();
            if (Peek() != ')') throw Error("expected ')' or an operator");
            return (position + 1, new(expression, arguments.ToArray()));
        }
        catch (FormatException error)
        {
            expression._error = error.Message;
            return (text.Length, new(expression, arguments.ToArray()));
        }

        void Emit(Instruction item)
        {
            if (expression._instructions.Count >= MaxTokens) throw Error($"more than {MaxTokens} instructions");
            expression._instructions.Add(item);
        }

        void Read(int minimum, int depth)
        {
            if (depth >= MaxDepth) throw Error($"nesting exceeds {MaxDepth} levels");
            SkipSpace();
            var c = Peek();
            if (c is '+' or '-')
            {
                position++;
                Read(5, depth + 1);
                Emit(new("u" + c));
            }
            else if (c == '(')
            {
                position++;
                Read(0, depth + 1);
                SkipSpace();
                if (Peek() != ')') throw Error("expected ')' after group");
                position++;
            }
            else if (c is '\'' or '"')
            {
                position++;
                var literal = new StringBuilder();
                while (Peek() != c)
                {
                    if (position >= text.Length) throw Error("unterminated quoted string");
                    var next = text[position++];
                    if (next == '\\')
                    {
                        if (position >= text.Length) throw Error("unterminated quoted string");
                        next = Peek() switch
                        {
                            '\\' or '\'' or '"' => text[position], 'n' => '\n', 'r' => '\r', 't' => '\t',
                            _ => throw Error("unknown quoted-string escape")
                        };
                        position++;
                    }
                    literal.Append(next);
                }
                position++;
                Emit(new(Literal: literal.ToString()));
            }
            else if (c == '{')
            {
                var beginning = ++position;
                var sequence = Peek() == '#';
                while (sequence ? Peek() == '#' : char.IsAsciiLetterOrDigit(Peek())) position++;
                if (position == beginning || Peek() != '}') throw Error("expected a parameter reference or sequence mask");
                Emit(new(Slot: arguments.Count));
                arguments.Add([new(sequence ? PartKind.Sequence : PartKind.Reference, text[beginning..position])]);
                position++;
            }
            else if (char.IsAsciiDigit(c) || c == '.' && char.IsAsciiDigit(Peek(1)))
            {
                var beginning = position;
                Digits();
                if (Peek() == '.' && Peek(1) != '.') { position++; Digits(); }
                if (Peek() is 'e' or 'E')
                {
                    position++;
                    if (Peek() is '+' or '-') position++;
                    Digits();
                }
                if (!TypedValue.TryNumber(text[beginning..position], out var number)) throw Error("invalid number");
                Emit(new(Literal: number));
            }
            else if (char.IsAsciiLetter(c))
            {
                var beginning = position;
                while (char.IsAsciiLetterOrDigit(Peek())) position++;
                if (!bool.TryParse(text[beginning..position], out var flag)) throw Error("expected a literal or a {Parameter} reference");
                Emit(new(Literal: flag));
            }
            else throw Error("expected a literal, a {Parameter} reference, or a group");

            while (true)
            {
                SkipSpace();
                var op = (Peek(), Peek(1)) switch
                {
                    ('.', '.') => "..", ('=', '=') => "==", ('!', '=') or ('~', '=') => "!=",
                    ('<', '=') => "<=", ('>', '=') => ">=",
                    ('+' or '-' or '*' or '/' or '%' or '<' or '>', _) => text[position].ToString(),
                    _ => ""
                };
                var precedence = op switch
                {
                    "==" or "!=" or "<" or "<=" or ">" or ">=" => 1,
                    ".." => 2, "+" or "-" => 3, "*" or "/" or "%" => 4, _ => -1
                };
                if (precedence < minimum) break;
                position += op.Length;
                Read(precedence + (op == ".." ? 0 : 1), depth + 1);
                Emit(new(op));
            }
        }

        void Digits() { while (char.IsAsciiDigit(Peek())) position++; }
        void SkipSpace() { while (char.IsWhiteSpace(Peek())) position++; }
        char Peek(int offset = 0)
        {
            if (position - start > MaxLength) throw Error($"longer than {MaxLength} characters");
            return position + offset < text.Length ? text[position + offset] : '\0';
        }
        FormatException Error(string message) => new($"String expression at character {position + 1}: {message}.");
    }

    internal string Evaluate(Func<int, string> argument, PortType?[]? argumentTypes)
    {
        if (_error is not null) throw new FormatException(_error);
        var values = new Operand[_instructions.Count];
        var count = 0;
        try
        {
            foreach (var item in _instructions)
            {
                if (item.Operator is not { } op)
                {
                    values[count++] = item.Literal is { } literal ? new(literal) :
                        ReadArgument(argument(item.Slot), argumentTypes?[item.Slot]);
                    continue;
                }
                var right = values[--count];
                if (op is "u+" or "u-")
                    values[count] = new(op == "u+" ? Number(right) : -Number(right));
                else
                {
                    count--;
                    values[count] = new(Binary(values[count], op, right));
                }
                count++;
            }
            return CheckLength(values[0].Text);
        }
        catch (ArithmeticException error)
        {
            throw new FormatException(error is DivideByZeroException ? "String expression cannot divide by zero." :
                "String expression number is out of range.", error);
        }
    }

    private static Operand ReadArgument(string text, PortType? type)
    {
        CheckLength(text);
        return type switch
        {
            PortType.String => new(text, text),
            PortType.Number or PortType.Boolean => new(TypedValue.Parse(text, type.Value)),
            _ => new(TypedValue.TryNumber(text, out var number) ? number : text, text)
        };
    }

    // Arithmetic may explicitly coerce referenced text; comparison respects the declared type.
    private static decimal Number(Operand operand) => operand.Value is decimal number ? number :
        operand.Raw is { } raw && TypedValue.TryNumber(raw, out var parsed) ? parsed :
        throw new FormatException("String expression arithmetic requires numbers.");

    private static string CheckLength(string value) => value.Length <= MaxValueLength ? value :
        throw new FormatException($"String expression value exceeds {MaxValueLength} characters.");

    private static IComparable Binary(Operand left, string op, Operand right)
    {
        if (op == "..") return CheckLength(left.Text + right.Text);
        if (op is "==" or "!=") return left.Value.Equals(right.Value) == (op == "==");
        if (op is "<" or "<=" or ">" or ">=")
        {
            var order = (left.Value, right.Value) switch
            {
                (decimal a, decimal b) => a.CompareTo(b), (string a, string b) => StringComparer.Ordinal.Compare(a, b),
                _ => throw new FormatException("String expression ordering requires two numbers or two strings.")
            };
            return op switch { "<" => order < 0, "<=" => order <= 0, ">" => order > 0, _ => order >= 0 };
        }
        var first = Number(left);
        var second = Number(right);
        return op switch { "+" => first + second, "-" => first - second, "*" => first * second, "/" => first / second, _ => first % second };
    }
}
