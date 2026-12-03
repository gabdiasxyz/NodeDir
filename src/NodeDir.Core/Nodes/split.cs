using System.Globalization;
using System.Text.RegularExpressions;

namespace NodeDir.Core;

internal static class SplitNode
{
    public const string Matched = "matched", Unmatched = "unmatched";

    public static NodeDefinition Definition { get; } = new("split", "Split", "Partition by a named attribute; placeholders can also use basic path properties",
        PortType.Files, PortType.Files, [new("value", "CONDITION", PortType.String, "")], Evaluate,
        PrimaryOutput: new(Matched, "Matched", PortType.Files), ExtraOutputs: [new(Unmatched, "Unmatched", PortType.Files)]);

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.Input is null)
            return new([], "Connect a file list to Split.");
        var parts = context.Value("value").Trim().Split((char[]?)null, 3, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts is not [var property, var op, var value] || op is not ("==" or "!=" or ">" or ">=" or "<" or "<=" or "contains" or "matches"))
            return new([], "Use PROPERTY OPERATOR VALUE. Operators: ==, !=, >, >=, <, <=, contains, matches.");
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
            value = value[1..^1];

        var input = context.Input;
        var rows = context.ReadFileRows();
        var hasRealAttribute = input.HasRealAttribute(property);
        var intrinsic = PlaceholderFile.SupportsPathProperty(property);
        var hasSamples = rows.Any(input.IsPlaceholderAt);
        var unknown = $"Unknown file attribute: {property}. Define it upstream with Read Property or Set Attribute.";
        if (!hasRealAttribute && (!hasSamples || (!intrinsic && !input.HasAttribute(property))))
            return new([], unknown);

        Regex? regex = null;
        if (op == "matches")
        {
            try { regex = new(value, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200)); }
            catch (ArgumentException) { return new([], "Invalid regular expression in Split condition."); }
        }

        var matched = new List<int>();
        var unmatched = new List<int>();
        var missing = false;
        var unknownForReal = false;
        var invalidSample = false;
        try
        {
            foreach (var row in rows)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                var sample = input.IsPlaceholderAt(row);
                if (!sample && !hasRealAttribute)
                {
                    // An undeclared attribute on Run exposes neither port, not even Unmatched.
                    unknownForReal = true;
                    continue;
                }
                var actual = input.AttributeAt(property, row);
                if (sample && actual is null && intrinsic)
                    actual = PlaceholderFile.PathProperty(input.Files[row], property);
                if (actual is null)
                {
                    missing = true;
                    unmatched.Add(row);
                }
                else
                {
                    try { (Matches(actual, op, value, regex) ? matched : unmatched).Add(row); }
                    catch (Exception error) when (sample && error is FormatException or RegexMatchTimeoutException)
                    {
                        invalidSample = true;
                    }
                }
            }
        }
        catch (FormatException error) { return new([], error.Message); }
        catch (RegexMatchTimeoutException) { return new([], "The Split regular expression took too long to match."); }

        var warning = missing ? $"Files missing '{property}' were sent to Unmatched." : null;
        var unknownWarning = unknownForReal ? $"{unknown} Real files were not routed." : null;
        var sampleWarning = invalidSample ? "Some placeholder values could not be compared and were not routed." : null;
        return context.SelectionRows(rows, matched, warning, unknownWarning, sampleWarning) with
        {
            Ports = new Dictionary<string, NodeResult> { [Unmatched] = context.SelectionRows(rows, unmatched, warning, unknownWarning, sampleWarning) }
        };
    }

    private static bool Matches(IComparable actual, string op, string expected, Regex? regex)
    {
        if (op is "contains" or "matches")
        {
            if (actual is not string text)
                throw new FormatException($"'{op}' requires a text property.");
            return regex?.IsMatch(text) ?? text.Contains(expected, StringComparison.OrdinalIgnoreCase);
        }

        var order = actual switch
        {
            string text => StringComparer.OrdinalIgnoreCase.Compare(text, expected),
            decimal number when decimal.TryParse(expected, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) => number.CompareTo(value),
            double number when double.TryParse(expected, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) => number.CompareTo(value),
            bool flag when bool.TryParse(expected, out var value) => flag.CompareTo(value),
            DateTime date when DateTime.TryParse(expected, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var value) => date.CompareTo(value),
            _ => throw new FormatException("The Split comparison value does not match the property's type.")
        };
        return op switch { "==" => order == 0, "!=" => order != 0, ">" => order > 0, ">=" => order >= 0, "<" => order < 0, _ => order <= 0 };
    }
}