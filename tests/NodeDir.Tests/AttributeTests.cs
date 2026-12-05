using NodeDir.Core;
using Xunit;

namespace NodeDir.Tests;

public sealed class AttributeTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory();
    private string Folder => _folder.FullName;
    public void Dispose() => _folder.Delete(recursive: true);

    [Theory]
    [InlineData("String", "")]
    [InlineData("Number", "0")]
    [InlineData("Boolean", "false")]
    public void HasAttributeDistinguishesPresentFalsyValuesFromMissingOccurrences(string type, string literal)
    {
        var path = FileIn("input", "file.txt");
        var graph = new GraphData([
            Source("input"), Set("Tag", type, literal), Node("file-set-operations"),
            Node("has-attribute", ("attribute", "tAG")), Node("has-attribute", ("attribute", "Name"))
        ], [FileLink(0, 1), FileLink(1, 2), new(0, 2, "files", "files-b"), FileLink(2, 3), FileLink(3, 4)]);

        foreach (var results in new[] { WorkflowRunner.Preview(graph, Folder, Folder), WorkflowRunner.Run(graph, Folder, Folder) })
        {
            Assert.Equal(new[] { path, path }, results[3].Files);
            var series = results[3].Ports["present"].Series!;
            Assert.Equal(new IComparable?[] { true, false }, series.Rows.Select(row => row.Value));
            Assert.Equal(results[3].FileOccurrences!, series.Rows.Select(row => row.FileOccurrence));
            Assert.Equal(new IComparable?[] { false, false }, results[4].Ports["present"].Series!.Rows.Select(row => row.Value));
        }
    }

    [Theory]
    [InlineData("String", "", "fallback", "fallback")]
    [InlineData("Number", "0", "2.5", 2.5)]
    [InlineData("Boolean", "false", "true", true)]
    public void DefaultAttributeFillsOnlyMissingOccurrences(string type, string literal, string fallback, object expected)
    {
        var path = FileIn("input", "file.txt");
        var graph = new GraphData([
            Source("input"), Set("Other", literal: "preserved"), Set("Tag", type, literal), Node("file-set-operations"),
            Node("default-attribute", ("attribute", "tAG"), ("type", type), ("value", fallback)), Read("Tag", type)
        ], [FileLink(0, 1), FileLink(1, 2), FileLink(2, 3), new(1, 3, "files", "files-b"), FileLink(3, 4), FileLink(4, 5)]);

        foreach (var results in new[] { WorkflowRunner.Preview(graph, Folder, Folder), WorkflowRunner.Run(graph, Folder, Folder) })
        {
            Assert.Null(results[4].Error);
            Assert.Equal(new[] { path, path }, results[4].Files);
            Assert.Equal(results[3].FileOccurrences!, results[4].FileOccurrences!);
            Assert.Equal(results[3].FileRoots!, results[4].FileRoots!);
            Assert.Equal("preserved", results[4].AttributeAt("Other", 1));
            Assert.Null(results[3].AttributeAt("Tag", 1));
            var values = results[5].Ports["attribute"].Series!.Rows;
            Assert.Equal(literal, values[0].DisplayValue);
            Assert.Equal(expected is double number ? (object)(decimal)number : expected, values[1].Value);
        }
        Assert.Equal("file.txt", File.ReadAllText(path));
        Assert.Equal(path, Assert.Single(Directory.GetFiles(Folder, "*", SearchOption.AllDirectories)));
    }

    [Fact]
    public void DefaultAttributePreservesRawDatePropertiesAsCompatibleStrings()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var file = FileIn("input", "file.txt");
        var graph = new GraphData([Source("input"), Node("read-property", ("value", "System.DateModified"),
            ("attribute", "Modified")), Node("file-set-operations"),
            Node("default-attribute", ("attribute", "Modified"), ("type", "String"), ("value", "unknown")), Read("Modified")],
            [FileLink(0, 1), FileLink(1, 2), new(0, 2, "files", "files-b"), FileLink(2, 3), FileLink(3, 4)]);

        foreach (var results in new[] { WorkflowRunner.Preview(graph, Folder, Folder), WorkflowRunner.Run(graph, Folder, Folder) })
        {
            var date = Assert.IsType<DateTime>(results[1].AttributeAt("Modified", 0));
            var expected = Assert.Single(results[1].Ports["attribute"].Series!.Rows).Value;
            Assert.Null(results[3].Error);
            Assert.Equal(new[] { file, file }, results[3].Files);
            Assert.Equal(date, Assert.IsType<DateTime>(results[3].AttributeAt("Modified", 0)));
            Assert.Equal("unknown", results[3].AttributeAt("Modified", 1));
            Assert.Equal(new IComparable?[] { expected, "unknown" }, results[4].Ports["attribute"].Series!.Rows.Select(row => row.Value));
        }
    }

    [Fact]
    public void DefaultAttributeDiagnosesIncompatibleExistingValues()
    {
        var path = FileIn("input", "file.txt");
        var results = Preview([Source("input"), SetTag("0"), Node("default-attribute", ("attribute", "Tag"),
            ("type", "Number"), ("value", "1"))], [FileLink(0, 1), FileLink(1, 2)]);

        Assert.Contains("Attribute 'Tag' on 'file.txt' is not Number", results[2].Error);
        Assert.Equal("0", results[1].AttributeAt("Tag", 0));
        Assert.Equal("file.txt", File.ReadAllText(path));
    }

    [Fact]
    public void DefaultAttributePreservesCopiedSourceProvenance()
    {
        var path = FileIn("input", "file.txt");
        var target = Path.Combine(Folder, "output", "file.txt");
        var graph = new GraphData([Source("input"), Node("copy", ("value", "output")),
            Node("default-attribute", ("attribute", "Tag"), ("type", "String"), ("value", "new"))],
            [FileLink(0, 1), new(1, 2, "copied-sources", "files")]);

        var preview = WorkflowRunner.Preview(graph, Folder, Folder);
        Assert.False(File.Exists(target));
        var run = WorkflowRunner.Run(graph, Folder, Folder);
        foreach (var results in new[] { preview, run })
        {
            var source = results[1].Ports["copied-sources"];
            var result = results[2];
            Assert.Equal(path, Assert.Single(result.Files));
            Assert.Equal(target, result.RelatedFiles![path]);
            Assert.Same(source.CopyWitnesses, result.CopyWitnesses);
            Assert.Null(source.AttributeAt("Tag", 0));
            Assert.Equal("new", result.AttributeAt("Tag", 0));
        }
        Assert.Equal("file.txt", File.ReadAllText(target));
        Assert.Equal("file.txt", File.ReadAllText(path));
    }

    [Fact]
    public void AttributePresenceRoutesWatchSamplesWithoutTaggingRealFiles()
    {
        var real = FileIn("input", "same.txt");
        var recipe = SubnetTemplate.Instantiate(SubnetTemplate.SplitByAttributePresencePaletteId);
        recipe.Parameters["attribute"] = "Tag";
        var graph = new GraphData([Node("watch-folder", ("value", "input")),
            Node("set-placeholder-attribute", ("attribute", "Tag"), ("type", "String"), ("value", "")),
            Node("placeholder-visibility", ("value", "false")), recipe,
            Node("default-attribute", ("attribute", "Tag"), ("type", "String"), ("value", "fallback"))],
            [FileLink(0, 1), FileLink(1, 2), FileLink(2, 3), new(3, 4, "missing", "files")]);

        var preview = WorkflowRunner.Preview(graph, Folder, Folder, watchPlaceholders: "same.txt");
        var present = preview[3].Ports["present"];
        Assert.Equal(real, Assert.Single(present.Files));
        Assert.True(present.IsPlaceholderAt(0));
        Assert.False(present.IsFileVisibleAt(0));
        Assert.Equal("", present.AttributeAt("Tag", 0));
        Assert.Equal(real, Assert.Single(preview[4].Files));
        Assert.False(preview[4].IsPlaceholderAt(0));
        Assert.Equal("fallback", preview[4].AttributeAt("Tag", 0));

        var inbox = Path.GetDirectoryName(real)!;
        var run = new WorkflowEvaluation(Folder, Folder, execute: true, default,
            watch: new(0, new NodeResult([real]).WithFileRoot(inbox), [new FileEntryKeys().GetFolderKey(inbox)])).Evaluate(graph);
        Assert.Empty(run[3].Ports["present"].Files);
        Assert.Equal(real, Assert.Single(run[3].Ports["missing"].Files));
        Assert.Equal("fallback", run[4].AttributeAt("Tag", 0));
    }

    [Fact]
    public void HasAttributeCannotRouteAnotherSelectionOfTheSameDuplicatePaths()
    {
        FileIn("input", "file.txt");
        var graph = new GraphData([Source("input"), SetTag(""), Node("file-set-operations"), Node("file-set-operations"),
            Node("has-attribute", ("attribute", "Tag")), Node("split", ("value", ""))],
            [FileLink(0, 1), FileLink(1, 2), new(0, 2, "files", "files-b"), FileLink(0, 3), new(1, 3, "files", "files-b"),
                FileLink(2, 4), FileLink(3, 5), new(4, 5, "present", "condition")]);
        foreach (var results in new[] { WorkflowRunner.Preview(graph, Folder, Folder), WorkflowRunner.Run(graph, Folder, Folder) })
        {
            Assert.Contains("No unambiguous Boolean row", results[5].Error);
            Assert.Empty(results[5].Files);
        }
    }

    [Fact]
    public void PresenceSplitAndDefaultKeepBranchLocalFilesInspectionOnly()
    {
        var original = FileIn("input", "original.txt");
        var recipe = SubnetTemplate.Instantiate(SubnetTemplate.SplitByAttributePresencePaletteId);
        var graph = new GraphData([Source("input"), Rename("^original$", "renamed"), recipe,
            Node("default-attribute", ("attribute", "Attribute"), ("type", "String"), ("value", "fallback")),
            Node("copy", ("value", "output"))], [FileLink(0, 1), FileLink(0, 2), new(2, 3, "missing", "files"), FileLink(3, 4)]);

        var preview = WorkflowRunner.Preview(graph, Folder, Folder);
        Assert.Equal(original, Assert.Single(preview[3].Files));
        Assert.True(preview[2].Ports["missing"].HasLocalPreviewValues);
        Assert.True(preview[3].HasLocalPreviewValues);
        Assert.True(preview[4].PreviewDeferred);
        Assert.True(File.Exists(original));
        Assert.Empty(WorkflowRunner.Run(graph, Folder, Folder)[3].Files);
        Assert.True(File.Exists(Path.Combine(Folder, "input", "renamed.txt")));
        Assert.False(Directory.Exists(Path.Combine(Folder, "output")));
    }

    [Theory]
    [InlineData(PortType.String, "", 1)]
    [InlineData(PortType.String, "123", 2)]
    [InlineData(PortType.Number, "0", 1)]
    [InlineData(PortType.Number, "1.25", 2)]
    [InlineData(PortType.Boolean, "false", 1)]
    [InlineData(PortType.Boolean, "true", 2)]
    public void AttributeToValueExtractsADefaultIndexAsAConcreteScalar(PortType type, string value, int count)
    {
        for (var i = 0; i < count; i++)
            FileIn("input", $"file{i}.txt");
        var graph = new GraphData([Source("input"), Set("Tag", type.ToString(), value), Read("Tag", type.ToString()),
            Node("attribute-to-value"), Node("null")],
            [new(3, 4, "value", "input"), new(2, 3, "attribute", "input"), FileLink(1, 2), FileLink(0, 1)]);
        var path = Path.Combine(Folder, "extract.ndir");
        ProjectFile.Save(path, graph, new(), Folder);
        (graph, _, _) = ProjectFile.Load(path);
        Assert.Equal(type, GraphPorts.ResolveInferredTypes(graph)[3]);
        Assert.Equal(type, GraphPorts.ResolveInferredTypes(graph)[4]);
        foreach (var results in new[] { WorkflowRunner.Preview(graph, Folder, Folder), WorkflowRunner.Run(graph, Folder, Folder) })
        {
            Assert.Null(results[3].Error);
            Assert.Equal(value, results[3].Scalar);
            Assert.Null(results[3].Series);
            Assert.Null(results[3].ScalarName);
            Assert.Equal(value, results[4].Scalar);
        }
    }

    [Theory]
    [InlineData("0", false, "a.txt")]
    [InlineData("0", true, "b.txt")]
    [InlineData("1", false, "b.txt")]
    [InlineData("1", true, "a.txt")]
    public void AttributeToValueByIndexFollowsIncomingSeriesOrder(string index, bool descending, string expected)
    {
        if (!OperatingSystem.IsWindows())
            return;
        FileIn("input", "b.txt");
        FileIn("input", "a.txt");
        var graph = new GraphData([Source("input"), Node("sort", ("value", "System.FileName"), ("descending", descending ? "true" : "false")),
            ReadProperty("FileName", "Tag"), Read("Tag"), Node("attribute-to-value", ("index", index))],
            [FileLink(0, 1), FileLink(1, 2), FileLink(2, 3), new(3, 4, "attribute", "input")]);
        Assert.Equal(expected, WorkflowRunner.Preview(graph, Folder, Folder)[4].Scalar);
        Assert.Equal(expected, WorkflowRunner.Run(graph, Folder, Folder)[4].Scalar);
    }

    [Theory]
    [InlineData("0", "empty", "empty")]
    [InlineData("0", "missing", "missing value")]
    [InlineData("2", "missing", "out of range")]
    [InlineData("1.5", "missing", "zero-based whole number")]
    [InlineData("-1", "missing", "zero-based whole number")]
    [InlineData("0", "scalar", "per-file attribute series")]
    [InlineData("0", "unwired", "per-file attribute series")]
    public void AttributeToValueDiagnosesInvalidSeriesSelections(string index, string scenario, string reason)
    {
        NodeResult? input = scenario switch
        {
            "unwired" => null,
            "scalar" => new([], Scalar: "a scalar"),
            "empty" => new([]) { Series = new("Tag", []) },
            _ => new([]) { Series = new("Tag", [new("first.txt", null), new("second.txt", "")]) }
        };
        var result = NodeRegistry.Get("attribute-to-value").Evaluate(new(Folder, Folder,
            new Dictionary<string, string> { ["index"] = index }, input, null, default));
        Assert.Null(result.Scalar);
        Assert.Contains(reason, result.Error);
    }

    [Fact]
    public void AttributeToValueCountsMissingRowsButDoesNotRequireUnselectedValues()
    {
        var result = NodeRegistry.Get("attribute-to-value").Evaluate(new(Folder, Folder,
            new Dictionary<string, string> { ["index"] = "1" },
            new([]) { Series = new("Tag", [new("first.txt", null), new("second.txt", "")]) }, null, default));
        Assert.Null(result.Error);
        Assert.Equal("", result.Scalar);
    }

    [Fact]
    public void AttributeToValueDoesNotUseWatchSamplesToChooseARealDestination()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var file = FileIn("input", "real.txt");
        var graph = new GraphData([Node("watch-folder", ("value", "input")), ReadProperty("Stem", "Tag"), Read("Tag"),
            Node("attribute-to-value"), Node("copy", ("value", "unused"))],
            [FileLink(0, 1), FileLink(1, 2), new(2, 3, "attribute", "input"), new(3, 4, "value", "value"), FileLink(0, 4)]);
        var preview = WorkflowRunner.Preview(graph, Folder, Folder, watchPlaceholders: "sample.txt");
        Assert.Contains(preview[2].Ports["attribute"].Series!.Rows, row => row.IsPlaceholder && Equals(row.Value, "sample"));
        Assert.Equal("real", preview[3].Scalar);
        var destination = Path.Combine(Folder, "real", Path.GetFileName(file));
        Assert.Equal(destination, Assert.Single(preview[4].Files.Where((_, row) => !preview[4].IsPlaceholderAt(row))));
        Assert.False(File.Exists(destination));
        Assert.False(Directory.Exists(Path.Combine(Folder, "sample")));
        var input = Path.Combine(Folder, "input");
        var run = new WorkflowEvaluation(Folder, Folder, execute: true, default,
            watch: new(0, new NodeResult([file]).WithFileRoot(input), [new FileEntryKeys().GetFolderKey(input)])).Evaluate(graph);
        Assert.Equal(preview[3].Scalar, run[3].Scalar);
        Assert.Equal(destination, Assert.Single(run[4].Files));
        Assert.Equal("real.txt", File.ReadAllText(destination));
        Assert.False(Directory.Exists(Path.Combine(Folder, "sample")));
    }

    [Fact]
    public void AttributeToValueDoesNotEmitAScalarForPlaceholderOnlySeries()
    {
        var result = NodeRegistry.Get("attribute-to-value").Evaluate(new(Folder, Folder,
            new Dictionary<string, string>(),
            new([]) { Series = new("Tag", [new("sample.txt", "sample") { IsPlaceholder = true }]) }, new(), default));
        Assert.Null(result.Scalar);
        Assert.True(result.PreviewDeferred);
    }

    [Fact]
    public void AttributeToValueDoesNotAuthorizeEffectsFromABranchLocalSeries()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var original = FileIn("input", "original.txt");
        FileIn("payload", "payload.txt");
        var graph = new GraphData([Source("input"), Rename("^original$", "renamed"), ReadProperty("Stem", "Tag"), Read("Tag"),
            Node("attribute-to-value"), Source("payload"), Node("copy", ("value", "unused"))],
            [FileLink(0, 1), FileLink(0, 2), FileLink(2, 3), new(3, 4, "attribute", "input"),
                new(4, 6, "value", "value"), FileLink(5, 6)]);
        var preview = WorkflowRunner.Preview(graph, Folder, Folder);
        Assert.Equal("original", preview[4].Scalar);
        Assert.True(preview[4].HasLocalPreviewValues);
        Assert.True(preview[6].PreviewDeferred);
        Assert.Empty(preview[6].Files);
        Assert.True(File.Exists(original));
        var run = WorkflowRunner.Run(graph, Folder, Folder);
        Assert.Null(run[4].Scalar);
        Assert.Empty(run[6].Files);
        Assert.False(Directory.Exists(Path.Combine(Folder, "original")));
        Assert.True(File.Exists(Path.Combine(Folder, "input", "renamed.txt")));
    }

    [Fact]
    public void AttributeToValuePreservesInactiveAndDeferredInputs()
    {
        FileIn("input", "file.txt");
        var inactive = new GraphData([Source("input"), Node("branch", ("condition", "false")), Read("Tag"), Node("attribute-to-value")],
            [FileLink(0, 1), new(1, 2, "true", "files"), new(2, 3, "attribute", "input")]);
        Assert.True(WorkflowRunner.Preview(inactive, Folder, Folder)[3].IsInactive);
        Assert.True(WorkflowRunner.Run(inactive, Folder, Folder)[3].IsInactive);

        var deferred = new GraphData([Source("input"), Node("copy", ("value", "out")), Node("read-text", ("attribute", "Text")), Node("attribute-to-value")],
            [FileLink(0, 1), FileLink(1, 2), new(2, 3, "text", "input")]);
        var preview = WorkflowRunner.Preview(deferred, Folder, Folder)[3];
        Assert.True(preview.PreviewDeferred);
        Assert.Null(preview.Scalar);
        Assert.Equal("file.txt", WorkflowRunner.Run(deferred, Folder, Folder)[3].Scalar);
    }

    [Fact]
    public void AttributeToValueTakesAWiredScalarIndexButRejectsAnIndexSeries()
    {
        if (!OperatingSystem.IsWindows())
            return;
        FileIn("input", "a.txt");
        FileIn("input", "b.txt");
        var graph = new GraphData([Source("input"), Sort(), ReadProperty("Name", "Tag"), Read("Tag"), Node("attribute-to-value"),
            Node("variable", ("value", "1")) with { VariableType = PortType.Number }, Set("NumberTag", "Number", "1"), Read("NumberTag", "Number")],
            [FileLink(0, 1), FileLink(1, 2), FileLink(2, 3), new(3, 4, "attribute", "input"), new(5, 4, "value", "index"),
                FileLink(0, 6), FileLink(6, 7)]);
        Assert.Equal("b.txt", WorkflowRunner.Run(graph, Folder, Folder)[4].Scalar);
        graph.Links[4] = new(7, 4, "attribute", "index");
        var invalid = WorkflowRunner.Run(graph, Folder, Folder)[4];
        Assert.Contains("requires a scalar value", invalid.Error);
        Assert.Null(invalid.Scalar);
    }

    [Theory]
    [InlineData(PortType.String, "001")]
    [InlineData(PortType.Number, "1.25")]
    [InlineData(PortType.Boolean, "true")]
    public void RenameAttributeForwardsTheConcreteScalarType(PortType type, string value)
    {
        var graph = new GraphData([new("variable", 0, 0, new() { ["value"] = value }, type),
            new("rename-attribute", 0, 0, new() { ["attribute"] = "Renamed" }),
            new("throw-message", 0, 0, new() { ["severity"] = "0", ["message"] = "" })],
            [new(1, 2, "attribute", "input"), new(0, 1, "value", "input")]);
        graph.Validate();
        Assert.Equal(type, GraphPorts.ResolveInferredTypes(graph)[2]);
        var output = WorkflowRunner.Preview(graph, Folder, Folder)[1];
        Assert.Null(output.Error);
        Assert.Equal(value, output.Scalar);
        Assert.Equal("Renamed", output.ScalarName);
    }

    [Fact]
    public void RenameAttributePreservesTheOriginalSeriesRowsAndEpoch()
    {
        var path = Path.Combine(Folder, "sample.txt");
        var sample = new object();
        var row = new object();
        var input = new NodeResult([]) { Series = new("Before", [
            new(path, null) { IsPlaceholder = true, IsPlaceholderVisible = false, PlaceholderOccurrence = sample },
            new(path, false) { FileOccurrence = row }
        ]) { SourceEpoch = 7 } };
        var renamed = NodeRegistry.Get("rename-attribute").Evaluate(new(Folder, Folder,
            new Dictionary<string, string> { ["attribute"] = "After" }, input, null, default));
        Assert.Null(renamed.Error);
        Assert.Equal("After", renamed.Series!.Name);
        Assert.Equal(7, renamed.Series.SourceEpoch);
        Assert.Same(input.Series.Rows, renamed.Series.Rows);
        Assert.Equal("Before", input.Series.Name);
    }

    [Theory]
    [InlineData("false")]
    [InlineData("0")]
    [InlineData("null")]
    [InlineData("\"\"")]
    [InlineData("[1,true]")]
    [InlineData("{\"child\":1}")]
    public void EditJsonReplacesAnExistingNestedFieldWithoutWriting(string replacement)
    {
        var existing = FileIn("input", "existing.json");
        var absent = FileIn("input", "absent.json");
        var malformed = FileIn("input", "malformed.json");
        const string original = "{\"a/b\":[{\"~flag\":null}],\"keep\":123}";
        File.WriteAllText(existing, original, System.Text.Encoding.Unicode);
        File.WriteAllText(absent, "{\"a/b\":[{}]}");
        File.WriteAllText(malformed, "{");
        var input = new NodeResult([existing, absent, malformed]) { FileEpochs = [2, 3, 4],
            RowAttributes = new() { ["Text"] = new() { [1] = "stale" }, ["Tag"] = new() { [0] = "keep" } } };
        var node = NodeRegistry.Get("edit-json");
        var parameters = new Dictionary<string, string> { ["field"] = "/a~1b/0/~0flag", ["value"] = replacement };
        var result = node.Evaluate(new(Folder, Folder, parameters, input, new(), default));
        Assert.Null(result.Error);
        using var edited = System.Text.Json.JsonDocument.Parse(Assert.IsType<string>(result.AttributeAt("Text", 0)));
        Assert.Equal(replacement, edited.RootElement.GetProperty("a/b")[0].GetProperty("~flag").GetRawText());
        Assert.Equal(123, edited.RootElement.GetProperty("keep").GetInt32());
        Assert.Equal(input.FileEpochs, result.FileEpochs);
        Assert.Equal("keep", result.AttributeAt("Tag", 0));
        Assert.Null(result.AttributeAt("Text", 1));
        Assert.Equal(new[] { absent, malformed }, result.Effect!.Diagnostics.Select(d => d.Path));
        Assert.Equal(original, File.ReadAllText(existing));

        parameters["source-attribute"] = "Text";
        parameters["field"] = "keep";
        parameters["value"] = "true";
        var chained = node.Evaluate(new(Folder, Folder, parameters, result, null, default));
        using var document = System.Text.Json.JsonDocument.Parse(Assert.IsType<string>(chained.AttributeAt("Text", 0)));
        Assert.Equal(replacement, document.RootElement.GetProperty("a/b")[0].GetProperty("~flag").GetRawText());
        Assert.True(document.RootElement.GetProperty("keep").GetBoolean());
        Assert.All(chained.Effect!.Diagnostics, d => Assert.Contains("String attribute", d.Reason));
    }

    [Theory]
    [InlineData("String", "\"\"", "")]
    [InlineData("String", "{ \"item\" : [0,false] }", "{\"item\":[0,false]}")]
    [InlineData("Boolean", "false", false)]
    [InlineData("Number", "0", 0)]
    public void ExtractJsonPreservesTypedRowsAndDistinguishesNullFromErrors(string type, string literal, object expected)
    {
        var path = Path.Combine(Folder, "never-opened.json");
        var input = new NodeResult([path, path, path, path, path, path, path])
        {
            RowAttributes = new() { ["Source"] = new() { [0] = "{\"field\":" + literal + "}", [1] = "{\"field\":null}",
                [2] = "{}", [3] = "{", [5] = "{\"field\":" + (type == "Number" ? "true" : "1") + "}",
                [6] = "{\"field\":\"\\uD800\"}" } }
        };
        var result = NodeRegistry.Get("extract-json-field").Evaluate(new(Folder, Folder, new Dictionary<string, string>
        {
            ["field"] = "field", ["attribute"] = "Extracted", ["type"] = type, ["source-attribute"] = "Source"
        }, input, new(), default));
        Assert.Equal(input.Files, result.Files);
        Assert.Equal(type == "Number" ? Convert.ToDecimal(expected) : expected, result.AttributeAt("Extracted", 0));
        Assert.All(Enumerable.Range(1, 6), row => Assert.Null(result.AttributeAt("Extracted", row)));
        Assert.Collection(result.Effect!.Diagnostics,
            d => Assert.Contains("not found", d.Reason), d => Assert.Contains("Malformed JSON", d.Reason),
            d => Assert.Contains("String attribute", d.Reason), d => Assert.Contains(type, d.Reason),
            d => Assert.Contains("Malformed JSON", d.Reason));
        Assert.Equal(input.Files.Select((_, row) => result.AttributeAt("Extracted", row)), result.Ports["attribute"].Series!.Rows.Select(row => row.Value));
    }

    [Theory]
    [InlineData("1e-29", null)]
    [InlineData("-1e-29", null)]
    [InlineData("1.00000000000000000000000000001", null)]
    [InlineData("79228162514264337593543950335.1", null)]
    [InlineData("79228162514264337593543950336", null)]
    [InlineData("79228162514264337593543950335.00", "79228162514264337593543950335")]
    [InlineData("100e-30", "0.0000000000000000000000000001")]
    [InlineData("-1.2500E+2", "-125")]
    [InlineData("-0.00e-999999999999999999999", "0")]
    public void ExtractJsonNumberRequiresExactDecimalRepresentation(string literal, string? expected)
    {
        var path = FileIn("input", "number.json");
        File.WriteAllText(path, "{\"field\":" + literal + "}");
        var result = NodeRegistry.Get("extract-json-field").Evaluate(new(Folder, Folder, new Dictionary<string, string>
        {
            ["field"] = "field", ["attribute"] = "Extracted", ["type"] = "Number"
        }, new NodeResult([path]), new(), default));
        Assert.Null(result.Error);
        var attribute = result.AttributeAt("Extracted", 0);
        Assert.Equal(attribute, Assert.Single(result.Ports["attribute"].Series!.Rows).Value);
        if (expected is null)
        {
            Assert.Null(attribute);
            Assert.Equal(0, result.Effect!.Succeeded);
            Assert.Contains("supported Number", Assert.Single(result.Effect.Diagnostics).Reason);
        }
        else
        {
            Assert.Equal(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), Assert.IsType<decimal>(attribute));
            Assert.Equal(1, result.Effect!.Succeeded);
            Assert.Empty(result.Effect.Diagnostics);
        }
    }

    [Theory]
    [InlineData("\"$ref\":\"#/$defs/positive\"")]
    [InlineData("\"$ref\":\"#positive\"")]
    [InlineData("\"$dynamicRef\":\"#positive\"")]
    public void ValidateJsonPartitionsOccurrencesAndReportsSchemaPathsAndSyntaxErrors(string reference)
    {
        var path = Path.Combine(Folder, "never-opened.json");
        var input = new NodeResult([path, path, path, path, path])
        {
            FileEpochs = [3, 4, 5, 6, 7], FileRoots = ["a", "b", "c", "d", "e"],
            RowAttributes = new() { ["Source"] = new() { [0] = "{\"limit\":1}", [1] = "{\"limit\":0}",
                [2] = "{", [3] = "{\"limit\":2}", [4] = "{}" }, ["Validation Error"] = new() { [0] = "stale" } }
        };
        var parameters = new Dictionary<string, string> { ["source-attribute"] = "Source", ["schema"] = $$$$"""
            {"$schema":"https://json-schema.org/draft/2020-12/schema", "type":"object", "required":["limit"],
             "$defs":{"positive":{"$dynamicAnchor":"positive","exclusiveMinimum":0}}, "properties":{"limit":{ {{{{reference}}}} }}}
            """ };
        var node = NodeRegistry.Get("validate-json");
        var valid = node.Evaluate(new(Folder, Folder, parameters, input, new(), default));
        Assert.Null(valid.Error);
        Assert.Equal(new[] { 3, 6 }, valid.FileEpochs);
        Assert.Null(valid.AttributeAt("Validation Error", 0));
        var invalid = valid.Ports["invalid"];
        Assert.Equal(new[] { 4, 5, 7 }, invalid.FileEpochs);
        Assert.Equal(new[] { "b", "c", "e" }, invalid.FileRoots);
        Assert.Contains("/limit", Assert.IsType<string>(invalid.AttributeAt("Validation Error", 0)));
        Assert.Contains("Malformed JSON", Assert.IsType<string>(invalid.AttributeAt("Validation Error", 1)));
        Assert.Contains("limit", Assert.IsType<string>(invalid.AttributeAt("Validation Error", 2)));
        parameters["schema"] = "true";
        var syntaxOnly = node.Evaluate(new(Folder, Folder, parameters, input, null, default));
        Assert.Equal(new[] { 3, 4, 6, 7 }, syntaxOnly.FileEpochs);
        Assert.Equal(new[] { 5 }, syntaxOnly.Ports["invalid"].FileEpochs);
    }

    [Theory]
    [InlineData("")]
    [InlineData("[")]
    [InlineData("null")]
    [InlineData("{\"required\":[1]}")]
    [InlineData("{\"$schema\":\"http://json-schema.org/draft-07/schema#\"}")]
    [InlineData("{\"properties\":{\"unused\":{\"$ref\":\"https://example.invalid/schema\"}}}")]
    [InlineData("{\"properties\":{\"unused\":{\"$ref\":\"#/$defs/missing\"}}}")]
    public void ValidateJsonRejectsInvalidSchemaBeforeRoutingRows(string schema)
    {
        var input = new NodeResult([Path.Combine(Folder, "never-opened.json")]);
        var result = NodeRegistry.Get("validate-json").Evaluate(new(Folder, Folder,
            new Dictionary<string, string> { ["schema"] = schema }, input, null, default));
        Assert.Contains("Invalid JSON Schema", result.Error);
        Assert.Empty(result.Files);
        Assert.Empty(result.Ports);
    }

    [Fact]
    public void JsonPreviewDoesNotReadWatchPlaceholdersAndDefersPlannedRealFiles()
    {
        var file = FileIn("input", "same.json");
        File.WriteAllText(file, "{\"flag\":true}");
        var watch = Node("watch-folder", ("value", "input"));
        var nodes = new[] { Node("edit-json", ("field", "flag"), ("value", "false")), Node("extract-json-field", ("field", "flag"), ("type", "Boolean")),
            Node("validate-json", ("schema", "true")) };
        foreach (var node in nodes)
        {
            var preview = WorkflowRunner.Preview(new([watch, node], [FileLink(0, 1)]), Folder, Folder, watchPlaceholders: "same.json")[1];
            Assert.False(preview.PreviewDeferred);
            Assert.Equal(1, preview.Effect!.Succeeded);
            Assert.True(Assert.Single(preview.Effect.Diagnostics).Skipped);
            var plan = WorkflowRunner.Preview(new([Source("input"), Node("copy", ("value", "out")), node], [FileLink(0, 1), FileLink(1, 2)]), Folder, Folder)[2];
            Assert.True(plan.PreviewDeferred);
        }
    }

    [Fact]
    public void DebugJournalRevertsEditJsonFileFollowedByActualMoveAndRename()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = FileIn("input", "original.json");
        var untouched = FileIn("other", "untouched.json");
        var untouchedBytes = File.ReadAllBytes(untouched);
        File.WriteAllText(path, " \r\n{ \"flag\": false, \"number\": 1 }\r\n", new System.Text.UTF8Encoding(true));
        var original = File.ReadAllBytes(path);
        var edit = SubnetTemplate.Instantiate("template:edit-json-file");
        edit.Parameters["field"] = "flag";
        edit.Parameters["value"] = "true";
        var move = SubnetTemplate.Move();
        move.Parameters["destination"] = Path.Combine(Folder, "moved");
        var graph = new GraphData([Source("input"), edit, move,
            new("rename", 0, 0, new() { ["value"] = "^original$", ["replacement"] = "edited" })],
            [FileLink(0, 1), new(1, 2, "files", "source"), new(2, 3, "moved", "files")]);
        var journal = new DebugFileJournal(1024 * 1024);
        var results = WorkflowRunner.Run(graph, Folder, Folder, journal: journal);
        Assert.Equal(1, results[1].Children![4].Effect!.Succeeded);
        Assert.False(File.Exists(path));
        Assert.Equal("{\"flag\":true,\"number\":1}", File.ReadAllText(Path.Combine(Folder, "moved", "edited.json")));
        journal.Revert();
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.False(Directory.Exists(Path.Combine(Folder, "moved")));
        Assert.Equal(untouchedBytes, File.ReadAllBytes(untouched));
    }

    [Fact]
    public void EditJsonFileTemplatePlansOnlySuccessfulEditsWithoutChangingBytes()
    {
        var good = FileIn("input", "good.json");
        var bad = FileIn("input", "bad.json");
        var missing = FileIn("input", "missing.json");
        var unchanged = FileIn("input", "unchanged.json");
        File.WriteAllText(good, "{\"flag\":false}");
        File.WriteAllText(bad, "{");
        File.WriteAllText(missing, "{}");
        File.WriteAllText(unchanged, " \r\n{ \"flag\": true }\r\n");
        var before = new[] { good, bad, missing, unchanged }.ToDictionary(path => path, File.ReadAllBytes);
        var edit = SubnetTemplate.Instantiate("template:edit-json-file");
        edit.Parameters["field"] = "flag";
        edit.Parameters["value"] = "true";
        var graph = new GraphData([Source("input"), Set("Text", literal: "stale"), edit, new("null", 0, 0, new())],
            [FileLink(0, 1), FileLink(1, 2), new(2, 3, "files", "input")]);
        var previews = WorkflowRunner.Preview(graph, Folder, Folder);
        var preview = previews[2];
        var editor = preview.Children![3];
        var expectedFiles = new[] { bad, good, missing, unchanged };
        Assert.Equal(expectedFiles, editor.Files);
        Assert.Equal(expectedFiles, preview.Files);
        Assert.Equal(expectedFiles, previews[3].Files);
        Assert.Equal(expectedFiles, editor.PreviewDisplayRows!.Select(row => row.Path));
        Assert.Equal(PreviewFileEffect.Changed, Assert.Single(editor.PreviewDisplayRows!, row => row.Path == good).Effect);
        Assert.All(editor.PreviewDisplayRows!.Where(row => row.Path != good), row => Assert.Equal(PreviewFileEffect.None, row.Effect));
        Assert.Equal("{\"flag\":true}", editor.AttributeAt("Text", editor.Files.ToList().IndexOf(good)));
        Assert.Equal("{\"flag\":true}", Assert.Single(editor.Ports["text"].Series!.Rows, row => row.SourcePath == good).Value);
        var writer = preview.Children![4];
        Assert.Equal(1, writer.Effect!.Succeeded);
        Assert.Equal(PreviewFileEffect.Changed, writer.PreviewEffectAt(writer.Files.ToList().IndexOf(good)));
        Assert.Equal(PreviewFileEffect.Changed, preview.PreviewEffectAt(preview.Files.ToList().IndexOf(good)));
        Assert.Equal(PreviewFileEffect.None, preview.PreviewEffectAt(preview.Files.ToList().IndexOf(unchanged)));
        Assert.All(Enumerable.Range(0, previews[3].Files.Count), row => Assert.Equal(PreviewFileEffect.None, previews[3].PreviewEffectAt(row)));
        var primitive = edit.Network!.Nodes[3] with { Parameters = new() { ["field"] = "flag", ["value"] = "true" } };
        var plainGraph = new GraphData([Source("input"), primitive, new("null", 0, 0, new())], [FileLink(0, 1), new(1, 2, "files", "input")]);
        var plain = WorkflowRunner.Preview(plainGraph, Folder, Folder)[2];
        Assert.Equal(expectedFiles, plain.Files);
        Assert.Null(plain.PreviewDisplayRows);
        Assert.All(Enumerable.Range(0, plain.Files.Count), row => Assert.Equal(PreviewFileEffect.None, plain.PreviewEffectAt(row)));
        Assert.Equal(new[] { bad, missing }, writer.Effect.Diagnostics.Select(d => d.Path));
        Assert.All(before, pair => Assert.Equal(pair.Value, File.ReadAllBytes(pair.Key)));
        var run = WorkflowRunner.Run(graph, Folder, Folder);
        Assert.Equal(expectedFiles, run[2].Children![3].Files);
        Assert.Equal(expectedFiles, run[2].Files);
        Assert.Equal(expectedFiles, run[3].Files);
        Assert.Equal("{\"flag\":true}", File.ReadAllText(good));
        Assert.Equal(before[bad], File.ReadAllBytes(bad));
        Assert.Equal(before[missing], File.ReadAllBytes(missing));
        Assert.Equal(before[unchanged], File.ReadAllBytes(unchanged));
    }

    [Theory]
    [InlineData(62, true)]
    [InlineData(63, false)]
    public void EditJsonFileTemplateOnlyWritesWithinTheSyntaxDepthLimit(int replacementDepth, bool succeeds)
    {
        var path = FileIn("input", "nested.json");
        File.WriteAllText(path, "{ \"items\": [ null ] }");
        var original = File.ReadAllBytes(path);
        var replacement = new string('[', replacementDepth) + "0" + new string(']', replacementDepth);
        var edit = SubnetTemplate.Instantiate("template:edit-json-file");
        edit.Parameters["field"] = "/items/0";
        edit.Parameters["value"] = replacement;
        var graph = new GraphData([Source("input"), Set("Text", literal: "stale"), edit], [FileLink(0, 1), FileLink(1, 2)]);
        var preview = WorkflowRunner.Preview(graph, Folder, Folder)[2];
        var editor = preview.Children![3];
        var writer = preview.Children[4];
        Assert.Equal(succeeds ? 1 : 0, editor.Effect!.Succeeded);
        Assert.Equal(succeeds ? 1 : 0, writer.Effect!.Succeeded);
        if (succeeds)
            Assert.Empty(editor.Effect.Diagnostics);
        else
        {
            Assert.Null(editor.AttributeAt("Text", 0));
            Assert.Contains("depth", Assert.Single(editor.Effect.Diagnostics).Reason, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Equal(original, File.ReadAllBytes(path));

        WorkflowRunner.Run(graph, Folder, Folder);
        if (succeeds)
            Assert.Equal("{\"items\":[" + replacement + "]}", File.ReadAllText(path));
        else
            Assert.Equal(original, File.ReadAllBytes(path));

        var check = SubnetTemplate.Instantiate("template:check-json-syntax");
        var checkedFiles = WorkflowRunner.Preview(new([Source("input"), check], [FileLink(0, 1)]), Folder, Folder)[1];
        Assert.Equal(path, Assert.Single(checkedFiles.Ports["valid"].Files));
        Assert.Empty(checkedFiles.Ports["invalid"].Files);
    }

    [Fact]
    public void ReadTextDecodesEveryExtensionAndKeepsFailedAndEmptyRowsDistinct()
    {
        var json = FileIn("input", "sample.json");
        var code = FileIn("input", "sample.cs");
        var binary = FileIn("input", "sample.bin");
        var empty = FileIn("input", "empty");
        var missing = Path.Combine(Folder, "input", "missing.txt");
        var contents = " \t{\r\n  \"description\": \"" + new string('x', 100) + "\"\r\n}\n ";
        File.WriteAllText(json, contents, System.Text.Encoding.UTF8);
        File.WriteAllText(code, "// café\n", System.Text.Encoding.Unicode);
        File.WriteAllBytes(binary, [0xff, 0x00, 0xfe]);
        File.WriteAllBytes(empty, []);
        var files = new[] { json, missing, code, binary, empty, json };
        var input = new NodeResult(files)
        {
            RowAttributes = new() { ["CONTENT"] = new() { [1] = "stale" }, ["Tag"] = new() { [5] = "last" } }
        };
        foreach (var preview in new PathReservations?[] { new(), null })
        {
            var output = NodeRegistry.Get("read-text").Evaluate(new(Folder, Folder,
                new Dictionary<string, string> { ["attribute"] = "Content" }, input, preview, default)
                { FileSelectionEpoch = 7 });
            Assert.Null(output.Error);
            Assert.Equal(files, output.Files);
            Assert.Equal(missing, Assert.Single(output.Effect!.Diagnostics).Path);
            Assert.Equal("last", output.AttributeAt("Tag", 5));
            var series = output.Ports["text"].Series!;
            Assert.Equal("Content", series.Name);
            Assert.Equal(7, series.SourceEpoch);
            Assert.Equal(files, series.Rows.Select(row => row.SourcePath));
            Assert.Equal(new string?[] { contents, null, "// café\n", "\ufffd\0\ufffd", "", contents }, series.Rows.Select(row => (string?)row.Value));
            Assert.Equal(series.Rows.Select(row => row.Value), files.Select((_, i) => output.AttributeAt("Content", i)));
        }
        Assert.Equal(contents, File.ReadAllText(json));
    }

    [Fact]
    public void ReadTextDefersRealPlannedFilesButNeverReadsPlaceholderContents()
    {
        var file = FileIn("input", "same.json");
        var read = Node("read-text");
        var watch = Node("watch-folder", ("value", "input"));
        var preview = WorkflowRunner.Preview(new([watch, read], [FileLink(0, 1)]), Folder, Folder,
            watchPlaceholders: "same.json")[1];
        Assert.Equal([file, file], preview.Files);
        var rows = preview.Ports["text"].Series!.Rows;
        var sample = Assert.Single(rows, row => row.IsPlaceholder);
        Assert.Null(sample.Value);
        Assert.Same(preview.PlaceholderAt(preview.IsPlaceholderAt(0) ? 0 : 1)!.Occurrence, sample.PlaceholderOccurrence);
        Assert.Equal("same.json", Assert.Single(rows, row => !row.IsPlaceholder).Value);

        var copy = Node("copy", ("value", "out"));
        _folder.CreateSubdirectory("samples");
        var sampleOnly = WorkflowRunner.Preview(new([Node("watch-folder", ("value", "samples")), copy, read],
            [FileLink(0, 1), FileLink(1, 2)]), Folder, Folder, watchPlaceholders: "not-on-disk.json")[2];
        Assert.False(sampleOnly.PreviewDeferred);
        var plannedSample = Assert.Single(sampleOnly.Ports["text"].Series!.Rows);
        Assert.True(plannedSample.IsPlaceholder);
        Assert.Null(plannedSample.Value);

        var graph = new GraphData([Source("input"), copy, read], [FileLink(0, 1), FileLink(1, 2)]);
        Assert.True(WorkflowRunner.Preview(graph, Folder, Folder)[2].PreviewDeferred);
        Assert.False(Directory.Exists(Path.Combine(Folder, "out")));
        var run = WorkflowRunner.Run(graph, Folder, Folder)[2];
        Assert.Equal("same.json", Assert.Single(run.Ports["text"].Series!.Rows).Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReplaceTextWritesEachOwnFileOnlyOnRun(bool rename)
    {
        string[] names = ["sample.txt", "sample.json", "sample.cs"];
        var source = names.Select(name => FileIn("input", name)).ToArray();
        string[] before = ["old\r\ntext", "{\"old\":true}", "// old\né"];
        System.Text.Encoding[] encodings = [new System.Text.UTF8Encoding(false), System.Text.Encoding.Unicode,
            new System.Text.UTF32Encoding(true, true)];
        for (var i = 0; i < source.Length; i++)
            File.WriteAllText(source[i], before[i], encodings[i]);
        var nodes = new List<SavedNode> { Source("input"), Node("read-text"),
            Node("replace-match", ("value", ""), ("find", "old"), ("replacement", "$1\nnew")), Set("Text") };
        var links = new List<SavedLink> { FileLink(0, 1), new(1, 2, "text", "value"),
            FileLink(1, 3), new(2, 3, "value", "value") };
        if (rename)
        {
            links.Add(FileLink(3, nodes.Count));
            nodes.Add(Rename("^sample$", "updated"));
        }
        var writer = nodes.Count;
        nodes.Add(Node("replace-text"));
        nodes.Add(Node("read-text"));
        links.Add(FileLink(writer - 1, writer));
        links.Add(FileLink(writer, writer + 1));
        var graph = new GraphData([.. nodes], [.. links]);
        var original = source.Select(File.ReadAllBytes).ToArray();
        var preview = WorkflowRunner.Preview(graph, Folder, Folder);
        string After(string text) => text.Replace("old", "$1\nnew", StringComparison.Ordinal);
        if (!rename)
        {
            Assert.Equal(source.Length, preview[writer].Effect!.Succeeded);
            Assert.Contains("2 non-.txt files will be overwritten on Run", preview[writer].Warning);
            Assert.All(Enumerable.Range(0, source.Length), i =>
                Assert.Equal(After(before[i]), preview[writer].AttributeAt("Text", preview[writer].Files.ToList().IndexOf(source[i]))));
        }
        Assert.True(preview[writer + 1].PreviewDeferred);
        for (var i = 0; i < source.Length; i++)
            Assert.Equal(original[i], File.ReadAllBytes(source[i]));
        var run = WorkflowRunner.Run(graph, Folder, Folder);
        Assert.Equal(source.Length, run[writer].Effect!.Succeeded);
        Assert.Empty(run[writer].Effect!.Diagnostics);
        Assert.Null(run[writer].Warning);
        var destinations = source.Select(path => rename ? Path.Combine(Path.GetDirectoryName(path)!, "updated" + Path.GetExtension(path)) : path).ToArray();
        for (var i = 0; i < source.Length; i++)
        {
            var expected = After(before[i]);
            Assert.Equal(encodings[i].GetPreamble().Concat(encodings[i].GetBytes(expected)), File.ReadAllBytes(destinations[i]));
            Assert.Equal(expected, run[writer + 1].Ports["text"].Series!.Rows.Single(row => row.SourcePath == destinations[i]).Value);
            if (rename)
                Assert.False(File.Exists(source[i]));
        }
        Assert.Equal(destinations.Order(), Directory.GetFiles(Path.GetDirectoryName(source[0])!).Order());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RemoveOnlyPlansDeletionForUnchangedCopiedSources(bool replace)
    {
        if (!OperatingSystem.IsWindows())
            return;
        var source = FileIn("input", "sample.txt");
        var backup = Path.Combine(Folder, "backup", "sample.txt");
        var copy = Node("copy", ("value", "backup"));
        var graph = replace
            ? new GraphData([Source("input"), copy, Set("Text", literal: "edited"), Node("replace-text"), Node("remove")],
                [FileLink(0, 1), new(1, 2, "copied-sources", "files"), FileLink(2, 3), FileLink(3, 4)])
            : new GraphData([Source("input"), copy, Node("remove")],
                [FileLink(0, 1), new(1, 2, "copied-sources", "files")]);
        var remove = graph.Nodes.Length - 1;
        var preview = WorkflowRunner.Preview(graph, Folder, Folder);
        Assert.Equal(1, preview[1].Effect!.Succeeded);
        if (replace)
            Assert.Equal(1, preview[3].Effect!.Succeeded);
        Assert.Equal(replace ? [] : new[] { source }, preview[remove].PlannedRemovals);
        Assert.Equal(replace ? 0 : 1, preview[remove].Effect!.Succeeded);
        if (replace)
            Assert.Contains("changed after Copy", Assert.Single(preview[remove].Effect!.Diagnostics).Reason);
        Assert.Equal("sample.txt", File.ReadAllText(source));
        Assert.False(File.Exists(backup));

        var run = WorkflowRunner.Run(graph, Folder, Folder);
        Assert.Equal("sample.txt", File.ReadAllText(backup));
        Assert.Equal(replace ? 0 : 1, run[remove].Effect!.Succeeded);
        if (replace)
        {
            Assert.Equal("edited", File.ReadAllText(source));
            Assert.Contains("changed after Copy", Assert.Single(run[remove].Effect!.Diagnostics).Reason);
        }
        else
            Assert.False(File.Exists(source));
    }

    [Theory]
    [InlineData("draft~revised.txt")]
    [InlineData("DRAFT~1.TXT")]
    public void ReplaceTextAcceptsAnOrdinaryTildeFilename(string name)
    {
        var file = FileIn("input", name);
        var graph = new GraphData([Source("input"), Set("Text", literal: "edited"), Node("replace-text"), Node("read-text")],
            [FileLink(0, 1), FileLink(1, 2), FileLink(2, 3)]);
        var preview = WorkflowRunner.Preview(graph, Folder, Folder);
        Assert.Equal(file, Assert.Single(preview[2].Files));
        Assert.Empty(preview[2].Effect!.Diagnostics);
        Assert.True(preview[3].PreviewDeferred);
        Assert.Equal(name, File.ReadAllText(file));

        var run = WorkflowRunner.Run(graph, Folder, Folder);
        Assert.Equal(file, Assert.Single(run[2].Files));
        Assert.Empty(run[2].Effect!.Diagnostics);
        Assert.Equal("edited", run[3].AttributeAt("Text", 0));
        Assert.Equal("edited", File.ReadAllText(file));
    }

    [Fact]
    public void ReadTextPlansReplacementForLiteralTildeFiles()
    {
        var txt = FileIn("input", "draft~revised.txt");
        var json = FileIn("input", "DRAFT~1.JSON");
        var original = new byte[] { 0xEF, 0xBB, 0xBF, (byte)'a' };
        File.WriteAllBytes(txt, original);
        File.WriteAllBytes(json, original);
        var graph = new GraphData([Source("input"), Node("read-text"),
            Node("replace-match", ("value", ""), ("find", "a"), ("replacement", "b")),
            Set("Text"), Node("replace-text")],
            [FileLink(0, 1), new(1, 2, "text", "value"), FileLink(1, 3), new(2, 3, "value", "value"), FileLink(3, 4)]);

        var preview = WorkflowRunner.Preview(graph, Folder, Folder);
        Assert.False(preview[1].PreviewDeferred);
        Assert.Equal(2, preview[4].Effect!.Succeeded);
        Assert.Equal("1 non-.txt file will be overwritten on Run.", preview[4].Warning);
        Assert.Equal(original, File.ReadAllBytes(txt));
        Assert.Equal(original, File.ReadAllBytes(json));

        var run = WorkflowRunner.Run(graph, Folder, Folder);
        Assert.Equal(2, run[4].Effect!.Succeeded);
        Assert.Null(run[4].Warning);
        original[^1] = (byte)'b';
        Assert.Equal(original, File.ReadAllBytes(txt));
        Assert.Equal(original, File.ReadAllBytes(json));
    }

    [Theory]
    [InlineData("notes~archived", "report.txt")]
    [InlineData("notes~archived/NOTES~1", "REPORT~1.JSON")]
    public void ReplaceTextAcceptsLiteralTildeParents(string folder, string name)
    {
        var file = FileIn(folder, name);
        var graph = new GraphData([Source(folder), Set("Text", literal: "edited café"), Node("replace-text")],
            [FileLink(0, 1), FileLink(1, 2)]);
        var before = File.ReadAllBytes(file);
        var preview = WorkflowRunner.Preview(graph, Folder, Folder)[2];
        Assert.False(preview.PreviewDeferred);
        Assert.Equal(1, preview.Effect!.Succeeded);
        Assert.Empty(preview.Effect.Diagnostics);
        Assert.Equal(Path.GetExtension(name) == ".txt" ? null : "1 non-.txt file will be overwritten on Run.", preview.Warning);
        Assert.Equal(before, File.ReadAllBytes(file));

        var run = WorkflowRunner.Run(graph, Folder, Folder)[2];
        Assert.Equal(file, Assert.Single(run.Files));
        Assert.Empty(run.Effect!.Diagnostics);
        Assert.Equal(System.Text.Encoding.UTF8.GetBytes("edited café"), File.ReadAllBytes(file));
    }

    [Fact]
    public void SiblingMoveAndRenameDoNotHideOriginalPropertiesInPreview()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var original = FileIn("input", "original.txt");
        byte[] bytes = [0, 42, 255, 10];
        File.WriteAllBytes(original, bytes);
        var moved = Path.Combine(Folder, "output", "original.txt");
        var renamed = Path.Combine(Folder, "output", "foto_000.txt");
        var move = SubnetTemplate.Move();
        move.Parameters["destination"] = "output";
        var graph = new GraphData([Source("input"), move, Rename("^.+$", "foto_{###}"),
            Node("read-property", ("value", "System.Size"), ("attribute", "Size"), ("type", "Auto"))],
            [new(0, 1, "files", "source"), new(1, 2, "moved", "files"), FileLink(0, 3)]);

        var preview = WorkflowRunner.Preview(graph, Folder, Folder);
        Assert.Equal([moved], preview[1].Files);
        Assert.Equal([original], preview[1].PlannedRemovals);
        Assert.Equal([renamed], preview[2].Files);
        Assert.Equal(bytes, File.ReadAllBytes(original));
        Assert.False(Directory.Exists(Path.GetDirectoryName(moved)));
        var reader = preview[3];
        Assert.Null(reader.Error);
        Assert.Null(reader.Warning);
        Assert.Equal([original], reader.Files);
        Assert.Equal((decimal)bytes.Length, reader.AttributeAt("Size", 0));
        var row = Assert.Single(reader.Ports["attribute"].Series!.Rows);
        Assert.Equal(original, row.SourcePath);
        Assert.Equal((decimal)bytes.Length, row.Value);

        var run = WorkflowRunner.Run(graph, Folder, Folder);
        Assert.Equal([renamed], run[2].Files);
        Assert.Empty(run[3].Files);
        Assert.NotNull(run[3].Warning);
        Assert.False(File.Exists(original));
        Assert.False(File.Exists(moved));
        Assert.Equal(bytes, File.ReadAllBytes(renamed));
    }

    [Fact]
    public void SiblingRenameAcrossSubnetDoesNotHideOriginalSelectionFromSortOrReadText()
    {
        var original = FileIn("input", "original.txt");
        var renamed = Path.Combine(Folder, "input", "renamed.txt");
        var inner = new GraphData([
            Node("input") with { Port = new("source", "Source", PortType.Files) },
            Rename("^.+$", "renamed"),
            Node("output") with { Port = new("files", "Files", PortType.Files) },
            Node("output") with { Port = new("original", "Original", PortType.Files) }],
            [new(0, 1, "port", "files"), new(1, 2, "files", "port"), new(0, 3, "port", "port")]);
        var subnet = Node("subnet") with { Name = "Nested Rename", Network = inner };
        var graph = new GraphData([Source("input"), subnet, Node("select-range", ("value", "0"), ("end", "2")), Node("null"),
            Node("sort", ("value", "Name"), ("descending", "false")), Node("read-text"), Node("read-text"),
            Rename("^.+$", "second")],
            [new(0, 1, "files", "source"), new(1, 2, "original", "files"), new(2, 3, "files", "input"),
                new(3, 4, "result", "files"), FileLink(4, 5), FileLink(1, 6), FileLink(5, 7)]);

        var preview = WorkflowRunner.Preview(graph, Folder, Folder);
        Assert.Equal([renamed], preview[1].Files);
        Assert.Equal([original], preview[4].Files);
        Assert.Equal("original.txt", preview[5].AttributeAt("Text", 0));
        Assert.True(preview[6].PreviewDeferred);
        Assert.True(preview[7].PreviewDeferred);
        Assert.Contains("Use Run", preview[7].Error);
        Assert.False(File.Exists(renamed));
        Assert.Equal("original.txt", File.ReadAllText(original));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AJoinDoesNotRestoreAnOldSelectionWhenRenameIsAnActualDependency(bool conditional)
    {
        var original = FileIn("input", "original.txt");
        var renamed = Path.Combine(Folder, "input", "renamed.txt");
        var graph = conditional
            ? new GraphData([Source("input"), Rename("^.+$", "renamed"), Node("file-set-operations"), Node("branch", ("condition", "true"))],
                [FileLink(0, 1), FileLink(0, 2), FileLink(1, 3), new(3, 2, "true", "files-b")])
            : new GraphData([Source("input"), Rename("^.+$", "renamed"), Node("file-set-operations")],
                [FileLink(0, 1), FileLink(0, 2), new(1, 2, "files", "files-b")]);
        var preview = WorkflowRunner.Preview(graph, Folder, Folder);
        Assert.Equal([renamed], preview[2].Files);
        Assert.NotNull(preview[2].Warning);
        Assert.True(File.Exists(original));
    }

    [Fact]
    public void SiblingRenameDoesNotChangeReadPropertyPreviewOfOriginalSelection()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var original = FileIn("input", "original.txt");
        var renamed = Path.Combine(Folder, "input", "renamed.txt");
        var graph = new GraphData([Source("input"), Rename("^original$", "renamed"),
            ReadProperty("System.Size", "Bytes"), Node("replace-text")],
            [FileLink(0, 1), FileLink(0, 2), FileLink(2, 3)]);
        var preview = WorkflowRunner.Preview(graph, Folder, Folder);
        Assert.Equal([renamed], preview[1].Files);
        Assert.Equal([original], preview[2].Files);
        Assert.Equal(12m, Assert.Single(preview[2].Ports["attribute"].Series!.Rows).Value);
        Assert.Null(preview[2].Warning);
        Assert.True(preview[3].PreviewDeferred);
        Assert.Contains("Use Run", preview[3].Error);
        Assert.Equal("original.txt", File.ReadAllText(original));
        Assert.False(File.Exists(renamed));
        var run = WorkflowRunner.Run(graph, Folder, Folder);
        Assert.Empty(run[2].Files);
        Assert.NotNull(run[2].Warning);
        Assert.Equal("original.txt", File.ReadAllText(renamed));
    }

    [Fact]
    public void SiblingPropertyPreviewThroughNullDoesNotAuthorizeAWriteToTheOriginalPath()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var original = FileIn("input", "original.txt");
        var renamed = Path.Combine(Folder, "input", "renamed.txt");
        var graph = new GraphData([Source("input"), Rename("^original$", "renamed"), Node("null"),
            ReadProperty("Name", "Text"), Node("replace-text")],
            [FileLink(0, 1), new(0, 2, "files", "input"), new(2, 3, "result", "files"), FileLink(3, 4)]);
        var preview = WorkflowRunner.Preview(graph, Folder, Folder);
        Assert.Equal([original], preview[3].Files);
        Assert.True(preview[4].PreviewDeferred);
        Assert.Contains("Use Run", preview[4].Error);
        Assert.Equal("original.txt", File.ReadAllText(original));
        Assert.False(File.Exists(renamed));
        var run = WorkflowRunner.Run(graph, Folder, Folder);
        Assert.Empty(run[3].Files);
        Assert.Equal("original.txt", File.ReadAllText(renamed));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SiblingRenameKeepsLocallyAssociatedSeries(bool split)
    {
        var original = FileIn("input", "original.txt");
        var graph = split
            ? new GraphData([Source("input"), Set("Flag", "Boolean", "true"), Rename("^original$", "renamed"),
                Node("read-attribute", ("attribute", "Flag"), ("type", "Boolean")), Node("split", ("value", ""))],
                [FileLink(0, 1), FileLink(0, 2), FileLink(1, 3), FileLink(0, 4), new(3, 4, "attribute", "condition")])
            : new GraphData([Source("input"), Rename("^original$", "renamed"), ReadProperty("Name", "Filename"),
                Node("null"), Set("Seen", literal: "")], [FileLink(0, 1), FileLink(0, 2), new(2, 3, "attribute", "input"),
                FileLink(0, 4), new(3, 4, "result", "value")]);
        var preview = WorkflowRunner.Preview(graph, Folder, Folder)[4];
        Assert.Null(preview.Error);
        Assert.Equal([original], preview.Files);
        if (!split)
            Assert.Equal("original.txt", preview.AttributeAt("Seen", 0));
        Assert.True(File.Exists(original));
        Assert.Empty(WorkflowRunner.Run(graph, Folder, Folder)[4].Files);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SiblingContentWriterDoesNotChangeAnIndependentRead(bool rename)
    {
        var original = FileIn("input", "sample.txt");
        var graph = new GraphData([Source("input"), Set("Text", literal: "edited"), Node("replace-text"),
            Rename("^.+$", "renamed"), Node("read-text"), Node("read-text")],
            new SavedLink[] { FileLink(0, 1), FileLink(1, 2), FileLink(0, 4), FileLink(2, 5) }
                .Concat(rename ? [FileLink(2, 3)] : []).ToArray());
        // The unwired Rename in the first variant has no filesystem effect.
        var preview = WorkflowRunner.Preview(graph, Folder, Folder);
        Assert.Equal("sample.txt", preview[4].AttributeAt("Text", 0));
        Assert.True(preview[5].PreviewDeferred);
        Assert.Equal("sample.txt", File.ReadAllText(original));
    }

    [Fact]
    public void ReadPropertyDownstreamOfRenameObservesTheNewPathOrDefers()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var original = FileIn("input", "original.txt");
        var renamed = Path.Combine(Folder, "input", "renamed.txt");
        var graph = new GraphData([Source("input"), Rename("^original$", "renamed"),
            ReadProperty("System.Size", "Bytes"), ReadProperty("Name", "Filename")],
            [FileLink(0, 1), FileLink(1, 2), FileLink(1, 3)]);
        var preview = WorkflowRunner.Preview(graph, Folder, Folder);
        Assert.True(preview[2].PreviewDeferred);
        Assert.Equal([renamed], preview[3].Files);
        Assert.False(File.Exists(renamed));
        Assert.Equal("original.txt", File.ReadAllText(original));
        var run = WorkflowRunner.Run(graph, Folder, Folder);
        Assert.Equal([renamed], run[2].Files);
        Assert.Equal(12m, Assert.Single(run[2].Ports["attribute"].Series!.Rows).Value);
    }

    [Fact]
    public void SiblingRenameCannotMakeAnOverwrittenSelectionReadableInPreview()
    {
        var original = FileIn("input", "sample.txt");
        var graph = new GraphData([Source("input"), Set("Text", literal: "edited"), Node("replace-text"),
            Rename("^.+$", "renamed"), Node("read-text")], [FileLink(0, 1), FileLink(1, 2), FileLink(2, 3), FileLink(2, 4)]);
        var preview = WorkflowRunner.Preview(graph, Folder, Folder);
        Assert.Equal([Path.Combine(Folder, "input", "renamed.txt")], preview[3].Files);
        Assert.True(preview[4].PreviewDeferred);
        Assert.Equal("sample.txt", File.ReadAllText(original));
    }

    [Fact]
    public void ReplaceTextPublishesTheNewEpochAfterReadingTextDirectly()
    {
        var file = FileIn("input", "sample.txt");
        var graph = new GraphData([Source("input"), Node("read-text"), Node("replace-text"), Node("read-text")],
            [FileLink(0, 1), FileLink(1, 2), FileLink(2, 3)]);
        var preview = WorkflowRunner.Preview(graph, Folder, Folder);
        Assert.True(preview[3].PreviewDeferred);
        Assert.Equal("sample.txt", File.ReadAllText(file));
        var read = WorkflowRunner.Run(graph, Folder, Folder)[3];
        Assert.Empty(read.Effect!.Diagnostics);
        Assert.Equal("sample.txt", read.AttributeAt("Text", 0));
    }

    [Fact]
    public void ReplaceTextPreviewDefersFilesystemMetadataButStillSupportsPathSorting()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var file = FileIn("input", "sample.txt");
        var graph = new GraphData([Source("input"), Set("Text", literal: "edited"), Node("replace-text"),
            Node("read-property", ("value", "System.Size"), ("attribute", "Bytes"), ("type", "Number")),
            Node("sort", ("value", "System.Size"), ("descending", "false")),
            Node("sort", ("value", "Name"), ("descending", "false"))],
            [FileLink(0, 1), FileLink(1, 2), FileLink(2, 3), FileLink(2, 4), FileLink(2, 5)]);
        var preview = WorkflowRunner.Preview(graph, Folder, Folder);
        Assert.True(preview[3].PreviewDeferred);
        Assert.True(preview[4].PreviewDeferred);
        Assert.Equal(file, Assert.Single(preview[5].Files));
        Assert.Equal("sample.txt", File.ReadAllText(file));
        var run = WorkflowRunner.Run(graph, Folder, Folder);
        Assert.False(run[3].PreviewDeferred);
        Assert.Equal(6m, run[3].Ports["attribute"].Series!.Rows.Single().Value);
    }

    [Fact]
    public void ReplaceTextMixedPreviewRetainsKnownRowsAndDoesNotFeedDownstreamPlans()
    {
        var upstream = FileIn("source", "planned.txt");
        var good = FileIn("mixed", "good.md");
        var blocked = FileIn("mixed", "blocked.txt");
        var planned = Path.Combine(Folder, "copied", "planned.txt");
        File.SetAttributes(blocked, FileAttributes.ReadOnly);
        try
        {
            var graph = new GraphData([Source("source"), Node("copy", ("value", "copied")), Source("mixed"),
                Node("file-set-operations"), Set("Text", literal: "edited"), Node("replace-text"),
                Node("copy", ("value", "copied")), Node("copy", ("value", "free")), Node("copy", ("value", "later"))],
                [FileLink(0, 1), FileLink(1, 3), new(2, 3, "files", "files-b"), FileLink(3, 4), FileLink(4, 5),
                    FileLink(0, 6), FileLink(0, 7), FileLink(5, 8)]);
            var preview = WorkflowRunner.Preview(graph, Folder, Folder);
            Assert.True(preview[5].PreviewDeferred);
            Assert.Equal(new[] { planned, blocked, good }, preview[5].Files);
            Assert.Equal(PreviewFileEffect.Changed, preview[5].PreviewEffectAt(2));
            Assert.Equal(PreviewFileEffect.None, preview[5].PreviewEffectAt(1));
            Assert.Contains(preview[5].Effect!.Diagnostics, item => item.Path == blocked && !item.Skipped);
            Assert.Contains("non-.txt", preview[5].Warning);
            Assert.Null(preview[6].Error);
            Assert.Contains("already exists", Assert.Single(preview[6].Effect!.Diagnostics).Reason);
            Assert.Equal([Path.Combine(Folder, "free", "planned.txt")], preview[7].Files);
            Assert.True(preview[8].PreviewDeferred);
            Assert.False(File.Exists(planned));
            Assert.Equal("good.md", File.ReadAllText(good));
            Assert.Equal("blocked.txt", File.ReadAllText(blocked));
            Assert.Equal("planned.txt", File.ReadAllText(upstream));
            var run = WorkflowRunner.Run(graph, Folder, Folder);
            Assert.Equal(2, run[5].Effect!.Succeeded);
            Assert.Equal("edited", File.ReadAllText(planned));
            Assert.Equal("edited", File.ReadAllText(good));
            Assert.Equal("blocked.txt", File.ReadAllText(blocked));
        }
        finally
        {
            File.SetAttributes(blocked, FileAttributes.Normal);
            var copiedBlocked = Path.Combine(Folder, "later", "blocked.txt");
            if (File.Exists(copiedBlocked))
                File.SetAttributes(copiedBlocked, FileAttributes.Normal);
        }
    }

    [Fact]
    public void ReplaceTextRetainsFailedRowsAndAnEmptyStringClearsTheFile()
    {
        var target = FileIn("input", "clear.TXT");
        var readOnly = FileIn("input", "readonly.json");
        var wrong = FileIn("input", "wrong.cs");
        var binary = FileIn("input", "binary.txt");
        var missing = Path.Combine(Folder, "input", "gone.txt");
        var unattached = FileIn("input", "unattached");
        var before = File.ReadAllBytes(target);
        File.WriteAllBytes(binary, [0xf0, 0x00, 0xff]);
        File.SetAttributes(readOnly, FileAttributes.ReadOnly);
        try
        {
            var input = new NodeResult([target, readOnly, wrong, binary, missing, unattached, target])
            {
                RowAttributes = new()
                {
                    ["Edited"] = new() { [0] = "", [1] = "cannot write", [2] = 42m, [3] = "not text", [4] = "do not create", [6] = "duplicate" },
                    ["Text"] = new() { [0] = "not the chosen attribute" },
                    ["Tag"] = new() { [0] = "kept", [6] = "duplicate" }
                }
            };
            foreach (var preview in new PathReservations?[] { new(), null })
            {
                var result = NodeRegistry.Get("replace-text").Evaluate(new(Folder, Folder,
                    new Dictionary<string, string> { ["attribute"] = "Edited" }, input, preview, default));
                Assert.Null(result.Warning);
                Assert.Equal(input.Files, result.Files);
                Assert.Equal("duplicate", result.AttributeAt("Tag", 6));
                Assert.Equal("kept", result.AttributeAt("Tag", 0));
                Assert.Equal("", result.AttributeAt("Edited", 0));
                Assert.Equal(new[] { readOnly, wrong, binary, missing, unattached, target }, result.Effect!.Diagnostics.Select(d => d.Path));
                Assert.Equal(new[] { false, true, false, false, true, true }, result.Effect.Diagnostics.Select(d => d.Skipped));
                Assert.Equal(preview is null ? [] : before, File.ReadAllBytes(target));
                Assert.Equal("readonly.json", File.ReadAllText(readOnly));
                Assert.False(File.Exists(missing));
                Assert.Equal("wrong.cs", File.ReadAllText(wrong));
                Assert.Equal(new byte[] { 0xf0, 0x00, 0xff }, File.ReadAllBytes(binary));
                Assert.Equal("unattached", File.ReadAllText(unattached));
            }
        }
        finally { File.SetAttributes(readOnly, FileAttributes.Normal); }
    }

    [Fact]
    public void ReplaceTextRejectsCachedPathsThatARenameAlreadyReclaimed()
    {
        var left = FileIn("input", "a.txt");
        var right = FileIn("input", "b.txt");
        var graph = new GraphData([Source("input"), Set("Text", literal: "stale"), Rename("^a$", "c"), Rename("^b$", "a"),
            Node("replace-text"), Node("null"), Node("remove")],
            [FileLink(0, 1), FileLink(0, 2), FileLink(2, 3), FileLink(1, 4), new(4, 5, "files", "input"), new(5, 6, "result", "files")]);
        var plans = WorkflowRunner.Preview(graph, Folder, Folder);
        var preview = plans[4];
        Assert.Equal([left, right], preview.Files);
        Assert.Empty(plans[6].PlannedRemovals);
        Assert.Equal("a.txt", File.ReadAllText(left));
        Assert.Equal("b.txt", File.ReadAllText(right));
        var results = WorkflowRunner.Run(graph, Folder, Folder);
        var run = results[4];
        Assert.Equal([left, right], run.Files);
        Assert.All(run.Effect!.Diagnostics, item => Assert.True(item.Skipped));
        Assert.Equal(0, results[6].Effect!.Succeeded);
        Assert.Equal("b.txt", File.ReadAllText(left));
        Assert.Equal("a.txt", File.ReadAllText(Path.Combine(Folder, "input", "c.txt")));
    }

    [Fact]
    public void ReplaceTextCannotOverwriteWatchedFilesOrSyntheticSamples()
    {
        var sample = FileIn("input", "same.txt");
        var graph = new GraphData([Node("watch-folder", ("value", "input")), Set("Text", literal: "do not write"),
            Node("replace-text")], [FileLink(0, 1), FileLink(1, 2)]);
        var preview = WorkflowRunner.Preview(graph, Folder, Folder, watchPlaceholders: "same.txt")[2];
        Assert.Equal([sample, sample], preview.Files);
        Assert.Contains(preview.Effect!.Diagnostics, item => item.Skipped && item.Reason.Contains("placeholder"));
        Assert.Contains(preview.Effect.Diagnostics, item => !item.Skipped && item.Reason.Contains("watched folder"));
        var watched = new WatchRun(0, new([sample]), [Path.GetDirectoryName(sample)!]);
        var run = new WorkflowEvaluation(Folder, Folder, execute: true, default, watch: watched).Evaluate(graph)[2];
        Assert.Equal([sample], run.Files);
        Assert.Contains("watched folder", Assert.Single(run.Effect!.Diagnostics).Reason);
        Assert.Equal("same.txt", File.ReadAllText(sample));
    }

    [Fact]
    public void ReplaceTextDoesNotRunOnAnInactiveBranch()
    {
        var path = FileIn("input", "sample");
        var graph = new GraphData([Source("input"), Set("Text", literal: "edited"), Node("branch", ("condition", "false")),
            Node("replace-text")], [FileLink(0, 1), FileLink(1, 2), new(2, 3, "true", "files")]);
        Assert.True(WorkflowRunner.Preview(graph, Folder, Folder)[3].IsInactive);
        Assert.True(WorkflowRunner.Run(graph, Folder, Folder)[3].IsInactive);
        Assert.Equal("sample", File.ReadAllText(path));
    }

    [Fact]
    public void HashFilesReplacesStaleHashesAndKeepsReadableRowsInOrder()
    {
        var abc = FileIn("input", "z.txt");
        var empty = FileIn("input", "a.txt");
        var locked = FileIn("input", "locked.txt");
        var missing = Path.Combine(Folder, "missing.txt");
        File.WriteAllBytes(abc, [97, 98, 99]);
        File.WriteAllBytes(empty, []);
        using var exclusive = File.Open(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var files = new[] { abc, locked, missing, empty, abc };
        var input = new NodeResult(files)
        {
            Attributes = new Dictionary<string, IReadOnlyDictionary<string, IComparable>>(StringComparer.OrdinalIgnoreCase)
            {
                ["hash"] = files.Distinct().ToDictionary(file => file, _ => (IComparable)"stale")
            },
            RowAttributes = new() { ["HASH"] = new() { [1] = "stale row" }, ["Tag"] = new() { [0] = "first", [4] = "last" } },
            RelatedFiles = new Dictionary<string, string> { [abc] = Path.Combine(Folder, "related.txt") },
            RelatedEpoch = 3
        };
        foreach (var preview in new PathReservations?[] { new(), null })
        {
            var output = NodeRegistry.Get("hash-files").Evaluate(new(Folder, Folder, new Dictionary<string, string>(), input, preview, default)
                { FileSelectionEpoch = 7 });
            Assert.Null(output.Error);
            Assert.Equal([abc, empty, abc], output.Files);
            Assert.Equal([locked, missing], output.Effect!.Diagnostics.Select(item => item.Path));
            Assert.All(output.Effect.Diagnostics, item => Assert.False(item.Skipped));
            Assert.Equal("BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD", output.AttributeAt("Hash", 0));
            Assert.Equal("E3B0C44298FC1C149AFBF4C8996FB92427AE41E4649B934CA495991B7852B855", output.AttributeAt("Hash", 1));
            Assert.Equal(output.AttributeAt("Hash", 0), output.AttributeAt("Hash", 2));
            Assert.Equal("first", output.AttributeAt("Tag", 0));
            Assert.Equal("last", output.AttributeAt("Tag", 2));
            Assert.Same(input.RelatedFiles, output.RelatedFiles);
            Assert.Equal(3, output.RelatedEpoch);
            Assert.Equal(7, output.SelectionEpoch);
            Assert.Empty(output.AttributesFor(locked));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HashFilesDefersPlannedContentInPreviewButReadsTheActualOutputOnRun(bool rename)
    {
        var path = FileIn("input", "a.txt");
        var target = rename ? Path.Combine(Folder, "input", "renamed.txt") : Path.Combine(Folder, "out", "a.txt");
        var graph = new GraphData([Source("input"), rename ? Rename("^a$", "renamed") : Node("copy", ("value", "out")),
            Node("hash-files"), Read("Hash")], [FileLink(0, 1), FileLink(1, 2), FileLink(2, 3)]);

        var preview = WorkflowRunner.Preview(graph, Folder, Folder);
        Assert.True(preview[2].PreviewDeferred);
        Assert.True(preview[3].PreviewDeferred);
        Assert.False(File.Exists(target));
        Assert.Equal("a.txt", File.ReadAllText(path));

        var run = WorkflowRunner.Run(graph, Folder, Folder);
        Assert.Equal([target], run[2].Files);
        Assert.IsType<string>(Assert.Single(run[3].Ports["attribute"].Series!.Rows).Value);
        Assert.Equal("a.txt", File.ReadAllText(target));
    }

    [Fact]
    public void HashFilesRejectsAWindowsReparseEntryOnRun()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var target = _folder.CreateSubdirectory("target").FullName;
        var junction = Path.Combine(Folder, "junction");
        using var mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe",
            $"/d /c mklink /J \"{junction}\" \"{target}\"") { RedirectStandardError = true, UseShellExecute = false })!;
        mklink.WaitForExit();
        Assert.True(mklink.ExitCode == 0, mklink.StandardError.ReadToEnd());
        try
        {
            var output = NodeRegistry.Get("hash-files").Evaluate(new(Folder, Folder, new Dictionary<string, string>(), new([junction]), null, default));
            Assert.Empty(output.Files);
            var rejection = Assert.Single(output.Effect!.Diagnostics);
            Assert.Equal(junction, rejection.Path);
            Assert.Contains("link", rejection.Reason);
        }
        finally { Directory.Delete(junction); }
    }

    [Fact]
    public void HashFilesPreviewsTheOriginalButNeverHashesItsReplacementOnRun()
    {
        var path = FileIn("input", "a.txt");
        var replacement = FileIn("input", "replacement.txt");
        var graph = new GraphData([Source("input"), Set("Hash", literal: "stale"), Rename("^a$", "saved"),
            Rename("^replacement$", "a"), Node("hash-files")],
            [FileLink(0, 1), FileLink(0, 2), FileLink(2, 3), FileLink(1, 4)]);

        var preview = WorkflowRunner.Preview(graph, Folder, Folder)[4];
        Assert.Equal([path, replacement], preview.Files);
        var originalDigest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));
        Assert.Equal(originalDigest, preview.AttributeAt("Hash", 0));
        Assert.Empty(preview.Effect!.Diagnostics);
        Assert.Equal("a.txt", File.ReadAllText(path));
        Assert.Equal("replacement.txt", File.ReadAllText(replacement));
        var run = WorkflowRunner.Run(graph, Folder, Folder)[4];
        Assert.False(run.PreviewDeferred);
        Assert.Empty(run.Files);
        Assert.Empty(run.AttributesFor(path));
        Assert.Contains(run.Effect!.Diagnostics, diagnostic => diagnostic.Path == path && diagnostic.Reason.Contains("changed"));
        Assert.Equal("replacement.txt", File.ReadAllText(path));
    }

    [Theory]
    [InlineData("\u202A320\u00A0×\u202F200\u202C", "320 x 200")]
    [InlineData("  “São\u200B Paulo”\t—\n‘edição’…\0  ", "\"São Paulo\" - 'edição'...")]
    [InlineData("  Relatório  final  😀  ", "Relatório  final  😀")]
    public void PropertyTextUsesPlainFormattingWithoutStrippingAccents(string raw, string expected)
    {
        Assert.Equal(expected, FileAttributeValues.NormalizeProperty(raw));
    }

    [Fact]
    public void ImageDimensionsAreCleanOnBothOutputsAndMatchASimpleRegex()
    {
        var path = Path.Combine(_folder.CreateSubdirectory("images").FullName, "sample.png");
        File.WriteAllBytes(path, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAwAAAADCAAAAACCSLHuAAAADElEQVR4nGNgIAoAAAAnAAHKRxGqAAAAAElFTkSuQmCC"));
        var results = Preview([Source("images"), ReadProperty("System.Image.Dimensions", "Dimensions"),
            Node("regex", ("value", ""), ("pattern", @"^(\d+)\s*x\s*\d+$"), ("group", "1"))],
            [FileLink(0, 1), new(1, 2, "attribute", "value")]);

        Assert.Contains(results[1].AttributesFor(path), pair => pair.Key == "Dimensions" && pair.Value == "12 x 3");
        Assert.Equal("12 x 3", Assert.Single(results[1].Ports["attribute"].Series!.Rows).Value);
        Assert.Equal("12", Assert.Single(results[2].Series!.Rows).Value);
    }

    [Fact]
    public void SeriesZipPositionallyUsingFirstSourcesAndRejectUnequalLengths()
    {
        var a = FileIn("left", "a.png");
        var b = FileIn("left", "b.png");
        FileIn("right", "x.gif");
        FileIn("right", "y.txt");
        var nodes = new[] { Source("left"), Sort(), ReadProperty("System.FileName", "Name"), Source("right"), Sort(), ReadProperty("System.FileExtension", "Extension"),
            Node("concat", ("value", ""), ("right", "")) };
        var links = new[] { FileLink(0, 1), FileLink(1, 2), FileLink(3, 4), FileLink(4, 5),
            new SavedLink(2, 6, "attribute", "value"), new SavedLink(5, 6, "attribute", "right") };
        Assert.Equal([new ValueRow(a, "a.png.gif"), new ValueRow(b, "b.png.txt")], Preview(nodes, links)[6].Series!.Rows);
        FileIn("right", "z.jpg");
        Assert.Contains("same number of rows", Preview(nodes, links)[6].Error);
    }

    [Fact]
    public void RegexNoMatchSurvivesSetReadAndRemoveWithoutBecomingAnEmptyString()
    {
        var a = FileIn("left", "a.png");
        var b = FileIn("left", "b.png");
        var nodes = new[] { Source("left"), Sort(), ReadProperty("System.FileName", "Name"), Node("regex", ("value", ""), ("pattern", "^a()"), ("group", "1")),
            Set("Captured"), Read("Captured"), Node("remove-attribute", ("attribute", "captured")), Read("Captured") };
        var links = new[] { FileLink(0, 1), FileLink(1, 2), new SavedLink(2, 3, "attribute", "value"),
            FileLink(2, 4), new SavedLink(3, 4, "value", "value"), FileLink(4, 5), FileLink(5, 6), FileLink(6, 7) };
        var results = Preview(nodes, links);
        Assert.Equal([new ValueRow(a, ""), new ValueRow(b, null)], results[3].Series!.Rows);
        Assert.Equal(results[3].Series!.Rows, results[5].Ports["attribute"].Series!.Rows);
        Assert.Contains(results[4].AttributesFor(a), attribute => attribute.Key == "Captured" && attribute.Value == "");
        Assert.DoesNotContain(results[4].AttributesFor(b), attribute => attribute.Key == "Captured");
        Assert.All(results[7].Ports["attribute"].Series!.Rows, row => Assert.Null(row.Value));
        Assert.Equal("a.png", File.ReadAllText(a));
        Assert.Equal("b.png", File.ReadAllText(b));
    }

    [Theory]
    [InlineData("Number", "0")]
    [InlineData("Boolean", "false")]
    public void ScalarAttributeValuesAreNotMissing(string type, string literal)
    {
        var path = FileIn("left", "a.png");
        var results = Preview([Source("left"), Set("Flag", type, literal), Read("Flag", type)], [FileLink(0, 1), FileLink(1, 2)]);
        Assert.Contains(results[1].AttributesFor(path), attribute => attribute.Key == "Flag" && attribute.Value == literal);
        Assert.Equal(literal, Assert.Single(results[2].Ports["attribute"].Series!.Rows).DisplayValue);
    }

    [Theory]
    [InlineData("is-string", "String", "true")]
    [InlineData("is-number", "Number", "true")]
    [InlineData("is-bool", "Boolean", "true")]
    [InlineData("is-string", "Number", "false")]
    [InlineData("format-string", "String", "003")]
    public void UnaryValueNodesKeepMissingRowsAndTheOriginalSourceEpoch(string kind, string type, string expected)
    {
        FileIn("earlier", "old.txt");
        var present = FileIn("input", type == "Boolean" ? "atrue.txt" : "a003.txt");
        var missing = FileIn("input", "b.txt");
        var target = Node(kind, ("value", ""));
        if (kind == "format-string")
            target.Parameters["operation"] = "2";
        var graph = new GraphData([
            Source("earlier"), Rename("^old$", "new"), Source("input"), Sort(), ReadProperty("System.FileName", "Name"),
            Node("regex", ("value", ""), ("pattern", @"^a([^.]+)\."), ("group", "1")),
            Node("convert", ("value", ""), ("input-type", "String"), ("output-type", type)), target
        ], [FileLink(0, 1), FileLink(2, 3), FileLink(3, 4), new(4, 5, "attribute", "value"),
            new(5, 6, "value", "value"), new(6, 7, "value", "value")]);
        foreach (var results in new[] { WorkflowRunner.Preview(graph, Folder, Folder), WorkflowRunner.Run(graph, Folder, Folder) })
        {
            Assert.Null(results[7].Error);
            var operand = Assert.IsType<ValueSeries>(results[6].Series);
            var output = Assert.IsType<ValueSeries>(results[7].Series);
            Assert.True(operand.SourceEpoch > 0);
            Assert.Equal(operand.SourceEpoch, output.SourceEpoch);
            Assert.Equal(operand.Name, output.Name);
            Assert.Equal([new ValueRow(present, kind == "format-string" ? expected : (IComparable)bool.Parse(expected)),
                new ValueRow(missing, null)], output.Rows);
        }
    }

    [Fact]
    public void OrdinaryFieldsDoNotAcceptEvenASingleValueSeries()
    {
        FileIn("left", "a.png");
        var results = Preview([Source("left"), ReadProperty("System.FileName", "Name"), Source("unused")], [FileLink(0, 1), new(1, 2, "attribute", "value")]);
        Assert.Contains("requires a scalar value", results[2].Error);
    }

    [Fact]
    public void SetAttributeRejectsConflictingDuplicateSourceRows()
    {
        FileIn("left", "a.png");
        FileIn("right", "x.gif");
        FileIn("right", "y.txt");
        var nodes = new[] { Source("left"), Node("file-set-operations"), ReadProperty("System.FileExtension", "Extension"), Source("right"), Sort(), ReadProperty("System.FileExtension", "Extension"),
            Node("concat", ("value", ""), ("right", "")), Set("Combined") };
        var links = new[] { FileLink(0, 1), new SavedLink(0, 1, "files", "files-b"), FileLink(1, 2), FileLink(3, 4), FileLink(4, 5),
            new SavedLink(2, 6, "attribute", "value"), new SavedLink(5, 6, "attribute", "right"), FileLink(0, 7), new SavedLink(6, 7, "value", "value") };
        Assert.Contains("Conflicting values", Preview(nodes, links)[7].Error);
    }

    [Fact]
    public void SetAttributeRejectsUnmatchedSourceRows()
    {
        FileIn("left", "a.png");
        FileIn("right", "a.png");
        var nodes = new[] { Source("left"), ReadProperty("System.FileName", "Name"), Source("right"), Set("Foreign") };
        var links = new[] { FileLink(0, 1), FileLink(2, 3), new SavedLink(1, 3, "attribute", "value") };
        Assert.Contains("No selected file matches", Preview(nodes, links)[3].Error);
    }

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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TransformedSeriesCannotTagReplacementAtTheSamePath(bool copy)
    {
        var target = _folder.CreateSubdirectory("target").FullName;
        var source = copy ? _folder.CreateSubdirectory("incoming").FullName : target;
        var original = Path.Combine(target, "a.txt");
        var replacement = Path.Combine(source, copy ? "a.txt" : "b.txt");
        var archived = Path.Combine(target, "archived.txt");
        File.WriteAllText(original, "original");
        File.WriteAllText(replacement, "replacement");
        var graph = new GraphData([
            Node("goto", ("value", target)), Node("select-range", ("value", "0"), ("end", "0")),
            SetTag("old"), Node("read-attribute", ("attribute", "Tag"), ("type", "String")),
            Rename("^a$", "archived"), Node("goto", ("value", source)),
            copy ? Node("copy", ("value", target)) : Rename("^b$", "a"),
            Node("concat", ("value", ""), ("right", "!")), SetTag(""),
            Node("split", ("value", "Tag == old!")), Node("remove")
        ], [FileLink(0, 1), FileLink(1, 2), FileLink(2, 3), FileLink(1, 4), FileLink(copy ? 5 : 0, 6),
            new(3, 7, "attribute", "value"), FileLink(6, 8), new(7, 8, "value", "value"), FileLink(8, 9),
            new(9, 10, "matched", "files")]);

        var preview = WorkflowRunner.Preview(graph, Folder, Folder);
        Assert.Equal("original", File.ReadAllText(original));
        Assert.Equal("replacement", File.ReadAllText(replacement));
        Assert.False(File.Exists(archived));
        var run = WorkflowRunner.Run(graph, Folder, Folder);
        Assert.True(File.Exists(original), "The old file's tag must not select the replacement for Remove.");
        Assert.Equal("replacement", File.ReadAllText(original));
        Assert.Equal("original", File.ReadAllText(archived));
        foreach (var result in new[] { preview, run })
        {
            Assert.Equal(original, Assert.Single(result[6].Files));
            Assert.Equal("old!", Assert.Single(result[7].Series!.Rows).Value);
            Assert.Contains("no longer current", result[8].Error);
            Assert.Empty(result[10].PlannedRemovals);
        }
    }

    [Fact]
    public void BooleanSplitRejectsAnOldValueForAReplacementAtTheSamePath()
    {
        var original = FileIn("input", "a.txt");
        var replacement = FileIn("input", "b.txt");
        File.WriteAllText(original, "original");
        File.WriteAllText(replacement, "replacement");
        var graph = new GraphData([
            Node("goto", ("value", "input")), Node("select-range", ("value", "0"), ("end", "0")),
            SetTag("old"), Node("read-attribute", ("attribute", "Tag"), ("type", "String")),
            Node("contains", ("value", ""), ("search", "old")), Rename("^a$", "archived"), Rename("^b$", "a"),
            Node("split", ("value", "")), Node("remove"), Node("remove")
        ], [FileLink(0, 1), FileLink(1, 2), FileLink(2, 3), new(3, 4, "attribute", "value"), FileLink(1, 5), FileLink(0, 6),
            FileLink(6, 7), new(4, 7, "value", "condition"), new(7, 8, "matched", "files"), new(7, 9, "unmatched", "files")]);
        var preview = WorkflowRunner.Preview(graph, Folder, Folder);
        Assert.Equal("original", File.ReadAllText(original));
        Assert.Equal("replacement", File.ReadAllText(replacement));
        var run = WorkflowRunner.Run(graph, Folder, Folder);
        Assert.Equal("replacement", File.ReadAllText(original));
        Assert.Equal("original", File.ReadAllText(Path.Combine(Folder, "input", "archived.txt")));
        foreach (var results in new[] { preview, run })
        {
            Assert.Equal(original, Assert.Single(results[6].Files));
            Assert.Contains("source file 'a.txt' is no longer current", results[7].Error);
            Assert.Empty(results[8].PlannedRemovals);
            Assert.Empty(results[9].PlannedRemovals);
        }
    }

    [Fact]
    public void WindowsNumberAgreesBetweenAttributeMapAndWire()
    {
        if (!OperatingSystem.IsWindows())
            return;
        // A 16x16 JPEG with EXIF ExposureTime set to the rational 1/3.
        var photo = Path.Combine(Folder, "photo.jpg");
        File.WriteAllBytes(photo, Convert.FromBase64String(
            "/9j/4QA8RXhpZgAASUkqAAgAAAABAGmHBAABAAAAGgAAAAAAAAABAJqCBQABAAAALAAAAAAAAAABAAAAAwAAAP/gABBKRklGAAECAAABAAEAAP/+AA9MYXZjNjMuMS4xMDEA/9sAQwAIBAQEBAQFBQUFBQUGBgYGBgYGBgYGBgYGBwcHCAgIBwcHBgYHBwgICAgJCQkICAgICQkKCgoMDAsLDg4OEREU/8QATAABAQAAAAAAAAAAAAAAAAAAAAYBAQEAAAAAAAAAAAAAAAAAAAYHEAEAAAAAAAAAAAAAAAAAAAAAEQEAAAAAAAAAAAAAAAAAAAAA/8AAEQgAEAAQAwEiAAIRAAMRAP/aAAwDAQACEQMRAD8AiwBNf3//2Q=="));
        const string expected = "0.333333333333333";
        var graph = new GraphData([
            Node("goto", ("value", Folder)),
            Node("read-property", ("value", "System.Photo.ExposureTime"), ("attribute", "Exposure")),
            Node("split", ("value", $"Exposure == {expected}")),
            Node("read-attribute", ("attribute", "Exposure"), ("type", "Number"))
        ], [FileLink(0, 1), FileLink(1, 2), FileLink(1, 3)]);
        var result = WorkflowRunner.Preview(graph, Folder, Folder);
        var row = Assert.Single(result[1].Ports["attribute"].Series!.Rows);
        Assert.Equal(0.333333333333333m, Assert.IsType<decimal>(row.Value));
        Assert.Equal(photo, Assert.Single(result[2].Files));
        Assert.Equal(row, Assert.Single(result[3].Ports["attribute"].Series!.Rows));
        Assert.Equal(expected, Assert.Single(result[1].AttributesFor(photo)).Value);
    }

    private static SavedNode SetTag(string value) => Node("set-attribute", ("attribute", "Tag"), ("value", value), ("type", "String"));
    private static SavedNode Rename(string pattern, string replacement) => Node("rename", ("value", pattern), ("replacement", replacement));

    private string FileIn(string folder, string name)
    {
        var path = Path.Combine(_folder.CreateSubdirectory(folder).FullName, name);
        File.WriteAllText(path, name);
        return path;
    }

    private SavedNode Source(string folder) => Node("goto", ("value", Path.Combine(Folder, folder)));
    private static SavedNode Sort() => Node("sort", ("value", "System.FileName"), ("descending", "false"));
    private static SavedNode ReadProperty(string property, string name) => Node("read-property", ("value", property), ("attribute", name));
    private static SavedNode Read(string name, string type = "String") => Node("read-attribute", ("attribute", name), ("type", type));
    private static SavedNode Set(string name, string type = "String", string literal = "") => Node("set-attribute", ("attribute", name), ("type", type), ("value", literal));
    private static SavedNode Node(string kind, params (string Id, string Value)[] parameters) => new(kind, 0, 0, parameters.ToDictionary(p => p.Id, p => p.Value));
    private static SavedLink FileLink(int from, int to) => new(from, to, "files", "files");
    private IReadOnlyDictionary<int, NodeResult> Preview(SavedNode[] nodes, SavedLink[] links) => WorkflowRunner.Preview(new(nodes, links), Folder, Folder);
}
