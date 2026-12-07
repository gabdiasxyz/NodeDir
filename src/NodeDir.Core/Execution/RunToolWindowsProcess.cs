using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace NodeDir.Core;

[SupportedOSPlatform("windows")]
internal static class RunToolWindowsProcess
{
    private const uint ExtendedStartupInfoPresent = 0x00080000;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint CreateNoWindow = 0x08000000;
    private const int StartfUseStdHandles = 0x00000100;
    private const uint HandleFlagInherit = 1;
    private const nuint HandleListAttribute = 0x00020002;
    private const nuint JobListAttribute = 0x0002000D;
    private const uint KillOnJobClose = 0x00002000;
    private const int JobObjectExtendedLimitInformation = 9;
    private static readonly TimeSpan RunLimit = TimeSpan.FromMinutes(2);

    internal static async Task<int> RunAsync(ProcessStartInfo start, Action<string, bool, CancellationToken>? reportOutput,
        CancellationToken token, TimeSpan? timeout = null)
    {
        token.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(start.FileName) || start.UseShellExecute ||
            !start.RedirectStandardInput || !start.RedirectStandardOutput || !start.RedirectStandardError)
            throw new ArgumentException("Run Tool requires an absolute executable and redirected streams.", nameof(start));

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(timeout ?? RunLimit);
        using var job = CreateJobObject(0, null);
        if (job.IsInvalid) throw LastError();
        SetKillOnClose(job, true);
        try
        {
            using var stdout = NewOutputPipe(out var stdoutName);
            using var stderr = NewOutputPipe(out var stderrName);
            using var root = Launch(start, job, (stdout, stdoutName), (stderr, stderrName), limit.Token);
            // Redirected bytes have no console code page. Use each stream's BOM when present,
            // otherwise an explicit decoding override or UTF-8. Legacy tools must emit UTF-8,
            // supply a BOM, or have their encoding selected by the caller; don't guess from the host.
            using var output = new StreamReader(stdout, start.StandardOutputEncoding ?? Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            using var error = new StreamReader(stderr, start.StandardErrorEncoding ?? Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            List<Task> pending = [WaitForExitAsync(root), RunToolAuthorization.Drain(output, false, reportOutput, limit.Token),
                RunToolAuthorization.Drain(error, true, reportOutput, limit.Token)];
            try
            {
                // A failed reader can leave a writer blocked. Propagate that failure without waiting for the tree or EOF.
                while (pending.Count != 0)
                {
                    var next = await Task.WhenAny(pending).WaitAsync(limit.Token).ConfigureAwait(false);
                    await next.ConfigureAwait(false);
                    pending.Remove(next);
                }
            }
            catch
            {
                job.Dispose(); // Initiate kill-on-close before the readers and process wait unwind.
                foreach (var task in pending)
                    _ = task.ContinueWith(t => _ = t.Exception, CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                throw;
            }
            limit.Token.ThrowIfCancellationRequested();
            if (!GetExitCodeProcess(root.SafeWaitHandle, out var exitCode)) throw LastError();

            // A genuine tool completion includes EOF on both streams, even for nonzero exit codes.
            // Detached GUI children that closed/replaced those handles can keep running. Children
            // that kept an inherited pipe open delay completion and are stopped by timeout/cancel.
            SetKillOnClose(job, false);
            return exitCode;
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested)
        {
            token.ThrowIfCancellationRequested();
            throw new IOException("Run Tool exceeded its two-minute limit (including reading process output).");
        }
        // On cancellation, timeout, host death, or an I/O failure, the last (host-only) job handle
        // closes with kill-on-close armed. The Job, not the root process or its PID, owns the tree.
    }

    private static NamedPipeServerStream NewOutputPipe(out string name)
    {
        name = "NodeDir.RunTool." + Guid.NewGuid().ToString("N");
        // The default Windows pipe quota can yield 256-byte reads. Size it for the
        // drain buffer so a burst need not dispatch hundreds of tiny UI updates.
        return new(name, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly,
            inBufferSize: 8192, outBufferSize: 0);
    }

    private static NamedPipeClientStream ConnectOutput((NamedPipeServerStream Server, string Name) pipe)
    {
        var client = new NamedPipeClientStream(".", pipe.Name, PipeDirection.Out, PipeOptions.None,
            System.Security.Principal.TokenImpersonationLevel.Anonymous);
        try
        {
            client.Connect(0);
            pipe.Server.WaitForConnection();
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static RootProcess Launch(ProcessStartInfo start, SafeFileHandle job, (NamedPipeServerStream, string) stdout,
        (NamedPipeServerStream, string) stderr, CancellationToken token)
    {
        using var input = new AnonymousPipeServerStream(PipeDirection.Out);
        using var output = ConnectOutput(stdout);
        using var error = ConnectOutput(stderr);
        // The anonymous pipe stream no longer owns its client handle once exposed.
        using var inputClient = input.ClientSafePipeHandle;
        var standardHandles = new[] { inputClient, output.SafePipeHandle, error.SafePipeHandle };
        // Both values must stay pinned through CreateProcess and list deletion.
        using var handles = new AttributeValue(standardHandles.Select(h => h.DangerousGetHandle()).ToArray());
        using var jobs = new AttributeValue([job.DangerousGetHandle()]);
        nint size = 0;
        _ = InitializeProcThreadAttributeList(0, 2, 0, ref size);
        if (size == 0) throw LastError();
        var list = Marshal.AllocHGlobal(size);
        try
        {
            if (!InitializeProcThreadAttributeList(list, 2, 0, ref size)) throw LastError();
            try
            {
                // Windows 10+ assigns the job before the process can run. No post-start attach or unsupervised fallback.
                if (!UpdateProcThreadAttribute(list, 0, HandleListAttribute, handles.Pointer, standardHandles.Length * IntPtr.Size, 0, 0) ||
                    !UpdateProcThreadAttribute(list, 0, JobListAttribute, jobs.Pointer, IntPtr.Size, 0, 0))
                    throw LastError();

                var startup = new StartupInfoEx
                {
                    Size = Marshal.SizeOf<StartupInfoEx>(), Flags = StartfUseStdHandles,
                    Input = standardHandles[0].DangerousGetHandle(), Output = standardHandles[1].DangerousGetHandle(),
                    Error = standardHandles[2].DangerousGetHandle(), AttributeList = list
                };
                var command = CommandLine(start);
                var environment = Marshal.StringToHGlobalUni(EnvironmentBlock(start));
                var root = new RootProcess();
                try
                {
                    var flags = ExtendedStartupInfoPresent | CreateUnicodeEnvironment | (start.CreateNoWindow ? CreateNoWindow : 0);
                    ProcessInfo process;
                    lock (WindowsProcessLaunch.Gate)
                    {
                        try
                        {
                            token.ThrowIfCancellationRequested();
                            foreach (var handle in standardHandles)
                                if (!SetHandleInformation(handle, HandleFlagInherit, HandleFlagInherit)) throw LastError();
                            if (!CreateProcess(start.FileName, command, 0, 0, true, flags, environment,
                                string.IsNullOrEmpty(start.WorkingDirectory) ? null : start.WorkingDirectory, ref startup, out process))
                            {
                                var failure = LastError();
                                if (failure.NativeErrorCode == 740)
                                    throw new RunToolElevationRequiredException(start.FileName, failure);
                                throw failure;
                            }
                        }
                        finally
                        {
                            // The handle list only protects this child. Close every local client before another launch can inherit it.
                            foreach (var handle in standardHandles) handle.Dispose();
                        }
                    }
                    using var launchedThread = new SafeFileHandle(process.Thread, ownsHandle: true);
                    root.SafeWaitHandle = new SafeWaitHandle(process.Process, ownsHandle: true);
                    return root;
                }
                catch
                {
                    root.Dispose();
                    throw;
                }
                finally { Marshal.FreeHGlobal(environment); }
            }
            finally { DeleteProcThreadAttributeList(list); }
        }
        finally { Marshal.FreeHGlobal(list); }
    }

    private static async Task WaitForExitAsync(RootProcess root)
    {
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wait = ThreadPool.RegisterWaitForSingleObject(root, static (state, _) => ((TaskCompletionSource)state!).TrySetResult(),
            signal, Timeout.Infinite, executeOnlyOnce: true);
        try { await signal.Task.ConfigureAwait(false); }
        finally { wait.Unregister(null); }
    }

    private static StringBuilder CommandLine(ProcessStartInfo start)
    {
        var command = new StringBuilder().Append('"').Append(start.FileName).Append('"');
        if (start.Arguments.Length != 0)
        {
            if (start.ArgumentList.Count != 0 || start.Arguments.Contains('\0'))
                throw new ArgumentException("Run Tool requires valid, unambiguous arguments.", nameof(start));
            return command.Append(' ').Append(start.Arguments);
        }
        foreach (var argument in start.ArgumentList)
        {
            if (argument.Contains('\0')) throw new ArgumentException("Run Tool arguments cannot contain NUL.", nameof(start));
            command.Append(' ');
            if (argument.Length != 0 && !argument.Any(c => char.IsWhiteSpace(c) || c == '"'))
            {
                command.Append(argument);
                continue;
            }
            // Win32 argv quoting: backslashes are literal, except before a quote or the closing delimiter.
            command.Append('"');
            var slashes = 0;
            foreach (var c in argument)
            {
                if (c == '\\') { slashes++; continue; }
                command.Append('\\', c == '"' ? 2 * slashes + 1 : slashes).Append(c);
                slashes = 0;
            }
            command.Append('\\', 2 * slashes).Append('"');
        }
        return command;
    }

    private static string EnvironmentBlock(ProcessStartInfo start)
    {
        var block = new StringBuilder();
        foreach (var (key, value) in start.Environment.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (key.Contains('\0') || value?.Contains('\0') == true)
                throw new ArgumentException("Run Tool environment entries cannot contain NUL.", nameof(start));
            if (value is not null) block.Append(key).Append('=').Append(value).Append('\0');
        }
        // StringToHGlobalUni adds the final NUL, including for an empty environment.
        if (block.Length == 0) block.Append('\0');
        return block.ToString();
    }

    private static void SetKillOnClose(SafeFileHandle job, bool enabled)
    {
        var limits = new JobLimits { Basic = new BasicJobLimits { Flags = enabled ? KillOnJobClose : 0 } };
        if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, ref limits, (uint)Marshal.SizeOf<JobLimits>())) throw LastError();
    }

    private static Win32Exception LastError() => new(Marshal.GetLastPInvokeError());

    private sealed class RootProcess : WaitHandle;

    private sealed class AttributeValue(nint[] value) : IDisposable
    {
        private GCHandle _pinned = GCHandle.Alloc(value, GCHandleType.Pinned);
        public nint Pointer => _pinned.AddrOfPinnedObject();
        public void Dispose() => _pinned.Free();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public int X, Y, Width, Height, Columns, Rows, Fill, Flags;
        public short Show, ReservedSize;
        public nint Reserved2, Input, Output, Error, AttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo
    {
        public nint Process, Thread;
        public int ProcessId, ThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicJobLimits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public nuint MinWorkingSet, MaxWorkingSet;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobLimits
    {
        public BasicJobLimits Basic;
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObject(nint attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, ref JobLimits limits, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(nint list, int count, int flags, ref nint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(nint list, uint flags, nuint attribute, nint value, nint size,
        nint previousValue, nint returnSize);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(nint list);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetHandleInformation(SafePipeHandle handle, uint mask, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcess(string app, StringBuilder command, nint processAttributes, nint threadAttributes,
        bool inherit, uint flags, nint environment, string? directory, ref StartupInfoEx startup, out ProcessInfo process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(SafeWaitHandle process, out int exitCode);
}
