using System.IO;

namespace NodeDir.Desktop.Tests;

public sealed class SubnetParameterNameTests
{
    [Fact]
    public void OrdinaryNestedPromotionOnlyRenamesTheNewInput()
    {
        var folder = Directory.CreateTempSubdirectory("promoted-subnet-");
        try
        {
            var (_, parent, subnet, child) = CreateNestedSubnet(3);
            parent.Promote(subnet, child.Nodes[0].InputPort("value")!);
            parent.Promote(subnet, child.Nodes[1].InputPort("value")!, "lEfT 2 (reserved)");
            var existing = Inputs(child);

            parent.Promote(subnet, child.Nodes[2].InputPort("value")!);

            var path = Path.Combine(folder.FullName, "export.ndir");
            MainWindow.ExportSubnet(path, subnet, folder.FullName);
            var reopened = Assert.Single(ProjectFile.Load(path).Graph.Nodes).Network!;
            var inputs = Inputs(reopened);
            Assert.Equal(existing, inputs.Take(2));
            Assert.Equal("LEFT 3", inputs[2].Label);
            Assert.Equal("LEFT 3", inputs[2].Parameter!.Label);
            Assert.Equal(3, inputs.Select(port => port.Id).Distinct().Count());
            Assert.Equal(3, reopened.Links.Count);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("lE!Ft (second)")]
    [InlineData("(ignored)")]
    public void InvalidExplicitNestedPromotionLeavesTheInterfaceUnchanged(string label)
    {
        var (_, parent, subnet, child) = CreateNestedSubnet(2);
        parent.Promote(subnet, child.Nodes[0].InputPort("value")!);
        var inputs = Inputs(child);
        var target = child.Nodes[1].InputPort("value")!;

        var error = Assert.Throws<InvalidDataException>(() => parent.Promote(subnet, target, label));

        Assert.Contains("empty or duplicate CLI parameter name", error.Message);
        Assert.Equal(inputs, Inputs(child));
        Assert.Single(subnet.Fields);
        Assert.Single(child.Links);
        Assert.True(target.IsEditable);
    }

    [Fact]
    public void LegacyNestedNamesCanSaveAsAProjectButCannotReplaceAStandaloneExport()
    {
        var folder = Directory.CreateTempSubdirectory("legacy-subnet-");
        try
        {
            var (root, parent, subnet, child) = CreateNestedSubnet(1);
            child.AddBoundary(GraphPorts.Input, "Left", PortType.String, default);
            child.AddBoundary(GraphPorts.Input, "lE!Ft (legacy)", PortType.String, default);
            parent.RefreshSubnet(subnet);
            var projectPath = Path.Combine(folder.FullName, "project.ndir");
            ProjectFile.Save(projectPath, root, new());
            var reopenedWrapper = Assert.Single(ProjectFile.Load(projectPath).Graph.Nodes);
            var reopened = Assert.Single(reopenedWrapper.Network!.Nodes);
            Assert.Equal(Inputs(child), Inputs(reopened.Network!));

            // The wrapper itself exposes no Inputs: deeper legacy labels aren't its CLI interface.
            var exportPath = Path.Combine(folder.FullName, "export.ndir");
            MainWindow.ExportSubnet(exportPath, reopenedWrapper, folder.FullName);
            var previousExport = File.ReadAllBytes(exportPath);
            var error = Assert.Throws<InvalidDataException>(() => MainWindow.ExportSubnet(exportPath, reopened, folder.FullName));
            Assert.Contains("Input 'lE!Ft (legacy)' has an empty or duplicate CLI parameter name.", error.Message);
            Assert.Equal(previousExport, File.ReadAllBytes(exportPath));
        }
        finally { folder.Delete(recursive: true); }
    }

    private static (WorkflowGraph Root, WorkflowGraph Parent, NodeCard Subnet, WorkflowGraph Child) CreateNestedSubnet(int count)
    {
        var root = new WorkflowGraph();
        var wrapper = root.Collapse(Enumerable.Range(0, count).Select(_ => root.Add("concat")).ToArray());
        var parent = wrapper.Network!;
        var subnet = parent.Collapse(parent.Nodes.ToArray());
        return (root, parent, subnet, subnet.Network!);
    }

    private static BoundaryPort[] Inputs(WorkflowGraph graph) => graph.Nodes.Where(node => node.Definition.Id == GraphPorts.Input)
        .Select(node => node.Boundary!).ToArray();
}
