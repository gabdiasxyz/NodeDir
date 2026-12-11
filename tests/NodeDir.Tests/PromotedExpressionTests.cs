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
    [InlineData(false)]
    [InlineData(true)]
    public async Task WatchArrivalDemandsPromotedCompareTemplateOnlyWhenEnabled(bool enabled)
    {
        var inbox = Directory.CreateDirectory(Path.Combine(_folder, "inbox"));
        var graph = RoundTrip([Node("watch-folder", ("value", "inbox")), Node("copy", ("value", "supplier")), Node("count-files"),
            Node("build-string", ("value", "{InputA}"), ("input-a", ""), ("input-a-type", "Number")),
            RootDefault("right", "$([InputA])"), Node("compare", ("type", "String"), ("value", "dormant"), ("right", "unset"), ("condition", "InputB == '1'")),
            Node("variable", ("value", enabled ? "true" : "false")) with { VariableType = PortType.Boolean }, Node("copy", ("value", "direct"))],
            [new(0, 1, "files", "files"), new(1, 2, "files", "files"), new(2, 3, "value", "input-a"),
                new(3, 5, "value", "value"), new(4, 5, "port", "right"), new(6, 4, "value", "set-default"), new(0, 7, "files", "files")]);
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
                Assert.Equal("true", results[5].Scalar);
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

    private static SavedNode Node(string kind, params (string Id, string Value)[] parameters) =>
        new(kind, 0, 0, parameters.ToDictionary(parameter => parameter.Id, parameter => parameter.Value));

    private static SavedNode RootDefault(string id, string value) => Node("input", ("set-default", "true"), ("default-value", value)) with
    { Port = new(id, id, PortType.String) };

    private static SavedNode Promoted(string id) => Node("input") with { Port = new(id, id, PortType.String, new(id, id, PortType.String, "")) };

    private static SavedNode Output(string id, PortType type) => Node("output") with { Port = new(id, id, type) };

    public void Dispose() => Directory.Delete(_folder, recursive: true);
}
