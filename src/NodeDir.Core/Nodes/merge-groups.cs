namespace NodeDir.Core;

internal static class MergeGroupsNode
{
    private const string SecondInput = "groups-b";

    public static NodeDefinition Definition { get; } = new("merge-groups", "Merge Groups", "Append groups in input order, combining matching names",
        PortType.FileGroups, PortType.FileGroups, [], Evaluate, FileInputLabel: "Groups A",
        ExtraInputs: [new(SecondInput, "Groups B", PortType.FileGroups)]);

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.Input is not { } first || context.ExtraInputs?.GetValueOrDefault(SecondInput) is not { } second)
            return new([], "Connect File Groups to Groups A and Groups B.");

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
            // A combined selection can have only one epoch. Never refresh an old selection
            // until its own paths have been checked, even if the same name now exists again.
            var selections = matches.Select(group =>
            {
                var current = group.Selection.Files.Where(path =>
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    return context.IsCurrentAtEpoch?.Invoke(path, group.Epoch) != false;
                }).ToArray();
                stale |= current.Length != group.Selection.Files.Count;
                return group.Selection with { Files = current };
            }).ToArray();
            return new(matches[0].Name, FileSelectionUnion.Combine(selections, context.CancellationToken)) { Epoch = context.CurrentEpoch };
        }
    }
}