using NodeDir.Core;
using Xunit;

namespace NodeDir.Tests;

public sealed class PropertyPortPersistenceTests
{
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
}