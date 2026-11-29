using System.Text.RegularExpressions;

namespace NodeDir.Core;

internal static class RegexNode
{
    public static NodeDefinition Definition { get; } = new("regex", "Regex", "Extract a named or numbered capture (0 for the full match)",
        null, PortType.String, [ValueOperation.Operand("value", "TEXT", PortType.String),
            new("pattern", "PATTERN", PortType.String, ".+"), new("group", "CAPTURE GROUP", PortType.String, "0")], Evaluate);

    private static NodeResult Evaluate(NodeContext context)
    {
        Regex regex;
        try { regex = new(context.Value("pattern"), RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200)); }
        catch (ArgumentException) { return new([], "Invalid regular expression."); }
        var group = regex.GroupNumberFromName(context.Value("group").Trim());
        if (group < 0)
            return new([], "Enter a capture group defined by the pattern, or 0 for the full match.");
        return ValueOperation.Apply(context, ["value"], values =>
        {
            try
            {
                var capture = regex.Match((string)values[0]).Groups[group];
                return capture.Success ? capture.Value : null;
            }
            catch (RegexMatchTimeoutException) { throw new FormatException("The regular expression took too long to match."); }
        });
    }
}
