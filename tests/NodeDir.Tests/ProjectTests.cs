using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using NodeDir.Core;
using Xunit;

namespace NodeDir.Tests;

public sealed class ProjectTests
{
    [Fact]
    public void ProjectSavePreservesCurrentAliasOnlyForTheSameProject()
    {
        using var fixture = new ProjectDirectory();
        var root = fixture.Folder.FullName;
        var source = Path.Combine(root, "original.ndir");
        var target = Path.Combine(root, "target.ndir");
        GraphData graph = new([new("variable", 0, 0, new() { ["value"] = "abc" })], []);
        ProjectFile.Save(source, graph, new(), root);
        ProjectFile.Save(target, graph, new(), root);
        var opened = ProjectFile.Load(source);
        ProjectFile.SetAlias(source, "original", expectedAlias: null);
        ProjectFile.SetAlias(target, "other", expectedAlias: null);
        ProjectFile.Save(source, opened.Graph, opened.Options, root);
        Assert.Equal("original", ProjectFile.LoadWithAlias(source).Alias);
        ProjectFile.Save(target, opened.Graph, opened.Options, root, preserveAlias: false);
        Assert.Null(ProjectFile.LoadWithAlias(target).Alias);
        ProjectFile.SetAlias(source, null, expectedAlias: "original");
        ProjectFile.Save(source, opened.Graph, opened.Options, root);
        Assert.Null(ProjectFile.LoadWithAlias(source).Alias);
    }

    [Fact]
    public void BuildStringRoundTripsSparseInputIdsWithoutRetargetingWires()
    {
        using var fixture = new ProjectDirectory();
        var root = fixture.Folder.FullName;
        var graph = new GraphData([
            new("variable", 0, 0, new() { ["value"] = "4" }, PortType.Number),
            new("build-string", 0, 0, new() { ["value"] = "{InputA}:$({InputC} + 1)",
                ["input-c-type"] = "Number", ["input-c"] = "8", ["input-a-type"] = "String", ["input-a"] = "literal" })],
            [new(0, 1, "value", "input-c")]);
        var path = Path.Combine(root, "sparse.ndir");
        ProjectFile.Save(path, graph, new(), root);
        var loaded = ProjectFile.Load(path).Graph;
        Assert.Equal(new[] { "input-a", "input-c" }, GraphPorts.Inputs(loaded.Nodes[1]).Select(port => port.Id));
        Assert.Equal("8", loaded.Nodes[1].Parameters["input-c"]);
        Assert.Equal("input-c", Assert.Single(loaded.Links).Target);
        Assert.Equal("literal:5", WorkflowRunner.Run(loaded, root, root)[1].Scalar);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void DebugJournalRestoresEarlierRemovalAfterCreatedFolderIsExternallyDeleted(bool occupied, bool deleteParent)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new ProjectDirectory();
        var root = fixture.Folder.FullName;
        var original = Path.Combine(root, "original.txt");
        var output = Path.Combine(root, "out");
        var nested = Path.Combine(output, "nested");
        File.WriteAllText(original, "original bytes");
        var journal = new DebugFileJournal(1024 * 1024);
        var result = WorkflowRunner.Run(new([
            new("goto", 0, 0, new() { ["value"] = root }), new("remove", 0, 0, new()),
            new("create-folder", 0, 0, new() { ["value"] = nested })], [new(0, 1, "files", "files")]), root, root, journal: journal);
        Assert.Equal(1, result[1].Effect!.Succeeded);
        Assert.True(Directory.Exists(nested));
        if (occupied)
        {
            // Keep the first identity alive elsewhere so a reused file ID cannot hide the conflict.
            Directory.Move(nested, Path.Combine(root, "moved"));
            Directory.CreateDirectory(nested);
            Assert.Contains("folder identity changed", Assert.Throws<IOException>(journal.Revert).Message);
            Assert.True(Directory.Exists(nested));
            Assert.False(File.Exists(original));
        }
        Directory.Delete(deleteParent ? output : nested, recursive: true);
        journal.Revert();
        Assert.Equal("original bytes", File.ReadAllText(original));
        Assert.False(Directory.Exists(output));
        Assert.False(journal.HasChanges);
    }

    [Fact]
    public void DebugJournalRestoresEarlierRemovalAfterCopiedOutputTreeIsExternallyDeleted()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new ProjectDirectory();
        var root = fixture.Folder.FullName;
        var originals = fixture.Folder.CreateSubdirectory("originals").FullName;
        var sources = fixture.Folder.CreateSubdirectory("sources").FullName;
        var original = Path.Combine(originals, "original.txt");
        var source = Path.Combine(sources, "source.txt");
        var output = Path.Combine(root, "out");
        var nested = Path.Combine(output, "nested");
        File.WriteAllText(original, "original bytes");
        File.WriteAllText(source, "copy bytes");
        var journal = new DebugFileJournal(1024 * 1024);
        var result = WorkflowRunner.Run(new([
            new("goto", 0, 0, new() { ["value"] = originals }), new("remove", 0, 0, new()),
            new("goto", 0, 0, new() { ["value"] = sources }), new("copy", 0, 0, new() { ["value"] = nested })],
            [new(0, 1, "files", "files"), new(2, 3, "files", "files")]), root, root, journal: journal);
        Assert.Equal(1, result[1].Effect!.Succeeded);
        Assert.Equal(1, result[3].Effect!.Succeeded);
        Assert.False(File.Exists(original));
        Assert.Equal("copy bytes", File.ReadAllText(Path.Combine(nested, "source.txt")));

        Directory.Delete(output, recursive: true);
        journal.Revert();

        Assert.Equal("original bytes", File.ReadAllText(original));
        Assert.Equal("copy bytes", File.ReadAllText(source));
        Assert.False(Directory.Exists(output));
        Assert.False(journal.HasChanges);
    }

    [Fact]
    public void DebugCacheIsNotWorkflowInputInPreviewOrRun()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new ProjectDirectory();
        var root = fixture.Folder.FullName;
        var source = fixture.Folder.CreateSubdirectory("source").FullName;
        var original = Path.Combine(source, "original.txt");
        File.WriteAllText(original, "original");
        var journal = new DebugFileJournal(1024 * 1024);
        WorkflowRunner.Run(new([new("goto", 0, 0, new() { ["value"] = source }), new("remove", 0, 0, new())],
            [new(0, 1, "files", "files")]), root, root, journal: journal);
        var cache = Assert.Single(Directory.EnumerateDirectories(source));
        Assert.True(File.Exists(Path.Combine(cache, "original.undo")));
        var nearMatch = fixture.Folder.CreateSubdirectory(".nodedir-debug-" + new string('x', 32)).FullName;
        var userFile = Path.Combine(nearMatch, "visible.txt");
        var sameShapedFile = Path.Combine(root, Path.GetFileName(cache));
        File.WriteAllText(userFile, "visible");
        File.WriteAllText(sameShapedFile, "also visible");
        var graph = new GraphData([
            new("compare-folders", 0, 0, new() { ["folder-a"] = root, ["folder-b"] = root }),
            new("goto", 0, 0, new() { ["value"] = cache }),
            new("compare-folders", 0, 0, new() { ["folder-a"] = cache, ["folder-b"] = root })], []);
        foreach (var results in new[] { WorkflowRunner.Preview(graph, root, root), WorkflowRunner.Run(graph, root, root),
            WorkflowRunner.Run(graph, root, root, journal: journal) })
        {
            Assert.All(results.Values, result => Assert.Null(result.Error));
            Assert.Equal(new[] { sameShapedFile, userFile }.Order(), results[0].Ports["common-a"].Files.Order());
            Assert.Empty(results[1].Files);
            Assert.Empty(results[2].Files);
        }
        journal.Revert();
        Assert.Equal("original", File.ReadAllText(original));
        Assert.Equal("visible", File.ReadAllText(userFile));
    }

    [Theory]
    [InlineData("parent", "ACTUAL~1.TXT")]
    [InlineData("literal~parent", "file.txt")]
    [InlineData("literal~parent", "literal~file.txt")]
    public void DebugReplaceTextAcceptsLiteralTildes(string parentName, string fileName)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new ProjectDirectory();
        var root = fixture.Folder.FullName;
        var parent = fixture.Folder.CreateSubdirectory(parentName).FullName;
        var file = Path.Combine(parent, fileName);
        File.WriteAllText(file, "original");
        var journal = new DebugFileJournal(1024 * 1024);
        var result = WorkflowRunner.Run(new([new("goto", 0, 0, new() { ["value"] = parent }),
            new("set-attribute", 0, 0, new() { ["attribute"] = "Text", ["type"] = "String", ["value"] = "edited" }),
            new("replace-text", 0, 0, new())], [new(0, 1, "files", "files"), new(1, 2, "files", "files")]), root, root, journal: journal);
        Assert.Null(journal.Failure);
        Assert.Equal(1, result[2].Effect!.Succeeded);
        Assert.Equal("edited", File.ReadAllText(file));
        journal.Revert();
        Assert.Equal("original", File.ReadAllText(file));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DebugReplaceJournalRejectsActualShortNameAliases(bool aliasParent)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new ProjectDirectory();
        var root = fixture.Folder.FullName;
        var parent = fixture.Folder.CreateSubdirectory("Original Long Folder").FullName;
        var file = Path.Combine(parent, "Original Long Filename.txt");
        File.WriteAllText(file, "original");
        var shortPath = new StringBuilder(32768);
        var target = aliasParent ? parent : file;
        Assert.NotEqual(0u, GetShortPathName(target, shortPath, (uint)shortPath.Capacity));
        var shortName = Path.GetFileName(shortPath.ToString());
        if (shortName == Path.GetFileName(target)) return; // 8.3 generation may be disabled on the temp volume.
        var alias = aliasParent ? Path.Combine(root, shortName, Path.GetFileName(file)) : Path.Combine(parent, shortName);
        Assert.Equal("original", File.ReadAllText(alias));
        var journal = new DebugFileJournal(1024 * 1024);
        var error = Assert.Throws<IOException>(() => { using var guard = journal.VerifyParent(alias, allowLiteralTildes: true); });
        Assert.Contains("short-name alias", error.Message);
        Assert.Equal(error.Message, journal.Failure);
        Assert.False(journal.HasChanges);
        Assert.Equal("original", File.ReadAllText(file));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DebugWriterJournalGuardFailureSignalsRevert(bool hardLink)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new ProjectDirectory();
        var root = fixture.Folder.FullName;
        var source = fixture.Folder.CreateSubdirectory("source").FullName;
        var file = Path.Combine(source, "regular.txt");
        var output = Path.Combine(root, "out");
        File.WriteAllText(file, "original");
        using var blocked = hardLink ? null : new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (hardLink)
            Assert.True(CreateHardLink(Path.Combine(root, "linked.txt"), file, IntPtr.Zero), Marshal.GetLastWin32Error().ToString());
        var graph = new GraphData([new("goto", 0, 0, new() { ["value"] = source }),
            new("create-folder", 0, 0, new() { ["value"] = Path.Combine(root, "first-effect") }),
            hardLink ? new("copy", 0, 0, new() { ["value"] = output })
                : new("rename", 0, 0, new() { ["value"] = "^regular$", ["replacement"] = "renamed" })],
            [new(0, 2, "files", "files")]);
        var journal = new DebugFileJournal(1024 * 1024);
        var failed = WorkflowRunner.Run(graph, root, root, journal: journal);
        var diagnostic = Assert.Single(failed[2].Effect!.Diagnostics);
        if (hardLink) Assert.Contains("hard links", diagnostic.Reason);
        Assert.Equal(diagnostic.Reason, journal.Failure);
        Assert.True(journal.HasChanges);
        journal.Revert();
        Assert.False(Directory.Exists(Path.Combine(root, "first-effect")));
        Assert.False(Directory.Exists(output));
        Assert.False(File.Exists(Path.Combine(source, "renamed.txt")));
        if (hardLink)
        {
            Assert.Equal(1, WorkflowRunner.Run(graph, root, root)[2].Effect!.Succeeded);
            Assert.Equal("original", File.ReadAllText(Path.Combine(output, "regular.txt")));
            var collisionJournal = new DebugFileJournal(1024 * 1024);
            var collided = WorkflowRunner.Run(graph, root, root, journal: collisionJournal);
            Assert.True(Assert.Single(collided[2].Effect!.Diagnostics).Skipped);
            Assert.Null(collisionJournal.Failure);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateHardLinkW", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string link, string existing, IntPtr security);

    [Theory]
    [InlineData(8 * 1024 * 1024)]
    [InlineData(1)]
    public void DebugJournalRevertsRealWriterChainAndEnforcesCapBeforeMutation(long limit)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new ProjectDirectory();
        var root = fixture.Folder.FullName;
        var inbox = Directory.CreateDirectory(Path.Combine(root, "in")).FullName;
        var source = Path.Combine(inbox, "start.txt");
        var unrelated = Path.Combine(root, "untouched.txt");
        var output = Path.Combine(root, "out", "nested");
        byte[] original = [0xff, 0xfe, 0x41, 0x00];
        File.WriteAllBytes(source, original);
        File.WriteAllText(unrelated, "outside the flow");
        var graph = new GraphData([
            new("goto", 0, 0, new() { ["value"] = inbox }),
            new("filter-by-extension", 0, 0, new() { ["value"] = ".txt" }),
            new("create-folder", 0, 0, new() { ["value"] = output }),
            new("copy", 0, 0, new() { ["value"] = output }),
            new("remove", 0, 0, new()),
            new("rename", 0, 0, new() { ["value"] = "^start$", ["replacement"] = "renamed" }),
            new("set-attribute", 0, 0, new() { ["attribute"] = "Text", ["type"] = "String", ["value"] = "edited" }),
            new("replace-text", 0, 0, new())
        ], [new(0, 1, "files", "files"), new(1, 3, "files", "files"), new(2, 3, "value", "value"),
            new(3, 4, "copied-sources", "files"), new(4, 5, "related", "files"), new(5, 6, "files", "files"),
            new(6, 7, "files", "files")]);
        var journal = new DebugFileJournal(limit);
        var results = WorkflowRunner.Run(graph, root, root, journal: journal);
        if (limit > 1)
        {
            Assert.False(File.Exists(source), string.Join("; ", results.Select(pair => $"{pair.Key}: {pair.Value.Error} {string.Join(", ", pair.Value.Effect?.Diagnostics ?? [])}")));
            Assert.Equal("edited", File.ReadAllText(Path.Combine(output, "renamed.txt")));
        }
        else
        {
            Assert.Contains("Max Debug Cache", results[2].Error);
            Assert.Equal(original, File.ReadAllBytes(source));
            Assert.False(Directory.Exists(Path.Combine(root, "out")));
        }
        journal.Revert();
        Assert.Equal(original, File.ReadAllBytes(source));
        Assert.False(Directory.Exists(Path.Combine(root, "out")));
        Assert.Equal("outside the flow", File.ReadAllText(unrelated));
    }

    [Fact]
    public void DebugJournalKeepsExternalEditsAndCanRetryAfterCopiedFileIsMovedAway()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new ProjectDirectory();
        var root = fixture.Folder.FullName;
        var inbox = Directory.CreateDirectory(Path.Combine(root, "in")).FullName;
        var output = Path.Combine(root, "out");
        var source = Path.Combine(inbox, "source.txt");
        var copied = Path.Combine(output, "source.txt");
        File.WriteAllText(source, "original");
        var graph = new GraphData([new("goto", 0, 0, new() { ["value"] = inbox }),
            new("copy", 0, 0, new() { ["value"] = output })], [new(0, 1, "files", "files")]);
        var journal = new DebugFileJournal(1024 * 1024);
        WorkflowRunner.Run(graph, root, root, journal: journal);
        var written = File.GetLastWriteTimeUtc(copied);
        File.WriteAllText(copied, "external"); // Same length and last-write timestamp are not enough to claim ownership.
        File.SetLastWriteTimeUtc(copied, written);
        Assert.Contains("outside this Debug checkpoint", Assert.Throws<IOException>(journal.Revert).Message);
        Assert.Equal("external", File.ReadAllText(copied));
        Assert.True(journal.HasChanges);
        var preserved = Path.Combine(root, "preserved.txt");
        File.Move(copied, preserved);
        journal.Revert();
        Assert.False(Directory.Exists(output));
        Assert.Equal("original", File.ReadAllText(source));
        Assert.Equal("external", File.ReadAllText(preserved));
    }

    [Theory]
    [InlineData(1024 * 1024)]
    [InlineData(4096)]
    public void DebugJournalCountsAlternateStreamsAndRestoresOriginalTextMetadata(long limit)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new ProjectDirectory();
        var root = fixture.Folder.FullName;
        var source = Path.Combine(root, "source.txt");
        var stream = source + ":Zone.Identifier";
        byte[] original = [0xef, 0xbb, 0xbf, 0x41];
        byte[] alternate = new byte[8192];
        alternate[17] = 42;
        File.WriteAllBytes(source, original);
        File.WriteAllBytes(stream, alternate);
        File.SetLastWriteTimeUtc(source, new DateTime(2021, 03, 02, 01, 00, 00, DateTimeKind.Utc));
        var timestamp = File.GetLastWriteTimeUtc(source);
        var graph = new GraphData([new("goto", 0, 0, new() { ["value"] = root }),
            new("set-attribute", 0, 0, new() { ["attribute"] = "Text", ["type"] = "String", ["value"] = "replacement" }),
            new("replace-text", 0, 0, new())], [new(0, 1, "files", "files"), new(1, 2, "files", "files")]);
        var journal = new DebugFileJournal(limit);
        var results = WorkflowRunner.Run(graph, root, root, journal: journal);
        if (limit > 4096)
            Assert.Equal("replacement", File.ReadAllText(source));
        else
        {
            Assert.Contains("Max Debug Cache", Assert.Single(results[2].Effect!.Diagnostics).Reason);
            Assert.False(journal.HasChanges);
        }
        journal.Revert();
        Assert.Equal(original, File.ReadAllBytes(source));
        Assert.Equal(alternate, File.ReadAllBytes(stream));
        Assert.Equal(timestamp, File.GetLastWriteTimeUtc(source));
        Assert.Empty(Directory.EnumerateDirectories(root));
    }
    [Theory]
    [InlineData("String", "default")]
    [InlineData("Number", "1")]
    [InlineData("Boolean", "false")]
    public void LoadRejectsMissingPromotedValueEvenIfBoundaryMarksItOptional(string type, string defaultValue)
    {
        var folder = Directory.CreateTempSubdirectory("promoted-field-");
        try
        {
            var path = Path.Combine(folder.FullName, "promoted.ndir");
            File.WriteAllText(path, $$$"""
                {
                  "version": 4, "options": {}, "subnetExport": false, "graph": {
                    "nodes": [{"kind": "subnet", "name": "Example", "parameters": {}, "network": {
                      "nodes": [{"kind": "input", "parameters": {}, "port": {
                        "id": "setting", "label": "Setting", "type": "{{{type}}}", "parameter": {
                          "id": "setting", "label": "Setting", "type": "{{{type}}}", "defaultValue": "{{{defaultValue}}}", "optional": true
                        }
                      }}], "links": []
                    }}], "links": []
                  }
                }
                """);
            var error = Assert.Throws<InvalidDataException>(() => ProjectFile.Load(path));
            Assert.Contains("invalid nodes or subnet ports", error.Message);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("2.5")]
    [InlineData("2147483648")]
    public void RejectsInvalidLoopIterationCounts(string count)
    {
        var id = Guid.NewGuid();
        var graph = new GraphData([
            new("for-loop-in", 0, 0, new() { ["iterations"] = count }, LoopId: id),
            new("for-loop-metadata", 0, 0, new(), LoopId: id), new("for-loop-out", 0, 0, new(), LoopId: id)
        ], []);
        Assert.Contains("ITERATIONS", Assert.Throws<InvalidDataException>(graph.Validate).Message);
    }

    [Fact]
    public void RejectsOrphanLoopCardsAndCyclesThroughTheImplicitScope()
    {
        var id = Guid.NewGuid();
        var nodes = new SavedNode[] { new("for-loop-in", 0, 0, new(), LoopId: id),
            new("for-loop-metadata", 0, 0, new(), LoopId: id), new("for-loop-out", 0, 0, new(), LoopId: id),
            new("filter-by-extension", 0, 0, new() { ["value"] = "" }) };
        var incomplete = new GraphData([nodes[0], nodes[2]], []);
        var reentrant = new GraphData(nodes, [new(2, 3, "result", "files"), new(3, 0, "files", "value")]);
        Assert.Contains("linked In, Out and Metadata", Assert.Throws<InvalidDataException>(incomplete.Validate).Message);
        Assert.Contains("cannot use its own output", Assert.Throws<InvalidDataException>(reentrant.Validate).Message);
    }

    [Fact]
    public void RejectsOneLoopDrivingAnotherWithoutReturningThroughOut()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var graph = new GraphData([
            new("for-loop-in", 0, 0, new(), LoopId: first), new("for-loop-metadata", 0, 0, new(), LoopId: first),
            new("for-loop-out", 0, 0, new(), LoopId: first), new("for-loop-in", 0, 0, new(), LoopId: second),
            new("for-loop-metadata", 0, 0, new(), LoopId: second), new("for-loop-out", 0, 0, new(), LoopId: second)
        ], [new(0, 3, "item", "value")]);
        Assert.Contains("Nested or overlapping", Assert.Throws<InvalidDataException>(graph.Validate).Message);
        (graph with { Links = [new(2, 3, "result", "value")] }).Validate();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CountedStringLoopRetainsFolderOperandsWhenSavingAs(bool wired)
    {
        using var fixture = new ProjectDirectory();
        var folder = fixture.Folder.FullName;
        var moved = Directory.CreateDirectory(Path.Combine(folder, "moved")).FullName;
        var id = Guid.NewGuid();
        var graph = new GraphData([
            new("variable", 0, 0, new() { ["value"] = "created" }),
            new("for-loop-in", 0, 0, new() { ["value"] = wired ? "ignored literal" : "created" }, LoopId: id),
            new("for-loop-metadata", 0, 0, new(), LoopId: id),
            new("for-loop-out", 0, 0, new(), LoopId: id),
            new("create-folder", 0, 0, new() { ["value"] = "" })
        ], [.. wired ? new[] { new SavedLink(0, 1, "value", "value") } : [], new(1, 3, "item", "result"), new(3, 4, "result", "value")]);
        var path = Path.Combine(moved, "loop.ndir");
        ProjectFile.Save(path, graph, new(), folder);
        var loaded = ProjectFile.Load(path).Graph;
        Assert.Equal(wired ? "ignored literal" : Path.Combine(folder, "created"), loaded.Nodes[1].Parameters["value"]);
        Assert.Equal(Path.Combine(folder, "created"), WorkflowRunner.Preview(loaded, folder, moved)[4].Scalar);
        Assert.False(Directory.Exists(Path.Combine(folder, "created")));
    }

    [Fact]
    public void ValueNodesRoundTripTheirCanonicalIdsAndTypedConnections()
    {
        using var fixture = new ProjectDirectory();
        var folder = fixture.Folder.FullName;
        var path = Path.Combine(folder, "value-nodes.ndir");
        var graph = new GraphData([
            new("variable", 0, 0, new() { ["value"] = "2" }, PortType.Number),
            new("format-string", 0, 0, new() { ["value"] = "shot12_take003", ["operation"] = "0" }),
            new("is-string", 0, 0, new() { ["value"] = "" }),
            new("is-number", 0, 0, new() { ["value"] = "" }),
            new("is-bool", 0, 0, new() { ["value"] = "" })
        ], [new(0, 1, "value", "operation"), new(1, 2, "value", "value"), new(0, 3, "value", "value"), new(3, 4, "value", "value")]);
        ProjectFile.Save(path, graph, new(), folder);
        var (loaded, _, _) = ProjectFile.Load(path);
        Assert.Equal(graph.Nodes.Select(node => node.Kind), loaded.Nodes.Select(node => node.Kind));
        Assert.Equal("Format String", NodeRegistry.Get("format-string").Name);
        Assert.False(NodeRegistry.Contains("format"));
        Assert.Equal(graph.Links, loaded.Links);
        Assert.Equal("0", loaded.Nodes[1].Parameters["operation"]);
        Assert.DoesNotContain("acceptsAnyValueType", File.ReadAllText(path));
        var result = WorkflowRunner.Preview(loaded, folder, folder);
        Assert.Equal("12 003", result[1].Scalar);
        Assert.All(new[] { 2, 3, 4 }, i => Assert.Equal("true", result[i].Scalar));
        loaded.Nodes[1].Parameters["operation"] = "5";
        Assert.Throws<InvalidDataException>(loaded.Validate);
    }

    [Theory]
    [InlineData(PortType.String, "hello")]
    [InlineData(PortType.Number, "42")]
    [InlineData(PortType.Boolean, "true")]
    public void NullChainRestoresConcreteScalarWires(PortType type, string value)
    {
        using var fixture = new ProjectDirectory();
        var folder = fixture.Folder.FullName;
        var path = Path.Combine(folder, "null.ndir");
        var graph = new GraphData([new("variable", 0, 0, new() { ["value"] = value }) { VariableType = type },
            new("null", 0, 0, new()), new("null", 0, 0, new())],
            [new(1, 2, "result", "input"), new(0, 1, "value", "input")]);
        ProjectFile.Save(path, graph, new(), folder);
        var (loaded, _, _) = ProjectFile.Load(path);
        Assert.Equal(type, GraphPorts.ResolveInferredTypes(loaded)[2]);
        Assert.Equal(value, WorkflowRunner.Run(loaded, folder, folder)[2].Scalar);
    }

    [Fact]
    public void NullPreservesInactiveAndDeferredSignalsWithoutReplayingEffects()
    {
        using var fixture = new ProjectDirectory();
        var folder = fixture.Folder.FullName;
        var source = Directory.CreateDirectory(Path.Combine(folder, "source")).FullName;
        File.WriteAllText(Path.Combine(source, "current.txt"), "old");
        var graph = new GraphData([new("goto", 0, 0, new() { ["value"] = source }),
            new("branch", 0, 0, new() { ["condition"] = "false" }), new("null", 0, 0, new()),
            new("copy", 0, 0, new() { ["value"] = "out" }), new("read-text", 0, 0, new()), new("null", 0, 0, new())],
            [new(0, 1, "files", "files"), new(1, 2, "true", "input"), new(1, 3, "false", "files"),
                new(3, 4, "files", "files"), new(4, 5, "files", "input")]);
        var result = WorkflowRunner.Preview(graph, folder, folder);
        Assert.True(result[2].IsInactive);
        Assert.True(result[5].PreviewDeferred);
        Assert.Null(result[5].Effect);
        Assert.False(Directory.Exists(Path.Combine(folder, "out")));
    }

    [Fact]
    public void LoadRejectsNullLinkWithThrowMessageNode()
    {
        using var fixture = new ProjectDirectory();
        var path = Path.Combine(fixture.Folder.FullName, "null-link.ndir");
        File.WriteAllText(path, """
            {
              "version": 4, "options": {}, "subnetExport": false, "graph": {
                "nodes": [{"kind": "throw-message", "parameters": {"severity": "0", "message": ""}}],
                "links": [null]
              }
            }
            """);
        var error = Assert.Throws<InvalidDataException>(() => ProjectFile.Load(path));
        Assert.Equal("The project contains an invalid connection.", error.Message);
    }

    [Fact]
    public void LoadRejectsPolymorphicSubnetParameters()
    {
        using var fixture = new ProjectDirectory();
        var path = Path.Combine(fixture.Folder.FullName, "polymorphic.ndir");
        File.WriteAllText(path, """
            {
              "version": 4, "options": {}, "subnetExport": false, "graph": {
                "nodes": [{"kind": "subnet", "name": "Example", "parameters": {"setting": "text"}, "network": {
                  "nodes": [{"kind": "input", "parameters": {}, "port": {
                    "id": "setting", "label": "Setting", "type": "String", "parameter": {
                      "id": "setting", "label": "Setting", "type": "String", "defaultValue": "text", "acceptsAnyValueType": true
                    }
                  }}], "links": []
                }}], "links": []
              }
            }
            """);
        Assert.Throws<InvalidDataException>(() => ProjectFile.Load(path));
    }

    [Fact]
    public void SaveAsRebasesAPathAlsoConnectedToATypeCheck()
    {
        using var fixture = new ProjectDirectory();
        var folder = fixture.Folder;
        var input = folder.CreateSubdirectory("input");
        var projects = folder.CreateSubdirectory("projects");
        var path = Path.Combine(projects.FullName, "type-check.ndir");
        var graph = new GraphData([
            new("variable", 0, 0, new() { ["value"] = "input" }),
            new("goto", 0, 0, new() { ["value"] = "." }),
            new("is-string", 0, 0, new() { ["value"] = "" })
        ], [new(0, 1, "value", "value"), new(0, 2, "value", "value")]);
        ProjectFile.Save(path, graph, new(), folder.FullName);
        var (loaded, _, _) = ProjectFile.Load(path);
        Assert.Equal(input.FullName, loaded.Nodes[0].Parameters["value"]);
        Assert.Equal("true", WorkflowRunner.Preview(loaded, projects.FullName, projects.FullName)[2].Scalar);
    }

    [Fact]
    public void SavePinsTheTypeOfAConnectedAutomaticPropertyOutput()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var graph = new GraphData([
                new("read-property", 0, 0, new() { ["value"] = "System.Size", ["attribute"] = "Size", ["type"] = "Auto" }),
                new("add", 0, 0, new() { ["value"] = "0", ["right"] = "1" })
            ], [new(0, 1, "attribute", "value")]);
            var path = Path.Combine(folder.FullName, "typed.ndir");
            ProjectFile.Save(path, graph, new(), folder.FullName);
            var (loaded, _, _) = ProjectFile.Load(path);
            Assert.Equal("Number", loaded.Nodes[0].Parameters["type"]);
            Assert.Equal("Auto", graph.Nodes[0].Parameters["type"]);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void SaveAsCannotSilentlyChangeTheBaseOfAComputedFolder()
    {
        using var fixture = new ProjectDirectory();
        var folder = fixture.Folder;
        var actual = folder.CreateSubdirectory("actual");
        var other = folder.CreateSubdirectory("projects");
        var graph = new GraphData([new("concat", 0, 0, new() { ["value"] = "act", ["right"] = "ual" }),
            new("goto", 0, 0, new() { ["value"] = Path.Combine(folder.FullName, "default") })], [new(0, 1, "value", "value")]);
        var path = Path.Combine(other.FullName, "flow.ndir");
        Assert.Throws<InvalidDataException>(() => ProjectFile.Save(path, graph, new(), folder.FullName));
        Assert.False(File.Exists(path));
        Assert.True(actual.Exists);
    }

    [Theory]
    [InlineData("workspace-{##}", "workspace-00", false)]
    [InlineData("workspace-{{##}}", "workspace-{##}", true)]
    [InlineData("workspace-{DestinationFolder}", "workspace-other", false)]
    [InlineData("workspace-$(2+3)", "workspace-5", false)]
    [InlineData("workspace-$$(2+3)", "workspace-$(2+3)", true)]
    public void SaveAsKeepsLiteralWorkspaceNamesInNumberedCopies(string workspace, string decoy, bool nestedProject)
    {
        using var fixture = new ProjectDirectory();
        var source = fixture.Folder.CreateSubdirectory(workspace);
        var other = fixture.Folder.CreateSubdirectory(decoy);
        var target = (nestedProject ? source : fixture.Folder).CreateSubdirectory("projects-{#}");
        foreach (var folder in new[] { source, other })
            File.WriteAllText(Path.Combine(folder.CreateSubdirectory("in").FullName, "a.txt"), folder.Name);
        var graph = new GraphData([
            new("goto", 0, 0, new() { ["value"] = "in" }),
            new("copy", 0, 0, new() { ["value"] = "out-{#}" })
        ], [new(0, 1, "files", "files")]);
        var expected = Path.Combine(source.FullName, "out-0", "a.txt");
        var wrong = Path.Combine(other.FullName, "out-0");
        Assert.Equal(expected, Assert.Single(WorkflowRunner.Preview(graph, source.FullName, source.FullName)[1].Files));

        var file = Path.Combine(target.FullName, "probe.ndir");
        var working = ProjectFile.Save(file, graph, new(), source.FullName);
        var loaded = ProjectFile.Load(file);
        if (nestedProject)
            Assert.Contains("../out-{#}", File.ReadAllText(file));
        Assert.Equal(expected, Assert.Single(WorkflowRunner.Preview(working, loaded.Folder, loaded.Folder)[1].Files));
        Assert.Equal(expected, Assert.Single(WorkflowRunner.Preview(loaded.Graph, loaded.Folder, loaded.Folder)[1].Files));
        Assert.False(File.Exists(expected));
        Assert.False(Directory.Exists(wrong));

        var serialized = File.ReadAllBytes(file);
        ProjectFile.Save(file, loaded.Graph, loaded.Options, loaded.Folder);
        Assert.Equal(serialized, File.ReadAllBytes(file));
        loaded = ProjectFile.Load(file);
        var result = WorkflowRunner.Run(loaded.Graph, loaded.Folder, loaded.Folder)[1];
        Assert.Equal(expected, Assert.Single(result.Files));
        Assert.Equal(workspace, File.ReadAllText(expected));
        Assert.False(Directory.Exists(wrong));
    }

    [Fact]
    public void BuildPathKeepsItsBaseSpellingWhenTheRelativeSuffixReferencesIt()
    {
        using var fixture = new ProjectDirectory();
        var root = fixture.Folder.FullName;
        var project = fixture.Folder.CreateSubdirectory("project").FullName;
        var expected = Path.Combine(project, "reports", "reports");
        var path = Path.Combine(project, "flow.ndir");
        var graph = new GraphData([
            new("build-path", 0, 0, new() { ["base"] = "reports", ["relative"] = "{BaseFolder}" }),
            new("create-folder", 0, 0, new() { ["value"] = "unused" })
        ], [new(0, 1, "value", "value")]);

        CheckPreview(graph);
        CheckPreview(ProjectFile.Save(path, graph, new(), project));
        var (loaded, options, folder) = ProjectFile.Load(path);
        CheckPreview(loaded);
        Assert.Equal("reports", loaded.Nodes[0].Parameters["base"]);

        var savedBytes = File.ReadAllBytes(path);
        var otherPath = Path.Combine(root, "other.ndir");
        File.WriteAllText(otherPath, "keep this destination");
        Assert.Throws<InvalidDataException>(() => ProjectFile.Save(otherPath, loaded, options, folder));
        Assert.Equal("keep this destination", File.ReadAllText(otherPath));
        ProjectFile.Save(path, loaded, options, folder);
        Assert.Equal(savedBytes, File.ReadAllBytes(path));

        var result = WorkflowRunner.Run(loaded, root, folder);
        Assert.Null(result[1].Error);
        Assert.Equal(expected, result[1].Scalar);
        Assert.True(Directory.Exists(expected));
        Assert.False(Directory.Exists(Path.Combine(root, "reports")));

        void CheckPreview(GraphData candidate)
        {
            var preview = WorkflowRunner.Preview(candidate, root, project);
            Assert.Null(preview[0].Error);
            Assert.Equal(expected, preview[0].Scalar);
            Assert.Equal(expected, preview[1].Scalar);
            Assert.False(Directory.Exists(expected));
        }
    }

    [Fact]
    public void SaveAsRebasesBuildPathBaseButNotTheRelativeSuffix()
    {
        using var fixture = new ProjectDirectory();
        var root = fixture.Folder.FullName;
        var projectPath = Path.Combine(fixture.Folder.CreateSubdirectory("projects").FullName, "flow.ndir");
        var expected = Path.Combine(root, "destination", "package");
        var graph = new GraphData([new("variable", 0, 0, new() { ["value"] = "destination" }),
            new("build-path", 0, 0, new() { ["base"] = "unused", ["relative"] = "incoming/../package" }),
            new("create-folder", 0, 0, new() { ["value"] = "unused" })],
            [new(0, 1, "value", "base"), new(1, 2, "value", "value")]);
        ProjectFile.Save(projectPath, graph, new(), root);
        Assert.Contains("../destination", File.ReadAllText(projectPath));
        var (loaded, _, projectFolder) = ProjectFile.Load(projectPath);
        Assert.Equal("incoming/../package", loaded.Nodes[1].Parameters["relative"]);
        var plan = WorkflowRunner.Preview(loaded, projectFolder, projectFolder);
        Assert.Equal(expected, plan[1].Scalar);
        Assert.Equal(expected, plan[2].Scalar);
        Assert.False(Directory.Exists(expected));
    }

    [Fact]
    public void SaveAsRebasesPromotedCreateFolderInputWithoutRebasingItsAbsoluteOutput()
    {
        using var fixture = new ProjectDirectory();
        var root = fixture.Folder.FullName;
        var projectPath = Path.Combine(fixture.Folder.CreateSubdirectory("projects").FullName, "flow.ndir");
        var expected = Path.Combine(root, "out", "nested");
        var create = new SavedNode("create-folder", 0, 0, new() { ["value"] = "unused" });
        var field = Assert.Single(GraphPorts.Describe(create).Parameters);
        Assert.True(field.IsFolder);
        Assert.True(field.Connectable);
        var subnet = new SavedNode("subnet", 0, 0, new() { ["folder"] = "out/nested" }, Name: "Make output", Network: new([
            new("input", 0, 0, new(), Port: new("folder", "Folder", PortType.String, Parameter: field with { Id = "folder" })),
            create, new("output", 0, 0, new(), Port: new("path", "Path", PortType.String))
        ], [new(0, 1, "port", "value"), new(1, 2, "value", "port")]));
        var graph = new GraphData([subnet, new("goto", 0, 0, new() { ["value"] = "unused" })], [new(0, 1, "path", "value")]);
        ProjectFile.Save(projectPath, graph, new(), root);
        Assert.Contains("../out/nested", File.ReadAllText(projectPath));
        var (loaded, _, projectFolder) = ProjectFile.Load(projectPath);
        Assert.Equal(expected, loaded.Nodes[0].Parameters["folder"]);
        var preview = WorkflowRunner.Preview(loaded, projectFolder, projectFolder);
        Assert.Equal(expected, preview[0].Ports["path"].Scalar);
        Assert.Null(preview[1].Error);
        Assert.False(Directory.Exists(expected));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CreateFolderProjectPathsDoNotExpandShortNamesBehindAJunction(bool saveAs)
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var fixture = new ProjectDirectory();
        var root = fixture.Folder.FullName;
        var target = fixture.Folder.CreateSubdirectory("target");
        var longDirectory = target.CreateSubdirectory("Long Directory Name");
        var shortPath = new StringBuilder(32768);
        Assert.NotEqual(0u, GetShortPathName(longDirectory.FullName, shortPath, (uint)shortPath.Capacity));
        var shortName = Path.GetFileName(shortPath.ToString());
        if (shortName == longDirectory.Name) // Short-name generation can be disabled on the temp volume.
            return;

        var alias = Path.Combine(root, "alias");
        using var mklink = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{alias}\" \"{target.FullName}\"")
            { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true })!;
        mklink.WaitForExit();
        Assert.True(mklink.ExitCode == 0, mklink.StandardError.ReadToEnd());
        try
        {
            var operand = $"alias/{shortName}/out";
            var expected = Path.Combine(alias, shortName, "out");
            var path = Path.Combine(root, "flow.ndir");
            GraphData loaded;
            if (saveAs)
            {
                var other = fixture.Folder.CreateSubdirectory("projects");
                path = Path.Combine(other.FullName, "flow.ndir");
                var graph = new GraphData([new("create-folder", 0, 0, new() { ["value"] = operand })], []);
                var working = ProjectFile.Save(path, graph, new(), root);
                Assert.Equal(expected, working.Nodes[0].Parameters["value"]);
                Assert.Contains($"../{operand}", File.ReadAllText(path));
                (loaded, _, _) = ProjectFile.Load(path);
            }
            else
            {
                File.WriteAllText(path, $$$"""
                    {"version": 4, "options": {}, "subnetExport": false, "graph": {"nodes": [
                      {"kind": "create-folder", "parameters": {"value": "{{{operand}}}"}}
                    ], "links": []}}
                    """);
                (loaded, _, _) = ProjectFile.Load(path);
            }

            Assert.Equal(expected, loaded.Nodes[0].Parameters["value"]);
            Assert.True(WorkflowRunner.Preview(loaded, root, root)[0].PreviewDeferred);
            Assert.Equal("Create Folder requires a verified local destination. Choose a local folder.",
                WorkflowRunner.Run(loaded, root, root)[0].Error);
            Assert.Empty(longDirectory.EnumerateFileSystemInfos());
        }
        finally { Directory.Delete(alias); }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetShortPathNameW", ExactSpelling = true)]
    private static extern uint GetShortPathName(string path, StringBuilder shortPath, uint capacity);

    private sealed class ProjectDirectory : IDisposable
    {
        public DirectoryInfo Folder { get; } = Directory.CreateTempSubdirectory();
        public void Dispose() => Folder.Delete(recursive: true);
    }
}
