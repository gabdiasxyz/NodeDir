using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using NodeDir.Core;

namespace NodeDir.Tests;

public class FileWorkflowTests
{
    [Theory]
    [InlineData("copy", FileShare.None)]
    [InlineData("rename", FileShare.Read)]
    [InlineData("replace-text", FileShare.Read)]
    public void PreviewOmitsKnownSharingBlockedEffects(string kind, FileShare blockedShare)
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var fixture = new FolderFixture();
        var blocked = fixture.File("input", "blocked.txt", "before");
        var ready = fixture.File("input", "ready.txt", "before");
        var output = Path.Combine(fixture.Root, "out");
        var input = Path.GetDirectoryName(blocked)!;
        var target = kind switch
        {
            "copy" => Path.Combine(output, "ready.txt"),
            "rename" => Path.Combine(input, "ready-done.txt"),
            _ => ready
        };
        var writer = kind switch
        {
            "copy" => Node(kind, "out"),
            "rename" => new(kind, 0, 0, new() { ["value"] = "^.+$", ["replacement"] = "$0-done" }),
            _ => new SavedNode(kind, 0, 0, new())
        };
        var source = Node("select-files", "input/blocked.txt\ninput/ready.txt");
        var tag = new SavedNode("set-attribute", 0, 0, new() { ["attribute"] = "Text", ["type"] = "String", ["value"] = "after" });
        var graph = kind == "replace-text"
            ? new GraphData([source, tag, writer], [new(0, 1, "files", "files"), new(1, 2, "files", "files")])
            : new GraphData([source, writer], [new(0, 1, "files", "files")]);
        var index = graph.Nodes.Length - 1;
        var expectedRows = kind == "replace-text" ? new[] { blocked, ready } : [target];
        var diagnosticPath = kind == "copy" ? Path.Combine(output, "blocked.txt") : blocked;

        using (File.Open(blocked, FileMode.Open, FileAccess.Read, blockedShare))
        using (File.Open(ready, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
        {
            var preview = WorkflowRunner.Preview(graph, fixture.Root, fixture.Root)[index];
            Assert.Equal(expectedRows, preview.Files);
            Assert.False(preview.PreviewDeferred);
            Assert.Equal(1, preview.Effect!.Succeeded);
            var diagnostic = Assert.Single(preview.Effect.Diagnostics);
            Assert.Equal(diagnosticPath, diagnostic.Path);
            Assert.False(diagnostic.Skipped);
            Assert.Contains("sharing", diagnostic.Reason, StringComparison.OrdinalIgnoreCase);
            if (kind == "replace-text")
            {
                Assert.Equal([ready], preview.InvalidatedPaths);
                Assert.Equal(PreviewFileEffect.None, preview.PreviewEffectAt(0));
                Assert.Equal(PreviewFileEffect.Changed, preview.PreviewEffectAt(1));
            }
            Assert.False(Directory.Exists(output));
            Assert.Equal(new[] { blocked, ready }.Order(), Directory.GetFileSystemEntries(input).Order());
            Assert.Equal("before", File.ReadAllText(ready));

            var run = WorkflowRunner.Run(graph, fixture.Root, fixture.Root)[index];
            Assert.Equal(expectedRows, run.Files);
            Assert.Equal(1, run.Effect!.Succeeded);
            var failure = Assert.Single(run.Effect.Diagnostics);
            Assert.Equal(diagnosticPath, failure.Path);
            Assert.False(failure.Skipped);
        }
        Assert.Equal("before", File.ReadAllText(blocked));
        Assert.Equal(kind == "replace-text" ? "after" : "before", File.ReadAllText(target));
        var finalPaths = kind switch
        {
            "rename" => new[] { blocked, target },
            "replace-text" => new[] { blocked, ready },
            _ => [target]
        };
        Assert.Equal(finalPaths.Order(), Directory.GetFileSystemEntries(kind == "copy" ? output : input).Order());
    }

    [Theory]
    [InlineData(2004, 16, 0, 2004, 7, 9, 11, 13, 16)]
    [InlineData(2004, 17, 924, 2004, 7, 9, 11, 13, 16)]
    [InlineData(1979, 16, 0, 1980, 1, 1, 0, 0, 0)]
    [InlineData(2108, 16, 0, 2107, 12, 31, 23, 59, 58)]
    public void ZipStoresSourceModificationTimeInDosHeaders(int year, int second, int millisecond,
        int expectedYear, int expectedMonth, int expectedDay, int expectedHour, int expectedMinute, int expectedSecond)
    {
        using var fixture = new FolderFixture();
        var input = fixture.File("input", "notes.txt", "timestamped content");
        var written = new DateTime(year, 7, 9, 11, 13, second, millisecond, DateTimeKind.Local);
        File.SetLastWriteTime(input, written);
        var archive = Path.Combine(fixture.Root, "packed.zip");
        var graph = new GraphData([Node("goto", "input"), Node("zip", "packed.zip")], [new(0, 1, "files", "files")]);

        Assert.Equal([input, archive], WorkflowRunner.Run(graph, fixture.Root, fixture.Root)[1].Files);
        var bytes = File.ReadAllBytes(archive);
        // Read the ZIP headers independently of the .NET ZIP implementation used by the node.
        Assert.Equal(0x04034b50u, BinaryPrimitives.ReadUInt32LittleEndian(bytes));
        Assert.Equal(0x06054b50u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(^22)));
        var central = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(^6));
        Assert.Equal(0x02014b50u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(central)));
        var expectedDate = ((expectedYear - 1980) << 9) | (expectedMonth << 5) | expectedDay;
        var expectedTime = (expectedHour << 11) | (expectedMinute << 5) | (expectedSecond / 2);
        Assert.Equal(expectedDate, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(12)));
        Assert.Equal(expectedTime, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(10)));
        Assert.Equal(expectedDate, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(central + 14)));
        Assert.Equal(expectedTime, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(central + 12)));
        Assert.Equal(written, File.GetLastWriteTime(input));
    }

    [Fact]
    public void UnzipRestoresModificationTimeFromExternalZip()
    {
        using var fixture = new FolderFixture();
        var input = fixture.File("input", "external.zip");
        // Python zipfile: ZipInfo('nested/notes.txt', (2004, 7, 9, 11, 13, 16)), b'external member'.
        var original = Convert.FromBase64String("UEsDBBQAAAAAAKhZ6TBTxUceDwAAAA8AAAAQAAAAbmVzdGVkL25vdGVzLnR4dGV4dGVybmFsIG1lbWJlclBLAQIUABQAAAAAAKhZ6TBTxUceDwAAAA8AAAAQAAAAAAAAAAAAAACAAQAAAABuZXN0ZWQvbm90ZXMudHh0UEsFBgAAAAABAAEAPgAAAD0AAAAAAA==");
        File.WriteAllBytes(input, original);
        var output = Path.Combine(fixture.Root, "out", "nested", "notes.txt");
        var graph = new GraphData([Node("goto", "input"), Node("unzip", "out")], [new(0, 1, "files", "files")]);

        Assert.Equal([input, output], WorkflowRunner.Run(graph, fixture.Root, fixture.Root)[1].Files);
        Assert.Equal("external member", File.ReadAllText(output));
        Assert.Equal(new DateTime(2004, 7, 9, 11, 13, 16, DateTimeKind.Local), File.GetLastWriteTime(output));
        Assert.Equal(original, File.ReadAllBytes(input));
    }

    [Fact]
    public void ZipKeepsOriginalRowsAndUnzipDefersUntilArchiveExists()
    {
        using var fixture = new FolderFixture();
        var source = fixture.File("input", "notes.txt");
        File.WriteAllBytes(source, [0, 9, 255, 17]);
        var archive = Path.Combine(fixture.Root, "new", "packed.zip");
        var extracted = Path.Combine(fixture.Root, "out", "notes.txt");
        var graph = new GraphData([Node("goto", "input"), Node("variable", "new/packed.zip"), Node("zip", "wrong.zip"), Node("unzip", "out"),
            new("null", 0, 0, new()), new("set-attribute", 0, 0, new() { ["attribute"] = "Tag", ["type"] = "String", ["value"] = "source" })],
            [new(0, 5, "files", "files"), new(5, 2, "files", "files"), new(1, 2, "value", "value"),
            new(2, 3, "files", "files"), new(2, 4, "files", "input")]);

        var preview = WorkflowRunner.Preview(graph, fixture.Root, fixture.Root);
        Assert.Equal([source, archive], preview[2].Files);
        Assert.Equal(new KeyValuePair<string, string>("Tag", "source"), Assert.Single(preview[2].AttributesAt(0)));
        Assert.Empty(preview[2].AttributesAt(1));
        Assert.Equal(Path.GetDirectoryName(source), preview[2].FileRootAt(0));
        Assert.Equal(PreviewFileEffect.None, preview[2].PreviewEffectAt(0));
        Assert.Equal(PreviewFileEffect.Destination, preview[2].PreviewEffectAt(1));
        Assert.Empty(preview[2].InvalidatedPaths);
        Assert.Equal(preview[2].Files, preview[4].Files);
        Assert.Equal(PreviewFileEffect.None, preview[4].PreviewEffectAt(1));
        Assert.True(preview[3].PreviewDeferred);
        Assert.False(Directory.Exists(Path.GetDirectoryName(archive)));
        Assert.False(Directory.Exists(Path.GetDirectoryName(extracted)));

        var debug = new DebugFileJournal(1024 * 1024);
        Assert.Contains("not reversible", WorkflowRunner.Run(graph, fixture.Root, fixture.Root, journal: debug)[2].Error);
        Assert.False(Directory.Exists(Path.GetDirectoryName(archive)));
        var run = WorkflowRunner.Run(graph, fixture.Root, fixture.Root);
        Assert.Equal([source, archive], run[2].Files);
        Assert.Equal([source, archive, extracted], run[3].Files);
        Assert.Equal(new KeyValuePair<string, string>("Tag", "source"), Assert.Single(run[3].AttributesAt(0)));
        Assert.Empty(run[3].AttributesAt(2));
        Assert.Equal([0, 9, 255, 17], File.ReadAllBytes(source));
        Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(extracted));
        var existingArchive = File.ReadAllBytes(archive);
        var second = WorkflowRunner.Run(graph, fixture.Root, fixture.Root);
        Assert.Equal([source], second[2].Files);
        Assert.Equal(existingArchive, File.ReadAllBytes(archive));
    }

    [Theory]
    [InlineData("zip", "remove-source-files")]
    [InlineData("unzip", "remove-archive")]
    public void ArchiveRemovalOnlyFollowsSuccessfulPublication(string kind, string option)
    {
        using var fixture = new FolderFixture();
        var zipped = kind == "zip";
        var input = fixture.File("input", zipped ? "notes.txt" : "incoming.zip");
        var destination = Path.Combine(fixture.Root, "out");
        var output = Path.Combine(destination, zipped ? "packed.zip" : "notes.txt");
        if (zipped)
            File.WriteAllText(input, "keep until publication");
        else
        {
            using var file = File.Create(input);
            using var archive = new System.IO.Compression.ZipArchive(file, System.IO.Compression.ZipArchiveMode.Create);
            using var entry = new StreamWriter(archive.CreateEntry("notes.txt").Open());
            entry.Write("keep until publication");
        }
        var graph = new GraphData([Node("goto", "input"), new(kind, 0, 0, new() { ["value"] = zipped ? output : destination, [option] = "true" }),
            new("null", 0, 0, new())], [new(0, 1, "files", "files"), new(1, 2, "files", "input")]);
        if (!OperatingSystem.IsWindows())
        {
            var original = File.ReadAllBytes(input);
            foreach (var result in new[] { WorkflowRunner.Preview(graph, fixture.Root, fixture.Root)[1],
                WorkflowRunner.Run(graph, fixture.Root, fixture.Root)[1] })
            {
                Assert.Equal([input], result.Files);
                Assert.Empty(result.PlannedRemovals);
                Assert.Empty(result.InvalidatedPaths);
                Assert.Contains("verified file identity", Assert.Single(result.Effect!.Diagnostics).Reason);
            }
            Assert.Equal(original, File.ReadAllBytes(input));
            Assert.False(Directory.Exists(destination));
            return;
        }
        var preview = WorkflowRunner.Preview(graph, fixture.Root, fixture.Root);
        Assert.Equal([output], preview[1].Files);
        Assert.Equal([input], preview[1].PlannedRemovals);
        Assert.Equal(PreviewFileEffect.Destination, preview[1].PreviewEffectAt(0));
        Assert.Equal([output], preview[2].Files);
        Assert.Empty(preview[2].PlannedRemovals);
        var contents = File.ReadAllBytes(input);
        Assert.False(Directory.Exists(destination));
        var watch = graph with { Nodes = [Node("watch-folder", "input"), .. graph.Nodes.Skip(1)] };
        var guarded = WorkflowRunner.Preview(watch, fixture.Root, fixture.Root, watchPlaceholders: "")[1];
        Assert.Equal([input, output], guarded.Files);
        Assert.Empty(guarded.PlannedRemovals);
        Assert.Contains("watched folder", Assert.Single(guarded.Effect!.Diagnostics).Reason);
        Directory.CreateDirectory(destination);
        File.WriteAllText(output, "existing destination");
        var collision = WorkflowRunner.Run(graph, fixture.Root, fixture.Root);
        Assert.Equal([input], collision[1].Files);
        Assert.Equal(contents, File.ReadAllBytes(input));
        Assert.Equal("existing destination", File.ReadAllText(output));
        File.Delete(output);

        var attributes = File.GetAttributes(input);
        try
        {
            File.SetAttributes(input, attributes | FileAttributes.ReadOnly);
            var blocked = WorkflowRunner.Run(graph, fixture.Root, fixture.Root)[1];
            Assert.Equal([input, output], blocked.Files);
            Assert.Empty(blocked.InvalidatedPaths);
            Assert.False(Assert.Single(blocked.Effect!.Diagnostics).Skipped);
            Assert.Equal(contents, File.ReadAllBytes(input));
            Assert.True(File.Exists(output));
        }
        finally { File.SetAttributes(input, attributes); }
        File.Delete(output);
        var run = WorkflowRunner.Run(graph, fixture.Root, fixture.Root);
        Assert.Equal([output], run[2].Files);
        Assert.Equal([input], run[1].InvalidatedPaths);
        Assert.False(File.Exists(input));
        Assert.True(File.Exists(output));
    }

    [Fact]
    public void UnzipRejectsCorruptedFileContentsBeforeReportingAnyOutputs()
    {
        using var fixture = new FolderFixture();
        var source = fixture.File("input", "notes.zip");
        using (var file = File.Create(source))
        using (var zip = new System.IO.Compression.ZipArchive(file, System.IO.Compression.ZipArchiveMode.Create))
        {
            using (var valid = zip.CreateEntry("nested/valid.txt").Open())
                valid.Write("First member is intact"u8);
            using var stored = zip.CreateEntry("nested/corrupt.txt", System.IO.Compression.CompressionLevel.NoCompression).Open();
            stored.Write("Ordinary stored contents"u8);
        }
        var bytes = File.ReadAllBytes(source);
        var payload = bytes.AsSpan().IndexOf("Ordinary stored contents"u8);
        Assert.True(payload >= 0);
        bytes[payload] ^= 1; // Simulate a flipped data bit; the ZIP metadata is unchanged.
        File.WriteAllBytes(source, bytes);
        var unzip = new SavedNode("unzip", 0, 0, new() { ["value"] = "out", ["remove-archive"] = OperatingSystem.IsWindows() ? "true" : "false" });
        var graph = new GraphData([Node("goto", "input"), unzip], [new(0, 1, "files", "files")]);

        var preview = WorkflowRunner.Preview(graph, fixture.Root, fixture.Root)[1];
        AssertRejected(preview);
        var run = WorkflowRunner.Run(graph, fixture.Root, fixture.Root)[1];
        AssertRejected(run);

        void AssertRejected(NodeResult result)
        {
            Assert.Equal([source], result.Files);
            Assert.Empty(result.PlannedRemovals);
            Assert.Empty(result.InvalidatedPaths);
            Assert.Contains("length or CRC", Assert.Single(result.Effect!.Diagnostics).Reason);
            Assert.Equal(bytes, File.ReadAllBytes(source));
            Assert.False(Directory.Exists(Path.Combine(fixture.Root, "out")));
            Assert.Empty(Directory.EnumerateFileSystemEntries(fixture.Root, ".nodedir-*.tmp", SearchOption.AllDirectories));
        }
    }

    [Fact]
    public void UnzipCancellationAtFirstRemovalStopsBeforeTheNextArchivePublication()
    {
        if (!OperatingSystem.IsWindows())
            return; // Optional source removal is supported only on Windows.
        using var fixture = new FolderFixture();
        var first = fixture.File("first", "notes.zip");
        var second = fixture.File("second", "notes.zip");
        WriteArchive(first, "one.txt", "first contents");
        WriteArchive(second, "next/two.txt", "second contents");
        var destination = Path.Combine(fixture.Root, "out");
        using var cancellation = new CancellationTokenSource();
        var context = new NodeContext(fixture.Root, fixture.Root,
            new Dictionary<string, string> { ["value"] = destination, ["remove-archive"] = "true" },
            new([first, second]), null, cancellation.Token)
        {
            CheckWatchDestination = folder =>
            {
                if (folder == Path.GetDirectoryName(first))
                    cancellation.Cancel();
            }
        };

        Assert.Throws<OperationCanceledException>(() => UnzipNode.Definition.Evaluate(context));
        Assert.Equal("first contents", File.ReadAllText(Path.Combine(destination, "one.txt")));
        Assert.False(Directory.Exists(Path.Combine(destination, "next")));
        Assert.True(File.Exists(first));
        Assert.True(File.Exists(second));
        Assert.Empty(Directory.EnumerateFileSystemEntries(fixture.Root, ".nodedir-*.tmp", SearchOption.AllDirectories));

        static void WriteArchive(string path, string name, string text)
        {
            using var zip = new System.IO.Compression.ZipArchive(File.Create(path), System.IO.Compression.ZipArchiveMode.Create);
            using var entry = new StreamWriter(zip.CreateEntry(name).Open());
            entry.Write(text);
        }
    }

    [Fact]
    public void UnzipPlansNestedFilesFromMultipleArchivesAndDoesNotOverwrite()
    {
        using var fixture = new FolderFixture();
        var first = fixture.File("input", "a.zip");
        var second = fixture.File("input", "b.ZIP");
        MakeArchive(first, "inner/z.txt", "first");
        MakeArchive(second, "inner/a.txt", "second");
        var graph = new GraphData([Node("goto", "input"), new("sort", 0, 0, new() { ["value"] = "System.FileName", ["descending"] = "false" }), Node("unzip", "out")],
            [new(0, 1, "files", "files"), new(1, 2, "files", "files")]);
        var one = Path.Combine(fixture.Root, "out", "inner", "z.txt");
        var two = Path.Combine(fixture.Root, "out", "inner", "a.txt");
        var preview = WorkflowRunner.Preview(graph, fixture.Root, fixture.Root)[2];
        Assert.Equal([first, second, one, two], preview.Files);
        Assert.Equal(PreviewFileEffect.None, preview.PreviewEffectAt(0));
        Assert.Equal(PreviewFileEffect.Destination, preview.PreviewEffectAt(2));
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, "out")));
        var originalArchive = File.ReadAllBytes(first);
        var run = WorkflowRunner.Run(graph, fixture.Root, fixture.Root)[2];
        Assert.Equal(preview.Files, run.Files);
        Assert.Equal("first", File.ReadAllText(one));
        Assert.Equal("second", File.ReadAllText(two));
        Assert.Equal(originalArchive, File.ReadAllBytes(first));
        File.WriteAllText(one, "keep");
        Assert.Equal([first, second], WorkflowRunner.Run(graph, fixture.Root, fixture.Root)[2].Files);
        Assert.Equal("keep", File.ReadAllText(one));

        var failedFolder = Path.Combine(fixture.Root, "failed");
        graph.Nodes[2].Parameters["value"] = failedFolder;
        File.WriteAllText(second, "Not a ZIP archive.");
        var failure = WorkflowRunner.Run(graph, fixture.Root, fixture.Root)[2];
        Assert.Equal([first, second], failure.Files);
        Assert.False(Assert.Single(failure.Effect!.Diagnostics).Skipped);
        Assert.False(Directory.Exists(failedFolder));
        Assert.Empty(Directory.EnumerateFileSystemEntries(fixture.Root, ".nodedir-*.tmp", SearchOption.AllDirectories));

        static void MakeArchive(string path, string name, string text)
        {
            using var file = File.Create(path);
            using var zip = new System.IO.Compression.ZipArchive(file, System.IO.Compression.ZipArchiveMode.Create);
            using var writer = new StreamWriter(zip.CreateEntry(name).Open());
            writer.Write(text);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SavedOpenWithApprovesOnlyTheExpandedApplication(bool wired)
    {
        using var fixture = new FolderFixture();
        var document = fixture.File("input", "document.txt");
        var application = fixture.File("apps", "Viewer.exe");
        var recipe = SubnetTemplate.Instantiate("template:open-first-file");
        recipe.Parameters["application"] = Path.Combine(fixture.Root, "apps", "{ViewerName}.exe");
        recipe.Parameters["viewer"] = wired ? "Dormant" : "Viewer";
        recipe = recipe with { Network = recipe.Network! with { Nodes = [.. recipe.Network.Nodes,
            new("input", 0, 0, new(), Port: new("viewer", "Viewer Name", PortType.String,
                new("viewer", "Viewer Name", PortType.String, "")))] } };
        var graph = new GraphData([Node("goto", "input"), Node("variable", "Viewer"), recipe],
            [new(0, 2, "files", "source"), .. (wired ? new SavedLink[] { new(1, 2, "value", "viewer") } : [])]);
        var project = Path.Combine(fixture.Root, "recipe.ndir");
        ProjectFile.Save(project, graph, new(), fixture.Root);
        graph = ProjectFile.Load(project).Graph;
        var configured = OpenWithAuthorization.ConfiguredApplications(graph);
        Assert.Equal(wired ? [] : new[] { application }, configured);
        var approvals = new List<string>();
        var launched = new List<string>();
        var permission = new OpenWithAuthorization(configured, start => launched.Add(start.FileName), (path, _) =>
        {
            approvals.Add(path);
            return path == application;
        });
        var preview = WorkflowRunner.Preview(graph, fixture.Root, fixture.Root);
        var openIndex = Array.FindIndex(recipe.Network!.Nodes, node => node.Kind == "open-with");
        Assert.Contains(application, preview[2].Children![openIndex].Warning);
        Assert.Empty(approvals);
        Assert.Empty(launched);
        Assert.Equal(document, Assert.Single(WorkflowRunner.Run(graph, fixture.Root, fixture.Root, openWith: permission)[2].Files));
        Assert.Equal(wired ? [application] : Array.Empty<string>(), approvals);
        Assert.Equal(application, Assert.Single(launched));
    }

    [Fact]
    public void FilterByExtensionUsesTheWiredExtensionAndPreservesWatchOccurrences()
    {
        using var fixture = new FolderFixture();
        var first = fixture.File("input", "a.PDF");
        fixture.File("input", "b.txt");
        var second = fixture.File("input", "c.PdF");
        fixture.File("input", "d");
        var filter = Node("filter-by-extension", ".txt");
        var graph = new GraphData([Node("watch-folder", "input"),
            new("set-placeholder-attribute", 0, 0, new() { ["attribute"] = "Tag", ["type"] = "String", ["value"] = "sample" }),
            Node("placeholder-visibility", "false"), Node("variable", " .pdf "), filter],
            [new(0, 1, "files", "files"), new(1, 2, "files", "files"), new(2, 4, "files", "files"), new(3, 4, "value", "value")]);

        var preview = WorkflowRunner.Preview(graph, fixture.Root, fixture.Root, watchPlaceholders: "a.PDF, sample.bin");
        var input = preview[2];
        var matched = preview[4];
        Assert.Equal(new[] { first, second }, matched.Files.Where((_, row) => !matched.IsPlaceholderAt(row)));
        var row = Assert.Single(Enumerable.Range(0, matched.Files.Count), matched.IsPlaceholderAt);
        var original = Assert.Single(Enumerable.Range(0, input.Files.Count), i => input.IsPlaceholderAt(i) && input.Files[i] == first);
        Assert.Equal(first, matched.Files[row]);
        Assert.Same(input.PlaceholderAt(original), matched.PlaceholderAt(row));
        Assert.False(matched.IsFileVisibleAt(row));
        Assert.Equal("sample", matched.AttributeAt("Tag", row));
        foreach (var real in Enumerable.Range(0, matched.Files.Count).Where(i => !matched.IsPlaceholderAt(i)))
        {
            Assert.Equal(Path.GetDirectoryName(first), matched.FileRootAt(real));
            Assert.Null(matched.AttributeAt("Tag", real));
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("pdf")]
    [InlineData(".pdf, .txt")]
    public void FilterByExtensionRejectsInvalidConfigurations(string extension)
    {
        using var fixture = new FolderFixture();
        fixture.File("input", "a.pdf");
        var filter = Node("filter-by-extension", extension);
        var graph = new GraphData([Node("goto", "input"), filter,
            new("null", 0, 0, new())], [new(0, 1, "files", "files"), new(1, 2, "files", "input")]);
        var results = WorkflowRunner.Preview(graph, fixture.Root, fixture.Root);
        Assert.Contains("Enter a file extension", results[1].Error);
        Assert.Empty(results[1].Files);
        Assert.Empty(results[2].Files);
    }

    [Theory]
    [InlineData("available", null)]
    [InlineData("missing", "does not exist")]
    [InlineData("directory", "ordinary file")]
    [InlineData("relative", "absolute local")]
    [InlineData("blank", "absolute local")]
    [InlineData("host", "command or script host")]
    public void CheckApplicationReturnsABooleanBranchCanUseWithoutAuthorization(string kind, string? reason)
    {
        using var fixture = new FolderFixture();
        var input = fixture.File("input", "document.txt");
        var app = fixture.File("apps", "Viewer.exe");
        var configured = kind switch
        {
            "available" => app,
            "missing" => Path.Combine(fixture.Root, "apps", "missing.exe"),
            "directory" => Directory.CreateDirectory(Path.Combine(fixture.Root, "apps", "directory.exe")).FullName,
            "relative" => "apps/Viewer.exe",
            "host" => Path.Combine(fixture.Root, "apps", "cmd.exe"),
            _ => ""
        };
        var graph = new GraphData([Node("goto", "input"), Node("variable", configured),
            new("check-application", 0, 0, new() { ["application"] = app }),
            new("branch", 0, 0, new() { ["condition"] = "false" })],
            [new(1, 2, "value", "application"), new(2, 3, "value", "condition"), new(0, 3, "files", "files")]);
        var permission = new OpenWithAuthorization([], _ => throw new InvalidOperationException("Unexpected launch"),
            (_, _) => throw new InvalidOperationException("Unexpected authorization request"));
        Assert.False(OpenWithAuthorization.ContainsOpenWith(graph));
        Assert.Empty(OpenWithAuthorization.ConfiguredApplications(graph));

        foreach (var results in new[] { WorkflowRunner.Preview(graph, fixture.Root, fixture.Root),
            WorkflowRunner.Run(graph, fixture.Root, fixture.Root, openWith: permission) })
        {
            var available = reason is null;
            Assert.Null(results[2].Error);
            Assert.Equal(available, bool.Parse(results[2].Scalar!));
            if (reason is null)
                Assert.Null(results[2].Warning);
            else
                Assert.Contains(reason, results[2].Warning);
            Assert.Equal(input, Assert.Single((available ? results[3] : results[3].Ports["false"]).Files));
            Assert.True((available ? results[3].Ports["false"] : results[3]).IsInactive);
        }
    }

    [Theory]
    [InlineData("open-first-file", false)]
    [InlineData("open-files-by-extension", false)]
    [InlineData("open-first-file", true)]
    [InlineData("open-files-by-extension", true)]
    public void OpenWithPreflightsOnlyEffectivePromotedApplication(string templateId, bool nested)
    {
        using var fixture = new FolderFixture();
        var literal = fixture.File("apps", "Preflight Viewer.exe");
        var wired = fixture.File("apps", "Dynamic Viewer.exe");
        var recipe = SubnetTemplate.Instantiate("template:" + templateId);
        recipe.Network!.Nodes.Single(node => node.Kind == "open-with").Parameters["application"] = "dormant internal literal";
        recipe.Parameters["application"] = nested ? "dormant nested literal" : literal;
        const string outerPort = "viewer";
        var node = nested
            ? new SavedNode("subnet", 0, 0, new() { [outerPort] = literal }, Name: "Nested recipe", Network: new([
                new("input", 0, 0, new(), Port: new(outerPort, "Viewer", PortType.String,
                    new(outerPort, "Viewer", PortType.String, "", IsExecutable: true))), recipe],
                [new(0, 1, "port", "application")]))
            : recipe;
        var graph = new GraphData([Node("variable", wired), node], []);
        graph.Validate();

        Assert.Equal([literal], OpenWithAuthorization.ConfiguredApplications(graph));

        var connected = graph with { Links = [new(0, 1, "value", nested ? outerPort : "application")] };
        connected.Validate();
        Assert.Empty(OpenWithAuthorization.ConfiguredApplications(connected));
    }

    [Fact]
    public void RunToolBindsOpaqueArgumentsAndRetainsOnlySuccessfulInputOccurrences()
    {
        using var fixture = new FolderFixture();
        var first = fixture.File("input", "a & b.txt");
        var failure = fixture.File("input", "middle.txt");
        var last = fixture.File("input", "z.txt");
        var app = fixture.File("apps", "Fixture Tool.exe");
        var alternate = fixture.File("apps", "Other Tool.exe");
        var copy = Path.Combine(fixture.Root, "output");
        var command = $"\"{app}\"\n\"fixed argument\" pre={{A}} {{FilesIn}} \"\"";
        var opaque = "a b\"c & | > {FilesIn}";
        var tool = new SavedNode("run-tool", 0, 0, new() { ["expression"] = command, ["input-a"] = "unused", ["input-a-type"] = "String" });
        var graph = new GraphData([Node("goto", "input"), Node("copy", "output"),
            new("set-attribute", 0, 0, new() { ["attribute"] = "Tag", ["type"] = "String", ["value"] = "kept" }),
            Node("variable", opaque.Replace("{FilesIn}", "{{FilesIn}}")), tool],
            [new(0, 1, "files", "files"), new(0, 2, "files", "files"), new(2, 4, "files", "files"), new(3, 4, "value", "input-a")]);
        var attempts = new List<string>();
        var permission = new RunToolAuthorization([app], (start, _) =>
        {
            Assert.False(start.UseShellExecute);
            Assert.Equal(app, start.FileName);
            var path = start.ArgumentList[2];
            Assert.Equal(["fixed argument", "pre=" + opaque, path, ""], start.ArgumentList);
            Assert.True(Path.IsPathFullyQualified(path));
            attempts.Add(path);
            return path == failure ? 740 : 0; // A child exit code is not a Win32 launch error.
        });

        var preview = WorkflowRunner.Preview(graph, fixture.Root, fixture.Root)[4];
        Assert.Equal([first, failure, last], preview.Files);
        Assert.Null(preview.Effect);
        Assert.Contains("did not launch", preview.Warning);
        Assert.Throws<InvalidOperationException>(() => WorkflowRunner.Run(graph, fixture.Root, fixture.Root));
        Assert.Throws<InvalidOperationException>(() => WorkflowRunner.Run(graph, fixture.Root, fixture.Root, runTool: new([alternate])));
        var debug = Record.Exception(() => WorkflowRunner.Run(graph, fixture.Root, fixture.Root,
            journal: new DebugFileJournal(1024 * 1024), runTool: permission));
        Assert.Contains("not reversible", debug?.Message);
        Assert.False(Directory.Exists(copy));
        Assert.Empty(attempts);

        var run = WorkflowRunner.Run(graph, fixture.Root, fixture.Root, runTool: permission)[4];
        Assert.Equal([first, failure, last], attempts);
        Assert.Equal([first, last], run.Files);
        Assert.Equal("kept", Assert.Single(run.AttributesAt(0)).Value);
        var failed = Assert.Single(run.Effect!.Diagnostics);
        Assert.Equal(failure, failed.Path);
        Assert.Contains("exit code 740", failed.Reason);
        Assert.False(failed.Skipped);
    }

    [Fact]
    public void RunToolPowerShellApprovalIsSeparateFromExecutableApprovalAndExact()
    {
        using var fixture = new FolderFixture();
        var file = fixture.File("input", "document.txt");
        var app = fixture.File("apps", "Fixture Tool.exe");
        const string script = "Write-Output 'approval probe'";
        var tool = new SavedNode("run-tool", 0, 0, new() { ["expression"] = script, ["use-shell"] = "true" });
        var graph = new GraphData([Node("goto", "input"), Node("copy", "output"), tool],
            [new(0, 1, "files", "files"), new(0, 2, "files", "files")]);
        Assert.Empty(RunToolAuthorization.ConfiguredExecutables(graph));
        Assert.Equal([script], RunToolAuthorization.ConfiguredPowerShellCommands(graph));
        foreach (var permission in new RunToolAuthorization[]
        {
            new([app]),
            new([app], approvedPowerShellCommands: [script + " "]),
            new([app], approvedPowerShellCommands: [script.ToUpperInvariant()])
        })
        {
            var error = Assert.Throws<InvalidOperationException>(() => WorkflowRunner.Run(graph, fixture.Root, fixture.Root, runTool: permission));
            Assert.Contains("approval for the exact authored command", error.Message);
            Assert.False(Directory.Exists(Path.Combine(fixture.Root, "output")));
        }
        var debug = Record.Exception(() => WorkflowRunner.Run(graph, fixture.Root, fixture.Root,
            journal: new DebugFileJournal(1024 * 1024), runTool: new([], approvedPowerShellCommands: [script])));
        Assert.Contains("not reversible", debug?.Message);
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, "output")));
        var preview = WorkflowRunner.Preview(graph, fixture.Root, fixture.Root)[2];
        Assert.Equal([file], preview.Files);
        Assert.Contains("did not launch", preview.Warning);
    }

    [Fact]
    public void RunToolMatchesWiredAttributesToReorderedFilesAndSkipsMissingValues()
    {
        using var fixture = new FolderFixture();
        var first = fixture.File("input", "a.txt");
        var missing = fixture.File("input", "b.txt");
        var last = fixture.File("input", "c.txt");
        var app = fixture.File("apps", "Fixture Tool.exe");
        var graph = new GraphData([
            Node("goto", "input"),
            new("select-range", 0, 0, new() { ["value"] = "0", ["end"] = "2", ["interval"] = "2" }),
            new("set-attribute", 0, 0, new() { ["attribute"] = "Tag", ["type"] = "String", ["value"] = "value {##} {{FilesIn}}" }),
            new("read-attribute", 0, 0, new() { ["attribute"] = "Tag", ["type"] = "String" }),
            new("sort", 0, 0, new() { ["value"] = "System.FileName", ["descending"] = "true" }),
            new("run-tool", 0, 0, new() { ["expression"] = $"\"{app}\" {{InputA}} {{FilesIn}}", ["input-a"] = "fallback", ["input-a-type"] = "String" })],
            [new(0, 1, "files", "files"), new(1, 2, "files", "files"), new(2, 3, "files", "files"),
             new(0, 4, "files", "files"), new(4, 5, "files", "files"), new(3, 5, "attribute", "input-a")]);
        var commands = new List<string[]>();
        var permission = new RunToolAuthorization([app], (start, _) =>
        {
            commands.Add(start.ArgumentList.ToArray());
            return 0;
        });

        var result = WorkflowRunner.Run(graph, fixture.Root, fixture.Root, runTool: permission)[5];

        Assert.Null(result.Error);
        Assert.Collection(commands,
            args => Assert.Equal(["value 01 {FilesIn}", last], args),
            args => Assert.Equal(["value 00 {FilesIn}", first], args));
        Assert.Equal([last, first], result.Files);
        var diagnostic = Assert.Single(result.Effect!.Diagnostics);
        Assert.Equal(missing, diagnostic.Path);
        Assert.Contains("No value for {InputA}", diagnostic.Reason);
    }

    [Fact]
    public void SavedJoinByAttributePassesPairedPathsAsSeparateRunToolArguments()
    {
        using var fixture = new FolderFixture();
        var first = fixture.File("left", "a clip.mp4");
        var second = fixture.File("left", "b clip.mp4");
        var ambiguous = fixture.File("left", "c clip.mp4");
        var unmatched = fixture.File("left", "d clip.mp4");
        var firstPair = fixture.File("right {FilesIn}", "a clip.srt");
        var secondPair = fixture.File("right {FilesIn}", "b clip.srt");
        fixture.File("right {FilesIn}", "c clip.srt");
        fixture.File("right {FilesIn}", "c clip.vtt");
        var app = fixture.File("apps", "Fixture Tool.exe");
        var graph = new GraphData([
            Node("goto", "left"), Stem("VideoKey"),
            new("set-attribute", 0, 0, new() { ["attribute"] = "Tag", ["type"] = "String", ["value"] = "keep {##}" }),
            Node("goto", "right {{FilesIn}}"), Stem("SubtitleKey"),
            new("sort", 0, 0, new() { ["value"] = "System.FileName", ["descending"] = "true" }),
            Node("variable", "SubtitleKey"),
            new("join-by-attribute", 0, 0, new() { ["left-attribute"] = "VideoKey", ["right-attribute"] = "Ignored", ["matched-path-attribute"] = "SubtitlePath" }),
            new("read-attribute", 0, 0, new() { ["attribute"] = "SubtitlePath", ["type"] = "String" }),
            new("run-tool", 0, 0, new() { ["expression"] = $"\"{app}\" {{FilesIn}} -i {{InputA}}", ["input-a"] = "fallback", ["input-a-type"] = "String" })],
            [new(0, 1, "files", "files"), new(1, 2, "files", "files"), new(3, 4, "files", "files"), new(4, 5, "files", "files"),
                new(2, 7, "files", "files-left"), new(5, 7, "files", "files-right"), new(6, 7, "value", "right-attribute"),
                new(7, 8, "matched", "files"), new(7, 9, "matched", "files"), new(8, 9, "attribute", "input-a")]);
        var project = Path.Combine(fixture.Root, "pair.ndir");
        ProjectFile.Save(project, graph, new(), fixture.Root);
        graph = ProjectFile.Load(project).Graph;
        var commands = new List<string[]>();
        var permission = new RunToolAuthorization([app], (start, _) =>
        {
            Assert.Equal(app, start.FileName);
            Assert.False(start.UseShellExecute);
            commands.Add(start.ArgumentList.ToArray());
            return 0;
        });

        var preview = WorkflowRunner.Preview(graph, fixture.Root, fixture.Root);
        Assert.Empty(commands);
        var run = WorkflowRunner.Run(graph, fixture.Root, fixture.Root, runTool: permission);
        Assert.Collection(commands, args => Assert.Equal([first, "-i", firstPair], args),
            args => Assert.Equal([second, "-i", secondPair], args));
        foreach (var results in new[] { preview, run })
        {
            Assert.True(results[5].Files.ToList().IndexOf(secondPair) < results[5].Files.ToList().IndexOf(firstPair));
            Assert.Null(results[7].Error);
            Assert.Equal([first, second], results[7].Files);
            Assert.Equal(unmatched, Assert.Single(results[7].Ports["unmatched"].Files));
            Assert.Equal(ambiguous, Assert.Single(results[7].Ports["ambiguous"].Files));
            Assert.Null(results[7].Effect);
            Assert.Equal([first, second], results[9].Files);
            Assert.Equal(firstPair, results[9].AttributeAt("SubtitlePath", 0));
            Assert.Equal(secondPair, results[9].AttributeAt("SubtitlePath", 1));
            Assert.Equal("keep 00", results[9].AttributeAt("Tag", 0));
            Assert.Equal("keep 01", results[9].AttributeAt("Tag", 1));
            Assert.Equal(Path.GetDirectoryName(first), results[9].FileRootAt(0));
        }

        static SavedNode Stem(string name) => new("read-property", 0, 0,
            new() { ["value"] = "Stem", ["attribute"] = name, ["type"] = "String" });
    }

    [Fact]
    public void JoinByAttributeKeepsTypedKeysAndDuplicateLeftOccurrencesSeparateFromSamples()
    {
        using var fixture = new FolderFixture();
        var leftFile = fixture.File("left", "same.txt");
        var firstRight = fixture.File("right", "first.txt");
        var secondRight = fixture.File("right", "second.txt");
        var competing = fixture.File("right", "twice.txt");
        var matchedSample = Path.Combine(fixture.Root, "right", "sample.txt");
        var left = new NodeResult(Enumerable.Repeat(leftFile, 7).ToArray())
        {
            FileOccurrences = [new(), new(), new(), new(), new(), new(), null],
            FileRoots = ["root-1", "root-2", null, null, null, null, null],
            Placeholders = [null, null, null, null, null, null, new(Visible: false)]
        };
        left = FileAttributeValues.WithRowAttribute(left, "Name", new()
            { [0] = 1m, [1] = "1", [2] = "MATCH", [3] = true, [5] = "sample only", [6] = "sample only" });
        left = FileAttributeValues.WithRowAttribute(left, "MatchedPath", new() { [0] = "old", [1] = "old" });
        var right = new NodeResult([competing, secondRight, competing, firstRight, matchedSample, matchedSample])
        {
            Placeholders = [null, null, null, null, new(), new()]
        };
        right = FileAttributeValues.WithRowAttribute(right, "Name", new()
            { [0] = true, [1] = "1", [2] = true, [3] = 1.0m, [4] = "sample only", [5] = "match" });
        var context = new NodeContext(fixture.Root, fixture.Root, new Dictionary<string, string>(), left, new(), default)
        {
            ExtraInputs = new Dictionary<string, NodeResult> { ["files-right"] = right }
        };

        var joined = NodeRegistry.Get("join-by-attribute").Evaluate(context);

        Assert.Null(joined.Error);
        Assert.Equal([leftFile, leftFile, leftFile], joined.Files);
        Assert.Equal([firstRight, secondRight, matchedSample], Enumerable.Range(0, 3).Select(row => joined.AttributeAt("MatchedPath", row)));
        Assert.Same(left.FileOccurrenceAt(0), joined.FileOccurrenceAt(0));
        Assert.Same(left.FileOccurrenceAt(1), joined.FileOccurrenceAt(1));
        Assert.Equal("root-1", joined.FileRootAt(0));
        Assert.Equal("root-2", joined.FileRootAt(1));
        Assert.True(joined.IsPlaceholderAt(2));
        Assert.False(joined.IsFileVisibleAt(2));
        var unmatched = joined.Ports["unmatched"];
        Assert.Equal(["MATCH", null, "sample only"], Enumerable.Range(0, unmatched.Files.Count).Select(row => unmatched.AttributeAt("Name", row)));
        Assert.Same(left.FileOccurrenceAt(3), joined.Ports["ambiguous"].FileOccurrenceAt(0));
        Assert.Single(joined.Ports["ambiguous"].Files);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OpenWithSkipsDocumentChangedDuringApproval(bool replaceWithDirectory)
    {
        using var fixture = new FolderFixture();
        var pending = fixture.File("input", "a.txt");
        var remaining = fixture.File("input", "b.txt");
        var app = fixture.File("apps", "Viewer.exe");
        var graph = new GraphData([Node("goto", "input"), Node("variable", app),
            new("open-with", 0, 0, new() { ["application"] = "" })],
            [new(0, 2, "files", "files"), new(1, 2, "value", "application")]);
        var approvals = new List<string>();
        var attempts = new List<string>();
        var permission = new OpenWithAuthorization([], start => attempts.Add(Assert.Single(start.ArgumentList)), (path, _) =>
        {
            approvals.Add(path);
            File.Delete(pending);
            if (replaceWithDirectory)
                Directory.CreateDirectory(pending);
            return true;
        });

        var result = WorkflowRunner.Run(graph, fixture.Root, fixture.Root, openWith: permission)[2];

        Assert.Null(result.Error);
        Assert.Equal([app], approvals);
        Assert.Equal([remaining], attempts);
        Assert.Equal([remaining], result.Files);
        var skip = Assert.Single(result.Effect!.Diagnostics);
        Assert.Equal(pending, skip.Path);
        Assert.True(skip.Skipped);
    }

    [Fact]
    public void OpenWithPreviewPlansDocumentsAndExcludesExecutableAndSampleRows()
    {
        using var fixture = new FolderFixture();
        var document = fixture.File("input", "A & B.txt");
        var script = fixture.File("input", "script.ps1");
        var app = fixture.File("apps", "Document Viewer.exe");
        var graph = new GraphData([Node("watch-folder", "input"),
            new("open-with", 0, 0, new() { ["application"] = app }), new("null", 0, 0, new())],
            [new(0, 1, "files", "files"), new(1, 2, "files", "input")]);

        var results = WorkflowRunner.Preview(graph, fixture.Root, fixture.Root, watchPlaceholders: "sample.txt");
        Assert.Null(results[1].Error);
        Assert.Equal([document], results[2].Files);
        Assert.Contains(app, results[1].Warning);
        Assert.Equal("would open", results[1].Effect!.Verb);
        Assert.Equal(1, results[1].Effect!.Succeeded);
        Assert.Equal(2, results[1].Effect!.Diagnostics.Count);
        Assert.Contains(results[1].Effect!.Diagnostics, item => item.Path == script);
        Assert.Contains(results[1].Effect!.Diagnostics, item => Path.GetFileName(item.Path) == "sample.txt");
        Assert.All(results[1].Effect!.Diagnostics, item => Assert.True(item.Skipped));
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    [InlineData(false, 1)]
    public void SiblingRenameInspectionCannotDecideLiveEffects(bool branch, int files)
    {
        using var fixture = new FolderFixture();
        var original = fixture.File("input", "original.txt");
        if (files == 2)
            fixture.File("input", "extra.txt");
        var other = fixture.File("other", "b.txt");
        var rename = new SavedNode("rename", 0, 0, new() { ["value"] = "^.+$", ["replacement"] = "renamed-{#}" });
        var convert = new SavedNode("convert", 0, 0, new() { ["input-type"] = "Number", ["output-type"] = branch ? "Boolean" : "String", ["value"] = "0" });
        var graph = branch
            ? new GraphData([Node("goto", "input"), rename, new SavedNode("count-files", 0, 0, new()), convert, Node("goto", "other"),
                new SavedNode("branch", 0, 0, new() { ["condition"] = "false" }), new SavedNode("remove", 0, 0, new())], [new(0, 1, "files", "files"), new(0, 2, "files", "files"),
                new(2, 3, "value", "value"), new(3, 5, "value", "condition"), new(4, 5, "files", "files"), new(5, 6, "false", "files")])
            : new GraphData([Node("goto", "input"), rename, new SavedNode("count-files", 0, 0, new()), convert, Node("create-folder", "")],
                [new(0, 1, "files", "files"), new(0, 2, "files", "files"), new(2, 3, "value", "value"), new(3, 4, "value", "value")]);
        var preview = WorkflowRunner.Preview(graph, fixture.Root, fixture.Root);
        Assert.Equal(files.ToString(), preview[2].Scalar);
        Assert.True(preview[branch ? 5 : 4].PreviewDeferred);
        Assert.Contains("Use Run", preview[branch ? 5 : 4].Error);
        if (branch)
            Assert.True(preview[6].PreviewDeferred);
        Assert.True(File.Exists(original));
        Assert.True(File.Exists(other));
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, "1")));

        var run = WorkflowRunner.Run(graph, fixture.Root, fixture.Root);
        Assert.Equal("0", run[2].Scalar);
        Assert.False(File.Exists(original));
        Assert.Equal(!branch, File.Exists(other));
        Assert.Equal(!branch, Directory.Exists(Path.Combine(fixture.Root, "0")));
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, "1")));
    }

    [Fact]
    public void UncertainBranchDoesNotActivateIndependentEffectsInsideItsSubnet()
    {
        using var fixture = new FolderFixture();
        var original = fixture.File("input", "original.txt");
        fixture.File("other", "b.txt");
        var inner = new GraphData([new("input", 0, 0, new()) { Port = new("source", "Source", PortType.Files) },
            new("output", 0, 0, new()) { Port = new("kept", "Kept", PortType.Files) }, Node("create-folder", "not-demanded")],
            [new(0, 1, "port", "port")]);
        var graph = new GraphData([Node("goto", "input"), new("rename", 0, 0, new() { ["value"] = "^original$", ["replacement"] = "renamed" }),
            new("count-files", 0, 0, new()), new("convert", 0, 0, new() { ["input-type"] = "Number", ["output-type"] = "Boolean", ["value"] = "0" }),
            Node("goto", "other"), new("branch", 0, 0, new() { ["condition"] = "false" }), new("subnet", 0, 0, new()) { Name = "Gated", Network = inner }],
            [new(0, 1, "files", "files"), new(0, 2, "files", "files"), new(2, 3, "value", "value"), new(3, 5, "value", "condition"),
                new(4, 5, "files", "files"), new(5, 6, "true", "source")]);
        var preview = WorkflowRunner.Preview(graph, fixture.Root, fixture.Root);
        Assert.True(preview[6].PreviewDeferred);
        Assert.DoesNotContain(preview[6].DescendantsAndSelf(), result => result.Effect?.Succeeded > 0);
        Assert.True(File.Exists(original));
        var run = WorkflowRunner.Run(graph, fixture.Root, fixture.Root);
        Assert.True(run[6].IsInactive);
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, "not-demanded")));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void BranchRejectsBooleanListsBeforeEitherArmCanWrite(int count)
    {
        using var fixture = new FolderFixture();
        Directory.CreateDirectory(Path.Combine(fixture.Root, "input"));
        for (var i = 0; i < count; i++)
            fixture.File("input", $"{i}.txt");
        var graph = new GraphData([Node("goto", "input"),
            new("set-attribute", 0, 0, new() { ["attribute"] = "Flag", ["type"] = "Boolean", ["value"] = "true" }),
            new("read-attribute", 0, 0, new() { ["attribute"] = "Flag", ["type"] = "Boolean" }),
            new("branch", 0, 0, new() { ["condition"] = "true" }), Node("copy", "yes"), Node("copy", "no")],
            [new(0, 1, "files", "files"), new(1, 2, "files", "files"), new(0, 3, "files", "files"),
                new(2, 3, "attribute", "condition"), new(3, 4, "true", "files"), new(3, 5, "false", "files")]);
        foreach (var evaluate in new Func<GraphData, IReadOnlyDictionary<int, NodeResult>>[] {
            graph => WorkflowRunner.Preview(graph, fixture.Root, fixture.Root),
            graph => WorkflowRunner.Run(graph, fixture.Root, fixture.Root) })
        {
            var results = evaluate(graph);
            Assert.Equal("Branch does not support Boolean lists. Use Split for per-file conditions.", results[3].Error);
            Assert.Empty(results[4].Files);
            Assert.Empty(results[5].Files);
            Assert.False(Directory.Exists(Path.Combine(fixture.Root, "yes")));
            Assert.False(Directory.Exists(Path.Combine(fixture.Root, "no")));
        }
    }

    [Fact]
    public void SplitUsesTheSelectedDuplicateOccurrenceEvenAfterSortingAndFiltering()
    {
        using var fixture = new FolderFixture();
        var file = fixture.File("input", "file.txt");
        var graph = new GraphData([Node("goto", "input"), new("file-set-operations", 0, 0, new()),
            new("read-attribute", 0, 0, new() { ["attribute"] = "Duplicate", ["type"] = "Boolean" }),
            new("select-range", 0, 0, new() { ["value"] = "0", ["end"] = "0" }), Node("split", "ignored literal"),
            Node("copy", "yes"), Node("copy", "no"),
            new("sort", 0, 0, new() { ["value"] = "Duplicate", ["descending"] = "true" })],
            [new(0, 1, "files", "files"), new(0, 1, "files", "files-b"), new(1, 2, "files", "files"),
                // The marked occurrence sorts first but is still row two on the series wire.
                new(1, 7, "files", "files"), new(7, 3, "files", "files"), new(3, 4, "files", "files"),
                new(2, 4, "attribute", "condition"), new(4, 5, "matched", "files"), new(4, 6, "unmatched", "files")]);
        var preview = WorkflowRunner.Preview(graph, fixture.Root, fixture.Root);
        Assert.Null(preview[4].Error);
        Assert.Equal([file], preview[4].Files);
        Assert.Empty(preview[4].Ports["unmatched"].Files);
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, "yes")));
        var run = WorkflowRunner.Run(graph, fixture.Root, fixture.Root);
        Assert.Null(run[4].Error);
        Assert.True(File.Exists(Path.Combine(fixture.Root, "yes", "file.txt")));
        Assert.False(File.Exists(Path.Combine(fixture.Root, "no", "file.txt")));
    }

    [Fact]
    public async Task WatchFolderWaitsForAnOpenWriterAndDoesNotTriggerForAChildDirectory()
    {
        if (!OperatingSystem.IsWindows())
            return; // Windows share modes let this test hold a writer open deterministically.
        using var fixture = new FolderFixture();
        var existing = fixture.File("input", "old.txt");
        var output = Path.Combine(fixture.Root, "output");
        var graph = new GraphData([Node("watch-folder", "input"), Node("copy", "output")],
            [new(0, 1, "files", "files")]);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runs = Channel.CreateUnbounded<IReadOnlyDictionary<int, NodeResult>>();
        var session = WatchWorkflow.RunAsync(graph, fixture.Root, fixture.Root, () => started.SetResult(), (results, _) => runs.Writer.TryWrite(results), stop.Token);
        try
        {
            await started.Task.WaitAsync(stop.Token);
            Assert.Equal(existing, Assert.Single((await runs.Reader.ReadAsync(stop.Token))[0].Files));
            Assert.True(File.Exists(Path.Combine(output, "old.txt")));
            fixture.File("input/nested", "ignored.txt");
            await Task.Delay(700, stop.Token);
            Assert.False(runs.Reader.TryRead(out _));
            var unfinished = Path.Combine(fixture.Root, "input", "unfinished.txt");
            using (var stream = File.Open(unfinished, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            {
                stream.Write("first "u8);
                stream.Flush();
                fixture.File("input", "quick.txt");
                await Task.Delay(850, stop.Token);
                Assert.False(runs.Reader.TryRead(out _));
                Assert.Equal("old.txt", Path.GetFileName(Assert.Single(Directory.GetFiles(output))));
                stream.Write("last"u8);
            }
            var result = await runs.Reader.ReadAsync(stop.Token);
            Assert.Equal(new[] { existing, Path.Combine(fixture.Root, "input", "quick.txt"), unfinished }, result[0].Files);
            Assert.Equal("first last", File.ReadAllText(Path.Combine(output, "unfinished.txt")));
            Assert.False(File.Exists(Path.Combine(output, "ignored.txt")));
        }
        finally
        {
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session);
        }
    }

    [Fact]
    public async Task WatchFolderDoesNotFallBackToAStaticSelectionOrWriteIntoTheWatchedFolder()
    {
        using var fixture = new FolderFixture();
        fixture.File("input", "old.txt");
        fixture.File("static", "static.txt");
        var graph = new GraphData([Node("watch-folder", "input"), Node("goto", "static"),
            new("branch", 0, 0, new() { ["condition"] = "false" }), new("file-set-operations", 0, 0, new()),
            Node("copy", "unrelated"), Node("copy", "input")],
            [new(0, 2, "files", "files"), new(1, 3, "files", "files-b"), new(2, 3, "true", "files"),
                new(3, 4, "files", "files"), new(2, 5, "false", "files")]);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runs = Channel.CreateUnbounded<IReadOnlyDictionary<int, NodeResult>>();
        var session = WatchWorkflow.RunAsync(graph, fixture.Root, fixture.Root, () => started.SetResult(), (results, _) => runs.Writer.TryWrite(results), stop.Token);
        try
        {
            await started.Task.WaitAsync(stop.Token);
            AssertSafe(await runs.Reader.ReadAsync(stop.Token));
            fixture.File("input", "arrived.txt");
            AssertSafe(await runs.Reader.ReadAsync(stop.Token));

            void AssertSafe(IReadOnlyDictionary<int, NodeResult> results)
            {
                Assert.True(results[4].IsInactive);
                Assert.Contains("watched folder", results[5].Error);
                Assert.False(Directory.Exists(Path.Combine(fixture.Root, "unrelated")));
                Assert.Empty(results[5].Files);
            }
        }
        finally
        {
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session);
        }
    }

    [Fact]
    public async Task WatchFolderCanMoveRealFilesThroughAnEventConnectedSubnet()
    {
        using var fixture = new FolderFixture();
        var existing = fixture.File("input", "old.txt", "existing");
        var move = SubnetTemplate.Move();
        move.Parameters["destination"] = "out";
        var graph = new GraphData([Node("watch-folder", "input"), move], [new(0, 1, "files", "source")]);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runs = Channel.CreateUnbounded<IReadOnlyDictionary<int, NodeResult>>();
        var session = WatchWorkflow.RunAsync(graph, fixture.Root, fixture.Root, () => started.SetResult(), (results, _) => runs.Writer.TryWrite(results), stop.Token);
        try
        {
            await started.Task.WaitAsync(stop.Token);
            var moved = Assert.Single((await runs.Reader.ReadAsync(stop.Token))[1].Files);
            Assert.Equal("old.txt", Path.GetFileName(moved));
            Assert.False(File.Exists(existing));
            Assert.Equal("existing", File.ReadAllText(moved));
            var arrived = fixture.File("input", "arrived.txt", "new");
            var result = Assert.Single((await runs.Reader.ReadAsync(stop.Token))[1].Files);
            Assert.Equal("arrived.txt", Path.GetFileName(result));
            Assert.False(File.Exists(arrived));
            Assert.Equal("new", File.ReadAllText(result));
            Assert.Equal("existing", File.ReadAllText(moved));
        }
        finally
        {
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session);
        }
    }

    [Fact]
    public void PlaceholderPrimitivesPassRealFilesAndDoNotDemandPreviewOnlyParameterSuppliersOnRun()
    {
        using var fixture = new FolderFixture();
        var real = fixture.File("input", "real.txt");
        var graph = new GraphData([Node("goto", "input"), Node("create-folder", "preview-only"),
            new("set-placeholder-attribute", 0, 0, new() { ["attribute"] = "Tag", ["type"] = "String", ["value"] = "sample" }),
            Node("placeholder-visibility", "false"), Node("copy", "output")],
            [new(0, 2, "files", "files"), new(1, 2, "value", "value"), new(2, 3, "files", "files"), new(3, 4, "files", "files")]);
        var result = WorkflowRunner.Run(graph, fixture.Root, fixture.Root);
        Assert.Equal(real, Assert.Single(result[3].Files));
        Assert.Empty(result[3].AttributesAt(0));
        Assert.False(result[3].IsPlaceholderAt(0));
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, "preview-only")));
        Assert.True(File.Exists(Path.Combine(fixture.Root, "output", "real.txt")));
    }

    [Fact]
    public void BuildPathReturnsAnAbsolutePathWithoutCreatingIt()
    {
        using var fixture = new FolderFixture();
        var expected = Path.Combine(fixture.Root, "base", "adjusted", "file.txt");
        var graph = new GraphData([Node("variable", "one/../adjusted/file.txt"),
            new("build-path", 0, 0, new() { ["base"] = "base", ["relative"] = "unused" })],
            [new(0, 1, "value", "relative")]);

        Assert.Equal(expected, WorkflowRunner.Preview(graph, fixture.Root, fixture.Root)[1].Scalar);
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, "base")));
        Assert.Equal(expected, WorkflowRunner.Run(graph, fixture.Root, fixture.Root)[1].Scalar);
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, "base")));
    }

    [Theory]
    [InlineData("../base/file.txt")]
    [InlineData("a/../../file.txt")]
    [InlineData("/file.txt")]
    [InlineData("bad\0name")]
    public void BuildPathRejectsInvalidOrEscapingSuffixes(string suffix)
    {
        using var fixture = new FolderFixture();
        var graph = new GraphData([new("build-path", 0, 0, new() { ["base"] = "base", ["relative"] = suffix })], []);
        var result = WorkflowRunner.Preview(graph, fixture.Root, fixture.Root)[0];
        Assert.NotNull(result.Error);
        Assert.Null(result.Scalar);
        Assert.Empty(Directory.EnumerateFileSystemEntries(fixture.Root));
    }

    [Fact]
    public void CompareFoldersPartitionsRecursiveFilesByRelativePathNotContents()
    {
        using var fixture = new FolderFixture();
        var aZ = fixture.File("a/z", "name.txt", "same bytes");
        var aA = fixture.File("a/a/deep", "name.txt", "A only");
        var bA = fixture.File("b/other", "name.txt", "same bytes");
        var commonA = fixture.File("a/shared/deep", "notes.txt", "A contents");
        var commonB = fixture.File("b/shared/deep", "notes.txt", "different B contents");
        var graph = new GraphData([new("compare-folders", 0, 0, new() { ["folder-a"] = "a", ["folder-b"] = "b" })], []);

        Check(WorkflowRunner.Preview(graph, fixture.Root, fixture.Root)[0]);
        Check(WorkflowRunner.Run(graph, fixture.Root, fixture.Root)[0]);
        Assert.Equal("A contents", File.ReadAllText(commonA));
        Assert.Equal("different B contents", File.ReadAllText(commonB));

        void Check(NodeResult result)
        {
            Assert.Null(result.Error);
            Assert.Equal([aA, aZ], result.Files);
            Assert.Equal([bA], result.Ports["only-b"].Files);
            Assert.Equal([commonA], result.Ports["common-a"].Files);
            Assert.Equal([commonB], result.Ports["common-b"].Files);
        }
    }

    [Theory]
    [InlineData("0", 1)]
    [InlineData("1", 2)]
    [InlineData("-1", 3)]
    public void CompareFoldersLimitsBothTreesByFolderDepth(string depth, int count)
    {
        using var fixture = new FolderFixture();
        var a = new[] { fixture.File("a", "a.txt"), fixture.File("a/sub", "a.txt"), fixture.File("a/sub/deep", "a.txt") };
        var b = new[] { fixture.File("b", "b.txt"), fixture.File("b/sub", "b.txt"), fixture.File("b/sub/deep", "b.txt") };
        var graph = new GraphData([new("compare-folders", 0, 0, new()
            { ["folder-a"] = "a", ["folder-b"] = "b", ["max-depth"] = depth })], []);

        foreach (var result in new[] { WorkflowRunner.Preview(graph, fixture.Root, fixture.Root)[0],
                     WorkflowRunner.Run(graph, fixture.Root, fixture.Root)[0] })
        {
            Assert.Null(result.Error);
            Assert.Equal(a.Take(count), result.Files);
            Assert.Equal(b.Take(count), result.Ports["only-b"].Files);
        }
    }

    [Fact]
    public void CompareFoldersDefersAfterAnEarlierCopyPlansAFileInANewDescendant()
    {
        using var fixture = new FolderFixture();
        var source = fixture.File("source", "notes.txt");
        Directory.CreateDirectory(Path.Combine(fixture.Root, "a"));
        Directory.CreateDirectory(Path.Combine(fixture.Root, "b"));
        var graph = new GraphData([Node("goto", "source"), Node("copy", "a/new/deep"),
            new("compare-folders", 0, 0, new() { ["folder-a"] = "a", ["folder-b"] = "b" })], [new(0, 1, "files", "files")]);

        Assert.True(WorkflowRunner.Preview(graph, fixture.Root, fixture.Root)[2].PreviewDeferred);
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, "a", "new")));
        Assert.Equal([Path.Combine(fixture.Root, "a", "new", "deep", Path.GetFileName(source))],
            WorkflowRunner.Run(graph, fixture.Root, fixture.Root)[2].Files);
    }

    [Fact]
    public void GoRecursiveExplicitDepthPreservesRelativePathsForCopy()
    {
        using var fixture = new FolderFixture();
        var rootFile = fixture.File("default", "root.txt");
        var childFile = fixture.File("default/child", "child.txt", "from child");
        fixture.File("default/child/deep", "excluded.txt");
        Directory.CreateDirectory(Path.Combine(fixture.Root, "default", "empty"));
        var defaultFolder = Path.Combine(fixture.Root, "default");
        var graph = new GraphData([SubnetTemplate.GoRecursive(),
            new("copy", 0, 0, new() { ["value"] = "out", ["preserve-relative-paths"] = "true" })], [new(0, 1, "files", "files")]);
        graph.Nodes[0].Parameters["max-depth"] = "1";
        var output = Path.Combine(fixture.Root, "out");
        var copiedChild = Path.Combine(output, "child", "child.txt");
        var copiedRoot = Path.Combine(output, "root.txt");

        var preview = WorkflowRunner.Preview(graph, defaultFolder, fixture.Root);
        Assert.Equal([childFile, rootFile], preview[0].Files);
        Assert.Equal([copiedChild, copiedRoot], preview[1].Files);
        Assert.False(Directory.Exists(output));

        var run = WorkflowRunner.Run(graph, defaultFolder, fixture.Root);
        Assert.Equal(preview[0].Files, run[0].Files);
        Assert.Equal(preview[1].Files, run[1].Files);
        Assert.Equal("from child", File.ReadAllText(copiedChild));
        Assert.True(File.Exists(childFile));
        Assert.False(Directory.Exists(Path.Combine(output, "empty")));
        Assert.False(Directory.Exists(Path.Combine(output, "child", "deep")));
    }

    [Fact]
    public void CopyWithPreserveRelativePathsKeepsPerRowRootsThroughSelectionAndRenames()
    {
        using var fixture = new FolderFixture();
        var a = fixture.File("a/first/deep", "same.txt", "from A");
        var b = fixture.File("b/second/deep", "same.txt", "from B");
        var existing = fixture.File("output/first/deep", "same.txt", "destination collision");
        var outputB = Path.Combine(fixture.Root, "output", "second", "deep", "same.txt");
        var finalB = Path.Combine(fixture.Root, "final", "second", "deep", "renamed.txt");
        var graph = new GraphData([
            new("compare-folders", 0, 0, new() { ["folder-a"] = "a", ["folder-b"] = "b" }),
            new("file-set-operations", 0, 0, new()),
            new("copy", 0, 0, new() { ["value"] = "output", ["preserve-relative-paths"] = "true" }),
            new("rename", 0, 0, new() { ["value"] = "^same$", ["replacement"] = "renamed" }),
            new("copy", 0, 0, new() { ["value"] = "final", ["preserve-relative-paths"] = "true" })],
            [new(0, 1, "only-a", "files"), new(0, 1, "only-b", "files-b"), new(1, 2, "files", "files"),
                new(2, 3, "files", "files"), new(3, 4, "files", "files")]);

        Check(WorkflowRunner.Preview(graph, fixture.Root, fixture.Root));
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, "output", "second")));
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, "final")));
        Check(WorkflowRunner.Run(graph, fixture.Root, fixture.Root));
        Assert.Equal("from A", File.ReadAllText(a));
        Assert.Equal("from B", File.ReadAllText(b));
        Assert.Equal("destination collision", File.ReadAllText(existing));
        Assert.Equal("from B", File.ReadAllText(finalB));

        void Check(IReadOnlyDictionary<int, NodeResult> results)
        {
            Assert.Equal([outputB], results[2].Files);
            Assert.True(Assert.Single(results[2].Effect!.Diagnostics).Skipped);
            Assert.Equal([b], results[2].Ports["copied-sources"].Files);
            Assert.Equal([finalB], results[4].Files);
        }
    }

    [Fact]
    public void CopyWithPreserveRelativePathsRejectsNestedLinkOutsideDestination()
    {
        using var fixture = new FolderFixture();
        var sample = fixture.File("a/nested/deep", "notes.txt");
        var outFolder = Directory.CreateDirectory(Path.Combine(fixture.Root, "out")).FullName;
        var outside = Directory.CreateDirectory(Path.Combine(fixture.Root, "outside")).FullName;
        Directory.CreateDirectory(Path.Combine(fixture.Root, "b"));
        var linkFolder = Path.Combine(outFolder, "nested");
        if (OperatingSystem.IsWindows())
        {
            using var junction = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/d /c mklink /j \"{linkFolder}\" \"{outside}\"")
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
            Assert.True(junction.WaitForExit(5000));
            Assert.Equal(0, junction.ExitCode);
        }
        else
            Directory.CreateSymbolicLink(linkFolder, outside);
        try
        {
            var graph = new GraphData([new("compare-folders", 0, 0, new() { ["folder-a"] = "a", ["folder-b"] = "b" }),
                new("copy", 0, 0, new() { ["value"] = "out", ["preserve-relative-paths"] = "true" })],
                [new(0, 1, "only-a", "files")]);
            foreach (var run in new[] { false, true })
            {
                var result = (run ? WorkflowRunner.Run(graph, fixture.Root, fixture.Root) : WorkflowRunner.Preview(graph, fixture.Root, fixture.Root))[1];
                Assert.Empty(result.Files);
                var diagnostic = Assert.Single(result.Effect!.Diagnostics);
                Assert.False(diagnostic.Skipped);
                Assert.Contains("link", diagnostic.Reason);
                Assert.Empty(Directory.EnumerateFileSystemEntries(outside));
                Assert.True(File.Exists(sample));
            }
        }
        finally { Directory.Delete(linkFolder); }
    }

    [Fact]
    public void CopyWithPreserveRelativePathsKeepsTheVerifiedDestinationRootThroughRemove()
    {
        using var fixture = new FolderFixture();
        var original = fixture.File("a/nested/deep", "notes.txt");
        Directory.CreateDirectory(Path.Combine(fixture.Root, "empty"));
        var graph = new GraphData([
            new("compare-folders", 0, 0, new() { ["folder-a"] = "a", ["folder-b"] = "empty" }),
            new("copy", 0, 0, new() { ["value"] = "out", ["preserve-relative-paths"] = "true" }), new("remove", 0, 0, new()),
            new("copy", 0, 0, new() { ["value"] = "backup", ["preserve-relative-paths"] = "true" })],
            [new(0, 1, "only-a", "files"), new(1, 2, "copied-sources", "files"), new(2, 3, "related", "files")]);
        var backup = Path.Combine(fixture.Root, "backup", "nested", "deep", "notes.txt");

        Assert.Equal([backup], WorkflowRunner.Preview(graph, fixture.Root, fixture.Root)[3].Files);
        Assert.True(File.Exists(original));
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, "backup")));
        Assert.Equal([backup], WorkflowRunner.Run(graph, fixture.Root, fixture.Root)[3].Files);
        Assert.False(File.Exists(original));
        Assert.Equal("notes.txt", File.ReadAllText(backup));
    }

    [Fact]
    public void RenameThenCopyPreviewsTheSameLiteralTildeNameAsRun()
    {
        using var fixture = new FolderFixture();
        var source = fixture.File("source", "draft.txt");
        var renamed = Path.Combine(fixture.Root, "source", "draft~final.txt");
        var copy = Path.Combine(fixture.Root, "out", "draft~final.txt");
        var graph = new GraphData([Node("goto", "source"),
            new("rename", 0, 0, new() { ["value"] = "^draft$", ["replacement"] = "draft~final" }),
            Node("copy", "out")], [new(0, 1, "files", "files"), new(1, 2, "files", "files")]);

        Verify(WorkflowRunner.Preview(graph, fixture.Root, fixture.Root));
        Assert.Equal(source, Assert.Single(Directory.GetFiles(Path.GetDirectoryName(source)!)));
        Assert.Equal("draft.txt", File.ReadAllText(source));
        Assert.False(Directory.Exists(Path.GetDirectoryName(copy)!));

        Verify(WorkflowRunner.Run(graph, fixture.Root, fixture.Root));
        Assert.Equal(renamed, Assert.Single(Directory.GetFiles(Path.GetDirectoryName(source)!)));
        Assert.Equal(copy, Assert.Single(Directory.GetFiles(Path.GetDirectoryName(copy)!)));
        Assert.Equal("draft.txt", File.ReadAllText(renamed));
        Assert.Equal("draft.txt", File.ReadAllText(copy));

        void Verify(IReadOnlyDictionary<int, NodeResult> results)
        {
            foreach (var (node, path) in new[] { (1, renamed), (2, copy) })
            {
                Assert.False(results[node].PreviewDeferred, results[node].Error);
                Assert.Equal(path, Assert.Single(results[node].Files));
                Assert.Equal(1, results[node].Effect!.Succeeded);
                Assert.Empty(results[node].Effect!.Diagnostics);
            }
        }
    }

    [Fact]
    public void RenameKeepsLiteralTildeCollisionChecks()
    {
        using var fixture = new FolderFixture();
        var first = fixture.File("source", "a.txt");
        var second = fixture.File("source", "b.txt");
        var reservations = new PathReservations();
        var destination = Path.Combine(fixture.Root, "source", "draft~final.txt");

        Assert.Equal(destination, Assert.Single(FileRename.Plan([first], "^a$", "draft~final", reservations, default).Files));
        AssertSkipped(FileRename.Plan([second], "^b$", "draft~final", reservations, default));
        Assert.False(File.Exists(destination));

        File.WriteAllText(destination, "keep");
        AssertSkipped(FileRename.Plan([second], "^b$", "draft~final", new PathReservations(), default));
        AssertSkipped(FileRename.Execute([second], "^b$", "draft~final", default));
        Assert.Equal("keep", File.ReadAllText(destination));
        Assert.Equal("b.txt", File.ReadAllText(second));

        static void AssertSkipped(FileRename.Batch batch)
        {
            Assert.Empty(batch.Files);
            Assert.True(Assert.Single(batch.Notices).Skipped);
        }
    }

    [Fact]
    public void RenameDoesNotTreatDosAliasesAsLiteralNames()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var fixture = new FolderFixture();
        var source = fixture.File("source", "draft.txt");
        var sentinel = fixture.File("source", "Long Ordinary Filename.txt");
        var shortPath = new StringBuilder(32768);
        Assert.NotEqual(0u, GetShortPathName(sentinel, shortPath, (uint)shortPath.Capacity));
        var aliasName = Path.GetFileName(shortPath.ToString());
        if (aliasName.Equals(Path.GetFileName(sentinel), StringComparison.OrdinalIgnoreCase))
            return; // The volume may not generate 8.3 names.
        var alias = Path.Combine(Path.GetDirectoryName(sentinel)!, aliasName);
        Assert.Equal("Long Ordinary Filename.txt", File.ReadAllText(alias));

        foreach (var (file, replacement) in new[] { (source, Path.GetFileNameWithoutExtension(aliasName)), (alias, "other") })
        {
            AssertRejected(FileRename.Plan([file], "^.+$", replacement, new PathReservations(), default));
            AssertRejected(FileRename.Execute([file], "^.+$", replacement, default));
        }
        Assert.Equal(new[] { sentinel, source }.Order(StringComparer.Ordinal),
            Directory.GetFiles(Path.GetDirectoryName(source)!).Order(StringComparer.Ordinal));
        Assert.Equal("Long Ordinary Filename.txt", File.ReadAllText(sentinel));
        Assert.Equal("draft.txt", File.ReadAllText(source));

        static void AssertRejected(FileRename.Batch batch)
        {
            Assert.Empty(batch.Files);
            Assert.Contains("short-name alias", Assert.Single(batch.Notices).Reason);
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "GetShortPathNameW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetShortPathName(string path, StringBuilder shortPath, uint capacity);

    [Fact]
    public void CopyReservesDistinctCollisionNamesInPreviewAndRun()
    {
        using var fixture = new FolderFixture();
        var source = fixture.File("source", "notes.txt");
        var existing = fixture.File("out", "notes.txt");
        File.WriteAllText(existing, "keep");
        var graph = new GraphData([Node("goto", "source"), Copy(), Copy()],
            [new(0, 1, "files", "files"), new(0, 2, "files", "files")]);
        var first = Path.Combine(fixture.Root, "out", "notes - Copy.txt");
        var next = Path.Combine(fixture.Root, "out", "notes - Copy (1).txt");
        var preview = WorkflowRunner.Preview(graph, fixture.Root, fixture.Root);
        Assert.Equal(first, Assert.Single(preview[1].Files));
        Assert.Equal(next, Assert.Single(preview[2].Files));
        Assert.False(File.Exists(first));
        Assert.False(File.Exists(next));
        var run = WorkflowRunner.Run(graph, fixture.Root, fixture.Root);
        Assert.Equal(first, Assert.Single(run[1].Files));
        Assert.Equal(next, Assert.Single(run[2].Files));
        Assert.Equal("keep", File.ReadAllText(existing));
        Assert.Equal(File.ReadAllText(source), File.ReadAllText(first));
        Assert.Equal(File.ReadAllText(source), File.ReadAllText(next));

        static SavedNode Copy() => new("copy", 0, 0, new() { ["value"] = "out", ["rename-on-collision"] = "true" });
    }

    [Fact]
    public void CreateFolderPreviewsAndCreatesTheDestinationBeforeCopy()
    {
        using var fixture = new FolderFixture();
        var source = fixture.File("source", "notes.txt");
        var destination = Path.Combine(fixture.Root, "new", "nested");
        var copied = Path.Combine(destination, "notes.txt");
        var graph = new GraphData([Node("create-folder", "new/nested"), Node("goto", "source"), Node("copy", "unused"),
            Node("goto", "unused")], [new(0, 2, "value", "value"), new(1, 2, "files", "files"), new(0, 3, "value", "value")]);

        var preview = WorkflowRunner.Preview(graph, fixture.Root, fixture.Root);
        Assert.Null(preview[0].Error);
        Assert.Equal(destination, preview[0].Scalar);
        Assert.Equal(1, preview[0].Effect!.Succeeded);
        Assert.Equal([copied], preview[2].Files);
        Assert.True(preview[3].PreviewDeferred); // Copy has already changed the planned listing.
        Assert.False(Directory.Exists(destination));

        var run = WorkflowRunner.Run(graph, fixture.Root, fixture.Root);
        Assert.Equal(destination, run[0].Scalar);
        Assert.Equal(File.ReadAllText(source), File.ReadAllText(copied));
        Assert.Equal([copied], run[2].Files);
        var again = WorkflowRunner.Run(graph, fixture.Root, fixture.Root);
        Assert.Null(again[0].Error);
        Assert.Equal(destination, again[0].Scalar);
        Assert.Equal(0, again[0].Effect!.Succeeded);
        Assert.True(Assert.Single(again[0].Effect!.Diagnostics).Skipped);
    }

    [Theory]
    [InlineData("  ", "Enter a folder path.")]
    [InlineData("source/item.txt", "A file occupies")]
    [InlineData("source/item.txt/child", null)]
    [InlineData("bad\0path", null)]
    [InlineData("//test.invalid/share/folder", "Create Folder does not support network destinations.")]
    public void CreateFolderRejectsUnusableDestinations(string operand, string? message)
    {
        if (operand.StartsWith("//", StringComparison.Ordinal) && !OperatingSystem.IsWindows())
            return;
        using var fixture = new FolderFixture();
        var file = fixture.File("source", "item.txt");
        var graph = new GraphData([new("variable", 0, 0, new() { ["value"] = operand }, PortType.String),
            Node("create-folder", "unused")], [new(0, 1, "value", "value")]);
        foreach (var result in new[] { WorkflowRunner.Preview(graph, fixture.Root, fixture.Root)[1],
            WorkflowRunner.Run(graph, fixture.Root, fixture.Root)[1] })
        {
            Assert.NotNull(result.Error);
            if (message is not null)
                Assert.StartsWith(message, result.Error);
            Assert.Null(result.Scalar);
            Assert.Null(result.Effect);
        }
        Assert.Equal(file, Assert.Single(Directory.EnumerateFiles(fixture.Root, "*", SearchOption.AllDirectories)));
        Assert.Single(Directory.EnumerateDirectories(fixture.Root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void DistinctFilesPreservesCopyProvenanceAndTheEmptyActiveArm()
    {
        using var fixture = new FolderFixture();
        var source = fixture.File("source", "notes.txt");
        var destination = Path.Combine(fixture.Root, "out", "notes.txt");
        var graph = new GraphData([Node("goto", "source"), Node("copy", "out"), new("distinct-files", 0, 0, new()),
            new("remove", 0, 0, new()), Node("filter-by-extension", ".csv"), new("branch", 0, 0, new() { ["condition"] = "true" }),
            new("distinct-files", 0, 0, new()), new("distinct-files", 0, 0, new())], [new(0, 1, "files", "files"),
                new(1, 2, "copied-sources", "files"), new(2, 3, "files", "files"), new(0, 4, "files", "files"),
                new(4, 5, "files", "files"), new(5, 6, "true", "files"), new(5, 7, "false", "files")]);
        var preview = WorkflowRunner.Preview(graph, fixture.Root, fixture.Root);
        Assert.Equal([source], preview[3].PlannedRemovals);
        Assert.Contains(destination, preview[3].PlannedFiles!);
        Assert.True(File.Exists(source));
        Assert.False(File.Exists(destination));
        Verify(preview);
        Verify(WorkflowRunner.Run(graph, fixture.Root, fixture.Root));
        Assert.False(File.Exists(source));
        Assert.Equal("notes.txt", File.ReadAllText(destination));

        void Verify(IReadOnlyDictionary<int, NodeResult> results)
        {
            Assert.Equal([destination], results[3].Files);
            Assert.Null(results[6].Error);
            Assert.False(results[6].IsInactive);
            Assert.Empty(results[6].Files);
            Assert.True(results[7].IsInactive);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RenameRejectsChangingACopiedSourceWithoutDroppingUnchangedRows(bool preview)
    {
        using var fixture = new FolderFixture();
        var source = fixture.File("source", "a.txt");
        var unchanged = fixture.File("source", "b.txt");
        var renamed = Path.Combine(fixture.Root, "source", "renamed.txt");
        var unchangedCopy = Path.Combine(fixture.Root, "out", "b.txt");
        var graph = new GraphData([Node("goto", "source"), Node("copy", "out"),
            new("rename", 0, 0, new() { ["value"] = "^a$", ["replacement"] = "renamed" }),
            new("remove", 0, 0, new())], [new(0, 1, "files", "files"), new(1, 2, "copied-sources", "files"),
            new(2, 3, "files", "files")]);

        var results = preview ? WorkflowRunner.Preview(graph, fixture.Root, fixture.Root)
            : WorkflowRunner.Run(graph, fixture.Root, fixture.Root);

        Assert.True(File.Exists(source));
        Assert.False(File.Exists(renamed));
        Assert.Empty(results[2].InvalidatedPaths);
        Assert.Equal([unchanged], results[2].Files);
        var diagnostic = Assert.Single(results[2].Effect!.Diagnostics);
        Assert.Equal(source, diagnostic.Path);
        Assert.Contains("copy verification", diagnostic.Reason);
        Assert.Equal(preview ? [unchanged] : Array.Empty<string>(), results[3].PlannedRemovals);
        Assert.Equal([unchangedCopy], results[3].Files);
        Assert.Equal(preview, File.Exists(unchanged));
    }

    private static SavedNode Node(string kind, string value) => new(kind, 0, 0, new() { ["value"] = value });

    private sealed class FolderFixture : IDisposable
    {
        private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory();
        public string Root => _folder.FullName;
        public string File(string folder, string name, string? contents = null)
        {
            var path = Path.Combine(_folder.CreateSubdirectory(folder).FullName, name);
            System.IO.File.WriteAllText(path, contents ?? name);
            return path;
        }
        public void Dispose() => _folder.Delete(recursive: true);
    }

    [Fact]
    public void ThrowMessageForwardsIterationFailuresToOnFailure()
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-notice-failures-");
        try
        {
            var source = folder.CreateSubdirectory("source");
            var dest = folder.CreateSubdirectory("dest");
            var file = Path.Combine(source.FullName, "original.txt");
            File.WriteAllText(file, "original");
            File.WriteAllText(Path.Combine(dest.FullName, "original.txt"), "occupied");
            var loop = Guid.NewGuid();
            var graph = new GraphData([
                new("goto", 0, 0, new() { ["value"] = "source" }),
                new("for-each-in", 0, 0, new(), LoopId: loop), new("for-each-metadata", 0, 0, new(), LoopId: loop),
                new("copy", 0, 0, new() { ["value"] = "dest" }), new("for-each-out", 0, 0, new(), LoopId: loop),
                new("throw-message", 0, 0, new() { ["severity"] = "1", ["message"] = "inspect failures" }), new("on-failure", 0, 0, new())
            ], [new(0, 1, "files", "items"), new(1, 3, "item", "files"), new(3, 4, "files", "result"),
                new(4, 5, "failures", "input"), new(5, 6, "result", "failures")]);
            var run = WorkflowRunner.Run(graph, folder.FullName, folder.FullName);
            Assert.Equal(PortType.IterationFailures, GraphPorts.ResolveInferredTypes(graph)[5]);
            Assert.Same(run[4].Ports["failures"].IterationFailures, run[5].IterationFailures);
            Assert.Equal(file, Assert.Single(run[6].Files));
            Assert.Null(run[6].Notice);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(".txt", true)]
    [InlineData(".jpg", false)]
    public void BranchRoutesCountComparisonAndDoesNotEvaluateTheOtherArm(string extension, bool hasFiles)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var source = folder.CreateSubdirectory("source");
            var file = Path.Combine(source.FullName, "notes.txt");
            File.WriteAllText(file, "notes");
            var graph = new GraphData([
                new("read-property", 0, 0, new() { ["value"] = "not-a-property", ["attribute"] = "Name", ["type"] = "String" }),
                new("copy", 0, 0, new() { ["value"] = "dest" }),
                new("remove", 0, 0, new()),
                new("run-queue", 0, 0, new() { ["value"] = "-5" }),
                new("branch", 0, 0, new() { ["condition"] = "false" }),
                new("count-files", 0, 0, new()),
                new("compare", 0, 0, new() { ["value"] = "0", ["right"] = "0", ["condition"] = "InputA > 0" }),
                new("goto", 0, 0, new() { ["value"] = "source" }),
                new("filter-by-extension", 0, 0, new() { ["value"] = extension }),
                new("file-set-operations", 0, 0, new() { ["operation"] = "2" }),
                new("count-files", 0, 0, new()),
                new("goto", 0, 0, new() { ["value"] = "missing" }),
                new("run-queue", 0, 0, new() { ["value"] = "-10" })
            ], [new(11, 12, "files", "files"), new(12, 0, "files", "files"), new(0, 1, "attribute", "value"), new(3, 2, "files", "files"),
                new(4, 3, "false", "files"), new(4, 9, "true", "files"), new(4, 9, "false", "files-b"),
                new(7, 8, "files", "files"), new(8, 5, "files", "files"), new(5, 6, "value", "value"),
                new(6, 4, "value", "condition"), new(7, 4, "files", "files"), new(9, 10, "files", "files"),
                new(4, 1, "true", "files")]);

            var preview = WorkflowRunner.Preview(graph, source.FullName, folder.FullName);
            Assert.True(File.Exists(file));
            Assert.False(Directory.Exists(Path.Combine(folder.FullName, "dest")));
            Assert.Equal("1", preview[10].Scalar); // The queued Remove is not a supplier of the count.
            Assert.Equal(hasFiles, preview[2].IsInactive);
            Assert.Equal(hasFiles, preview[3].IsInactive);
            Assert.Equal(!hasFiles, preview[1].IsInactive);
            if (!hasFiles)
            {
                Assert.False(preview.ContainsKey(0));
                Assert.False(preview.ContainsKey(11));
                Assert.False(preview.ContainsKey(12));
                Assert.Null(preview[1].Error);
            }
            else
                Assert.NotNull(preview[1].Error);
            // Only run when Remove is inactive; the invalid Copy cannot touch disk either.
            if (hasFiles)
            {
                var run = WorkflowRunner.Run(graph, source.FullName, folder.FullName);
                Assert.Null(run[2].Effect);
                Assert.True(File.Exists(file));
            }
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void BranchDoesNotConfuseAnActiveEmptySelectionWithAnInactiveOutput()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var graph = new GraphData([
                new("goto", 0, 0, new() { ["value"] = folder.FullName }),
                new("branch", 0, 0, new() { ["condition"] = "false" }),
                new("count-files", 0, 0, new()), new("count-files", 0, 0, new())
            ], [new(0, 1, "files", "files"), new(1, 2, "true", "files"), new(1, 3, "false", "files")]);
            var preview = WorkflowRunner.Preview(graph, folder.FullName, folder.FullName);
            Assert.True(preview[2].IsInactive);
            Assert.Null(preview[2].Scalar);
            Assert.False(preview[3].IsInactive);
            Assert.Equal("0", preview[3].Scalar);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void EmptySelectionDoesNotReloadTheDefaultFolder()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(folder.FullName, "notes.txt");
            File.WriteAllText(file, "notes");
            var workflow = new FileWorkflow(folder.FullName);
            Assert.Equal(new[] { file }, workflow.Files);

            workflow.FilterByExtension(".png");
            workflow.SelectRange(0, 10);
            Assert.Empty(workflow.Files);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void SortReturnsMissingAndEmptyFilesWithoutFormattingThem()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var notes = Path.Combine(folder.FullName, "notes.txt");
            var empty = Path.Combine(folder.FullName, "empty.png");
            File.WriteAllText(notes, "notes");
            File.WriteAllBytes(empty, []);
            var workflow = new FileWorkflow(folder.FullName);

            var result = workflow.Sort("System.Image.HorizontalSize", descending: true);

            Assert.Equal(new[] { notes }, result.MissingPaths);
            Assert.Equal(new[] { empty }, result.EmptyPaths);
            Assert.Equal(new[] { empty, notes }, workflow.Files);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void ListFolder_ReadsOnlyTopLevelFilesInStableOrder()
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-test-");
        try
        {
            var photo = Path.Combine(folder.FullName, "image.JPG");
            var notes = Path.Combine(folder.FullName, "notes.txt");
            File.WriteAllText(notes, "notes");
            File.WriteAllText(photo, "sample");
            var child = folder.CreateSubdirectory("nested.jpg");
            File.WriteAllText(Path.Combine(child.FullName, "another.jpg"), "sample");

            Assert.Equal(new[] { photo, notes }, FileNodes.ListFolder(folder.FullName));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void FilterExtension_MatchesWithoutCaseSensitivity()
    {
        string[] input = ["image.JPG", "image.png", "notes.txt", "backup.jpg.zip"];

        Assert.Equal(new[] { "image.JPG" }, FileNodes.FilterExtension(input, ".jpg"));
    }

    [Theory]
    [InlineData(0, 2, new[] { 40, 10, 30 })]
    [InlineData(1, 2, new[] { 10, 30 })]
    [InlineData(2, 2, new[] { 30 })]
    public void SelectRange_IncludesBothEndpointsAndKeepsInputOrder(int start, int end, int[] expected)
    {
        int[] input = [40, 10, 30, 20];

        Assert.Equal(expected, ListNodes.SelectRange(input, start, end));
    }

    [Fact]
    public void SelectRangeUsesAnInclusivePositiveIntervalFromTheStartIndex()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            for (var i = 0; i <= 10; i++)
                File.WriteAllText(Path.Combine(folder.FullName, $"file-{i:00}.txt"), "data");
            var graph = new GraphData([
                new("goto", 0, 0, new() { ["value"] = folder.FullName }),
                new("select-range", 0, 0, new() { ["value"] = "0", ["end"] = "10", ["interval"] = "2" }),
                new("select-range", 0, 0, new() { ["value"] = "1", ["end"] = "10", ["interval"] = "3" }),
                new("select-range", 0, 0, new() { ["value"] = "2", ["end"] = "10", ["interval"] = "2147483647" })
            ], [new(0, 1, "files", "files"), new(0, 2, "files", "files"), new(0, 3, "files", "files")]);
            var output = WorkflowRunner.Preview(graph, folder.FullName, folder.FullName);
            Assert.Equal(new[] { "file-00.txt", "file-02.txt", "file-04.txt", "file-06.txt", "file-08.txt", "file-10.txt" }, output[1].Files.Select(Path.GetFileName));
            Assert.Equal(new[] { "file-01.txt", "file-04.txt", "file-07.txt", "file-10.txt" }, output[2].Files.Select(Path.GetFileName));
            Assert.Equal("file-02.txt", Path.GetFileName(Assert.Single(output[3].Files)));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("0", false)]
    [InlineData("-2", false)]
    [InlineData("1.5", true)]
    public void SelectRangeRejectsInvalidIntervals(string interval, bool connected)
    {
        var folder = Path.GetTempPath();
        var graph = new GraphData([
            new("variable", 0, 0, new() { ["value"] = interval }, PortType.Number),
            new("select-range", 0, 0, new() { ["value"] = "0", ["end"] = "2", ["interval"] = connected ? "1" : interval })
        ], connected ? [new(0, 1, "value", "interval")] : []);
        Assert.Contains("positive whole number", WorkflowRunner.Preview(graph, folder, folder)[1].Error);
    }

    [Fact]
    public void SelectRangeRejectsAFractionalNumberWireWithoutTruncating()
    {
        var folder = Path.GetTempPath();
        var graph = new GraphData([
            new("variable", 0, 0, new() { ["value"] = "1.5" }, PortType.Number),
            new("select-range", 0, 0, new() { ["value"] = "0", ["end"] = "2" })
        ], [new(0, 1, "value", "value")]);
        Assert.Contains("zero-based indices", WorkflowRunner.Preview(graph, folder, folder)[1].Error);
    }
}
