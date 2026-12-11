using NodeDir.Core;

namespace NodeDir.Tests;

public sealed class SubnetTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WatchArrivalOnlyTriggersCopyThroughAnActiveDefault(bool cliOverride)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var inbox = folder.CreateSubdirectory("inbox");
            var arrival = Path.Combine(inbox.FullName, "arrived.txt");
            var staticFile = Path.Combine(folder.FullName, "static.txt");
            File.WriteAllText(staticFile, "static");
            var graph = new GraphData([
                new("watch-folder", 0, 0, new() { ["value"] = "inbox" }),
                new("input", 0, 0, new() { ["set-default"] = "true" }, Port: new("source", "Source", PortType.Files)),
                new("copy", 0, 0, new() { ["value"] = "via-input" }),
                new("copy", 0, 0, new() { ["value"] = "direct" })],
                [new(0, 1, "files", "default-value"), new(1, 2, "port", "files"), new(0, 3, "files", "files")]);
            if (cliOverride)
                graph = graph with { Nodes = [graph.Nodes[0], graph.Nodes[1] with { CliInput = new([staticFile]) }, .. graph.Nodes.Skip(2)] };
            var batch = new TaskCompletionSource<IReadOnlyDictionary<int, NodeResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var session = WatchWorkflow.RunAsync(graph, folder.FullName, folder.FullName,
                () => File.WriteAllText(arrival, "arrival"), (results, _) =>
                {
                    if (results.TryGetValue(3, out var direct) && direct.Files.Count > 0)
                        batch.TrySetResult(results);
                }, stop.Token);
            try
            {
                var finished = await batch.Task.WaitAsync(stop.Token);
                Assert.Equal("arrival", File.ReadAllText(Path.Combine(folder.FullName, "direct", "arrived.txt")));
                Assert.Equal(!cliOverride, finished.ContainsKey(2));
                if (cliOverride)
                    Assert.False(Directory.Exists(Path.Combine(folder.FullName, "via-input")));
                else
                    Assert.Equal("arrival", File.ReadAllText(Path.Combine(folder.FullName, "via-input", "arrived.txt")));
            }
            finally
            {
                await stop.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session);
            }
        }
        finally { folder.Delete(recursive: true); }
    }
    [Theory]
    [InlineData("literal", false)]
    [InlineData("wired", false)]
    [InlineData("wired", true)]
    [InlineData("effectful", false)]
    [InlineData("supplier", false)]
    [InlineData("dormant", true)]
    public async Task WatchArrivalRunsSubnetCopyOnlyThroughSelectedDefault(string toggle, bool enabled)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var inbox = folder.CreateSubdirectory("inbox");
            var source = folder.CreateSubdirectory("source");
            File.WriteAllText(Path.Combine(source.FullName, "static.txt"), "static");
            var wiredToggle = toggle != "literal";
            var dormantEffect = toggle == "dormant";
            var effectfulToggle = dormantEffect || toggle is "effectful" or "supplier";
            var demandedSupplier = toggle == "supplier";
            var count = new BoundaryPort("count", "Count", PortType.Number,
                new("count", "Count", PortType.Number, "17"));
            var choose = new BoundaryPort("choose", "Choose", PortType.Boolean,
                new("choose", "Choose", PortType.Boolean, "true"));
            var child = new GraphData([
                new("input", 0, 0, new(), Port: new("arrival", "Arrival", PortType.Files)),
                new("count-files", 0, 0, new()),
                new("input", 0, 0, new() { ["set-default"] = wiredToggle ? "true" : "false" }, Port: count),
                toggle switch
                {
                    "dormant" => new("input", 0, 0, new() { ["set-default"] = "true" }, Port: choose),
                    "effectful" or "supplier" => new("compare", 0, 0, new() { ["value"] = "0", ["right"] = "0", ["condition"] = "InputA == 0" }),
                    _ => new("variable", 0, 0, new() { ["value"] = enabled ? "true" : "false" }, PortType.Boolean)
                },
                new("build-string", 0, 0, new() { ["value"] = "via-subnet-{InputA}", ["input-a"] = "0", ["input-a-type"] = "Number" }),
                new("goto", 0, 0, new() { ["value"] = "source" }),
                new("copy", 0, 0, new() { ["value"] = "unused" }),
                new("output", 0, 0, new(), Port: new("result", "Result", PortType.Files)),
                .. (effectfulToggle ? new SavedNode[] { new("copy", 0, 0, new() { ["value"] = "toggle-effect" }),
                    new("count-files", 0, 0, new()) } : []),
                .. (dormantEffect ? new SavedNode[] {
                    new("compare", 0, 0, new() { ["value"] = "0", ["right"] = "0", ["condition"] = "InputA == 0" }),
                    new("variable", 0, 0, new() { ["value"] = "false" }, PortType.Boolean) } : []),
                .. (demandedSupplier ? new SavedNode[] { new("copy", 0, 0, new() { ["value"] = "unused" }) } : [])],
                [new(0, 1, "port", "files"), new(1, 2, "value", "default-value"), new(2, 4, "port", "input-a"),
                    new(4, 6, "value", "value"), new(5, 6, "files", "files"), new(0, 7, "port", "port"),
                    .. (effectfulToggle ? new SavedLink[] { new(5, 8, "files", "files"), new(8, 9, "files", "files"),
                        new(9, dormantEffect ? 10 : 3, "value", "value") } : []),
                    .. (dormantEffect ? new SavedLink[] { new(10, 3, "value", "default-value"), new(11, 3, "value", "set-default") } : []),
                    .. (demandedSupplier ? new SavedLink[] { new(0, 10, "port", "files"), new(4, 10, "value", "value") } : []),
                    .. (wiredToggle ? new SavedLink[] { new(3, 2, dormantEffect ? "port" : "value", "set-default") } : [])]);
            var bindings = new Dictionary<string, string> { ["count"] = "17" };
            if (dormantEffect)
                bindings["choose"] = "true";
            var graph = new GraphData([
                new("watch-folder", 0, 0, new() { ["value"] = "inbox" }),
                new("subnet", 0, 0, bindings, Name: "Copy Files", Network: child),
                new("copy", 0, 0, new() { ["value"] = "direct" })],
                [new(0, 1, "files", "arrival"), new(0, 2, "files", "files")]);
            graph.Validate();
            var batch = new TaskCompletionSource<IReadOnlyDictionary<int, NodeResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var session = WatchWorkflow.RunAsync(graph, folder.FullName, folder.FullName,
                () => File.WriteAllText(Path.Combine(inbox.FullName, "arrived.txt"), "arrival"), (results, _) =>
                {
                    if (results.TryGetValue(2, out var direct) && direct.Files.Count > 0)
                        batch.TrySetResult(results);
                }, stop.Token);
            try
            {
                var results = await batch.Task.WaitAsync(stop.Token);
                Assert.Equal("arrival", File.ReadAllText(Path.Combine(folder.FullName, "direct", "arrived.txt")));
                Assert.Equal(demandedSupplier, Directory.Exists(Path.Combine(folder.FullName, "toggle-effect")));
                Assert.False(File.Exists(Path.Combine(folder.FullName, "via-subnet-17", "static.txt")));
                if (demandedSupplier)
                    Assert.Equal("arrival", File.ReadAllText(Path.Combine(folder.FullName, "via-subnet-17", "arrived.txt")));
                if (enabled)
                {
                    Assert.True(File.Exists(Path.Combine(folder.FullName, "via-subnet-1", "static.txt")),
                        "The selected default should make the subnet copy run on arrival.");
                    Assert.Equal("static", File.ReadAllText(Path.Combine(folder.FullName, "via-subnet-1", "static.txt")));
                }
                else
                    Assert.False(results[1].Children!.ContainsKey(6));
            }
            finally
            {
                await stop.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session);
            }
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void WatchPreviewUsesWiredSetDefaultOnAnIndependentBranch()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            folder.CreateSubdirectory("inbox");
            var graph = new GraphData([
                new("input", 0, 0, new() { ["default-value"] = "selected" }, Port: new("option", "Option", PortType.String)),
                new("variable", 0, 0, new() { ["value"] = "true" }, PortType.Boolean),
                new("output", 0, 0, new(), Port: new("result", "Result", PortType.String)),
                new("watch-folder", 0, 0, new() { ["value"] = "inbox" })],
                [new(1, 0, "value", "set-default"), new(0, 2, "port", "port")]);
            var preview = WorkflowRunner.Preview(graph, folder.FullName, folder.FullName);
            Assert.Null(preview[2].Error);
            Assert.Equal("selected", preview[2].Scalar);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void WatchPreviewDoesNotPlanDisabledDefaultSupplierOnAnIndependentBranch()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            folder.CreateSubdirectory("inbox");
            var source = folder.CreateSubdirectory("source");
            File.WriteAllText(Path.Combine(source.FullName, "a.txt"), "fixture");
            var graph = new GraphData([
                new("goto", 0, 0, new() { ["value"] = "source" }),
                new("copy", 0, 0, new() { ["value"] = "dormant" }),
                new("input", 0, 0, new() { ["set-default"] = "true" }, Port: new("source", "Source", PortType.Files)),
                new("variable", 0, 0, new() { ["value"] = "false" }, PortType.Boolean),
                new("output", 0, 0, new(), Port: new("result", "Result", PortType.Files)),
                new("watch-folder", 0, 0, new() { ["value"] = "inbox" })],
                [new(0, 1, "files", "files"), new(1, 2, "files", "default-value"),
                    new(3, 2, "value", "set-default"), new(2, 4, "port", "port")]);
            var preview = WorkflowRunner.Preview(graph, folder.FullName, folder.FullName);
            Assert.False(preview.ContainsKey(1));
            Assert.Contains("requires a value", preview[4].Error);
            Assert.False(Directory.Exists(Path.Combine(folder.FullName, "dormant")));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PreviewDefersLiteralFilesDefaultAfterAnEarlierCopy(bool withWatch)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var source = folder.CreateSubdirectory("source");
            var destination = folder.CreateSubdirectory("destination");
            folder.CreateSubdirectory("inbox");
            var original = Path.Combine(source.FullName, "a.txt");
            var copied = Path.Combine(destination.FullName, "a.txt");
            File.WriteAllText(original, "fixture");
            var graph = new GraphData([
                new("goto", 0, 0, new() { ["value"] = "source" }),
                new("copy", 0, 0, new() { ["value"] = "destination" }),
                new("input", 0, 0, new() { ["set-default"] = "true", ["default-value"] = "destination" }, Port: new("source", "Source", PortType.Files)),
                new("output", 0, 0, new(), Port: new("result", "Result", PortType.Files)),
                .. (withWatch ? new SavedNode[] { new("watch-folder", 0, 0, new() { ["value"] = "inbox" }) } : [])],
                [new(0, 1, "files", "files"), new(2, 3, "port", "port")]);
            var preview = WorkflowRunner.Preview(graph, folder.FullName, folder.FullName);
            Assert.Equal(copied, Assert.Single(preview[1].Files));
            Assert.True(preview[3].PreviewDeferred, preview[3].Error);
            Assert.Empty(Directory.EnumerateFileSystemEntries(destination.FullName));
            Assert.Equal("fixture", File.ReadAllText(original));

            var withoutCopy = graph with { Links = [new(2, 3, "port", "port")] };
            var unchanged = WorkflowRunner.Preview(withoutCopy, folder.FullName, folder.FullName)[3];
            Assert.Null(unchanged.Error);
            Assert.False(unchanged.PreviewDeferred);
            Assert.Empty(unchanged.Files);
            if (!withWatch)
            {
                Assert.Equal(copied, Assert.Single(WorkflowRunner.Run(graph, folder.FullName, folder.FullName)[3].Files));
                Assert.Equal("fixture", File.ReadAllText(copied));
            }
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(PortType.Files, false, false)]
    [InlineData(PortType.Files, true, false)]
    [InlineData(PortType.FileGroups, true, false)]
    [InlineData(PortType.Files, false, true)]
    [InlineData(PortType.FileGroups, false, true)]
    public void InputFileSnapshotKeepsItsReadEpoch(PortType type, bool wiredToggle, bool cliSnapshot)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var source = folder.CreateSubdirectory("source");
            var replacement = Path.Combine(source.FullName, "after.txt");

            File.WriteAllText(Path.Combine(source.FullName, "before.txt"), "fresh");
            File.WriteAllText(replacement, "old");
            var port = new BoundaryPort("source", "Source", type);
            var input = new SavedNode("input", 0, 0, new() { ["set-default"] = "true", ["default-value"] = "source" }, Port: port);
            if (cliSnapshot)
            {
                var snapshot = ProjectInputs.Parse(port, "source/after.txt", folder.FullName, cli: true);
                Assert.Null(snapshot.Error);
                input = input with { CliInput = snapshot };
            }
            var group = type == PortType.FileGroups;
            var graph = new GraphData([
                new("goto", 0, 0, new() { ["value"] = "source" }),
                new("rename", 0, 0, new() { ["value"] = "^after$", ["replacement"] = "retired" }),
                new("goto", 0, 0, new() { ["value"] = "source" }),
                new("rename", 0, 0, new() { ["value"] = "^before$", ["replacement"] = "after" }),
                input,
                new("copy", 0, 0, new() { ["value"] = "out" }),
                .. (group ? new SavedNode[] { new("select-group", 0, 0, new() { ["value"] = "Source" }) } : []),
                .. (wiredToggle ? new SavedNode[] { new("variable", 0, 0, new() { ["value"] = "true" }, PortType.Boolean) } : [])],
                [new(0, 1, "files", "files"), new(2, 3, "files", "files"),
                    .. (group ? new SavedLink[] { new(4, 6, "port", "groups"), new(6, 5, "files", "files") }
                        : [new(4, 5, "port", "files")]),
                    .. (wiredToggle ? new SavedLink[] { new(group ? 7 : 6, 4, "value", "set-default") } : [])]);
            var result = WorkflowRunner.Run(graph, folder.FullName, folder.FullName)[5];
            Assert.Null(result.Error);
            Assert.Equal("old", File.ReadAllText(Path.Combine(source.FullName, "retired.txt")));
            Assert.Equal("fresh", File.ReadAllText(replacement));
            var copied = Path.Combine(folder.FullName, "out", "after.txt");
            if (cliSnapshot)
            {
                Assert.Empty(result.Files);
                Assert.False(File.Exists(copied));
            }
            else
            {
                Assert.Contains(copied, result.Files);
                Assert.Equal("fresh", File.ReadAllText(copied));
            }
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(PortType.Files)]
    [InlineData(PortType.FileGroups)]
    public void PromotedDefaultSelectsImmediateLocalFilesInOrder(PortType type)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var input = folder.CreateSubdirectory("two words");
            var a = Path.Combine(input.FullName, "a.txt");
            var z = Path.Combine(input.FullName, "z.txt");
            File.WriteAllText(z, "z");
            File.WriteAllText(a, "a");
            File.WriteAllText(Path.Combine(input.CreateSubdirectory("nested").FullName, "ignored.txt"), "ignored");
            var graph = new GraphData([
                new("input", 0, 0, new() { ["set-default"] = "true", ["default-value"] = "\"two words\"" }, Port: new("source", "Source", type)),
                new("output", 0, 0, new(), Port: new("result", "Result", type))],
                [new(0, 1, "port", "port")]);
            var path = Path.Combine(folder.CreateSubdirectory("project").FullName, "preview.ndir");
            ProjectFile.Save(path, graph, new(), folder.FullName);
            var (saved, _, pathBase) = ProjectFile.Load(path);
            foreach (var outputs in new[] { WorkflowRunner.Preview(saved, folder.FullName, pathBase),
                WorkflowRunner.Run(saved, folder.FullName, pathBase) })
            {
                var result = outputs[1];
                if (type == PortType.FileGroups)
                {
                    var group = Assert.Single(result.Groups);
                    Assert.Equal("Source", group.Name);
                    result = group.Selection;
                }
                Assert.Equal(new[] { a, z }, result.Files);
                Assert.Equal(new[] { input.FullName, input.FullName }, result.FileRoots);
            }
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void PromotedDefaultOnInactiveArmDoesNotActivateDownstream()
    {
        var graph = new GraphData([
            new("goto", 0, 0, new() { ["value"] = "." }),
            new("branch", 0, 0, new() { ["condition"] = "false" }),
            new("input", 0, 0, new() { ["set-default"] = "true" }, Port: new("source", "Source", PortType.Files)),
            new("count-files", 0, 0, new()),
            new("output", 0, 0, new(), Port: new("result", "Result", PortType.Number))],
            [new(0, 1, "files", "files"), new(1, 2, "true", "default-value"), new(2, 3, "port", "files"), new(3, 4, "value", "port")]);
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var result = WorkflowRunner.Run(graph, folder.FullName, folder.FullName);
            Assert.True(result[4].IsInactive);
            Assert.False(result.ContainsKey(0));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PromotedDefaultWireStaysTypedAndIncomingSubnetWireWins(bool supplied)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var source = folder.CreateSubdirectory("source");
            var alternate = folder.CreateSubdirectory("alternate");
            var defaultFile = Path.Combine(source.FullName, "default.txt");
            var incomingFile = Path.Combine(alternate.FullName, "incoming.txt");
            File.WriteAllText(defaultFile, "default");
            File.WriteAllText(incomingFile, "incoming");
            var child = new GraphData([
                new("input", 0, 0, new() { ["set-default"] = "false", ["default-value"] = "irrelevant" }, Port: new("source", "Source", PortType.Files)),
                new("output", 0, 0, new(), Port: new("result", "Result", PortType.Files)),
                new("goto", 0, 0, new() { ["value"] = source.FullName }),
                new("variable", 0, 0, new() { ["value"] = "true" }, PortType.Boolean)],
                [new(0, 1, "port", "port"), new(2, 0, "files", "default-value"), new(3, 0, "value", "set-default")]);
            var subnet = new SavedNode("subnet", 0, 0, new(), Name: "Test", Network: child);
            var graph = supplied ? new GraphData([subnet, new("goto", 0, 0, new() { ["value"] = alternate.FullName })],
                [new(1, 0, "files", "source")]) : new GraphData([subnet], []);
            foreach (var outputs in new[] { WorkflowRunner.Preview(graph, folder.FullName, folder.FullName),
                WorkflowRunner.Run(graph, folder.FullName, folder.FullName) })
            {
                Assert.Equal(supplied ? incomingFile : defaultFile, Assert.Single(outputs[0].Files));
                Assert.Equal(supplied ? alternate.FullName : source.FullName, Assert.Single(outputs[0].FileRoots!));
                Assert.Equal(!supplied, outputs[0].Children!.ContainsKey(2));
            }
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void SavedPrependTextFormatsPrefixFromEffectiveText(bool wired, bool conditional)
    {
        var folder = Directory.CreateTempSubdirectory("ndir-format-");
        try
        {
            var template = SubnetTemplate.Instantiate("template:prepend-text");
            const string text = "hello {Unknown}";
            var prepend = template with { Parameters = new() { ["text"] = wired ? "dormant" : text,
                ["extra"] = "Texto duplicado: {Text}" } };
            var graph = new GraphData([prepend, new("variable", 0, 0, new() { ["value"] = text }),
                .. (conditional ? new SavedNode[] { new("branch", 0, 0, new() { ["condition"] = "false" }) } : [])],
                wired ? [new(1, 0, "value", "text")] : []);
            var path = Path.Combine(folder.FullName, "recipe.ndir");
            ProjectFile.Save(path, graph, new(), folder.FullName);
            var loaded = ProjectFile.Load(path);
            foreach (var results in new[] { WorkflowRunner.Preview(loaded.Graph, loaded.Folder, loaded.Folder),
                WorkflowRunner.Run(loaded.Graph, loaded.Folder, loaded.Folder) })
            {
                Assert.Null(results[0].Error);
                Assert.Equal("Texto duplicado: " + text + text, results[0].Ports["result"].Scalar);
            }
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false, " - {Text}", "alpha - alpha", "beta - beta")]
    [InlineData(true, " - {##}:{Text} {{Text}}", "alpha - 00:alpha {Text}", "beta {#} {Text} - 01:beta {#} {Text} {Text}")]
    public void SavedAppendTextReferencesEachWiredReadTextRow(bool conditional, string suffix, string first, string second)
    {
        var folder = Directory.CreateTempSubdirectory("ndir-append-");
        try
        {
            var files = folder.CreateSubdirectory("files");
            File.WriteAllText(Path.Combine(files.FullName, "a.txt"), "alpha");
            File.WriteAllText(Path.Combine(files.FullName, "b.txt"), conditional ? "beta {#} {Text}" : "beta");
            var append = SubnetTemplate.Instantiate("template:append-text") with
            { Parameters = new() { ["text"] = "dormant", ["extra"] = suffix } };
            var graph = new GraphData([
                new("goto", 0, 0, new() { ["value"] = "files" }),
                new("sort", 0, 0, new() { ["value"] = "System.FileName", ["descending"] = "false" }),
                new("read-text", 0, 0, new()), append,
                .. (conditional ? new SavedNode[] { new("branch", 0, 0, new() { ["condition"] = "false" }) } : [])],
                [new(0, 1, "files", "files"), new(1, 2, "files", "files"), new(2, 3, "text", "text")]);
            var path = Path.Combine(folder.FullName, "recipe.ndir");
            ProjectFile.Save(path, graph, new(), folder.FullName);
            var loaded = ProjectFile.Load(path);
            foreach (var result in new[] { WorkflowRunner.Preview(loaded.Graph, loaded.Folder, loaded.Folder)[3],
                WorkflowRunner.Run(loaded.Graph, loaded.Folder, loaded.Folder)[3] })
            {
                Assert.Null(result.Error);
                var rows = Assert.IsType<ValueSeries>(result.Ports["result"].Series).Rows;
                Assert.Equal(new[] { "a.txt", "b.txt" }, rows.Select(row => Path.GetFileName(row.SourcePath)));
                Assert.Equal(new object[] { first, second }, rows.Select(row => row.Value));
            }
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReferencedNumberMatchesDuplicateByOccurrenceAndKeepsMissingRows(bool attachAttribute)
    {
        var folder = Directory.CreateTempSubdirectory("ndir-append-missing-");
        try
        {
            var path = Path.Combine(folder.FullName, "a.txt");
            File.WriteAllText(path, "alpha");
            var append = SubnetTemplate.Instantiate("template:append-text") with
            { Parameters = new() { ["text"] = "", ["extra"] = "{#}:{Other}", ["other"] = "" } };
            append = append with { Network = append.Network! with { Nodes = [.. append.Network.Nodes,
                new("input", 0, 0, new(), Port: new("other", "Other", PortType.Number,
                    ValueOperation.Operand("other", "Other", PortType.Number)))] } };
            var attach = new SavedNode("subnet", 0, 0, new() { ["extra"] = "{#}:{Other}", ["other"] = "" }, Name: "Annotate", Network: new([
                new("input", 0, 0, new(), Port: new("files", "Files", PortType.Files)),
                new("input", 0, 0, new(), Port: new("extra", "Value", PortType.String, new("extra", "Value", PortType.String, ""))),
                append.Network!.Nodes[^1],
                new("set-attribute", 0, 0, new() { ["attribute"] = "Test", ["type"] = "String", ["value"] = "" }),
                new("output", 0, 0, new(), Port: new("result", "Result", PortType.Files))],
                [new(0, 3, "port", "files"), new(1, 3, "port", "value"), new(3, 4, "files", "port")]));
            var graph = new GraphData([
                new("goto", 0, 0, new() { ["value"] = "." }), new("file-set-operations", 0, 0, new()),
                new("read-text", 0, 0, new()),
                new("select-range", 0, 0, new() { ["value"] = "1", ["end"] = "1" }),
                new("read-property", 0, 0, new() { ["value"] = "System.Size", ["attribute"] = "Size" }), attachAttribute ? attach : append],
                [new(0, 1, "files", "files"), new(0, 1, "files", "files-b"), new(1, 2, "files", "files"),
                    new(1, 3, "files", "files"), new(3, 4, "files", "files"), new(4, 5, "attribute", "other"),
                    attachAttribute ? new(1, 5, "files", "files") : new(2, 5, "text", "text")]);
            foreach (var result in new[] { WorkflowRunner.Preview(graph, folder.FullName, folder.FullName)[5],
                WorkflowRunner.Run(graph, folder.FullName, folder.FullName)[5] })
            {
                Assert.Null(result.Error);
                var output = result.Ports["result"];
                if (attachAttribute)
                {
                    Assert.Equal(new[] { path, path }, output.Files);
                    Assert.Null(output.AttributeAt("Test", 0));
                    Assert.Equal("1:5", output.AttributeAt("Test", 1));
                }
                else
                {
                    var rows = Assert.IsType<ValueSeries>(output.Series).Rows;
                    Assert.Equal(new[] { path, path }, rows.Select(row => row.SourcePath));
                    Assert.Equal(new object?[] { null, "alpha1:5" }, rows.Select(row => row.Value));
                }
            }
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false, "", "")]
    [InlineData(true, ":{##}", ":00")]
    public void MixedPromotedReplacementKeepsNamedCaptureSyntax(bool nested, string suffix, string expectedSuffix)
    {
        var shared = new SavedNode("input", 0, 0, new(), Port: new("shared", "Shared", PortType.String,
            new("shared", "Shared", PortType.String, "")));
        var regexOutput = new SavedNode("output", 0, 0, new(), Port: new("regex", "Regex", PortType.String));
        var textOutput = new SavedNode("output", 0, 0, new(), Port: new("text", "Text", PortType.String));
        var subnet = new SavedNode("subnet", 0, 0, new() { ["shared"] = "${Word}" + suffix }, Name: "Mixed",
            Network: new([shared,
                new("regex-replace", 0, 0, new() { ["value"] = "AA", ["pattern"] = "(?<Word>A{2})", ["replacement"] = "" }),
                new("concat", 0, 0, new() { ["value"] = "", ["right"] = "" }), regexOutput, textOutput],
                [new(0, 1, "port", "replacement"), new(0, 2, "port", "value"), new(1, 3, "value", "port"), new(2, 4, "value", "port")]));
        if (nested)
            subnet = subnet with { Network = new([shared, subnet, regexOutput, textOutput],
                [new(0, 1, "port", "shared"), new(1, 2, "regex", "port"), new(1, 3, "text", "port")]) };
        var graph = new GraphData([subnet], []);
        var folder = Path.GetTempPath();
        foreach (var result in new[] { WorkflowRunner.Preview(graph, folder, folder)[0], WorkflowRunner.Run(graph, folder, folder)[0] })
        {
            Assert.Null(result.Error);
            Assert.Equal("${Word}" + expectedSuffix, result.Ports["text"].Scalar);
            Assert.Equal("AA" + expectedSuffix, result.Ports["regex"].Scalar);
        }
    }

    [Fact]
    public void ParameterReferenceDiagnosesAmbiguousPromotedLabels()
    {
        var template = SubnetTemplate.Instantiate("template:prepend-text");
        template.Parameters["text"] = "one";
        template.Parameters["extra"] = "{Text}";
        template.Parameters["other"] = "two";
        template = template with { Network = template.Network! with { Nodes = [.. template.Network.Nodes,
            new("input", 0, 0, new(), Port: new("other", "TEXT", PortType.String,
                new("other", "TEXT", PortType.String, "")))] } };
        var graph = new GraphData([template], []);
        Assert.Contains("{Text} is ambiguous", WorkflowRunner.Preview(graph, Path.GetTempPath(), Path.GetTempPath())[0].Error);
    }

    [Theory]
    [InlineData("filter-by-name", "search", PortType.String, ".LOG", "a.log,c.LOG,a.log", "b.txt")]
    [InlineData("filter-by-size", "minimum-bytes", PortType.Number, "4", "b.txt,c.LOG", "a.log,a.log")]
    [InlineData("filter-by-text", "search", PortType.String, "F[OO]", "c.LOG", "a.log,b.txt,a.log")]
    public void SavedFileFilterPartitionsOriginalOccurrencesInPreviewAndRun(string id, string setting, PortType type,
        string value, string matched, string unmatched)
    {
        var entry = Assert.Single(SubnetTemplate.PaletteEntries, item => item.Id == "template:" + id);
        var template = SubnetTemplate.Instantiate(entry.Id);
        var folder = Directory.CreateTempSubdirectory("ndir-filter-");
        try
        {
            var input = folder.CreateSubdirectory("input");
            var empty = folder.CreateSubdirectory("empty");
            var contents = new Dictionary<string, string> { ["a.log"] = "foo", ["b.txt"] = "four", ["c.LOG"] = "line\nf[oo]" };
            foreach (var (name, content) in contents)
                File.WriteAllText(Path.Combine(input.FullName, name), content);
            Assert.Equal(type, GraphPorts.Inputs(template).Single(port => port.Id == setting).Type);
            Assert.Equal(new[] { "matched", "unmatched" }, GraphPorts.Outputs(template).Select(port => port.Id));

            var modes = id == "filter-by-text" ? new[] { "literal", "wired", "empty", "inactive", "unreadable" }
                : ["literal", "wired", "empty", "inactive"];
            foreach (var mode in modes)
            {
                var path = Path.Combine(folder.FullName, "recipe.ndir");
                var graph = new GraphData([
                    new("goto", 0, 0, new() { ["value"] = mode == "empty" ? empty.Name : input.Name }),
                    new("select-range", 0, 0, new() { ["value"] = "0", ["end"] = "0" }),
                    new("file-set-operations", 0, 0, new() { ["operation"] = "0" }),
                    new("set-attribute", 0, 0, new() { ["attribute"] = "Original", ["value"] = "keep", ["type"] = "String" }),
                    template with { Parameters = new() { [setting] = mode == "wired" ? (type == PortType.Number ? "99" : "not found") : value } },
                    new("count-files", 0, 0, new()), new("count-files", 0, 0, new()),
                    .. (mode == "wired" ? new SavedNode[] { new("variable", 0, 0, new() { ["value"] = value }, VariableType: type) }
                        : mode == "inactive" ? [new("branch", 0, 0, new() { ["condition"] = "false" })] : [])
                ], [new(0, 1, "files", "files"), new(0, 2, "files", "files"), new(1, 2, "files", "files-b"),
                    new(2, 3, "files", "files"), new(4, 5, "matched", "files"), new(4, 6, "unmatched", "files"),
                    .. (mode == "inactive" ? new SavedLink[] { new(3, 7, "files", "files"), new(7, 4, "true", "files") }
                        : [new(3, 4, "files", "files")]),
                    .. (mode == "wired" ? new SavedLink[] { new(7, 4, "value", setting) } : [])]);
                ProjectFile.Save(path, graph, new(), folder.FullName);
                var loaded = ProjectFile.Load(path);
                Assert.Equal(id, loaded.Graph.Nodes[4].TemplateId);
                using (var locked = mode == "unreadable" ? File.Open(Path.Combine(input.FullName, "c.LOG"),
                    FileMode.Open, FileAccess.Read, FileShare.None) : null)
                foreach (var results in new[] { WorkflowRunner.Preview(loaded.Graph, loaded.Folder, loaded.Folder),
                    WorkflowRunner.Run(loaded.Graph, loaded.Folder, loaded.Folder) })
                {
                    Check("matched", 5, mode == "unreadable" ? "" : matched);
                    Check("unmatched", 6, mode == "unreadable" ? "a.log,b.txt,c.LOG,a.log" : unmatched);

                    void Check(string port, int consumer, string csv)
                    {
                        if (mode == "inactive")
                        {
                            Assert.True(results[4].IsInactive);
                            Assert.Null(results[4].Children);
                            Assert.True(results[consumer].IsInactive);
                            return;
                        }
                        Assert.True(results[4].Ports.TryGetValue(port, out var selection),
                            $"'{port}' not produced in {mode}: {results[4].Error ?? results[4].Warning}");
                        Assert.Null(selection.Error);
                        Assert.False(selection.IsInactive);
                        var expected = mode == "empty" ? Array.Empty<string>() : csv.Split(',', StringSplitOptions.RemoveEmptyEntries);
                        Assert.Equal(expected.Select(name => Path.Combine(input.FullName, name)), selection.Files);
                        Assert.Equal(expected.Length.ToString(), results[consumer].Scalar);
                        var source = results[3];
                        var index = 0;
                        for (var row = 0; row < selection.Files.Count; row++)
                        {
                            while (source.Files[index] != selection.Files[row]) index++;
                            Assert.Equal(source.AttributesAt(index).OrderBy(pair => pair.Key), selection.AttributesAt(row).OrderBy(pair => pair.Key));
                            Assert.Equal(input.FullName, selection.FileRootAt(row));
                            Assert.Same(source.FileOccurrenceAt(index), selection.FileOccurrenceAt(row));
                            Assert.Same(source.PreviewOccurrenceAt(index), selection.PreviewOccurrenceAt(row));
                            index++;
                        }
                    }
                }
                Assert.Equal(contents.Count, Directory.GetFiles(input.FullName).Length);
                foreach (var (name, content) in contents)
                    Assert.Equal(content, File.ReadAllText(Path.Combine(input.FullName, name)));
            }
        }
        finally { folder.Delete(recursive: true); }
    }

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
                : new([queue, new("filter-by-extension", 0, 0, new() { ["value"] = ".txt" })], [new(0, 1, "files", "files")]));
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

            var mixed = graph with { Nodes = [.. graph.Nodes, new("filter-by-extension", 0, 0, new() { ["value"] = ".txt" })],
                Links = [.. graph.Links, new(0, 2, "value", "value")] };
            Assert.Throws<InvalidDataException>(() => ProjectFile.Save(path, mixed, new(), folder.FullName));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("move", true)]
    [InlineData("move", false)]
    [InlineData("debug", false)]
    [InlineData("distinct", true)]
    [InlineData("distinct", false)]
    [InlineData("copy", true)]
    [InlineData("copy", false)]
    public void SavedMoveCopiesEachSelectedSourceOnceOnCollision(string mode, bool preview)
    {
        if (mode == "debug" && !OperatingSystem.IsWindows()) return;
        var folder = Directory.CreateTempSubdirectory("ndir-move-duplicates-");
        var journal = mode == "debug" ? new DebugFileJournal(1024 * 1024) : null;
        try
        {
            var source = Path.Combine(folder.CreateSubdirectory("in").FullName, "report.txt");
            var other = Path.Combine(folder.CreateSubdirectory("other").FullName, "report.txt");
            var output = folder.CreateSubdirectory("out").FullName;
            var existing = Path.Combine(output, "report.txt");
            var first = Path.Combine(output, "report - Copy.txt");
            var second = Path.Combine(output, "report - Copy (1).txt");
            byte[] original = [0, 17, 255], distinct = [2, 34, 128], sentinel = [1, 9, 0];
            File.WriteAllBytes(source, original);
            File.WriteAllBytes(other, distinct);
            File.WriteAllBytes(existing, sentinel);

            var isCopy = mode == "copy";
            var includesOther = mode == "distinct";
            var selection = includesOther ? "in/report.txt\nin/report.txt\nother/report.txt" : "in/report.txt\nin/report.txt";
            var operation = isCopy ? new SavedNode("copy", 0, 0, new() { ["value"] = "out" }) : SubnetTemplate.Move();
            if (!isCopy) operation.Parameters["destination"] = "out";
            operation.Parameters["rename-on-collision"] = "true";
            var graph = new GraphData([new("select-files", 0, 0, new() { ["value"] = selection }), operation],
                [new(0, 1, "files", isCopy ? "files" : "source")]);
            var project = Path.Combine(folder.FullName, "workflow.ndir");
            ProjectFile.Save(project, graph, new(), folder.FullName);
            var (saved, _, pathBase) = ProjectFile.Load(project);

            var results = preview ? WorkflowRunner.Preview(saved, folder.FullName, pathBase)
                : WorkflowRunner.Run(saved, folder.FullName, pathBase, journal: journal);
            Assert.Equal(includesOther ? [source, source, other] : new[] { source, source }, results[0].Files);
            var result = results[1];
            var copy = isCopy ? result : result.Children![2];
            var expected = isCopy || includesOther ? new[] { first, second } : [first];
            Assert.Equal(expected, result.Files);
            Assert.Equal(expected, copy.Files);
            Assert.Equal(expected.Length, copy.Effect!.Succeeded);
            Assert.Empty(copy.Effect.Diagnostics);
            if (!isCopy)
            {
                var remove = result.Children![3];
                Assert.Equal(expected.Length, remove.Effect!.Succeeded);
                Assert.Empty(remove.Effect.Diagnostics);
                if (preview) Assert.Equal(includesOther ? [source, other] : new[] { source }, remove.PlannedRemovals);
            }

            var inventory = preview ? [existing] : expected.Append(existing).Order(StringComparer.Ordinal).ToArray();
            Assert.Equal(inventory, Directory.EnumerateFileSystemEntries(output).Order(StringComparer.Ordinal));
            Assert.Equal(sentinel, File.ReadAllBytes(existing));
            if (preview || isCopy) Assert.Equal(original, File.ReadAllBytes(source));
            else Assert.False(File.Exists(source));
            if (preview || !includesOther) Assert.Equal(distinct, File.ReadAllBytes(other));
            else Assert.False(File.Exists(other));
            if (!preview)
            {
                Assert.Equal(original, File.ReadAllBytes(first));
                if (isCopy || includesOther) Assert.Equal(includesOther ? distinct : original, File.ReadAllBytes(second));
            }
            if (journal is not null)
            {
                journal.Revert();
                Assert.False(journal.HasChanges);
                Assert.Equal(original, File.ReadAllBytes(source));
                Assert.Equal(sentinel, File.ReadAllBytes(Assert.Single(Directory.EnumerateFileSystemEntries(output))));
            }
        }
        finally
        {
            if (journal?.HasChanges == true) journal.Revert();
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void MoveDoesNotRetryARepeatedSourceAfterItsFirstCopyFails()
    {
        var folder = Directory.CreateTempSubdirectory("ndir-move-first-copy-");
        try
        {
            var source = Path.Combine(folder.FullName, "report.txt");
            var blocked = Path.Combine(folder.FullName, "out0");
            File.WriteAllText(source, "original");
            File.WriteAllText(blocked, "not a directory");
            var move = SubnetTemplate.Move();
            move.Parameters["destination"] = Path.Combine(folder.FullName, "out{#}");
            move.Parameters["rename-on-collision"] = "true";
            var graph = new GraphData([new("select-files", 0, 0, new() { ["value"] = "report.txt\nreport.txt" }), move],
                [new(0, 1, "files", "source")]);

            foreach (var preview in new[] { true, false })
            {
                var result = preview ? WorkflowRunner.Preview(graph, folder.FullName, folder.FullName)[1]
                    : WorkflowRunner.Run(graph, folder.FullName, folder.FullName)[1];
                Assert.Empty(result.Files);
                Assert.Equal(0, result.Children![2].Effect!.Succeeded);
                Assert.False(Assert.Single(result.Children[2].Effect!.Diagnostics).Skipped);
                Assert.Equal(0, result.Children[3].Effect!.Succeeded);
                Assert.Empty(result.Children[3].PlannedRemovals);
                Assert.Equal(new[] { blocked, source }, Directory.EnumerateFileSystemEntries(folder.FullName).Order(StringComparer.Ordinal));
                Assert.Equal("original", File.ReadAllText(source));
                Assert.Equal("not a directory", File.ReadAllText(blocked));
            }
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MoveRetriesDoNotCopyReadOnlySources(bool renameOnCollision)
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
            move.Parameters["rename-on-collision"] = renameOnCollision ? "true" : "false";
            var graph = new GraphData([new("goto", 0, 0, new() { ["value"] = "in" }), move],
                [new(0, 1, "files", "source")]);
            var project = Path.Combine(folder.FullName, "move.ndir");
            ProjectFile.Save(project, graph, new(), folder.FullName);
            var (saved, _, pathBase) = ProjectFile.Load(project);
            var output = Path.Combine(destination.FullName, "good.txt");
            var renamed = Path.Combine(destination.FullName, "collision - Copy.txt");
            foreach (var (preview, retry) in new[] { (true, false), (false, false), (false, true) })
            {
                var result = preview ? WorkflowRunner.Preview(saved, folder.FullName, pathBase)[1]
                    : WorkflowRunner.Run(saved, folder.FullName, pathBase)[1];
                var expected = retry ? Array.Empty<string>() : renameOnCollision ? new[] { renamed, output } : new[] { output };
                Assert.Equal(expected, result.Files.Order(StringComparer.Ordinal));
                Assert.Equal(preview, File.Exists(good));
                Assert.Equal(!preview, File.Exists(output));
                Assert.Equal("cannot remove", File.ReadAllText(readOnly));
                Assert.True(File.GetAttributes(readOnly).HasFlag(FileAttributes.ReadOnly));
                Assert.Equal(preview || !renameOnCollision, File.Exists(collision));
                Assert.Equal("do not overwrite", File.ReadAllText(Path.Combine(destination.FullName, "collision.txt")));
                var copy = result.Children![2];
                Assert.Contains(copy.Effect!.Diagnostics, diagnostic => diagnostic.Reason.Contains("read-only"));
                Assert.Equal(expected, copy.Files.Order(StringComparer.Ordinal));
                if (preview)
                    Assert.Equal(new[] { "collision.txt" }, Directory.EnumerateFileSystemEntries(destination.FullName).Select(Path.GetFileName));
                else
                {
                    var expectedNames = renameOnCollision ? new[] { "collision - Copy.txt", "collision.txt", "good.txt" }
                        : new[] { "collision.txt", "good.txt" };
                    Assert.Equal(expectedNames, Directory.EnumerateFileSystemEntries(destination.FullName)
                        .Select(Path.GetFileName).Order(StringComparer.Ordinal));
                    Assert.Equal("move me", File.ReadAllText(output));
                    Assert.Equal("keep me", File.ReadAllText(renameOnCollision ? renamed : collision));
                }
            }
        }
        finally
        {
            var file = Path.Combine(folder.FullName, "in", "readonly.txt");
            if (File.Exists(file)) File.SetAttributes(file, FileAttributes.Normal);
            var outputFolder = Path.Combine(folder.FullName, "out");
            if (Directory.Exists(outputFolder))
                foreach (var copy in Directory.EnumerateFiles(outputFolder, "readonly*.txt"))
                    File.SetAttributes(copy, FileAttributes.Normal);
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
            Assert.Equal("original", File.ReadAllText(source));
            if (readOnly)
            {
                Assert.Equal("original", File.ReadAllText(intermediate));
                Assert.True(File.GetAttributes(intermediate).HasFlag(FileAttributes.ReadOnly));
                Assert.False(Directory.Exists(Path.GetDirectoryName(destination)));
                Assert.Contains("read-only", Assert.Single(preview.Children![2].Effect!.Diagnostics).Reason);
            }
            else
                Assert.Equal("original", File.ReadAllText(destination));
        }
        finally
        {
            foreach (var path in new[] { source, intermediate, destination }.Where(File.Exists))
                File.SetAttributes(path, FileAttributes.Normal);
            folder.Delete(recursive: true);
        }
    }
}
