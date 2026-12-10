using System.IO.Compression;
using NodeDir.Core;

namespace NodeDir.Tests;

public sealed class ArchiveHandoffRegressionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CopyMissingFilesComparesAndCopiesIntoTheSameLiteralSavedDestination(bool absoluteSource)
    {
        using var temp = new Scratch();
        temp.Write("source/a.txt", "source a");
        temp.Write("source/b.txt", "source b");
        temp.Write("source/c.txt", "source c");
        if (absoluteSource)
        {
            temp.Write("project{#}/inputs/a.txt", "real a");
            temp.Write("project{#}/inputs/b.txt", "real b");
            temp.Write("project{#}/inputs/c.txt", "real c");
            temp.Write("project0/inputs/b.txt", "wrong source");
        }
        const string destination = "project{#}/dest{#}";
        temp.Write(destination + "/a.txt", "existing");
        temp.Write("project{#}/dest0/b.txt", "decoy");
        var subnet = SubnetTemplate.Instantiate("template:copy-missing-files");
        subnet.Parameters["source"] = absoluteSource ? temp.Path("project{#}/inputs") : "source";
        subnet.Parameters["destination"] = temp.Path(destination);
        var projectPath = temp.Path("project{#}/copy-missing.ndir");
        ProjectFile.Save(projectPath, new([subnet], []), new(), temp.Root);
        var project = ProjectFile.Load(projectPath);
        var outputs = new[] { temp.Path(destination + "/b.txt"), temp.Path(destination + "/c.txt") };

        Assert.Equal(outputs, WorkflowRunner.Preview(project.Graph, temp.Root, project.Folder)[0].Ports["result"].Files);
        Assert.All(outputs, path => Assert.False(File.Exists(path)));
        Assert.Equal(outputs, WorkflowRunner.Run(project.Graph, temp.Root, project.Folder)[0].Ports["result"].Files);
        Assert.Equal("existing", File.ReadAllText(temp.Path(destination + "/a.txt")));
        Assert.Equal(absoluteSource ? "real b" : "source b", File.ReadAllText(outputs[0]));
        Assert.Equal(absoluteSource ? "real c" : "source c", File.ReadAllText(outputs[1]));
        Assert.Equal([temp.Path("project{#}/dest0/b.txt")], Directory.GetFileSystemEntries(temp.Path("project{#}/dest0")));
        Assert.Equal("decoy", File.ReadAllText(temp.Path("project{#}/dest0/b.txt")));
        Assert.False(Directory.Exists(temp.Path("project{#}/dest1")));
        Assert.Empty(WorkflowRunner.Run(project.Graph, temp.Root, project.Folder)[0].Ports["result"].Files);
    }

    [Fact]
    public void CopyMissingFilesUsesOneDestinationFromAWiredSequence()
    {
        using var temp = new Scratch();
        temp.Write("source/a.txt", "first");
        temp.Write("source/b.txt", "second");
        var subnet = SubnetTemplate.Instantiate("template:copy-missing-files");
        subnet.Parameters["source"] = "source";
        var wrapper = new SavedNode("subnet", 0, 0, new() { ["path"] = "dest{#}" }, Name: "Select destination", Network: new([
            new("input", 0, 0, new(), Port: new("path", "Path", PortType.String, new("path", "Path", PortType.String, ""))),
            subnet,
            new("output", 0, 0, new(), Port: new("result", "Copied Files", PortType.Files)),
            new("output", 0, 0, new(), Port: new("label", "Label", PortType.String))],
            [new(0, 1, "port", "destination"), new(1, 2, "result", "port"), new(0, 3, "port", "port")]));
        var graph = new GraphData([wrapper], []);
        var outputs = new[] { temp.Path("dest0/a.txt"), temp.Path("dest0/b.txt") };

        Assert.Equal(outputs, WorkflowRunner.Preview(graph, temp.Root, temp.Root)[0].Ports["result"].Files);
        Assert.Equal(outputs, WorkflowRunner.Run(graph, temp.Root, temp.Root)[0].Ports["result"].Files);
        Assert.False(Directory.Exists(temp.Path("dest1")));
    }

    [Fact]
    public void RelativeZipRoundTripsLiteralTildesInEntryComponents()
    {
        using var temp = new Scratch();
        const string entryPath = "draft~final/b~edited.txt";
        temp.Write("source/" + entryPath, "literal names");
        var pack = new GraphData([Node("select-files", ("value", "source/" + entryPath)),
            Node("zip", ("value", "bundle.zip"), ("preserve-relative-paths", "true"))],
            [new(0, 1, "files", "files")]);
        var archive = temp.Path("bundle.zip");
        var packPreview = WorkflowRunner.Preview(pack, temp.Root, temp.Root)[1];
        Assert.Empty(packPreview.Effect!.Diagnostics);
        Assert.Equal([archive], packPreview.Ports["archive"].Files);
        Assert.False(File.Exists(archive));
        Assert.Equal([archive], WorkflowRunner.Run(pack, temp.Root, temp.Root)[1].Ports["archive"].Files);
        using (var zip = ZipFile.OpenRead(archive))
        {
            var entry = Assert.Single(zip.Entries);
            Assert.Equal("source/" + entryPath, entry.FullName);
            using var reader = new StreamReader(entry.Open());
            Assert.Equal("literal names", reader.ReadToEnd());
        }

        ZipFile.ExtractToDirectory(archive, temp.Path("unpacked"));
        var extracted = temp.Path("unpacked/source/" + entryPath);
        Assert.Equal("literal names", File.ReadAllText(extracted));

        if (OperatingSystem.IsWindows())
        {
            // ZIP creation uses verified local names; Unzip still applies its stricter policy to archive-supplied paths.
            var unpack = new GraphData([Node("select-files", ("value", "bundle.zip")), Node("unzip", ("value", "node-unzip"))],
                [new(0, 1, "files", "files")]);
            Assert.Contains("unsafe path", Assert.Single(WorkflowRunner.Run(unpack, temp.Root, temp.Root)[1].Effect!.Diagnostics).Reason);
            Assert.False(Directory.Exists(temp.Path("node-unzip")));
        }
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("nested/../outside.txt")]
    [InlineData("nested/CON.txt")]
    public void UnzipStillRejectsUnsafeEntryComponents(string entryPath)
    {
        if (!OperatingSystem.IsWindows() && entryPath.EndsWith("CON.txt", StringComparison.Ordinal))
            return;

        using var temp = new Scratch();
        using (var archive = ZipFile.Open(temp.Path("unsafe.zip"), ZipArchiveMode.Create))
        using (var writer = new StreamWriter(archive.CreateEntry(entryPath).Open()))
            writer.Write("must not be extracted");
        var graph = new GraphData([Node("select-files", ("value", "unsafe.zip")), Node("unzip", ("value", "unpacked"))],
            [new(0, 1, "files", "files")]);

        Assert.Contains("unsafe path", Assert.Single(WorkflowRunner.Preview(graph, temp.Root, temp.Root)[1].Effect!.Diagnostics).Reason);
        Assert.Contains("unsafe path", Assert.Single(WorkflowRunner.Run(graph, temp.Root, temp.Root)[1].Effect!.Diagnostics).Reason);
        Assert.Equal([temp.Path("unsafe.zip")], Directory.GetFileSystemEntries(temp.Root));
    }

    [Fact]
    public void OrdinaryCopyStillExpandsItsDestinationPerFile()
    {
        using var temp = new Scratch();
        temp.Write("source/a.txt", "first");
        temp.Write("source/b.txt", "second");
        var graph = new GraphData([Node("select-files", ("value", "source/a.txt\nsource/b.txt")), Node("copy", ("value", "dest{#}"))],
            [new(0, 1, "files", "files")]);
        var outputs = new[] { temp.Path("dest0/a.txt"), temp.Path("dest1/b.txt") };

        Assert.Equal(outputs, WorkflowRunner.Preview(graph, temp.Root, temp.Root)[1].Files);
        Assert.Equal(outputs, WorkflowRunner.Run(graph, temp.Root, temp.Root)[1].Files);
        Assert.Equal("first", File.ReadAllText(outputs[0]));
        Assert.Equal("second", File.ReadAllText(outputs[1]));
        Assert.False(Directory.Exists(temp.Path("dest{#}")));
    }

    private static SavedNode Node(string kind, params (string Key, string Value)[] parameters) =>
        new(kind, 0, 0, parameters.ToDictionary(p => p.Key, p => p.Value));

    private sealed class Scratch : IDisposable
    {
        public string Root { get; } = Directory.CreateDirectory(System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), $"ndir-archive-handoff-{Guid.NewGuid():N}")).FullName;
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
