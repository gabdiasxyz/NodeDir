using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using ModelContextProtocol.Server;

internal static class McpCommands
{
    private const string Usage = "nodedir mcp <start|stop|reload|status> [--workspace <folder>]";
    private static readonly TimeSpan ControlTimeout = TimeSpan.FromSeconds(2);
    private const int RequestSize = 17, StatusOffset = RequestSize, PidOffset = StatusOffset + 1,
        LengthOffset = PidOffset + sizeof(int), ReplyHeaderSize = LengthOffset + sizeof(ushort), MaxReasonBytes = 4096;
    private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);
    private enum Control : byte { Status = 1, Reload = 2, Stop = 3 }
    private enum ControlResult : byte { Ok, ReloadFailed }

    public static async Task<int> Run(string[] args)
    {
        if (args is ["--help" or "-h"] or ["start" or "stop" or "reload" or "status", "--help" or "-h"])
        {
            Console.WriteLine($"Usage: {Usage}");
            Console.WriteLine("  start   Serve MCP on stdin/stdout in the foreground; normally launched by an MCP client.");
            Console.WriteLine("  stop    Ask the active local session to exit cooperatively.");
            Console.WriteLine("  reload  Recheck the workspace without disconnecting; project operations always read fresh disk state.");
            Console.WriteLine("  status  Check whether the local session is active.");
            Console.WriteLine("  The workspace defaults to the current directory. One session per local user and workspace.");
            return 0;
        }
        if (args is not ([_] or [_, "--workspace", _]) || args[0] is not ("start" or "stop" or "reload" or "status"))
        {
            Console.Error.WriteLine($"Invalid Syntax: {Usage}");
            return 2;
        }
        try
        {
            var workspace = new ProjectWorkspace(args.Length == 3 ? args[2] : Environment.CurrentDirectory);
            var pipeName = PipeName(workspace.Root);
            if (args[0] == "start")
                return await StartAsync(workspace, pipeName);
            var command = args[0] switch { "reload" => Control.Reload, "stop" => Control.Stop, _ => Control.Status };
            var pid = await SendAsync(pipeName, command);
            var result = command switch
            {
                Control.Stop => "Stop acknowledged by",
                Control.Reload => "Workspace revalidated by",
                _ => "Active"
            };
            Console.WriteLine($"{result} MCP session (PID {pid}): {workspace.Root}");
            return 0;
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine($"mcp {args[0]}: No acknowledgement from an active MCP session for this workspace.");
            return 1;
        }
        catch (Exception error) when (StartupCommands.IsDocumentError(error))
        {
            Console.Error.WriteLine($"mcp {args[0]}: {error.Message}");
            return 1;
        }
    }

    private static string PipeName(string workspace)
    {
        var user = Environment.UserName;
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            user = identity.User!.Value;
            workspace = workspace.ToUpperInvariant();
        }
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes($"{user}\0{workspace}"));
        return "NodeDir.Mcp." + Convert.ToHexString(digest.AsSpan(0, 16));
    }

    private static async Task<int> StartAsync(ProjectWorkspace workspace, string pipeName)
    {
        workspace.Revalidate();
        using var instance = new Mutex(false, pipeName, out var created);
        if (!created)
            throw new IOException("An MCP session is already active for this workspace.");
        using var pipe = CreateControlPipe(pipeName);
        using var shutdown = new CancellationTokenSource();
        using var console = new ConsoleShutdown(shutdown);
        ConsoleCancelEventHandler cancel = (_, args) =>
        {
            args.Cancel = true;
            shutdown.Cancel();
        };
        Console.CancelKeyPress += cancel;
        try
        {
            var options = new McpProjectTools(workspace).Options();
            await using var server = McpServer.Create(new StdioServerTransport(options), options);
            var stdio = server.RunAsync(shutdown.Token);
            var control = ListenAsync(pipe, workspace, shutdown);
            try
            {
                await await Task.WhenAny(stdio, control);
            }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
            finally
            {
                await shutdown.CancelAsync();
                try { await Task.WhenAll(stdio, control); }
                catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
            }
            return 0;
        }
        finally { Console.CancelKeyPress -= cancel; }
    }

    private static NamedPipeServerStream CreateControlPipe(string pipeName)
    {
        if (!OperatingSystem.IsWindows())
            return new(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

        // CurrentUserOnly's Windows ACL does not distinguish local tokens from SMB network logons.
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User!;
        var security = new PipeSecurity();
        security.SetOwner(user);
        security.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new(user, PipeAccessRights.FullControl, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous, 0, 0, security);
    }

    private static async Task ListenAsync(NamedPipeServerStream pipe, ProjectWorkspace workspace, CancellationTokenSource shutdown)
    {
        while (!shutdown.IsCancellationRequested)
        {
            await pipe.WaitForConnectionAsync(shutdown.Token);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
            deadline.CancelAfter(ControlTimeout);
            var stop = false;
            try
            {
                // Echo the request (command + nonce), then status, LE PID, LE UTF-8 byte count, and reason.
                var reply = new byte[ReplyHeaderSize];
                await pipe.ReadExactlyAsync(reply.AsMemory(0, RequestSize), deadline.Token);
                var command = (Control)reply[0];
                if (command is not (Control.Status or Control.Reload or Control.Stop)) continue;
                byte[]? reason = null;
                var reasonLength = 0;
                if (command == Control.Reload)
                {
                    try { workspace.Revalidate(); }
                    catch (Exception error) when (StartupCommands.IsDocumentError(error))
                    {
                        reply[StatusOffset] = (byte)ControlResult.ReloadFailed;
                        reason = new byte[MaxReasonBytes];
                        var message = string.IsNullOrWhiteSpace(error.Message) ? "No further detail is available." : error.Message;
                        // Encode only up to the byte limit, on a complete UTF-8 character boundary.
                        Encoding.UTF8.GetEncoder().Convert(message.AsSpan(), reason, flush: true,
                            out _, out reasonLength, out _);
                    }
                }
                BinaryPrimitives.WriteInt32LittleEndian(reply.AsSpan(PidOffset), Environment.ProcessId);
                BinaryPrimitives.WriteUInt16LittleEndian(reply.AsSpan(LengthOffset), (ushort)reasonLength);
                await pipe.WriteAsync(reply, deadline.Token);
                if (reason is not null)
                    await pipe.WriteAsync(reason.AsMemory(0, reasonLength), deadline.Token);
                stop = command == Control.Stop;
                // Wait for the client to consume the acknowledgement and close. On Windows
                // DisconnectNamedPipe discards bytes the peer has not read yet.
                _ = await pipe.ReadAtLeastAsync(reply.AsMemory(0, 1), 1, throwOnEndOfStream: false, deadline.Token);
            }
            catch (IOException) { } // A disconnected control client is not a failed MCP session.
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
            finally { pipe.Disconnect(); }
            if (stop) await shutdown.CancelAsync();
        }
    }

    private static async Task<int> SendAsync(string pipeName, Control command)
    {
        using var deadline = new CancellationTokenSource(ControlTimeout);
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(deadline.Token);
        var request = new byte[RequestSize];
        request[0] = (byte)command;
        RandomNumberGenerator.Fill(request.AsSpan(1));
        var reply = new byte[ReplyHeaderSize];
        await pipe.WriteAsync(request, deadline.Token);
        await pipe.ReadExactlyAsync(reply, deadline.Token);
        if (!request.AsSpan().SequenceEqual(reply.AsSpan(0, RequestSize)) ||
            BinaryPrimitives.ReadInt32LittleEndian(reply.AsSpan(PidOffset)) is not (> 0 and var pid))
            throw new IOException("Invalid acknowledgement from the MCP session.");
        var length = BinaryPrimitives.ReadUInt16LittleEndian(reply.AsSpan(LengthOffset));
        var result = (ControlResult)reply[StatusOffset];
        if (result == ControlResult.Ok && length == 0)
            return pid;
        if (command != Control.Reload || result != ControlResult.ReloadFailed || length is 0 or > MaxReasonBytes)
            throw new IOException("Invalid acknowledgement from the MCP session.");

        var reason = new byte[length];
        await pipe.ReadExactlyAsync(reason, deadline.Token);
        string message;
        try { message = StrictUtf8.GetString(reason); }
        catch (DecoderFallbackException error) { throw new IOException("Invalid acknowledgement from the MCP session.", error); }
        message = string.Concat(message.Select(character => char.IsControl(character) ? ' ' : character));
        throw new IOException($"The active MCP session could not revalidate its workspace: {message}");
    }
}
