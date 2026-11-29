using NodeDir.Core;
using Xunit;

namespace NodeDir.Tests;

public sealed class ValueTests
{
    private static string Folder => Path.GetTempPath();

    [Theory]
    [InlineData("Name")]
    [InlineData("Extension")]
    [InlineData("Path")]
    public void AttributeNamesHaveNoImplicitValuesButCanBeAssignedAndRemoved(string name)
    {
        var folder = Directory.CreateTempSubdirectory();
        var file = Path.Combine(folder.FullName, "photo.png");
        try
        {
            File.WriteAllText(file, "photo");
            var graph = new GraphData([
                new("goto", 0, 0, new() { ["value"] = folder.FullName }),
                new("read-attribute", 0, 0, new() { ["attribute"] = name, ["type"] = "String" }),
                new("split", 0, 0, new() { ["value"] = $"{name} == custom" }),
                new("set-attribute", 0, 0, new() { ["attribute"] = name, ["type"] = "String", ["value"] = "custom" }),
                new("remove-attribute", 0, 0, new() { ["attribute"] = name })
            ], [new(0, 1, "files", "files"), new(0, 2, "files", "files"), new(0, 3, "files", "files"), new(3, 4, "files", "files")]);
            var results = WorkflowRunner.Preview(graph, folder.FullName, folder.FullName);
            Assert.Empty(results[0].AttributesFor(file));
            Assert.Null(Assert.Single(results[1].Ports["attribute"].Series!.Rows, row => row.SourcePath == file).Value);
            Assert.Contains("Unknown file attribute", results[2].Error);
            Assert.Equal("custom", Assert.Single(results[3].AttributesFor(file)).Value);
            Assert.Empty(results[4].AttributesFor(file));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void AddUsesInvariantDecimalNumberAcrossAWire()
    {
        var number = Enum.Parse<PortType>("Number");
        var graph = new GraphData([
            new("variable", 0, 0, new() { ["value"] = "0.1" }, number),
            new("add", 0, 0, new() { ["value"] = "0", ["right"] = "0.2" })
        ], [new(0, 1, "value", "value")]);
        Assert.Equal("0.3", WorkflowRunner.Preview(graph, Folder, Folder)[1].Scalar);
        Assert.False(Enum.TryParse<PortType>("Integer", out _));
    }

    [Fact]
    public void ReadPropertyFeedsAnOperatorAndSetAssociatesBySourceNotPosition()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            File.WriteAllText(Path.Combine(folder.FullName, "a.png"), "a");
            File.WriteAllText(Path.Combine(folder.FullName, "b.txt"), "b");
            var graph = new GraphData([
                new("goto", 0, 0, new() { ["value"] = folder.FullName }),
                new("sort", 0, 0, new() { ["value"] = "System.FileName", ["descending"] = "true" }),
                new("read-property", 0, 0, new() { ["value"] = "System.FileExtension", ["attribute"] = "Extension" }),
                new("concat", 0, 0, new() { ["value"] = "prefix", ["right"] = "" }),
                new("set-attribute", 0, 0, new() { ["attribute"] = "Tag", ["type"] = "String", ["value"] = "default" }),
                new("split", 0, 0, new() { ["value"] = "Tag == prefix.png" })
            ], [new(0, 1, "files", "files"), new(0, 2, "files", "files"), new(2, 3, "attribute", "right"),
                new(1, 4, "files", "files"), new(3, 4, "value", "value"), new(4, 5, "files", "files")]);
            var results = WorkflowRunner.Preview(graph, folder.FullName, folder.FullName);
            Assert.Null(results[5].Error);
            Assert.Equal(["a.png"], results[5].Files.Select(Path.GetFileName));
            Assert.Equal(["b.txt"], results[5].Ports["unmatched"].Files.Select(Path.GetFileName));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("subtract", "1.2", "0.3", "0.9")]
    [InlineData("multiply", "2.5", "2", "5")]
    [InlineData("divide", "3", "2", "1.5")]
    [InlineData("floor", "-1.2", null, "-2")]
    [InlineData("and", "true", "false", "false")]
    [InlineData("or", "true", "false", "true")]
    [InlineData("not", "true", null, "false")]
    public void OperatorsEvaluateScalarLiterals(string kind, string left, string? right, string expected)
    {
        var parameters = new Dictionary<string, string> { ["value"] = left };
        if (right is not null)
            parameters.Add("right", right);
        var graph = new GraphData([new(kind, 0, 0, parameters)], []);
        Assert.Equal(expected, WorkflowRunner.Run(graph, Folder, Folder)[0].Scalar);
    }

    [Fact]
    public void RegexCapturesMonthAndConvertChangesThePortType()
    {
        var graph = new GraphData([
            new("regex", 0, 0, new() { ["value"] = "2026-12-24T00:00:00Z", ["pattern"] = @"^\d{4}-(\d{2})-", ["group"] = "1" }),
            new("convert", 0, 0, new() { ["input-type"] = "String", ["output-type"] = "Number", ["value"] = "" }),
            new("divide", 0, 0, new() { ["value"] = "", ["right"] = "5" })
        ], [new(0, 1, "value", "value"), new(1, 2, "value", "value")]);
        var results = WorkflowRunner.Preview(graph, Folder, Folder);
        Assert.Equal("2.4", results[2].Scalar);
        graph.Nodes[0].Parameters["value"] = "no date";
        Assert.Contains("No matching", WorkflowRunner.Preview(graph, Folder, Folder)[0].Error);
    }

    [Fact]
    public void RegexReportsTimeoutInsteadOfBlockingEvaluation()
    {
        var graph = new GraphData([
            new("regex", 0, 0, new() { ["value"] = new string('a', 40_000) + "!", ["pattern"] = "^(a+)+$", ["group"] = "0" })
        ], []);
        Assert.Contains("took too long", WorkflowRunner.Preview(graph, Folder, Folder)[0].Error);
    }

    [Fact]
    public void SelectRangeRejectsAFractionalNumberWireWithoutTruncating()
    {
        var graph = new GraphData([
            new("variable", 0, 0, new() { ["value"] = "1.5" }, PortType.Number),
            new("select-range", 0, 0, new() { ["value"] = "0", ["end"] = "2" })
        ], [new(0, 1, "value", "value")]);
        Assert.Contains("zero-based indices", WorkflowRunner.Preview(graph, Folder, Folder)[1].Error);
    }

    [Fact]
    public void ReadPropertyDerivesNumberFromTheWindowsDeclarationAndPublishesBothOutputs()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(folder.FullName, "a.txt");
            File.WriteAllBytes(path, [1, 2, 3]);
            var graph = new GraphData([
                new("goto", 0, 0, new() { ["value"] = folder.FullName }),
                new("read-property", 0, 0, new() { ["value"] = "System.Size", ["attribute"] = "Bytes" }),
                new("add", 0, 0, new() { ["value"] = "0", ["right"] = "0.5" })
            ], [new(0, 1, "files", "files"), new(1, 2, "attribute", "value")]);
            Assert.Equal(PortType.Number, GraphPorts.Outputs(graph.Nodes[1]).Single(p => p.Id == "attribute").Type);
            var results = WorkflowRunner.Preview(graph, folder.FullName, folder.FullName);
            Assert.Equal("3", results[1].AttributesFor(path).Single(a => a.Key == "Bytes").Value);
            Assert.Equal(new ValueRow(path, 3.5m), Assert.Single(results[2].Series!.Rows));

            graph.Nodes[1].Parameters["value"] = "System.DateModified";
            Assert.Equal(PortType.String, GraphPorts.Outputs(graph.Nodes[1]).Single(p => p.Id == "attribute").Type);
            results = WorkflowRunner.Preview(new(graph.Nodes[..2], graph.Links[..1]), folder.FullName, folder.FullName);
            var iso = Assert.IsType<string>(Assert.Single(results[1].Ports["attribute"].Series!.Rows).Value);
            Assert.True(DateTime.TryParseExact(iso, "O", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind, out _));
        }
        finally { folder.Delete(recursive: true); }
    }
}
