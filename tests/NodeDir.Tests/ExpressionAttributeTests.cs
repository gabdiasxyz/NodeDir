using NodeDir.Core;
using Xunit;

namespace NodeDir.Tests;

public sealed class ExpressionAttributeTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory();
    private string Folder => _folder.FullName;

    [Fact]
    public void SavedRenameUsesAttachedAttributeAndPrefersItsOwnParameter()
    {
        var source = MakeFile("input", "a.txt", "original");
        var graph = Save([Source("input"), Set("Tag", "renamed"), Set("RegexPattern", "wrong"),
            Node("rename", ("value", "^(a)$"), ("replacement", "$([Tag] + if([RegexPattern] = '^(a)$', '-', '-wrong-'))$1"))],
            [Files(0, 1), Files(1, 2), Files(2, 3)]);
        var target = Path.Combine(Folder, "input", "renamed-a.txt");
        var preview = WorkflowRunner.Preview(graph, Folder, Folder)[3];
        Assert.Null(preview.Error);
        Assert.Equal(target, Assert.Single(preview.Files));
        Assert.Equal("original", File.ReadAllText(source));
        Assert.False(File.Exists(target));
        Assert.Equal(target, Assert.Single(WorkflowRunner.Run(graph, Folder, Folder)[3].Files));
        Assert.False(File.Exists(source));
        Assert.Equal("original", File.ReadAllText(target));
    }

    [Theory]
    [InlineData("direct")]
    [InlineData("root")]
    [InlineData("nested")]
    [InlineData("cli")]
    public void SavedRegexReplacementReadsAttachedAttributesOnlyForAuthoredMatches(string source)
    {
        MakeFile("skip", "a.txt", "skip");
        MakeFile("input", "b.txt", "hit hit");
        const string replacement = "$([Tag])-$0";
        var regex = Node("regex-replace", ("value", "dormant"), ("pattern", "hit"), ("replacement", replacement));
        var nodes = new List<SavedNode> { Source("input"), Set("Tag", "marked"), Node("read-text"), regex,
            Source("skip"), Node("file-set-operations") };
        var links = new List<SavedLink> { Files(0, 1), Files(4, 5), new(1, 5, "files", "files-b"), Files(5, 2), new(2, 3, "text", "value") };
        if (source is "root" or "cli")
        {
            nodes.Add(Node("input", ("set-default", "true"), ("default-value", replacement)) with
                { Port = new("replace", "Replacement", PortType.String) });
            links.Add(new(6, 3, "port", "replacement"));
        }
        else if (source == "nested")
        {
            nodes[3] = Node("subnet", ("replace", replacement)) with { Name = "Nested Replace", Network = new([
                Node("input") with { Port = new("text", "Text", PortType.String) },
                Node("input") with { Port = new("replace", "Replacement", PortType.String, new("replace", "Replacement", PortType.String, "")) },
                regex, Node("output") with { Port = new("result", "Result", PortType.String) }],
                [new(0, 2, "port", "value"), new(1, 2, "port", "replacement"), new(2, 3, "value", "port")]) };
            links[^1] = new(2, 3, "text", "text");
        }
        var graph = Save([.. nodes], [.. links]);
        if (source == "cli") graph.Nodes[6] = graph.Nodes[6] with { CliInput = new([], Scalar: replacement) };
        foreach (var results in new[] { WorkflowRunner.Preview(graph, Folder, Folder), WorkflowRunner.Run(graph, Folder, Folder) })
        {
            var result = source == "nested" ? results[3].Ports["result"] : results[3];
            Assert.Null(result.Error);
            Assert.Equal(new IComparable?[] { "skip", source == "cli" ? "$([Tag])-hit $([Tag])-hit" : "marked-hit marked-hit" },
                result.Series!.Rows.Select(row => row.Value));
        }
    }

    [Theory]
    [InlineData("one")]
    [InlineData("same")]
    [InlineData("duplicates")]
    [InlineData("duplicate-reordered")]
    [InlineData("unrelated")]
    [InlineData("reordered")]
    [InlineData("scalar")]
    [InlineData("missing")]
    public void SavedCompareRequiresAnUnambiguousAttachedAttributeRow(string scenario)
    {
        MakeFile("input", "a.txt", "alpha");
        if (scenario != "duplicate-reordered") MakeFile("input", "b.txt", "beta");
        MakeFile("other", "a.txt", "alpha");
        MakeFile("other", "b.txt", "beta");
        var compare = Node("compare", ("type", "String"), ("value", "alpha"), ("right", "alpha"),
            ("condition", "[InputA] = [InputB] and [Tag] = 'marked'"));
        var nodes = new[] { Source("input"), Set("Tag", "marked"), Node("read-text"), compare,
            Source("other"), Node("read-text"), Node("sort", ("value", "System.FileName"), ("descending", "true")),
            Node("file-set-operations") };
        var duplicate = scenario is "duplicates" or "duplicate-reordered";
        var links = new List<SavedLink> { Files(0, 1), Files(scenario == "missing" ? 0 : duplicate ? 7 : 1, 2) };
        if (scenario != "scalar") links.Add(new(2, 3, "text", "value"));
        if (duplicate)
        {
            links.AddRange([Files(1, 7), new(1, 7, "files", "files-b")]);
            compare.Parameters["condition"] = "[Duplicate] and [InputA] = 'alpha'";
        }
        if (scenario == "same")
        {
            links.Add(Files(0, 5));
            links.Add(new(5, 3, "text", "right"));
        }
        if (scenario == "duplicate-reordered")
        {
            nodes[6].Parameters["value"] = "Duplicate";
            links.AddRange([Files(7, 6), Files(6, 5), new(5, 3, "text", "right")]);
            compare.Parameters["condition"] = "[Duplicate] and [InputA] = [InputB]";
        }
        if (scenario is "unrelated" or "reordered")
        {
            links.Add(Files(scenario == "unrelated" ? 4 : 6, 5));
            if (scenario == "reordered") links.Add(Files(1, 6));
            links.Add(new(5, 3, "text", "right"));
            // Force lookup even when the operands are different at the actual zipped row.
            compare.Parameters["condition"] = "[Tag] = 'marked' and [InputA] = [InputB]";
        }
        var graph = Save(nodes, [.. links]);
        foreach (var results in new[] { WorkflowRunner.Preview(graph, Folder, Folder), WorkflowRunner.Run(graph, Folder, Folder) })
            if (scenario is "one" or "same" or "duplicates")
            {
                Assert.Null(results[3].Error);
                Assert.Equal(scenario switch { "one" => new IComparable?[] { true, false }, "same" => [true, true],
                    _ => [false, false, true, false] }, results[3].Series!.Rows.Select(row => row.Value));
            }
            else
            {
                Assert.Null(results[3].Series);
                Assert.Contains(scenario == "missing" ? "no attached attribute [Tag]" : "unambiguous file row", results[3].Error);
            }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SavedCompareMatchesTheSameRowAcrossAnIndependentRename(bool conflicting)
    {
        var input = MakeFile("input", "a.txt", "alpha");
        var side = MakeFile("other", "side.txt", "side data");
        var renamed = Path.Combine(Folder, "other", "renamed.txt");
        var graph = Save([Source("input"), Set("Tag", "marked"), Node("read-text"),
            Source("other"), Node("rename", ("value", "^side$"), ("replacement", "renamed")),
            Source("input"), Set("Tag", conflicting ? "different" : "marked"), Node("read-text"),
            Node("compare", ("type", "String"), ("value", "alpha"), ("right", "alpha"),
                ("condition", "[Tag] = 'marked' and [InputA] = [InputB]"))],
            [Files(0, 1), Files(1, 2), Files(3, 4), Files(5, 6), Files(6, 7),
                new(2, 8, "text", "value"), new(7, 8, "text", "right")]);

        Check(WorkflowRunner.Preview(graph, Folder, Folder));
        Assert.Equal("side data", File.ReadAllText(side));
        Assert.False(File.Exists(renamed));
        Check(WorkflowRunner.Run(graph, Folder, Folder));
        Assert.False(File.Exists(side));
        Assert.Equal("side data", File.ReadAllText(renamed));
        Assert.Equal("alpha", File.ReadAllText(input));

        void Check(IReadOnlyDictionary<int, NodeResult> results)
        {
            Assert.Equal(renamed, Assert.Single(results[4].Files));
            Assert.Equal("alpha", Assert.Single(results[2].Ports["text"].Series!.Rows).Value);
            Assert.Equal("alpha", Assert.Single(results[7].Ports["text"].Series!.Rows).Value);
            if (conflicting)
            {
                Assert.Null(results[8].Series);
                Assert.Contains("Conflicting attached values for [Tag]", results[8].Error);
            }
            else
            {
                Assert.Null(results[8].Error);
                Assert.Equal(true, Assert.Single(results[8].Series!.Rows).Value);
            }
        }
    }

    [Fact]
    public void SavedCompareDoesNotMergeRowsBeforeAndAfterSamePathReplacement()
    {
        var original = MakeFile("input", "a.txt", "original");
        var replacement = MakeFile("input", "b.txt", "replacement");
        var moved = Path.Combine(Folder, "input", "moved.txt");
        var graph = Save([Node("select-files", ("value", "input/a.txt")), Set("Tag", "marked"),
            Node("read-attribute", ("attribute", "Tag"), ("type", "String")),
            Node("rename", ("value", "^a$"), ("replacement", "moved")),
            Node("select-files", ("value", "input/b.txt")), Node("rename", ("value", "^b$"), ("replacement", "a")),
            Set("Tag", "marked"), Node("read-attribute", ("attribute", "Tag"), ("type", "String")),
            Node("compare", ("type", "String"), ("value", "marked"), ("right", "marked"),
                ("condition", "[Tag] = 'marked' and [InputA] = [InputB]"))],
            [Files(0, 1), Files(1, 2), Files(0, 3), Files(4, 5), Files(5, 6), Files(6, 7),
                new(2, 8, "attribute", "value"), new(7, 8, "attribute", "right")]);

        Check(WorkflowRunner.Preview(graph, Folder, Folder));
        Assert.Equal("original", File.ReadAllText(original));
        Assert.Equal("replacement", File.ReadAllText(replacement));
        Assert.False(File.Exists(moved));
        Check(WorkflowRunner.Run(graph, Folder, Folder));
        Assert.Equal("original", File.ReadAllText(moved));
        Assert.Equal("replacement", File.ReadAllText(original));
        Assert.False(File.Exists(replacement));

        void Check(IReadOnlyDictionary<int, NodeResult> results)
        {
            foreach (var reader in new[] { 2, 7 })
            {
                var row = Assert.Single(results[reader].Ports["attribute"].Series!.Rows);
                Assert.Equal(original, row.SourcePath);
                Assert.Equal("marked", row.Value);
            }
            Assert.Null(results[8].Series);
            Assert.Contains("unambiguous file row", results[8].Error);
        }
    }

    [Fact]
    public void SavedGenericTemplatesUseTheActualRowAcrossFilesAndValueSeries()
    {
        var source = MakeFile("input", "a.txt", "needle");
        var graph = Save([Source("input"), Set("Tag", "needle"), Set("Copied", "$([Tag] + '!')"), Node("read-text"),
            Node("contains", ("value", "dormant"), ("search", "$([Tag])"))],
            [Files(0, 1), Files(1, 2), Files(2, 3), new(3, 4, "text", "value")]);
        foreach (var results in new[] { WorkflowRunner.Preview(graph, Folder, Folder), WorkflowRunner.Run(graph, Folder, Folder) })
        {
            Assert.Null(results[2].Error);
            Assert.Equal("needle!", results[2].AttributeAt("Copied", 0));
            Assert.Equal(true, Assert.Single(results[4].Series!.Rows).Value);
        }
        Assert.Equal("needle", File.ReadAllText(source));
    }

    [Fact]
    public void SavedBuildStringCanUseAnAttributeAttachedToAnotherBindingOfTheSameRow()
    {
        MakeFile("input", "a.txt", "data");
        var graph = Save([Source("input"), Node("read-text"), Set("Tag", "attached"), Node("read-text"),
            Node("build-string", ("value", "$([InputA] + [InputB] + [Tag])"), ("input-a", ""), ("input-a-type", "String"),
                ("input-b", ""), ("input-b-type", "String"))],
            [Files(0, 1), Files(0, 2), Files(2, 3), new(1, 4, "text", "input-a"), new(3, 4, "text", "input-b")]);
        foreach (var results in new[] { WorkflowRunner.Preview(graph, Folder, Folder), WorkflowRunner.Run(graph, Folder, Folder) })
            Assert.Equal("datadataattached", Assert.Single(results[4].Series!.Rows).Value);
    }

    [Fact]
    public void SavedRenameReportsAMissingAttributeWithoutLosingTheNextRow()
    {
        var missing = MakeFile("missing", "a.txt", "skip");
        var source = MakeFile("input", "b.txt", "rename");
        var graph = Save([Source("missing"), Source("input"), Set("Target", "output"), Node("file-set-operations"),
            Node("rename", ("value", "^.+$"), ("replacement", "$([Target])"))],
            [Files(0, 3), Files(1, 2), new(2, 3, "files", "files-b"), Files(3, 4)]);
        var destination = Path.Combine(Folder, "input", "output.txt");
        Check(WorkflowRunner.Preview(graph, Folder, Folder)[4]);
        Assert.False(File.Exists(destination));
        Assert.Equal("rename", File.ReadAllText(source));
        Check(WorkflowRunner.Run(graph, Folder, Folder)[4]);
        Assert.Equal("rename", File.ReadAllText(destination));
        Assert.False(File.Exists(source));
        Assert.Equal("skip", File.ReadAllText(missing));

        void Check(NodeResult result)
        {
            Assert.Null(result.Error);
            Assert.Equal(destination, Assert.Single(result.Files));
            var diagnostic = Assert.Single(result.Effect!.Diagnostics);
            Assert.Equal(missing, diagnostic.Path);
            Assert.Contains("no attached attribute [Target]", diagnostic.Reason);
        }
    }

    [Fact]
    public void SavedScalarTypeCheckDoesNotSucceedWithAnUnboundAttribute()
    {
        var graph = Save([Node("is-string", ("value", "$([Tag])")), Node("is-string", ("value", "literal"))], []);
        foreach (var results in new[] { WorkflowRunner.Preview(graph, Folder, Folder), WorkflowRunner.Run(graph, Folder, Folder) })
        {
            Assert.Null(results[0].Scalar);
            Assert.Contains("unambiguous file row", results[0].Error);
            Assert.Equal("true", results[1].Scalar);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SavedRemoveAttributeRemovesTheNameSelectedByEachOccurrence(bool duplicatePath)
    {
        var first = MakeFile("input", "a.txt", "a");
        var second = duplicatePath ? first : MakeFile("input", "b.txt", "b");
        var nodes = new List<SavedNode> { Source("input"), Set("Tag", "keep-tag"), Set("Other", "keep-other"),
            Set("Selector", "$(if([Row Index] = 0, 'Tag', 'Other'))"), Node("remove-attribute", ("attribute", "$([Selector])")) };
        var links = new List<SavedLink> { Files(0, 1), Files(1, 2), Files(2, 3), Files(3, 4) };
        if (duplicatePath)
        {
            nodes.Add(Node("file-set-operations"));
            links[2] = Files(5, 3);
            links.AddRange([Files(2, 5), new(2, 5, "files", "files-b")]);
        }
        var graph = Save([.. nodes], [.. links]);
        foreach (var results in new[] { WorkflowRunner.Preview(graph, Folder, Folder), WorkflowRunner.Run(graph, Folder, Folder) })
        {
            var result = results[4];
            Assert.Null(result.Error);
            Assert.Equal([first, second], result.Files);
            Assert.Null(result.AttributeAt("Tag", 0));
            Assert.Equal("keep-tag", result.AttributeAt("Tag", 1));
            Assert.Equal("keep-other", result.AttributeAt("Other", 0));
            Assert.Null(result.AttributeAt("Other", 1));
            Assert.Equal("Tag", results[3].AttributeAt("Selector", 0));
            Assert.Equal("keep-tag", results[3].AttributeAt("Tag", 0));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SavedSortRequiresOneCommonKeyAcrossTheSelection(bool conflicting)
    {
        var first = MakeFile("input", "a.txt", "a");
        var second = MakeFile("input", "b.txt", "b");
        var graph = Save([Source("input"), Set("Rank", "$(20 - [Row Index])"),
            Set("Selector", conflicting ? "$(if([Row Index] = 0, 'Rank', 'Unknown'))" : "Rank"),
            Node("sort", ("value", "$([Selector])"), ("descending", "false"))],
            [Files(0, 1), Files(1, 2), Files(2, 3)]);
        foreach (var results in new[] { WorkflowRunner.Preview(graph, Folder, Folder), WorkflowRunner.Run(graph, Folder, Folder) })
        {
            if (conflicting)
            {
                Assert.Contains("same sort key", results[3].Error);
                Assert.Empty(results[3].Files);
            }
            else
            {
                Assert.Null(results[3].Error);
                Assert.Equal([second, first], results[3].Files);
            }
        }
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void SavedRunToolBatchNeverBorrowsAnAttachedAttributeFromTheFirstOfSeveralRows(bool attribute, bool multiple)
    {
        var first = MakeFile("input", "a.txt", "a");
        var second = multiple ? MakeFile("input", "b.txt", "b") : null;
        var executable = Path.Combine(Folder, "fixture.exe");
        File.WriteAllText(executable, "Recorder only; never executed.");
        var graph = Save([Source("input"), Set("Tag", "$('row-' + [Row Index])"),
            Node("run-tool", ("expression", $"\"{executable}\" {{FilesIn}} {{A}}"), ("batch", "true"),
                ("input-a", attribute ? "$([Tag])" : "$('row-' + [Row Index])"), ("input-a-type", "String"))],
            [Files(0, 1), Files(1, 2)]);
        var calls = new List<string[]>();
        var approval = new RunToolAuthorization([executable], (start, _) => { calls.Add(start.ArgumentList.ToArray()); return 0; });
        Assert.Contains("did not launch", WorkflowRunner.Preview(graph, Folder, Folder)[2].Warning);
        Assert.Empty(calls);
        var result = WorkflowRunner.Run(graph, Folder, Folder, runTool: approval)[2];
        if (attribute && multiple)
        {
            Assert.Empty(calls);
            Assert.Empty(result.Files);
            Assert.Contains("unambiguous file row", Assert.Single(result.Effect!.Diagnostics).Reason);
        }
        else
        {
            Assert.Equal(multiple ? [first, second!, "row-0"] : new[] { first, "row-0" }, Assert.Single(calls));
            Assert.Empty(result.Effect!.Diagnostics);
        }
    }

    [Theory]
    [InlineData("direct", false)]
    [InlineData("root", false)]
    [InlineData("nested", false)]
    [InlineData("root", true)]
    [InlineData("cli", true)]
    [InlineData("wired", true)]
    public void SavedPromotedEditJsonPreservesAuthorship(string mode, bool quoted)
    {
        const string original = "{\"n\":0}";
        var first = MakeFile("input", "a.json", original);
        var second = MakeFile("input", "b.json", original);
        var expression = quoted ? "\"$([Tag])\"" : "$([Tag])";
        var graph = SavePromoted(mode, Set("Tag", "$([Row Index] + 7)"), Node("edit-json", ("field", "n"), ("value", "0")), expression,
            Node("replace-text"));

        var preview = WorkflowRunner.Preview(graph, Folder, Folder)[3];
        Assert.Equal(2, preview.Effect?.Succeeded);
        Assert.Equal(original, File.ReadAllText(first));
        Assert.Equal(original, File.ReadAllText(second));
        var run = WorkflowRunner.Run(graph, Folder, Folder)[3];
        Assert.Equal(2, run.Effect?.Succeeded);
        var opaque = mode is "wired" or "cli";
        Assert.Equal(opaque ? "{\"n\":\"$([Tag])\"}" : quoted ? "{\"n\":\"7\"}" : "{\"n\":7}", File.ReadAllText(first));
        Assert.Equal(opaque ? "{\"n\":\"$([Tag])\"}" : quoted ? "{\"n\":\"8\"}" : "{\"n\":8}", File.ReadAllText(second));
    }

    [Theory]
    [InlineData("direct")]
    [InlineData("root")]
    [InlineData("nested")]
    [InlineData("wired")]
    [InlineData("cli")]
    public void SavedPromotedFilterByExtensionPreservesAuthorship(string mode)
    {
        var first = MakeFile("input", "a.txt", "a");
        MakeFile("input", "b.csv", "b");
        var graph = SavePromoted(mode, Set("Wanted", ".txt"), Node("filter-by-extension", ("value", ".csv")), "$([Wanted])");
        foreach (var results in new[] { WorkflowRunner.Preview(graph, Folder, Folder), WorkflowRunner.Run(graph, Folder, Folder) })
        {
            var result = mode == "nested" ? results[2].Ports["out"] : results[2];
            if (mode is "wired" or "cli")
            {
                Assert.Empty(result.Files);
                Assert.Contains("Enter a file extension", result.Error);
            }
            else
            {
                Assert.Null(result.Error);
                Assert.Equal(first, Assert.Single(result.Files));
            }
        }
    }

    private GraphData SavePromoted(string mode, SavedNode attach, SavedNode consumer, string authored, SavedNode? downstream = null)
    {
        var nodes = new List<SavedNode> { Source("input"), attach, consumer };
        var links = new List<SavedLink> { Files(0, 1), Files(1, 2) };
        if (downstream is not null)
        {
            nodes.Add(downstream);
            links.Add(new(2, 3, mode == "nested" ? "out" : "files", "files"));
        }
        var inputIndex = nodes.Count;
        if (mode == "direct") consumer.Parameters["value"] = authored;
        else if (mode == "nested")
        {
            nodes[2] = Node("subnet", ("field", authored)) with { Name = "Nested Field", Network = new([
                Node("input") with { Port = new("incoming", "Incoming", PortType.Files) },
                Node("input") with { Port = new("field", "Field", PortType.String, new("field", "Field", PortType.String, "")) },
                consumer, Node("output") with { Port = new("out", "Out", PortType.Files) }],
                [new(0, 2, "port", "files"), new(1, 2, "port", "value"), new(2, 3, "files", "port")]) };
            links[1] = new(1, 2, "files", "incoming");
        }
        else
        {
            nodes.Add(Node("input", ("set-default", "true"), ("default-value", authored)) with { Port = new("field", "Field", PortType.String) });
            links.Add(new(inputIndex, 2, "port", "value"));
            if (mode == "wired")
            {
                nodes.Add(Node("build-string", ("value", authored.Replace("$(", "$$(", StringComparison.Ordinal))));
                links.Add(new(inputIndex + 1, inputIndex, "value", "default-value"));
            }
        }
        var graph = Save([.. nodes], [.. links]);
        if (mode == "cli") graph.Nodes[inputIndex] = graph.Nodes[inputIndex] with { CliInput = new([], Scalar: authored) };
        return graph;
    }

    private string MakeFile(string folder, string name, string text)
    {
        var path = Path.Combine(_folder.CreateSubdirectory(folder).FullName, name);
        File.WriteAllText(path, text);
        return path;
    }

    private GraphData Save(SavedNode[] nodes, SavedLink[] links)
    {
        var path = Path.Combine(Folder, "workflow.ndir");
        ProjectFile.Save(path, new(nodes, links), new(), Folder);
        return ProjectFile.Load(path).Graph;
    }

    private static SavedNode Source(string folder) => Node("goto", ("value", folder));
    private static SavedNode Set(string attribute, string value) => Node("set-attribute", ("attribute", attribute), ("value", value), ("type", "String"));
    private static SavedLink Files(int from, int to) => new(from, to, "files", "files");
    private static SavedNode Node(string kind, params (string Id, string Value)[] values) =>
        new(kind, 0, 0, values.ToDictionary(p => p.Id, p => p.Value));

    public void Dispose() => _folder.Delete(recursive: true);
}
