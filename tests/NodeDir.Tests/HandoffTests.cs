using System.IO.Compression;
using System.Text;
using System.Text.Json;
using NodeDir.Core;

namespace NodeDir.Tests;

public sealed class HandoffTests
{
    [Fact]
    public void WiredSelectionOverridesTheSavedList()
    {
        using var temp = new Scratch();
        var second = temp.Write("second.txt", "second");
        var first = temp.Write("first.txt", "first");
        var graph = new GraphData([Node("variable", ("value", "second.txt\r\nfirst.txt\nsecond.txt")),
            Node("select-files", ("value", "missing.txt"))], [new(0, 1, "value", "value")]);
        Assert.Equal([second, first, second], WorkflowRunner.Run(graph, temp.Root, temp.Root)[1].Files);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SelectFileGroupExportsOneNamedGroupAfterReload(bool wired)
    {
        using var temp = new Scratch();
        var first = temp.Write(wired ? "first.txt" : "first{#}.txt", "first");
        var second = temp.Write("second.txt", "second");
        var subnet = SubnetTemplate.Instantiate("template:select-file-group");
        var paths = $"second.txt\r\n{Path.GetFileName(first)}\nsecond.txt";
        subnet.Parameters["paths"] = wired ? "missing.txt" : paths;
        subnet.Parameters["name"] = "Picked";
        var path = temp.Path("group.ndir");
        var index = wired ? 1 : 0;
        GraphData graph = wired ? new([Node("variable", ("value", paths)), subnet], [new(0, 1, "value", "paths")]) : new([subnet], []);
        ProjectFile.Save(path, graph, new(), temp.Root);
        var loaded = ProjectFile.Load(path);
        foreach (var result in new[] { WorkflowRunner.Preview(loaded.Graph, temp.Root, loaded.Folder),
            WorkflowRunner.Run(loaded.Graph, temp.Root, loaded.Folder) })
        {
            var group = Assert.Single(result[index].Groups);
            Assert.Equal("Picked", group.Name);
            Assert.Equal([second, first, second], group.Selection.Files);
        }
        var other = Directory.CreateDirectory(temp.Path("other"));
        Assert.Throws<InvalidDataException>(() => ProjectFile.Save(Path.Combine(other.FullName, "moved.ndir"), loaded.Graph, new(), loaded.Folder));
    }

    [Theory]
    [InlineData("report$.txt", "report$.txt")]
    [InlineData("report{draft}.txt", "report{draft}.txt")]
    [InlineData("report{{#}}.txt", "report{#}.txt")]
    [InlineData("report$$(draft).txt", "report$(draft).txt")]
    public void WiredAbsoluteSelectionWithLiteralTemplateCharactersSurvivesSave(string authoredName, string fileName)
    {
        using var temp = new Scratch();
        var source = Directory.CreateDirectory(temp.Path("initial")).FullName;
        var destination = Directory.CreateDirectory(temp.Path("project")).FullName;
        var file = temp.Write($"files/{fileName}/{fileName}", "report");
        var graph = new GraphData([Node("variable", ("value", temp.Path($"files/{authoredName}/{authoredName}"))),
            Node("select-files", ("value", "missing.txt"))], [new(0, 1, "value", "value")]);
        Assert.Equal([file], WorkflowRunner.Run(graph, temp.Root, source)[1].Files);

        var original = Path.Combine(source, "original.ndir");
        ProjectFile.Save(original, graph, new(), source);
        var loaded = ProjectFile.Load(original);
        Assert.Equal([file], WorkflowRunner.Run(loaded.Graph, temp.Root, loaded.Folder)[1].Files);

        var firstSave = Path.Combine(destination, "first.ndir");
        ProjectFile.Save(firstSave, graph, new(), source);
        var savedAs = Path.Combine(destination, "moved.ndir");
        ProjectFile.Save(savedAs, loaded.Graph, new(), loaded.Folder);
        foreach (var path in new[] { firstSave, savedAs })
        {
            var saved = ProjectFile.Load(path);
            Assert.Equal([file], WorkflowRunner.Run(saved.Graph, temp.Root, saved.Folder)[1].Files);
        }
        Assert.Throws<InvalidDataException>(() =>
            ProjectFile.Save(Path.Combine(Path.GetDirectoryName(file)!, "root-change.ndir"), graph, new(), source));
    }

    [Theory]
    [InlineData("report{#}.txt", "report0.txt")]
    [InlineData("report$(1 + 1).txt", "report2.txt")]
    public void WiredComputedSelectionStillBlocksMovingTheProject(string authoredName, string fileName)
    {
        using var temp = new Scratch();
        var source = Directory.CreateDirectory(temp.Path("initial")).FullName;
        var destination = Directory.CreateDirectory(temp.Path("project")).FullName;
        var file = temp.Write("files/" + fileName, "report");
        var graph = new GraphData([Node("variable", ("value", temp.Path("files/" + authoredName))),
            Node("select-files")], [new(0, 1, "value", "value")]);
        Assert.Equal([file], WorkflowRunner.Run(graph, temp.Root, source)[1].Files);
        ProjectFile.Save(Path.Combine(source, "original.ndir"), graph, new(), source);
        Assert.Throws<InvalidDataException>(() => ProjectFile.Save(Path.Combine(destination, "moved.ndir"), graph, new(), source));
    }

    [Fact]
    public void WriteTextProducesAPlannedFileAndArchivesVerbatimUtf8()
    {
        using var temp = new Scratch();
        var text = "café—雪\r\n{literal}\n";
        var graph = new GraphData([Node("variable", ("value", "message.txt")), Node("variable", ("value", text)),
            Node("write-text-file"), Node("zip", ("value", "bundle.zip"))],
            [new(0, 2, "value", "value"), new(1, 2, "value", "contents"), new(2, 3, "files", "files")]);
        var preview = WorkflowRunner.Preview(graph, temp.Root, temp.Root);
        Assert.Equal([temp.Path("message.txt")], preview[2].Files);
        Assert.True(preview[3].PreviewDeferred);
        Assert.Empty(Directory.GetFileSystemEntries(temp.Root));
        WorkflowRunner.Run(graph, temp.Root, temp.Root);
        Assert.Equal(Encoding.UTF8.GetBytes(text), File.ReadAllBytes(temp.Path("message.txt")));
        using var zip = ZipFile.OpenRead(temp.Path("bundle.zip"));
        Assert.Equal(text, Read(zip.Entries.Single()));
        File.WriteAllText(temp.Path("message.txt"), "sentinel");
        Assert.Empty(WorkflowRunner.Run(graph, temp.Root, temp.Root)[2].Files);
        Assert.Equal("sentinel", File.ReadAllText(temp.Path("message.txt")));
        var empty = new GraphData([Node("write-text-file", ("value", "empty.txt"))], []);
        Assert.Single(WorkflowRunner.Run(empty, temp.Root, temp.Root)[0].Files);
        Assert.Empty(File.ReadAllBytes(temp.Path("empty.txt")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DebugRefusesTextWriterBeforeEarlierEffects(bool nested)
    {
        using var temp = new Scratch();
        var writer = Node("write-text-file", ("value", "message.txt"));
        var graph = new GraphData([Node("create-folder", ("value", "earlier")),
            nested ? new("subnet", 0, 0, [], Name: "Nested", Network: new([writer], [])) : writer], []);
        graph.Validate();
        var journal = new DebugFileJournal(1024 * 1024);
        var refusal = Record.Exception(() => WorkflowRunner.Run(graph, temp.Root, temp.Root, journal: journal));
        var changed = journal.HasChanges;
        try
        {
            Assert.False(Directory.Exists(temp.Path("earlier")));
            Assert.False(changed);
            Assert.Contains("Write Text File", Assert.IsType<IOException>(refusal).Message);
        }
        finally { if (changed) journal.Revert(); }
    }

    [Fact]
    public void ExplicitSelectionUsesProjectBaseAndKeepsValidRowsInUserOrder()
    {
        using var temp = new Scratch();
        var z = temp.Write("z.txt", "z");
        var a = temp.Write("nested/a.txt", "a");
        temp.Write("unlisted.txt", "unlisted");
        var graph = new GraphData([Node("select-files", ("value", "z.txt\r\nmissing.txt\nnested/a.txt\nz.txt"))], []);
        var selection = WorkflowRunner.Preview(graph, temp.Path("nested"), temp.Root)[0];
        Assert.Equal([z, a, z], selection.Files);
        Assert.Contains("missing.txt", selection.Error);
        Assert.False(selection.PreviewDeferred);
        Assert.Throws<InvalidDataException>(() => ProjectFile.Save(temp.Path("nested/new.ndir"), graph, new(), temp.Root));
        Assert.False(File.Exists(temp.Path("nested/new.ndir")));
    }

    [Fact]
    public void AbsoluteSelectionCanBeSavedInAnotherFolderWithoutRetargeting()
    {
        using var temp = new Scratch();
        var source = Directory.CreateDirectory(temp.Path("initial")).FullName;
        var destination = Directory.CreateDirectory(temp.Path("project")).FullName;
        var first = temp.Write("files/report{##}.txt", "first");
        var second = temp.Write("files/notes.txt", "second");
        var graph = new GraphData([Node("select-files", ("value", $"{first}\r\n\r\n{second}\n{first}"))], []);
        var path = Path.Combine(destination, "select.ndir");
        ProjectFile.Save(path, graph, new(), source);
        var loaded = ProjectFile.Load(path);
        Assert.Equal([first, second, first], WorkflowRunner.Run(loaded.Graph, temp.Root, loaded.Folder)[0].Files);
        Assert.Throws<InvalidDataException>(() => ProjectFile.Save(temp.Path("files/moved.ndir"), loaded.Graph, new(), loaded.Folder));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PreviewDefersSelectionOfAnEarlierPlannedFile(bool createParent)
    {
        using var temp = new Scratch();
        var file = createParent ? "generated/message.txt" : "message.txt";
        var graph = new GraphData([Node(createParent ? "create-folder" : "variable", ("value", "generated")),
            Node("write-text-file", ("value", file), ("contents", "notice")), Node("select-files", ("value", file)),
            Node("copy", ("value", "copied"))], [new(2, 3, "files", "files")]);
        var plan = WorkflowRunner.Preview(graph, temp.Root, temp.Root);
        Assert.Equal(temp.Path(file), Assert.Single(plan[1].Files));
        Assert.True(plan[2].PreviewDeferred);
        Assert.DoesNotContain("File not found", plan[2].Error);
        Assert.True(plan[3].PreviewDeferred);
        Assert.Empty(Directory.GetFileSystemEntries(temp.Root));

        var run = WorkflowRunner.Run(graph, temp.Root, temp.Root);
        Assert.Equal(temp.Path(file), Assert.Single(run[2].Files));
        Assert.Equal("notice", File.ReadAllText(Assert.Single(run[3].Files)));
    }

    [Fact]
    public void RelativePathUsesTheRootOfEachOccurrence()
    {
        using var temp = new Scratch();
        temp.Write("parent/child/café—.txt", "original");
        var graph = new GraphData([Node("compare-folders", ("folder-a", "parent"), ("folder-b", "parent")),
            Node("goto", ("value", "parent/child")), Node("file-set-operations"),
            Node("read-property", ("value", "RelativePath"), ("attribute", "RelativePath"), ("raw-path", "true"))],
            [new(0, 2, "common-a", "files"), new(1, 2, "files", "files-b"), new(2, 3, "files", "files")]);
        var result = WorkflowRunner.Run(graph, temp.Root, temp.Root)[3];
        Assert.Equal(Path.Combine("child", "café—.txt"), result.AttributesAt(0).Single(a => a.Key == "RelativePath").Value);
        Assert.Equal("café—.txt", result.AttributesAt(1).Single(a => a.Key == "RelativePath").Value);
        Assert.Equal([Path.Combine("child", "café—.txt"), "café—.txt"], result.Ports["attribute"].Series!.Rows.Select(r => r.DisplayValue));
        var outsideBase = new GraphData([Node("select-files", ("value", "../child/café—.txt")), graph.Nodes[3]], [new(0, 1, "files", "files")]);
        var resultWithoutRoot = WorkflowRunner.Run(outsideBase, temp.Root, temp.Path("parent/other"))[1];
        Assert.Single(resultWithoutRoot.Files);
        Assert.Contains("preserved source root", resultWithoutRoot.Warning);
        Assert.Null(Assert.Single(resultWithoutRoot.Ports["attribute"].Series!.Rows).Value);
    }

    [Fact]
    public void CopyMissingTemplateCreatesDestinationAndNeverUpdatesExistingFiles()
    {
        using var temp = new Scratch();
        temp.Write("source/deep/same.txt", "nested");
        temp.Write("source/same.txt", "source");
        var graph = LoadTemplate(temp, "copy-missing-files", ("source", "source"), ("destination", "destination"));
        Assert.Equal(2, WorkflowRunner.Preview(graph, temp.Root, temp.Root)[0].Ports["result"].Files.Count);
        Assert.False(Directory.Exists(temp.Path("destination")));
        WorkflowRunner.Run(graph, temp.Root, temp.Root);
        Assert.Equal("nested", File.ReadAllText(temp.Path("destination/deep/same.txt")));
        temp.Write("destination/same.txt", "sentinel");
        Assert.Empty(WorkflowRunner.Run(graph, temp.Root, temp.Root)[0].Ports["result"].Files);
        Assert.Equal("sentinel", File.ReadAllText(temp.Path("destination/same.txt")));
        Assert.Equal("source", File.ReadAllText(temp.Path("source/same.txt")));
    }

    [Fact]
    public void CopyMissingTemplateUsesLiteralTildeFilenames()
    {
        using var temp = new Scratch();
        var draft = temp.Write("source/deep/draft~final.txt", "draft");
        var shortShaped = temp.Write("source/EXACT~1.TXT", "literal");
        temp.Write("source/existing~file.txt", "source");
        var sentinel = temp.Write("destination/existing~file.txt", "sentinel");
        var paths = new[] { temp.Path("destination/deep/draft~final.txt"), temp.Path("destination/EXACT~1.TXT") };
        var graph = LoadTemplate(temp, "copy-missing-files", ("source", "source"), ("destination", "destination"));

        var preview = WorkflowRunner.Preview(graph, temp.Root, temp.Root)[0].Ports["result"];
        Assert.Equal(paths.Order(), preview.Files.Order());
        Assert.Equal(paths.Order(), preview.PlannedFiles!.Order());
        Assert.Equal([sentinel], Directory.GetFileSystemEntries(temp.Path("destination")));

        Assert.Equal(paths.Order(), WorkflowRunner.Run(graph, temp.Root, temp.Root)[0].Ports["result"].Files.Order());
        Assert.Equal(File.ReadAllBytes(draft), File.ReadAllBytes(paths[0]));
        Assert.Equal(File.ReadAllBytes(shortShaped), File.ReadAllBytes(paths[1]));
        Assert.Equal("sentinel", File.ReadAllText(sentinel));
    }

    [Fact]
    public void HandoffTemplatePublishesRelativeEntriesWithInventoryOrNothing()
    {
        using var temp = new Scratch();
        const string first = "one/café—{#}.txt", second = "two/café—{#}.txt";
        temp.Write("source/" + first, "first☃");
        var locked = temp.Write("source/" + second, "second—");
        Directory.CreateDirectory(temp.Path("working"));
        var graph = LoadTemplate(temp, "prepare-handoff", ("working", "working"), ("archive", "handoff.zip"));
        var source = temp.Path("source");
        var projectPath = temp.Path("source/handoff.ndir");
        GraphData Select(params string[] paths) => new([Node("select-files", ("value", string.Join('\n', paths))), graph.Nodes[0]],
            [new(0, 1, "files", "source")]);
        ProjectFile.Save(projectPath, Select(second, first), new(), source);
        var project = ProjectFile.Load(projectPath);
        var preview = WorkflowRunner.Preview(project.Graph, temp.Root, project.Folder)[1].Ports["result"];
        Assert.Equal([temp.Path("handoff.zip")], preview.Files);
        Assert.Equal(PreviewFileEffect.Destination, preview.PreviewEffectAt(0));
        Assert.False(File.Exists(temp.Path("handoff.zip")));
        Assert.Empty(Directory.GetFileSystemEntries(temp.Path("working")));
        Assert.Equal([temp.Path("handoff.zip")], WorkflowRunner.Run(project.Graph, temp.Root, project.Folder)[1].Ports["result"].Files);
        using (var zip = ZipFile.OpenRead(temp.Path("handoff.zip")))
        {
            Assert.Equal([second, first, "manifest.json"], zip.Entries.Select(e => e.FullName));
            Assert.Equal("second—", Read(zip.Entries[0]));
            Assert.Equal("first☃", Read(zip.Entries[1]));
            Assert.Equal([second, first], JsonSerializer.Deserialize<string[]>(Read(zip.Entries[2]))!);
        }
        var bytes = File.ReadAllBytes(temp.Path("handoff.zip"));
        WorkflowRunner.Run(project.Graph, temp.Root, project.Folder);
        Assert.Equal(bytes, File.ReadAllBytes(temp.Path("handoff.zip")));
        Assert.Equal("first☃", File.ReadAllText(temp.Path("source/" + first)));
        Assert.Empty(Directory.GetFileSystemEntries(temp.Path("working")));
        File.Delete(temp.Path("handoff.zip"));
        WorkflowRunner.Run(Select(first, "missing.txt"), temp.Root, source);
        Assert.False(File.Exists(temp.Path("handoff.zip")));
        using (File.Open(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            WorkflowRunner.Run(Select(first, second), temp.Root, source);
        Assert.False(File.Exists(temp.Path("handoff.zip")));
        Assert.Empty(Directory.GetFileSystemEntries(temp.Path("working")));
        temp.Write("source/manifest.json", "existing source manifest");
        WorkflowRunner.Run(Select(first, "manifest.json"), temp.Root, source);
        Assert.False(File.Exists(temp.Path("handoff.zip")));
        Assert.Equal("existing source manifest", File.ReadAllText(temp.Path("source/manifest.json")));
    }

    private static GraphData LoadTemplate(Scratch temp, string id, params (string Key, string Value)[] parameters)
    {
        var template = SubnetTemplate.Instantiate("template:" + id);
        foreach (var (key, value) in parameters)
            template.Parameters[key] = value;
        var path = temp.Path(id + ".ndir");
        ProjectFile.Save(path, new([template], []), new(), temp.Root);
        return ProjectFile.Load(path).Graph;
    }

    private static SavedNode Node(string kind, params (string Key, string Value)[] parameters) =>
        new(kind, 0, 0, parameters.ToDictionary(p => p.Key, p => p.Value));

    private static string Read(ZipArchiveEntry entry)
    {
        using var reader = new StreamReader(entry.Open());
        return reader.ReadToEnd();
    }

    private sealed class Scratch : IDisposable
    {
        public string Root { get; } = Directory.CreateDirectory(System.IO.Path.Combine(
            Environment.GetEnvironmentVariable("TMPDIR") ?? System.IO.Path.GetTempPath(), $"ndir-handoff-{Guid.NewGuid():N}")).FullName;
        public string Path(string relative) => System.IO.Path.GetFullPath(relative, Root);
        public string Write(string relative, string contents)
        {
            var path = Path(relative);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            File.WriteAllText(path, contents);
            return path;
        }
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
