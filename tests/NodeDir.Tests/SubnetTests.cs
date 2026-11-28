using NodeDir.Core;

namespace NodeDir.Tests;

public sealed class SubnetTests
{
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
            move = move with { Network = new([.. inner.Nodes, rename, restore, new("run-queue", 0, 0, new() { ["value"] = "0" })],
                [.. inner.Links, new(2, 5, "files", "files"), new(5, 6, "files", "files"), new(6, 7, "files", "files")]) };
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
