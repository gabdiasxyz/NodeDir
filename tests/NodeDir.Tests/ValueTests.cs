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
    [InlineData("compare", "1.0", "1", "true")]
    [InlineData("compare", "2", "1", "true", "Number", "InputA != InputB")]
    [InlineData("compare", "1", "2", "true", "Number", "InputA < InputB")]
    [InlineData("compare", "2", "2", "true", "Number", "InputA <= InputB")]
    [InlineData("compare", "2", "1", "true", "Number", "InputA > InputB")]
    [InlineData("compare", "1", "2", "false", "Number", "InputA >= InputB")]
    [InlineData("compare", "ALPHA", "alpha", "true", "String", "InputA == InputB")]
    [InlineData("compare", "3", "3", "true", "Number", "InputA==InputB")]
    [InlineData("compare", "false", "true", "true", "Boolean", "InputA < InputB")]
    [InlineData("compare", "false", "true", "true", "Boolean", "!InputA == InputB")]
    [InlineData("compare", "0.5", "unused", "true", "Number", "InputA!=1")]
    [InlineData("compare", "other", "extension", "false", "String", "InputB != 'Extension'")]
    [InlineData("compare", "ignored", "a == b", "true", "String", "InputB == \"a == b\"")]
    [InlineData("compare", "unused", "unused", "true", "Number", "-1.5e1 <= +2")]
    [InlineData("compare", "unused", "unused", "true", "Number", "!false == true")]
    public void OperatorsEvaluateScalarLiterals(string kind, string left, string? right, string expected,
        string? compareType = null, string? condition = null)
    {
        var node = Operator(kind, left, right);
        if (compareType is not null)
        {
            node.Parameters["type"] = compareType;
            node.Parameters["condition"] = condition!;
        }
        var graph = new GraphData([node], []);
        var result = WorkflowRunner.Run(graph, Folder, Folder)[0];
        Assert.Null(result.Error);
        Assert.Equal(expected, result.Scalar);
    }

    [Theory]
    [InlineData("String", "text")]
    [InlineData("Boolean", "false")]
    public void CompareReportsExactPreviewErrorForMismatchedTypes(string type, string value)
    {
        var node = Operator("compare", value, value);
        node.Parameters["type"] = type;
        node.Parameters["condition"] = "InputA != 1";
        var preview = WorkflowRunner.Preview(new([node], []), Folder, Folder)[0];
        Assert.Equal("Unmatching types", preview.Error);
        Assert.Null(preview.Scalar);
    }

    [Fact]
    public void CompareIgnoresAFailedNumberWireWhenOnlyInputAIsReferenced()
    {
        var node = Operator("compare", "2", "0");
        node.Parameters["condition"] = "InputA != 1";
        var graph = new GraphData([node, new("variable", 0, 0, new() { ["value"] = "not a number" }, PortType.Number)],
            [new(1, 0, "value", "right")]);
        var preview = WorkflowRunner.Preview(graph, Folder, Folder);
        Assert.NotNull(preview[1].Error);
        Assert.Null(preview[0].Error);
        Assert.Equal("true", preview[0].Scalar);
    }

    [Theory]
    [InlineData("InputA = InputB")]
    [InlineData("InputA == InputB || true")]
    [InlineData("Unknown == 0")]
    [InlineData("InputA == 'unterminated")]
    public void CompareRejectsUnsupportedConditionSyntax(string condition)
    {
        var node = Operator("compare", "2", "1");
        node.Parameters["condition"] = condition;
        var result = WorkflowRunner.Preview(new([node], []), Folder, Folder)[0];
        Assert.StartsWith("Use OPERAND OPERATOR OPERAND.", result.Error);
        Assert.Null(result.Scalar);
    }

    [Fact]
    public void CompareReadsAConditionInsteadOfAnOperatorIndex()
    {
        var node = Operator("compare", "2", "1");
        node.Parameters["condition"] = "InputA > InputB";
        var result = WorkflowRunner.Preview(new([node], []), Folder, Folder)[0];
        Assert.Null(result.Error);
        Assert.Equal("true", result.Scalar);
    }

    [Fact]
    public void CompareBroadcastsAScalarWithoutChangingSeriesRowSources()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var (graph, a, b) = SeriesGraph(folder.FullName, "compare", "0");
            graph.Nodes[4].Parameters["condition"] = "InputA > 0";
            var result = WorkflowRunner.Preview(graph, folder.FullName, folder.FullName)[4];
            Assert.Equal([new ValueRow(a, false), new ValueRow(b, true)], result.Series!.Rows);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void CompareUsesInputASeriesForProvenanceWhenTheConditionStartsWithInputB()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var left = folder.CreateSubdirectory("left");
            var right = folder.CreateSubdirectory("right");
            var leftFile = Path.Combine(left.FullName, "a.txt");
            File.WriteAllBytes(leftFile, new byte[2]);
            File.WriteAllBytes(Path.Combine(right.FullName, "b.txt"), new byte[1]);
            var graph = new GraphData([
                new("goto", 0, 0, new() { ["value"] = left.FullName }),
                new("read-property", 0, 0, new() { ["value"] = "System.Size", ["attribute"] = "A" }),
                new("goto", 0, 0, new() { ["value"] = right.FullName }),
                new("read-property", 0, 0, new() { ["value"] = "System.Size", ["attribute"] = "B" }),
                new("compare", 0, 0, new() { ["value"] = "0", ["right"] = "0", ["condition"] = "InputB < InputA" })
            ], [new(0, 1, "files", "files"), new(2, 3, "files", "files"),
                new(1, 4, "attribute", "value"), new(3, 4, "attribute", "right")]);
            var result = WorkflowRunner.Preview(graph, folder.FullName, folder.FullName)[4];
            Assert.Equal(new ValueRow(leftFile, true), Assert.Single(result.Series!.Rows));
        }
        finally { folder.Delete(recursive: true); }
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
