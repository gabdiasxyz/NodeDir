using System.Security.Principal;
using System.Text;
using NodeDir.Core;
using static StartupCommands;

// Redirected output is UTF-8 independently of the Windows console code page.
if (Console.IsOutputRedirected)
    Console.SetOut(RedirectedWriter(Console.OpenStandardOutput()));
if (Console.IsErrorRedirected)
    Console.SetError(RedirectedWriter(Console.OpenStandardError()));

static StreamWriter RedirectedWriter(Stream stream) => new(stream, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

const string runUsage = "nodedir run <project.ndir|alias>";
const string debugUsage = "nodedir debug <project.ndir|alias>";
const string aliasUsage = "nodedir alias <project.ndir> <alias>";
const string removeAliasUsage = "nodedir alias-remove <project.ndir|alias>";
if (args is ["--help"] or ["-h"])
{
    Console.WriteLine("Usage:");
    Console.WriteLine($"  {runUsage} [options]");
    Console.WriteLine("    Run a saved project normally.");
    Console.WriteLine($"  {debugUsage}");
    Console.WriteLine("    Run a saved project in Debug Mode (Windows). Press Ctrl+C to stop and revert changes.");
    Console.WriteLine($"  {aliasUsage}");
    Console.WriteLine("    Set a project's alias (letters A-Z, digits, hyphen, underscore; start with a letter or digit).");
    Console.WriteLine($"  {removeAliasUsage}");
    Console.WriteLine("    Remove a project's alias.");
    Console.WriteLine("  nodedir alias-clear");
    Console.WriteLine("    Remove all locally registered aliases from their projects.");
    Console.WriteLine("  nodedir alias-list");
    Console.WriteLine("    List registered project aliases and their paths.");
    StartupCommands.WriteHelp();
    Console.WriteLine();
    Console.WriteLine("Run options:");
    Console.WriteLine("Append --allow-open-with to approve applications resolved during this run or Watch session.");
    Console.WriteLine("Append --allow-run-tool to enable Run Tool for this manual run and approve its direct executables.");
    Console.WriteLine("Also append --allow-run-tool-shell to approve the exact PowerShell commands in the project.");
    return 0;
}

if (args.Length == 0)
{
    Console.Error.WriteLine("No command specified. See 'nodedir --help'.");
    return 2;
}
if (StartupCommands.Handles(args[0])) return await StartupCommands.Run(args);

if (args[0] is "alias" or "alias-remove" or "alias-clear" or "alias-list")
{
    var adding = args[0] == "alias";
    var clearing = args[0] == "alias-clear";
    var listing = args[0] == "alias-list";
    if (clearing || listing ? args.Length != 1 : adding ? args.Length != 3 || !ProjectAliases.IsProjectPath(args[1]) || !ProjectAliases.IsAlias(args[2]) :
        args.Length != 2 || !IsProjectReference(args[1]))
    {
        Console.Error.WriteLine($"Invalid Syntax: {(clearing || listing ? $"nodedir {args[0]}" : adding ? aliasUsage : removeAliasUsage)}");
        return 2;
    }
    try
    {
        if (adding)
        {
            ProjectAliases.Register(args[1], args[2]);
            Console.WriteLine($"Alias '{args[2]}' saved.");
        }
        else if (listing)
        {
            var aliases = ProjectAliases.List();
            if (aliases.Length == 0) Console.WriteLine("No registered project aliases.");
            foreach (var (alias, path) in aliases) Console.WriteLine($"{alias}\t{path}");
        }
        else if (clearing)
            Console.WriteLine($"Removed {ProjectAliases.Clear()} alias(es).");
        else
            Console.WriteLine($"Alias '{ProjectAliases.Remove(args[1])}' removed.");
        return 0;
    }
    catch (Exception error) when (IsDocumentError(error))
    {
        Console.Error.WriteLine($"{args[0]}: {error.Message}");
        return 1;
    }
}

if (args[0] is not ("run" or "debug"))
{
    Console.Error.WriteLine($"Unknown command: {args[0]}. See 'nodedir --help'.");
    return 2;
}

var debug = args[0] == "debug";
if (args.Length < 2 || (debug && args.Length != 2) || !RunPermissions.TryParse(args.AsSpan(2), out var permissions) ||
    !IsProjectReference(args[1]))
{
    Console.Error.WriteLine($"Invalid Syntax: {(debug ? debugUsage : runUsage)}");
    return 2;
}

if (debug)
{
    if (!OperatingSystem.IsWindows())
    {
        Console.Error.WriteLine("Debug Mode requires Windows.");
        return 1;
    }
    using var identity = WindowsIdentity.GetCurrent();
    if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
    {
        Console.Error.WriteLine("Debug Mode is unavailable in an administrator terminal.");
        return 1;
    }
}

GraphData graph;
string folder;
string projectPath;
try
{
    if (ProjectAliases.IsProjectPath(args[1]))
    {
        projectPath = Path.GetFullPath(args[1]);
        (graph, _, folder) = ProjectFile.Load(projectPath);
    }
    else
        (graph, folder, projectPath) = ProjectAliases.Load(args[1]);
}
catch (Exception error) when (IsDocumentError(error))
{
    Console.Error.WriteLine($"Could not load project: {error.Message}");
    return 1;
}

if (debug && DebugFileJournal.FindUnsupportedEffect(graph) is { } effect)
{
    Console.Error.WriteLine($"{effect} cannot run in Debug Mode because its effects are not reversible.");
    return 1;
}

using var stop = new CancellationTokenSource();
ProjectRunSignal? activeRun = null;
if (OperatingSystem.IsWindows())
{
    try
    {
        activeRun = ProjectRunSignal.Enter(StartupProjects.ProjectId(projectPath), stop);
        if (activeRun is null)
        {
            Console.Error.WriteLine("This project already has an active CLI run.");
            return 1;
        }
    }
    catch (Exception error) when (IsDocumentError(error))
    {
        Console.Error.WriteLine($"Could not track project run: {error.Message}");
        return 1;
    }
}
using var active = activeRun;
var watching = WatchWorkflow.ContainsWatcher(graph);
using var shutdown = watching || debug ? new ConsoleShutdown(stop) : null;
var journal = debug ? new DebugFileJournal(256L * 1024 * 1024) : null;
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
    if (permissions.Refusal(graph) is { } refusal)
    {
        Console.Error.WriteLine(refusal);
        return 1;
    }
    var openWith = permissions.Applications();
    if (watching)
    {
        var watchTools = permissions.Tools(graph, (text, isError, _) => (isError ? Console.Error : Console.Out).Write(text));
        await WatchWorkflow.RunAsync(graph, WorkflowRunner.DefaultFolder, folder,
            () =>
            {
                if (debug) Console.WriteLine("Debug Mode: press Ctrl+C to stop watching and revert changes.");
                Console.WriteLine("Watching.");
            }, (results, notices) => anyRunFailed |= report.Write(graph, results, notices),
            stop.Token, journal: journal, openWith: openWith, runTool: watchTools);
    }
    else
    {
        var notices = new List<WorkflowNotice>();
        var stdoutNeedsBreak = false;
        var stderrNeedsBreak = false;
        var runTool = permissions.Tools(graph, (text, isError, _) =>
        {
            (isError ? Console.Error : Console.Out).Write(text);
            if (isError) stderrNeedsBreak = !text.EndsWith('\n');
            else stdoutNeedsBreak = !text.EndsWith('\n');
        });
        IReadOnlyDictionary<int, NodeResult> results;
        try
        {
            results = WorkflowRunner.Run(graph, WorkflowRunner.DefaultFolder, folder, stop.Token, notices.Add,
                journal: journal, openWith: openWith, runTool: runTool);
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
        if (debug && !anyRunFailed && journal?.Failure is null)
        {
            Console.WriteLine("Debug Mode: press Ctrl+C to revert changes and exit.");
            await Task.Delay(Timeout.Infinite, stop.Token);
        }
    }
}
catch (OperationCanceledException) when (stop.IsCancellationRequested)
{
    Console.WriteLine("Run stopped.");
}
catch (Exception error)
{
    Console.Error.WriteLine($"Could not finish project run: {error.Message}");
    anyRunFailed = true;
}
finally
{
    try
    {
        if (journal?.Failure is { } failure)
        {
            Console.Error.WriteLine($"Debug Mode: {failure}");
            anyRunFailed = true;
        }
        // The workflow (including a Watch batch) has drained. Rollback must not use the cancelled token.
        if (journal?.HasChanges == true)
        {
            journal.Revert(retryInstruction: "");
            Console.WriteLine("Debug changes reverted.");
        }
    }
    catch (Exception error)
    {
        Console.Error.WriteLine($"Debug rollback failed: {error.Message}");
        Console.Error.WriteLine("The remaining changes were not reverted. Preserve any .nodedir-debug-* directories for manual recovery.");
        anyRunFailed = true;
    }
    finally
    {
        Console.CancelKeyPress -= cancel;
    }
}
return anyRunFailed ? 1 : 0;
