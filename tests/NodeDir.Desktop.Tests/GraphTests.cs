using System.IO;
using System.Diagnostics;
using NodeDir.Desktop;

namespace NodeDir.Desktop.Tests;

public sealed class GraphTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("nodedir-").FullName;

    [Fact]
    public void ASecondBranchCannotRenameAReplacementFileThroughADirectoryJunction()
    {
        var real = Directory.CreateDirectory(Path.Combine(_folder, "real")).FullName;
        var alias = CreateJunction(real);
        File.WriteAllText(Path.Combine(real, "001.txt"), "first");
        File.WriteAllText(Path.Combine(real, "x.txt"), "second");
        var graph = new WorkflowGraph();
        var source = graph.Add(NodeKind.GoTo);
        source.Value = real;
        var aliasSource = graph.Add(NodeKind.GoTo);
        aliasSource.Value = alias;
        var sort = graph.Add(NodeKind.Sort);
        var first = graph.Add(NodeKind.Rename);
        first.Replacement = "{###}";
        var stale = graph.Add(NodeKind.Rename);
        stale.Replacement = "wrong_{###}";
        Assert.True(graph.Connect(source.Output, sort.Input));
        Assert.True(graph.Connect(sort.Output, first.Input));
        Assert.True(graph.Connect(aliasSource.Output, stale.Input));

        var preview = graph.Capture(_folder)();
        var run = graph.CaptureRun(_folder, default, _folder)();
        Assert.Empty(preview[stale].Files);
        Assert.Empty(run[stale].Files);
        Assert.Equal("first", File.ReadAllText(Path.Combine(real, "000.txt")));
        Assert.Equal("second", File.ReadAllText(Path.Combine(real, "001.txt")));
        Assert.Empty(Directory.GetFiles(real, "wrong_*.txt"));
    }

    [Theory]
    [InlineData("^.+$")]
    [InlineData("^no-match$")]
    public void ASecondBranchCannotUsePathsReplacedByAnEarlierRename(string pattern)
    {
        File.WriteAllText(Path.Combine(_folder, "001.txt"), "first");
        File.WriteAllText(Path.Combine(_folder, "x.txt"), "second");
        var graph = new WorkflowGraph();
        var source = graph.Add(NodeKind.GoTo);
        source.Value = _folder;
        var sort = graph.Add(NodeKind.Sort);
        var first = graph.Add(NodeKind.Rename);
        first.Replacement = "{###}";
        var stale = graph.Add(NodeKind.Rename);
        stale.Value = pattern;
        stale.Replacement = "wrong_{###}";
        Assert.True(graph.Connect(source.Output, sort.Input));
        Assert.True(graph.Connect(sort.Output, first.Input));
        Assert.True(graph.Connect(sort.Output, stale.Input));

        var preview = graph.Capture(_folder)();
        Assert.Empty(preview[stale].Files);
        Assert.Equal(2, preview[stale].Effect!.Diagnostics.Count);

        var run = graph.CaptureRun(_folder, default, _folder)();
        Assert.Empty(run[stale].Files);
        Assert.Equal(2, run[stale].Effect!.Diagnostics.Count);
        Assert.Equal("first", File.ReadAllText(Path.Combine(_folder, "000.txt")));
        Assert.Equal("second", File.ReadAllText(Path.Combine(_folder, "001.txt")));
        Assert.False(File.Exists(Path.Combine(_folder, "x.txt")));
        Assert.Empty(Directory.EnumerateFiles(_folder, "wrong_*.txt"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FreshFolderSelectionAfterRenameIsDeferredUntilRun(bool explicitSource)
    {
        var original = Path.Combine(_folder, "a.txt");
        var remaining = Path.Combine(_folder, "b.txt");
        var renamed = Path.Combine(_folder, "z.txt");
        File.WriteAllText(original, "first");
        File.WriteAllText(remaining, "second");
        var graph = new WorkflowGraph();
        var source = graph.Add(NodeKind.GoTo);
        var rename = graph.Add(NodeKind.Rename);
        rename.Value = "^a$";
        rename.Replacement = "z";
        Assert.True(graph.Connect(source.Output, rename.Input));
        var freshSource = explicitSource ? graph.Add(NodeKind.GoTo) : null;
        var range = graph.Add(NodeKind.SelectRange);
        range.End = "0";
        if (freshSource is not null)
            Assert.True(graph.Connect(freshSource.Output, range.Input));
        var extensionFilter = graph.Add(NodeKind.FilterByExtension);
        extensionFilter.Value = ".txt";
        Assert.True(graph.Connect(range.Output, extensionFilter.Input));

        var preview = graph.Capture(_folder)();
        Assert.Contains(renamed, preview[rename].Files);
        Assert.Contains("Use Run", preview[freshSource ?? range].Error);
        Assert.Empty(preview[range].Files);
        Assert.Contains("Use Run", preview[extensionFilter].Error);
        Assert.Empty(preview[extensionFilter].Files);
        Assert.True(File.Exists(original));
        Assert.False(File.Exists(renamed));

        var run = graph.CaptureRun(_folder, default, _folder)();
        Assert.Null(run[range].Error);
        Assert.Equal(remaining, Assert.Single(run[extensionFilter].Files));
    }

    [Fact]
    public void DeferredCopyPreventsALaterBranchFromPredictingTheSameOutput()
    {
        var independent = Directory.CreateDirectory(Path.Combine(_folder, "independent")).FullName;
        var destination = Directory.CreateDirectory(Path.Combine(_folder, "out")).FullName;
        var expected = Path.Combine(destination, "shared.txt");
        File.WriteAllText(Path.Combine(_folder, "a.txt"), "first");
        File.WriteAllText(Path.Combine(independent, "shared.txt"), "second");
        var graph = new WorkflowGraph();
        var source = graph.Add(NodeKind.GoTo);
        var independentSource = graph.Add(NodeKind.GoTo);
        independentSource.Value = independent;
        var rename = graph.Add(NodeKind.Rename);
        rename.Value = "^a$";
        rename.Replacement = "shared";
        var fresh = graph.Add(NodeKind.GoTo);
        var first = graph.Add(NodeKind.Copy);
        first.Value = destination;
        var second = graph.Add(NodeKind.Copy);
        second.Value = destination;
        var listing = graph.Add(NodeKind.GoTo);
        listing.Value = destination;
        Assert.True(graph.Connect(source.Output, rename.Input));
        Assert.True(graph.Connect(fresh.Output, first.Input));
        Assert.True(graph.Connect(independentSource.Output, second.Input));

        var preview = graph.Capture(_folder)();
        Assert.Contains("Use Run", preview[first].Error);
        Assert.Contains("Use Run", preview[second].Error);
        Assert.Empty(preview[second].Files);
        Assert.Contains("Use Run", preview[listing].Error);
        Assert.False(File.Exists(expected));

        var run = graph.CaptureRun(_folder, default, _folder)();
        Assert.Equal(expected, Assert.Single(run[first].Files));
        Assert.True(Assert.Single(run[second].Effect!.Diagnostics).Skipped);
        Assert.Equal(expected, Assert.Single(run[listing].Files));
        Assert.Equal("first", File.ReadAllText(expected));
    }

    [Fact]
    public void CopyThenRenameNumbersTenPngsWithoutTouchingOriginals()
    {
        var sourceFolder = Directory.CreateDirectory(Path.Combine(_folder, "Screenshots")).FullName;
        var destination = Path.Combine(sourceFolder, "a");
        var originals = Enumerable.Range(1, 11).Select(i => $"screen_{i:D2}.png").ToArray();
        foreach (var name in originals)
            File.WriteAllText(Path.Combine(sourceFolder, name), name);
        File.WriteAllText(Path.Combine(sourceFolder, "ignored.jpg"), "ignored");
        var graph = new WorkflowGraph();
        var source = graph.Add(NodeKind.GoTo);
        source.Value = "Screenshots";
        var extensionFilter = graph.Add(NodeKind.FilterByExtension);
        extensionFilter.Value = ".png";
        var sort = graph.Add(NodeKind.Sort);
        var range = graph.Add(NodeKind.SelectRange);
        range.End = "9";
        var copy = graph.Add(NodeKind.Copy);
        copy.Value = "Screenshots/a";
        var rename = graph.Add(NodeKind.Rename);
        rename.Value = @"^screen_\d+$";
        rename.Replacement = "foto_{###}";
        var downstream = graph.Add(NodeKind.FilterByExtension);
        downstream.Value = ".png";
        var chain = new[] { source, extensionFilter, sort, range, copy, rename, downstream };
        foreach (var (from, to) in chain.Zip(chain.Skip(1)))
            Assert.True(graph.Connect(from.Output, to.Input));
        var project = Path.Combine(_folder, "Rename Screenshots.ndir");
        ProjectFile.Save(project, graph, new(), _folder);
        graph = ProjectFile.Load(project).Graph;
        var expected = Enumerable.Range(0, 10).Select(i => Path.Combine(destination, $"foto_{i:D3}.png")).ToArray();

        var preview = graph.Capture(_folder, pathBase: _folder)();
        Assert.Equal(expected, preview[graph.Nodes[6]].Files);
        Assert.All(expected, file => Assert.Contains(file, preview[graph.Nodes[6]].PlannedFiles!));
        Assert.False(Directory.Exists(destination));

        var run = graph.CaptureRun(_folder, default, _folder)();
        Assert.Equal(expected, run[graph.Nodes[6]].Files);
        Assert.Equal(expected, Directory.GetFiles(destination).Order(StringComparer.Ordinal).ToArray());
        for (var i = 0; i < expected.Length; i++)
            Assert.Equal(originals[i], File.ReadAllText(expected[i]));
        foreach (var name in originals)
            Assert.Equal(name, File.ReadAllText(Path.Combine(sourceFolder, name)));
    }

    [Fact]
    public void SortingPlannedCopiesDoesNotPredictASelectionFromMissingMetadata()
    {
        File.WriteAllText(Path.Combine(_folder, "short.txt"), "a");
        File.WriteAllText(Path.Combine(_folder, "long.txt"), "longer");
        var destination = Path.Combine(_folder, "out");
        var graph = new WorkflowGraph();
        var source = graph.Add(NodeKind.GoTo);
        source.Value = _folder;
        var copy = graph.Add(NodeKind.Copy);
        copy.Value = destination;
        var sort = graph.Add(NodeKind.Sort);
        sort.Value = "System.Size";
        sort.Descending = true;
        var range = graph.Add(NodeKind.SelectRange);
        range.End = "0";
        Assert.True(graph.Connect(source.Output, copy.Input));
        Assert.True(graph.Connect(copy.Output, sort.Input));
        Assert.True(graph.Connect(sort.Output, range.Input));

        var preview = graph.Capture(_folder)();
        Assert.Equal(2, preview[copy].Files.Count);
        Assert.Contains("Run", preview[sort].Error);
        Assert.Empty(preview[range].Files);
        Assert.False(Directory.Exists(destination));
        var run = graph.CaptureRun(_folder, default, _folder)();
        Assert.Equal(Path.Combine(destination, "long.txt"), Assert.Single(run[range].Files));
    }

    [Fact]
    public void ConnectedNodesEvaluateActualFilesWithoutMutatingThem()
    {
        foreach (var name in new[] { "b.jpg", "a.JPG", "c.txt" })
            File.WriteAllText(Path.Combine(_folder, name), name);

        var graph = new WorkflowGraph();
        var range = graph.Add(NodeKind.SelectRange);
        var sort = graph.Add(NodeKind.Sort);
        var extensionFilter = graph.Add(NodeKind.FilterByExtension);
        var source = graph.Add(NodeKind.GoTo);
        source.Value = _folder;
        sort.Descending = true;
        range.End = "0";
        Assert.True(graph.Connect(source.Output, extensionFilter.Input));
        Assert.True(graph.Connect(extensionFilter.Output, sort.Input));
        Assert.True(graph.Connect(sort.Output, range.Input));

        var results = graph.Capture(_folder)();
        Assert.Equal(3, results[source].Files.Count);
        Assert.Equal(2, results[extensionFilter].Files.Count);
        Assert.Equal("b.jpg", Path.GetFileName(results[sort].Files[0]));
        Assert.Equal("b.jpg", Path.GetFileName(Assert.Single(results[range].Files)));
        Assert.Equal(3, Directory.GetFiles(_folder).Length);
    }

    [Fact]
    public void RejectsCyclesSameDirectionAndInputsOnSources()
    {
        var graph = new WorkflowGraph();
        var source = graph.Add(NodeKind.GoTo);
        var extensionFilter = graph.Add(NodeKind.FilterByExtension);
        var sort = graph.Add(NodeKind.Sort);
        Assert.True(graph.Connect(sort.Input, extensionFilter.Output));
        Assert.False(graph.Connect(sort.Output, extensionFilter.Input));
        Assert.False(graph.Connect(sort.Output, sort.Input));
        Assert.False(graph.Connect(extensionFilter.Output, sort.Output));
        Assert.False(graph.Connect(sort.Output, source.Input));
        Assert.Single(graph.Links);
    }

    [Fact]
    public void EmptyBranchDoesNotFallBackAndErrorsStayOnTheirBranch()
    {
        File.WriteAllText(Path.Combine(_folder, "photo.jpg"), "photo");
        var graph = new WorkflowGraph();
        var extensionFilter = graph.Add(NodeKind.FilterByExtension);
        extensionFilter.Value = ".png";
        var empty = graph.Add(NodeKind.SelectRange);
        graph.Connect(extensionFilter.Output, empty.Input);
        var broken = graph.Add(NodeKind.SelectRange);
        broken.Value = "-1";
        var blocked = graph.Add(NodeKind.Sort);
        graph.Connect(broken.Output, blocked.Input);

        var results = graph.Capture(_folder)();
        Assert.Empty(results[empty].Files);
        Assert.Null(results[empty].Error);
        Assert.NotNull(results[broken].Error);
        Assert.Contains("upstream", results[blocked].Error);
    }

    [Fact]
    public void CapturingFreezesSettingsAndRewiringReplacesTheInput()
    {
        File.WriteAllText(Path.Combine(_folder, "photo.jpg"), "photo");
        var graph = new WorkflowGraph();
        var first = graph.Add(NodeKind.FilterByExtension);
        var second = graph.Add(NodeKind.FilterByExtension);
        second.Value = ".png";
        var range = graph.Add(NodeKind.SelectRange);
        graph.Connect(first.Output, range.Input);
        var captured = graph.Capture(_folder);
        graph.Connect(second.Output, range.Input);
        first.Value = ".png";

        Assert.Same(second, Assert.Single(graph.Links).From.Node);
        Assert.Single(captured()[range].Files);
        Assert.Empty(graph.Capture(_folder)()[range].Files);
        graph.Remove(second);
        Assert.Empty(graph.Links);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CopyPreviewSkipsAnOutputAlreadyPlannedThroughADirectoryJunction(bool nestedDestination)
    {
        var real = Directory.CreateDirectory(Path.Combine(_folder, "real")).FullName;
        var alias = CreateJunction(real);
        var realDestination = nestedDestination ? Path.Combine(real, "new") : real;
        var aliasDestination = nestedDestination ? Path.Combine(alias, "new") : alias;
        var expected = Path.Combine(realDestination, "photo.txt");
        File.WriteAllText(Path.Combine(_folder, "photo.txt"), "original");
        var graph = new WorkflowGraph();
        var source = graph.Add(NodeKind.GoTo);
        var first = graph.Add(NodeKind.Copy);
        first.Value = realDestination;
        var second = graph.Add(NodeKind.Copy);
        second.Value = aliasDestination;
        Assert.True(graph.Connect(source.Output, first.Input));
        Assert.True(graph.Connect(source.Output, second.Input));

        var preview = graph.Capture(_folder)();
        Assert.Equal(expected, Assert.Single(preview[first].Files));
        Assert.Empty(preview[second].Files);
        Assert.True(Assert.Single(preview[second].Effect!.Diagnostics).Skipped);
        Assert.False(File.Exists(expected));

        var run = graph.CaptureRun(_folder, default, _folder)();
        Assert.Equal(expected, Assert.Single(run[first].Files));
        Assert.Empty(run[second].Files);
        Assert.True(Assert.Single(run[second].Effect!.Diagnostics).Skipped);
        Assert.Equal("original", File.ReadAllText(expected));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CopyPreviewDefersExtendedLengthDriveAliases(bool extendedFirst)
    {
        var destination = Path.Combine(_folder, "new");
        var expected = Path.Combine(destination, "photo.txt");
        File.WriteAllText(Path.Combine(_folder, "photo.txt"), "original");
        var graph = new WorkflowGraph();
        var source = graph.Add(NodeKind.GoTo);
        var first = graph.Add(NodeKind.Copy);
        var second = graph.Add(NodeKind.Copy);
        var extended = extendedFirst ? first : second;
        (extendedFirst ? second : first).Value = destination;
        extended.Value = @"\\?\" + destination;
        Assert.True(graph.Connect(source.Output, first.Input));
        Assert.True(graph.Connect(source.Output, second.Input));

        var preview = graph.Capture(_folder)();
        Assert.Contains("Use Run", preview[extended].Error);
        Assert.Empty(preview[extended].Files);
        if (extendedFirst)
            Assert.Contains("Use Run", preview[second].Error);
        else
            Assert.Equal(expected, Assert.Single(preview[first].Files));
        Assert.False(Directory.Exists(destination));

        var run = graph.CaptureRun(_folder, default, _folder)();
        Assert.Single(run[first].Files);
        Assert.True(Assert.Single(run[second].Effect!.Diagnostics).Skipped);
        Assert.Equal("original", File.ReadAllText(expected));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FolderListingDoesNotPreviewBeforeACopyThroughTheOtherDriveSpelling(bool extendedCopy)
    {
        var destination = Directory.CreateDirectory(Path.Combine(_folder, "out")).FullName;
        var original = Path.Combine(_folder, "photo.txt");
        var copied = Path.Combine(destination, "photo.txt");
        File.WriteAllText(original, "original");
        var graph = new WorkflowGraph();
        var source = graph.Add(NodeKind.GoTo);
        var copy = graph.Add(NodeKind.Copy);
        copy.Value = extendedCopy ? Extended(destination) : destination;
        var listing = graph.Add(NodeKind.GoTo);
        listing.Value = extendedCopy ? destination : Extended(destination);
        Assert.True(graph.Connect(source.Output, copy.Input));

        var preview = graph.Capture(_folder)();
        Assert.True(preview[listing].PreviewDeferred);
        Assert.Empty(preview[listing].Files);
        if (extendedCopy)
            Assert.True(preview[copy].PreviewDeferred);
        else
            Assert.Equal(copied, Assert.Single(preview[copy].Files));
        Assert.False(File.Exists(copied));

        var run = graph.CaptureRun(_folder, default, _folder)();
        Assert.Equal(Path.Combine(copy.Value, "photo.txt"), Assert.Single(run[copy].Files));
        Assert.Equal(Path.Combine(listing.Value, "photo.txt"), Assert.Single(run[listing].Files));
        Assert.Equal("original", File.ReadAllText(copied));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CachedDriveAliasSelectionCannotRenameAReplacementFile(bool extendedMutation)
    {
        File.WriteAllText(Path.Combine(_folder, "001.txt"), "first");
        File.WriteAllText(Path.Combine(_folder, "x.txt"), "second");
        var graph = new WorkflowGraph();
        var source = graph.Add(NodeKind.GoTo);
        source.Value = extendedMutation ? Extended(_folder) : _folder;
        var cached = graph.Add(NodeKind.GoTo);
        cached.Value = extendedMutation ? _folder : Extended(_folder);
        var rename = graph.Add(NodeKind.Rename);
        rename.Replacement = "{###}";
        var stale = graph.Add(NodeKind.Rename);
        stale.Replacement = "wrong_{###}";
        Assert.True(graph.Connect(source.Output, rename.Input));
        Assert.True(graph.Connect(cached.Output, stale.Input));

        var preview = graph.Capture(_folder)();
        Assert.Equal(new[] { Path.Combine(cached.Value, "001.txt"), Path.Combine(cached.Value, "x.txt") }, preview[cached].Files);
        Assert.Empty(preview[stale].Files);
        Assert.Equal("first", File.ReadAllText(Path.Combine(_folder, "001.txt")));
        Assert.Equal("second", File.ReadAllText(Path.Combine(_folder, "x.txt")));
        Assert.False(File.Exists(Path.Combine(_folder, "000.txt")));

        var run = graph.CaptureRun(_folder, default, _folder)();
        Assert.Equal(new[] { Path.Combine(source.Value, "000.txt"), Path.Combine(source.Value, "001.txt") }, run[rename].Files);
        Assert.Empty(run[stale].Files);
        Assert.Equal(2, run[stale].Effect!.Diagnostics.Count);
        Assert.All(run[stale].Effect!.Diagnostics, diagnostic => Assert.Contains("already renamed", diagnostic.Reason));
        Assert.Equal("first", File.ReadAllText(Path.Combine(_folder, "000.txt")));
        Assert.Equal("second", File.ReadAllText(Path.Combine(_folder, "001.txt")));
        Assert.False(File.Exists(Path.Combine(_folder, "x.txt")));
        Assert.Empty(Directory.GetFiles(_folder, "wrong_*.txt"));
    }

    [Theory]
    [InlineData("goto", " ")]
    [InlineData("goto", ".")]
    [InlineData("copy", " ")]
    [InlineData("copy", ".")]
    public void AmbiguousVerbatimDriveFolderIsNotUsed(string kind, string ending)
    {
        var ordinary = Directory.CreateDirectory(Path.Combine(_folder, "ordinary")).FullName;
        File.WriteAllText(Path.Combine(_folder, "original.txt"), "original");
        File.WriteAllText(Path.Combine(ordinary, "existing.txt"), "existing");
        var graph = new WorkflowGraph();
        var source = graph.Add(NodeKind.GoTo);
        var operand = graph.Add(kind);
        operand.Value = Extended(ordinary) + ending;
        if (kind == NodeKind.Copy)
            Assert.True(graph.Connect(source.Output, operand.Input));

        var preview = graph.Capture(_folder)()[operand];
        Assert.Empty(preview.Files);
        Assert.Contains("verbatim drive path", preview.Error);
        var run = graph.CaptureRun(_folder, default, _folder)()[operand];
        Assert.Empty(run.Files);
        Assert.Contains("verbatim drive path", run.Error);
        Assert.Equal(Path.Combine(ordinary, "existing.txt"), Assert.Single(Directory.GetFiles(ordinary)));
    }

    [Theory]
    [InlineData(@"\\nodedir.invalid\fixture\out")]
    [InlineData(@"\\?\UNC\nodedir.invalid\fixture\out")]
    [InlineData(@"//nodedir.invalid/fixture/out")]
    public void CopyRejectsNetworkDestinationsInBothModes(string destination)
    {
        // An empty local selection keeps this fixture off the network even without the guard.
        var graph = new WorkflowGraph();
        var source = graph.Add(NodeKind.GoTo);
        var copy = graph.Add(NodeKind.Copy);
        copy.Value = destination;
        Assert.True(graph.Connect(source.Output, copy.Input));

        var preview = graph.Capture(_folder)()[copy];
        var run = graph.CaptureRun(_folder, default, _folder)()[copy];
        const string expected = "Copy does not support network destinations. Choose a local folder.";
        Assert.Equal(expected, preview.Error);
        Assert.Equal(expected, run.Error);
        Assert.False(preview.PreviewDeferred);
        Assert.Empty(preview.Files);
        Assert.Empty(run.Files);
    }

    private static string Extended(string path) => @"\\?\" + path;

    [Fact]
    public void CopyPreviewDefersBelowADanglingDirectoryJunction()
    {
        File.WriteAllText(Path.Combine(_folder, "photo.txt"), "original");
        var target = Directory.CreateDirectory(Path.Combine(_folder, "target")).FullName;
        var alias = CreateJunction(target);
        Directory.Delete(target);
        var graph = new WorkflowGraph();
        var source = graph.Add(NodeKind.GoTo);
        var copy = graph.Add(NodeKind.Copy);
        copy.Value = Path.Combine(alias, "nested");
        Assert.True(graph.Connect(source.Output, copy.Input));

        var result = graph.Capture(_folder)()[copy];

        Assert.Contains("Use Run", result.Error);
        Assert.Empty(result.Files);
        Assert.False(Directory.Exists(target));
    }

    [Fact]
    public void FolderReservationsAndDistinctFileIdentityRecognizeDirectoryAliases()
    {
        var real = Directory.CreateDirectory(Path.Combine(_folder, "real")).FullName;
        var alias = CreateJunction(real);
        var file = Path.Combine(real, "note.txt");
        File.WriteAllText(file, "original");
        var planned = Path.Combine(real, "note.txt-folder");
        var aliasPlanned = Path.Combine(alias, "note.txt-folder");
        var graph = new GraphData([
            PathNode("create-folder", planned), PathNode("create-folder", aliasPlanned),
            PathNode("goto", alias), PathNode("goto", real), new("file-set-operations", 0, 0, new()),
            new("distinct-files", 0, 0, new()), PathNode("goto", aliasPlanned), PathNode("create-folder", Path.Combine(planned, "note.txt")),
            PathNode("copy", planned)
        ], [new(2, 4, "files", "files"), new(3, 4, "files", "files-b"), new(4, 5, "files", "files"), new(5, 8, "files", "files")]);
        var preview = WorkflowRunner.Preview(graph, _folder, _folder);
        Assert.Equal("Folder is already planned.", Assert.Single(preview[1].Effect!.Diagnostics).Reason);
        Verify(preview);
        Assert.False(Directory.Exists(planned));
        var run = WorkflowRunner.Run(graph, _folder, _folder);
        Assert.Equal("Folder already exists.", Assert.Single(run[1].Effect!.Diagnostics).Reason);
        Verify(run);
        Assert.True(Directory.Exists(Path.Combine(planned, "note.txt")));
        Assert.Equal("original", File.ReadAllText(file));

        void Verify(IReadOnlyDictionary<int, NodeResult> results)
        {
            Assert.Equal(planned, results[0].Scalar);
            Assert.Equal(aliasPlanned, results[1].Scalar);
            Assert.Equal(Path.Combine(alias, "note.txt"), Assert.Single(results[5].Files));
            Assert.Null(results[6].Error);
            Assert.Empty(results[6].Files);
            Assert.Empty(results[8].Files);
            Assert.True(Assert.Single(results[8].Effect!.Diagnostics).Skipped);
        }
        static SavedNode PathNode(string kind, string value) => new(kind, 0, 0, new() { ["value"] = value });
    }

    private string CreateJunction(string target)
    {
        var alias = Path.Combine(_folder, "alias");
        using var mklink = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{alias}\" \"{target}\"")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
        mklink.WaitForExit();
        Assert.True(mklink.ExitCode == 0, mklink.StandardError.ReadToEnd());
        return alias;
    }

    public void Dispose()
    {
        var junction = new DirectoryInfo(Path.Combine(_folder, "alias"));
        if (junction.LinkTarget is not null)
            junction.Delete();
        Directory.Delete(_folder, recursive: true);
    }
}
