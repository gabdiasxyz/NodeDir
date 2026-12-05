using System.Security;
using System.Text.Json;
using NodeDir.Core;

const string usage = "dotnet run --project src/NodeDir.Cli -- run <.ndir path>";
if (args is ["--help"] or ["-h"])
{
    Console.WriteLine($"Usage: {usage}");
    Console.WriteLine("Append --allow-open-with to approve applications resolved during this run or Watch session.");
    return 0;
}

var allowOpenWith = args is ["run", _, "--allow-open-with"];
if ((!allowOpenWith && args is not ["run", _]) || string.IsNullOrWhiteSpace(args[1]) ||
    !string.Equals(Path.GetExtension(args[1]), ".ndir", StringComparison.OrdinalIgnoreCase))
{
    Console.Error.WriteLine($"Invalid Syntax: {usage}");
    return 2;
}

GraphData graph;
string folder;
try
{
    (graph, _, folder) = ProjectFile.Load(args[1]);
}
catch (Exception error) when (error is JsonException or InvalidDataException or IOException or
    UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException)
{
    Console.Error.WriteLine($"Could not load project: {error.Message}");
    return 1;
}

using var stop = new CancellationTokenSource();
var watching = WatchWorkflow.ContainsWatcher(graph);
using var shutdown = watching ? new ConsoleShutdown(stop) : null;
var anyRunFailed = false;
ConsoleCancelEventHandler cancel = (_, args) =>
{
    args.Cancel = true;
    stop.Cancel();
};
Console.CancelKeyPress += cancel;
try
{
    if (!allowOpenWith && OpenWithAuthorization.ContainsOpenWith(graph))
    {
        Console.Error.WriteLine("Open With requires --allow-open-with to approve applications resolved by this project.");
        return 1;
    }
    var openWith = allowOpenWith ? OpenWithAuthorization.ForSession([], (_, _) => true) : null;
    if (watching)
    {
        await WatchWorkflow.RunAsync(graph, WorkflowRunner.DefaultFolder, folder,
            () => Console.WriteLine("Watching."), (results, notices) => anyRunFailed |= ReportRun(graph, results, notices),
            stop.Token, openWith: openWith);
    }
    else
    {
        var notices = new List<WorkflowNotice>();
        var results = WorkflowRunner.Run(graph, WorkflowRunner.DefaultFolder, folder, stop.Token, notices.Add, openWith: openWith);
        anyRunFailed = ReportRun(graph, results, notices);
    }
}
catch (OperationCanceledException) when (stop.IsCancellationRequested)
{
    Console.WriteLine("Run stopped.");
}
catch (Exception error)
{
    Console.Error.WriteLine($"Could not finish project run: {error.Message}");
    return 1;
}
finally
{
    Console.CancelKeyPress -= cancel;
}
return anyRunFailed ? 1 : 0;

static bool ReportRun(GraphData graph, IReadOnlyDictionary<int, NodeResult> results, IReadOnlyList<WorkflowNotice> notices)
{
    var failed = false;
    foreach (var notice in notices)
    {
        var writer = notice.Severity == NoticeSeverity.Message ? Console.Out : Console.Error;
        writer.WriteLine(notice.DisplayText);
        failed |= notice.Severity == NoticeSeverity.Error;
    }
    failed |= Report(graph, results, "");
    Console.WriteLine(failed ? "Run finished with errors." : "Run finished.");
    return failed;
}

static bool Report(GraphData network, IReadOnlyDictionary<int, NodeResult> outputs, string prefix, IReadOnlyDictionary<int, PortType>? loopTypes = null)
{
    var failed = false;
    loopTypes ??= GraphPorts.ResolveInferredTypes(network);
    foreach (var (index, result) in outputs)
    {
        if (result.IsIterationInspection)
            continue;
        var node = network.Nodes[index];
        var name = $"{prefix}{GraphPorts.Describe(node).Name} (node {index + 1})";
        if (node.Kind is "for-each-out" or "for-loop-out" && result is { Error: null, IsInactive: false })
        {
            failed |= ReportLoop(network, result, GraphPorts.Outputs(node, loopTypes.GetValueOrDefault(index, PortType.String))[0].Type, name, loopTypes);
            continue;
        }
        if (node.Network is { } child && result.Children is { } children)
        {
            failed |= Report(child, children, name + " / ");
            foreach (var port in GraphPorts.Outputs(node).Where(p => p.Type == PortType.Files))
                if (result.Ports.GetValueOrDefault(port.Id) is { Error: null, IsInactive: false } output)
                {
                    Console.WriteLine($"{name} / {port.Label}: {output.Files.Count} {(output.Files.Count == 1 ? "file" : "files")} output.");
                    foreach (var file in output.Files)
                        Console.WriteLine($"  {file}");
                }
        }
        else if (result.Error is { } error)
        {
            Console.Error.WriteLine($"{name}: {error}");
            failed = true;
        }
        else
        {
            foreach (var port in GraphPorts.Outputs(node))
                if (result.Ports.GetValueOrDefault(port.Id)?.Error is { } portError)
                {
                    Console.Error.WriteLine($"{name} / {port.Label}: {portError}");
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
                        Console.WriteLine($"{detail}: {failure.Reason}");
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
            Console.Error.WriteLine($"{name}: {warning}");
        if (result.Effect is not { } effect)
            continue;
        Console.WriteLine($"{name}: {effect.Succeeded} {effect.Verb}.");
        foreach (var diagnostic in effect.Diagnostics)
        {
            Console.Error.WriteLine($"{name}: {(diagnostic.Skipped ? "Skipped" : "Failed")}: {diagnostic.Path}: {diagnostic.Reason}");
            failed |= !diagnostic.Skipped;
        }
    }
    return failed;
}

static bool ReportLoop(GraphData network, NodeResult result, PortType type, string name, IReadOnlyDictionary<int, PortType> loopTypes)
{
    var failed = false;
    foreach (var iteration in result.Iterations)
    {
        var label = iteration.Name.Length == 0 ? "" : $" ({iteration.Name})";
        var item = $"{name} / iteration {iteration.Index}{label}";
        failed |= Report(network, iteration.Nodes, item + " / ", loopTypes);
        if (iteration.Failure is { } failure)
        {
            Console.Error.WriteLine($"{item}: Failed: {failure.Reason}");
            foreach (var file in failure.OriginalItem.Files.Concat(failure.OriginalItem.Groups.SelectMany(group => group.Selection.Files)))
                Console.Error.WriteLine($"  {file}");
        }
    }
    var successes = result.Iterations.Count(iteration => iteration.Output is not null);
    var failures = result.Iterations.Count(iteration => iteration.Failure is not null);
    Console.WriteLine($"{name}: {successes} succeeded, {failures} failed, {result.Iterations.Count - successes - failures} skipped.");
    if (result.Warning is { } warning)
        Console.Error.WriteLine($"{name}: {warning}");
    ReportValue(result, type, name + " / Result");
    return failed || failures > 0;
}

static void ReportValue(NodeResult result, PortType type, string name)
{
    if (type == PortType.Files)
    {
        Console.WriteLine($"{name}: {result.Files.Count} {(result.Files.Count == 1 ? "file" : "files")} output.");
        foreach (var file in result.Files)
            Console.WriteLine($"  {file}");
    }
    else if (type == PortType.FileGroups)
        foreach (var group in result.Groups)
        {
            Console.WriteLine($"{name}: group: {group.Name}");
            foreach (var file in group.Selection.Files)
                Console.WriteLine($"  {file}");
        }
    else if (result.Scalar is { } scalar)
        Console.WriteLine($"{name}: {scalar}");
    else if (result.Series is { } series)
        foreach (var row in series.Rows)
            Console.WriteLine($"{name}: {row.SourcePath}: {row.DisplayValue}");
}
