using NodeDir.Core;

namespace NodeDir.Tests;

public sealed class SubnetTests
{
    [Theory]
    [InlineData(false, "false")]
    [InlineData(true, "true")]
    public void HasFilesReturnsABooleanFromAnEditableSubnet(bool present, string expected)
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-has-files-");
        try
        {
            var input = folder.CreateSubdirectory("input");
            if (present)
                File.WriteAllText(Path.Combine(input.FullName, "sample.txt"), "sample");
            var template = SubnetTemplate.HasFiles();
            Assert.Equal(new[] { "input", "count-files", "compare", "output" }, template.Network!.Nodes.Select(n => n.Kind));
            Assert.Equal(PortType.Boolean, Assert.Single(GraphPorts.Outputs(template)).Type);
            var graph = new GraphData([new("goto", 0, 0, new() { ["value"] = "input" }), template,
                new("not", 0, 0, new() { ["value"] = "false" })],
                [new(0, 1, "files", "files"), new(1, 2, "has-files", "value")]);
            var path = Path.Combine(folder.FullName, "recipe.ndir");
            ProjectFile.Save(path, graph, new(), folder.FullName);
            var loaded = ProjectFile.Load(path);
            foreach (var result in new[] { WorkflowRunner.Preview(loaded.Graph, loaded.Folder, loaded.Folder),
                WorkflowRunner.Run(loaded.Graph, loaded.Folder, loaded.Folder) })
            {
                Assert.Equal(expected, result[1].Ports["has-files"].Scalar);
                Assert.Equal(present ? "false" : "true", result[2].Scalar);
            }
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    public void SavedLegacySplitOnlyDemandsTheSubnetExpressionSupplierWhenUsed(bool connectBoolean, bool shareExpression, bool nestedAndQueued)
    {
        var folder = Directory.CreateTempSubdirectory("ndir-split-subnet-");
        try
        {
            var input = folder.CreateSubdirectory("input");
            var file = Path.Combine(input.FullName, "sample.txt");
            File.WriteAllText(file, "sample");
            const string expression = "Tag == keep";
            var destination = Path.Combine(folder.FullName, expression);
            var subnet = new SavedNode("subnet", 0, 0, new(), Name: "Split files", Network: new([
                Boundary("input", "files", PortType.Files), Boundary("input", "expression", PortType.String),
                new("variable", 0, 0, new() { ["value"] = "true" }, VariableType: PortType.Boolean),
                new("split", 0, 0, new() { ["value"] = "Tag == other" }), Boundary("output", "matched", PortType.Files),
                .. (shareExpression ? new[] { Boundary("output", "text", PortType.String) } : [])
            ], [new(0, 3, "port", "files"), new(1, 3, "port", "value"), new(3, 4, "matched", "port"),
                .. (connectBoolean ? new SavedLink[] { new(2, 3, "value", "condition") } : []),
                .. (shareExpression ? new SavedLink[] { new(1, 5, "port", "port") } : [])]));
            if (nestedAndQueued)
                subnet = new("subnet", 0, 0, new(), Name: "Route files", Network: new([
                    Boundary("input", "files", PortType.Files), Boundary("input", "expression", PortType.String),
                    new("branch", 0, 0, new() { ["condition"] = "true" }), subnet, Boundary("output", "matched", PortType.Files)
                ], [new(0, 2, "port", "files"), new(2, 3, "true", "files"), new(1, 3, "port", "expression"), new(3, 4, "matched", "port")]));
            var graph = new GraphData([
                new("create-folder", 0, 0, new() { ["value"] = expression }),
                new("regex", 0, 0, new() { ["value"] = "", ["pattern"] = "Tag == keep$", ["group"] = "0" }),
                new("goto", 0, 0, new() { ["value"] = "input" }),
                new("set-attribute", 0, 0, new() { ["attribute"] = "Tag", ["value"] = "keep", ["type"] = "String" }),
                subnet, .. (nestedAndQueued ? new SavedNode[] { new("run-queue", 0, 0, new() { ["value"] = "-1" }) } : [])
            ], [new(0, 1, "value", "value"), new(1, 4, "value", "expression"), new(2, 3, "files", "files"),
                .. (nestedAndQueued ? new SavedLink[] { new(3, 5, "files", "files"), new(5, 4, "files", "files") }
                    : [new(3, 4, "files", "files")])]);
            var path = Path.Combine(folder.FullName, "recipe.ndir");
            var json = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)
            {
                Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
            };
            // Load the legacy wire from disk, as the editor no longer creates it.
            File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(new { Version = 4, Options = new ProjectOptions(), Graph = graph }, json));
            var loaded = ProjectFile.Load(path);
            var supplierNeeded = !connectBoolean || shareExpression;
            var preview = WorkflowRunner.Preview(loaded.Graph, loaded.Folder, loaded.Folder);
            Assert.Equal(supplierNeeded, preview.ContainsKey(0));
            if (supplierNeeded)
                Assert.Equal(1, preview[0].Effect?.Succeeded);
            Assert.Equal([file], preview[4].Ports["matched"].Files);
            Assert.False(Directory.Exists(destination));

            var run = WorkflowRunner.Run(loaded.Graph, loaded.Folder, loaded.Folder);
            Assert.Equal(supplierNeeded, run.ContainsKey(0));
            Assert.Equal(supplierNeeded, Directory.Exists(destination));
            Assert.Equal([file], run[4].Ports["matched"].Files);
            if (shareExpression)
                Assert.Equal(expression, run[4].Ports["text"].Scalar);
        }
        finally { folder.Delete(recursive: true); }

        static SavedNode Boundary(string kind, string id, PortType type) => new(kind, 0, 0, new(), Port: new(id, id, type));
    }

    [Fact]
    public void BranchInsideTwoSubnetsExportsAnInactivePortWithoutResolvingTheOtherInputOfItsConsumer()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(folder.FullName, "a.txt");
            File.WriteAllText(file, "content");
            var router = new SavedNode("subnet", 0, 0, new(), Name: "Router", Network: new([
                Boundary("input", "payload"), new("branch", 0, 0, new() { ["condition"] = "false" }),
                Boundary("output", "yes"), Boundary("output", "no")
            ], [new(0, 1, "port", "files"), new(1, 2, "true", "port"), new(1, 3, "false", "port")]));
            var wrapper = new SavedNode("subnet", 0, 0, new(), Name: "Wrapper", Network: new([
                Boundary("input", "payload"), router, Boundary("output", "yes"), Boundary("output", "no")
            ], [new(0, 1, "port", "payload"), new(1, 2, "yes", "port"), new(1, 3, "no", "port")]));
            var graph = new GraphData([
                new("goto", 0, 0, new() { ["value"] = "missing" }),
                new("read-property", 0, 0, new() { ["value"] = "System.FileName", ["attribute"] = "FileName" }),
                new("copy", 0, 0, new() { ["value"] = "never" }),
                new("goto", 0, 0, new() { ["value"] = "." }), wrapper,
                new("count-files", 0, 0, new())
            ], [new(0, 1, "files", "files"), new(1, 2, "attribute", "value"), new(3, 4, "files", "payload"),
                new(4, 2, "yes", "files"), new(4, 5, "no", "files")]);
            var run = WorkflowRunner.Run(graph, folder.FullName, folder.FullName);
            Assert.False(run.ContainsKey(0));
            Assert.False(run.ContainsKey(1));
            Assert.True(run[2].IsInactive);
            Assert.True(run[4].Ports["yes"].IsInactive);
            Assert.Equal([file], run[4].Ports["no"].Files);
            Assert.Equal("1", run[5].Scalar);
            Assert.False(Directory.Exists(Path.Combine(folder.FullName, "never")));
        }
        finally { folder.Delete(recursive: true); }

        static SavedNode Boundary(string kind, string id) => new(kind, 0, 0, new(), Port: new(id, id, PortType.Files));
    }

    [Fact]
    public void BranchPassesCopyProvenanceThroughNestedSubnetAndSkipsTheOtherSubnet()
    {
        var folder = Directory.CreateTempSubdirectory("ndir-branch-");
        try
        {
            var source = Path.Combine(folder.CreateSubdirectory("in").FullName, "source.txt");
            File.WriteAllText(source, "content");
            var destination = Path.Combine(folder.FullName, "out", "source.txt");
            var inner = new SavedNode("subnet", 0, 0, new(), Name: "Delete only after copy", Network: new([
                Boundary("input", "selection"), new("remove", 0, 0, new()), Boundary("output", "result")
            ], [new(0, 1, "port", "files"), new(1, 2, "related", "port")]));
            var outer = new SavedNode("subnet", 0, 0, new(), Name: "Wrapper", Network: new([
                Boundary("input", "selection"), inner, Boundary("output", "result")
            ], [new(0, 1, "port", "selection"), new(1, 2, "result", "port")]));
            var graph = new GraphData([
                outer with { Name = "Inactive" }, new("goto", 0, 0, new() { ["value"] = "in" }),
                new("copy", 0, 0, new() { ["value"] = "out" }), new("branch", 0, 0, new() { ["condition"] = "true" }),
                new("file-set-operations", 0, 0, new() { ["operation"] = "3" }), outer
            ], [new(1, 2, "files", "files"), new(2, 3, "copied-sources", "files"), new(3, 0, "false", "selection"),
                new(3, 4, "false", "files"), new(3, 4, "true", "files-b"), new(4, 5, "files", "selection")]);
            var preview = WorkflowRunner.Preview(graph, folder.FullName, folder.FullName);
            Assert.True(preview[0].IsInactive);
            Assert.Null(preview[0].Children);
            Assert.Equal([source], preview[5].PlannedRemovals);
            Assert.Equal([destination], preview[5].Files);
            Assert.True(File.Exists(source));
            Assert.False(File.Exists(destination));

            var run = WorkflowRunner.Run(graph, folder.FullName, folder.FullName);
            Assert.True(run[0].IsInactive);
            Assert.Equal([destination], run[5].Files);
            Assert.False(File.Exists(source));
            Assert.Equal("content", File.ReadAllText(destination));
        }
        finally { folder.Delete(recursive: true); }

        static SavedNode Boundary(string kind, string id) => new(kind, 0, 0, new(), Port: new(id, id, PortType.Files));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASubnetRunsOnlyDemandedExportsAndItsIndependentTerminals(bool demandRemoval)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var source = Path.Combine(folder.CreateSubdirectory("in").FullName, "a.txt");
            File.WriteAllText(source, "keep me");
            var destination = Path.Combine(folder.FullName, "out", "a.txt");
            var independent = Path.Combine(folder.FullName, "independent", "a.txt");
            var subnet = new SavedNode("subnet", 0, 0, new(), Name: "Separate exports", Network: new([
                Boundary("input", "source"), new("copy", 0, 0, new() { ["value"] = "out" }), Boundary("output", "copied"),
                new("remove", 0, 0, new()), Boundary("output", "removed"),
                new("copy", 0, 0, new() { ["value"] = "independent" })
            ], [new(0, 1, "port", "files"), new(1, 2, "files", "port"), new(0, 3, "port", "files"),
                new(3, 4, "related", "port"), new(0, 5, "port", "files")]));
            var graph = new GraphData([
                new("goto", 0, 0, new() { ["value"] = "in" }), subnet, new("count-files", 0, 0, new()),
                new("branch", 0, 0, new() { ["condition"] = "false" }),
                new("read-property", 0, 0, new() { ["value"] = "System.FileName", ["attribute"] = "Name" }),
                new("copy", 0, 0, new() { ["value"] = "never" }),
                .. (demandRemoval ? new SavedNode[] { new("count-files", 0, 0, new()) } : [])
            ], [new(0, 1, "files", "source"), new(1, 2, "copied", "files"), new(0, 3, "files", "files"),
                new(3, 4, "true", "files"), new(4, 5, "attribute", "value"), new(1, 5, "removed", "files"),
                .. (demandRemoval ? new SavedLink[] { new(1, 6, "removed", "files") } : [])]);

            var preview = WorkflowRunner.Preview(graph, folder.FullName, folder.FullName);
            Verify(preview);
            Assert.Equal(demandRemoval ? [source] : Array.Empty<string>(), preview[1].PlannedRemovals);
            Assert.Equal("keep me", File.ReadAllText(source));
            Assert.False(File.Exists(destination));
            Assert.False(File.Exists(independent));
            Verify(WorkflowRunner.Run(graph, folder.FullName, folder.FullName));
            if (demandRemoval)
                Assert.False(File.Exists(source));
            else
                Assert.Equal("keep me", File.ReadAllText(source));
            Assert.Equal("keep me", File.ReadAllText(destination));
            Assert.Equal("keep me", File.ReadAllText(independent));

            void Verify(IReadOnlyDictionary<int, NodeResult> results)
            {
                Assert.Equal("1", results[2].Scalar);
                Assert.True(results[5].IsInactive);
                Assert.Equal(demandRemoval, results[1].Children!.ContainsKey(3));
                Assert.Equal(demandRemoval, results[1].Ports.ContainsKey("removed"));
                if (demandRemoval)
                    Assert.Equal(1, results[1].Children![3].Effect!.Succeeded);
                Assert.Equal(1, results[1].Children![5].Effect!.Succeeded);
            }
        }
        finally { folder.Delete(recursive: true); }

        static SavedNode Boundary(string kind, string id) => new(kind, 0, 0, new(), Port: new(id, id, PortType.Files));
    }

    [Fact]
    public void ReplacingACopiedSourceOutsideTheGraphDoesNotAuthorizeDeletingItsReplacement()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var folder = Directory.CreateTempSubdirectory("ndir-replaced-source-");
        try
        {
            var source = Path.Combine(folder.FullName, "source.txt");
            File.WriteAllText(source, "original");
            var copy = NodeRegistry.Get("copy").Evaluate(new(folder.FullName, folder.FullName,
                new Dictionary<string, string> { ["value"] = "out" }, new([source]), null, default));
            File.Move(source, Path.Combine(folder.FullName, "old.txt"));
            File.WriteAllText(source, "replacement");
            var remove = NodeRegistry.Get("remove").Evaluate(new(folder.FullName, folder.FullName,
                new Dictionary<string, string>(), copy.Ports["copied-sources"], null, default));
            Assert.Empty(remove.Files);
            Assert.Equal("replacement", File.ReadAllText(source));
            Assert.Contains("changed", Assert.Single(remove.Effect!.Diagnostics).Reason);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void ChangedCopyDestinationCannotAuthorizeRemovalThroughAnotherBoundary()
    {
        var folder = Directory.CreateTempSubdirectory("ndir-stale-copy-");
        try
        {
            var original = Path.Combine(folder.CreateSubdirectory("in").FullName, "source.txt");
            File.WriteAllText(original, "keep me");
            var move = SubnetTemplate.Move();
            move.Parameters["destination"] = "out";
            var inner = move.Network!;
            // The first Rename mutates the destination; the second restores its old name.
            var rename = new SavedNode("rename", 0, 0, new() { ["value"] = "^.+$", ["replacement"] = "other" });
            var restore = rename with { Parameters = new() { ["value"] = "^.+$", ["replacement"] = "source" } };
            var firstAdded = inner.Nodes.Length;
            move = move with { Network = new([.. inner.Nodes, rename, restore, new("run-queue", 0, 0, new() { ["value"] = "0" })],
                [.. inner.Links, new(2, firstAdded, "files", "files"), new(firstAdded, firstAdded + 1, "files", "files"),
                    new(firstAdded + 1, firstAdded + 2, "files", "files")]) };
            var graph = new GraphData([new("goto", 0, 0, new() { ["value"] = "in" }), move], [new(0, 1, "files", "source")]);
            var preview = WorkflowRunner.Preview(graph, folder.FullName, folder.FullName)[1];
            Assert.Empty(preview.Files);
            Assert.False(Directory.Exists(Path.Combine(folder.FullName, "out")));
            var run = WorkflowRunner.Run(graph, folder.FullName, folder.FullName)[1];
            Assert.Empty(run.Files);
            Assert.Equal("keep me", File.ReadAllText(original));
            Assert.Contains("related copy", Assert.Single(run.Children![3].Effect!.Diagnostics).Reason);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("schedule")]
    [InlineData("cycle")]
    [InlineData("depth")]
    public void InvalidNestedGraphCannotRunAnIndependentCopy(string invalid)
    {
        var folder = Directory.CreateTempSubdirectory("ndir-subnet-invalid-");
        try
        {
            var input = folder.CreateSubdirectory("in");
            File.WriteAllText(Path.Combine(input.FullName, "source.txt"), "original");
            var queue = new SavedNode("run-queue", 0, 0, new() { ["value"] = "not an integer" });
            var bad = new SavedNode("subnet", 0, 0, new(), Name: "Invalid", Network: invalid == "cycle"
                ? new([queue, queue], [new(0, 1, "files", "files"), new(1, 0, "files", "files")])
                : new([queue, new("scan", 0, 0, new() { ["value"] = ".txt" })], [new(0, 1, "files", "files")]));
            if (invalid == "depth")
                for (var i = 0; i < GraphData.MaxSubnetDepth; i++)
                    bad = bad with { Network = new([bad], []) };
            var graph = new GraphData([new("goto", 0, 0, new() { ["value"] = "in" }),
                new("copy", 0, 0, new() { ["value"] = "out" }), bad], [new(0, 1, "files", "files")]);
            Assert.Throws<InvalidDataException>(() => WorkflowRunner.Run(graph, folder.FullName, folder.FullName));
            Assert.False(Directory.Exists(Path.Combine(folder.FullName, "out")));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void SaveAsTracksConnectedRelativePathsThroughNestedBoundaries()
    {
        var folder = Directory.CreateTempSubdirectory("ndir-subnet-paths-");
        try
        {
            var subfolder = folder.CreateSubdirectory("projects");
            var input = folder.CreateSubdirectory("input");
            var file = Path.Combine(input.FullName, "a.txt");
            File.WriteAllText(file, "original");
            var variable = new SavedNode("variable", 0, 0, new() { ["value"] = "out" });
            var move = SubnetTemplate.Move();
            var outer = new SavedNode("subnet", 0, 0, new(), Name: "Wrapper", Network: new([
                new("input", 0, 0, new(), Port: new("destination", "Path", PortType.String)),
                new("goto", 0, 0, new() { ["value"] = "input" }), move,
                new("output", 0, 0, new(), Port: new("files", "Files", PortType.Files))],
                [new(0, 2, "port", "destination"), new(1, 2, "files", "source"), new(2, 3, "moved", "port")]));
            var graph = new GraphData([variable, outer], [new(0, 1, "value", "destination")]);
            var path = Path.Combine(subfolder.FullName, "workflow.ndir");
            ProjectFile.Save(path, graph, new(), folder.FullName);
            var (saved, _, pathBase) = ProjectFile.Load(path);
            Assert.Equal(Path.Combine(folder.FullName, "out", "a.txt"),
                Assert.Single(WorkflowRunner.Preview(saved, folder.FullName, pathBase)[1].Files));
            Assert.True(File.Exists(file));
            Assert.False(Directory.Exists(Path.Combine(folder.FullName, "out")));

            var mixed = graph with { Nodes = [.. graph.Nodes, new("scan", 0, 0, new() { ["value"] = ".txt" })],
                Links = [.. graph.Links, new(0, 2, "value", "value")] };
            Assert.Throws<InvalidDataException>(() => ProjectFile.Save(path, mixed, new(), folder.FullName));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void MoveOnlyOutputsDestinationsWhoseOriginalWasRemoved()
    {
        var folder = Directory.CreateTempSubdirectory("ndir-move-");
        try
        {
            var source = folder.CreateSubdirectory("in");
            var destination = folder.CreateSubdirectory("out");
            var good = Path.Combine(source.FullName, "good.txt");
            var collision = Path.Combine(source.FullName, "collision.txt");
            var readOnly = Path.Combine(source.FullName, "readonly.txt");
            File.WriteAllText(good, "move me");
            File.WriteAllText(collision, "keep me");
            File.WriteAllText(readOnly, "cannot remove");
            File.SetAttributes(readOnly, FileAttributes.ReadOnly);
            File.WriteAllText(Path.Combine(destination.FullName, "collision.txt"), "do not overwrite");
            var move = SubnetTemplate.Move();
            move.Parameters["destination"] = "out";
            var graph = new GraphData([new("goto", 0, 0, new() { ["value"] = "in" }), move],
                [new(0, 1, "files", "source")]);
            var output = Path.Combine(destination.FullName, "good.txt");
            foreach (var preview in new[] { true, false })
            {
                var result = preview ? WorkflowRunner.Preview(graph, folder.FullName, folder.FullName)[1]
                    : WorkflowRunner.Run(graph, folder.FullName, folder.FullName)[1];
                Assert.Equal(output, Assert.Single(result.Files));
                Assert.Equal(preview, File.Exists(good));
                Assert.Equal(!preview, File.Exists(output));
                Assert.True(File.Exists(readOnly));
                Assert.Equal("keep me", File.ReadAllText(collision));
                Assert.Equal("do not overwrite", File.ReadAllText(Path.Combine(destination.FullName, "collision.txt")));
            }
        }
        finally
        {
            var file = Path.Combine(folder.FullName, "in", "readonly.txt");
            if (File.Exists(file)) File.SetAttributes(file, FileAttributes.Normal);
            var copy = Path.Combine(folder.FullName, "out", "readonly.txt");
            if (File.Exists(copy)) File.SetAttributes(copy, FileAttributes.Normal);
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void RemovePlansWithoutWritingAndDoesNotForwardDeletedFiles()
    {
        var folder = Directory.CreateTempSubdirectory("ndir-remove-");
        try
        {
            var file = Path.Combine(folder.FullName, "source.txt");
            File.WriteAllText(file, "original");
            var graph = new GraphData([new("goto", 0, 0, new() { ["value"] = folder.FullName }),
                new("remove", 0, 0, new())], [new(0, 1, "files", "files")]);
            var preview = WorkflowRunner.Preview(graph, folder.FullName, folder.FullName)[1];
            Assert.Equal(1, preview.Effect!.Succeeded);
            Assert.True(File.Exists(file));
            var run = WorkflowRunner.Run(graph, folder.FullName, folder.FullName)[1];
            Assert.Equal(1, run.Effect!.Succeeded);
            Assert.Empty(run.Files);
            Assert.False(File.Exists(file));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MoveAfterCopyHonorsTheCopiedFilesReadOnlyAttribute(bool readOnly)
    {
        var folder = Directory.CreateTempSubdirectory("ndir-copy-move-");
        var source = Path.Combine(folder.FullName, "in", "source.txt");
        var intermediate = Path.Combine(folder.FullName, "intermediate", "source.txt");
        var destination = Path.Combine(folder.FullName, "out", "source.txt");
        try
        {
            folder.CreateSubdirectory("in");
            File.WriteAllText(source, "original");
            if (readOnly)
                File.SetAttributes(source, FileAttributes.ReadOnly);
            var move = SubnetTemplate.Move();
            move.Parameters["destination"] = "out";
            var graph = new GraphData([new("goto", 0, 0, new() { ["value"] = "in" }),
                new("copy", 0, 0, new() { ["value"] = "intermediate" }), move],
                [new(0, 1, "files", "files"), new(1, 2, "files", "source")]);

            var preview = WorkflowRunner.Preview(graph, folder.FullName, folder.FullName)[2];
            Assert.Equal(readOnly ? [] : new[] { destination }, preview.Files);
            Assert.False(Directory.Exists(Path.GetDirectoryName(intermediate)));
            Assert.False(Directory.Exists(Path.GetDirectoryName(destination)));

            var run = WorkflowRunner.Run(graph, folder.FullName, folder.FullName)[2];
            Assert.Equal(preview.Files, run.Files);
            Assert.Equal(readOnly, File.Exists(intermediate));
            Assert.Equal("original", File.ReadAllText(destination));
            Assert.Equal("original", File.ReadAllText(source));
            if (readOnly)
                Assert.Contains("writable ordinary file", Assert.Single(preview.Children![3].Effect!.Diagnostics).Reason);
        }
        finally
        {
            foreach (var path in new[] { source, intermediate, destination }.Where(File.Exists))
                File.SetAttributes(path, FileAttributes.Normal);
            folder.Delete(recursive: true);
        }
    }
}
