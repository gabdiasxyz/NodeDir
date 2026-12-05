using NodeDir.Core;

namespace NodeDir.Tests;

public sealed class SequenceTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("ndir-sequence-");
    private string Folder => _folder.FullName;
    public void Dispose() => _folder.Delete(recursive: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PromotedPrependPreservesReferencedSequenceInSelectedSeriesOrder(bool conditional)
    {
        var files = _folder.CreateSubdirectory("files");
        File.WriteAllText(Path.Combine(files.FullName, "a.txt"), "alpha");
        File.WriteAllText(Path.Combine(files.FullName, "z.txt"), "zulu {#} {Sequence}");
        var prepend = SubnetTemplate.Instantiate("template:prepend-text") with
        { Parameters = new() { ["extra"] = "{Sequence}:{{#}}:", ["sequence"] = "{###}", ["text"] = "" } };
        prepend = prepend with { Network = prepend.Network! with { Nodes = [.. prepend.Network.Nodes,
            new("input", 0, 0, new(), Port: new("sequence", "Sequence", PortType.String,
                new("sequence", "Sequence", PortType.String, "")))] } };
        var graph = new GraphData([
            new("goto", 0, 0, new() { ["value"] = "files" }),
            new("sort", 0, 0, new() { ["value"] = "System.FileName", ["descending"] = "true" }),
            new("read-text", 0, 0, new()), prepend,
            .. (conditional ? new SavedNode[] { new("branch", 0, 0, new() { ["condition"] = "false" }) } : [])],
            [new(0, 1, "files", "files"), new(1, 2, "files", "files"), new(2, 3, "text", "text")]);
        foreach (var result in new[] { WorkflowRunner.Preview(graph, Folder, Folder)[3], WorkflowRunner.Run(graph, Folder, Folder)[3] })
        {
            Assert.Null(result.Error);
            var rows = Assert.IsType<ValueSeries>(result.Ports["result"].Series).Rows;
            Assert.Equal(new[] { "z.txt", "a.txt" }, rows.Select(row => Path.GetFileName(row.SourcePath)));
            Assert.Equal(new object[] { "000:{#}:zulu {#} {Sequence}", "001:{#}:alpha" }, rows.Select(row => row.Value));
        }
    }

    [Fact]
    public void ExtensionFilterUsesEachSelectedOccurrenceInsteadOfTheFirstExtension()
    {
        foreach (var name in new[] { "a.000", "b.001", "c.001" }) File.WriteAllText(Path.Combine(Folder, name), name);
        var graph = new GraphData([
            new("goto", 0, 0, new() { ["value"] = "." }),
            new("sort", 0, 0, new() { ["value"] = "System.FileName", ["descending"] = "false" }),
            new("filter-by-extension", 0, 0, new() { ["value"] = ".{###}" })],
            [new(0, 1, "files", "files"), new(1, 2, "files", "files")]);
        foreach (var result in new[] { WorkflowRunner.Preview(graph, Folder, Folder)[2], WorkflowRunner.Run(graph, Folder, Folder)[2] })
            Assert.Equal(new[] { "a.000", "b.001" }, result.Files.Select(Path.GetFileName));
    }

    [Fact]
    public void ConditionComparesLiteralSequenceAndReferenceSpelling()
    {
        var graph = new GraphData([new("compare", 0, 0, new() { ["value"] = "{{#}} {{InputA}} {{{{x}}}}", ["right"] = "", ["type"] = "String",
            ["condition"] = "InputA == '{#} {InputA} {{x}}'" })], []);
        Assert.Equal("true", WorkflowRunner.Preview(graph, Folder, Folder)[0].Scalar);
        Assert.Equal("true", WorkflowRunner.Run(graph, Folder, Folder)[0].Scalar);
    }

    [Fact]
    public void RegexPatternKeepsNativeEscapedBracesLiteral()
    {
        var graph = new GraphData([new("regex-match", 0, 0, new() { ["value"] = "{{#}}", ["pattern"] = @"^\{#}$" })], []);
        Assert.Equal("true", WorkflowRunner.Preview(graph, Folder, Folder)[0].Scalar);
        Assert.Equal("true", WorkflowRunner.Run(graph, Folder, Folder)[0].Scalar);
    }

    [Fact]
    public void CountedLoopWithoutAFileBindingUsesScalarZero()
    {
        var loop = Guid.NewGuid();
        var graph = new GraphData([
            new("for-loop-in", 0, 0, new() { ["value"] = "seed-{###}", ["iterations"] = "2" }, LoopId: loop),
            new("for-loop-metadata", 0, 0, new(), LoopId: loop), new("for-loop-out", 0, 0, new(), LoopId: loop)],
            [new(0, 2, "item", "result")]);
        foreach (var result in new[] { WorkflowRunner.Preview(graph, Folder, Folder)[2], WorkflowRunner.Run(graph, Folder, Folder)[2] })
        {
            Assert.Equal("seed-000", result.Scalar);
            Assert.Equal(new[] { "seed-000", "seed-000" }, result.Iterations.Select(iteration => iteration.OriginalItem.Scalar));
        }
    }

    [Fact]
    public void SetAttributeSequencesKeepDuplicateRowsAndSeparateSampleNumbers()
    {
        File.WriteAllText(Path.Combine(_folder.CreateSubdirectory("files").FullName, "a.txt"), "a");
        var graph = new GraphData([new("watch-folder", 0, 0, new() { ["value"] = "files" }),
            new("goto", 0, 0, new() { ["value"] = "files" }), new("file-set-operations", 0, 0, new()),
            new("set-attribute", 0, 0, new() { ["attribute"] = "Ordinal", ["type"] = "String", ["value"] = "{##}" })],
            [new(0, 2, "files", "files"), new(1, 2, "files", "files-b"), new(2, 3, "files", "files")]);
        var result = WorkflowRunner.Preview(graph, Folder, Folder, watchPlaceholders: "first.txt, second.txt")[3];
        Assert.Equal(new[] { "00", "01" }, Values(false));
        Assert.Equal(new[] { "00", "01" }, Values(true));

        IEnumerable<string> Values(bool samples) => Enumerable.Range(0, result.Files.Count)
            .Where(row => result.IsPlaceholderAt(row) == samples)
            .Select(row => Assert.Single(result.AttributesAt(row), attribute => attribute.Key == "Ordinal").Value);
    }

    [Fact]
    public void EditJsonFormatsFieldAndNumericValueForEachDocument()
    {
        foreach (var name in new[] { "a.json", "b.json" }) File.WriteAllText(Path.Combine(Folder, name), "{\"key0\":0,\"key1\":0}");
        var graph = new GraphData([new("goto", 0, 0, new() { ["value"] = "." }),
            new("sort", 0, 0, new() { ["value"] = "System.FileName", ["descending"] = "false" }),
            new("edit-json", 0, 0, new() { ["field"] = "key{#}", ["value"] = "{\"outer\":{\"index\":{#}}}" })],
            [new(0, 1, "files", "files"), new(1, 2, "files", "files")]);
        foreach (var result in new[] { WorkflowRunner.Preview(graph, Folder, Folder)[2], WorkflowRunner.Run(graph, Folder, Folder)[2] })
            Assert.Equal(new object[] { "{\"key0\":{\"outer\":{\"index\":0}},\"key1\":0}", "{\"key0\":0,\"key1\":{\"outer\":{\"index\":1}}}" },
                result.Ports["text"].Series!.Rows.Select(row => row.Value));
    }

    [Fact]
    public void CopyUsesEachOccurrenceDestinationAndPublishesItsRoot()
    {
        var files = _folder.CreateSubdirectory("files");
        foreach (var name in new[] { "a.txt", "b.txt" }) File.WriteAllText(Path.Combine(files.FullName, name), name);
        var graph = new GraphData([new("goto", 0, 0, new() { ["value"] = "files" }),
            new("sort", 0, 0, new() { ["value"] = "System.FileName", ["descending"] = "false" }),
            new("copy", 0, 0, new() { ["value"] = "out-{#}" })],
            [new(0, 1, "files", "files"), new(1, 2, "files", "files")]);
        var expected = new[] { Path.Combine(Folder, "out-0", "a.txt"), Path.Combine(Folder, "out-1", "b.txt") };
        var planned = WorkflowRunner.Preview(graph, Folder, Folder)[2];
        Assert.Equal(expected, planned.Files);
        Assert.All(expected, file => Assert.False(File.Exists(file)));
        var result = WorkflowRunner.Run(graph, Folder, Folder)[2];
        Assert.Equal(expected, result.Files);
        Assert.Equal(expected.Select(Path.GetDirectoryName), result.FileRoots);
        Assert.Equal(new[] { "a.txt", "b.txt" }, result.Files.Select(File.ReadAllText));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OpenWithAuthorizesExactPerRowExecutablesOnlyAtRunTime(bool promoted)
    {
        var files = _folder.CreateSubdirectory("files");
        var documents = new[] { "a.txt", "b.txt" }.Select(name => Path.Combine(files.FullName, name)).ToArray();
        var apps = new[] { "Viewer00.exe", "Viewer01.exe" }.Select(name => Path.Combine(Folder, name)).ToArray();
        foreach (var file in documents.Concat(apps)) File.WriteAllText(file, "fixture");
        var template = Path.Combine(Folder, "Viewer{##}.exe");
        var open = new SavedNode("open-with", 0, 0, new() { ["application"] = template });
        var target = promoted ? new("subnet", 0, 0, new() { ["application"] = template }, Name: "Open each document", Network: new([
            new("input", 0, 0, new(), Port: new("files", "Files", PortType.Files)),
            new("input", 0, 0, new(), Port: new("application", "Application", PortType.String, OpenWithNode.ApplicationParameter)),
            open, new("output", 0, 0, new(), Port: new("result", "Result", PortType.Files))],
            [new(0, 2, "port", "files"), new(1, 2, "port", "application"), new(2, 3, "files", "port")])) : open;
        var graph = new GraphData([new("goto", 0, 0, new() { ["value"] = "files" }),
            new("sort", 0, 0, new() { ["value"] = "System.FileName", ["descending"] = "false" }),
            target],
            [new(0, 1, "files", "files"), new(1, 2, "files", "files")]);
        Assert.Empty(OpenWithAuthorization.ConfiguredApplications(graph));
        var approvals = new List<string>();
        var launches = new List<(string Application, string Document)>();
        var authorization = new OpenWithAuthorization([], start => launches.Add((start.FileName, Assert.Single(start.ArgumentList))),
            (app, _) => { approvals.Add(app); return app == apps[1]; });
        Assert.Equal(documents, WorkflowRunner.Preview(graph, Folder, Folder)[2].Files);
        var journal = new DebugFileJournal(1024 * 1024);
        Assert.Contains("cannot run in Debug Mode", WorkflowRunner.Run(graph, Folder, Folder, journal: journal, openWith: authorization)[2].Error);
        Assert.Empty(approvals);
        Assert.Empty(launches);
        Assert.Equal(documents[1], Assert.Single(WorkflowRunner.Run(graph, Folder, Folder, openWith: authorization)[2].Files));
        Assert.Equal(apps, approvals);
        Assert.Equal((apps[1], documents[1]), Assert.Single(launches));
    }

    [Fact]
    public void OpenWithMatchesPromotedReferencesByDocumentAndApprovesExactResolvedPaths()
    {
        var directory = _folder.CreateSubdirectory("files").FullName;
        var documents = new[] { "a.txt", "b.txt", "c.txt" }.Select(name => Path.Combine(directory, name)).ToArray();
        foreach (var file in documents) File.WriteAllText(file, Path.GetFileNameWithoutExtension(file));
        var apps = new[] { "Viewerb01.exe", "Viewera02.exe" }.Select(name => Path.Combine(Folder, name)).ToArray();
        foreach (var app in apps) File.WriteAllText(app, "fixture");
        var template = Path.Combine(Folder, "Viewer{Text}{##}.exe");
        var subnet = new SavedNode("subnet", 0, 0, new() { ["text"] = "dormant", ["application"] = template }, Name: "Open documents", Network: new([
            new("input", 0, 0, new(), Port: new("files", "Files", PortType.Files)),
            new("input", 0, 0, new(), Port: new("text", "Text", PortType.String, ValueOperation.Operand("text", "Text", PortType.String))),
            new("input", 0, 0, new(), Port: new("application", "Application", PortType.String, OpenWithNode.ApplicationParameter)),
            new("open-with", 0, 0, new() { ["application"] = "" }),
            new("output", 0, 0, new(), Port: new("result", "Result", PortType.Files))],
            [new(0, 3, "port", "files"), new(2, 3, "port", "application"), new(3, 4, "files", "port")]));
        var graph = new GraphData([new("goto", 0, 0, new() { ["value"] = "files" }),
            new("sort", 0, 0, new() { ["value"] = "System.FileName", ["descending"] = "false" }),
            new("select-range", 0, 0, new() { ["value"] = "0", ["end"] = "1" }), new("read-text", 0, 0, new()),
            new("sort", 0, 0, new() { ["value"] = "System.FileName", ["descending"] = "true" }), subnet],
            [new(0, 1, "files", "files"), new(1, 2, "files", "files"), new(2, 3, "files", "files"),
                new(0, 4, "files", "files"), new(4, 5, "files", "files"), new(3, 5, "text", "text")]);
        var path = Path.Combine(Folder, "recipe.ndir");
        ProjectFile.Save(path, graph, new(), Folder);
        graph = ProjectFile.Load(path).Graph;
        Assert.Empty(OpenWithAuthorization.ConfiguredApplications(graph));
        var approvals = new List<string>();
        var launches = new List<(string Application, string Document)>();
        var authorization = new OpenWithAuthorization([], start => launches.Add((start.FileName, Assert.Single(start.ArgumentList))),
            (app, _) => { approvals.Add(app); return app == apps[1]; });
        var rawApplication = graph with { Links = [.. graph.Links, new(3, 5, "text", "application")] };
        Assert.Contains("requires a scalar value", WorkflowRunner.Run(rawApplication, Folder, Folder, openWith: authorization)[5].Error);
        var preview = WorkflowRunner.Preview(graph, Folder, Folder)[5];
        Assert.Null(preview.Error);
        Assert.Equal(new[] { documents[1], documents[0] }, preview.Files);
        Assert.Contains("cannot run in Debug Mode", WorkflowRunner.Run(graph, Folder, Folder,
            journal: new DebugFileJournal(1024 * 1024), openWith: authorization)[5].Error);
        Assert.Empty(approvals);
        Assert.Empty(launches);
        Assert.Equal(documents[0], Assert.Single(WorkflowRunner.Run(graph, Folder, Folder, openWith: authorization)[5].Files));
        Assert.Equal(apps, approvals);
        Assert.Equal((apps[1], documents[0]), Assert.Single(launches));
    }

    [Fact]
    public void RenameNumberMasksGrowPastTheirMinimumWidth()
    {
        var files = Enumerable.Range(0, 101).Select(i => Path.Combine(Folder, $"source-{i}.txt")).ToArray();
        var result = FileRename.Plan(files, "^.+$", "{#}-{##}-{###}", new PathReservations(), default);
        Assert.Empty(result.Notices);
        Assert.Equal(files.Length, result.Files.Count);
        Assert.Equal("0-00-000.txt", Path.GetFileName(result.Files[0]));
        Assert.Equal("10-10-010.txt", Path.GetFileName(result.Files[10]));
        Assert.Equal("100-100-100.txt", Path.GetFileName(result.Files[100]));
    }
}
