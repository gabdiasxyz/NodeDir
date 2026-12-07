using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using NodeDir.Core;

namespace NodeDir.Tests;

public class RunToolWindowsProcessTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DrainFaultPreservesOriginalExceptionAndStopsDetachedProducerAfterRootExit(bool faultOnError)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        using var cancellation = new CancellationTokenSource();
        var sentinel = new IOException("Output callback failed.");
        var run = RunToolWindowsProcess.RunAsync(fixture.CreateStart("burst-tree"), (_, isError, _) =>
        {
            if (isError == faultOnError) throw sentinel;
        }, cancellation.Token, TimeSpan.FromSeconds(6));
        try
        {
            var root = await fixture.OpenProcess("root");
            var child = await fixture.OpenProcess("child");
            fixture.ReleaseRoot();
            await root.WaitForExitAsync().WaitAsync(Fixture.Deadline);
            Assert.False(child.HasExited);
            fixture.ReleaseBurst();
            var error = await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(Fixture.Deadline));
            Assert.Same(sentinel, error);
            Assert.True(child.WaitForExit(3000), "The detached producer outlived the output callback failure.");
        }
        finally { cancellation.Cancel(); }
    }

    [Fact]
    public async Task NormalCompletionDrainsBothOverQuotaStreams()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var run = RunToolWindowsProcess.RunAsync(fixture.CreateStart("burst"),
            (text, isError, _) => (isError ? stderr : stdout).Append(text), CancellationToken.None, Fixture.Deadline);
        Assert.Equal(0, await run.WaitAsync(Fixture.Deadline));
        Assert.Equal(new string('o', 26_000), stdout.ToString());
        Assert.Equal(new string('e', 26_000), stderr.ToString());
    }

    [Theory]
    [InlineData("utf8")]
    [InlineData("bom")]
    [InlineData("override")]
    public async Task DecodesEachRedirectedStreamWithUtf8DefaultBomDetectionAndExplicitOverride(string mode)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        var start = fixture.CreateStart("unicode", mode);
        if (mode == "bom")
            start.StandardOutputEncoding = start.StandardErrorEncoding = Encoding.ASCII;
        if (mode == "override")
        {
            start.StandardOutputEncoding = Encoding.Unicode;
            start.StandardErrorEncoding = Encoding.BigEndianUnicode;
        }
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var run = RunToolWindowsProcess.RunAsync(start,
            (text, isError, _) => (isError ? stderr : stdout).Append(text), CancellationToken.None, Fixture.Deadline);
        Assert.Equal(0, await run.WaitAsync(Fixture.Deadline));
        Assert.Equal("café Ω 😀", stdout.ToString());
        Assert.Equal("café Ω 😀", stderr.ToString());
    }

    [Fact]
    public async Task CancellationStopsPipeHoldingDescendantAfterRootHasExited()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        using var cancellation = new CancellationTokenSource();
        var output = Channel.CreateUnbounded<(string Text, bool IsError)>();
        var run = Task.Run(() => Run(fixture.StartTree(inheritPipes: true),
            (text, error, _) => output.Writer.TryWrite((text, error)), cancellation.Token));
        try
        {
            var root = await fixture.OpenProcess("root");
            var child = await fixture.OpenProcess("child");
            await SawBothStreams(output.Reader);
            fixture.ReleaseRoot();
            await root.WaitForExitAsync().WaitAsync(Fixture.Deadline);
            Assert.False(child.HasExited);
            Assert.False(run.IsCompleted);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(Fixture.Deadline));
            Assert.True(child.WaitForExit(3000), "The descendant outlived Run Tool cancellation.");
        }
        catch (OperationCanceledException error)
        {
            var captured = new StringBuilder();
            while (output.Reader.TryRead(out var chunk)) captured.Append(chunk.Text);
            throw new InvalidOperationException($"Fixture did not become ready. Output: {captured}", error);
        }
        finally
        {
            cancellation.Cancel();
        }
    }

    private static async Task SawBothStreams(ChannelReader<(string Text, bool IsError)> reader)
    {
        using var deadline = new CancellationTokenSource(Fixture.Deadline);
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        while (!stdout.ToString().Contains("child-output") || !stderr.ToString().Contains("child-error"))
        {
            var (text, error) = await reader.ReadAsync(deadline.Token);
            (error ? stderr : stdout).Append(text);
        }
    }

    [Fact]
    public async Task TimeoutStopsPipeHoldingDescendantAfterRootHasExited()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        using var cancellation = new CancellationTokenSource();
        var run = RunToolWindowsProcess.RunAsync(fixture.StartTree(inheritPipes: true), null,
            cancellation.Token, TimeSpan.FromSeconds(4));
        try
        {
            var root = await fixture.OpenProcess("root");
            var child = await fixture.OpenProcess("child");
            fixture.ReleaseRoot();
            await root.WaitForExitAsync().WaitAsync(Fixture.Deadline);
            Assert.False(child.HasExited);
            var error = await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(Fixture.Deadline));
            Assert.Contains("exceeded its two-minute limit", error.Message);
            Assert.True(child.WaitForExit(3000), "The descendant outlived Run Tool timeout.");
        }
        finally { cancellation.Cancel(); }
    }

    [Fact]
    public async Task NormalCompletionLeavesDetachedDescendantWithoutInheritedStreamsRunning()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        using var cancellation = new CancellationTokenSource();
        var run = Task.Run(() => Run(fixture.StartTree(inheritPipes: false), null, cancellation.Token));
        try
        {
            var root = await fixture.OpenProcess("root");
            var child = await fixture.OpenProcess("child");
            fixture.ReleaseRoot();
            Assert.Equal(0, await run.WaitAsync(Fixture.Deadline));
            Assert.True(root.HasExited);
            Assert.False(child.HasExited);
        }
        finally { cancellation.Cancel(); }
    }

    [Fact]
    public async Task PreservesArgumentsWorkingDirectoryEnvironmentAndSeparateStreamsWithNonzeroExit()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        using var cancellation = new CancellationTokenSource(Fixture.Deadline);
        string[] argv = ["", "one two", "wide é 漢", "tabs\there", "ends with \\", "before\\\"after", "& | >"];
        var start = fixture.CreateStart(["echo", .. argv]);
        start.Environment["NODEDIR_TREE_VALUE"] = "unicode: é 漢";
        start.StandardOutputEncoding = start.StandardErrorEncoding = Encoding.UTF8;
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var result = await Task.Run(() => Run(start, (text, error, _) => (error ? stderr : stdout).Append(text), cancellation.Token));
        Assert.Equal(740, result); // An actual process exit code is not ERROR_ELEVATION_REQUIRED.
        Assert.Equal(argv, System.Text.Json.JsonSerializer.Deserialize<string[]>(stdout.ToString()));
        Assert.Equal($"{start.WorkingDirectory}\nunicode: é 漢\n-1", stderr.ToString());
    }

    private static int Run(ProcessStartInfo start, Action<string, bool, CancellationToken>? output, CancellationToken token) =>
        new RunToolAuthorization([start.FileName], output).Run(start, null, token);

    private sealed class Fixture : IDisposable
    {
        public static readonly TimeSpan Deadline = TimeSpan.FromSeconds(12);
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "nodedir supervision " + Guid.NewGuid().ToString("N"));
        private readonly List<Process> _started = [];
        public Fixture() => Directory.CreateDirectory(_directory);

        public ProcessStartInfo StartTree(bool inheritPipes) => CreateStart(inheritPipes ? "detached" : "separate");

        public ProcessStartInfo CreateStart(params string[] args)
        {
            var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
            if (string.IsNullOrEmpty(dotnet))
                dotnet = Path.GetFullPath(Path.Combine(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", "dotnet.exe"));
            var start = RunToolNode.StartInfo(dotnet, _directory);
            start.Environment["NODEDIR_TREE_FIXTURE"] = _directory;
            start.ArgumentList.Add(typeof(RunToolTreeFixture.Program).Assembly.Location);
            foreach (var arg in args) start.ArgumentList.Add(arg);
            return start;
        }

        public async Task<Process> OpenProcess(string role)
        {
            const int SharingViolation = unchecked((int)0x80070020);
            using var deadline = new CancellationTokenSource(Deadline);
            var path = Path.Combine(_directory, role);
            while (true)
            {
                string? marker = null;
                if (File.Exists(path))
                {
                    try { marker = await File.ReadAllTextAsync(path, deadline.Token); }
                    catch (IOException error) when (error.HResult == SharingViolation)
                    {
                        // The published marker can briefly be visible before it can be opened for reading.
                    }
                }
                if (int.TryParse(marker, out var pid) && pid > 0)
                {
                    var process = Process.GetProcessById(pid);
                    _ = process.SafeHandle; // retain the exact local fixture process, including after exit
                    _started.Add(process);
                    return process;
                }
                await Task.Delay(15, deadline.Token);
            }
        }

        public void ReleaseRoot() => File.WriteAllText(Path.Combine(_directory, "release"), "");
        public void ReleaseBurst() => File.WriteAllText(Path.Combine(_directory, "burst"), "");

        public static void Stop(Process process)
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (InvalidOperationException) { }
            Assert.True(process.WaitForExit(3000));
        }

        public void Dispose()
        {
            foreach (var process in _started.AsEnumerable().Reverse())
            {
                Stop(process);
                process.Dispose();
            }
            Directory.Delete(_directory, recursive: true);
        }
    }
}
