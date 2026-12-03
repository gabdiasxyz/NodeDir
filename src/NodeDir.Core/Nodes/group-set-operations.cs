namespace NodeDir.Core;

internal static class GroupSetOperationsNode
{
    private const string SecondInput = "groups-b";

    public static NodeDefinition Definition { get; } = new("group-set-operations", "Group Set Operations", "Combine or compare groups by name. Only Append merges members of matching groups.",
        PortType.FileGroups, PortType.FileGroups, [OrderedSetOperation.Parameter], Evaluate, FileInputLabel: "Groups A",
        ExtraInputs: [new(SecondInput, "Groups B", PortType.FileGroups)], MergeInactiveSelections: true);

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.Input is not { } first || context.ExtraInputs?.GetValueOrDefault(SecondInput) is not { } second)
            return new([], "Connect File Groups to Groups A and Groups B.");

        var operation = OrderedSetOperation.Read(context);
        if (operation != SetOperation.Append)
        {
            var (a, b) = OrderedSetOperation.Select(operation, first.Groups, second.Groups, group => group.Name,
                FileGroup.NameComparer, context.CancellationToken);
            return new([]) { Groups = [.. a, .. b] };
        }

        var byName = new Dictionary<string, List<FileGroup>>(FileGroup.NameComparer);
        var ordered = new List<List<FileGroup>>();
        foreach (var group in first.Groups.Concat(second.Groups))
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (!byName.TryGetValue(group.Name, out var matches))
            {
                byName.Add(group.Name, matches = []);
                ordered.Add(matches);
            }
            matches.Add(group);
        }

        var stale = false;
        var groups = ordered.Select(Combine).ToArray();
        return new([], Warning: stale ? "Some selected files were already renamed by an earlier node." : null) { Groups = groups };

        FileGroup Combine(List<FileGroup> matches)
        {
            if (matches.Count == 1)
                return matches[0];
            // Check each member against its own epoch before combining the selections.
            var selections = matches.Select(group =>
            {
                context.CheckPreviewMembers(group.Selection);
                var isCurrent = context.IsVisibleAtEpoch ?? context.IsCurrentAtEpoch;
                var rows = Enumerable.Range(0, group.Selection.Files.Count).Where(row =>
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    return group.Selection.IsPlaceholderAt(row) || isCurrent?.Invoke(group.Selection.Files[row], group.Selection.FileEpochAt(row, group.Epoch)) != false;
                }).ToArray();
                stale |= rows.Length != group.Selection.Files.Count;
                var selection = group.Selection.SelectRows(rows);
                return context.ObservesPreviewSelection ? selection with { SelectionEpoch = group.Epoch } : selection;
            }).ToArray();
            return new(matches[0].Name, FileSelectionCombiner.CombineRows(selections, context.CancellationToken, context.ObservesPreviewSelection)) { Epoch = context.CurrentEpoch };
        }
    }
}