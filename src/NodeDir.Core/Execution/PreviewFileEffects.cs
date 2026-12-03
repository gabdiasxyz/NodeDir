namespace NodeDir.Core;

// The order is the display precedence for competing effects on one output occurrence.
public enum PreviewFileEffect { None, Changed, Destination, Removed }

internal sealed record PreviewFileRow(string Path, IReadOnlyList<KeyValuePair<string, string>> Attributes,
    PreviewFileEffect Effect, bool IsPlaceholder, bool IsVisible)
{
    public static PreviewFileRow From(NodeResult selection, int row) => new(selection.Files[row], selection.AttributesAt(row).ToArray(),
        selection.PreviewEffectAt(row), selection.IsPlaceholderAt(row), selection.IsFileVisibleAt(row));
}

// Display lineage is independent of file identity, reservation state and copy witnesses.
// Appending the same row forks its lineage so a later effect can mark just one occurrence.
internal sealed class PreviewFileOccurrence(PreviewFileOccurrence? parent = null)
{
    public PreviewFileOccurrence? Parent { get; } = parent;
}

internal static class PreviewFileEffects
{
    public static NodeResult IdentifyOutputs(NodeResult result)
    {
        if (result.Files.Count > 0 && (result.PreviewOccurrences is null || result.PreviewOccurrences.Any(row => row is null)))
            result = result with { PreviewOccurrences = Enumerable.Range(0, result.Files.Count)
                .Select(row => result.PreviewOccurrenceAt(row) ?? new PreviewFileOccurrence()).ToArray() };
        if (result.Ports.Values.Any(port => port.Files.Count > 0))
            result = result with { Ports = result.Ports.ToDictionary(pair => pair.Key, pair => IdentifyOutputs(pair.Value)) };
        return result;
    }

    public static NodeResult Mark(NodeResult result, IReadOnlyList<PreviewFileEffect> effects)
    {
        if (!effects.Any(effect => effect != PreviewFileEffect.None))
            return result;
        var occurrences = new PreviewFileOccurrence?[result.Files.Count];
        for (var row = 0; row < occurrences.Length; row++)
            occurrences[row] = result.PreviewOccurrenceAt(row) ?? (effects[row] != PreviewFileEffect.None ? new() : null);
        return result with { PreviewOccurrences = occurrences, PreviewEffects = effects };
    }

    public static NodeResult MarkDestinations(NodeResult result) =>
        Mark(result, Enumerable.Repeat(PreviewFileEffect.Destination, result.Files.Count).ToArray());

    // Wrap only effects owned within this scope. Match rows by occurrence AND resulting path:
    // a rename can keep the lineage but the prior name is not the new effect's destination.
    public static Func<NodeResult, NodeResult> Summarize(IEnumerable<NodeResult> children)
    {
        var marks = new Dictionary<(PreviewFileOccurrence, string), PreviewFileEffect>();
        foreach (var child in children.Where(result => !result.IsInspection))
        {
            if (child.PreviewRemovalOccurrences is { } removed)
                for (var row = 0; row < removed.Count; row++)
                    if (removed[row] is { } occurrence)
                        marks[(occurrence, child.PlannedRemovals[row])] = PreviewFileEffect.Removed;
            foreach (var selection in Selections(child).Concat(child.Ports.Values.SelectMany(Selections)))
                for (var row = 0; row < selection.Files.Count; row++)
                    if (selection.PreviewOccurrences is not null && selection.PreviewEffects?[row] is { } effect &&
                        effect != PreviewFileEffect.None && selection.PreviewOccurrenceAt(row) is { } occurrence)
                    {
                        var key = (occurrence, selection.Files[row]);
                        marks[key] = Stronger(effect, marks.GetValueOrDefault(key));
                    }
        }
        return marks.Count == 0 ? result => result : Apply;

        NodeResult Apply(NodeResult result) => result with
        {
            PreviewEffects = Enumerable.Range(0, result.Files.Count).Select(row =>
            {
                var effect = PreviewFileEffect.None;
                for (var occurrence = result.PreviewOccurrenceAt(row); occurrence is not null; occurrence = occurrence.Parent)
                    effect = Stronger(effect, marks.GetValueOrDefault((occurrence, result.Files[row])));
                return effect;
            }).ToArray(),
            Groups = result.Groups.Select(group => group with { Selection = Apply(group.Selection) }).ToArray()
        };
    }

    // A removal is omitted only if its occurrence actually appears in the rendered output.
    public static int[] VisibleRemovals(NodeResult result, IEnumerable<NodeResult> displayedSelections)
    {
        var rendered = new HashSet<(PreviewFileOccurrence, string)>();
        if (result.PreviewRemovalOccurrences is not null && result.PlannedRemovals.Count > 0)
            foreach (var selection in displayedSelections)
                for (var row = 0; row < selection.Files.Count; row++)
                    if (selection.IsFileVisibleAt(row) && selection.PreviewEffectAt(row) == PreviewFileEffect.Removed)
                        for (var occurrence = selection.PreviewOccurrenceAt(row); occurrence is not null; occurrence = occurrence.Parent)
                            rendered.Add((occurrence, selection.Files[row]));
        return Enumerable.Range(0, result.PlannedRemovals.Count).Where(row => result.IsRemovalVisibleAt(row) &&
            (result.PreviewRemovalOccurrences?[row] is not { } occurrence || !rendered.Remove((occurrence, result.PlannedRemovals[row])))).ToArray();
    }

    private static IEnumerable<NodeResult> Selections(NodeResult result) =>
        result.Groups.Select(group => group.Selection).Prepend(result);

    private static PreviewFileEffect Stronger(PreviewFileEffect a, PreviewFileEffect b) => a > b ? a : b;
}
