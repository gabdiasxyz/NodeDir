using System.IO;

namespace NodeDir.Desktop.Tests;

public sealed class CollapseFilesystemReadTests
{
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
