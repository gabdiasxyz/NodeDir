using System.Text.RegularExpressions;

namespace NodeDir.Core;

internal static class RegexReplaceNode
{
    internal const string Id = "regex-replace", Replacement = "replacement";

    public static NodeDefinition Definition { get; } = new NodeDefinition(Id, "Regex Replace",
        "Substitute all .NET regex matches. Use $1 or ${name} for captures and $$ for a literal dollar sign.",
        null, PortType.String, [ValueOperation.Operand("value", "TEXT", PortType.String) with { Multiline = true },
            new("pattern", "PATTERN", PortType.String, ".+"),
            new(Replacement, "REPLACEMENT", PortType.String, "", Multiline: true)], Evaluate)
    { RowSequenceExpressions = new HashSet<string> { Replacement } };

    private static NodeResult Evaluate(NodeContext context)
    {
        var pattern = RegexNode.ReadPattern(context);
        var parts = context.StringTemplates.GetValueOrDefault(Replacement);
        return ValueOperation.Apply(context, ["value"], (values, number, row) =>
        {
            try
            {
                var regex = pattern(number, row);
                return parts is null
                    ? regex.Replace((string)values[0], context.Value(Replacement))
                    : ParameterReferences.Replace(regex, (string)values[0], parts, number, context.CancellationToken, row);
            }
            catch (RegexMatchTimeoutException) { throw new FormatException("The regular expression took too long to match."); }
        }, placeholderErrorWarning: "The regular expression took too long to match some placeholder values.");
    }
}