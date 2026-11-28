using System.Globalization;
using System.Text.RegularExpressions;

namespace NodeDir.Core;

internal static class SplitNode
{
    public const string Matched = "matched", Unmatched = "unmatched";

    public static NodeDefinition Definition { get; } = new("split", "Split", "Partition files by a condition, e.g. Extension == .png",
        PortType.Files, PortType.Files, [new("value", "CONDITION", PortType.String, "Extension == .png")], Evaluate,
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

        var builtin = property.ToUpperInvariant();
        var values = context.Input.Attributes?.GetValueOrDefault(property);
        if (builtin is not ("NAME" or "EXTENSION" or "PATH") && values is null)
            return new([], $"Unknown file attribute: {property}. Use Name, Extension, Path, or an attribute from Read Property.");

        Regex? regex = null;
        if (op == "matches")
        {
            try { regex = new(value, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200)); }
            catch (ArgumentException) { return new([], "Invalid regular expression in Split condition."); }
        }

        var files = context.ReadFiles();
        var matched = new List<string>();
        var unmatched = new List<string>();
        var missing = false;
        try
        {
            foreach (var file in files)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                IComparable? actual = builtin switch
                {
                    "NAME" => Path.GetFileName(file),
                    "EXTENSION" => Path.GetExtension(file),
                    "PATH" => Path.GetRelativePath(context.PathBase, file).Replace('\\', '/'),
                    _ => values!.GetValueOrDefault(file)
                };
                if (actual is null)
                {
                    missing = true;
                    unmatched.Add(file);
                }
                else
                    (Matches(actual, op, value, regex) ? matched : unmatched).Add(file);
            }
        }
        catch (FormatException error) { return new([], error.Message); }
        catch (RegexMatchTimeoutException) { return new([], "The Split regular expression took too long to match."); }

        var warning = missing ? $"Files missing '{property}' were sent to Unmatched." : null;
        return context.Selection(files, matched, warning) with
        {
            Ports = new Dictionary<string, NodeResult> { [Unmatched] = context.Selection(files, unmatched, warning) }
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