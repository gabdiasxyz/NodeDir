using NodeDir.Core;
using Xunit;

namespace NodeDir.Tests;

public sealed class AttributeTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory();
    private string Folder => _folder.FullName;
    public void Dispose() => _folder.Delete(recursive: true);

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
    public void HashFilesDoesNotHashAReplacementAtACachedPath()
    {
        var path = FileIn("input", "a.txt");
        var replacement = FileIn("input", "replacement.txt");
        var graph = new GraphData([Source("input"), Set("Hash", literal: "stale"), Rename("^a$", "saved"),
            Rename("^replacement$", "a"), Node("hash-files")],
            [FileLink(0, 1), FileLink(0, 2), FileLink(2, 3), FileLink(1, 4)]);

        AssertRejected(WorkflowRunner.Preview(graph, Folder, Folder)[4]);
        Assert.Equal("a.txt", File.ReadAllText(path));
        Assert.Equal("replacement.txt", File.ReadAllText(replacement));
        AssertRejected(WorkflowRunner.Run(graph, Folder, Folder)[4]);
        Assert.Equal("replacement.txt", File.ReadAllText(path));

        void AssertRejected(NodeResult output)
        {
            Assert.False(output.PreviewDeferred);
            Assert.Empty(output.Files);
            Assert.Empty(output.AttributesFor(path));
            Assert.Contains(output.Effect!.Diagnostics, diagnostic => diagnostic.Path == path && diagnostic.Reason.Contains("changed"));
        }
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
