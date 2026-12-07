using System.ComponentModel;
using System.Diagnostics;

namespace NodeDir.Core;

/// <summary>Exact direct executable paths and PowerShell scripts approved by the host for a single manual Run. Never loaded from a project.</summary>
/// <remarks>On Windows, cancellation or timeout terminates the launched job even if the original tool has exited.
/// A normal completion waits for the tool and both output streams, then leaves detached descendants alone.
/// A descendant that inherits stdout or stderr must close those handles or it will keep the run open.</remarks>
public sealed class RunToolAuthorization
{
    private readonly HashSet<string> _approved;
    private readonly HashSet<string> _approvedPowerShell;
    private readonly Func<ProcessStartInfo, RunToolExecution?, CancellationToken, int> _run;

    /// <param name="approvedExecutables">The exact literal paths approved for this run.</param>
    /// <param name="reportOutput">Optional callback for raw text chunks. Streams can call it concurrently;
    /// each stream's chunks arrive in order. The Boolean marks standard error.</param>
    /// <param name="approvedPowerShellCommands">Exact authored PowerShell script text approved separately for this run.</param>
    public RunToolAuthorization(IEnumerable<string> approvedExecutables, Action<string, bool, CancellationToken>? reportOutput = null,
        IEnumerable<string>? approvedPowerShellCommands = null)
        : this(approvedExecutables, reportOutput, startProcess: null, approvedPowerShellCommands) { }

    internal RunToolAuthorization(IEnumerable<string> approvedExecutables, Action<string, bool, CancellationToken>? reportOutput,
        Func<ProcessStartInfo, Process?>? startProcess, IEnumerable<string>? approvedPowerShellCommands = null)
        : this(approvedExecutables, (start, _, token) => RunProcessAsync(start, reportOutput, startProcess, token).GetAwaiter().GetResult(),
            approvedPowerShellCommands) { }

    internal RunToolAuthorization(IEnumerable<string> approvedExecutables,
        Func<ProcessStartInfo, CancellationToken, int> run)
        : this(approvedExecutables, (start, _, token) => run(start, token)) { }

    private RunToolAuthorization(IEnumerable<string> approvedExecutables,
        Func<ProcessStartInfo, RunToolExecution?, CancellationToken, int> run, IEnumerable<string>? approvedPowerShellCommands = null)
    {
        _approved = new(approvedExecutables.Select(RunToolNode.ExecutablePath), StringComparer.Ordinal);
        _approvedPowerShell = new(approvedPowerShellCommands ?? [], StringComparer.Ordinal);
        _run = run;
    }

    internal static RunToolAuthorization ForNodeOutput(IEnumerable<string> approvedExecutables, IEnumerable<string> approvedPowerShellCommands,
        Action<RunToolInvocation, string, bool, CancellationToken> reportOutput, Func<ProcessStartInfo, Process?>? startProcess) =>
        new(approvedExecutables, (start, execution, token) =>
        {
            var invocation = new RunToolInvocation(execution!);
            return RunProcessAsync(start, (text, isError, drainToken) => reportOutput(invocation, text, isError, drainToken),
                startProcess, token).GetAwaiter().GetResult();
        }, approvedPowerShellCommands);

    public static bool ContainsRunTool(GraphData graph) => Configurations(graph).Any();

    public static bool ContainsRunToolShell(GraphData graph) => Configurations(graph).Any(node => RunToolNode.UsesShell(node.Parameters));

    public static IReadOnlyList<string> ConfiguredExecutables(GraphData graph) => Configurations(graph)
        .Where(node => !RunToolNode.UsesShell(node.Parameters))
        .Select(node => RunToolNode.ResolveExecutable(RunToolNode.ReadCommand(node.Parameters.GetValueOrDefault(RunToolNode.Expression, "")).Executable))
        .Distinct(StringComparer.Ordinal).ToArray();

    public static IReadOnlyList<string> ConfiguredPowerShellCommands(GraphData graph) => Configurations(graph)
        .Where(node => RunToolNode.UsesShell(node.Parameters))
        .Select(node => RunToolNode.ReadShell(node.Parameters.GetValueOrDefault(RunToolNode.Expression, ""), node.Parameters.ContainsKey).Authored)
        .Distinct(StringComparer.Ordinal).ToArray();

    private static IEnumerable<SavedNode> Configurations(GraphData graph)
    {
        foreach (var node in graph.Nodes ?? [])
        {
            if (node?.Kind == RunToolNode.Id)
                yield return node;
            if (node?.Network is { } child)
                foreach (var configured in Configurations(child))
                    yield return configured;
        }
    }

    internal void RequireShellApproval(string authored)
    {
        if (!_approvedPowerShell.Contains(authored))
            throw new InvalidOperationException("Run Tool requires explicit PowerShell approval for the exact authored command.");
    }

    internal int RunShell(RunToolPowerShell command, string path, Func<string, string?> value, string projectFolder,
        RunToolExecution? execution, CancellationToken token)
    {
        RequireShellApproval(command.Authored);
        token.ThrowIfCancellationRequested();
        return _run(RunToolPowerShell.StartInfo(command.Bind(path, value), projectFolder), execution, token);
    }

    internal void RequireApproval(string executable)
    {
        if (!_approved.Contains(executable))
            throw new InvalidOperationException($"Run Tool requires explicit approval for '{executable}'.");
    }

    internal int Run(ProcessStartInfo start, RunToolExecution? execution, CancellationToken token)
    {
        RequireApproval(start.FileName);
        token.ThrowIfCancellationRequested();
        return _run(start, execution, token);
    }

    private static async Task<int> RunProcessAsync(ProcessStartInfo start, Action<string, bool, CancellationToken>? reportOutput,
        Func<ProcessStartInfo, Process?>? startProcess, CancellationToken token)
    {
        // The production Windows path assigns the approved executable to a job before its first instruction.
        // A non-null starter is an explicit test seam (for example, an injected Windows start error 740).
        if (startProcess is null && OperatingSystem.IsWindows())
            return await RunToolWindowsProcess.RunAsync(start, reportOutput, token).ConfigureAwait(false);

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromMinutes(2));
        using var process = StartProcess(start, startProcess ?? Process.Start);
        try
        {
            process.StandardInput.Close();
            var stdout = Drain(process.StandardOutput, false, reportOutput, limit.Token);
            var stderr = Drain(process.StandardError, true, reportOutput, limit.Token);
            var exit = process.WaitForExitAsync(limit.Token);
            await Task.WhenAll(exit, stdout, stderr).WaitAsync(limit.Token).ConfigureAwait(false);
            return process.ExitCode;
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested)
        {
            token.ThrowIfCancellationRequested();
            throw new IOException("Run Tool exceeded its two-minute limit (including reading process output).");
        }
        finally
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch (Exception error) when (error is InvalidOperationException or Win32Exception or NotSupportedException)
            {
                // The child may have exited since HasExited; never block the workflow on cleanup.
            }
        }
    }

    private static Process StartProcess(ProcessStartInfo start, Func<ProcessStartInfo, Process?> startProcess)
    {
        try { return startProcess(start) ?? throw new IOException("The tool did not start."); }
        catch (Win32Exception error) when (OperatingSystem.IsWindows() && error.NativeErrorCode == 740) // ERROR_ELEVATION_REQUIRED
        {
            // This is a failed launch, not a tool exit code or a stream/cleanup error.
            throw new RunToolElevationRequiredException(start.FileName, error);
        }
    }

    internal static async Task Drain(StreamReader reader, bool isError, Action<string, bool, CancellationToken>? reportOutput, CancellationToken token)
    {
        // A ready stream must not delay starting the other stream's reader or the cancellation wait.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        var buffer = new char[8192];
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) != 0)
        {
            token.ThrowIfCancellationRequested();
            reportOutput?.Invoke(new string(buffer, 0, count), isError, token);
        }
    }
}

/// <summary>Windows refused to start an approved Run Tool executable without elevation. The current workflow is stopped.</summary>
public sealed class RunToolElevationRequiredException : Exception
{
    internal RunToolElevationRequiredException(string executable, Win32Exception error)
        : base($"Windows requires administrator privileges to start '{executable}' (error 740).", error) { }
}

// Reference identity distinguishes separate subnet instances and loop iterations of the same node.
internal sealed class RunToolExecution(string label)
{
    public string Label { get; } = label;
}

internal sealed class RunToolInvocation(RunToolExecution execution)
{
    public RunToolExecution Execution { get; } = execution;
}
