using System.Text.RegularExpressions;

namespace NodeDir.Core;

internal static class RegexNode
{
    public static NodeDefinition Definition { get; } = new("regex", "Regex", "Extract a named or numbered capture (0 for the full match)",
        null, PortType.String, [ValueOperation.Operand("value", "TEXT", PortType.String),
            new("pattern", "PATTERN", PortType.String, ".+"), new("group", "CAPTURE GROUP", PortType.String, "0")], Evaluate);

    private static NodeResult Evaluate(NodeContext context)
    {
        var pattern = ReadPattern(context);
        var rowAttributes = context.HasAttributeReferences("pattern") || context.HasAttributeReferences("group");
        var initialGroup = rowAttributes ? -1 : ReadGroup(pattern(0, null), 0, null);
        var varies = context.HasSequence("pattern") || context.HasSequence("group");
        return ValueOperation.Apply(context, ["value"], (values, number, row) =>
        {
            try
            {
                var regex = pattern(number, row);
                var group = rowAttributes || varies && number != 0 ? ReadGroup(regex, number, row) : initialGroup;
                var capture = regex.Match((string)values[0]).Groups[group];
                return capture.Success ? capture.Value : null;
            }
            catch (RegexMatchTimeoutException) { throw new FormatException("The regular expression took too long to match."); }
        });

        int ReadGroup(Regex regex, int number, ExpressionRow? row)
        {
            var group = regex.GroupNumberFromName(context.Value("group", number, row).Trim());
            return group >= 0 ? group : throw new FormatException("Enter a capture group defined by the pattern, or 0 for the full match.");
        }
    }

    internal static Func<int, ExpressionRow?, Regex> ReadPattern(NodeContext context)
    {
        if (context.HasAttributeReferences("pattern")) return (number, row) => Compile(context.Value("pattern", number, row));
        var initial = Compile(context.Value("pattern"));
        return context.HasSequence("pattern") ? (number, _) => number == 0 ? initial : Compile(context.Value("pattern", number)) : (_, _) => initial;

        static Regex Compile(string pattern)
        {
            try { return new(pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200)); }
            catch (ArgumentException error) { throw new FormatException("Invalid regular expression.", error); }
        }
    }
}
