using System.Globalization;
using System.Security;
using System.Text;
using System.Text.Json;

internal static class StartupCommands
{
    private const string Project = " <project.ndir|alias>";
    private static readonly Dictionary<string, (string Arguments, string Help)> Commands = new(StringComparer.Ordinal)
    {
        ["startup-schedule"] = (Project, "Run this project in the background when you sign in to Windows."),
        ["startup-remove"] = (Project, "Remove the project's startup schedule without stopping an active run."),
        ["startup-watchdelay"] = (Project + " <seconds>", "Check Watch Folder every N seconds, or use -1 (default) for notifications. Applies on the next startup run."),
        ["kill"] = (Project, "Request that the running CLI project stop without removing its startup schedule."),
        ["startup-list"] = ("", "List startup projects, Watch intervals, and run status."),
        ["startup-log"] = (Project, "Show the project's latest background run log."),
        ["startup-run"] = (Project, "Start the scheduled project in the background now."),
        ["startup-clear"] = ("", "Remove all startup schedules in this CLI home without stopping active runs.")
    };

    internal static bool Handles(string command) => command == "--startup-run" || Commands.ContainsKey(command);
    internal static void WriteHelp()
    {
        foreach (var (name, command) in Commands)
        {
            if (name == "kill") continue; // Listed with the execution commands.
            Console.WriteLine($"  nodedir {name}{command.Arguments}{(TakesPermissions(name) ? " [options]" : "")}");
            Console.WriteLine($"    {command.Help}");
        }
        Console.WriteLine("\n  Schedule options apply at sign-in. startup-run options apply only to that run.");
        Console.WriteLine("  Schedule again if the saved graph changes.");
    }

    internal static bool IsDocumentError(Exception error) => error is JsonException or FormatException or InvalidDataException or IOException or
        UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException;
    internal static bool IsProjectReference(string value) => ProjectAliases.IsProjectPath(value) || ProjectAliases.IsAlias(value);
    private static bool TakesPermissions(string command) => command is "startup-schedule" or "startup-run";

    internal static async Task<int> Run(string[] args)
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("Startup and kill commands require Windows.");
            return 1;
        }
        try
        {
            if (args is ["--startup-run", var id, var home, ..] && Path.IsPathFullyQualified(home))
            {
                if (args.Length == 3) return await new StartupProjects(home).Run(id);
                if (args is [_, _, _, "--manual", var token, ..] && Guid.TryParseExact(token, "N", out _) &&
                    args.Length >= 6 && RunPermissions.TryParse(args.AsSpan(6), out var manual))
                {
                    var manualValues = JsonSerializer.Deserialize<Dictionary<string, string>>(Encoding.UTF8.GetString(Convert.FromBase64String(args[5])));
                    if (manualValues is null) return 2;
                    return await new StartupProjects(home).Run(id, manual, token, manualValues);
                }
                return 2;
            }
            if (!Commands.TryGetValue(args[0], out var command)) return 2;
            var noProject = command.Arguments.Length == 0;
            var delay = args[0] == "startup-watchdelay";
            var seconds = -1;
            var acceptsPermissions = TakesPermissions(args[0]);
            RunPermissions permissions = default;
            Dictionary<string, string> values = new(StringComparer.Ordinal);
            string? parameterError = null;
            if ((acceptsPermissions ? args.Length < 2 || !ProjectArguments.TryParse(args.AsSpan(2), out permissions, out values, out parameterError)
                    : args.Length != (noProject ? 1 : delay ? 3 : 2)) || (!noProject && !IsProjectReference(args[1])) ||
                (delay && (!int.TryParse(args[2], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out seconds) || seconds is 0 or < -1)))
            {
                Console.Error.WriteLine($"Invalid Syntax: nodedir {args[0]}{command.Arguments}{(acceptsPermissions ? ProjectArguments.ParameterUsage + " [options]" : "")}");
                if (parameterError is not null) Console.Error.WriteLine(parameterError);
                return 2;
            }
            var startup = new StartupProjects(ProjectAliases.StateFolder);
            switch (args[0])
            {
                case "startup-schedule": startup.Register(args[1], permissions, values); Console.WriteLine("Project scheduled at Windows sign-in."); break;
                case "startup-watchdelay": startup.SetDelay(args[1], seconds); Console.WriteLine("Watch delay saved for the next startup run."); break;
                case "startup-remove": startup.Remove(args[1]); Console.WriteLine("Startup schedule removed."); break;
                case "startup-clear": Console.WriteLine($"Removed {startup.Clear()} startup schedule(s)."); break;
                case "startup-list": startup.PrintList(); break;
                case "startup-log": startup.PrintLog(args[1]); break;
                case "startup-run": startup.Launch(args[1], permissions, values); Console.WriteLine("Background run requested. Use startup-log to see its result."); break;
                case "kill":
                    if (!ProjectRunSignal.Stop(StartupProjects.ProjectId(ProjectAliases.ResolveForManagement(args[1]))))
                    {
                        Console.Error.WriteLine("No CLI run is active for this project.");
                        return 1;
                    }
                    Console.WriteLine("Stop requested.");
                    break;
            }
            return 0;
        }
        catch (Exception error) when (IsDocumentError(error))
        {
            Console.Error.WriteLine($"{args[0]}: {error.Message}");
            return 1;
        }
    }
}
