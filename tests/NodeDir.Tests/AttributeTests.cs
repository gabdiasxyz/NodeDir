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
            Assert.Equal(new string?[] { contents, null, "// café\n", "ÿ\0þ", "", contents }, series.Rows.Select(row => (string?)row.Value));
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
    [InlineData("field")]
    [InlineData("promoted")]
    [InlineData("wired-default")]
    [InlineData("cli-override")]
    public void SavedReplaceTextAttributeNameUsesRowMasksOnlyInAuthoredText(string source)
    {
        const string mask = "Tag{#}";
        var first = FileIn("input", "a.txt");
        var second = FileIn("input", "b.txt");
        var original = new[] { File.ReadAllBytes(first), File.ReadAllBytes(second) };
        var graph = new GraphData([
            Source("input"), Node("sort", ("value", "System.FileName"), ("descending", "false")),
            Set("Tag0", literal: "zero"), Set("Tag1", literal: "one"),
            Node("replace-text", ("attribute", source == "field" ? mask : "dormant")),
            .. (source != "field" ? new SavedNode[] { new("input", 0, 0,
                new() { ["set-default"] = "true", ["default-value"] = mask }, Port: new("tag", "Attribute Name", PortType.String)) } : []),
            .. (source == "wired-default" ? new[] { Node("build-string", ("value", "Tag{{#}}")) } : [])],
            [FileLink(0, 1), FileLink(1, 2), FileLink(2, 3), FileLink(3, 4),
            .. (source != "field" ? new SavedLink[] { new(5, 4, "port", "attribute") } : []),
            .. (source == "wired-default" ? new SavedLink[] { new(6, 5, "value", "default-value") } : [])]);
        var path = Path.Combine(Folder, "replace.ndir");
        ProjectFile.Save(path, graph, new(), Folder);
        graph = ProjectFile.Load(path).Graph;
        if (source == "cli-override")
            graph.Nodes[5] = graph.Nodes[5] with { CliInput = new([], Scalar: mask) };

        bool authored = source is "field" or "promoted";
        CheckResult(WorkflowRunner.Preview(graph, Folder, Folder)[4]);
        CheckBytes(original);
        CheckResult(WorkflowRunner.Run(graph, Folder, Folder)[4]);
        var expected = authored ? new[] { "zero"u8.ToArray(), "one"u8.ToArray() } : original;
        CheckBytes(expected);

        File.WriteAllBytes(first, original[0]);
        File.WriteAllBytes(second, original[1]);
        var journal = new DebugFileJournal(1024 * 1024);
        try
        {
            CheckResult(WorkflowRunner.Run(graph, Folder, Folder, journal: journal)[4]);
            CheckBytes(expected);
            Assert.Equal(authored, journal.HasChanges);
            Assert.Null(journal.Failure);
        }
        finally { journal.Revert(); }
        CheckBytes(original);
        Assert.Equal(new[] { first, second }, Directory.GetFileSystemEntries(Path.GetDirectoryName(first)!).Order());

        void CheckResult(NodeResult result)
        {
            Assert.Null(result.Error);
            Assert.Equal(authored ? 2 : 0, result.Effect!.Succeeded);
            if (authored)
                Assert.Empty(result.Effect.Diagnostics);
            else
            {
                Assert.Equal(2, result.Effect.Diagnostics.Count);
                Assert.All(result.Effect.Diagnostics, diagnostic => Assert.Contains(mask, diagnostic.Reason));
            }
        }

        void CheckBytes(byte[][] bytes)
        {
            Assert.Equal(bytes[0], File.ReadAllBytes(first));
            Assert.Equal(bytes[1], File.ReadAllBytes(second));
        }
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
    [InlineData("field")]
    [InlineData("subnet")]
    [InlineData("promoted")]
    [InlineData("wired-default")]
    [InlineData("cli-override")]
    public void SavedSetAttributeValueUsesRowMasksOnlyInAuthoredText(string source)
    {
        const string mask = "tag-{##}";
        var files = new[] { FileIn("input", "a.txt"), FileIn("input", "b.txt") };
        var set = Set("Tag", literal: source == "field" ? mask : "dormant");
        var nodes = new List<SavedNode> { Source("input"), Sort(), set };
        var links = new List<SavedLink> { FileLink(0, 1), FileLink(1, 2) };
        if (source == "subnet")
            nodes[2] = new("subnet", 0, 0, new() { ["tag"] = mask }, Name: "Annotate", Network: new([
                new("input", 0, 0, new(), Port: new("files", "Files", PortType.Files)),
                new("input", 0, 0, new(), Port: new("tag", "Tag", PortType.String, new("tag", "Tag", PortType.String, ""))),
                set, new("output", 0, 0, new(), Port: new("result", "Result", PortType.Files))],
                [new(0, 2, "port", "files"), new(1, 2, "port", "value"), new(2, 3, "files", "port")]));
        else if (source != "field")
        {
            nodes.Add(new("input", 0, 0, new() { ["set-default"] = "true", ["default-value"] = mask },
                Port: new("tag", "Tag", PortType.String)));
            links.Add(new(3, 2, "port", "value"));
            if (source == "wired-default")
            {
                nodes.Add(Node("build-string", ("value", "tag-{{##}}")));
                links.Add(new(4, 3, "value", "default-value"));
            }
        }
        var path = Path.Combine(Folder, "set.ndir");
        ProjectFile.Save(path, new([.. nodes], [.. links]), new(), Folder);
        var graph = ProjectFile.Load(path).Graph;
        if (source == "cli-override")
            graph.Nodes[3] = graph.Nodes[3] with { CliInput = new([], Scalar: mask) };

        string[] expected = source is "wired-default" or "cli-override" ? [mask, mask] : ["tag-00", "tag-01"];
        Check(WorkflowRunner.Preview(graph, Folder, Folder)[2]);
        Check(WorkflowRunner.Run(graph, Folder, Folder)[2]);

        void Check(NodeResult result)
        {
            Assert.Null(result.Error);
            var output = source == "subnet" ? result.Ports["result"] : result;
            Assert.Equal(files, output.Files);
            Assert.Equal(expected, Enumerable.Range(0, files.Length).Select(row => output.AttributeAt("Tag", row)));
        }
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
                new("split", 0, 0, new() { ["value"] = $"[{name}] == 'custom'" }),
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
                new("split", 0, 0, new() { ["value"] = "Tag == 'prefix.png'" })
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
            Node("split", ("value", "Tag == 'old!'")), Node("remove")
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

    [Theory]
    [InlineData("value", "{#}0", new[] { "false", "10", "20" }, 0, "Invalid JSON Value")]
    [InlineData("value", "-$(1 - [Row Index])", new[] { "-1", "-0", "false" }, 2, "Invalid JSON Value")]
    [InlineData("value", "$(12 / [Row Index])", new[] { "false", "12", "6" }, 0, "divide by zero")]
    [InlineData("field", "flag$((12 / [Row Index]) * 0)", new[] { "false", "true", "true" }, 0, "divide by zero")]
    [InlineData("source-attribute", "Json$((12 / [Row Index]) * 0)", new[] { "false", "true", "true" }, 0, "divide by zero")]
    public void SavedEditJsonFileIsolatesInvalidParameterRows(string parameter, string template, string[] expected, int failed, string diagnostic)
    {
        var files = new[] { FileIn("input", "a.json"), FileIn("input", "b.json"), FileIn("input", "c.json") };
        const string original = "{\"flag0\":false}";
        foreach (var file in files) File.WriteAllText(file, original);
        var before = files.Select(File.ReadAllBytes).ToArray();
        var edit = SubnetTemplate.Instantiate("template:edit-json-file");
        edit.Parameters["field"] = "flag0";
        edit.Parameters["value"] = "true";
        if (parameter == "source-attribute") edit.Network!.Nodes[3].Parameters[parameter] = template;
        else edit.Parameters[parameter] = template;
        var graph = new GraphData([Source("input"), Set("Json0", literal: original), edit], [FileLink(0, 1), FileLink(1, 2)]);
        var project = Path.Combine(Folder, "edit.ndir");
        ProjectFile.Save(project, graph, new(), Folder);
        var loaded = ProjectFile.Load(project);

        var preview = WorkflowRunner.Preview(loaded.Graph, Folder, loaded.Folder)[2];
        Check(preview);
        Assert.Equal(Enumerable.Range(0, files.Length).Select(row => row == failed ? PreviewFileEffect.None : PreviewFileEffect.Changed),
            Enumerable.Range(0, files.Length).Select(preview.PreviewEffectAt));
        for (var row = 0; row < files.Length; row++) Assert.Equal(before[row], File.ReadAllBytes(files[row]));
        Check(WorkflowRunner.Run(loaded.Graph, Folder, loaded.Folder)[2]);
        Assert.Equal(expected.Select(value => "{\"flag0\":" + value + "}"), files.Select(File.ReadAllText));
        Assert.Equal(before[failed], File.ReadAllBytes(files[failed]));

        void Check(NodeResult result)
        {
            Assert.Null(result.Error);
            Assert.Equal(files, result.Files);
            Assert.Null(result.Children![2].Error);
            var editor = result.Children[3];
            Assert.Null(editor.Error);
            Assert.Equal(2, editor.Effect!.Succeeded);
            var error = Assert.Single(editor.Effect.Diagnostics);
            Assert.False(error.Skipped);
            Assert.Equal(files[failed], error.Path);
            Assert.Contains(diagnostic, error.Reason);
            Assert.Equal(2, result.Children[4].Effect!.Succeeded);
        }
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
}
