using NodeDir.Core;

internal readonly record struct RunPermissions(bool OpenWith, bool RunTool, bool RunToolShell)
{
    internal static bool TryParse(ReadOnlySpan<string> flags, out RunPermissions permissions)
    {
        permissions = default;
        foreach (var flag in flags)
        {
            switch (flag)
            {
                case "--allow-open-with" when !permissions.OpenWith: permissions = permissions with { OpenWith = true }; break;
                case "--allow-run-tool" when !permissions.RunTool: permissions = permissions with { RunTool = true }; break;
                case "--allow-run-tool-shell" when !permissions.RunToolShell: permissions = permissions with { RunToolShell = true }; break;
                default: return false;
            }
        }
        return true;
    }

    internal string Flags => (OpenWith ? " --allow-open-with" : "") + (RunTool ? " --allow-run-tool" : "") +
        (RunToolShell ? " --allow-run-tool-shell" : "");

    internal string? Refusal(GraphData graph)
    {
        if (!RunTool && RunToolAuthorization.ContainsRunTool(graph))
            return "Run Tool requires --allow-run-tool to approve the executable paths in this project.";
        if (!RunToolShell && RunToolAuthorization.ContainsRunToolShell(graph))
            return "Run Tool PowerShell mode requires --allow-run-tool-shell to approve the authored commands in this project.";
        if (!OpenWith && OpenWithAuthorization.ContainsOpenWith(graph))
            return "Open With requires --allow-open-with to approve applications resolved by this project.";
        return null;
    }

    internal OpenWithAuthorization? Applications(bool background = false) => !OpenWith ? null : background
        ? OpenWithAuthorization.ForBackgroundSession((_, _) => true)
        : OpenWithAuthorization.ForSession([], (_, _) => true);

    internal RunToolAuthorization? Tools(GraphData graph, Action<string, bool, CancellationToken> output) =>
        RunTool && RunToolAuthorization.ContainsRunTool(graph)
            ? new(RunToolAuthorization.ConfiguredExecutables(graph), output,
                approvedPowerShellCommands: RunToolShell ? RunToolAuthorization.ConfiguredPowerShellCommands(graph) : [])
            : null;
}
