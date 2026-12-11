using System.IO.Compression;
using System.Text.Json;
using NodeDir.Core;

namespace NodeDir.Tests;

public sealed class GroupProjectionTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("nodedir-group-projection-");

    [Theory]
    [InlineData(true, "batch", 2)]
    [InlineData(false, "Second", 1)]
    [InlineData(false, "Missing", 0)]
    public void SelectGroupReturnsEveryMatchingCollectedGroupInOrder(bool groupAgain, string name, int count)
    {
        var a = Write("first/z.txt", "first");
        var b = Write("second/a.txt", "second");
        var loop = Guid.NewGuid();
        var graph = Save([
            Node("goto", "first"), Node("group", "First"), Node("goto", "second"), Node("group", "Second"),
            Node("group-set-operations"),
            Node("for-each-in") with { LoopId = loop, Parameters = new() { ["type"] = "File Groups" } },
            Node("for-each-metadata") with { LoopId = loop }, Node("group", "Batch"),
            Node("for-each-out") with { LoopId = loop, Parameters = new() { ["type"] = "File Groups" } },
            Node("select-group", name), Node("copy", "out"), Node("flatten-groups")
        ], [Files(0, 1), Files(2, 3), new(1, 4, "groups", "groups"), new(3, 4, "groups", "groups-b"),
            new(4, 5, "groups", "items"), new(5, 7, "files", "files"),
            groupAgain ? new(7, 8, "groups", "result") : new(5, 8, "item", "result"),
            new(8, 9, "result", "groups"), Files(9, 10), new(8, 11, "result", "groups")]);
        var output = Path.Combine(_folder.FullName, "out");
        var expected = new[] { a, b }.TakeLast(count).ToArray();
        var preview = Preview(graph);
        Assert.False(Directory.Exists(output));
        Assert.Equal(["first", "second"], new[] { a, b }.Select(File.ReadAllText));

        foreach (var results in new[] { preview, Run(graph) })
        {
            Assert.Equal(groupAgain ? ["Batch", "Batch"] : new[] { "First", "Second" }, results[8].Groups.Select(group => group.Name));
            Assert.Equal([a, b], results[11].Files);
            Assert.Equal(expected, results[9].Files);
            Assert.Equal(count == 0 ? "Unknown group: Missing." : null, results[9].Error);
            if (count > 0)
                Assert.Equal(expected.Select(path => Path.Combine(output, Path.GetFileName(path))), results[10].Files);
        }
        if (count == 0)
            Assert.False(Directory.Exists(output));
        else
            Assert.Equal(expected.Select(path => (Path.GetFileName(path), File.ReadAllText(path))).Order(),
                Directory.GetFiles(output).Select(path => (Path.GetFileName(path), File.ReadAllText(path))).Order());
    }

    [Theory]
    [InlineData("flatten-groups", false)]
    [InlineData("select-group", false)]
    [InlineData("flatten-groups", true)]
    [InlineData("select-group", true)]
    [InlineData("direct", false)]
    public void ManifestZipRefusesSelectionMissingAStaleMember(string projection, bool occupied)
    {
        var stale = Write("source/a.txt", "A");
        var live = Write("source/b.txt", "B");
        var path = Path.Combine(_folder.FullName, "bundle.zip");
        byte[]? previous = null;
        if (occupied)
        {
            using (var existing = ZipFile.Open(path, ZipArchiveMode.Create))
            using (var writer = new StreamWriter(existing.CreateEntry("original.txt").Open()))
                writer.Write("existing archive");
            previous = File.ReadAllBytes(path);
        }
        var graph = ZipWorkflow(projection, removeFirst: true);

        var preview = Preview(graph);
        AssertArchiveUntouched();
        Assert.Empty(preview[5].Ports.GetValueOrDefault("archive")?.Files ?? []);
        Assert.Equal(["A", "B"], new[] { stale, live }.Select(File.ReadAllText));
        var run = Run(graph);
        Assert.False(File.Exists(stale));
        Assert.Equal("B", File.ReadAllText(live));
        if (projection != "direct")
        {
            Assert.Equal([live], run[4].Files);
            Assert.NotNull(run[4].Warning);
        }
        Assert.Equal([live], run[5].Files);
        Assert.Empty(run[5].Ports["archive"].Files);
        Assert.Equal(0, run[5].Effect?.Succeeded);
        Assert.Contains(run[5].Effect!.Diagnostics, diagnostic => !diagnostic.Skipped &&
            diagnostic.Reason.Contains("complete, current file selection", StringComparison.Ordinal));
        AssertArchiveUntouched();

        void AssertArchiveUntouched()
        {
            if (previous is null)
                Assert.False(File.Exists(path));
            else
                Assert.Equal(previous, File.ReadAllBytes(path));
            Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(_folder.FullName, "stage")));
        }
    }

    [Theory]
    [InlineData("flatten-groups", false)]
    [InlineData("select-group", true)]
    public void ManifestZipAcceptsACompleteGroupedSelection(string projection, bool intentionalFilter)
    {
        var a = Write("source/a.txt", "A");
        var b = Write("source/b.txt", "B");
        var path = Path.Combine(_folder.FullName, "bundle.zip");
        var members = intentionalFilter ? new[] { "a.txt" } : new[] { "a.txt", "b.txt" };
        var graph = ZipWorkflow(projection, filterBeforeGroup: intentionalFilter);
        var preview = Preview(graph);
        Assert.False(File.Exists(path));
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(_folder.FullName, "stage")));
        Assert.Equal([path], preview[5].Ports["archive"].Files);
        var result = Run(graph)[5];
        Assert.Equal([path], result.Ports["archive"].Files);
        Assert.Equal(1, result.Effect?.Succeeded);
        Assert.Empty(result.Effect!.Diagnostics);
        Assert.Equal(["A", "B"], new[] { a, b }.Select(File.ReadAllText));
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(_folder.FullName, "stage")));

        using var archive = ZipFile.OpenRead(path);
        Assert.Equal(members.Append("manifest.json"), archive.Entries.Select(entry => entry.FullName));
        Assert.Equal(members.Select(name => name == "a.txt" ? "A" : "B"), members.Select(ReadEntry));
        Assert.Equal(members, JsonSerializer.Deserialize<string[]>(ReadEntry("manifest.json")));

        string ReadEntry(string name)
        {
            using var reader = new StreamReader(archive.GetEntry(name)!.Open());
            return reader.ReadToEnd();
        }
    }

    [Theory]
    [InlineData(null, true, false, false)]
    [InlineData(null, true, true, false)]
    [InlineData("First", true, false, false)]
    [InlineData("Second", true, false, true)]
    [InlineData("First", false, false, true)]
    public void ManifestZipHonorsCompletenessOfEachCollectedGroup(string? selectedGroup, bool removeShared, bool occupied, bool collectAgain)
    {
        var shared = Write("shared/a.txt", "A");
        var live = Write("source/b.txt", "B");
        var separate = Write("separate/c.txt", "C");
        var stage = _folder.CreateSubdirectory("stage");
        var target = Path.Combine(_folder.FullName, "bundle.zip");
        var filtered = Path.Combine(_folder.FullName, "filtered.zip");
        var copied = Path.Combine(_folder.FullName, "independent", "c.txt");
        if (occupied)
        {
            using var existing = ZipFile.Open(target, ZipArchiveMode.Create);
            using var writer = new StreamWriter(existing.CreateEntry("original.txt").Open());
            writer.Write("existing archive");
        }
        var previous = occupied ? File.ReadAllBytes(target) : null;
        var loopId = Guid.NewGuid();
        var relayId = Guid.NewGuid();
        SavedNode Loop(string kind, Guid id) => Node(kind) with { LoopId = id, Parameters = new() { ["type"] = "File Groups" } };
        SavedNode Zip(string name) => Node("zip") with { Parameters = new() { ["value"] = name, ["working"] = "stage", ["manifest"] = "manifest.json" } };
        var nodes = new List<SavedNode>
        {
            Node("goto", "shared"), Node("goto", "source"), Node("file-set-operations"), Node("group", "First"), Node("group", "Second"),
            Node("group-set-operations"), Node("goto", "separate"), Node("group", "Third"), Node("group-set-operations"),
            Loop("for-each-in", loopId), Node("for-each-metadata") with { LoopId = loopId },
            Node("compare") with { Parameters = new() { ["value"] = "0", ["right"] = removeShared ? "1" : "3", ["condition"] = "InputA == InputB" } },
            Node("branch") with { Parameters = new() { ["condition"] = "false" } }, Node("remove"), Loop("for-each-out", loopId),
            selectedGroup is null ? Node("flatten-groups") : Node("select-group", selectedGroup), Zip("bundle.zip"),
            Node("select-group", "Third"), Zip("filtered.zip"), Node("copy", "independent")
        };
        var collect = collectAgain ? 22 : 14;
        var links = new List<SavedLink>
        {
            Files(0, 2), new(1, 2, "files", "files-b"), Files(2, 3), Files(0, 4),
            new(3, 5, "groups", "groups"), new(4, 5, "groups", "groups-b"), Files(6, 7),
            new(5, 8, "groups", "groups"), new(7, 8, "groups", "groups-b"), new(8, 9, "groups", "items"),
            new(10, 11, "index", "value"), new(11, 12, "value", "condition"), Files(9, 12), new(12, 13, "true", "files"),
            new(9, 14, "item", "result"), new(collect, 15, "result", "groups"), Files(15, 16),
            new(collect, 17, "result", "groups"), Files(17, 18), Files(6, 19)
        };
        if (collectAgain)
        {
            nodes.AddRange([Loop("for-each-in", relayId), Node("for-each-metadata") with { LoopId = relayId }, Loop("for-each-out", relayId)]);
            links.AddRange([new(14, 20, "result", "items"), new(20, 22, "item", "result")]);
        }
        var graph = Save([.. nodes], [.. links]);

        var preview = Preview(graph);
        AssertTargetUnchanged();
        Assert.False(File.Exists(filtered));
        Assert.False(Directory.Exists(Path.GetDirectoryName(copied)));
        Assert.Empty(stage.EnumerateFileSystemInfos());
        Assert.Equal(["A", "B", "C"], new[] { shared, live, separate }.Select(File.ReadAllText));
        AssertOutcomes(preview);

        var run = Run(graph);
        Assert.Equal(!removeShared, File.Exists(shared));
        Assert.Equal("B", File.ReadAllText(live));
        Assert.Equal("C", File.ReadAllText(copied));
        Assert.Empty(stage.EnumerateFileSystemInfos());
        AssertOutcomes(run);
        if (removeShared)
            AssertTargetUnchanged();
        else
            AssertZip(target, ["a.txt", "b.txt"], ["A", "B"]);
        AssertZip(filtered, ["c.txt"], ["C"]);

        void AssertOutcomes(IReadOnlyDictionary<int, NodeResult> results)
        {
            Assert.Collection(results[collect].Groups,
                group => AssertGroup(group, "First", removeShared ? [live] : [shared, live]),
                group => AssertGroup(group, "Second", removeShared ? [] : [shared]),
                group => AssertGroup(group, "Third", [separate]));
            Assert.Equal([filtered], results[18].Ports["archive"].Files);
            Assert.Equal([copied], results[19].Files);
            var zip = results[16];
            if (!removeShared)
                Assert.Equal([target], zip.Ports["archive"].Files);
            else
            {
                Assert.Empty(zip.Ports["archive"].Files);
                Assert.Equal(0, zip.Effect?.Succeeded);
                Assert.Contains(zip.Effect!.Diagnostics, diagnostic => !diagnostic.Skipped &&
                    diagnostic.Reason.Contains("complete, current file selection", StringComparison.Ordinal));
            }
        }

        void AssertTargetUnchanged()
        {
            if (previous is null)
                Assert.False(File.Exists(target));
            else
                Assert.Equal(previous, File.ReadAllBytes(target));
        }

        static void AssertGroup(FileGroup group, string name, string[] files)
        {
            Assert.Equal(name, group.Name);
            Assert.Equal(files, group.Selection.Files);
        }

        static void AssertZip(string path, string[] members, string[] payloads)
        {
            using var archive = ZipFile.OpenRead(path);
            Assert.Equal(members.Append("manifest.json"), archive.Entries.Select(entry => entry.FullName));
            Assert.Equal(payloads, members.Select(ReadEntry));
            Assert.Equal(members, JsonSerializer.Deserialize<string[]>(ReadEntry("manifest.json")));

            string ReadEntry(string name)
            {
                using var reader = new StreamReader(archive.GetEntry(name)!.Open());
                return reader.ReadToEnd();
            }
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void HandoffRequiresCompleteMembershipAfterAppendingSameNamedGroups(bool removeFirst, bool occupied)
    {
        var a = Write("source/a.txt", "A");
        var b = Write("source/b.txt", "B");
        var c = Write("extra/c.txt", "C");
        var stage = _folder.CreateSubdirectory("stage");
        var target = Path.Combine(_folder.FullName, "bundle.zip");
        var previous = occupied ? File.ReadAllBytes(Write("bundle.zip", "existing destination")) : null;
        var handoff = SubnetTemplate.Instantiate(SubnetTemplate.PrepareHandoffPaletteId);
        handoff.Parameters["working"] = "stage";
        handoff.Parameters["archive"] = "bundle.zip";
        var graph = Save([
            Node("goto", "source"), Node("select-range") with { Parameters = new() { ["value"] = "0", ["end"] = "0" } },
            Node(removeFirst ? "remove" : "count-files"), Node("group", "Handoff"), Node("goto", "extra"), Node("group", "handoff"),
            Node("group-set-operations"), Node("select-group", "Handoff"), handoff
        ], [Files(0, 1), Files(1, 2), Files(0, 3), Files(4, 5), new(3, 6, "groups", "groups"), new(5, 6, "groups", "groups-b"),
            new(6, 7, "groups", "groups"), new(7, 8, "files", "source")]);

        var preview = Preview(graph)[8];
        Assert.Equal(removeFirst ? [] : new[] { target }, preview.Ports.GetValueOrDefault("result")?.Files ?? []);
        AssertDestinationUnchanged(target, previous);
        Assert.Empty(stage.EnumerateFileSystemInfos());
        Assert.Equal(["A", "B", "C"], new[] { a, b, c }.Select(File.ReadAllText));

        var run = Run(graph);
        Assert.Equal(removeFirst ? [b, c] : new[] { a, b, c }, run[7].Files);
        Assert.Equal(!removeFirst, File.Exists(a));
        Assert.Equal(["B", "C"], new[] { b, c }.Select(File.ReadAllText));
        Assert.Empty(stage.EnumerateFileSystemInfos());
        var result = run[8];
        if (removeFirst)
        {
            AssertDestinationUnchanged(target, previous);
            Assert.Empty(result.Ports["result"].Files);
            AssertIncompleteZip(result.Children![3]);
        }
        else
        {
            Assert.Equal([target], result.Ports["result"].Files);
            AssertZipContents(target, ["a.txt", "b.txt", "c.txt"], ["A", "B", "C"]);
        }
    }

    [Theory]
    [InlineData(true, false, "100")]
    [InlineData(true, true, "100")]
    [InlineData(false, false, "100")]
    [InlineData(false, false, "0")]
    public void ManifestZipRequiresCompleteMembershipAfterSelectingRange(bool removeFirst, bool occupied, string end)
    {
        var a = Write("source/a.txt", "A");
        var b = Write("source/b.txt", "B");
        var stage = _folder.CreateSubdirectory("stage");
        var target = Path.Combine(_folder.FullName, "bundle.zip");
        var previous = occupied ? File.ReadAllBytes(Write("bundle.zip", "existing destination")) : null;
        var graph = Save([
            Node("goto", "source"), Node("select-range") with { Parameters = new() { ["value"] = "0", ["end"] = "0" } },
            Node(removeFirst ? "remove" : "count-files"), Node("group", "Handoff"), Node("select-group", "Handoff"),
            Node("select-range") with { Parameters = new() { ["value"] = "0", ["end"] = end } },
            Node("zip") with { Parameters = new() { ["value"] = "bundle.zip", ["working"] = "stage", ["manifest"] = "manifest.json" } }
        ], [Files(0, 1), Files(1, 2), Files(0, 3), new(3, 4, "groups", "groups"), Files(4, 5), Files(5, 6)]);

        var preview = Preview(graph)[6];
        Assert.Equal(removeFirst ? [] : new[] { target }, preview.Ports.GetValueOrDefault("archive")?.Files ?? []);
        AssertDestinationUnchanged(target, previous);
        Assert.Empty(stage.EnumerateFileSystemInfos());
        Assert.Equal(["A", "B"], new[] { a, b }.Select(File.ReadAllText));

        var run = Run(graph);
        Assert.Equal(removeFirst ? [b] : end == "0" ? [a] : new[] { a, b }, run[5].Files);
        Assert.Equal(!removeFirst, File.Exists(a));
        Assert.Equal("B", File.ReadAllText(b));
        Assert.Empty(stage.EnumerateFileSystemInfos());
        if (removeFirst)
        {
            AssertDestinationUnchanged(target, previous);
            AssertIncompleteZip(run[6]);
        }
        else
        {
            Assert.Equal([target], run[6].Ports["archive"].Files);
            AssertZipContents(target, end == "0" ? ["a.txt"] : ["a.txt", "b.txt"], end == "0" ? ["A"] : ["A", "B"]);
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void ManifestZipRequiresCompleteMembershipAfterSort(bool removeFirst, bool occupied)
    {
        var a = Write("source/a.txt", "A");
        var b = Write("source/b.txt", "B");
        var c = Write("source/c.txt", "C");
        var d = Write("separate/d.txt", "D");
        var stage = _folder.CreateSubdirectory("stage");
        var target = Path.Combine(_folder.FullName, "bundle.zip");
        var independent = Path.Combine(_folder.FullName, "independent.zip");
        var previous = occupied ? File.ReadAllBytes(Write("bundle.zip", "existing destination")) : null;
        SavedNode Zip(string name) => Node("zip") with
        {
            Parameters = new() { ["value"] = name, ["working"] = "stage", ["manifest"] = "manifest.json" }
        };
        SavedNode Sort(bool descending) => Node("sort") with
        {
            Parameters = new() { ["value"] = "System.FileName", ["descending"] = descending ? "true" : "false" }
        };
        var graph = Save([
            Node("goto", "source"), Node("select-range") with { Parameters = new() { ["value"] = "0", ["end"] = "0" } },
            Node(removeFirst ? "remove" : "count-files"), Node("group", "Handoff"), Node("select-group", "Handoff"),
            Sort(descending: true), Zip("bundle.zip"), Node("goto", "separate"), Sort(descending: false), Zip("independent.zip")
        ], [Files(0, 1), Files(1, 2), Files(0, 3), new(3, 4, "groups", "groups"), Files(4, 5), Files(5, 6), Files(7, 8), Files(8, 9)]);

        var preview = Preview(graph);
        Assert.Equal(removeFirst ? [] : new[] { target }, preview[6].Ports.GetValueOrDefault("archive")?.Files ?? []);
        AssertDestinationUnchanged(target, previous);
        Assert.False(File.Exists(independent));
        Assert.Empty(stage.EnumerateFileSystemInfos());
        Assert.Equal(["A", "B", "C", "D"], new[] { a, b, c, d }.Select(File.ReadAllText));

        var run = Run(graph);
        Assert.Equal(removeFirst ? [c, b] : new[] { c, b, a }, run[5].Files);
        Assert.Equal(!removeFirst, File.Exists(a));
        Assert.Equal(["B", "C", "D"], new[] { b, c, d }.Select(File.ReadAllText));
        Assert.Empty(stage.EnumerateFileSystemInfos());
        if (removeFirst)
        {
            AssertIncompleteZip(run[6]);
            AssertDestinationUnchanged(target, previous);
        }
        else
        {
            Assert.Equal([target], run[6].Ports["archive"].Files);
            AssertZipContents(target, ["c.txt", "b.txt", "a.txt"], ["C", "B", "A"]);
        }
        Assert.Equal([independent], run[9].Ports["archive"].Files);
        AssertZipContents(independent, ["d.txt"], ["D"]);
    }

    private static void AssertDestinationUnchanged(string path, byte[]? previous)
    {
        if (previous is null)
            Assert.False(File.Exists(path));
        else
            Assert.Equal(previous, File.ReadAllBytes(path));
    }

    private static void AssertIncompleteZip(NodeResult zip)
    {
        Assert.Empty(zip.Ports["archive"].Files);
        Assert.Equal(0, zip.Effect?.Succeeded);
        Assert.Contains(zip.Effect!.Diagnostics, diagnostic => !diagnostic.Skipped &&
            diagnostic.Reason.Contains("complete, current file selection", StringComparison.Ordinal));
    }

    private static void AssertZipContents(string path, string[] members, string[] payloads)
    {
        using var archive = ZipFile.OpenRead(path);
        Assert.Equal(members.Append("manifest.json"), archive.Entries.Select(entry => entry.FullName));
        Assert.Equal(payloads, members.Select(ReadEntry));
        Assert.Equal(members, JsonSerializer.Deserialize<string[]>(ReadEntry("manifest.json")));

        string ReadEntry(string name)
        {
            using var reader = new StreamReader(archive.GetEntry(name)!.Open());
            return reader.ReadToEnd();
        }
    }

    private GraphData ZipWorkflow(string projection, bool removeFirst = false, bool filterBeforeGroup = false)
    {
        _folder.CreateSubdirectory("stage");
        return Save([
            Node("goto", "source"), Node("select-range", "0") with { Parameters = new() { ["value"] = "0", ["end"] = "0" } },
            Node(removeFirst ? "remove" : "null"), Node("group", "Handoff"),
            Node(projection == "select-group" ? projection : "flatten-groups", projection == "select-group" ? "Handoff" : null),
            Node("zip") with { Parameters = new() { ["value"] = "bundle.zip", ["working"] = "stage", ["manifest"] = "manifest.json" } }
        ], [Files(0, 1), removeFirst ? Files(1, 2) : new(1, 2, "files", "input"), Files(filterBeforeGroup ? 1 : 0, 3),
            new(3, 4, "groups", "groups"), Files(projection == "direct" ? 0 : 4, 5)]);
    }

    private static SavedNode Node(string kind, string? value = null) =>
        new(kind, 0, 0, value is null ? new() : new() { ["value"] = value });
    private static SavedLink Files(int from, int to) => new(from, to, "files", "files");

    private GraphData Save(SavedNode[] nodes, SavedLink[] links)
    {
        var path = Path.Combine(_folder.FullName, "project.ndir");
        ProjectFile.Save(path, new(nodes, links), new(), _folder.FullName);
        return ProjectFile.Load(path).Graph;
    }

    private IReadOnlyDictionary<int, NodeResult> Preview(GraphData graph) => WorkflowRunner.Preview(graph, _folder.FullName, _folder.FullName);
    private IReadOnlyDictionary<int, NodeResult> Run(GraphData graph) => WorkflowRunner.Run(graph, _folder.FullName, _folder.FullName);

    private string Write(string relativePath, string contents)
    {
        var path = Path.Combine(_folder.FullName, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, contents);
        return path;
    }

    public void Dispose() => _folder.Delete(recursive: true);
}
