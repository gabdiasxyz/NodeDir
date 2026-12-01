using System.Security;
using System.Text.Json;
using NodeDir.Core;

const string usage = "dotnet run --project src/NodeDir.Cli -- run <.ndir path>";
if (args is ["--help"] or ["-h"])
{
    Console.WriteLine($"Usage: {usage}");
    return 0;
}

if (args is not ["run", var path] || string.IsNullOrWhiteSpace(path) ||
    !string.Equals(Path.GetExtension(path), ".ndir", StringComparison.OrdinalIgnoreCase))
{
    Console.Error.WriteLine($"Invalid Syntax: {usage}");
    return 2;
}

GraphData graph;
string folder;
try
{
    (graph, _, folder) = ProjectFile.Load(path);
}
catch (Exception error) when (error is JsonException or InvalidDataException or IOException or
    UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException)
{
    Console.Error.WriteLine($"Could not load project: {error.Message}");
    return 1;
}

IReadOnlyDictionary<int, NodeResult> results;
try
{
    results = WorkflowRunner.Run(graph, WorkflowRunner.DefaultFolder, folder);
}
catch (Exception error)
{
    Console.Error.WriteLine($"Could not finish project run: {error.GetBaseException().Message}");
    return 1;
}

var failed = false;
Report(graph, results, "");
Console.WriteLine(failed ? "Run finished with errors." : "Run finished.");
return failed ? 1 : 0;

void Report(GraphData network, IReadOnlyDictionary<int, NodeResult> outputs, string prefix)
{
    foreach (var (index, result) in outputs)
    {
        var node = network.Nodes[index];
        var name = $"{prefix}{GraphPorts.Describe(node).Name} (node {index + 1})";
        if (node.Network is { } child && result.Children is { } children)
        {
            Report(child, children, name + " / ");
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
        var activeWarning = result.Warning ?? (node.Kind == "branch" ? result.Ports.GetValueOrDefault("false")?.Warning : null);
        if (activeWarning is { } warning && result.Children is null)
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
}
