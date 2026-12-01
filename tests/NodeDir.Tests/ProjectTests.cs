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

    private sealed class ProjectDirectory : IDisposable
    {
        public DirectoryInfo Folder { get; } = Directory.CreateTempSubdirectory();
        public void Dispose() => Folder.Delete(recursive: true);
    }
}
