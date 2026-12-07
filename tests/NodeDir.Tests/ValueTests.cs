using System.Globalization;
using NodeDir.Core;
using Xunit;

namespace NodeDir.Tests;

public sealed class ValueTests
{
    private static string Folder => Path.GetTempPath();

    [Theory]
    [InlineData("TEXT", "Text")]
    [InlineData("JSON SCHEMA (DRAFT 2020-12)", "JsonSchemaDraft202012")]
    [InlineData("fileURLValue_name À", "FileUrlValueName")]
    public void ParameterReferenceNamesUseAsciiWordBoundaries(string label, string expected) =>
        Assert.Equal(expected, ParameterReferences.Name(label));

    [Fact]
    public void SavedCompareUsesOnlyConditionOperandsAndTheirTemplateDependencies()
    {
        using var folder = new PredicateFixture();
        var graph = new GraphData([new("variable", 0, 0, new() { ["value"] = "{{InputB}}" }),
            new("compare", 0, 0, new() { ["value"] = "{InputB}", ["right"] = "dormant", ["type"] = "String",
                ["condition"] = "InputA == '{InputB}'" })], [new(0, 1, "value", "right")]);
        var path = Path.Combine(folder.Path, "recipe.ndir");
        ProjectFile.Save(path, graph, new(), folder.Path);
        var saved = ProjectFile.Load(path);
        Assert.Equal("true", WorkflowRunner.Preview(saved.Graph, saved.Folder, saved.Folder)[1].Scalar);
        Assert.Equal("true", WorkflowRunner.Run(saved.Graph, saved.Folder, saved.Folder)[1].Scalar);
    }

    [Theory]
    [InlineData("{Left}", "b", "cannot reference itself")]
    [InlineData("{Right}", "{Left}", "Circular parameter reference")]
    public void StringParametersDiagnoseReferenceLoops(string left, string right, string diagnostic)
    {
        var graph = new GraphData([new("concat", 0, 0, new() { ["value"] = left, ["right"] = right })], []);
        Assert.Contains(diagnostic, WorkflowRunner.Preview(graph, Folder, Folder)[0].Error);
        Assert.Contains(diagnostic, WorkflowRunner.Run(graph, Folder, Folder)[0].Error);
    }

    [Fact]
    public void ScalarVariableFormatsSequenceMasksWithoutInterpretingEscapes()
    {
        var graph = new GraphData([new("variable", 0, 0, new() { ["value"] = "{#}/{###}/{{###}}" })], []);
        Assert.Equal("0/000/{###}", WorkflowRunner.Preview(graph, Folder, Folder)[0].Scalar);
        Assert.Equal("0/000/{###}", WorkflowRunner.Run(graph, Folder, Folder)[0].Scalar);
    }

    [Fact]
    public void StringParametersPreserveNestedJsonAndAllowReferencesInsideStrings()
    {
        const string json = "{\"outer\":{\"text\":\"{Right} {{literal}} {Unknown} {###}\"}}";
        var graph = new GraphData([new("concat", 0, 0, new() { ["value"] = json, ["right"] = "hello" })], []);
        const string expected = "{\"outer\":{\"text\":\"hello {literal} {Unknown} 000\"}}hello";
        Assert.Equal(expected, WorkflowRunner.Preview(graph, Folder, Folder)[0].Scalar);
        Assert.Equal(expected, WorkflowRunner.Run(graph, Folder, Folder)[0].Scalar);
    }

    [Fact]
    public void EditJsonPreservesNestedClosingsAfterUnquotedParameterReference()
    {
        using var folder = new PredicateFixture();
        File.WriteAllText(Path.Combine(folder.Path, "input.json"), "{\"123\":null}");
        var graph = new GraphData([
            new("goto", 0, 0, new() { ["value"] = "." }),
            new("edit-json", 0, 0, new() { ["field"] = "123", ["value"] = "{\"outer\":{\"x\":{FieldRootKeyOrJsonPointer}}}" })],
            [new(0, 1, "files", "files")]);
        foreach (var result in new[] { WorkflowRunner.Preview(graph, folder.Path, folder.Path)[1],
            WorkflowRunner.Run(graph, folder.Path, folder.Path)[1] })
        {
            Assert.Null(result.Error);
            Assert.Equal("{\"123\":{\"outer\":{\"x\":123}}}", Assert.Single(result.Ports["text"].Series!.Rows).Value);
        }
    }

    [Fact]
    public void RegexReplacementKeepsNativeCapturesQuantifiersAndInsertedTextLiteral()
    {
        var graph = new GraphData([new("regex-replace", 0, 0, new() { ["value"] = "AA", ["pattern"] = "(?<Text>A{2})",
            ["replacement"] = "${Text}:{Pattern}:{{###}}" })], []);
        const string expected = "AA:(?<Text>A{2}):{###}";
        Assert.Equal(expected, WorkflowRunner.Preview(graph, Folder, Folder)[0].Scalar);
        Assert.Equal(expected, WorkflowRunner.Run(graph, Folder, Folder)[0].Scalar);
    }

    [Fact]
    public void RegexQuantifierAndCaptureClosingsAreNotBraceEscapes()
    {
        var graph = new GraphData([new("regex-replace", 0, 0, new() { ["value"] = "AA}", ["pattern"] = "(?<A_Name>A{2,3}})",
            ["replacement"] = "${A_Name}}" })], []);
        Assert.Equal("AA}}", WorkflowRunner.Preview(graph, Folder, Folder)[0].Scalar);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("1")]
    public void ForLoopOnlyResolvesSavedValueWhenItHasIterations(string count)
    {
        var loop = Guid.NewGuid();
        var graph = new GraphData([
            new("for-loop-in", 0, 0, new() { ["value"] = "{Value}", ["iterations"] = count }, LoopId: loop),
            new("for-loop-metadata", 0, 0, new(), LoopId: loop),
            new("for-loop-out", 0, 0, new(), LoopId: loop)], [new(0, 2, "item", "result")]);
        foreach (var result in new[] { WorkflowRunner.Preview(graph, Folder, Folder)[2], WorkflowRunner.Run(graph, Folder, Folder)[2] })
        {
            if (count == "0")
                Assert.Null(result.Error);
            else
                Assert.Contains("cannot reference itself", result.Error);
            Assert.Empty(result.Iterations);
        }
    }

    private sealed class PredicateFixture : IDisposable
    {
        private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory();
        public string Path => _folder.FullName;
        public void Dispose() => _folder.Delete(recursive: true);
    }

    private static SavedNode LoadConditionTemplate(string id)
    {
        using var stream = typeof(SubnetTemplate).Assembly.GetManifestResourceStream($"NodeDir.{id}.ndir");
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream);
        return ProjectFile.Parse(reader.ReadToEnd()).Graph.Nodes.Single();
    }

    [Theory]
    [InlineData("is-blank", "", "true")]
    [InlineData("is-blank", " \t\u000d\n", "true")]
    [InlineData("is-blank", " x ", "false")]
    public void EditableIsBlankTemplateMatchesEmptyAndWhitespaceOnly(string template, string text, string expected)
    {
        var node = LoadConditionTemplate(template);
        var graph = new GraphData([node with { Parameters = new() { ["text"] = text } }], []);
        Assert.Equal(expected, WorkflowRunner.Preview(graph, Folder, Folder)[0].Scalar);
    }

    [Theory]
    [InlineData("contains", "search", "a.b", "A.B", "true")]
    [InlineData("contains", "search", "a.b", "axb", "false")]
    [InlineData("starts-with", "search", "a[", "A[bc", "true")]
    [InlineData("starts-with", "search", "a[", "xA[", "false")]
    [InlineData("ends-with", "search", ".txt", "FILE.TXT", "true")]
    [InlineData("ends-with", "search", ".txt", "file.txt\n", "false")]
    [InlineData("regex-match", "pattern", "^a*", "bbb", "true")]
    [InlineData("regex-match", "pattern", "^a+$", "bbb", "false")]
    [InlineData("regex-match", "pattern", "[", "bbb", null)]
    public void TextPredicatesReturnBooleanInsteadOfACapture(string kind, string setting, string query, string text, string? expected)
    {
        var graph = new GraphData([new(kind, 0, 0, new() { ["value"] = text, [setting] = query })], []);
        foreach (var result in new[] { WorkflowRunner.Preview(graph, Folder, Folder)[0], WorkflowRunner.Run(graph, Folder, Folder)[0] })
        {
            Assert.Equal(expected, result.Scalar);
            if (expected is null)
                Assert.Contains("Invalid regular expression", result.Error);
            else
                Assert.Null(result.Error);
        }
    }

    [Theory]
    [InlineData("is-string", PortType.String, "123", "true")]
    [InlineData("is-string", PortType.Number, "123", "false")]
    [InlineData("is-string", PortType.Boolean, "true", "false")]
    [InlineData("is-number", PortType.String, "123", "false")]
    [InlineData("is-number", PortType.Number, "123", "true")]
    [InlineData("is-number", PortType.Boolean, "true", "false")]
    [InlineData("is-bool", PortType.String, "true", "false")]
    [InlineData("is-bool", PortType.Number, "1", "false")]
    [InlineData("is-bool", PortType.Boolean, "true", "true")]
    public void TypeChecksUseTheConnectedPortRatherThanParsingText(string kind, PortType type, string value, string expected)
    {
        var graph = new GraphData([
            new("variable", 0, 0, new() { ["value"] = value }, type),
            new(kind, 0, 0, new() { ["value"] = "literal" }),
            new("not", 0, 0, new() { ["value"] = "false" })
        ], [new(0, 1, "value", "value"), new(1, 2, "value", "value")]);
        graph.Validate();
        foreach (var results in new[] { WorkflowRunner.Preview(graph, Folder, Folder), WorkflowRunner.Run(graph, Folder, Folder) })
        {
            Assert.Null(results[1].Error);
            Assert.Equal(expected, results[1].Scalar);
            Assert.Equal(expected == "true" ? "false" : "true", results[2].Scalar);
        }
    }

    [Theory]
    [InlineData("replace-match", "find", "a.b", "$1\n", "a.b\u000d\nA.B axb a.b", "$1\n\u000d\nA.B axb $1\n", null)]
    [InlineData("replace-match", "find", "x", "", "xxx", "", null)]
    [InlineData("replace-match", "find", "", "x", "text", null, "nonempty text")]
    [InlineData("regex-replace", "pattern", "(?m)^(\\w+): (\\w+)$", "$2=$1", "a: b\nc: d", "b=a\nd=c", null)]
    [InlineData("regex-replace", "pattern", "^missing$", "x", "text", "text", null)]
    [InlineData("regex-replace", "pattern", "[", "x", "text", null, "Invalid regular expression")]
    public void TextSubstitutionsUseOnlyTheirOwnReplacementSyntax(string kind, string key, string query,
        string replacement, string text, string? expected, string? error)
    {
        var graph = new GraphData([new(kind, 0, 0, new() { ["value"] = text, [key] = query, ["replacement"] = replacement })], []);
        var result = WorkflowRunner.Preview(graph, Folder, Folder)[0];
        Assert.Equal(expected, result.Scalar);
        if (error is null)
            Assert.Null(result.Error);
        else
            Assert.Contains(error, result.Error);
    }

    [Fact]
    public void RegexReplaceReportsAStandardRegexTimeout()
    {
        var graph = new GraphData([new("regex-replace", 0, 0, new() { ["value"] = new string('a', 50000) + "!",
            ["pattern"] = @"\A(a+)+\z", ["replacement"] = "" })], []);
        Assert.Contains("took too long to match", WorkflowRunner.Preview(graph, Folder, Folder)[0].Error);
    }

    [Theory]
    [InlineData("prepend-text", "Body\n", "Head\u000d\n", "Head\u000d\nBody\n")]
    [InlineData("append-text", "Body\n", "Tail\u000d\n", "Body\nTail\u000d\n")]
    [InlineData("trim-whitespace", " \tA \u000d\n B\n\t ", null, "A \u000d\n B")]
    [InlineData("trim-whitespace", " \t\n", null, "")]
    public void EditableTextTemplatesKeepInteriorWhitespace(string template, string text, string? extra, string expected)
    {
        var node = LoadConditionTemplate(template);
        var parameters = new Dictionary<string, string> { ["text"] = text };
        if (extra is not null)
            parameters.Add("extra", extra);
        var graph = new GraphData([node with { Parameters = parameters }], []);
        Assert.Equal(expected, WorkflowRunner.Preview(graph, Folder, Folder)[0].Scalar);
    }

    [Fact]
    public void RegexMatchReportsAStandardRegexTimeout()
    {
        var graph = new GraphData([new("regex-match", 0, 0, new() { ["value"] = new string('a', 50000) + "!", ["pattern"] = @"\A(a+)+\z" })], []);
        Assert.Contains("took too long to match", WorkflowRunner.Preview(graph, Folder, Folder)[0].Error);
    }

    [Theory]
    [InlineData("", "false", "true")]
    [InlineData("true", "true", "true")]
    [InlineData("false", "false", "false")]
    [InlineData("true,?", "true", null)]
    [InlineData("false,?", null, "false")]
    [InlineData("?", null, null)]
    public void BooleanReductionsDistinguishMissingFromFalse(string flags, string? any, string? all)
    {
        using var folder = new PredicateFixture();
        var nodes = new List<SavedNode>();
        var links = new List<SavedLink>();
        int Add(string kind, Dictionary<string, string> parameters)
        {
            nodes.Add(new(kind, 0, 0, parameters));
            return nodes.Count - 1;
        }
        var values = flags.Length == 0 ? new[] { "?" } : flags.Split(',');
        var last = -1;
        for (var i = 0; i < values.Length; i++)
        {
            var dir = Directory.CreateDirectory(Path.Combine(folder.Path, i.ToString(CultureInfo.InvariantCulture)));
            if (flags.Length > 0)
                File.WriteAllText(Path.Combine(dir.FullName, $"{i}.txt"), "");
            var file = Add("goto", new() { ["value"] = dir.FullName });
            if (values[i] != "?")
            {
                links.Add(new(file, file + 1, "files", "files"));
                file = Add("set-attribute", new() { ["attribute"] = "Flag", ["type"] = "Boolean", ["value"] = values[i] });
            }
            if (last >= 0)
            {
                var append = Add("file-set-operations", new());
                links.Add(new(last, append, "files", "files"));
                links.Add(new(file, append, "files", "files-b"));
                file = append;
            }
            last = file;
        }
        var read = Add("read-attribute", new() { ["attribute"] = "Flag", ["type"] = "Boolean" });
        var anyIndex = Add("any-true", new() { ["value"] = "false" });
        var allIndex = nodes.Count;
        nodes.Add(LoadConditionTemplate("all-true"));
        links.Add(new(last, read, "files", "files"));
        links.Add(new(read, anyIndex, "attribute", "value"));
        links.Add(new(read, allIndex, "attribute", "flags"));
        var results = WorkflowRunner.Preview(new([.. nodes], [.. links]), folder.Path, folder.Path);
        Assert.Equal(any, results[anyIndex].Scalar);
        Assert.Equal(all, results[allIndex].Scalar);
        if (any is null) Assert.Contains("missing Boolean value", results[anyIndex].Error);
        if (all is null) Assert.Contains("missing Boolean value", results[allIndex].Error);
    }

    [Fact]
    public void TypeCheckUsesTheConcreteSubnetPortWithoutParsingItsScalar()
    {
        var parameter = new NodeParameter("setting", "Setting", PortType.Number, "");
        var graph = new GraphData([
            new(GraphPorts.Subnet, 0, 0, new() { ["setting"] = "" }, Name: "Typed Boundary", Network: new([
                new(GraphPorts.Input, 0, 0, new(), Port: new("setting", "Setting", PortType.Number, parameter)),
                new("is-number", 0, 0, new() { ["value"] = "" }),
                new(GraphPorts.Output, 0, 0, new(), Port: new("result", "Result", PortType.Boolean))
            ], [new(0, 1, GraphPorts.Boundary, "value"), new(1, 2, "value", GraphPorts.Boundary)]))
        ], []);
        Assert.Equal("true", WorkflowRunner.Preview(graph, Folder, Folder)[0].Scalar);
    }

    [Theory]
    [InlineData("is-string", "true")]
    [InlineData("is-number", "false")]
    [InlineData("is-bool", "false")]
    public void TypeChecksTreatAnUnwiredLiteralAsString(string kind, string expected)
    {
        var graph = new GraphData([new(kind, 0, 0, new() { ["value"] = "true" })], []);
        Assert.Equal(expected, WorkflowRunner.Preview(graph, Folder, Folder)[0].Scalar);
    }

    [Theory]
    [InlineData("goto", "files", "is-string", "path")]
    [InlineData("group", "groups", "is-bool", "name")]
    public void TypeCheckRejectsFileFlowsDuringGraphValidation(string source, string output, string target, string value)
    {
        var graph = new GraphData([
            new(source, 0, 0, new() { ["value"] = value }),
            new(target, 0, 0, new() { ["value"] = "" })
        ], [new(0, 1, output, "value")]);
        (graph with { Links = [] }).Validate();
        Assert.Equal("The project contains an invalid connection.", Assert.Throws<InvalidDataException>(graph.Validate).Message);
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

    [Theory]
    [InlineData("0", "AbC", "abc")]
    [InlineData("1", "AbC", "ABC")]
    [InlineData("2", "shot12_take003 -4.5 ９", "12 003 4 5")]
    [InlineData("2", "no digits", "")]
    [InlineData("3", "  A\t B\u000d\nC\u00a0 ", "A B C")]
    public void FormatStringUsesTheWiredIndexBeforeTheLocalChoice(string index, string text, string expected)
    {
        var graph = new GraphData([
            new("variable", 0, 0, new() { ["value"] = index }, PortType.Number),
            new("format-string", 0, 0, new() { ["value"] = text, ["operation"] = "0" })
        ], [new(0, 1, "value", "operation")]);
        Assert.Equal(expected, WorkflowRunner.Run(graph, Folder, Folder)[1].Scalar);
        Assert.Equal(text.ToLowerInvariant(), WorkflowRunner.Preview(graph with { Links = [] }, Folder, Folder)[1].Scalar);
    }

    [Theory]
    [InlineData("4")]
    [InlineData("-1")]
    [InlineData("1.5")]
    public void FormatStringRejectsAnInvalidWiredOperation(string index)
    {
        var graph = new GraphData([
            new("variable", 0, 0, new() { ["value"] = index }, PortType.Number),
            new("format-string", 0, 0, new() { ["value"] = "example", ["operation"] = "0" })
        ], [new(0, 1, "value", "operation")]);
        Assert.Equal("OPERATION requires a whole-number index from 0 to 3.", WorkflowRunner.Preview(graph, Folder, Folder)[1].Error);
    }

    [Theory]
    [InlineData("abcdef", "1", "3", "bcd")]
    [InlineData("abcdef", "0", "5", "abcdef")]
    [InlineData("abcdef", "5", "5", "f")]
    [InlineData("a😀z", "1", "1", "😀")]
    public void TrimStringUsesInclusiveCharacterIndices(string text, string start, string end, string expected)
    {
        var graph = new GraphData([
            new("variable", 0, 0, new() { ["value"] = start }, PortType.Number),
            new("trim-string", 0, 0, new() { ["value"] = text, ["start"] = "0", ["end"] = end })
        ], [new(0, 1, "value", "start")]);
        var result = WorkflowRunner.Preview(graph, Folder, Folder)[1];
        Assert.Null(result.Error);
        Assert.Equal(expected, result.Scalar);
    }

    [Theory]
    [InlineData("abcdef", "-1", "3")]
    [InlineData("abcdef", "1.5", "3")]
    [InlineData("abcdef", "3", "1")]
    [InlineData("abcdef", "0", "6")]
    [InlineData("", "0", "0")]
    public void TrimStringRejectsInvalidRanges(string text, string start, string end)
    {
        var graph = new GraphData([new("trim-string", 0, 0, new()
            { ["value"] = text, ["start"] = start, ["end"] = end })], []);
        var result = WorkflowRunner.Run(graph, Folder, Folder)[0];
        Assert.Contains("index", result.Error);
        Assert.Null(result.Scalar);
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

    [Theory]
    [InlineData("0", "2", "4", "8", "14")]
    [InlineData("1", "2", "4", "8", "2")]
    [InlineData("2", "2", "4", "8", "8")]
    [InlineData("3", "-4", "2", "8", "2")]
    [InlineData("4", "8", "2", "4", "4")]
    [InlineData("4", "2", "", "5", "3.5")]
    [InlineData("4", "79228162514264337593543950335", "", "79228162514264337593543950335", "79228162514264337593543950335")]
    [InlineData("3", "79228162514264337593543950335", "", "79228162514264337593543950335", "79228162514264337593543950335")]
    [InlineData("4", "-79228162514264337593543950335", "", "79228162514264337593543950335", "0")]
    [InlineData("4", "1e-28", "", "1e-28", "1e-28")]
    [InlineData("0", "79228162514264337593543950335", "1", "-1", "79228162514264337593543950335")]
    [InlineData("0", "79228162514264337593543950335", "", "1", null)]
    [InlineData("0", "", "", "", null)]
    public void AggregateReducesARealNumericAttributeSeriesToAScalar(string operation, string a, string b, string c, string? expected)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var scores = new[] { a, b, c };
            var nodes = new List<SavedNode>();
            var links = new List<SavedLink>();
            var selections = new List<int>();
            for (var i = 0; i < scores.Length; i++)
            {
                var name = $"source{i}";
                File.WriteAllText(Path.Combine(folder.CreateSubdirectory(name).FullName, "file.txt"), "test");
                nodes.Add(Operator("goto", name, null));
                if (scores[i].Length > 0)
                {
                    links.Add(new(nodes.Count - 1, nodes.Count, "files", "files"));
                    nodes.Add(new("set-attribute", 0, 0, new() { ["attribute"] = "Score", ["type"] = "Number", ["value"] = scores[i] }));
                }
                selections.Add(nodes.Count - 1);
            }
            var last = selections[0];
            foreach (var next in selections.Skip(1))
            {
                links.Add(new(last, nodes.Count, "files", "files"));
                links.Add(new(next, nodes.Count, "files", "files-b"));
                last = nodes.Count;
                nodes.Add(new("file-set-operations", 0, 0, new()));
            }
            var read = nodes.Count;
            nodes.Add(new("read-attribute", 0, 0, new() { ["attribute"] = "Score", ["type"] = "Number" }));
            nodes.Add(new("aggregate", 0, 0, new() { ["operation"] = operation, ["value"] = "0" }));
            nodes.Add(Operator("multiply", "0", "-1"));
            links.AddRange([new(last, read, "files", "files"), new(read, read + 1, "attribute", "value"),
                new(read + 1, read + 2, "value", "value")]);
            var graph = new GraphData(nodes.ToArray(), links.ToArray());
            foreach (var results in new[] { WorkflowRunner.Preview(graph, folder.FullName, folder.FullName),
                WorkflowRunner.Run(graph, folder.FullName, folder.FullName) })
            {
                Assert.Equal(3, results[read].Ports["attribute"].Series!.Rows.Count);
                var result = results[read + 1];
                Assert.Null(result.Series);
                if (expected is null)
                {
                    Assert.Null(result.Scalar);
                    Assert.Contains(a.Length == 0 ? "no numeric values" : "outside the supported Number range", result.Error);
                }
                else
                {
                    Assert.Null(result.Error);
                    Assert.Equal(decimal.Parse(expected, NumberStyles.Float, CultureInfo.InvariantCulture),
                        decimal.Parse(result.Scalar!, NumberStyles.Float, CultureInfo.InvariantCulture));
                    Assert.Equal(-decimal.Parse(expected, NumberStyles.Float, CultureInfo.InvariantCulture),
                        decimal.Parse(results[read + 2].Scalar!, NumberStyles.Float, CultureInfo.InvariantCulture));
                }
            }
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void AggregateDistinguishesAnEmptyNumberSeriesFromAnInactiveOne()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var graph = new GraphData([Operator("goto", ".", null), new("branch", 0, 0, new() { ["condition"] = "true" }),
                Read(), Read(), Aggregate(), Aggregate()], [new(0, 1, "files", "files"), new(1, 2, "true", "files"),
                new(1, 3, "false", "files"), new(2, 4, "attribute", "value"), new(3, 5, "attribute", "value")]);
            var result = WorkflowRunner.Preview(graph, folder.FullName, folder.FullName);
            Assert.False(result[4].IsInactive);
            Assert.Equal("Aggregate has no numeric values.", result[4].Error);
            Assert.True(result[5].IsInactive);
            Assert.Null(result[5].Error);
        }
        finally { folder.Delete(); }

        static SavedNode Read() => new("read-attribute", 0, 0, new() { ["attribute"] = "Score", ["type"] = "Number" });
        static SavedNode Aggregate() => new("aggregate", 0, 0, new() { ["value"] = "0", ["operation"] = "0" });
    }

    [Theory]
    [InlineData("4", "7.5")]
    [InlineData("5", null)]
    [InlineData("1.5", null)]
    public void AggregateAcceptsOnlyAValidConnectedOperationIndex(string operation, string? expected)
    {
        var graph = new GraphData([new("variable", 0, 0, new() { ["value"] = operation }, PortType.Number),
            new("aggregate", 0, 0, new() { ["value"] = "7.5", ["operation"] = "0" })], [new(0, 1, "value", "operation")]);
        var result = WorkflowRunner.Preview(graph, Folder, Folder)[1];
        Assert.Equal(expected, result.Scalar);
        Assert.Equal(expected is null ? "OPERATION requires a whole-number index from 0 to 4." : null, result.Error);
        Assert.Equal("0", graph.Nodes[1].Parameters["operation"]);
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
