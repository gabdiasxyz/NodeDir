using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using NodeDir.Core;

[SupportedOSPlatform("windows")]
internal sealed class StartupProjects(string home)
{
    private readonly string _scriptPrefix = "NodeDir Project " + Hash(Path.TrimEndingDirectorySeparator(IdentityPath(home)).ToUpperInvariant())[..32] + "-";
    private readonly string _state = Path.Combine(home, "startup");
    private string StartupFolder => Environment.GetEnvironmentVariable("NODEDIR_STARTUP_FOLDER") is { Length: > 0 } folder
        ? Path.GetFullPath(folder) : Environment.GetFolderPath(Environment.SpecialFolder.Startup, Environment.SpecialFolderOption.Create);
    private string Config(string id) => Path.Combine(_state, id + ".json");
    private string Log(string id) => Path.Combine(_state, id + ".log");
    private string Script(string id) => Path.Combine(StartupFolder, _scriptPrefix + id + ".vbs");
    private sealed record Schedule(string Path, string GraphHash, int WatchDelaySeconds, RunPermissions Permissions)
    {
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<string, string>? Parameters { get; init; }
    }

    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    internal static string ProjectId(string path) => Hash(IdentityPath(path).ToUpperInvariant());

    private static string IdentityPath(string path)
    {
        var full = Path.GetFullPath(path);
        // Match ordinary verbatim drive paths without changing the path used for I/O.
        if (full.Length >= 7 && full.StartsWith(@"\\?\", StringComparison.Ordinal) && char.IsAsciiLetter(full[4]) &&
            full[5] == ':' && full[6] == '\\' &&
            (full.Length == 7 || Path.TrimEndingDirectorySeparator(full)[7..].Split('\\')
                .All(name => name.Length > 0 && FileSafety.IsValidFilename(name))))
            return Path.GetFullPath(full[4..]);
        return full;
    }
    private static bool IsId(string id) => id.Length == 64 && id.All(c => char.IsAsciiHexDigitUpper(c));
    private static string GraphHash(GraphData graph) => Hash(JsonSerializer.Serialize(graph));

    private static void RequireAuthorized(GraphData graph, RunPermissions permissions)
    {
        if (permissions.Refusal(graph) is { } refusal)
            throw new InvalidDataException(refusal);
        if (graph.Nodes.Any(node => node.Network is { } child && WatchWorkflow.ContainsWatcher(child)))
            throw new InvalidDataException("Place Watch Folder on the root graph, not inside a subnet.");
    }

    internal void Register(string reference, RunPermissions permissions, Dictionary<string, string> values)
    {
        var path = ProjectAliases.ResolvePath(reference);
        var id = ProjectId(path);
        Locked(() =>
        {
            var (graph, _, pathBase) = ProjectFile.Load(path);
            RequireAuthorized(graph, permissions);
            _ = ProjectArguments.Bind(graph, pathBase, values);
            var folder = StartupFolder;
            if (string.IsNullOrEmpty(folder)) throw new IOException("The Windows Startup folder is unavailable.");
            var (exe, dll) = Launcher();
            var command = BuildCommand(exe, dll, id);
            // WSH expands percent-delimited variables before launching. Refuse ambiguous installation paths.
            if (command.Contains('%')) throw new IOException("Startup does not support '%' in the CLI installation or settings path.");
            var script = "' NodeDir startup project. Manage this entry with nodedir startup-remove or startup-clear.\r\n" +
                "Option Explicit\r\nOn Error Resume Next\r\nDim shell, result\r\nSet shell = CreateObject(\"WScript.Shell\")\r\n" +
                "result = shell.Run(" + QuoteScript(command) + ", 0, True)\r\nIf Err.Number <> 0 Then WScript.Quit 1\r\nWScript.Quit result\r\n";
            Directory.CreateDirectory(_state);
            Directory.CreateDirectory(folder);
            var config = Config(id);
            var previous = ReadIfPresent(config);
            var schedule = new Schedule(path, GraphHash(graph), previous?.WatchDelaySeconds ?? -1, permissions)
                { Parameters = values.Count == 0 ? null : values };
            // Set config first: an old or orphan launcher cannot run without an approved entry.
            WriteConfig(config, schedule);
            try { WriteScript(Script(id), script); }
            catch
            {
                if (previous is null) File.Delete(config); else WriteConfig(config, previous);
                throw;
            }
        });
    }

    internal void SetDelay(string reference, int seconds)
    {
        var path = ProjectAliases.ResolvePath(reference);
        Locked(() =>
        {
            var id = ProjectId(path);
            var schedule = ReadIfPresent(Config(id)) ?? throw new IOException("Project is not scheduled at startup.");
            if (!WatchWorkflow.ContainsWatcher(ProjectFile.Load(path).Graph))
                throw new InvalidDataException("Project does not contain Watch Folder.");
            WriteConfig(Config(id), schedule with { WatchDelaySeconds = seconds });
        });
    }

    internal void Remove(string reference)
    {
        var id = ProjectId(ProjectAliases.ResolveForManagement(reference));
        Locked(() => RemoveById(id));
    }

    internal void PrintList()
    {
        Schedule[] schedules = [];
        Locked(() =>
        {
            if (Directory.Exists(_state))
                schedules = Directory.EnumerateFiles(_state, "*.json")
                    .Where(path => IsId(Path.GetFileNameWithoutExtension(path)))
                    .Select(ReadIfPresent).OfType<Schedule>()
                    .OrderBy(schedule => schedule.Path, StringComparer.OrdinalIgnoreCase).ToArray();
        });
        if (schedules.Length == 0) { Console.WriteLine("No startup projects scheduled."); return; }
        var aliases = ProjectAliases.List().ToDictionary(entry => ProjectId(entry.Path), entry => entry.Alias);
        Console.WriteLine("Project\tAlias\tWatch interval\tStartup\tRun status");
        foreach (var schedule in schedules)
        {
            var id = ProjectId(schedule.Path);
            var delay = schedule.WatchDelaySeconds < 0 ? "notifications" : $"{schedule.WatchDelaySeconds} s";
            var status = !File.Exists(schedule.Path) ? "project missing" : File.Exists(Script(id)) ? "registered" : "launcher missing";
            Console.WriteLine($"{schedule.Path}\t{aliases.GetValueOrDefault(id, "-")}\t{delay}\t{status}\t" +
                (ProjectRunSignal.IsActive(id) ? "active" : "idle"));
        }
    }

    internal void PrintLog(string reference)
    {
        var path = Log(ProjectId(ProjectAliases.ResolveForManagement(reference)));
        try
        {
            using var log = new StreamReader(File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            var buffer = new char[4096];
            int count;
            while ((count = log.Read(buffer)) > 0) Console.Out.Write(buffer, 0, count);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new IOException("This project has no background run log yet.", error);
        }
    }

    internal void Launch(string reference, RunPermissions permissions, Dictionary<string, string> values)
    {
        var id = ProjectId(ProjectAliases.ResolvePath(reference));
        Locked(() =>
        {
            var schedule = ReadIfPresent(Config(id)) ?? throw new IOException("Project is not scheduled at startup.");
            if (ProjectRunSignal.IsActive(id)) throw new IOException("This project already has an active CLI run.");
            _ = LoadApproved(schedule, permissions, values);
            var (exe, dll) = Launcher();
            var token = Guid.NewGuid().ToString("N");
            using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, ReadyName(token));
            var payload = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(values));
            using var child = StartDetached(exe, BuildCommand(exe, dll, id) + " --manual " + token + " " + payload + permissions.Flags,
                Path.GetDirectoryName(schedule.Path)!);
            // Keep the schedules lock until the child owns the run signal. The child acknowledges
            // before attempting this same lock, and cannot run the graph before we release it.
            switch (WaitHandle.WaitAny([ready, child], TimeSpan.FromSeconds(4)))
            {
                case 0: return;
                case WaitHandle.WaitTimeout:
                    if (TerminateProcess(child.SafeWaitHandle, 1)) child.WaitOne();
                    throw new IOException("The background runner did not start in time.");
                default:
                    if (ProjectRunSignal.IsActive(id)) throw new IOException("This project already has an active CLI run.");
                    throw new IOException("The background runner exited before starting.");
            }
        });
    }

    private static string ReadyName(string token) => $@"Local\NodeDir.Startup.Ready.{token}";

    private string BuildCommand(string exe, string? dll, string id) =>
        Quote(exe) + (dll is null ? "" : " " + Quote(dll)) + " --startup-run " + id + " " + Quote(home);

    // No console and no inherited handles, including when the caller's stdout is a pipe.
    private static WaitHandle StartDetached(string executable, string command, string folder)
    {
        const uint createNoWindow = 0x08000000;
        var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>() };
        if (!CreateProcess(executable, new StringBuilder(command), 0, 0, false, createNoWindow, 0, folder, ref startup, out var process))
        {
            var error = new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            throw new IOException($"Could not start the background runner: {error.Message}", error);
        }
        CloseHandle(process.Thread);
        return new ChildWaitHandle(process.Process);
    }

    private sealed class ChildWaitHandle : WaitHandle
    {
        internal ChildWaitHandle(nint handle) => SafeWaitHandle = new SafeWaitHandle(handle, ownsHandle: true);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public uint X, Y, Width, Height, CharsX, CharsY, Fill, Flags;
        public ushort Show, ReservedSize;
        public nint ReservedBytes, Input, Output, Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo
    {
        public nint Process, Thread;
        public uint ProcessId, ThreadId;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern bool CreateProcess(string executable, StringBuilder command, nint processAttributes, nint threadAttributes,
        bool inheritHandles, uint flags, nint environment, string directory, ref StartupInfo startup, out ProcessInfo process);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool CloseHandle(nint handle);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool TerminateProcess(SafeWaitHandle process, uint exitCode);

    private static (GraphData Graph, string Folder) LoadApproved(Schedule schedule, RunPermissions permissions,
        IReadOnlyDictionary<string, string> values)
    {
        var (graph, _, folder) = ProjectFile.Load(schedule.Path);
        if (GraphHash(graph) != schedule.GraphHash)
            throw new InvalidDataException("The project graph changed. Review it and run startup-schedule again.");
        RequireAuthorized(graph, permissions);
        return (ProjectArguments.Bind(graph, folder, values), folder);
    }

    internal int Clear()
    {
        var removed = 0;
        Locked(() =>
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            if (Directory.Exists(_state))
                foreach (var path in Directory.EnumerateFiles(_state, "*.json"))
                    if (Path.GetFileNameWithoutExtension(path) is var id && IsId(id)) ids.Add(id);
            var folder = StartupFolder;
            if (Directory.Exists(folder))
                foreach (var path in Directory.EnumerateFiles(folder, _scriptPrefix + "*.vbs"))
                    if (Path.GetFileNameWithoutExtension(path)[_scriptPrefix.Length..] is var id && IsId(id)) ids.Add(id);
            var failures = new List<string>();
            foreach (var id in ids)
                try { RemoveById(id); removed++; }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { failures.Add(error.Message); }
            if (failures.Count > 0) throw new IOException($"Removed {removed} schedule(s); could not clear: {string.Join(Environment.NewLine, failures)}");
        });
        return removed;
    }

    private void RemoveById(string id)
    {
        var script = Script(id);
        // Revocation comes first even if the Windows Startup entry cannot be removed.
        DeleteIfPresent(Config(id));
        DeleteIfPresent(script);
    }

    private static void DeleteIfPresent(string path)
    {
        try { File.Delete(path); }
        catch (DirectoryNotFoundException) { }
    }

    internal async Task<int> Run(string id, RunPermissions? manual = null, string? token = null,
        Dictionary<string, string>? values = null)
    {
        if (!IsId(id)) return 2;
        using var stop = new CancellationTokenSource();
        var signal = token is null ? null : ReserveManualRun(id, token, stop);
        if (token is not null && signal is null) return 1;
        try
        {
            Schedule? schedule = null;
            Exception? scheduleError = null;
            Locked(() =>
            {
                try { schedule = ReadIfPresent(Config(id)); }
                catch (Exception error) when (StartupCommands.IsDocumentError(error)) { scheduleError = error; }
                if (token is null && (schedule is not null || scheduleError is not null))
                    signal = ProjectRunSignal.Enter(id, stop);
            });
            if (signal is null) return 0;
            if (scheduleError is not null)
            {
                using var log = OpenLog(id);
                log.WriteLine($"Startup run failed: {scheduleError.Message}");
                return 1;
            }
            return schedule is null ? 0 : await RunApproved(id, schedule, manual ?? schedule.Permissions, values ?? schedule.Parameters ?? [], stop.Token).ConfigureAwait(false);
        }
        finally { signal?.Dispose(); }
    }

    private static ProjectRunSignal? ReserveManualRun(string id, string token, CancellationTokenSource stop)
    {
        if (!EventWaitHandle.TryOpenExisting(ReadyName(token), out var ready)) return null;
        using (ready)
        {
            var signal = ProjectRunSignal.Enter(id, stop);
            if (signal is null) return null;
            try { ready.Set(); }
            catch { signal.Dispose(); throw; }
            return signal;
        }
    }

    private async Task<int> RunApproved(string id, Schedule schedule, RunPermissions permissions,
        IReadOnlyDictionary<string, string> values, CancellationToken stop)
    {
        using var log = OpenLog(id);
        try
        {
            log.WriteLine($"{DateTimeOffset.Now:O} Starting {schedule.Path}");
            var (graph, folder) = LoadApproved(schedule, permissions, values);
            var report = new RunReport(log, log);
            var applications = permissions.Applications(background: true);
            var toolOutput = TextWriter.Synchronized(log);
            var tools = permissions.Tools(graph, (text, _, _) => toolOutput.Write(text));
            var failed = false;
            if (WatchWorkflow.ContainsWatcher(graph))
                await WatchWorkflow.RunAsync(graph, WorkflowRunner.DefaultFolder, folder,
                    () => log.WriteLine("Watching."), (results, notices) => failed |= report.Write(graph, results, notices),
                    stop, openWith: applications, runTool: tools, pollSeconds: schedule.WatchDelaySeconds).ConfigureAwait(false);
            else
            {
                var notices = new List<WorkflowNotice>();
                var results = WorkflowRunner.Run(graph, WorkflowRunner.DefaultFolder, folder, stop, notices.Add,
                    openWith: applications, runTool: tools);
                failed = report.Write(graph, results, notices);
            }
            return failed ? 1 : 0;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { log.WriteLine("Run stopped."); return 0; }
        catch (Exception error) { log.WriteLine($"Startup run failed: {error.Message}"); return 1; }
    }

    private StreamWriter OpenLog(string id) => new(Log(id), append: false, new UTF8Encoding(false)) { AutoFlush = true };

    private Schedule? ReadIfPresent(string config)
    {
        try
        {
            var schedule = JsonSerializer.Deserialize<Schedule>(File.ReadAllText(config));
            if (schedule?.Path is not { } path || !Path.IsPathFullyQualified(path) || !ProjectAliases.IsProjectPath(path) ||
                Path.GetFileNameWithoutExtension(config) != ProjectId(path) || schedule.GraphHash is not { } hash || !IsId(hash) ||
                schedule.WatchDelaySeconds is 0 or < -1)
                throw new InvalidDataException("Invalid NodeDir startup schedule.");
            return schedule;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    private static void WriteConfig(string path, Schedule schedule) => ProjectFile.WriteAtomically(path, JsonSerializer.Serialize(schedule));
    private void Locked(Action action) => ProjectFile.WithWriteLock(IdentityPath(Path.Combine(_state, "schedules")), action);

    private static (string Executable, string? Dll) Launcher()
    {
        var dll = Assembly.GetExecutingAssembly().Location;
        var tools = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet", "tools");
        var shim = Path.Combine(tools, "nodedir.exe");
        if (dll.StartsWith(Path.Combine(tools, ".store") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && File.Exists(shim))
            return (shim, null); // Stable across .NET tool updates.
        var executable = Environment.ProcessPath ?? throw new IOException("Could not find the NodeDir executable.");
        return Path.GetFileName(executable).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase)
            ? (executable, dll) : (executable, null);
    }

    private static string Quote(string value) => "\"" + value.TrimEnd(Path.DirectorySeparatorChar) + "\"";
    private static string QuoteScript(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";
    private static void WriteScript(string path, string script)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture) + ".tmp";
        try
        {
            // Windows Script Host recognizes a Unicode BOM for paths outside the ANSI code page.
            File.WriteAllText(temporary, script, Encoding.Unicode);
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}

[SupportedOSPlatform("windows")]
internal sealed class ProjectRunSignal : IDisposable
{
    private readonly EventWaitHandle _handle;
    private readonly RegisteredWaitHandle _registration;
    private readonly object _gate = new();
    private bool _disposed;

    private ProjectRunSignal(EventWaitHandle handle, CancellationTokenSource stop)
    {
        _handle = handle;
        _registration = ThreadPool.RegisterWaitForSingleObject(handle, (_, _) =>
        {
            lock (_gate)
                if (!_disposed) stop.Cancel();
        }, null, Timeout.Infinite, true);
    }
    private static string Name(string id)
    {
        using var identity = WindowsIdentity.GetCurrent();
        return $@"Local\NodeDir.Run.{identity.User!.Value}.{id}";
    }

    internal static ProjectRunSignal? Enter(string id, CancellationTokenSource stop)
    {
        var handle = new EventWaitHandle(false, EventResetMode.ManualReset, Name(id), out var created);
        if (!created) { handle.Dispose(); return null; }
        try
        {
            return new(handle, stop);
        }
        catch { handle.Dispose(); throw; }
    }

    internal static bool Stop(string id)
    {
        if (!EventWaitHandle.TryOpenExisting(Name(id), out var handle)) return false;
        using (handle) return handle.Set();
    }

    internal static bool IsActive(string id)
    {
        if (!EventWaitHandle.TryOpenExisting(Name(id), out var handle)) return false;
        handle.Dispose();
        return true;
    }

    public void Dispose()
    {
        lock (_gate) _disposed = true;
        _registration.Unregister(null);
        _handle.Dispose();
    }
}
