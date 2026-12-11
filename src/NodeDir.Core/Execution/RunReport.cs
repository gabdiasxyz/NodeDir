namespace NodeDir.Core;

/// <summary>Writes the console report for one completed execution of a graph snapshot.</summary>
public sealed class RunReport(TextWriter standardOutput, TextWriter diagnostics)
{
    internal Action<RunToolExecution>? ReportToolOutput { get; init; }

    internal static string NodeLabel(string name, int index) => $"{name} (node {index + 1})";

    internal static string IterationLabel(int index, string name) =>
        name.Length == 0 ? $"iteration {index}" : $"iteration {index} ({name})";

    public bool Write(GraphData graph, IReadOnlyDictionary<int, NodeResult> results, IReadOnlyList<WorkflowNotice> notices)
    {
        var failed = false;
        foreach (var notice in notices)
        {
            var writer = notice.Severity == NoticeSeverity.Message ? standardOutput : diagnostics;
            writer.WriteLine(notice.DisplayText);
            failed |= notice.Severity == NoticeSeverity.Error;
        }
        failed |= Report(graph, results, "");
        standardOutput.WriteLine(failed ? "Run finished with errors." : "Run finished.");
        return failed;
    }

    private bool ReportProjectExports(GraphData child, NodeResult wrapper)
    {
        // Preserve the project output labels without making those outputs execution roots.
        var failed = false;
        for (var index = 0; index < child.Nodes.Length; index++)
        {
            var node = child.Nodes[index];
            if (node.Kind != GraphPorts.Output || wrapper.Ports.GetValueOrDefault(node.Port!.Id) is not { IsInactive: false } output)
                continue;
            var name = $"{GraphPorts.Describe(node).Name} (node 1.{index + 1})";
            if (output.Error is { } error)
            {
                diagnostics.WriteLine($"{name}: {error}");
                failed = true;
            }
            else
                ReportNamedOutput(output, node.Port.Type, name);
            if (output.Warning is { } warning && output.Notice is null)
                diagnostics.WriteLine($"{name}: {warning}");
        }
        return failed;
    }

    private bool Report(GraphData network, IReadOnlyDictionary<int, NodeResult> outputs, string prefix,
        IReadOnlyDictionary<int, PortType>? loopTypes = null, NodeResult? projectExports = null)
    {
        var failed = false;
        loopTypes ??= GraphPorts.ResolveInferredTypes(network);
        foreach (var (index, result) in outputs)
        {
            if (result.IsIterationInspection)
                continue;
            var node = network.Nodes[index];
            // The project's named boundary report below owns these results, including diagnostics.
            if (node.Kind == GraphPorts.Output && projectExports?.Ports.GetValueOrDefault(node.Port!.Id) is { IsInactive: false })
                continue;
            var name = prefix + NodeLabel(GraphPorts.Describe(node).Name, index);
            if (node.Kind is "for-each-out" or "for-loop-out" && result is { Error: null, IsInactive: false })
            {
                failed |= ReportLoop(network, result, GraphPorts.Outputs(node, loopTypes.GetValueOrDefault(index, PortType.String))[0].Type, name, loopTypes);
                continue;
            }
            if (node.Network is { } child && result.Children is { } children)
            {
                var isExport = prefix.Length == 0 && network.IsSubnetExport;
                failed |= Report(child, children, name + " / ", projectExports: isExport ? result : null);
                if (isExport)
                    failed |= ReportProjectExports(child, result);
                else
                    foreach (var port in GraphPorts.Outputs(node).Where(p => p.Type == PortType.Files))
                        if (result.Ports.GetValueOrDefault(port.Id) is { Error: null, IsInactive: false } output)
                            ReportNamedOutput(output, PortType.Files, $"{name} / {port.Label}");
            }
            else if (result.Error is { } error)
            {
                diagnostics.WriteLine($"{name}: {error}");
                failed = true;
            }
            else
            {
                foreach (var port in GraphPorts.Outputs(node))
                    if (result.Ports.GetValueOrDefault(port.Id)?.Error is { } portError)
                    {
                        diagnostics.WriteLine($"{name} / {port.Label}: {portError}");
                        failed = true;
                    }
            }
            if (node.Kind == "on-failure" && result.Error is null)
                foreach (var (port, position) in GraphPorts.Outputs(node).Select((port, position) => (port, position)))
                {
                    var output = position == 0 ? result : result.Ports.GetValueOrDefault(port.Id);
                    if (output is not { IsInactive: false })
                        continue;
                    var label = $"{name} / {port.Label}";
                    if (port.Type == PortType.IterationFailures)
                        foreach (var failure in output.IterationFailures)
                        {
                            var item = failure.Name.Length == 0 ? "" : $" ({failure.Name})";
                            var detail = $"{label} / iteration {failure.Index}{item}";
                            standardOutput.WriteLine($"{detail}: {failure.Reason}");
                            var original = failure.OriginalItem;
                            if (original.Files.Count > 0)
                                ReportValue(original, PortType.Files, detail);
                            else if (original.Groups.Count > 0)
                                ReportValue(original, PortType.FileGroups, detail);
                            else
                                ReportValue(original, PortType.String, detail);
                        }
                    else
                        ReportValue(output, port.Type, label);
                }
            var activeWarning = result.Warning ?? (node.Kind == "branch" ? result.Ports.GetValueOrDefault("false")?.Warning : null);
            if (activeWarning is { } warning && result is { Children: null, Notice: null })
                diagnostics.WriteLine($"{name}: {warning}");
            if (prefix.Length == 0 && node.Kind == GraphPorts.Output && result is { Error: null, IsInactive: false })
                ReportNamedOutput(result, node.Port!.Type, name);
            var effect = result.Effect;
            if (effect is not null)
                standardOutput.WriteLine($"{name}: {effect.Succeeded} {effect.Verb}.");
            if (node.Kind == RunToolNode.Id && result.ToolExecution is { } execution)
                ReportToolOutput?.Invoke(execution);
            if (effect is null)
                continue;
            foreach (var diagnostic in effect.Diagnostics)
            {
                diagnostics.WriteLine($"{name}: {(diagnostic.Skipped ? "Skipped" : "Failed")}: {diagnostic.Path}: {diagnostic.Reason}");
                failed |= !diagnostic.Skipped;
            }
        }
        return failed;
    }

    private bool ReportLoop(GraphData network, NodeResult result, PortType type, string name, IReadOnlyDictionary<int, PortType> loopTypes)
    {
        var failed = false;
        foreach (var iteration in result.Iterations)
        {
            var item = $"{name} / {IterationLabel(iteration.Index, iteration.Name)}";
            failed |= Report(network, iteration.Nodes, item + " / ", loopTypes);
            if (iteration.Failure is { } failure)
            {
                diagnostics.WriteLine($"{item}: Failed: {failure.Reason}");
                foreach (var file in failure.OriginalItem.Files.Concat(failure.OriginalItem.Groups.SelectMany(group => group.Selection.Files)))
                    diagnostics.WriteLine($"  {file}");
            }
        }
        var successes = result.Iterations.Count(iteration => iteration.Output is not null);
        var failures = result.Iterations.Count(iteration => iteration.Failure is not null);
        standardOutput.WriteLine($"{name}: {successes} succeeded, {failures} failed, {result.Iterations.Count - successes - failures} skipped.");
        if (result.Warning is { } warning)
            diagnostics.WriteLine($"{name}: {warning}");
        ReportValue(result, type, name + " / Result");
        return failed || failures > 0;
    }

    // After all operators finish, check the reported rows against the same generation
    // ledger as FileFlow consumers. A reused path does not revive an older row.
    internal static void ProjectNamedSelections(GraphData graph, Dictionary<int, NodeResult> results,
        Func<string, int, bool> isCurrent)
    {
        for (var index = 0; index < graph.Nodes.Length; index++)
        {
            var node = graph.Nodes[index];
            if (!results.TryGetValue(index, out var result))
                continue;
            if (IsNamedSelection(node))
                results[index] = Project(result, node.Port!.Type, result.SelectionEpoch);
            else if (node.Network is { } child && result.Children is { } children)
                results[index] = ProjectSubnet(child, result, children, graph.IsSubnetExport);
        }

        NodeResult ProjectSubnet(GraphData child, NodeResult result, IReadOnlyDictionary<int, NodeResult> children, bool isExport)
        {
            Dictionary<string, NodeResult>? ports = null;
            Dictionary<int, NodeResult>? projectedChildren = null;
            for (var index = 0; index < child.Nodes.Length; index++)
            {
                var node = child.Nodes[index];
                var recorded = children.GetValueOrDefault(index);
                if (node.Network is { } nested && recorded is { IsIterationInspection: false, Children: { } nestedChildren })
                {
                    var projected = ProjectSubnet(nested, recorded, nestedChildren, isExport: false);
                    if (!ReferenceEquals(projected, recorded))
                    {
                        projectedChildren ??= new(children);
                        projectedChildren[index] = projected;
                    }
                }
                else if (IsNamedSelection(node) && (isExport || node.Port!.Type == PortType.Files) &&
                    result.Ports.TryGetValue(node.Port!.Id, out var value))
                {
                    // The child Output records the incoming signal's epoch without changing the exported port value.
                    var projected = Project(value, node.Port.Type, recorded?.SelectionEpoch);
                    if (!ReferenceEquals(projected, value))
                    {
                        ports ??= new(result.Ports);
                        ports[node.Port.Id] = projected;
                    }
                }
            }
            // Only completed subnet branches are projected; loop iterations are historical diagnostics.
            return ports is null && projectedChildren is null ? result : result with
            {
                Ports = ports ?? result.Ports,
                Children = projectedChildren ?? children
            };
        }

        static bool IsNamedSelection(SavedNode node) => node.Kind == GraphPorts.Output && node.Port!.Type.IsFileFlow();

        NodeResult Project(NodeResult result, PortType type, int? selectionEpoch)
        {
            if (result is { IsInactive: true } or { Error: not null })
                return result;
            if (type == PortType.Files && selectionEpoch is { } epoch && result.Files.Count > 0)
            {
                var files = Enumerable.Range(0, result.Files.Count)
                    .Where(row => result.IsPlaceholderAt(row) || isCurrent(result.Files[row], result.FileEpochAt(row, epoch)))
                    .Select(row => result.Files[row]).ToArray();
                return files.Length == result.Files.Count ? result : result with { NamedReportFiles = files };
            }
            if (result.Groups.Count == 0)
                return result;
            var changed = false;
            var groups = result.Groups.Select(group =>
            {
                var selection = group.Selection;
                var rows = group.SelectMemberRows(isCurrent);
                if (rows.Length == selection.Files.Count)
                    return group;
                changed = true;
                return group with { Selection = selection.SelectRows(rows) };
            }).ToArray();
            return changed ? result with { NamedReportGroups = groups } : result;
        }
    }

    private void ReportNamedOutput(NodeResult result, PortType type, string name)
    {
        if (type is PortType.String or PortType.Number or PortType.Boolean && result is { Scalar: null, Series.Rows.Count: 0 })
            standardOutput.WriteLine($"{name}: 0 values output.");
        else if (type == PortType.Files)
            ReportFiles(result.NamedReportFiles ?? result.Files, name);
        else
            ReportValue(result.NamedReportGroups is { } groups ? result with { Groups = groups } : result, type, name);
    }

    private void ReportValue(NodeResult result, PortType type, string name)
    {
        if (type == PortType.Files)
            ReportFiles(result.Files, name);
        else if (type == PortType.FileGroups)
            foreach (var group in result.Groups)
            {
                standardOutput.WriteLine($"{name}: group: {group.Name}");
                foreach (var file in group.Selection.Files)
                    standardOutput.WriteLine($"  {file}");
            }
        else if (result.Scalar is { } scalar)
            standardOutput.WriteLine($"{name}: {scalar}");
        else if (result.Series is { } series)
            foreach (var row in series.Rows)
                standardOutput.WriteLine($"{name}: {row.SourcePath}: {row.DisplayValue}");
    }

    private void ReportFiles(IReadOnlyList<string> files, string name)
    {
        standardOutput.WriteLine($"{name}: {files.Count} {(files.Count == 1 ? "file" : "files")} output.");
        foreach (var file in files)
            standardOutput.WriteLine($"  {file}");
    }
}
