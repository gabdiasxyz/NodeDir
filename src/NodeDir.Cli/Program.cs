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
const string runOptions = ProjectArguments.ParameterUsage + " [--allow-open-with] [--allow-run-tool] [--allow-run-tool-shell]";
const string aliasUsage = "nodedir alias <project.ndir> <alias>";
const string removeAliasUsage = "nodedir alias-remove <project.ndir|alias>";

static void WriteExecutionOptions(bool launchPermissions)
{
    Console.WriteLine("\nExecution options:");
    Console.WriteLine("  --param name=value       Set a project input. Repeat for multiple inputs.");
    if (launchPermissions)
    {
        Console.WriteLine("  --allow-open-with        Allow Open With to launch applications.");
        Console.WriteLine("  --allow-run-tool         Allow Run Tool to launch external tools.");
        Console.WriteLine("  --allow-run-tool-shell   Also allow PowerShell; requires --allow-run-tool.");
    }
    Console.WriteLine("\n  For Files inputs, separate file or folder paths with commas.");
    Console.WriteLine("  If a path contains a comma, put literal double quotes around that path inside the value.");
    Console.WriteLine("  Quote name=value for spaces, but these shell quotes alone do not protect commas.");
    Console.WriteLine("  CMD example: nodedir run delivery --param \"files=\\\"report,final.txt\\\",notes.txt\"");
}

if (args is ["--help"] or ["-h"])
{
    Console.WriteLine("Usage: nodedir <command> [arguments]");
    Console.WriteLine("\nRun and inspect:");
    Console.WriteLine($"  {runUsage} [options]");
    Console.WriteLine("    Run a saved project normally.");
    Console.WriteLine($"  {debugUsage} [parameters]");
    Console.WriteLine("    Run with rollback on Windows. Press Ctrl+C to stop and revert changes.");
    Console.WriteLine("  nodedir is-valid <project.ndir|alias>");
    Console.WriteLine("    Validate a project without running it.");
    Console.WriteLine("  nodedir show-components <project.ndir|alias> [--detailed]");
    Console.WriteLine("    List project inputs and nodes. Add --detailed to show node settings.");
    Console.WriteLine("  nodedir kill <project.ndir|alias>");
    Console.WriteLine("    Stop a CLI run without removing its startup schedule.");
    Console.WriteLine("\nProject aliases:");
    Console.WriteLine($"  {aliasUsage}");
    Console.WriteLine("    Set a project alias. Start with a letter or digit; also accepts - and _.");
    Console.WriteLine($"  {removeAliasUsage}");
    Console.WriteLine("    Remove a project's alias.");
    Console.WriteLine("  nodedir alias-clear");
    Console.WriteLine("    Remove all locally registered aliases from their projects.");
    Console.WriteLine("  nodedir alias-list");
    Console.WriteLine("    List registered project aliases and their paths.");
    Console.WriteLine("\nMCP and project authoring:");
    Console.WriteLine("  nodedir mcp <start|stop|reload|status> [--workspace <folder>]");
    Console.WriteLine("    Serve MCP over stdio or manage a local session. See 'nodedir mcp --help'.");
    Console.WriteLine("  nodedir project <read|validate|write> [arguments]");
    Console.WriteLine("    Read and edit complete project JSON. See 'nodedir project --help'.");
    Console.WriteLine("\nStartup:");
    StartupCommands.WriteHelp();
    WriteExecutionOptions(launchPermissions: true);
    Console.WriteLine("  Debug accepts --param but does not accept launch permissions.");
    Console.WriteLine("\nExamples:");
    Console.WriteLine("  nodedir show-components delivery --detailed");
    Console.WriteLine("  nodedir run delivery --param files=inbox --param \"output-path=Ready Files\"");
    return 0;
}

if (args.Length == 0)
{
    Console.Error.WriteLine("No command specified. See 'nodedir --help'.");
    return 2;
}
if (StartupCommands.Handles(args[0])) return await StartupCommands.Run(args);
if (args[0] == "mcp") return await McpCommands.Run(args[1..]);
if (args[0] == "project") return ProjectCommands.Run(args[1..]);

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
            var warnings = new List<string>();
            var aliases = ProjectAliases.List(warnings.Add);
            if (aliases.Length == 0 && warnings.Count == 0) Console.WriteLine("No registered project aliases.");
            foreach (var (alias, path) in aliases) Console.WriteLine($"{alias}\t{path}");
            foreach (var warning in warnings) Console.Error.WriteLine($"alias-list: warning: {warning}");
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

if (args[0] is "is-valid" or "show-components")
{
    var components = args[0] == "show-components";
    if (args.Length < 2 || !IsProjectReference(args[1]) ||
        (args.Length != 2 && !(components && args is [_, _, "--detailed"])))
    {
        Console.Error.WriteLine($"Invalid Syntax: nodedir {args[0]} <project.ndir|alias>{(components ? " [--detailed]" : "")}");
        return 2;
    }
    try
    {
        var inspected = ProjectAliases.Inspect(args[1]);
        if (components) ProjectArguments.Describe(inspected, args.Length == 3);
        else Console.WriteLine("Project is valid.");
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
var usage = debug ? debugUsage + ProjectArguments.ParameterUsage : runUsage + runOptions;
if (args is [_, "--help" or "-h"])
{
    Console.WriteLine($"Usage: {usage}");
    WriteExecutionOptions(launchPermissions: !debug);
    return 0;
}

string? parameterError = null;
if (args.Length < 2 || !IsProjectReference(args[1]) ||
    !ProjectArguments.TryParse(args.AsSpan(2), out var permissions, out var parameters, out parameterError) || (debug && permissions != default))
{
    Console.Error.WriteLine($"Invalid Syntax: {usage}");
    if (parameterError is not null) Console.Error.WriteLine(parameterError);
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
    graph = ProjectArguments.Bind(graph, folder, parameters);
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
