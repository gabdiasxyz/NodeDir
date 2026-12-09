using System.Security;
using System.Text;
using System.Text.Json;
using NodeDir.Core;

// Redirected output is UTF-8 independently of the Windows console code page.
if (Console.IsOutputRedirected)
    Console.SetOut(RedirectedWriter(Console.OpenStandardOutput()));
if (Console.IsErrorRedirected)
    Console.SetError(RedirectedWriter(Console.OpenStandardError()));

static StreamWriter RedirectedWriter(Stream stream) => new(stream, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

const string usage = "dotnet run --project src/NodeDir.Cli -- run <.ndir path>";
if (args is ["--help"] or ["-h"])
{
    Console.WriteLine($"Usage: {usage}");
    Console.WriteLine("Append --allow-open-with to approve applications resolved during this run or Watch session.");
    Console.WriteLine("Append --allow-run-tool to enable Run Tool for this manual run and approve its direct executables.");
    Console.WriteLine("Also append --allow-run-tool-shell to approve the exact PowerShell commands in the project.");
    return 0;
}

var flags = args.Skip(2).ToArray();
var allowOpenWith = flags.Contains("--allow-open-with");
var allowRunTool = flags.Contains("--allow-run-tool");
var allowShell = flags.Contains("--allow-run-tool-shell");
if (args is not ["run", _, ..] || flags.Length != (allowOpenWith ? 1 : 0) + (allowRunTool ? 1 : 0) + (allowShell ? 1 : 0) || string.IsNullOrWhiteSpace(args[1]) ||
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
    var hasRunTool = RunToolAuthorization.ContainsRunTool(graph);

    if (hasRunTool && !allowRunTool)
    {
        Console.Error.WriteLine("Run Tool requires --allow-run-tool to approve the executable paths in this project.");
        return 1;
    }
    if (!allowShell && RunToolAuthorization.ContainsRunToolShell(graph))
    {
        Console.Error.WriteLine("Run Tool PowerShell mode requires --allow-run-tool-shell to approve the authored commands in this project.");
        return 1;
    }
    if (!allowOpenWith && OpenWithAuthorization.ContainsOpenWith(graph))
    {
        Console.Error.WriteLine("Open With requires --allow-open-with to approve applications resolved by this project.");
        return 1;
    }
    var openWith = allowOpenWith ? OpenWithAuthorization.ForSession([], (_, _) => true) : null;
    if (watching)
    {
        var watchTools = hasRunTool ? new RunToolAuthorization(RunToolAuthorization.ConfiguredExecutables(graph),
            (text, isError, _) => (isError ? Console.Error : Console.Out).Write(text),
            approvedPowerShellCommands: allowShell ? RunToolAuthorization.ConfiguredPowerShellCommands(graph) : []) : null;
        await WatchWorkflow.RunAsync(graph, WorkflowRunner.DefaultFolder, folder,
            () => Console.WriteLine("Watching."), (results, notices) => anyRunFailed |= report.Write(graph, results, notices),
            stop.Token, openWith: openWith, runTool: watchTools);
    }
    else
    {
        var notices = new List<WorkflowNotice>();
        var stdoutNeedsBreak = false;
        var stderrNeedsBreak = false;
        var runTool = hasRunTool ? new RunToolAuthorization(RunToolAuthorization.ConfiguredExecutables(graph), (text, isError, _) =>
        {
            (isError ? Console.Error : Console.Out).Write(text);
            if (isError) stderrNeedsBreak = !text.EndsWith('\n');
            else stdoutNeedsBreak = !text.EndsWith('\n');
        }, approvedPowerShellCommands: allowShell ? RunToolAuthorization.ConfiguredPowerShellCommands(graph) : []) : null;
        IReadOnlyDictionary<int, NodeResult> results;
        try
        {
            results = WorkflowRunner.Run(graph, WorkflowRunner.DefaultFolder, folder, stop.Token, notices.Add, openWith: openWith, runTool: runTool);
        }
        catch (RunToolElevationRequiredException error)
        {
            if (stderrNeedsBreak) Console.Error.WriteLine();
            Console.Error.WriteLine($"Run stopped: {error.Message} The CLI does not request elevation. Earlier changes were not undone. " +
                "Review them before manually running with --allow-run-tool" +
                (RunToolAuthorization.ContainsRunToolShell(graph) ? " --allow-run-tool-shell" : "") + " from an administrator terminal.");
            return 1;
        }
        if (stdoutNeedsBreak) Console.WriteLine();
        if (stderrNeedsBreak) Console.Error.WriteLine();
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
