using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using NodeDir.Core;
using Xunit;

namespace NodeDir.Tests;

public sealed class ProjectTests
{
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
                  "version": 4, "options": {}, "graph": {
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
            new("scan", 0, 0, new() { ["value"] = "" }) };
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
              "version": 4, "options": {}, "graph": {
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
              "version": 4, "options": {}, "graph": {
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
                    {"version": 3, "options": {}, "graph": {"nodes": [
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
