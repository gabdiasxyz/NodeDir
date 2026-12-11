using NodeDir.Core;

namespace NodeDir.Tests;

public sealed class FileRenameTests : IDisposable
{
    private readonly DirectoryInfo _sandbox = Directory.CreateTempSubdirectory("nodedir-rename-");

    [Fact]
    public void SavedRenameKeepsReferencesLiteralBesideCapturesAndSequences()
    {
        var source = Add("$1{###}.txt");
        const string pattern = "^([A$1{###}]+)$";
        var expected = Target("$1{###}-000-{" + pattern + "}.txt");
        var graph = new GraphData([new("goto", 0, 0, new() { ["value"] = "." }),
            new("variable", 0, 0, new() { ["value"] = "^([A$1{{###}}]+)$" }),
            new("rename", 0, 0, new() { ["value"] = "^.+$", ["replacement"] = "${1}-{###}-{{{RegexPattern}}}" })],
            [new(0, 2, "files", "files"), new(1, 2, "value", "value")]);
        var path = Target("recipe.ndir");
        ProjectFile.Save(path, graph, new(), _sandbox.FullName);
        var saved = ProjectFile.Load(path);
        Assert.Contains(expected, WorkflowRunner.Preview(saved.Graph, saved.Folder, saved.Folder)[2].Files);
        Assert.False(File.Exists(expected));
        Assert.Contains(expected, WorkflowRunner.Run(saved.Graph, saved.Folder, saved.Folder)[2].Files);
        Assert.False(File.Exists(source));
    }

    [Theory]
    [InlineData("9007199254740993 / 1 = 9007199254740992", "distinct")]
    [InlineData("1 / 3 = 0.3333333333333333333333333333", "equal")]
    [InlineData("9007199254740993 / 1.0 = 9007199254740993", "equal")]
    [InlineData("(2147483647 + 1) * 2 = 4294967296", "equal")]
    public void SavedRenameUsesDecimalArithmeticBeforeChoosingAName(string condition, string expectedName)
    {
        var folder = _sandbox.CreateSubdirectory("files");
        var source = Path.Combine(folder.FullName, "source.txt");
        var bytes = new byte[] { 0, 0xBB, 0xFF };
        File.WriteAllBytes(source, bytes);
        var expected = Path.Combine(folder.FullName, expectedName + ".txt");
        var graph = new GraphData([new("goto", 0, 0, new() { ["value"] = "files" }),
            new("rename", 0, 0, new() { ["value"] = "^source$", ["replacement"] = "$(if(" + condition + ", 'equal', 'distinct'))" })],
            [new(0, 1, "files", "files")]);
        var path = Target("decimal.ndir");
        ProjectFile.Save(path, graph, new(), _sandbox.FullName);
        var saved = ProjectFile.Load(path);
        var preview = WorkflowRunner.Preview(saved.Graph, saved.Folder, saved.Folder)[1];
        Assert.Null(preview.Error);
        Assert.Equal(expected, Assert.Single(preview.Files));
        Assert.Equal(1, preview.Effect!.Succeeded);
        Assert.Empty(preview.Effect.Diagnostics);
        Assert.Equal(source, Assert.Single(Directory.GetFiles(folder.FullName)));
        Assert.Equal(bytes, File.ReadAllBytes(source));

        var run = WorkflowRunner.Run(saved.Graph, saved.Folder, saved.Folder)[1];
        Assert.Null(run.Error);
        Assert.Equal(preview.Files, run.Files);
        Assert.Equal(1, run.Effect!.Succeeded);
        Assert.Empty(run.Effect.Diagnostics);
        Assert.Equal(expected, Assert.Single(Directory.GetFiles(folder.FullName)));
        Assert.Equal(bytes, File.ReadAllBytes(expected));
    }

    [Fact]
    public void PromotedRenameReplacementKeepsNumberingEscapesAndReferences()
    {
        var source = Add("A.txt");
        const string pattern = "^(A)$";
        var subnet = new SavedNode("subnet", 0, 0, new() { ["replacement"] = "$1{###}-{{###}}-{Suffix}-$(([Row Index] + 1) + '$1')", ["suffix"] = "$1{{###}}" },
            Name: "Rename recipe", Network: new([
                new("input", 0, 0, new(), Port: new("files", "Files", PortType.Files)),
                new("input", 0, 0, new(), Port: new("replacement", "Replacement", PortType.String,
                    new("replacement", "Replacement", PortType.String, ""))),
                new("input", 0, 0, new(), Port: new("suffix", "Suffix", PortType.String,
                    new("suffix", "Suffix", PortType.String, ""))),
                new("rename", 0, 0, new() { ["value"] = pattern, ["replacement"] = "dormant" }),
                new("output", 0, 0, new(), Port: new("result", "Result", PortType.Files))],
                [new(0, 3, "port", "files"), new(1, 3, "port", "replacement"), new(3, 4, "files", "port")]));
        var graph = new GraphData([new("goto", 0, 0, new() { ["value"] = "." }), subnet], [new(0, 1, "files", "files")]);
        var expected = Target("A000-{###}-$1{###}-1$1.txt");
        Assert.Equal(expected, Assert.Single(WorkflowRunner.Preview(graph, _sandbox.FullName, _sandbox.FullName)[1].Files));
        Assert.True(File.Exists(source));
        Assert.Equal(expected, Assert.Single(WorkflowRunner.Run(graph, _sandbox.FullName, _sandbox.FullName)[1].Files));
        Assert.False(File.Exists(source));
    }

    [Fact]
    public void NumberingDoesNotChangeCaptureGroupSyntaxAndCountsTheInputOrder()
    {
        var untouched = Add("ignored.txt");
        var source = Add("sample_A.PNG");
        var expected = Target("A001.PNG");
        var files = new[] { untouched, source };
        var preview = FileRename.Plan(files, "^sample_(.)$", "$1{###}", new PathReservations(), default);
        Assert.Equal([untouched, expected], preview.Files);
        Assert.Equal(expected, Assert.Single(preview.ChangedPaths));
        Assert.False(File.Exists(expected));
        Assert.True(File.Exists(source));
        var run = FileRename.Execute(files, "^sample_(.)$", "$1{###}", default);
        Assert.Equal(preview.Files, run.Files);
        Assert.Equal("sample_A.PNG", File.ReadAllText(expected));
        Assert.False(File.Exists(source));
    }

    [Fact]
    public void RenameSkipsExistingDestinationsWithoutOverwritingOrStoppingTheBatch()
    {
        var source = Add("screen_A.png");
        var next = Add("screen_B.png");
        var existing = Add("photo_A.png");
        var expected = Target("photo_B.png");
        var files = new[] { source, next };
        var preview = FileRename.Plan(files, "^screen_", "photo_", new PathReservations(), default);
        Assert.Equal(expected, Assert.Single(preview.Files));
        Assert.True(Assert.Single(preview.Notices).Skipped);
        var run = FileRename.Execute(files, "^screen_", "photo_", default);
        Assert.Equal(expected, Assert.Single(run.Files));
        Assert.True(Assert.Single(run.Notices).Skipped);
        Assert.Equal("photo_A.png", File.ReadAllText(existing));
        Assert.Equal("screen_A.png", File.ReadAllText(source));
        Assert.Equal("screen_B.png", File.ReadAllText(expected));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReusedRenameSourceCannotFeedRemoveAfterFileSetOperations(bool preview)
    {
        var reused = Add("1.txt");
        var second = Add("x.txt");
        var first = Target("0.txt");
        var graph = new GraphData([
            new("goto", 0, 0, new() { ["value"] = "." }),
            new("select-range", 0, 0, new() { ["value"] = "0", ["end"] = "0" }),
            new("file-set-operations", 0, 0, new()),
            new("rename", 0, 0, new() { ["value"] = "^.+$", ["replacement"] = "{#}" }),
            new("select-range", 0, 0, new() { ["value"] = "2", ["end"] = "2" }),
            new("remove", 0, 0, new()),
        ], [new(0, 1, "files", "files"), new(0, 2, "files", "files"), new(1, 2, "files", "files-b"),
            new(2, 3, "files", "files"), new(3, 4, "files", "files"), new(4, 5, "files", "files")]);
        var results = preview
            ? WorkflowRunner.Preview(graph, _sandbox.FullName, _sandbox.FullName)
            : WorkflowRunner.Run(graph, _sandbox.FullName, _sandbox.FullName);

        Assert.Equal([reused, second, reused], results[2].Files);
        Assert.Equal(preview ? new[] { ("1.txt", "1.txt"), ("x.txt", "x.txt") }
            : new[] { ("0.txt", "1.txt"), ("1.txt", "x.txt") }, Snapshot());
        Assert.Equal([first, reused], results[3].Files);
        Assert.Equal(2, results[3].Effect!.Succeeded);
        var stale = Assert.Single(results[3].Effect!.Diagnostics);
        Assert.Equal(reused, stale.Path);
        Assert.True(stale.Skipped);
        Assert.Empty(results[4].Files);
        Assert.False(results[5].PreviewDeferred);
        Assert.Equal(0, results[5].Effect!.Succeeded);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RenameSkipsAnAliasOfAReusedSourceWithoutCompactingNumbers(bool preview)
    {
        var reused = Add("1.txt");
        var second = Add("x.txt");
        var alias = Target(Path.Combine(".", "1.txt"));
        var next = Add("y.txt");
        var files = new[] { reused, second, alias, next };
        var batch = preview
            ? FileRename.Plan(files, "^.+$", "{#}", new PathReservations(), default)
            : FileRename.Execute(files, "^.+$", "{#}", default);

        Assert.Equal([Target("0.txt"), reused, Target("3.txt")], batch.Files);
        Assert.Equal(alias, Assert.Single(batch.Notices).Path);
        Assert.Equal(preview ? new[] { ("1.txt", "1.txt"), ("x.txt", "x.txt"), ("y.txt", "y.txt") }
            : new[] { ("0.txt", "1.txt"), ("1.txt", "x.txt"), ("3.txt", "y.txt") }, Snapshot());
    }

    [Theory]
    [InlineData("../elsewhere")]
    [InlineData("folder/file")]
    [InlineData("")]
    public void RenameCannotLeaveItsFolderOrRemoveTheBaseName(string replacement)
    {
        var source = Add("screen.png");
        var run = FileRename.Execute([source], "^.+$", replacement, default);
        Assert.Empty(run.Files);
        Assert.False(Assert.Single(run.Notices).Skipped);
        Assert.Equal(source, Assert.Single(Directory.EnumerateFiles(_sandbox.FullName)));
    }

    [Fact]
    public void CaseOnlyChangeRenamesTheActualDirectoryEntry()
    {
        var source = Add("photo.png");
        var run = FileRename.Execute([source], "^photo$", "PHOTO", default);
        Assert.Equal(Target("PHOTO.png"), Assert.Single(run.Files));
        Assert.Equal("PHOTO.png", Path.GetFileName(Assert.Single(Directory.EnumerateFiles(_sandbox.FullName))));
    }

    private (string Name, string Contents)[] Snapshot() => _sandbox.EnumerateFiles()
        .OrderBy(file => file.Name, StringComparer.Ordinal)
        .Select(file => (file.Name, File.ReadAllText(file.FullName))).ToArray();

    private string Target(string name) => Path.Combine(_sandbox.FullName, name);

    private string Add(string name)
    {
        var path = Target(name);
        File.WriteAllText(path, name);
        return path;
    }

    public void Dispose() => _sandbox.Delete(recursive: true);
}
