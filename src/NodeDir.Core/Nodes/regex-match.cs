using System.Text.RegularExpressions;

namespace NodeDir.Core;

internal static class RegexMatchNode
{
    public static NodeDefinition Definition { get; } = new("regex-match", "Regex Match", "Check whether text matches a .NET regular expression",
        null, PortType.Boolean, [ValueOperation.Operand("value", "TEXT", PortType.String), new("pattern", "PATTERN", PortType.String, ".+")], Evaluate);

    private static NodeResult Evaluate(NodeContext context)
    {
        Regex regex;
        try { regex = new(context.Value("pattern"), RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200)); }
        catch (ArgumentException) { return new([], "Invalid regular expression."); }
        return ValueOperation.Apply(context, ["value"], values =>
        {
            try { return regex.IsMatch((string)values[0]); }
            catch (RegexMatchTimeoutException) { throw new FormatException("The regular expression took too long to match."); }
        }, placeholderErrorWarning: "The regular expression took too long to match some placeholder values.");
    }
}
