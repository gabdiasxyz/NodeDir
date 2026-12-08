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
