using NodeDir.Core;

namespace NodeDir.Tests;

public sealed class SequenceTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("ndir-sequence-");
    private string Folder => _folder.FullName;
    public void Dispose() => _folder.Delete(recursive: true);

    [Theory]
    [InlineData("$(2 .. 3) / $(2 + 3 * 4) / $((4 % 3) == 1)", "23 / 14 / true")]
    [InlineData("$(2..3+4..'!') / $(1.5e1 / 2 >= 7.5)", "27! / true")]
    [InlineData("$(('a)' .. \"b\" .. true) == 'a)btrue') / $(8 / 2 - -1 > 4)", "true / true")]
    [InlineData("{{#}}-$( {##} + 2 )-$(false .. '!' .. 4)", "{#}-2-false!4")]
    [InlineData("$({##} .. '!') / $({##} == 0)", "00! / true")]
    public void AuthoredStringExpressionsRenderInPreviewAndRun(string template, string expected)
    {
        var graph = new GraphData([new("variable", 0, 0, new() { ["value"] = template }, VariableType: PortType.String)], []);
        foreach (var result in new[] { WorkflowRunner.Preview(graph, Folder, Folder)[0], WorkflowRunner.Run(graph, Folder, Folder)[0] })
        {
            Assert.Null(result.Error);
            Assert.Equal(expected, result.Scalar);
        }
    }

    [Fact]
    public void BuildStringKeepsStringSpellingAndUsesExplicitTypesForEquality()
    {
        var graph = new GraphData([
            new("variable", 0, 0, new() { ["value"] = "0007" }),
            new("build-string", 0, 0, new() {
                ["value"] = "$({InputA} .. ':' .. {InputB})/$({InputA} == '0007')/$({InputA} == 7)/$({InputA} + 2)/$({InputB} == true)/$({InputC} == 7)/$({InputD} == true)",
                ["input-a-type"] = "String", ["input-a"] = "", ["input-b-type"] = "String", ["input-b"] = "TRUE",
                ["input-c-type"] = "Number", ["input-c"] = "0007", ["input-d-type"] = "Boolean", ["input-d"] = "true" })],
            [new(0, 1, "value", "input-a")]);
        foreach (var result in new[] { WorkflowRunner.Preview(graph, Folder, Folder)[1], WorkflowRunner.Run(graph, Folder, Folder)[1] })
            Assert.Equal("0007:TRUE/true/false/9/false/true/true", result.Scalar);
    }

    [Theory]
    [InlineData("1 / (1 - {#})", new[] { "a.txt", "c.txt" }, "b.txt", false, false)]
    [InlineData("1 / {#}", new[] { "b.txt", "c.txt" }, "a.txt", false, false)]
    [InlineData("1 / {#}", new[] { "b.txt", "c.txt" }, "a.txt", true, false)]
    [InlineData("1 / {#}", new[] { "b.txt", "c.txt" }, "a.txt", true, true)]
    public void RenameKeepsSuccessfulRowsWhenAnExpressionFails(string expression, string[] successful, string failed, bool promoted, bool conditional)
    {
        var directory = _folder.CreateSubdirectory("files").FullName;
        foreach (var name in new[] { "a.txt", "b.txt", "c.txt" }) File.WriteAllText(Path.Combine(directory, name), name);
        var rename = new SavedNode("rename", 0, 0, new() { ["value"] = "^.+$", ["replacement"] = "$0-$({#} + 10)-$(" + expression + ")" });
        var target = promoted ? PromoteTextParameter(rename, "replacement") : rename;
        if (conditional)
        {
            // Wire the outer expression to a parameter referenced by the inner promotion.
            target = target with { Parameters = new() { ["source"] = rename.Parameters["replacement"], ["replacement"] = "{Source}" },
                Network = target.Network! with { Nodes = [.. target.Network.Nodes,
                    new("input", 0, 0, new(), Port: new("source", "Source", PortType.String, new("source", "Source", PortType.String, "")))] } };
            target = PromoteTextParameter(target, "source");
        }
        var graph = new GraphData([
            new("goto", 0, 0, new() { ["value"] = "files" }),
            new("sort", 0, 0, new() { ["value"] = "System.FileName", ["descending"] = "false" }),
            target,
            .. (conditional ? new SavedNode[] { new("branch", 0, 0, new() { ["condition"] = "false" }) } : [])],
            [new(0, 1, "files", "files"), new(1, 2, "files", "files")]);
        var preview = WorkflowRunner.Preview(graph, Folder, Folder)[2];
        Check(preview);
        Assert.All(preview.Files, path => Assert.False(File.Exists(path)));
        var run = WorkflowRunner.Run(graph, Folder, Folder)[2];
        Check(run);
        Assert.Equal(preview.Files, run.Files);
        Assert.Equal(successful, run.Files.Select(File.ReadAllText));
        Assert.True(File.Exists(Path.Combine(directory, failed)));

        void Check(NodeResult result)
        {
            if (conditional)
            {
                Assert.Null(result.Error);
                Assert.Null(result.Children![1].Error);
                result = result.Children[2];
            }
            Assert.Null(result.Error);
            if (promoted) Assert.Null(result.Children![1].Error);
            result = promoted ? result.Children![2] : result;
            Assert.Null(result.Error);
            Assert.Equal(2, result.Effect!.Succeeded);
            var diagnostic = Assert.Single(result.Effect.Diagnostics);
            Assert.Equal(Path.Combine(directory, failed), diagnostic.Path);
            Assert.Contains("divide by zero", diagnostic.Reason);
        }
    }

    [Theory]
    [InlineData("1 / (1 - {#})", new[] { "a.txt", "c.txt" }, "b.txt", false)]
    [InlineData("1 / {#}", new[] { "b.txt", "c.txt" }, "a.txt", false)]
    [InlineData("1 / {#}", new[] { "b.txt", "c.txt" }, "a.txt", true)]
    public void ReplaceTextKeepsWritesWhenAnAttributeNameExpressionFails(string expression, string[] successful, string failed, bool promoted)
    {
        var directory = _folder.CreateSubdirectory("files").FullName;
        var original = new[] { "a.txt", "b.txt", "c.txt" };
        foreach (var name in original) File.WriteAllText(Path.Combine(directory, name), name);
        var replace = new SavedNode("replace-text", 0, 0, new() { ["attribute"] = "Text$((" + expression + ") * 0)" });
        var graph = new GraphData([
            new("goto", 0, 0, new() { ["value"] = "files" }),
            new("sort", 0, 0, new() { ["value"] = "System.FileName", ["descending"] = "false" }),
            new("set-attribute", 0, 0, new() { ["attribute"] = "Text0", ["type"] = "String", ["value"] = "updated" }),
            promoted ? PromoteTextParameter(replace, "attribute") : replace],
            [new(0, 1, "files", "files"), new(1, 2, "files", "files"), new(2, 3, "files", "files")]);
        Check(WorkflowRunner.Preview(graph, Folder, Folder)[3]);
        Assert.All(original, name => Assert.Equal(name, File.ReadAllText(Path.Combine(directory, name))));
        Check(WorkflowRunner.Run(graph, Folder, Folder)[3]);
        Assert.All(successful, name => Assert.Equal("updated", File.ReadAllText(Path.Combine(directory, name))));
        Assert.Equal(failed, File.ReadAllText(Path.Combine(directory, failed)));

        void Check(NodeResult result)
        {
            Assert.Null(result.Error);
            if (promoted) Assert.Null(result.Children![1].Error);
            result = promoted ? result.Children![2] : result;
            Assert.Null(result.Error);
            Assert.Equal(2, result.Effect!.Succeeded);
            var diagnostic = Assert.Single(result.Effect.Diagnostics);
            Assert.Equal(Path.Combine(directory, failed), diagnostic.Path);
            Assert.Contains("divide by zero", diagnostic.Reason);
        }
    }

    private static SavedNode PromoteTextParameter(SavedNode node, string field) => new("subnet", 0, 0,
        new() { [field] = node.Parameters[field] }, Name: "Promoted text parameter", Network: new([
            new("input", 0, 0, new(), Port: new("files", "Files", PortType.Files)),
            new("input", 0, 0, new(), Port: new(field, "Text parameter", PortType.String, new(field, "Text parameter", PortType.String, ""))),
            node with { Parameters = new(node.Parameters) { [field] = "dormant" } },
            new("output", 0, 0, new(), Port: new("result", "Result", PortType.Files))],
            [new(0, 2, "port", "files"), new(1, 2, "port", field), new(2, 3, node.Network is null ? "files" : "result", "port")]));

    [Fact]
    public void FailedPromotedScalarDoesNotUseTheOpenWithFallback()
    {
        var files = _folder.CreateSubdirectory("files");
        File.WriteAllText(Path.Combine(files.FullName, "a.txt"), "fixture");
        var fallback = Path.Combine(Folder, "fallback.exe");
        File.WriteAllText(fallback, "fake application");
        var graph = new GraphData([
            new("goto", 0, 0, new() { ["value"] = "files" }),
            new("subnet", 0, 0, new() { ["text"] = "unused-$(1 / {#}).exe" }, Name: "Application text", Network: new([
                new("input", 0, 0, new(), Port: new("text", "Text", PortType.String, new("text", "Text", PortType.String, ""))),
                new("output", 0, 0, new(), Port: new("result", "Result", PortType.String))], [new(0, 1, "port", "port")])),
            new("open-with", 0, 0, new() { ["application"] = fallback })],
            [new(0, 2, "files", "files"), new(1, 2, "result", "application")]);
        Assert.Empty(OpenWithAuthorization.ConfiguredApplications(graph));
        var authorization = new OpenWithAuthorization([], _ => Assert.Fail("Invalid text must not launch."),
            (_, _) => { Assert.Fail("Invalid text must not request approval."); return false; });
        foreach (var results in new[] { WorkflowRunner.Preview(graph, Folder, Folder), WorkflowRunner.Run(graph, Folder, Folder, openWith: authorization) })
        {
            Assert.Null(results[1].Scalar);
            Assert.Contains("divide by zero", results[2].Error);
            Assert.Null(results[2].Effect);
        }
    }

    [Fact]
    public void BuildStringDiagnosesBadRowsWithoutDiscardingValidValues()
    {
        var files = _folder.CreateSubdirectory("files");
        foreach (var (name, text) in new[] { ("a.txt", "2"), ("b.txt", "0"), ("c.txt", "4") })
            File.WriteAllText(Path.Combine(files.FullName, name), text);
        var graph = new GraphData([
            new("goto", 0, 0, new() { ["value"] = "files" }),
            new("sort", 0, 0, new() { ["value"] = "System.FileName", ["descending"] = "false" }),
            new("read-text", 0, 0, new()),
            new("build-string", 0, 0, new() { ["value"] = "$(4 / {InputA})", ["input-a-type"] = "String", ["input-a"] = "" })],
            [new(0, 1, "files", "files"), new(1, 2, "files", "files"), new(2, 3, "text", "input-a")]);
        foreach (var result in new[] { WorkflowRunner.Preview(graph, Folder, Folder)[3], WorkflowRunner.Run(graph, Folder, Folder)[3] })
        {
            Assert.Null(result.Error);
            Assert.Equal(new object?[] { "2", null, "1" }, result.Series!.Rows.Select(row => row.Value));
            Assert.Contains("'b.txt': String expression cannot divide by zero", result.Warning);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CopyKeepsSavedPathSpellingAndAcceptsOpaqueComputedPaths(bool wired)
    {
        var folder = _folder.CreateSubdirectory("files");
        File.WriteAllText(Path.Combine(folder.FullName, "a.txt"), "source");
        var destination = wired ? "chosen-5-$(6+7)" : "chosen-$(2+3)";
        var graph = new GraphData([
            new("goto", 0, 0, new() { ["value"] = "files" }),
            new("copy", 0, 0, new() { ["value"] = "chosen-$(2+3)" }),
            .. (wired ? new SavedNode[] { new("build-string", 0, 0, new() { ["value"] = "chosen-$(2+3)-$$(6+7)" }) } : [])],
            [new(0, 1, "files", "files"), .. (wired ? new SavedLink[] { new(2, 1, "value", "value") } : [])]);
        var path = Path.Combine(Folder, "copy.ndir");
        ProjectFile.Save(path, graph, new(), Folder);
        graph = ProjectFile.Load(path).Graph;
        var expected = Path.Combine(Folder, destination, "a.txt");
        var preview = WorkflowRunner.Preview(graph, Folder, Folder)[1];
        Assert.Equal(expected, Assert.Single(preview.Files));
        Assert.False(File.Exists(expected));
        var run = WorkflowRunner.Run(graph, Folder, Folder)[1];
        Assert.Equal(expected, Assert.Single(run.Files));
        Assert.Equal(1, run.Effect!.Succeeded);
        Assert.Empty(run.Effect.Diagnostics);
        Assert.Equal("source", File.ReadAllText(expected));
        Assert.False(Directory.Exists(Path.Combine(Folder, "chosen-5")));
        Assert.False(Directory.Exists(Path.Combine(Folder, "chosen-5-13")));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void OpenWithKeepsLiteralOrComputedApplicationAndApprovesExactPath(bool promoted, bool wired)
    {
        var files = _folder.CreateSubdirectory("files");
        var document = Path.Combine(files.FullName, "a.txt");
        File.WriteAllText(document, "fixture");
        var raw = Path.Combine(Folder, "chosen-$(2+3).exe");
        var expected = wired ? Path.Combine(Folder, "chosen-5-$(6+7).exe") : raw;
        foreach (var file in new[] { expected, Path.Combine(Folder, "chosen-5.exe") }) File.WriteAllText(file, "fake application");
        var open = new SavedNode("open-with", 0, 0, new() { ["application"] = raw });
        // Deliberately use a plain binding description to exercise the effective target, not only UI metadata.
        var target = promoted ? new("subnet", 0, 0, new() { ["application"] = raw }, Name: "Open documents", Network: new([
            new("input", 0, 0, new(), Port: new("files", "Files", PortType.Files)),
            new("input", 0, 0, new(), Port: new("application", "Application", PortType.String, new("application", "Application", PortType.String, ""))),
            open, new("output", 0, 0, new(), Port: new("result", "Result", PortType.Files))],
            [new(0, 2, "port", "files"), new(1, 2, "port", "application"), new(2, 3, "files", "port")])) : open;
        var graph = new GraphData([new("goto", 0, 0, new() { ["value"] = "files" }), target,
            .. (wired ? new SavedNode[] { new("build-string", 0, 0, new() { ["value"] = Folder + "\\chosen-$(2+3)-$$(6+7).exe" }) } : [])],
            [new(0, 1, "files", "files"), .. (wired ? new SavedLink[] { new(2, 1, "value", "application") } : [])]);
        Assert.Equal(wired ? [] : new[] { expected }, OpenWithAuthorization.ConfiguredApplications(graph));
        var approvals = new List<string>();
        var launches = new List<(string Application, string Document)>();
        var authorization = new OpenWithAuthorization([], start => launches.Add((start.FileName, Assert.Single(start.ArgumentList))),
            (app, _) => { approvals.Add(app); return app == expected; });
        Assert.Equal(document, Assert.Single(WorkflowRunner.Preview(graph, Folder, Folder)[1].Files));
        Assert.Empty(approvals);
        Assert.Empty(launches);
        var run = WorkflowRunner.Run(graph, Folder, Folder, openWith: authorization)[1];
        Assert.Equal(document, Assert.Single(run.Files));
        Assert.Equal(1, (promoted ? run.Children![2] : run).Effect!.Succeeded);
        Assert.Equal(expected, Assert.Single(approvals));
        Assert.Equal((expected, document), Assert.Single(launches));
    }

    [Fact]
    public void RegexReplacementBoundsAggregateExpressionOutput()
    {
        const int valueLimit = 65536;
        var graph = new GraphData([
            new("regex-replace", 0, 0, new() { ["value"] = "a" + new string('x', valueLimit - 1),
                ["pattern"] = "a", ["replacement"] = "$({Text})" })], []);
        Assert.Equal(2 * valueLimit - 1, WorkflowRunner.Preview(graph, Folder, Folder)[0].Scalar!.Length);
        graph.Nodes[0].Parameters["value"] = new string('a', 65) + new string('x', valueLimit - 65);
        Assert.Contains("output exceeds", WorkflowRunner.Preview(graph, Folder, Folder)[0].Error);
    }

    [Fact]
    public void BuildStringUsesSavedTypedInputsAndKeepsWiredTextOpaque()
    {
        var graph = new GraphData([
            new("variable", 0, 0, new() { ["value"] = "5" }, VariableType: PortType.Number),
            new("variable", 0, 0, new() { ["value"] = "$$(2 + 3) {{InputA}}" }),
            new("build-string", 0, 0, new() { ["value"] = "$( {InputA} + 3 ) / $({InputB} .. '!') / $({InputC} == true)",
                ["input-a-type"] = "Number", ["input-a"] = "2", ["input-b-type"] = "String", ["input-b"] = "unused",
                ["input-c-type"] = "Boolean", ["input-c"] = "true" })],
            [new(0, 2, "value", "input-a"), new(1, 2, "value", "input-b")]);
        var path = Path.Combine(Folder, "build.ndir");
        ProjectFile.Save(path, graph, new(), Folder);
        var saved = ProjectFile.Load(path).Graph;
        Assert.Equal("2", saved.Nodes[2].Parameters["input-a"]);
        foreach (var result in new[] { WorkflowRunner.Preview(saved, Folder, Folder)[2], WorkflowRunner.Run(saved, Folder, Folder)[2] })
        {
            Assert.Null(result.Error);
            Assert.Equal("8 / $(2 + 3) {InputA}! / true", result.Scalar);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BuildStringFormatsEachOccurrenceAndSkipsAnUnusedWiredSupplier(bool conditional)
    {
        var files = _folder.CreateSubdirectory("files");
        File.WriteAllText(Path.Combine(files.FullName, "a.txt"), "1");
        File.WriteAllText(Path.Combine(files.FullName, "b.txt"), "2");
        var graph = new GraphData([
            new("goto", 0, 0, new() { ["value"] = "files" }),
            new("sort", 0, 0, new() { ["value"] = "System.FileName", ["descending"] = "true" }),
            new("read-text", 0, 0, new()),
            new("variable", 0, 0, new() { ["value"] = "$(1 / 0)" }),
            new("build-string", 0, 0, new() { ["value"] = "$( {InputA} + {#} ):{##}:{InputA}",
                ["input-a-type"] = "String", ["input-a"] = "", ["input-b-type"] = "String", ["input-b"] = "" }),
            .. (conditional ? new SavedNode[] { new("branch", 0, 0, new() { ["condition"] = "false" }) } : [])],
            [new(0, 1, "files", "files"), new(1, 2, "files", "files"), new(2, 4, "text", "input-a"), new(3, 4, "value", "input-b")]);
        foreach (var results in new[] { WorkflowRunner.Preview(graph, Folder, Folder), WorkflowRunner.Run(graph, Folder, Folder) })
        {
            Assert.DoesNotContain(3, results.Keys);
            Assert.Null(results[4].Error);
            var rows = Assert.IsType<ValueSeries>(results[4].Series).Rows;
            Assert.Equal(new[] { "b.txt", "a.txt" }, rows.Select(row => Path.GetFileName(row.SourcePath)));
            Assert.Equal(new object[] { "2:00:2", "2:01:1" }, rows.Select(row => row.Value));
        }
    }

    [Fact]
    public void BuildStringMatchesExpressionOperandsByOccurrenceAndKeepsMissingRows()
    {
        var files = _folder.CreateSubdirectory("files");
        foreach (var (name, text) in new[] { ("a.txt", "1"), ("b.txt", "2"), ("c.txt", "3") })
            File.WriteAllText(Path.Combine(files.FullName, name), text);
        var graph = new GraphData([
            new("goto", 0, 0, new() { ["value"] = "files" }),
            new("sort", 0, 0, new() { ["value"] = "System.FileName", ["descending"] = "true" }),
            new("read-text", 0, 0, new()),
            new("sort", 0, 0, new() { ["value"] = "System.FileName", ["descending"] = "false" }),
            new("select-range", 0, 0, new() { ["value"] = "0", ["end"] = "1" }),
            new("read-text", 0, 0, new()),
            new("build-string", 0, 0, new() { ["value"] = "$({InputA} + {InputB})-{##}",
                ["input-a-type"] = "String", ["input-a"] = "", ["input-b-type"] = "String", ["input-b"] = "" })],
            [new(0, 1, "files", "files"), new(1, 2, "files", "files"), new(0, 3, "files", "files"),
             new(3, 4, "files", "files"), new(4, 5, "files", "files"), new(2, 6, "text", "input-a"), new(5, 6, "text", "input-b")]);
        foreach (var result in new[] { WorkflowRunner.Preview(graph, Folder, Folder)[6], WorkflowRunner.Run(graph, Folder, Folder)[6] })
        {
            Assert.Null(result.Error);
            var rows = Assert.IsType<ValueSeries>(result.Series).Rows;
            Assert.Equal(new[] { "c.txt", "b.txt", "a.txt" }, rows.Select(row => Path.GetFileName(row.SourcePath)));
            Assert.Equal(new object?[] { null, "4-01", "2-02" }, rows.Select(row => row.Value));
        }
    }

    [Theory]
    [InlineData("$(4 / 0)", "zero")]
    [InlineData("$(1 + 2", "expected ')'")]
    [InlineData("$( {Unknown} .. ' ending' )", "Unknown parameter reference {Unknown}")]
    public void InvalidStringExpressionReportsTheOperation(string template, string diagnostic)
    {
        var graph = new GraphData([new("variable", 0, 0, new() { ["value"] = template }, VariableType: PortType.String)], []);
        Assert.Contains(diagnostic, WorkflowRunner.Preview(graph, Folder, Folder)[0].Error);
    }

    [Fact]
    public void StringExpressionNestingIsBounded()
    {
        var template = "$(" + new string('(', 40) + "1" + new string(')', 41);
        var graph = new GraphData([new("variable", 0, 0, new() { ["value"] = template })], []);
        Assert.Contains("nesting exceeds", WorkflowRunner.Preview(graph, Folder, Folder)[0].Error);
    }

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
    public void ConditionComparesLiteralSequenceReferenceAndExpressionSpelling()
    {
        var graph = new GraphData([new("compare", 0, 0, new() { ["value"] = "{{#}} {{InputA}} {{{{x}}}} $$(2 + 3)", ["right"] = "", ["type"] = "String",
            ["condition"] = "InputA == '{#} {InputA} {{x}} $(2 + 3)'" })], []);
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

    [Theory]
    [InlineData("{#}", "0", "1")]
    [InlineData("$({#} + 2)", "2", "3")]
    public void EditJsonFormatsFieldAndNumericValueForEachDocument(string valueTemplate, string first, string second)
    {
        foreach (var name in new[] { "a.json", "b.json" }) File.WriteAllText(Path.Combine(Folder, name), "{\"key0\":0,\"key1\":0}");
        var graph = new GraphData([new("goto", 0, 0, new() { ["value"] = "." }),
            new("sort", 0, 0, new() { ["value"] = "System.FileName", ["descending"] = "false" }),
            new("edit-json", 0, 0, new() { ["field"] = "key{#}", ["value"] = "{\"outer\":{\"index\":" + valueTemplate + "}}" })],
            [new(0, 1, "files", "files"), new(1, 2, "files", "files")]);
        foreach (var result in new[] { WorkflowRunner.Preview(graph, Folder, Folder)[2], WorkflowRunner.Run(graph, Folder, Folder)[2] })
            Assert.Equal(new object[] { "{\"key0\":{\"outer\":{\"index\":" + first + "}},\"key1\":0}", "{\"key0\":0,\"key1\":{\"outer\":{\"index\":" + second + "}}}" },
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
    [InlineData("1 / (1 - {#})", new[] { "a.txt", "c.txt" }, "b.txt")]
    [InlineData("1 / {#}", new[] { "b.txt", "c.txt" }, "a.txt")]
    public void OpenWithIsolatesBadRowsFromAuthoredTextFeedingAPromotedPath(string expression, string[] successful, string failed)
    {
        var directory = _folder.CreateSubdirectory("files").FullName;
        foreach (var name in new[] { "a.txt", "b.txt", "c.txt" }) File.WriteAllText(Path.Combine(directory, name), "0");
        var app = Path.Combine(Folder, "Viewer0.exe");
        File.WriteAllText(app, "fake application");
        var graph = new GraphData([
            new("goto", 0, 0, new() { ["value"] = "files" }),
            new("sort", 0, 0, new() { ["value"] = "System.FileName", ["descending"] = "false" }),
            new("read-text", 0, 0, new()),
            new("subnet", 0, 0, new() { ["text"] = "", ["computed"] = "$(" + expression + " * 0 + {Text})",
                ["application"] = Path.Combine(Folder, "Viewer{Computed}.exe") }, Name: "Open documents", Network: new([
                new("input", 0, 0, new(), Port: new("files", "Files", PortType.Files)),
                new("input", 0, 0, new(), Port: new("text", "Text", PortType.String, ValueOperation.Operand("text", "Text", PortType.String))),
                new("input", 0, 0, new(), Port: new("computed", "Computed", PortType.String, ValueOperation.Operand("computed", "Computed", PortType.String))),
                new("input", 0, 0, new(), Port: new("application", "Application", PortType.String, OpenWithNode.ApplicationParameter)),
                new("open-with", 0, 0, new() { ["application"] = "" }),
                new("output", 0, 0, new(), Port: new("result", "Result", PortType.Files))],
                [new(0, 4, "port", "files"), new(3, 4, "port", "application"), new(4, 5, "files", "port")]))],
            [new(0, 1, "files", "files"), new(1, 2, "files", "files"), new(1, 3, "files", "files"), new(2, 3, "text", "text")]);
        Assert.Empty(OpenWithAuthorization.ConfiguredApplications(graph));
        var approvals = new List<string>();
        var launches = new List<string>();
        var authorization = new OpenWithAuthorization([], start =>
        {
            Assert.Equal(app, start.FileName);
            launches.Add(Assert.Single(start.ArgumentList));
        }, (path, _) => { approvals.Add(path); return path == app; });
        var expected = successful.Select(name => Path.Combine(directory, name)).ToArray();
        Check(WorkflowRunner.Preview(graph, Folder, Folder)[3]);
        Assert.Empty(approvals);
        Assert.Empty(launches);
        Check(WorkflowRunner.Run(graph, Folder, Folder, openWith: authorization)[3]);
        Assert.Equal(app, Assert.Single(approvals));
        Assert.Equal(expected, launches);

        using var cancellation = new CancellationTokenSource();
        var interrupted = new OpenWithAuthorization([], _ => Assert.Fail("A canceled approval must not launch."),
            (_, _) => { cancellation.Cancel(); return true; });
        Assert.ThrowsAny<OperationCanceledException>(() => WorkflowRunner.Run(graph, Folder, Folder,
            cancellation.Token, openWith: interrupted));

        void Check(NodeResult subnet)
        {
            Assert.Equal(expected, subnet.Files);
            var result = subnet.Children![4];
            Assert.Equal(2, result.Effect!.Succeeded);
            var diagnostic = Assert.Single(result.Effect.Diagnostics);
            Assert.Equal(Path.Combine(directory, failed), diagnostic.Path);
            Assert.Contains("divide by zero", diagnostic.Reason);
        }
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
