using System.Globalization;
using NodeDir.Core;
using Xunit;

namespace NodeDir.Tests;

public sealed class ValueTests
{
    private static string Folder => Path.GetTempPath();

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

    [Theory]
    [InlineData("subtract", "1.2", "0.3", "0.9")]
    [InlineData("multiply", "2.5", "2", "5")]
    [InlineData("divide", "3", "2", "1.5")]
    [InlineData("floor", "-1.2", null, "-2")]
    [InlineData("and", "true", "false", "false")]
    [InlineData("or", "true", "false", "true")]
    [InlineData("not", "true", null, "false")]
    [InlineData("min", "-2.5", "1.25", "-2.5")]
    [InlineData("min", "1.25", "-2.5", "-2.5")]
    [InlineData("max", "-2.5", "1.25", "1.25")]
    [InlineData("max", "1.25", "-2.5", "1.25")]
    [InlineData("modulo", "5.75", "2.5", "0.75")]
    [InlineData("modulo", "-5.75", "2.5", "-0.75")]
    [InlineData("modulo", "5.75", "-2.5", "0.75")]
    [InlineData("modulo", "-5.75", "-2.5", "-0.75")]
    [InlineData("abs", "-2.5", null, "2.5")]
    [InlineData("abs", "2.5", null, "2.5")]
    [InlineData("abs", "0", null, "0")]
    public void OperatorsEvaluateScalarLiterals(string kind, string left, string? right, string expected)
    {
        var graph = new GraphData([Operator(kind, left, right)], []);
        var result = WorkflowRunner.Run(graph, Folder, Folder)[0];
        Assert.Null(result.Error);
        Assert.Equal(expected, result.Scalar);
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
    public void ModuloReportsDivisionByZeroForScalars()
    {
        var folder = Path.GetTempPath();
        var graph = new GraphData([Operator("modulo", "5.75", "0")], []);
        var result = WorkflowRunner.Preview(graph, folder, folder)[0];
        Assert.Equal("Cannot divide by zero.", result.Error);
        Assert.Null(result.Scalar);
    }

    [Theory]
    [InlineData("min", "1.5", "-2", "1.5")]
    [InlineData("max", "1.5", "1.5", "4")]
    [InlineData("modulo", "1.5", "-0.5", "1")]
    [InlineData("abs", null, "2", "4")]
    public void TransformsNumberSeriesWithoutChangingRowSources(string id, string? right, string expectedA, string expectedB)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var (graph, a, b) = SeriesGraph(folder.FullName, id, right);
            var result = WorkflowRunner.Preview(graph, folder.FullName, folder.FullName)[4];
            Assert.Null(result.Error);
            Assert.Equal([new ValueRow(a, decimal.Parse(expectedA, CultureInfo.InvariantCulture)),
                new ValueRow(b, decimal.Parse(expectedB, CultureInfo.InvariantCulture))], result.Series!.Rows);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void ModuloReportsTheSourceFileWhenAZeroDivisorAffectsASeriesRow()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var (graph, _, _) = SeriesGraph(folder.FullName, "modulo", "0");
            var result = WorkflowRunner.Preview(graph, folder.FullName, folder.FullName)[4];
            Assert.Equal("'a.txt': Cannot divide by zero.", result.Error);
            Assert.Null(result.Series);
        }
        finally { folder.Delete(recursive: true); }
    }

    private static SavedNode Operator(string id, string value, string? right)
    {
        var parameters = new Dictionary<string, string> { ["value"] = value };
        if (right is not null)
            parameters.Add("right", right);
        return new(id, 0, 0, parameters);
    }

    private static (GraphData Graph, string A, string B) SeriesGraph(string folder, string id, string? right)
    {
        var a = Path.Combine(folder, "a.txt");
        var b = Path.Combine(folder, "b.txt");
        File.WriteAllBytes(a, new byte[1]);
        File.WriteAllBytes(b, new byte[7]);
        return (new GraphData([
            new("goto", 0, 0, new() { ["value"] = folder }),
            new("sort", 0, 0, new() { ["value"] = "System.FileName", ["descending"] = "false" }),
            new("read-property", 0, 0, new() { ["value"] = "System.Size", ["attribute"] = "Bytes" }),
            Operator("subtract", "0", "3"),
            Operator(id, "0", right)
        ], [new(0, 1, "files", "files"), new(1, 2, "files", "files"),
            new(2, 3, "attribute", "value"), new(3, 4, "value", "value")]), a, b);
    }
}
