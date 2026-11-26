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
foreach (var (index, result) in results)
{
    var name = $"{NodeRegistry.Get(graph.Nodes[index].Kind).Name} (node {index + 1})";
    if (result.Error is { } error)
    {
        Console.Error.WriteLine($"{name}: {error}");
        failed = true;
    }
    if (result.Warning is { } warning)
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

Console.WriteLine(failed ? "Run finished with errors." : "Run finished.");
return failed ? 1 : 0;
