using NodeDir.Core;
using Xunit;

namespace NodeDir.Tests;

public sealed class PromotedExpressionTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("NodeDirExpressions-").FullName;

    [Theory]
    [InlineData("direct", true)]
    [InlineData("root", true)]
    [InlineData("nested", true)]
    [InlineData("wired", false)]
    [InlineData("cli", false)]
    [InlineData("reference", true)]
    public void SavedComparePreservesAuthoredStringOperands(string source, bool matches)
    {
        var input = Directory.CreateDirectory(Path.Combine(_folder, "input"));
        File.WriteAllText(Path.Combine(input.FullName, "fixture.txt"), "source");

        const string expression = "$('report' + (3 + 4))";
        var compare = Node("compare", ("type", "String"), ("value", "dormant"), ("right", "report7"), ("condition", "InputA == InputB"));
        var supplier = RootDefault("left", expression);
        SavedNode predicate = compare;
        var predicatePort = "value";
        var links = new List<SavedLink> { new(2, 3, "files", "files"), new(3, 4, "true", "files"), new(3, 5, "false", "files") };
        switch (source)
        {
            case "direct":
                compare.Parameters["value"] = expression;
                break;
            case "nested":
                predicate = Node("subnet", ("left", expression)) with { Name = "Nested Compare", Network = new([
                    Promoted("left"), compare, Output("decision", PortType.Boolean)],
                    [new(0, 1, "port", "value"), new(1, 2, "value", "port")]) };
                predicatePort = "decision";
                break;
            case "reference":
                // An authored default for Input B references the actively wired Input A.
                supplier.Parameters["default-value"] = "$([InputA])";
                links.Add(new(6, 1, "value", "value"));
                links.Add(new(0, 1, "port", "right"));
                break;
            case "wired":
                supplier = Node("build-string", ("value", "$" + expression));
                links.Add(new(0, 1, "value", "value"));
                break;
            default:
                links.Add(new(0, 1, "port", "value"));
                break;
        }

        links.Add(new(1, 3, predicatePort, "condition"));
        var graph = RoundTrip([supplier, predicate, Node("goto", ("value", "input")), Node("branch", ("condition", "false")),
            Node("copy", ("value", "matched")), Node("copy", ("value", "unmatched")),
            .. (source == "reference" ? new[] { Node("variable", ("value", "report7")) } : [])], links.ToArray());
        if (source == "cli") Override(graph, 0, expression);

        var expected = matches ? "true" : "false";
        var chosen = matches ? "matched" : "unmatched";
        var other = matches ? "unmatched" : "matched";
        var preview = WorkflowRunner.Preview(graph, _folder, _folder);
        Assert.Equal(expected, preview[1].Scalar);
        Assert.Equal(1, preview[matches ? 4 : 5].Effect?.Succeeded);
        Assert.True(preview[matches ? 5 : 4].IsInactive);
        Assert.False(Directory.Exists(Path.Combine(_folder, chosen)));
        Assert.False(Directory.Exists(Path.Combine(_folder, other)));
        var run = WorkflowRunner.Run(graph, _folder, _folder);
        Assert.Equal(expected, run[1].Scalar);
        Assert.Equal("source", File.ReadAllText(Path.Combine(_folder, chosen, "fixture.txt")));
        Assert.False(Directory.Exists(Path.Combine(_folder, other)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RootPromotedCompareKeepsSiblingWireUsedOnlyByAuthoredDefault(bool conditional)
    {
        const string expression = "$([InputB])";
        GraphData MakeGraph(bool promoted)
        {
            var compare = Node("compare", ("type", "String"), ("value", promoted ? "unset" : expression),
                ("right", "dormant"), ("condition", "InputA == 'report7'"));
            return RoundTrip([compare, Node("variable", ("value", "report7")),
                .. (promoted ? new[] { RootDefault("left", expression) } : []),
                .. (conditional ? new[] { Node("branch", ("condition", "false")) } : [])],
                promoted ? [new(1, 0, "value", "right"), new(2, 0, "port", "value")] : [new(1, 0, "value", "right")]);
        }

        var direct = MakeGraph(promoted: false);
        var root = MakeGraph(promoted: true);
        foreach (var evaluate in new Func<GraphData, IReadOnlyDictionary<int, NodeResult>>[]
        {
            graph => WorkflowRunner.Preview(graph, _folder, _folder),
            graph => WorkflowRunner.Run(graph, _folder, _folder)
        })
        {
            Assert.Equal("true", evaluate(direct)[0].Scalar);
            Assert.Equal("true", evaluate(root)[0].Scalar);
        }
    }

    [Theory]
    [InlineData("literal", true)]
    [InlineData("unused", false)]
    [InlineData("cli", false)]
    [InlineData("wired", false)]
    [InlineData("enabled", true)]
    [InlineData("disabled", false)]
    public void RootPromotedCompareDemandsOnlyTheSelectedTemplatesSupplier(string source, bool demanded)
    {
        Directory.CreateDirectory(Path.Combine(_folder, "input"));
        File.WriteAllText(Path.Combine(_folder, "input", "fixture.txt"), "source");
        const string template = "$([InputA])";
        var input = RootDefault("right", source == "unused" ? "1" : template);
        var compare = Node("compare", ("type", "String"), ("value", "dormant"), ("right", "unset"), ("condition", "InputB == '1'"));
        var links = new List<SavedLink> { new(0, 1, "files", "files"), new(1, 2, "files", "files"),
            new(2, 3, "value", "input-a"), new(3, 5, "value", "value"), new(4, 5, "port", "right") };
        if (source == "wired") links.Add(new(6, 4, "value", "default-value"));
        if (source is "enabled" or "disabled") links.Add(new(7, 4, "value", "set-default"));
        var graph = RoundTrip([Node("goto", ("value", "input")), Node("copy", ("value", "supplier")), Node("count-files"),
            Node("build-string", ("value", "{InputA}"), ("input-a", ""), ("input-a-type", "Number")), input, compare,
            Node("build-string", ("value", "$" + template)), Node("variable", ("value", source == "enabled" ? "true" : "false"))
                with { VariableType = PortType.Boolean }], links.ToArray());
        if (source == "cli") Override(graph, 4, template);

        var destination = Path.Combine(_folder, "supplier", "fixture.txt");
        var preview = WorkflowRunner.Preview(graph, _folder, _folder);
        Assert.Equal(demanded, preview.GetValueOrDefault(1)?.Effect?.Succeeded == 1);
        Assert.False(File.Exists(destination));
        var run = WorkflowRunner.Run(graph, _folder, _folder);
        var expected = source is "cli" or "wired" ? "false" : source == "disabled" ? null : "true";
        Assert.Equal(expected, preview[5].Scalar);
        Assert.Equal(expected, run[5].Scalar);
        if (source == "disabled") Assert.Contains("requires a value", run[5].Error);
        if (demanded) Assert.Equal("source", File.ReadAllText(destination));
        else Assert.False(File.Exists(destination));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task WatchArrivalDemandsPromotedTemplateOnlyWhenEnabled(bool enabled, bool buildString)
    {
        var inbox = Directory.CreateDirectory(Path.Combine(_folder, "inbox"));
        var consumer = buildString
            ? Node("build-string", ("value", "result-{InputA}"), ("input-a-type", "String"), ("input-a", "dormant"),
                ("input-b-type", "String"), ("input-b", "fallback"))
            : Node("compare", ("type", "String"), ("value", "dormant"), ("right", "unset"), ("condition", "InputB == '1'"));
        var graph = RoundTrip([Node("watch-folder", ("value", "inbox")), Node("copy", ("value", "supplier")), Node("count-files"),
            Node("build-string", ("value", "{InputA}"), ("input-a", ""), ("input-a-type", "Number")),
            RootDefault("arg", buildString ? "$([InputB])" : "$([InputA])", promoted: true), consumer,
            Node("variable", ("value", enabled ? "true" : "false")) with { VariableType = PortType.Boolean }, Node("copy", ("value", "direct"))],
            [new(0, 1, "files", "files"), new(1, 2, "files", "files"), new(2, 3, "value", "input-a"),
                new(3, 5, "value", buildString ? "input-b" : "value"), new(4, 5, "port", buildString ? "input-a" : "right"),
                new(6, 4, "value", "set-default"), new(0, 7, "files", "files")]);
        var batch = new TaskCompletionSource<IReadOnlyDictionary<int, NodeResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var session = WatchWorkflow.RunAsync(graph, _folder, _folder, () => File.WriteAllText(Path.Combine(inbox.FullName, "arrived.txt"), "arrival"),
            (results, _) =>
            {
                if (results.TryGetValue(7, out var direct) && direct.Files.Count > 0)
                    batch.TrySetResult(results);
            }, stop.Token);
        try
        {
            var results = await batch.Task.WaitAsync(stop.Token);
            Assert.Equal("arrival", File.ReadAllText(Path.Combine(_folder, "direct", "arrived.txt")));
            var destination = Path.Combine(_folder, "supplier", "arrived.txt");
            if (enabled)
            {
                Assert.Equal(buildString ? "result-1" : "true", results[5].Scalar);
                Assert.Equal("arrival", File.ReadAllText(destination));
            }
            else
            {
                Assert.DoesNotContain(5, results.Keys);
                Assert.False(File.Exists(destination));
            }
        }
        finally
        {
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session);
        }
    }

    [Theory]
    [InlineData("direct")]
    [InlineData("root")]
    [InlineData("nested")]
    [InlineData("wired")]
    [InlineData("cli")]
    [InlineData("reference")]
    public void SavedRegexReplacementPreservesAuthoredRowTemplates(string source)
    {
        const string template = "row-$([Row Index] + 1)-$1";
        var replacement = source == "reference" ? "$(if([Pattern] = '^(.+)$', 'row-', 'wrong-'))$([Row Index] + 1)-$1" : template;
        var graph = RegexGraph(source, "^(.+)$", replacement);
        // Opaque data still uses .NET's native replacement grammar (including $1).
        var expected = source is "wired" or "cli"
            ? new[] { "row-$([Row Index] + 1)-10", "row-$([Row Index] + 1)-20", "row-$([Row Index] + 1)-30" }
            : ["row-1-10", "row-2-20", "row-3-30"];
        foreach (var result in RegexResults(graph))
            AssertRegexRows(result, expected);
    }

    [Theory]
    [InlineData("direct", false)]
    [InlineData("root", false)]
    [InlineData("nested", false)]
    [InlineData("direct", true)]
    public void SavedRegexReplacementEvaluatesRowExpressionOnlyOnMatch(string source, bool firstMatches)
    {
        var graph = RegexGraph(source, firstMatches ? "^(10|20|30)$" : "^(20|30)$", "$(12 / [Row Index])-$1");
        foreach (var result in RegexResults(graph))
        {
            if (firstMatches)
                Assert.Equal("'a.txt': Expression cannot divide by zero.", result.Error);
            else
                AssertRegexRows(result, ["10", "12-20", "6-30"]);
        }
    }

    [Theory]
    [InlineData("direct", true)]
    [InlineData("root", true)]
    [InlineData("nested", true)]
    [InlineData("wired", false)]
    [InlineData("cli", false)]
    [InlineData("wired-default", false)]
    public void SavedContainsRoutesFilesUsingTheSelectedSearchTemplate(string source, bool authored)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_folder, "input")).FullName;
        var a = Path.Combine(folder, "a.txt");
        var b = Path.Combine(folder, "b.txt");
        File.WriteAllText(a, "alpha");
        File.WriteAllText(b, "beta");
        const string expression = "$([Tag])";
        var contains = Node("contains", ("search", source == "direct" ? expression : "dormant"));
        var nodes = new List<SavedNode> { Node("goto", ("value", "input")), SetAttribute("Tag", "alpha"), Node("read-text"), contains,
            Node("split", ("value", "")), Node("copy", ("value", "matched")), Node("copy", ("value", "unmatched")) };
        var links = new List<SavedLink> { new(0, 1, "files", "files"), new(1, 2, "files", "files"), new(1, 4, "files", "files"),
            new(4, 5, "matched", "files"), new(4, 6, "unmatched", "files") };
        if (source == "nested")
        {
            nodes[3] = Node("subnet", ("query", expression)) with { Name = "Nested Contains", Network = new([
                Input("text", PortType.String), Promoted("query"), contains, Output("matches", PortType.Boolean)],
                [new(0, 2, "port", "value"), new(1, 2, "port", "search"), new(2, 3, "value", "port")]) };
            links.AddRange([new(2, 3, "text", "text"), new(3, 4, "matches", "condition")]);
        }
        else
        {
            links.AddRange([new(2, 3, "text", "value"), new(3, 4, "value", "condition")]);
            AddSelector(source, "search", expression, 3, nodes, links);
        }
        var graph = RoundTrip([.. nodes], [.. links]);
        if (source == "cli") Override(graph, 7, expression);

        var preview = WorkflowRunner.Preview(graph, _folder, _folder);
        Check(preview);
        Assert.False(Directory.Exists(Path.Combine(_folder, "matched")));
        Assert.False(Directory.Exists(Path.Combine(_folder, "unmatched")));
        Check(WorkflowRunner.Run(graph, _folder, _folder));
        var copiedA = Path.Combine(_folder, authored ? "matched" : "unmatched", "a.txt");
        Assert.Equal("alpha", File.ReadAllText(copiedA));
        Assert.False(File.Exists(Path.Combine(_folder, authored ? "unmatched" : "matched", "a.txt")));
        Assert.Equal("beta", File.ReadAllText(Path.Combine(_folder, "unmatched", "b.txt")));
        Assert.Equal("alpha", File.ReadAllText(a));
        Assert.Equal("beta", File.ReadAllText(b));

        void Check(IReadOnlyDictionary<int, NodeResult> results)
        {
            var predicate = source == "nested" ? results[3].Ports["matches"] : results[3];
            Assert.Null(predicate.Error);
            Assert.Equal(new IComparable?[] { authored, false }, predicate.Series!.Rows.Select(row => row.Value));
            Assert.Null(results[4].Error);
            Assert.Equal(authored ? new[] { a } : [], results[4].Files);
            Assert.Equal(authored ? new[] { b } : [a, b], results[4].Ports["unmatched"].Files);
            Assert.Equal(authored ? 1 : 2, results[6].Effect?.Succeeded);
            if (authored) Assert.Equal(1, results[5].Effect?.Succeeded);
        }
    }

    [Theory]
    [InlineData("direct", true)]
    [InlineData("root", true)]
    [InlineData("nested", true)]
    [InlineData("wired", false)]
    [InlineData("cli", false)]
    [InlineData("local-default", false)]
    public void SavedExtractJsonFieldSelectsTheKeyBeforeRenaming(string source, bool authored)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_folder, "input")).FullName;
        const string first = """{"first":"red","$([Pick])":"decoy-a"}""";
        const string second = """{"second":"blue","$([Pick])":"decoy-b"}""";
        File.WriteAllText(Path.Combine(folder, "a.json"), first);
        File.WriteAllText(Path.Combine(folder, "b.json"), second);
        const string expression = "$([Pick])";
        var extract = Node("extract-json-field", ("field", source == "direct" ? expression : "dormant"), ("attribute", "Name"));
        var nodes = new List<SavedNode> { Node("goto", ("value", "input")), SetAttribute("Pick", "$(if([Row Index] = 0, 'first', 'second'))"),
            extract, Node("rename", ("value", "^.+$"), ("replacement", "$([Name])")) };
        var links = new List<SavedLink> { new(0, 1, "files", "files") };
        ConfigureFileSelector(source, "field", expression, 2, nodes, links);
        links.Add(new(2, 3, "files", "files"));
        var graph = RoundTrip([.. nodes], [.. links]);
        if (source == "cli") Override(graph, 4, expression);
        var names = authored ? new[] { "red.json", "blue.json" } : ["decoy-a.json", "decoy-b.json"];

        Check(WorkflowRunner.Preview(graph, _folder, _folder));
        Assert.Equal(new[] { "a.json", "b.json" }, Inventory(folder));
        Assert.Equal(first, File.ReadAllText(Path.Combine(folder, "a.json")));
        Assert.Equal(second, File.ReadAllText(Path.Combine(folder, "b.json")));
        Check(WorkflowRunner.Run(graph, _folder, _folder));
        Assert.Equal(names.Order(), Inventory(folder));
        Assert.Equal(first, File.ReadAllText(Path.Combine(folder, names[0])));
        Assert.Equal(second, File.ReadAllText(Path.Combine(folder, names[1])));

        void Check(IReadOnlyDictionary<int, NodeResult> results)
        {
            var extraction = source == "nested" ? results[2].Children![2] : results[2];
            Assert.Null(extraction.Error);
            Assert.Empty(extraction.Effect!.Diagnostics);
            Assert.Equal(2, extraction.Effect.Succeeded);
            Assert.Null(results[3].Error);
            Assert.Empty(results[3].Effect!.Diagnostics);
            Assert.Equal(names, results[3].Files.Select(Path.GetFileName));
        }
    }

    [Theory]
    [InlineData("direct", true)]
    [InlineData("root", true)]
    [InlineData("nested", true)]
    [InlineData("wired", false)]
    [InlineData("cli", false)]
    public void SavedReadAttributeUsesEachRowsSelectedName(string source, bool authored)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_folder, "input")).FullName;
        File.WriteAllText(Path.Combine(folder, "a.txt"), "one");
        File.WriteAllText(Path.Combine(folder, "b.txt"), "two");
        const string expression = "$([Pick])";
        var reader = Node("read-attribute", ("attribute", source == "direct" ? expression : "dormant"));
        var nodes = new List<SavedNode> { Node("goto", ("value", "input")), SetAttribute("First", "red"), SetAttribute("Second", "blue"),
            SetAttribute("Pick", "$(if([Row Index] = 0, 'First', 'Second'))"), reader };
        var links = new List<SavedLink> { new(0, 1, "files", "files"), new(1, 2, "files", "files"), new(2, 3, "files", "files") };
        ConfigureFileSelector(source, "attribute", expression, 4, nodes, links);
        var graph = RoundTrip([.. nodes], [.. links]);
        if (source == "cli") Override(graph, 5, expression);
        foreach (var results in new[] { WorkflowRunner.Preview(graph, _folder, _folder), WorkflowRunner.Run(graph, _folder, _folder) })
        {
            var read = source == "nested" ? results[4].Children![2] : results[4];
            Assert.Null(read.Error);
            var attribute = read.Ports["attribute"];
            Assert.Null(attribute.Error);
            Assert.Equal(new[] { "a.txt", "b.txt" }, attribute.Series!.Rows.Select(row => Path.GetFileName(row.SourcePath)));
            Assert.Equal(authored ? new IComparable?[] { "red", "blue" } : [null, null], attribute.Series.Rows.Select(row => row.Value));
        }
    }

    [Fact]
    public void SavedRootDefaultsPreserveLiteralContentsAndDistinctPathGrammars()
    {
        const string literalFolder = "input-{#}-$(2+3)";
        const string copyFolder = "copy-{##}-$(2+3)";
        const string contents = "$(2+3) {##}";
        var input = Directory.CreateDirectory(Path.Combine(_folder, literalFolder)).FullName;
        File.WriteAllText(Path.Combine(input, "a.txt"), "one");
        File.WriteAllText(Path.Combine(input, "b.txt"), "two");
        var decoy = Directory.CreateDirectory(Path.Combine(_folder, "input-0-5")).FullName;
        File.WriteAllText(Path.Combine(decoy, "a.txt"), "decoy");
        var graph = RoundTrip([RootDefault("input-folder", literalFolder, promoted: true), Node("goto"),
            RootDefault("copy-folder", copyFolder, promoted: true), Node("copy"),
            RootDefault("contents", contents, promoted: true), Node("write-text-file", ("value", "literal.txt"))],
            [new(0, 1, "port", "value"), new(1, 3, "files", "files"), new(2, 3, "port", "value"), new(4, 5, "port", "contents")]);
        var expected = new[] { Path.Combine(_folder, "copy-00-$(2+3)", "a.txt"), Path.Combine(_folder, "copy-01-$(2+3)", "b.txt") };
        var written = Path.Combine(_folder, "literal.txt");
        var preview = WorkflowRunner.Preview(graph, _folder, _folder);
        Assert.Equal(expected, preview[3].Files);
        Assert.Equal(written, Assert.Single(preview[5].Files));
        Assert.All(expected.Append(written), path => Assert.False(File.Exists(path)));
        var run = WorkflowRunner.Run(graph, _folder, _folder);
        Assert.Equal(expected, run[3].Files);
        Assert.Equal(new[] { "one", "two" }, expected.Select(File.ReadAllText));
        Assert.Equal(contents, File.ReadAllText(written));
        Assert.Equal(new[] { "copy-00-$(2+3)", "copy-01-$(2+3)", "input-0-5", literalFolder }.Order(),
            Directory.EnumerateDirectories(_folder).Select(Path.GetFileName).Order());
    }

    [Theory]
    [InlineData("direct", "/~$(if([Row Index] = 0, 2, 0))", 0, "Invalid JSON Pointer escape")]
    [InlineData("direct", "/~$(if([Row Index] = 1, 2, 0))", 1, "Invalid JSON Pointer escape")]
    [InlineData("direct", "/~$((12 / [Row Index]) * 0)", 0, "divide by zero")]
    [InlineData("root", "/~$((12 / [Row Index]) * 0)", 0, "divide by zero")]
    [InlineData("nested", "/~$((12 / [Row Index]) * 0)", 0, "divide by zero")]
    public void SavedExtractJsonFieldIsolatesInvalidSelectorRows(string source, string selector, int failed, string reason)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_folder, "input")).FullName;
        var names = new[] { "a.json", "b.json", "c.json" };
        var files = names.Select(name => Path.Combine(folder, name)).ToArray();
        var values = new[] { "A", "B", "C" };
        for (var row = 0; row < files.Length; row++) File.WriteAllText(files[row], "{\"~\":\"" + values[row] + "\"}");
        var before = files.Select(File.ReadAllBytes).ToArray();
        var extract = Node("extract-json-field", ("field", source == "direct" ? selector : "dormant"), ("attribute", "Name"));
        var nodes = new List<SavedNode> { Node("goto", ("value", "input")), extract };
        var links = new List<SavedLink>();
        ConfigureFileSelector(source, "field", selector, 1, nodes, links);
        var graph = RoundTrip([.. nodes], [.. links]);

        Check(WorkflowRunner.Preview(graph, _folder, _folder));
        CheckUnchanged();
        Check(WorkflowRunner.Run(graph, _folder, _folder));
        CheckUnchanged();

        void Check(IReadOnlyDictionary<int, NodeResult> results)
        {
            var outer = results[1];
            Assert.Null(outer.Error);
            var result = source == "nested" ? outer.Children![2] : outer;
            Assert.Null(result.Error);
            Assert.Equal(files, result.Files);
            Assert.Equal(2, result.Effect!.Succeeded);
            var diagnostic = Assert.Single(result.Effect.Diagnostics);
            Assert.False(diagnostic.Skipped);
            Assert.Equal(files[failed], diagnostic.Path);
            Assert.Contains(reason, diagnostic.Reason);
            var expected = values.Select((value, row) => row == failed ? null : value).ToArray();
            Assert.Equal(expected, Enumerable.Range(0, files.Length).Select(row => result.AttributeAt("Name", row)));
            var series = result.Ports["attribute"].Series!;
            Assert.Equal(files, series.Rows.Select(row => row.SourcePath));
            Assert.Equal(expected, series.Rows.Select(row => row.Value));
        }

        void CheckUnchanged()
        {
            Assert.Equal(names, Inventory(folder));
            for (var row = 0; row < files.Length; row++) Assert.Equal(before[row], File.ReadAllBytes(files[row]));
        }
    }

    [Fact]
    public void SavedExtractJsonFieldReportsInvalidScalarPointerWithoutRows()
    {
        Directory.CreateDirectory(Path.Combine(_folder, "input"));
        var graph = RoundTrip([Node("goto", ("value", "input")), Node("extract-json-field", ("field", "/~2"))],
            [new(0, 1, "files", "files")]);

        Assert.Contains("Invalid JSON Pointer escape", WorkflowRunner.Preview(graph, _folder, _folder)[1].Error);
        Assert.Contains("Invalid JSON Pointer escape", WorkflowRunner.Run(graph, _folder, _folder)[1].Error);
    }

    private static void ConfigureFileSelector(string source, string field, string expression, int index, List<SavedNode> nodes, List<SavedLink> links)
    {
        links.Add(new(index - 1, index, "files", "files"));
        if (source == "nested")
            nodes[index] = Node("subnet", ("selector", expression)) with { Name = "Nested File Selector", Network = new([
                Input("files", PortType.Files), Promoted("selector"), nodes[index], Output("files", PortType.Files)],
                [new(0, 2, "port", "files"), new(1, 2, "port", field), new(2, 3, "files", "port")]) };
        else AddSelector(source, field, expression, index, nodes, links);
    }

    private static void AddSelector(string source, string field, string expression, int index, List<SavedNode> nodes, List<SavedLink> links)
    {
        if (source == "direct") return;
        links.Add(new(nodes.Count, index, source == "wired" ? "value" : "port", field));
        if (source == "wired-default")
        {
            links.Add(new(nodes.Count + 1, nodes.Count, "port", "default-value"));
            nodes.Add(RootDefault("selector", "dormant", promoted: true));
            nodes.Add(RootDefault("data", expression, promoted: true));
            return;
        }
        nodes.Add(source == "wired" ? Node("build-string", ("value", "$" + expression))
            : RootDefault("selector", expression, promoted: source != "local-default"));
    }

    private static string?[] Inventory(string folder) => Directory.EnumerateFiles(folder).Select(Path.GetFileName).Order().ToArray();
    private static SavedNode SetAttribute(string name, string value) => Node("set-attribute", ("attribute", name), ("value", value));
    private static SavedNode Input(string id, PortType type) => Node("input") with { Port = new(id, id, type) };

    private GraphData RegexGraph(string source, string pattern, string replacement)
    {
        var input = Directory.CreateDirectory(Path.Combine(_folder, "input"));
        File.WriteAllText(Path.Combine(input.FullName, "a.txt"), "10");
        File.WriteAllText(Path.Combine(input.FullName, "b.txt"), "20");
        File.WriteAllText(Path.Combine(input.FullName, "c.txt"), "30");
        var regex = Node("regex-replace", ("pattern", pattern), ("value", "dormant"), ("replacement", source == "direct" ? replacement : "dormant"));
        var supplier = source == "wired" ? Node("build-string", ("value", replacement.Replace("$(", "$$(", StringComparison.Ordinal)))
            : RootDefault("replacement", replacement);
        var resultPort = "value";
        var links = new List<SavedLink> { new(0, 1, "files", "files"), new(1, 3, "text", "value") };
        if (source == "nested")
        {
            regex = Node("subnet", ("replacement", replacement)) with { Name = "Nested Regex Replace", Network = new([
                Node("input") with { Port = new("value", "Text", PortType.String) }, Promoted("replacement"), regex,
                Output("result", PortType.String)], [new(0, 2, "port", "value"), new(1, 2, "port", "replacement"), new(2, 3, "value", "port")]) };
            resultPort = "result";
        }
        else if (source != "direct")
            links.Add(new(2, 3, source == "wired" ? "value" : "port", "replacement"));

        links.Add(new(3, 4, resultPort, "port"));
        var graph = RoundTrip([Node("goto", ("value", "input")), Node("read-text"), supplier, regex, Output("text", PortType.String)], links.ToArray());
        if (source == "cli") Override(graph, 2, replacement);
        return graph;
    }

    private IEnumerable<NodeResult> RegexResults(GraphData graph)
    {
        yield return WorkflowRunner.Preview(graph, _folder, _folder)[4];
        Assert.Equal(new[] { "10", "20", "30" }, Directory.EnumerateFiles(Path.Combine(_folder, "input")).Order().Select(File.ReadAllText));
        yield return WorkflowRunner.Run(graph, _folder, _folder)[4];
    }

    private static void AssertRegexRows(NodeResult result, string[] expected)
    {
        Assert.Null(result.Error);
        var rows = Assert.IsType<ValueSeries>(result.Series).Rows;
        Assert.Equal(new[] { "a.txt", "b.txt", "c.txt" }, rows.Select(row => Path.GetFileName(row.SourcePath)));
        Assert.Equal(expected, rows.Select(row => Assert.IsType<string>(row.Value)));
    }

    [Theory]
    [InlineData("direct", "report-5.txt")]
    [InlineData("root", "report-5.txt")]
    [InlineData("nested", "report-5.txt")]
    [InlineData("local-default", "report-$(2+3).txt")]
    [InlineData("cli", "report-$(2+3).txt")]
    [InlineData("wire", "report-$(2+3).txt")]
    [InlineData("wired-default", "report-$(2+3).txt")]
    public void SavedBuildStringKeepsArgumentAuthorship(string source, string expected)
    {
        const string expression = "$(2+3)";
        var input = RootDefault("arg", expression, promoted: source != "local-default");
        var opaque = Node("build-string", ("value", "$" + expression));
        var build = Node("build-string", ("value", "report-{InputA}.txt"), ("input-a-type", "String"),
            ("input-a", source == "direct" ? expression : "dormant"));
        var output = "value";
        var links = new List<SavedLink> { new(2, 3, "value", "value") };
        switch (source)
        {
            case "nested":
                build = Node("subnet", ("arg", expression)) with { Name = "Build name", Network = new([
                    Promoted("arg"), build, Output("result", PortType.String)],
                    [new(0, 1, "port", "input-a"), new(1, 2, "value", "port")]) };
                output = "result";
                break;
            case "wire":
                links.Add(new(4, 1, "value", "input-a"));
                break;
            case "wired-default":
                links.Add(new(4, 0, "value", "default-value"));
                goto default;
            default:
                if (source != "direct") links.Add(new(0, 1, "port", "input-a"));
                break;
        }
        links.Add(new(1, 2, output, "relative"));
        var graph = RoundTrip([input, build, Node("build-path", ("base", _folder)),
            Node("write-text-file", ("contents", "payload")), opaque], links.ToArray());
        if (source == "cli") Override(graph, 0, expression);

        var preview = WorkflowRunner.Preview(graph, _folder, _folder);
        Assert.Equal(expected, Path.GetFileName(Assert.Single(preview[3].Files)));
        Assert.Empty(Directory.EnumerateFiles(_folder, "*.txt"));
        var run = WorkflowRunner.Run(graph, _folder, _folder);
        var destination = Path.Combine(_folder, expected);
        Assert.Equal(destination, Assert.Single(run[3].Files));
        Assert.Equal(destination, Assert.Single(Directory.EnumerateFiles(_folder, "*.txt")));
        Assert.Equal("payload", File.ReadAllText(destination));
    }

    [Theory]
    [InlineData("direct", false, "result-14", true)]
    [InlineData("root", false, "result-14", true)]
    [InlineData("root", true, "result-14", true)]
    [InlineData("cli", false, "result-$([InputB] * 2)", false)]
    [InlineData("wire", false, "result-$([InputB] * 2)", false)]
    [InlineData("local", false, "result-$([InputB] * 2)", false)]
    [InlineData("enabled", true, "result-14", true)]
    [InlineData("disabled", true, null, false)]
    [InlineData("chain", true, "result-14", true)]
    public void SavedBuildStringDemandsSiblingOnlyForAuthoredArgument(string source, bool conditional, string? expected, bool demanded)
    {
        const string expression = "$([InputB] * 2)";
        var input = Directory.CreateDirectory(Path.Combine(_folder, "input"));
        for (var i = 0; i < 7; i++) File.WriteAllText(Path.Combine(input.FullName, $"{i}.txt"), "source");
        var chain = source == "chain";
        var build = Node("build-string", ("value", "result-{InputA}"), ("input-a-type", "String"),
            ("input-a", source == "direct" ? expression : "dormant"), ("input-b-type", chain ? "String" : "Number"), ("input-b", "3"),
            ("input-c-type", "Number"), ("input-c", "5"));
        var links = new List<SavedLink> { new(0, 1, "files", "files"), new(1, 2, "files", "files"),
            new(2, 4, "value", chain ? "input-d" : "input-b"), new(4, 5, "value", "port"), new(0, 8, "files", "files"),
            new(8, 9, "files", "files"), new(9, 4, "value", "input-c") };
        if (source != "direct") links.Add(new(3, 4, "port", "input-a"));
        if (source == "wire") links.Add(new(6, 3, "value", "default-value"));
        if (source is "enabled" or "disabled" or "chain") links.Add(new(7, 3, "value", "set-default"));
        if (chain)
        {
            build.Parameters["input-d-type"] = "Number";
            build.Parameters["input-d"] = "3";
            links.Add(new(10, 4, "port", "input-b"));
            links.Add(new(7, 10, "value", "set-default"));
        }
        var graph = RoundTrip([Node("goto", ("value", "input")), Node("copy", ("value", "supplier")), Node("count-files"),
            RootDefault("arg", expression, promoted: source != "local"), build, Output("result", PortType.String),
            Node("build-string", ("value", "$" + expression)), Node("variable", ("value", source == "disabled" ? "false" : "true"))
                with { VariableType = PortType.Boolean }, Node("copy", ("value", "unused")), Node("count-files"),
            .. (chain ? new[] { RootDefault("intermediate", "$([InputD])", promoted: true) } : []),
            .. (conditional ? new[] { Node("branch", ("condition", "false")) } : [])], links.ToArray());
        if (source == "cli") Override(graph, 3, expression);

        var supplier = Path.Combine(_folder, "supplier");
        var unused = Path.Combine(_folder, "unused");
        var preview = WorkflowRunner.Preview(graph, _folder, _folder);
        Assert.Equal(expected, preview[5].Scalar);
        Assert.Equal(demanded, preview.GetValueOrDefault(1)?.Effect?.Succeeded == 7);
        Assert.False(Directory.Exists(supplier));
        Assert.False(Directory.Exists(unused));
        var run = WorkflowRunner.Run(graph, _folder, _folder);
        Assert.Equal(expected, run[5].Scalar);
        Assert.Equal(demanded, Directory.Exists(supplier));
        Assert.False(Directory.Exists(unused));
    }

    private GraphData RoundTrip(SavedNode[] nodes, SavedLink[] links)
    {
        var path = Path.Combine(_folder, "workflow.ndir");
        ProjectFile.Save(path, new(nodes, links), new(), _folder);
        return ProjectFile.Load(path).Graph;
    }

    private void Override(GraphData graph, int index, string value)
    {
        var node = graph.Nodes[index];
        graph.Nodes[index] = node with { CliInput = ProjectInputs.Parse(node.Port!, value, _folder, cli: true) };
    }

    private static SavedNode Node(string kind, params (string Id, string Value)[] parameters)
    {
        var values = parameters.ToDictionary(parameter => parameter.Id, parameter => parameter.Value);
        if (NodeRegistry.Contains(kind))
            foreach (var field in NodeRegistry.Get(kind).Parameters.Where(field => !field.Optional))
                values.TryAdd(field.Id, field.DefaultValue);
        return new(kind, 0, 0, values);
    }

    private static SavedNode RootDefault(string id, string value, bool promoted = false) =>
        Node("input", ("set-default", "true"), ("default-value", value)) with
        { Port = new(id, id, PortType.String) { DefaultFromPromotion = promoted } };

    private static SavedNode Promoted(string id) => Node("input") with { Port = new(id, id, PortType.String, new(id, id, PortType.String, "")) };

    private static SavedNode Output(string id, PortType type) => Node("output") with { Port = new(id, id, type) };

    public void Dispose() => Directory.Delete(_folder, recursive: true);
}
