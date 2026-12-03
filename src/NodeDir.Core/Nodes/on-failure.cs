namespace NodeDir.Core;

internal static class OnFailureNode
{
    public const string Id = "on-failure", Count = "count", Details = "details";

    public static NodeDefinition Definition { get; } = new(Id, "On Failure", "Recover failed loop originals and inspect their reasons",
        null, PortType.Files, [], Evaluate,
        ExtraOutputs: [new(NodeDefinition.FileGroupsPort, "File Groups", PortType.FileGroups),
            new(Count, "Count", PortType.Number), new(Details, "Details", PortType.IterationFailures)],
        PrimaryInput: new(ForEachOutNode.Failures, "Failures", PortType.IterationFailures))
    { GatesOutputsByResult = true };

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.Input is not { } input)
            return new([], "Connect Failures to On Failure.");

        var files = new List<NodeResult>();
        var groups = new List<FileGroup>();
        var stale = false;
        var filesUncertain = false;
        var groupsUncertain = false;
        foreach (var failure in input.IterationFailures)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var original = failure.OriginalItem;
            if (context.PreviewMembersUncertain?.Invoke(original) == true)
                filesUncertain = true;
            else
            {
                var rows = Enumerable.Range(0, original.Files.Count)
                    .Where(row => IsCurrent(original.Files[row], original.FileEpochAt(row, original.SelectionEpoch ?? context.FileSelectionEpoch))).ToArray();
                stale |= rows.Length != original.Files.Count;
                if (rows.Length > 0)
                    files.Add(original.SelectRows(rows));
            }
            foreach (var group in original.Groups)
            {
                if (context.PreviewMembersUncertain?.Invoke(group.Selection) == true)
                {
                    groupsUncertain = true;
                    continue;
                }
                // A recovery group is atomic: do not emit a partial group or a replacement file.
                if (Enumerable.Range(0, group.Selection.Files.Count).All(row =>
                    IsCurrent(group.Selection.Files[row], group.Selection.FileEpochAt(row, group.Epoch))))
                    groups.Add(group);
                else
                    stale = true;
            }
        }

        var count = input.IterationFailures.Count;
        var deferred = input.PreviewDeferred ? new NodeResult([], WorkflowEvaluation.DeferredLoopOutcome) { PreviewDeferred = true } : null;
        // A partial list contains confirmed failures only. No confirmed match is not
        // proof that recovery is inactive, and the final failure count is unknown.
        var unknownOriginals = new NodeResult([], WorkflowEvaluation.AfterDeferred) { PreviewDeferred = true };
        var recovered = filesUncertain ? unknownOriginals
            : files.Count == 0 ? deferred ?? NodeResult.Inactive : FileSelectionCombiner.CombineRows(files, context.CancellationToken);
        return recovered with
        {
            Warning = stale ? "Some failed originals changed or were removed before recovery. See Details for the original selections." : null,
            Ports = new Dictionary<string, NodeResult>
            {
                [NodeDefinition.FileGroupsPort] = groupsUncertain ? unknownOriginals
                    : groups.Count == 0 ? deferred ?? NodeResult.Inactive : new([]) { Groups = groups },
                [Count] = deferred ?? (count == 0 ? NodeResult.Inactive : new([], Scalar: TypedValue.Format(count))),
                [Details] = count == 0 ? deferred ?? NodeResult.Inactive : input.AsSelection()
            }
        };

        bool IsCurrent(string file, int epoch)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            return context.IsCurrentAtEpoch?.Invoke(file, epoch) != false;
        }
    }
}
