using System.Globalization;
using System.Text.RegularExpressions;

namespace NodeDir.Core;

internal static class SplitNode
{
    public const string Id = "split", Expression = "value", Condition = "condition", Matched = "matched", Unmatched = "unmatched";

    public static NodeDefinition Definition { get; } = new(Id, "Split", "Partition files by connected Booleans or by a named attribute expression",
        PortType.Files, PortType.Files, [new(Expression, "CONDITION", PortType.String, "", Connectable: false)], Evaluate,
        ExtraInputs: [new(Condition, "Boolean", PortType.Boolean)],
        PrimaryOutput: new(Matched, "Matched", PortType.Files), ExtraOutputs: [new(Unmatched, "Unmatched", PortType.Files)]);

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.Input is not { } input)
            return new([], "Connect a file list to Split.");
        if (context.ExtraInputs?.GetValueOrDefault(Condition) is { } condition)
            return EvaluateBoolean(context, input, condition);
        var parts = context.Value(Expression).Trim().Split((char[]?)null, 3, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts is not [var property, var op, var value] || op is not ("==" or "!=" or ">" or ">=" or "<" or "<=" or "contains" or "matches"))
            return new([], "Use PROPERTY OPERATOR VALUE. Operators: ==, !=, >, >=, <, <=, contains, matches.");
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
            value = value[1..^1];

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
        return Partition(context, rows, matched, unmatched, warning, unknownWarning, sampleWarning);
    }

    private static NodeResult EvaluateBoolean(NodeContext context, NodeResult input, NodeResult condition)
    {
        var rows = context.ReadFileRows();
        if (condition.Series is not { } series)
        {
            if (!bool.TryParse(condition.Scalar, out var flag))
                return new([], "Split needs a Boolean value or a per-file Boolean series.");
            return Partition(context, rows, flag ? rows : [], flag ? [] : rows);
        }

        // Do not fold filename case: different entries can differ only by case. Matching a
        // different spelling conservatively requires reading values from the same selection.
        var uniqueFiles = new Dictionary<string, ValueRow?>(StringComparer.Ordinal);
        var occurrences = new Dictionary<object, ValueRow?>();
        var placeholders = new Dictionary<object, ValueRow?>();
        foreach (var row in series.Rows)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (row.IsPlaceholder)
                AddUnique(placeholders, row.PlaceholderOccurrence, row);
            else if (row.FileOccurrence is { } occurrence)
                AddUnique(occurrences, occurrence, row);
            else
                AddUnique(uniqueFiles, row.SourcePath, row);
        }

        var matched = new List<int>();
        var unmatched = new List<int>();
        var missing = false;
        var unassociatedSamples = false;
        foreach (var index in rows)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var path = input.Files[index];
            var sample = input.PlaceholderAt(index);
            var row = sample is not null ? placeholders.GetValueOrDefault(sample.Occurrence)
                : input.FileOccurrenceAt(index) is { } occurrence ? occurrences.GetValueOrDefault(occurrence)
                : uniqueFiles.GetValueOrDefault(path);
            if (row is null || !StringComparer.Ordinal.Equals(path, row.SourcePath))
            {
                if (sample is null)
                    return new([], $"No unambiguous Boolean row for '{Path.GetFileName(path)}'. Use conditions from the same file selection.");
                unassociatedSamples = true;
                continue;
            }
            if (sample is null && !context.IsCurrentAssociation(row.SourcePath, row.FileEpoch ?? series.SourceEpoch,
                input.FileEpochAt(index, context.FileSelectionEpoch)))
                return new([], $"The Boolean value's source file '{Path.GetFileName(path)}' is no longer current. Read the values again from the selected files.");
            if (row.Value is not (null or bool))
                return new([], "Split needs a Boolean value or a per-file Boolean series.");
            missing |= row.Value is null;
            (row.Value is true ? matched : unmatched).Add(index);
        }
        return Partition(context, rows, matched, unmatched,
            missing ? "Files missing a Boolean value were sent to Unmatched." : null,
            unassociatedSamples ? "Some placeholder occurrences have no corresponding Boolean row and were not routed." : null);

        static void AddUnique<TKey>(Dictionary<TKey, ValueRow?> index, TKey? key, ValueRow row) where TKey : class
        {
            if (key is not null && !index.TryAdd(key, row))
                index[key] = null;
        }
    }

    private static NodeResult Partition(NodeContext context, IReadOnlyList<int> rows, IReadOnlyList<int> matched,
        IReadOnlyList<int> unmatched, params string?[] warnings) => context.SelectionRows(rows, matched, warnings) with
    {
        Ports = new Dictionary<string, NodeResult> { [Unmatched] = context.SelectionRows(rows, unmatched, warnings) }
    };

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