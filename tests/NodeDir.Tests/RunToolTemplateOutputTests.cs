using System.Runtime.InteropServices;
using NodeDir.Core;

namespace NodeDir.Tests;

public sealed class RunToolTemplateOutputTests
{
    [Fact]
    public void WiredFileOutputIsEmittedOnlyAfterRunAndCanBeReadDownstream()
    {
        using var fixture = new Fixture();
        var input = fixture.Source("source.txt");
        var output = Path.Combine(fixture.Root, "résultat with spaces.txt");
        var graph = new GraphData([fixture.Goto, new("variable", 0, 0, new() { ["value"] = output }),
            fixture.Tool("{FilesIn} {A}", "file", extra: new() { ["input-a"] = "unused", ["input-a-type"] = "String" }),
            new("read-text", 0, 0, new())],
            [new(0, 2, "files", "files"), new(1, 2, "value", "input-a"), new(1, 2, "value", "output-path"),
                new(2, 3, "files", "files")]);
        var launches = 0;
        var approval = new RunToolAuthorization([fixture.Executable], (start, _) =>
        {
            Assert.Equal([input, output], start.ArgumentList);
            File.WriteAllText(output, "derived");
            launches++;
            return 0;
        });

        var preview = WorkflowRunner.Preview(graph, fixture.Root, fixture.Root)[2];
        Assert.Empty(preview.Files);
        Assert.Contains("did not launch", preview.Warning);
        Assert.False(File.Exists(output));
        Assert.Equal(0, launches);
        Assert.Throws<InvalidOperationException>(() => WorkflowRunner.Run(graph, fixture.Root, fixture.Root));
        var run = WorkflowRunner.Run(graph, fixture.Root, fixture.Root, runTool: approval);
        Assert.Equal(1, launches);
        Assert.Equal([output], run[2].Files);
        Assert.Equal("derived", Assert.Single(run[3].AttributesAt(0)).Value);
        Assert.Equal("original", File.ReadAllText(input));
    }

    [Theory]
    [InlineData("success")]
    [InlineData("failed")]
    [InlineData("missing")]
    [InlineData("raced")]
    [InlineData("cancelled")]
    public void StagedFileIsPublishedOnlyOnSuccessWithoutReplacingExistingEntries(string outcome)
    {
        using var fixture = new Fixture();
        var input = fixture.Source("source.txt");
        var output = Path.Combine(fixture.Root, "résultat with spaces.txt");
        var tool = fixture.Tool("{FilesIn} {StagedOutput}", "file", output);
        using var cancel = new CancellationTokenSource();
        var launches = 0;
        var approval = new RunToolAuthorization([fixture.Executable], (start, _) =>
        {
            launches++;
            Assert.Equal(input, start.ArgumentList[0]);
            Assert.Equal(2, start.ArgumentList.Count);
            var staged = start.ArgumentList[1];
            Assert.NotEqual(output, staged);
            Assert.Equal(fixture.Root, Path.GetDirectoryName(Path.GetDirectoryName(staged)));
            Assert.Equal(".txt", Path.GetExtension(staged));
            Assert.False(File.Exists(output));
            Assert.False(File.Exists(staged));
            if (outcome != "missing") File.WriteAllText(staged, "derived");
            if (outcome == "raced") File.WriteAllText(output, "sentinel");
            if (outcome == "cancelled") cancel.Cancel();
            return outcome == "failed" ? 9 : 0;
        });
        if (outcome == "cancelled")
            Assert.ThrowsAny<OperationCanceledException>(() => fixture.Run(tool, approval, cancel.Token));
        else
        {
            var result = fixture.Run(tool, approval);
            Assert.Equal(outcome == "success" ? [output] : Array.Empty<string>(), result.Files);
            if (outcome == "success") Assert.Empty(result.Effect!.Diagnostics);
            else Assert.Single(result.Effect!.Diagnostics);
        }
        Assert.Equal(1, launches);
        Assert.Equal(Path.Combine(fixture.Root, "input"), Assert.Single(Directory.GetDirectories(fixture.Root)));
        Assert.Equal("original", File.ReadAllText(input));
        if (outcome == "success") Assert.Equal("derived", File.ReadAllText(output));
        else if (outcome == "raced") Assert.Equal("sentinel", File.ReadAllText(output));
        else Assert.False(File.Exists(output));
    }

    [Theory]
    [InlineData(false, "failed")]
    [InlineData(true, "failed")]
    [InlineData(true, "cancelled")]
    [InlineData(true, "collision")]
    [InlineData(true, "success")]
    public void StagedCleanupRemovesPrivateTreeWithoutTouchingLinkTargets(bool folderOutput, string outcome)
    {
        using var fixture = new Fixture();
        var original = fixture.Source("source.txt");
        var output = Path.Combine(fixture.Root, "derived.txt");
        var tool = folderOutput ? fixture.Tool("{FilesIn} {StagedOutputFolder}", "folder", output)
            : fixture.Tool("{FilesIn} {StagedOutput}", "file", output);
        using var stop = new CancellationTokenSource();
        string? stageRoot = null, generated = null, scratch = null, alias = null, hardLink = null;
        var originalAttributes = File.GetAttributes(original);
        if (OperatingSystem.IsWindows()) originalAttributes |= FileAttributes.ReadOnly;
        File.SetAttributes(original, originalAttributes);
        var approval = new RunToolAuthorization([fixture.Executable], (start, _) =>
        {
            var staged = start.ArgumentList[1];
            stageRoot = Path.GetDirectoryName(staged)!;
            generated = folderOutput ? Path.Combine(staged, "piece.txt") : staged;
            File.WriteAllText(generated, "generated");
            if (OperatingSystem.IsWindows() && outcome != "success") File.SetAttributes(generated, FileAttributes.ReadOnly);
            var scratchFolder = Directory.CreateDirectory(Path.Combine(stageRoot, "scratch", "nested")).FullName;
            scratch = Path.Combine(scratchFolder, "leftover.txt");
            File.WriteAllText(scratch, "scratch");
            if (OperatingSystem.IsWindows()) File.SetAttributes(scratch, FileAttributes.ReadOnly);
            alias = Path.Combine(scratchFolder, "alias");
            CreateDirectoryLink(alias, Path.GetDirectoryName(original)!);
            if (OperatingSystem.IsWindows())
            {
                hardLink = Path.Combine(scratchFolder, "hardlink.txt");
                Assert.True(CreateHardLink(hardLink, original, 0), Marshal.GetLastWin32Error().ToString());
            }
            if (outcome == "collision") File.WriteAllText(output, "sentinel");
            if (outcome == "cancelled") stop.Cancel();
            return outcome == "failed" ? 9 : 0;
        });

        try
        {
            if (outcome == "cancelled")
                Assert.ThrowsAny<OperationCanceledException>(() => fixture.Run(tool, approval, stop.Token));
            else
            {
                var result = fixture.Run(tool, approval);
                if (outcome == "success")
                {
                    Assert.Equal([Path.Combine(output, "piece.txt")], result.Files);
                    Assert.Equal("generated", File.ReadAllText(Assert.Single(result.Files)));
                    Assert.Empty(result.Effect!.Diagnostics);
                }
                else
                {
                    Assert.Empty(result.Files);
                    Assert.Single(result.Effect!.Diagnostics);
                }
            }
            Assert.NotNull(stageRoot);
            Assert.False(Path.Exists(stageRoot), $"Staging folder survived: {stageRoot}");
            Assert.Equal("original", File.ReadAllText(original));
            Assert.Equal(originalAttributes, File.GetAttributes(original));
            if (outcome == "collision") Assert.Equal("sentinel", File.ReadAllText(output));
            else if (outcome != "success") Assert.False(Path.Exists(output));
        }
        finally
        {
            // Keep fixture teardown from masking the regression when the staging tree leaks.
            if (Directory.Exists(alias)) Directory.Delete(alias);
            if (OperatingSystem.IsWindows())
            {
                File.SetAttributes(original, FileAttributes.Normal);
                foreach (var file in new[] { generated, scratch, hardLink })
                    if (File.Exists(file)) File.SetAttributes(file, FileAttributes.Normal);
            }
        }
    }

    [Fact]
    public void StagedCleanupReportsLockedFileWithoutLeavingDeletableSiblings()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        fixture.Source("source.txt");
        var output = Path.Combine(fixture.Root, "derived.txt");
        var tool = fixture.Tool("{FilesIn} {StagedOutput}", "file", output);
        FileStream? lockHandle = null;
        string? staged = null, scratch = null;
        var approval = new RunToolAuthorization([fixture.Executable], (start, _) =>
        {
            staged = start.ArgumentList[1];
            File.WriteAllText(staged, "generated");
            lockHandle = File.Open(staged, FileMode.Open, FileAccess.Read, FileShare.Read);
            scratch = Path.Combine(Path.GetDirectoryName(staged)!, "scratch.txt");
            File.WriteAllText(scratch, "scratch");
            return 9;
        });

        try
        {
            var result = fixture.Run(tool, approval);
            Assert.Empty(result.Files);
            Assert.Collection(result.Effect!.Diagnostics,
                diagnostic => Assert.Contains("exit code 9", diagnostic.Reason),
                diagnostic => Assert.Contains("Could not clean up Run Tool staging", diagnostic.Reason));
            Assert.True(File.Exists(staged));
            Assert.NotNull(scratch);
            Assert.False(File.Exists(scratch));
            Assert.False(Path.Exists(output));
        }
        finally { lockHandle?.Dispose(); }
    }

    [Theory]
    [InlineData("file", "--output={StagedOutput}")]
    [InlineData("file", "{StagedOutput} {StagedOutput}")]
    [InlineData("folder", "{StagedOutput}")]
    [InlineData("original", "{StagedOutput}")]
    public void StagedOutputRequiresOneStandaloneFileOperand(string kind, string argument)
    {
        using var fixture = new Fixture();
        fixture.Source("source.txt");
        var approval = new RunToolAuthorization([fixture.Executable], (_, _) => throw new Exception("Unexpected launch"));
        var output = Path.Combine(fixture.Root, "output.txt");
        var result = fixture.Run(fixture.Tool("{FilesIn} " + argument, kind, output), approval);
        Assert.Contains("standalone {StagedOutput}", result.Error);
        Assert.False(File.Exists(output));
    }

    [Fact]
    public void FolderOutputEmitsNestedFilesButDoesNotFollowDirectoryLinks()
    {
        using var fixture = new Fixture();
        fixture.Source("source.rar");
        var outside = Path.Combine(fixture.Root, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "do-not-emit.txt"), "outside");
        var output = Path.Combine(fixture.Root, "fresh folder");
        var nested = Path.Combine(output, "nested");
        var topFile = Path.Combine(output, "a.txt");
        var nestedFile = Path.Combine(nested, "b.txt");
        var alias = Path.Combine(output, "alias");
        var approval = new RunToolAuthorization([fixture.Executable], (_, _) =>
        {
            Assert.False(Directory.Exists(output));
            Directory.CreateDirectory(nested);
            File.WriteAllText(topFile, "top");
            File.WriteAllText(nestedFile, "nested");
            CreateDirectoryLink(alias, outside);
            return 0;
        });

        try
        {
            var result = fixture.Run(fixture.Tool("{FilesIn}", "folder", output), approval);

            Assert.Equal([topFile, nestedFile], result.Files);
            Assert.Equal([output, output], result.FileRoots);
            Assert.Empty(result.Effect!.Diagnostics);
        }
        finally
        {
            if (Directory.Exists(alias)) Directory.Delete(alias);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FolderOutputEmitsLiteralTildesInOrdinaryNames(bool nested)
    {
        using var fixture = new Fixture();
        fixture.Source("source.rar");
        var output = Path.Combine(fixture.Root, "fresh folder");
        var parent = nested ? Path.Combine(output, "nested~folder") : output;
        var file = Path.Combine(parent, "notes~backup.txt");
        byte[] bytes = [0, 10, 128, 255];
        var approval = new RunToolAuthorization([fixture.Executable], (_, _) =>
        {
            Directory.CreateDirectory(parent);
            File.WriteAllBytes(file, bytes);
            return 0;
        });

        var result = fixture.Run(fixture.Tool("{FilesIn}", "folder", output), approval);

        Assert.Empty(result.Effect!.Diagnostics);
        Assert.Equal(file, Assert.Single(result.Files));
        Assert.Equal(output, Assert.Single(result.FileRoots!));
        Assert.Equal(bytes, File.ReadAllBytes(result.Files[0]));
    }

    [Fact]
    public void BatchExpandsOrderedPathsAsSeparateArgumentsAndBindsOtherValuesToFirstRow()
    {
        using var fixture = new Fixture();
        var last = fixture.Source("a source.pdf");
        var first = fixture.Source("z résumé.pdf");
        var output = Path.Combine(fixture.Root, "merged.pdf");
        var tool = fixture.Tool("before {FilesIn} after {A} {B}", "file", extra: new()
        {
            ["batch"] = "true", ["input-a"] = "unused", ["input-a-type"] = "String",
            ["input-b"] = output, ["input-b-type"] = "String"
        });
        var graph = new GraphData([fixture.Goto,
            new("sort", 0, 0, new() { ["value"] = "System.FileName", ["descending"] = "true" }),
            new("set-attribute", 0, 0, new() { ["attribute"] = "Tag", ["type"] = "String", ["value"] = "row-{##}" }),
            new("read-attribute", 0, 0, new() { ["attribute"] = "Tag", ["type"] = "String" }),
            new("variable", 0, 0, new() { ["value"] = output }), tool],
            [new(0, 1, "files", "files"), new(0, 2, "files", "files"), new(2, 3, "files", "files"),
                new(1, 5, "files", "files"), new(3, 5, "attribute", "input-a"), new(4, 5, "value", "output-path")]);
        var launches = 0;
        var approval = new RunToolAuthorization([fixture.Executable], (start, _) =>
        {
            Assert.Equal(["before", first, last, "after", "row-01", output], start.ArgumentList);
            File.WriteAllText(output, "merged");
            launches++;
            return 0;
        });

        var result = WorkflowRunner.Run(graph, fixture.Root, fixture.Root, runTool: approval)[5];

        Assert.Equal(1, launches);
        Assert.Equal([output], result.Files);
        Assert.Empty(result.Effect!.Diagnostics);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WiredBatchOverridesTheSavedCheckbox(bool batch)
    {
        using var fixture = new Fixture();
        var first = fixture.Source("a.txt");
        var second = fixture.Source("b.txt");
        var tool = fixture.Tool("{FilesIn}", "original", extra: new() { ["batch"] = batch ? "false" : "true" });
        var graph = new GraphData([fixture.Goto,
            new("variable", 0, 0, new() { ["value"] = batch ? "true" : "false" }, VariableType: PortType.Boolean), tool],
            [new(0, 2, "files", "files"), new(1, 2, "value", "batch")]);
        var projectPath = Path.Combine(fixture.Root, "batch.ndir");
        ProjectFile.Save(projectPath, graph, new(), fixture.Root);
        var project = ProjectFile.Load(projectPath);
        var arguments = new List<string[]>();
        var approval = new RunToolAuthorization([fixture.Executable], (start, _) =>
        {
            arguments.Add(start.ArgumentList.ToArray());
            return 0;
        });

        var result = WorkflowRunner.Run(project.Graph, project.Folder, project.Folder, runTool: approval)[2];

        Assert.Equal([first, second], result.Files);
        Assert.Equal(batch ? [new[] { first, second }] : [new[] { first }, new[] { second }], arguments);
    }

    [Theory]
    [InlineData("--source={FilesIn}")]
    [InlineData("{{FilesIn}}")]
    [InlineData("fixed")]
    [InlineData("{FilesIn} --source={FilesIn}")]
    public void BatchRejectsMissingOrEmbeddedFilesIn(string arguments)
    {
        using var fixture = new Fixture();
        fixture.Source("source.txt");
        var tool = fixture.Tool(arguments, "original", extra: new() { ["batch"] = "true" });
        var approval = new RunToolAuthorization([fixture.Executable], (_, _) => throw new Exception("Unexpected launch"));

        var result = fixture.Run(tool, approval);

        Assert.Contains("standalone {FilesIn}", result.Error);
        Assert.Empty(result.Files);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WatchRunToolChecksItsOutputBeforeLaunching(bool watchedDestination)
    {
        using var fixture = new Fixture();
        var input = fixture.Source("source.txt");
        var parent = watchedDestination ? Path.GetDirectoryName(input)! : fixture.Root;
        var output = Path.Combine(parent, "result.txt");
        var graph = new GraphData([fixture.Goto with { Kind = "watch-folder" },
            fixture.Tool("{FilesIn} {A}", "file", output, new() { ["input-a"] = output, ["input-a-type"] = "String" })],
            [new(0, 1, "files", "files")]);
        var launches = 0;
        var approval = new RunToolAuthorization([fixture.Executable], (start, _) =>
        {
            launches++;
            File.WriteAllText(start.ArgumentList[1], "converted");
            return 0;
        });
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        NodeResult? result = null;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WatchWorkflow.RunAsync(graph, fixture.Root, fixture.Root,
            () => { }, (results, _) => { result = results[1]; stop.Cancel(); }, stop.Token, runTool: approval));
        Assert.NotNull(result);
        Assert.Equal(watchedDestination ? 0 : 1, launches);
        if (watchedDestination)
        {
            Assert.Contains("cannot write into a watched folder", Assert.Single(result.Effect!.Diagnostics).Reason);
            Assert.False(File.Exists(output));
        }
        else
        {
            Assert.Equal([output], result.Files);
            Assert.Equal("converted", File.ReadAllText(output));
        }
    }

    [Fact]
    public async Task WatchIgnoresItsStagedPublicationButKeepsConcurrentAndReplacementArrivals()
    {
        using var fixture = new Fixture();
        var original = fixture.Source("source.txt");
        var inbox = Path.GetDirectoryName(original)!;
        var output = Path.Combine(inbox, "derived.txt");
        var arrival = Path.Combine(inbox, "incoming.txt");
        var graph = new GraphData([fixture.Goto with { Kind = "watch-folder" },
            fixture.Tool("{FilesIn} {StagedOutput}", "file", output)], [new(0, 1, "files", "files")]);
        var launches = 0;
        var approval = new RunToolAuthorization([fixture.Executable], (start, _) =>
        {
            Assert.Equal(1, ++launches);
            Assert.NotEqual(inbox, Path.GetDirectoryName(start.ArgumentList[1]));
            File.WriteAllText(start.ArgumentList[1], "published");
            File.WriteAllText(arrival, "arrived while the tool was running");
            return 0;
        });
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var runs = System.Threading.Channels.Channel.CreateUnbounded<IReadOnlyDictionary<int, NodeResult>>();
        var session = WatchWorkflow.RunAsync(graph, fixture.Root, fixture.Root, () => { },
            (results, _) => runs.Writer.TryWrite(results), stop.Token, runTool: approval);
        try
        {
            var initial = await runs.Reader.ReadAsync(stop.Token);
            Assert.Equal([output], initial[1].Files);
            Assert.Equal("published", File.ReadAllText(output));
            var later = await runs.Reader.ReadAsync(stop.Token);
            Assert.Equal([arrival, original], later[0].Files);
            Assert.Empty(Directory.GetDirectories(inbox));
            using var quiet = new CancellationTokenSource(TimeSpan.FromMilliseconds(900));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runs.Reader.ReadAsync(quiet.Token).AsTask());

            // Replace at the same path with an independently created file of the same size.
            var replacement = Path.Combine(fixture.Root, "replacement.txt");
            File.WriteAllText(replacement, "different");
            File.Delete(output);
            File.Move(replacement, output);
            var replaced = await runs.Reader.ReadAsync(stop.Token);
            Assert.Equal([output, arrival, original], replaced[0].Files);
            Assert.Equal("different", File.ReadAllText(output));
            Assert.Equal(1, launches);
        }
        finally
        {
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session);
        }
    }

    [Theory]
    [InlineData("success")]
    [InlineData("failed")]
    [InlineData("collision")]
    [InlineData("empty collision")]
    [InlineData("empty output")]
    [InlineData("cancelled")]
    [InlineData("link")]
    public void StagedOutputFolderPublishesOnlyAVerifiedTree(string outcome)
    {
        using var fixture = new Fixture();
        var input = fixture.Source("source.txt");
        var output = Path.Combine(fixture.Root, "derived files");
        var tool = fixture.Tool("{FilesIn} {StagedOutputFolder}", "folder", output);
        using var stop = new CancellationTokenSource();
        var launches = 0;
        var approval = new RunToolAuthorization([fixture.Executable], (start, _) =>
        {
            launches++;
            Assert.Equal(input, start.ArgumentList[0]);
            Assert.Equal(2, start.ArgumentList.Count);
            var stage = start.ArgumentList[1];
            Assert.NotEqual(output, stage);
            Assert.Empty(Directory.EnumerateFileSystemEntries(stage));
            Assert.False(Directory.Exists(output));
            if (outcome == "empty output") return 0;
            Directory.CreateDirectory(Path.Combine(stage, "nested"));
            File.WriteAllText(Path.Combine(stage, "index.txt"), "index");
            File.WriteAllText(Path.Combine(stage, "nested", "part.txt"), "part");
            if (outcome is "collision" or "empty collision")
            {
                Directory.CreateDirectory(output);
                if (outcome == "collision") File.WriteAllText(Path.Combine(output, "sentinel.txt"), "keep");
            }
            if (outcome == "link") CreateDirectoryLink(Path.Combine(stage, "alias"), Path.GetDirectoryName(input)!);
            if (outcome == "cancelled") stop.Cancel();
            return outcome == "failed" ? 1 : 0;
        });

        if (outcome == "cancelled")
            Assert.ThrowsAny<OperationCanceledException>(() => fixture.Run(tool, approval, stop.Token));
        else
        {
            var result = fixture.Run(tool, approval);
            if (outcome == "success")
            {
                Assert.Equal([Path.Combine(output, "index.txt"), Path.Combine(output, "nested", "part.txt")], result.Files);
                Assert.Equal([output, output], result.FileRoots);
            }
            else
            {
                Assert.Empty(result.Files);
                Assert.Single(result.Effect!.Diagnostics);
            }
        }
        Assert.Equal(1, launches);
        Assert.Empty(Directory.GetDirectories(fixture.Root, ".nodedir-*.tmp"));
        Assert.Equal("original", File.ReadAllText(input));
        if (outcome == "success") Assert.Equal("part", File.ReadAllText(Path.Combine(output, "nested", "part.txt")));
        else if (outcome == "collision") Assert.Equal("keep", File.ReadAllText(Assert.Single(Directory.GetFiles(output))));
        else if (outcome == "empty collision") Assert.Empty(Directory.EnumerateFileSystemEntries(output));
        else Assert.False(Directory.Exists(output));
    }

    [Theory]
    [InlineData("file", "{StagedOutputFolder}")]
    [InlineData("folder", "--dest={StagedOutputFolder}")]
    [InlineData("folder", "{StagedOutputFolder} {StagedOutputFolder}")]
    [InlineData("folder", "{StagedOutputFolder} {StagedOutput}")]
    public void StagedOutputFolderRequiresOneStandaloneFolderOperand(string kind, string argument)
    {
        using var fixture = new Fixture();
        fixture.Source("source.txt");
        var approval = new RunToolAuthorization([fixture.Executable], (_, _) => throw new Exception("Unexpected launch"));
        var destination = Path.Combine(fixture.Root, "output");
        var result = fixture.Run(fixture.Tool("{FilesIn} " + argument, kind, destination), approval);
        Assert.Contains("standalone {StagedOutputFolder}", result.Error);
        Assert.False(Path.Exists(destination));
    }

    [Fact]
    public async Task WatchPublishesStagedOutputFolderWithoutRetriggering()
    {
        using var fixture = new Fixture();
        var original = fixture.Source("source.txt");
        var inbox = Path.GetDirectoryName(original)!;
        var output = Path.Combine(inbox, "results");
        var watch = fixture.Goto with { Kind = "watch-folder" };
        watch.Parameters["new-files-only"] = "true";
        var graph = new GraphData([watch, fixture.Tool("{FilesIn} {StagedOutputFolder}", "folder", output)],
            [new(0, 1, "files", "files")]);
        var arrival = Path.Combine(inbox, "arrival.txt");
        var released = Path.Combine(inbox, "released.txt");
        var approval = new RunToolAuthorization([fixture.Executable], (start, _) =>
        {
            Assert.Equal(arrival, start.ArgumentList[0]);
            File.WriteAllText(Path.Combine(start.ArgumentList[1], "one.txt"), "one");
            File.WriteAllText(Path.Combine(start.ArgumentList[1], "two.txt"), "two");
            File.WriteAllText(released, "independent arrival");
            return 0;
        });
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var runs = System.Threading.Channels.Channel.CreateUnbounded<IReadOnlyDictionary<int, NodeResult>>();
        var session = WatchWorkflow.RunAsync(graph, fixture.Root, fixture.Root, () => File.WriteAllText(arrival, "first arrival"),
            (results, _) => runs.Writer.TryWrite(results), stop.Token, runTool: approval);
        try
        {
            var first = await runs.Reader.ReadAsync(stop.Token);
            Assert.Equal([Path.Combine(output, "one.txt"), Path.Combine(output, "two.txt")], first[1].Files);
            Assert.Equal([released], (await runs.Reader.ReadAsync(stop.Token))[0].Files);
            Assert.Equal(output, Assert.Single(Directory.GetDirectories(inbox)));
            using var quiet = new CancellationTokenSource(TimeSpan.FromMilliseconds(900));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runs.Reader.ReadAsync(quiet.Token).AsTask());
        }
        finally
        {
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateHardLinkW", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string link, string existing, nint security);

    private static void CreateDirectoryLink(string path, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(path, target);
            return;
        }
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe",
            $"/d /c mklink /j \"{path}\" \"{target}\"") { UseShellExecute = false, RedirectStandardError = true })!;
        Assert.True(process.WaitForExit(5000) && process.ExitCode == 0, process.StandardError.ReadToEnd());
    }

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("ndir-run-tool-").FullName;
        public string Executable { get; }
        public SavedNode Goto => new("goto", 0, 0, new() { ["value"] = "input" });

        public Fixture()
        {
            Directory.CreateDirectory(Path.Combine(Root, "input"));
            Executable = Path.Combine(Root, "Fixture Tool.exe");
            File.WriteAllText(Executable, "only the injected launcher runs");
        }

        public string Source(string name)
        {
            var path = Path.Combine(Root, "input", name);
            File.WriteAllText(path, "original");
            return path;
        }

        public SavedNode Tool(string arguments, string kind, string path = "", Dictionary<string, string>? extra = null) =>
            new("run-tool", 0, 0, new(extra ?? new())
            {
                ["expression"] = $"\"{Executable}\" {arguments}", ["output-kind"] = kind, ["output-path"] = path
            });

        public NodeResult Run(SavedNode tool, RunToolAuthorization approval, CancellationToken token = default) =>
            WorkflowRunner.Run(new GraphData([Goto, tool], [new(0, 1, "files", "files")]), Root, Root, token, runTool: approval)[1];

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
