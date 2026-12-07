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
var report = new RunReport(Console.Out, Console.Error);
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
            () => Console.WriteLine("Watching."), (results, notices) => anyRunFailed |= report.Write(graph, results, notices),
            stop.Token, openWith: openWith);
    }
    else
    {
        var notices = new List<WorkflowNotice>();
        var results = WorkflowRunner.Run(graph, WorkflowRunner.DefaultFolder, folder, stop.Token, notices.Add, openWith: openWith);
        anyRunFailed = report.Write(graph, results, notices);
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
