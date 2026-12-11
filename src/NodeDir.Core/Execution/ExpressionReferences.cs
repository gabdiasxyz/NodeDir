namespace NodeDir.Core;

// A reference can read attached data only from the selection occurrence being evaluated.
// This deliberately does not look up paths or calculate file properties.
internal readonly record struct ExpressionRow(NodeResult Selection, int Index, int Epoch = 0, object? Generation = null)
{
    private ExpressionRow[]? Additional { get; init; }

    internal IComparable? Attribute(string name)
    {
        var value = Selection.AttributeAt(name, Index);
        if (Additional is null) return value;
        foreach (var row in Additional)
            if (row.Selection.AttributeAt(name, row.Index) is { } other)
            {
                if (value is not null && !Equals(value, other))
                    throw new FormatException($"Conflicting attached values for [{name}] on the same file row.");
                value = other;
            }
        return value;
    }

    internal ExpressionRow? Merge(ExpressionRow other)
    {
        var path = Selection.Files[Index];
        if (!StringComparer.Ordinal.Equals(path, other.Selection.Files[other.Index]) ||
            Selection.IsPlaceholderAt(Index) != other.Selection.IsPlaceholderAt(other.Index) ||
            !ReferenceEquals(Selection.PlaceholderAt(Index)?.Occurrence, other.Selection.PlaceholderAt(other.Index)?.Occurrence) ||
            !ReferenceEquals(Selection.FileOccurrenceAt(Index), other.Selection.FileOccurrenceAt(other.Index)))
            return null;
        // Generation stamps were captured by the producers. Without both stamps,
        // retain the conservative snapshot check (including for synthetic rows).
        if (Generation is not null && other.Generation is not null
            ? !ReferenceEquals(Generation, other.Generation)
            : Selection.FileEpochAt(Index, Epoch) != other.Selection.FileEpochAt(other.Index, other.Epoch))
            return null;
        if (ReferenceEquals(Selection, other.Selection) && Index == other.Index && Additional is null && other.Additional is null)
            return this;
        var selection = Selection;
        var index = Index;
        var additional = Additional?.ToList() ?? [];
        Add(other);
        if (other.Additional is { } origins)
            foreach (var origin in origins) Add(origin);
        return this with { Additional = additional.Count == 0 ? null : additional.ToArray() };

        void Add(ExpressionRow row)
        {
            if (!(ReferenceEquals(row.Selection, selection) && row.Index == index) &&
                !additional.Any(origin => ReferenceEquals(origin.Selection, row.Selection) && origin.Index == row.Index))
                additional.Add(row with { Additional = null });
        }
    }
}

internal static class ExpressionReferences
{
    internal static IComparable ReadAttribute(string name, ExpressionRow? row) => row is { } source
        ? source.Attribute(name) ?? throw new FormatException($"File row has no attached attribute [{name}].")
        : throw new FormatException($"Unknown parameter reference [{name}]: an attached attribute requires an unambiguous file row.");
}