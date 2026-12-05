using System.IO;
using System.Windows;

namespace NodeDir.Desktop.Tests;

public sealed class SubnetEditorTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CollapseRejectsInterleavingCopiesThatWouldChangeTheCollisionWinner(bool queued)
    {
        var folder = Directory.CreateTempSubdirectory("ndir-collapse-order-");
        try
        {
            var graph = new WorkflowGraph();
            var sources = new List<NodeCard>();
            for (var branch = 0; branch < 3; branch++)
            {
                var input = folder.CreateSubdirectory($"in-{branch}");
                File.WriteAllText(Path.Combine(input.FullName, "same.txt"), $"branch {branch}");
                var source = graph.Add(NodeKind.GoTo);
                source.Value = input.Name;
                sources.Add(source);
            }
            var copies = new NodeCard[3];
            // With markers, the selected cards are adjacent in saved order but not in execution order.
            foreach (var branch in queued ? new[] { 0, 2, 1 } : [0, 1, 2])
            {
                var copy = copies[branch] = graph.Add(NodeKind.Copy);
                copy.Value = branch == 0 ? "other" : "shared";
                Assert.True(graph.Connect(sources[branch].Output, copy.Input));
            }
            if (queued)
                foreach (var (branch, order) in new[] { (0, "0"), (1, "1"), (2, "2") })
                {
                    var marker = graph.Add(NodeKind.RunQueue);
                    marker.Value = order;
                    Assert.True(graph.Connect(copies[branch].Output, marker.Input));
                }

            var output = Path.Combine(folder.FullName, "shared", "same.txt");
            var before = graph.Capture(folder.FullName, pathBase: folder.FullName)();
            Assert.Equal(output, Assert.Single(before[copies[1]].Files));
            Assert.Empty(before[copies[2]].Files);
            Assert.False(File.Exists(output));
            var nodes = graph.Nodes.ToArray();
            var links = graph.Links.ToArray();
            var error = Assert.Throws<InvalidDataException>(() => graph.Collapse([copies[0], copies[2]]));
            Assert.Contains("execution order", error.Message);
            Assert.Equal(nodes, graph.Nodes.ToArray());
            Assert.Equal(links, graph.Links.ToArray());

            graph.CaptureRun(folder.FullName, default, folder.FullName)();
            Assert.Equal("branch 1", File.ReadAllText(output));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void ConditionalCollapseCannotRescheduleAnIndependentCopyAfterItsCompetitor()
    {
        var folder = Directory.CreateTempSubdirectory("ndir-conditional-collapse-");
        try
        {
            var graph = new WorkflowGraph();
            graph.Add("branch"); // Its presence switches the entire project to terminal scheduling.
            var sources = Enumerable.Range(0, 3).Select(index =>
            {
                var input = folder.CreateSubdirectory($"input-{index}");
                File.WriteAllText(Path.Combine(input.FullName, "same.txt"), $"source {index}");
                var source = graph.Add("goto");
                source.Value = input.Name;
                return source;
            }).ToArray();
            var copies = sources.Select((source, index) =>
            {
                var copy = graph.Add("copy");
                copy.Value = index == 0 ? "other" : "shared";
                Assert.True(graph.Connect(source.Output, copy.Input));
                return copy;
            }).ToArray();
            var count = graph.Add("count-files");
            Assert.True(graph.Connect(copies[0].Output, count.Input));

            // The wrapper's only outgoing wire would delay both selected copies until Count.
            // Copy 1 currently runs first; after collapse Copy 2 could claim the path before Count.
            var destination = Path.Combine(folder.FullName, "shared", "same.txt");
            var before = graph.Capture(folder.FullName, pathBase: folder.FullName)();
            Assert.Equal(destination, Assert.Single(before[copies[1]].Files));
            Assert.Empty(before[copies[2]].Files);
            var nodes = graph.Nodes.ToArray();
            var links = graph.Links.ToArray();
            var error = Assert.Throws<InvalidDataException>(() => graph.Collapse([copies[0], copies[1]]));
            Assert.Contains("execution order", error.Message);
            Assert.Equal(nodes, graph.Nodes);
            Assert.Equal(links, graph.Links);
            Assert.False(File.Exists(destination));

            graph.CaptureRun(folder.FullName, default, folder.FullName)();
            Assert.Equal("source 1", File.ReadAllText(destination));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void CollapseCannotChangeTheEvaluationBoundaryOfAConditionalGraph()
    {
        var graph = new WorkflowGraph();
        var move = graph.AddSaved(SubnetTemplate.Move(), default);
        var branch = graph.Add("branch");
        Assert.True(graph.Connect(branch.Output, move.Input));
        var before = graph.Nodes.ToArray();
        var error = Assert.Throws<InvalidDataException>(() => graph.Collapse([branch]));
        Assert.Contains("Branch", error.Message);
        Assert.Equal(before, graph.Nodes);
        var child = move.Network!;
        var childBefore = child.Nodes.ToArray();
        error = Assert.Throws<InvalidDataException>(() => child.Collapse([child.Nodes.First(node => node.Definition.Id == "copy")]));
        Assert.Contains("Branch", error.Message);
        Assert.Equal(childBefore, child.Nodes);
    }

    [Fact]
    public void ReopenedSubnetUsesTheLiveParentWhenCheckingBranchConnections()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var graph = new WorkflowGraph();
            var move = graph.AddSaved(SubnetTemplate.Move(), default);
            move.Network!.Add("add");
            graph.Add("branch");
            var project = Path.Combine(folder.FullName, "subnet.ndir");
            ProjectFile.Save(project, graph, new(), folder.FullName);

            var reopened = ProjectFile.Load(project).Graph;
            var restoredMove = reopened.Nodes[0];
            var branch = reopened.Nodes[1];
            var child = restoredMove.Network!;
            var add = child.Nodes.Single(node => node.Definition.Id == "add");
            var before = child.Nodes.ToArray();
            Assert.True(reopened.Connect(branch.Output, restoredMove.Input));
            var error = Assert.Throws<InvalidDataException>(() => child.Collapse([add]));
            Assert.Contains("Branch", error.Message);
            Assert.Equal(before, child.Nodes);

            Assert.True(reopened.Disconnect(restoredMove.Input));
            var subnet = child.Collapse([add]);
            Assert.Equal("add", Assert.Single(subnet.Network!.Nodes).Definition.Id);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void CollapseAllowsSeparateNodesInAProjectWithBranch()
    {
        var graph = new WorkflowGraph();
        var branch = graph.Add("branch");
        var count = graph.Add("count-files");
        Assert.True(graph.Connect(branch.Output, count.Input));
        var unrelated = graph.Add("add");

        Assert.Throws<InvalidDataException>(() => graph.Collapse([count]));
        var subnet = graph.Collapse([unrelated]);
        Assert.Equal("add", Assert.Single(subnet.Network!.Nodes).Definition.Id);
        Assert.Single(graph.Links);
    }

    [Fact]
    public void TypedAttributeSeriesAndConvertSelectionsRoundTripThroughASubnet()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var inputFolder = folder.CreateSubdirectory("input");
            var file = Path.Combine(inputFolder.FullName, "photo.png");
            File.WriteAllText(file, "photo");
            var graph = new WorkflowGraph();
            var source = graph.Add(NodeKind.GoTo);
            source.Value = "input";
            var read = graph.Add("read-property");
            read.Value = "System.FileExtension";
            read.Fields.Single(field => field.Definition.Id == "attribute").Value = "Extension";
            var convert = graph.Add("convert");
            convert.Fields.Single(field => field.Definition.Id == "input-type").Value = "Number";
            convert.Fields.Single(field => field.Definition.Id == "output-type").Value = "String";
            convert.Value = "12.5";
            var concat = graph.Add("concat");
            Assert.True(graph.Connect(source.Output, read.Input));
            Assert.True(graph.Connect(convert.Output, concat.ValuePort));
            Assert.True(graph.Connect(read.OutputPort("attribute")!, concat.InputPort("right")!));
            var set = graph.Add("set-attribute");
            set.Fields.Single(field => field.Definition.Id == "attribute").Value = "Label";
            Assert.True(graph.Connect(read.Output, set.Input));
            Assert.True(graph.Connect(concat.Output, set.ValuePort));
            graph.Collapse([read, convert, concat]);

            var project = Path.Combine(folder.CreateSubdirectory("project").FullName, "attributes.ndir");
            ProjectFile.Save(project, graph, new(), folder.FullName);
            var reopened = ProjectFile.Load(project).Graph;
            var restoredConvert = reopened.Nodes[1].Network!.Nodes.Single(node => node.Definition.Id == "convert");
            Assert.Equal(PortType.Number, restoredConvert.ValuePort.Type);
            Assert.Equal(PortType.String, restoredConvert.Output.Type);
            var result = reopened.Capture(folder.FullName, pathBase: Path.GetDirectoryName(project))()[reopened.Nodes[2]];
            Assert.Null(result.Error);
            Assert.Equal(file, Assert.Single(result.Files));
            Assert.Contains(result.AttributesFor(file), pair => pair.Key == "Label" && pair.Value == "12.5.png");
            Assert.Equal("photo", File.ReadAllText(file));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void CollapseRejectsPullingAnEffectfulFolderProviderAheadOfACompetingCopy()
    {
        var folder = Directory.CreateTempSubdirectory("ndir-collapse-short-circuit-");
        try
        {
            foreach (var content in new[] { "A", "B", "C" })
                File.WriteAllText(Path.Combine(folder.CreateSubdirectory(content).FullName, "same.txt"), content);
            var graph = new WorkflowGraph();
            var sourceA = graph.Add(NodeKind.GoTo);
            sourceA.Value = "A";
            var copyA = graph.Add(NodeKind.Copy);
            var sourceB = graph.Add(NodeKind.GoTo);
            sourceB.Value = "B";
            var copyB = graph.Add(NodeKind.Copy);
            copyB.Value = "shared";
            var provider = AddFolderProvider(graph, new("goto", 0, 0, new() { ["value"] = "C" }), "files");
            Assert.True(graph.Connect(sourceA.Output, copyA.Input));
            Assert.True(graph.Connect(provider.Output, copyA.InputPort("value")!));
            Assert.True(graph.Connect(sourceB.Output, copyB.Input));

            var shared = Path.Combine(folder.FullName, "shared", "same.txt");
            graph.CaptureRun(folder.FullName, default, folder.FullName)();
            Assert.Equal("C", File.ReadAllText(shared));
            File.Delete(shared);
            sourceA.Value = "missing";
            var preview = graph.Capture(folder.FullName, pathBase: folder.FullName)();
            Assert.Contains("Fix the upstream node: Go To.", preview[copyA].Error);
            Assert.Equal(shared, Assert.Single(preview[copyB].Files));
            Assert.False(File.Exists(shared));
            var run = graph.CaptureRun(folder.FullName, default, folder.FullName)();
            Assert.Contains("Fix the upstream node: Go To.", run[copyA].Error);
            Assert.Equal("B", File.ReadAllText(shared));
            File.Delete(shared);

            var nodes = graph.Nodes.ToArray();
            var links = graph.Links.ToArray();
            var error = Record.Exception(() => graph.Collapse([copyA]));
            if (error is null)
            {
                graph.CaptureRun(folder.FullName, default, folder.FullName)();
                Assert.Equal("B", File.ReadAllText(shared));
            }
            Assert.Contains("execution order", Assert.IsType<InvalidDataException>(error).Message);
            Assert.Equal(nodes, graph.Nodes.ToArray());
            Assert.Equal(links, graph.Links.ToArray());
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void CollapseRejectsAdvancingAnEffectAfterAnOutsideConsumerShortCircuits()
    {
        var folder = Directory.CreateTempSubdirectory("ndir-collapse-outside-error-");
        try
        {
            foreach (var content in new[] { "B", "C" })
                File.WriteAllText(Path.Combine(folder.CreateSubdirectory(content).FullName, "same.txt"), content);
            var graph = new WorkflowGraph();
            var missing = graph.Add(NodeKind.GoTo);
            missing.Value = "missing";
            var consumer = graph.Add(NodeKind.Copy);
            var sourceC = graph.Add(NodeKind.GoTo);
            sourceC.Value = "C";
            var sourceB = graph.Add(NodeKind.GoTo);
            sourceB.Value = "B";
            var copyB = graph.Add(NodeKind.Copy);
            copyB.Value = "shared";
            var provider = AddFolderProvider(graph,
                new(GraphPorts.Input, 0, 0, new(), Port: new("source", "Source", PortType.Files)), GraphPorts.Boundary);
            Assert.True(graph.Connect(missing.Output, consumer.Input));
            Assert.True(graph.Connect(provider.Output, consumer.InputPort("value")!));
            Assert.True(graph.Connect(sourceC.Output, provider.Input));
            Assert.True(graph.Connect(sourceB.Output, copyB.Input));

            var shared = Path.Combine(folder.FullName, "shared", "same.txt");
            graph.CaptureRun(folder.FullName, default, folder.FullName)();
            Assert.Equal("B", File.ReadAllText(shared));
            File.Delete(shared);

            var nodes = graph.Nodes.ToArray();
            var links = graph.Links.ToArray();
            var error = Record.Exception(() => graph.Collapse([sourceC, provider]));
            if (error is null)
            {
                graph.CaptureRun(folder.FullName, default, folder.FullName)();
                Assert.Equal("B", File.ReadAllText(shared));
            }
            Assert.Contains("execution order", Assert.IsType<InvalidDataException>(error).Message);
            Assert.Equal(nodes, graph.Nodes.ToArray());
            Assert.Equal(links, graph.Links.ToArray());
        }
        finally { folder.Delete(recursive: true); }
    }

    private static NodeCard AddFolderProvider(WorkflowGraph graph, SavedNode source, string sourcePort) =>
        graph.AddSaved(new(GraphPorts.Subnet, 0, 0, new(), Name: "Folder provider", Network: new([
            source,
            new("copy", 0, 0, new() { ["value"] = "shared" }),
            new("variable", 0, 0, new() { ["value"] = "other" }),
            new(GraphPorts.Output, 0, 0, new(), Port: new("folder", "Folder", PortType.String))
        ], [new(0, 1, sourcePort, "files"), new(2, 3, "value", GraphPorts.Boundary)])), default);

    [Fact]
    public void CollapsePreservesAnEffectfulLinearChain()
    {
        var folder = Directory.CreateTempSubdirectory("ndir-collapse-linear-");
        try
        {
            File.WriteAllText(Path.Combine(folder.CreateSubdirectory("in").FullName, "file.txt"), "original");
            var graph = new WorkflowGraph();
            var source = graph.Add(NodeKind.GoTo);
            source.Value = "in";
            var first = graph.Add(NodeKind.Copy);
            first.Value = "intermediate";
            var second = graph.Add(NodeKind.Copy);
            second.Value = "out";
            var observer = graph.Add(NodeKind.SelectRange);
            Assert.True(graph.Connect(source.Output, first.Input));
            Assert.True(graph.Connect(first.Output, second.Input));
            Assert.True(graph.Connect(second.Output, observer.Input));

            graph.Collapse([first, second]);
            var output = Path.Combine(folder.FullName, "out", "file.txt");
            var run = graph.CaptureRun(folder.FullName, default, folder.FullName)();
            Assert.Equal(output, Assert.Single(run[observer].Files));
            Assert.Equal("original", File.ReadAllText(output));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void CollapseRejectsAnIncomingPolymorphicBoundaryWithoutChangingTheGraph()
    {
        var graph = new WorkflowGraph();
        var source = graph.Add("variable");
        var check = graph.Add("is-string");
        Assert.True(graph.Connect(source.Output, check.ValuePort));
        var wire = Assert.Single(graph.Links);

        var error = Assert.Throws<InvalidDataException>(() => graph.Collapse([check]));
        Assert.Contains("polymorphic", error.Message);
        Assert.Equal(new[] { source, check }, graph.Nodes);
        Assert.Same(wire, Assert.Single(graph.Links));

        var consumer = graph.Add("not");
        Assert.True(graph.Connect(check.Output, consumer.ValuePort));
        var subnet = graph.Collapse([source, check]);
        Assert.Equal(PortType.Boolean, Assert.Single(subnet.Outputs).Type);
        Assert.Equal("false", graph.Capture(Path.GetTempPath())()[consumer].Scalar);
    }

    [Fact]
    public void PromotionRejectsAPolymorphicInputWithoutAddingABoundary()
    {
        var graph = new WorkflowGraph();
        var subnet = graph.Collapse([graph.Add("is-bool")]);
        var check = Assert.Single(subnet.Network!.Nodes);
        var error = Assert.Throws<InvalidDataException>(() => graph.Promote(subnet, check.ValuePort));
        Assert.Contains("polymorphic", error.Message);
        Assert.Same(check, Assert.Single(subnet.Network.Nodes));
        Assert.Empty(subnet.Inputs);
        Assert.True(check.ValuePort.IsEditable);
    }

    [Fact]
    public void CollapsePreservesTypedInputsAndOutputFanoutAcrossNestedGraphs()
    {
        var graph = new WorkflowGraph();
        var files = graph.Add(NodeKind.GoTo);
        var number = graph.Add(NodeKind.Variable);
        number.VariableType = PortType.Number;
        number.Value = "2";
        var range = graph.Add(NodeKind.SelectRange);
        var extensionFilter = graph.Add(NodeKind.FilterByExtension);
        var sort = graph.Add(NodeKind.Sort);
        Assert.True(graph.Connect(files.Output, range.Input));
        Assert.True(graph.Connect(number.Output, range.EndPort));
        Assert.True(graph.Connect(range.Output, extensionFilter.Input));
        Assert.True(graph.Connect(range.Output, sort.Input));

        var subnet = graph.Collapse([range]);
        Assert.Equal(new[] { PortType.Files, PortType.Number }, subnet.Inputs.Select(p => p.Type));
        Assert.Equal("2", number.Value);
        Assert.Equal("2", Assert.Single(subnet.Fields).Value);
        Assert.Single(subnet.Outputs);
        Assert.Equal(2, graph.Links.Count(l => l.From == subnet.Output));
        var nested = graph.Collapse([subnet]);
        Assert.NotNull(nested.Network!.Nodes.Single(n => n.Definition.Id == GraphPorts.Subnet).Network);
        graph.CaptureData().Validate();

        var pasted = Assert.Single(graph.CaptureData([nested]).Insert(new WorkflowGraph(), default));
        Assert.NotSame(nested.Network, pasted.Network);
    }

    [Fact]
    public void ImportSubnetRejectsRelativeMixedUseInADifferentProjectFolder()
    {
        var folder = Directory.CreateTempSubdirectory("ndir-import-mixed-");
        try
        {
            var export = folder.CreateSubdirectory("export");
            var receiving = folder.CreateSubdirectory("receiving");
            var path = Path.Combine(export.FullName, "template.ndir");
            var subnet = new SavedNode("subnet", 0, 0, new(), Name: "Mixed", Network: new([
                new("variable", 0, 0, new() { ["value"] = "shared" }),
                new("copy", 0, 0, new() { ["value"] = "" }),
                new("filter-by-extension", 0, 0, new() { ["value"] = ".txt" })],
                [new(0, 1, "value", "value"), new(0, 2, "value", "value")]));
            Core.ProjectFile.Save(path, new([subnet], []), new(), export.FullName);
            var graph = new WorkflowGraph { Depth = 1 };
            var existing = graph.Add(NodeKind.GoTo);

            var error = Assert.Throws<InvalidDataException>(() => MainWindow.ImportSubnet(path, graph, default, receiving.FullName));
            Assert.Contains("separate variables", error.Message);
            Assert.Same(existing, Assert.Single(graph.Nodes));

            var sameBase = MainWindow.ImportSubnet(path, graph, default, export.FullName);
            Assert.Equal("shared", sameBase.Network!.Nodes[0].Value);

            var absolute = Path.Combine(export.FullName, "shared");
            subnet.Network!.Nodes[0].Parameters["value"] = absolute;
            Core.ProjectFile.Save(path, new([subnet], []), new(), export.FullName);
            var encoded = MainWindow.ImportSubnet(path, graph, default, receiving.FullName).Network!.Nodes[0];
            Assert.Equal(absolute, encoded.Value);
            Assert.True(encoded.EncodedFolderPath);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void PromotedFolderAndNewInternalNodesRoundTripIndependently()
    {
        var folder = Directory.CreateTempSubdirectory("ndir-subnet-editor-");
        try
        {
            var graph = new WorkflowGraph();
            var move = graph.AddSaved(SubnetTemplate.Move(), default);
            var other = graph.AddSaved(SubnetTemplate.Move(), default);
            var inside = move.Network!;
            var rename = inside.Add(NodeKind.Rename);
            rename.Replacement = "chosen";
            graph.Promote(move, rename.ReplacementPort, "Custom Prefix");
            move.Fields.Single(f => f.Definition.Id == "destination").Value = "out";
            var draft = Path.Combine(folder.CreateSubdirectory("docs").FullName, "project.ndir");
            ProjectFile.Save(draft, graph, new(Autosave: true), folder.FullName);
            var (restored, options) = ProjectFile.Load(draft);
            Assert.True(options.Autosave);
            Assert.Equal(SubnetTemplate.MoveTemplateId, restored.Nodes[0].TemplateId);
            Assert.Equal(Path.Combine(folder.FullName, "out"), restored.Nodes[0].Fields[0].Value);
            var replacement = Assert.Single(restored.Nodes[0].Fields, f => f.Value == "chosen");
            Assert.Equal("Custom Prefix", replacement.Definition.Label);
            Assert.Equal("CUSTOM PREFIX", replacement.DisplayLabel);
            Assert.Equal(2, restored.Nodes[1].Fields.Count);
            Assert.Equal(2, other.Fields.Count);
            Assert.Equal(6, SubnetTemplate.Move().Network!.Nodes.Length);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void CollapseRejectsEagerFileGroupsInputAfterAnUpstreamError()
    {
        var fixture = Directory.CreateTempSubdirectory("collapse-groups-");
        try
        {
            var source = fixture.CreateSubdirectory("source");
            var middle = fixture.CreateSubdirectory("middle");
            var output = Path.Combine(fixture.FullName, "output", "evidence.txt");
            File.WriteAllText(Path.Combine(source.FullName, "evidence.txt"), "independent writer");
            var graph = new WorkflowGraph();
            var merge = graph.Add("group-set-operations");
            var failure = graph.Add("rename-group"); // No groups input: Group Set Operations skips Groups B.
            var writer = graph.Add("copy");
            writer.Value = middle.FullName;
            var writerInput = graph.Add("goto");
            writerInput.Value = source.FullName;
            var middleInput = graph.Add("goto");
            middleInput.Value = middle.FullName;
            var group = graph.Add("group");
            var select = graph.Add("select-group");
            var reader = graph.Add("copy");
            reader.Value = Path.GetDirectoryName(output)!;
            Assert.True(graph.Connect(failure.Output, merge.Input));
            Assert.True(graph.Connect(group.Output, Assert.Single(merge.ExtraInputs)));
            Assert.True(graph.Connect(writerInput.Output, writer.Input));
            Assert.True(graph.Connect(middleInput.Output, group.Input));
            Assert.True(graph.Connect(group.Output, select.Input));
            Assert.True(graph.Connect(select.Output, reader.Input));

            var nodes = graph.Nodes.ToArray();
            var links = graph.Links.ToArray();
            var error = Assert.Throws<InvalidDataException>(() => graph.Collapse([merge]));
            Assert.Contains("execution order after an upstream error", error.Message);
            Assert.Equal(nodes, graph.Nodes.ToArray());
            Assert.Equal(links, graph.Links.ToArray());
            Assert.False(File.Exists(output));

            graph.CaptureRun(fixture.FullName, default, fixture.FullName)();
            Assert.Equal("independent writer", File.ReadAllText(output));
        }
        finally { fixture.Delete(recursive: true); }
    }

    [Fact]
    public void CollapseRejectsEagerMetadataReadThatWouldMissAnIndependentCopy()
    {
        var fixture = Directory.CreateTempSubdirectory("collapse-read-");
        try
        {
            var sample = fixture.CreateSubdirectory("sample");
            var middle = fixture.CreateSubdirectory("middle");
            var output = Path.Combine(fixture.FullName, "output", "evidence.txt");
            File.WriteAllText(Path.Combine(sample.FullName, "evidence.txt"), "independent writer");
            var graph = new WorkflowGraph();
            var set = graph.Add("set-attribute");
            var failure = graph.Add("rename"); // No Files input: Set Attribute skips its Value dependency.
            var writer = graph.Add("copy");
            writer.Value = middle.FullName;
            var writerInput = graph.Add("goto");
            writerInput.Value = sample.FullName;
            var middleInput = graph.Add("goto");
            middleInput.Value = middle.FullName;
            var metadata = graph.Add("read-property");
            metadata.Value = "System.FileName";
            var reader = graph.Add("copy");
            reader.Value = Path.GetDirectoryName(output)!;
            Assert.True(graph.Connect(failure.Output, set.Input));
            Assert.True(graph.Connect(metadata.OutputPort("attribute")!, set.ValuePort));
            Assert.True(graph.Connect(writerInput.Output, writer.Input));
            Assert.True(graph.Connect(middleInput.Output, metadata.Input));
            Assert.True(graph.Connect(metadata.Output, reader.Input));

            var nodes = graph.Nodes.ToArray();
            var links = graph.Links.ToArray();
            var error = Assert.Throws<InvalidDataException>(() => graph.Collapse([set]));
            Assert.Contains("execution order", error.Message);
            Assert.Equal(nodes, graph.Nodes.ToArray());
            Assert.Equal(links, graph.Links.ToArray());
            Assert.False(File.Exists(output));
            Assert.Empty(middle.GetFiles());

            graph.CaptureRun(fixture.FullName, default, fixture.FullName)();
            Assert.Equal("independent writer", File.ReadAllText(output));
        }
        finally { fixture.Delete(recursive: true); }
    }
}
