using System.Text.RegularExpressions;

namespace NodeDir.Core;

internal static class RegexReplaceNode
{
    public static NodeDefinition Definition { get; } = new("regex-replace", "Regex Replace",
        "Substitute all .NET regex matches. Use $1 or ${name} for captures and $$ for a literal dollar sign.",
        null, PortType.String, [ValueOperation.Operand("value", "TEXT", PortType.String) with { Multiline = true },
            new("pattern", "PATTERN", PortType.String, ".+"),
            new("replacement", "REPLACEMENT", PortType.String, "", Multiline: true)], Evaluate);

    private static NodeResult Evaluate(NodeContext context)
    {
        var pattern = RegexNode.ReadPattern(context);
        var replacement = context.Value("replacement");
        var parts = context.StringTemplates.GetValueOrDefault("replacement");
        return ValueOperation.Apply(context, ["value"], (values, number) =>
        {
            try
            {
                var regex = pattern(number);
                return parts is null ? regex.Replace((string)values[0], replacement) : ParameterReferences.Replace(regex, (string)values[0], parts, number, context.CancellationToken);
            }
            catch (RegexMatchTimeoutException) { throw new FormatException("The regular expression took too long to match."); }
        }, placeholderErrorWarning: "The regular expression took too long to match some placeholder values.");
    }
}