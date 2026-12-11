using NodeDir.Core;

namespace NodeDir.Tests;

public sealed class SequenceTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("ndir-sequence-");
    private string Folder => _folder.FullName;
    public void Dispose() => _folder.Delete(recursive: true);

    [Theory]
    [InlineData("prefix-$(if(2 in (1, 2, 3), Pow(2, 3), 0))-{##}", "prefix-8-00")]
    [InlineData("$(if(true, 'escaped \\')', 1 / 0))", "escaped ')")]
    [InlineData("$('' + 2 + 3) / $(2 + 3 * 4) / $((4 % 3) = 1)", "23 / 14 / true")]
    [InlineData("$('' + 2 + (3 + 4) + '!') / $(1.5e1 / 2 >= 7.5)", "27! / true")]
    [InlineData("$(('a)' + \"b\" + if(true, 'true', 'false')) = 'a)btrue') / $(8 / 2 - -1 > 4)", "true / true")]
    [InlineData("{{#}}-$([Row Index] + 2)-$(if(false, 'true', 'false') + '!' + 4)", "{#}-2-false!4")]
    [InlineData("{##}! / $([Row Index] = 0)", "00! / true")]
    public void AuthoredStringExpressionsRenderInPreviewAndRun(string template, string expected)
    {
        var graph = new GraphData([new("variable", 0, 0, new() { ["value"] = template }, VariableType: PortType.String)], []);
        foreach (var result in new[] { WorkflowRunner.Preview(graph, Folder, Folder)[0], WorkflowRunner.Run(graph, Folder, Folder)[0] })
        {
            Assert.Null(result.Error);
            Assert.Equal(expected, result.Scalar);
        }
    }

    [Theory]
    [InlineData("$([InputA] * 2 + 2)", "202")]
    [InlineData("$(2 + [InputA] * 1)", "102")]
    [InlineData("$(-[InputA] / 4 % 6)", "-1")]
    [InlineData("$([InputA])/$('' + [InputA] + 2)/$([InputA] = 100)/$([InputA] = '1e2')", "1e2/1e22/false/true")]
    public void ExplicitStringCoercesOnlyInNumericOperations(string template, string expected)
    {
        var graph = new GraphData([
            new("build-string", 0, 0, new() { ["value"] = template, ["input-a-type"] = "String", ["input-a"] = "1e2" })], []);
        var path = Path.Combine(Folder, "numeric-text.ndir");
        ProjectFile.Save(path, graph, new(), Folder);
        var saved = ProjectFile.Load(path);
        foreach (var result in new[] { WorkflowRunner.Preview(saved.Graph, Folder, saved.Folder)[0], WorkflowRunner.Run(saved.Graph, Folder, saved.Folder)[0] })
        {
            Assert.Null(result.Error);
            Assert.Equal(expected, result.Scalar);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SavedSplitRoutesLongTextWithoutChangingInputFiles(bool compare)
    {
        var files = _folder.CreateSubdirectory("files").FullName;
        var match = Path.Combine(files, "matched.txt");
        var other = Path.Combine(files, "unmatched.txt");
        var sample = new string('x', 70000) + "needle";
        File.WriteAllText(match, sample);
        File.WriteAllText(other, "alpha");
        var originals = new[] { match, other }.ToDictionary(p => p, File.ReadAllBytes);
        var nodes = new SavedNode[] {
            new("goto", 0, 0, new() { ["value"] = "files" }),
            new("read-text", 0, 0, new()),
            compare ? new("compare", 0, 0, new() { ["type"] = "String", ["right"] = "ww", ["condition"] = "InputA > InputB" }) :
                new("set-attribute", 0, 0, new() { ["attribute"] = "Tag", ["type"] = "String" }),
            new("split", 0, 0, new() { ["value"] = compare ? "" : "[Tag] like '%needle%'" })
        };
        var links = compare ? new SavedLink[] { new(0, 1, "files", "files"), new(1, 2, "text", "value"),
            new(0, 3, "files", "files"), new(2, 3, "value", "condition") } :
            [new(0, 1, "files", "files"), new(0, 2, "files", "files"), new(1, 2, "text", "value"), new(2, 3, "files", "files")];
        foreach (var node in nodes)
            foreach (var field in GraphPorts.Describe(node).Parameters.Where(p => !p.Optional))
                node.Parameters.TryAdd(field.Id, field.DefaultValue);
        var path = Path.Combine(Folder, "long-text.ndir");
        ProjectFile.Save(path, new(nodes, links), new(), Folder);
        var saved = ProjectFile.Load(path);
        Check(WorkflowRunner.Preview(saved.Graph, Folder, saved.Folder)[3]);
        Check(WorkflowRunner.Run(saved.Graph, Folder, saved.Folder)[3]);

        void Check(NodeResult result)
        {
            Assert.Null(result.Error);
            Assert.Null(result.Warning);
            Assert.Equal(match, Assert.Single(result.Files));
            Assert.Equal(other, Assert.Single(result.Ports["unmatched"].Files));
            Assert.Equal(originals.Keys.Order(), Directory.GetFiles(files).Order());
            foreach (var (file, bytes) in originals) Assert.Equal(bytes, File.ReadAllBytes(file));
        }
    }

    [Theory]
    [InlineData("$(if(true, [InputA], '') like '%needle%')", "true", null)]
    [InlineData("$(if(true, [InputA], ''))", null, "65536 characters")]
    [InlineData("$(([InputA] + '') = '')", null, "65536 characters")]
    [InlineData("$(EscapeLike([InputA]) = '')", null, "65536 characters")]
    [InlineData("$([InputA] like '0123456789012345678901234567890123456789012345678901234567890123')", null, "matching work limit")]
    public void LongOperandsKeepOutputAndMatchingBudgets(string template, string? value, string? error)
    {
        var graph = new GraphData([new("build-string", 0, 0, new() {
            ["value"] = template, ["input-a-type"] = "String", ["input-a"] = new string('x', 70000) + "needle" })], []);
        foreach (var result in new[] { WorkflowRunner.Preview(graph, Folder, Folder)[0], WorkflowRunner.Run(graph, Folder, Folder)[0] })
        {
            Assert.Equal(value, result.Scalar);
            if (error is null) Assert.Null(result.Error);
            else Assert.Contains(error, result.Error);
        }
    }

    [Fact]
    public void BuildStringKeepsStringSpellingAndUsesExplicitTypesForEquality()
    {
        var graph = new GraphData([
            new("variable", 0, 0, new() { ["value"] = "0007" }),
            new("build-string", 0, 0, new() {
                ["value"] = "$([InputA] + ':' + [InputB])/$([InputA] = '0007')/$([InputA] = 7)/$([InputC] + 2)/$([InputB] = true)/$([InputC] = 7)/$([InputD] = true)",
                ["input-a-type"] = "String", ["input-a"] = "", ["input-b-type"] = "String", ["input-b"] = "TRUE",
                ["input-c-type"] = "Number", ["input-c"] = "0007", ["input-d-type"] = "Boolean", ["input-d"] = "true" })],
            [new(0, 1, "value", "input-a")]);
        foreach (var result in new[] { WorkflowRunner.Preview(graph, Folder, Folder)[1], WorkflowRunner.Run(graph, Folder, Folder)[1] })
            Assert.Equal("0007:TRUE/true/false/9/false/true/true", result.Scalar);
    }

    [Theory]
    [InlineData("field", "copy-00-first-first.txt", "copy-01-second-second.txt")]
    [InlineData("promoted", "copy-00-first-first.txt", "copy-01-second-second.txt")]
    [InlineData("wired-toggle", "copy-00-first-first-true.txt", "copy-01-second-second-true.txt")]
    [InlineData("wired-default", "copy-{##}-first-first.txt", "copy-{##}-second-second.txt")]
    [InlineData("cli-override", "copy-{##}-first-first.txt", "copy-{##}-second-second.txt")]
    public void SavedRenameReplacementKeepsTemplatesOnlyForAuthoredValues(string source, string first, string second)
    {
        var replacement = "copy-{##}-$1-${Word}";
        if (source == "wired-toggle") replacement += "-$({RegexPattern} == '^(?<Word>.+)$')";
        var files = _folder.CreateSubdirectory("files");
        foreach (var name in new[] { "first.txt", "second.txt" }) File.WriteAllText(Path.Combine(files.FullName, name), name);
        var select = new SavedNode("input", 0, 0, new() { ["set-default"] = "true", ["default-value"] = "files" },
            Port: new("files", "Files", PortType.Files));
        var rename = new SavedNode("rename", 0, 0, new() { ["value"] = "^(?<Word>.+)$", ["replacement"] = replacement });
        var input = new SavedNode("input", 0, 0, new() { ["set-default"] = "true", ["default-value"] = replacement },
            Port: new("replacement", "Replacement", PortType.String));
        var nodes = new List<SavedNode> { select, rename };
        var links = new List<SavedLink> { new(0, 1, "port", "files") };
        if (source != "field")
        {
            nodes.Add(input);
            links.Add(new(2, 1, "port", "replacement"));
        }
        if (source == "wired-default")
        {
            nodes.Add(new("variable", 0, 0, new() { ["value"] = "copy-{{##}}-$1-${{Word}}" }));
            links.Add(new(3, 2, "value", "default-value"));
        }
        if (source == "wired-toggle")
        {
            nodes.Add(new("variable", 0, 0, new() { ["value"] = "true" }, VariableType: PortType.Boolean));
            links.Add(new(3, 2, "value", "set-default"));
        }
        var graph = new GraphData(nodes.ToArray(), links.ToArray());
        var path = Path.Combine(Folder, "rename.ndir");
        ProjectFile.Save(path, graph, new(), Folder);
        var loaded = ProjectFile.Load(path);
        if (source == "cli-override")
            loaded.Graph.Nodes[2] = loaded.Graph.Nodes[2] with { CliInput = new([], Scalar: replacement) };
        var preview = WorkflowRunner.Preview(loaded.Graph, Folder, loaded.Folder)[1];
        Assert.Null(preview.Error);
        Assert.Equal(new[] { first, second }, preview.Files.Select(Path.GetFileName));
        Assert.Equal(new[] { "first.txt", "second.txt" }, files.GetFiles().Select(file => file.Name).Order());
        var run = WorkflowRunner.Run(loaded.Graph, Folder, loaded.Folder)[1];
        Assert.Null(run.Error);
        Assert.Equal(preview.Files, run.Files);
        Assert.Equal(new[] { "first.txt", "second.txt" }, run.Files.Select(File.ReadAllText));
    }

    [Theory]
    [InlineData("1 / (1 - [Row Index])", new[] { "a.txt", "c.txt" }, "b.txt", false, false)]
    [InlineData("1 / [Row Index]", new[] { "b.txt", "c.txt" }, "a.txt", false, false)]
    [InlineData("1 / [Row Index]", new[] { "b.txt", "c.txt" }, "a.txt", true, false)]
    [InlineData("1 / [Row Index]", new[] { "b.txt", "c.txt" }, "a.txt", true, true)]
    public void RenameKeepsSuccessfulRowsWhenAnExpressionFails(string expression, string[] successful, string failed, bool promoted, bool conditional)
    {
        var directory = _folder.CreateSubdirectory("files").FullName;
        foreach (var name in new[] { "a.txt", "b.txt", "c.txt" }) File.WriteAllText(Path.Combine(directory, name), name);
        var rename = new SavedNode("rename", 0, 0, new() { ["value"] = "^.+$", ["replacement"] = "$0-$([Row Index] + 10)-$(" + expression + ")" });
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
    [InlineData("1 / (1 - [Row Index])", new[] { "a.txt", "c.txt" }, "b.txt", false)]
    [InlineData("1 / [Row Index]", new[] { "b.txt", "c.txt" }, "a.txt", false)]
    [InlineData("1 / [Row Index]", new[] { "b.txt", "c.txt" }, "a.txt", true)]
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
            new("subnet", 0, 0, new() { ["text"] = "unused-$(1 / [Row Index]).exe" }, Name: "Application text", Network: new([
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
    [InlineData("field", "chosen-00-$(2+3)", "chosen-01-$(2+3)")]
    [InlineData("promoted", "chosen-00-$(2+3)", "chosen-01-$(2+3)")]
    [InlineData("wired-default", "chosen-{##}-$(2+3)", "chosen-{##}-$(2+3)")]
    [InlineData("wired-input-default", "chosen-{##}-$(2+3)", "chosen-{##}-$(2+3)")]
    [InlineData("cli-override", "chosen-{##}-$(2+3)", "chosen-{##}-$(2+3)")]
    [InlineData("promoted-save-as", "chosen-00-$(2+3)", "chosen-01-$(2+3)")]
    [InlineData("shared", "chosen-00-$(2+3)", "chosen-01-$(2+3)")]
    [InlineData("shared-save-as", "chosen-00-$(2+3)", "chosen-01-$(2+3)")]
    public void SavedCopyDestinationUsesPathTemplatesOnlyForAuthoredValues(string source, string first, string second)
    {
        const string destination = "./chosen-{##}-$(2+3)";
        var project = _folder.CreateSubdirectory(source == "shared-save-as" ? "project" : "project-{#}");
        var files = project.CreateSubdirectory("files");
        File.WriteAllText(Path.Combine(files.FullName, "a.txt"), "first");
        File.WriteAllText(Path.Combine(files.FullName, "b.txt"), "second");
        var shared = source is "shared" or "shared-save-as";
        var opaqueFolder = Path.GetFileName(destination);
        var opaqueFile = shared ? Path.Combine(project.CreateSubdirectory(opaqueFolder).FullName, "opaque.txt") : null;
        if (opaqueFile is not null) File.WriteAllText(opaqueFile, "opaque");
        string[] originalFolders = shared ? ["files", opaqueFolder] : ["files"];
        var graph = new GraphData([
            new("goto", 0, 0, new() { ["value"] = "files" }),
            new("sort", 0, 0, new() { ["value"] = "System.FileName", ["descending"] = "false" }),
            new("copy", 0, 0, new() { ["value"] = source == "field" ? destination : "dormant" }),
            .. (source != "field" ? new SavedNode[] { new("input", 0, 0,
                new() { ["set-default"] = "true", ["default-value"] = destination }, Port: new("destination", "Destination", PortType.String)) } : []),
            .. (source == "wired-default" ? new SavedNode[] { new("build-string", 0, 0,
                new() { ["value"] = "chosen-{{##}}-$$(2+3)" }) } : []),
            .. (source == "wired-input-default" ? new SavedNode[] { new("input", 0, 0,
                new() { ["set-default"] = "true", ["default-value"] = destination }, Port: new("fallback", "Fallback", PortType.String)) } : []),
            .. (shared ? new SavedNode[] { new("goto", 0, 0, new() { ["value"] = "dormant" }) } : [])],
            [new(0, 1, "files", "files"), new(1, 2, "files", "files"),
                .. (source != "field" ? new SavedLink[] { new(3, 2, "port", "value") } : []),
                .. (source == "wired-default" ? new SavedLink[] { new(4, 3, "value", "default-value") } : []),
                .. (source == "wired-input-default" ? new SavedLink[] { new(4, 3, "port", "default-value") } : []),
                .. (shared ? new SavedLink[] { new(3, 4, "port", "value") } : [])]);
        var path = Path.Combine(project.FullName, "copy.ndir");
        ProjectFile.Save(path, graph, new(), project.FullName);
        var loaded = ProjectFile.Load(path);
        var siblings = new[] { project.Name };
        if (source is "promoted-save-as" or "shared-save-as")
        {
            var moved = _folder.CreateSubdirectory("save-as-{##}");
            var movedPath = Path.Combine(moved.FullName, "copy.ndir");
            ProjectFile.Save(movedPath, loaded.Graph, loaded.Options, loaded.Folder);
            loaded = ProjectFile.Load(movedPath);
            siblings = [project.Name, moved.Name];
        }
        if (source == "cli-override")
            loaded.Graph.Nodes[3] = loaded.Graph.Nodes[3] with { CliInput = new([], Scalar: destination) };
        var expected = new[] { Path.Combine(project.FullName, first, "a.txt"), Path.Combine(project.FullName, second, "b.txt") };
        var previewResults = WorkflowRunner.Preview(loaded.Graph, Folder, loaded.Folder);
        var preview = previewResults[2];
        Assert.Null(preview.Error);
        Assert.Equal(originalFolders.Order(), project.GetDirectories().Select(dir => dir.Name).Order());
        var runResults = WorkflowRunner.Run(loaded.Graph, Folder, loaded.Folder);
        var run = runResults[2];
        Assert.Null(run.Error);
        Assert.Equal(siblings.Order(), _folder.GetDirectories().Select(dir => dir.Name).Order());
        Assert.Equal(expected, preview.Files);
        Assert.Equal(expected, run.Files);
        Assert.Equal(2, run.Effect!.Succeeded);
        Assert.Empty(run.Effect.Diagnostics);
        Assert.Equal(new[] { "first", "second" }, run.Files.Select(File.ReadAllText));
        Assert.Equal(originalFolders.Concat([first, second]).Distinct().Order(), project.GetDirectories().Select(dir => dir.Name).Order());
        if (opaqueFile is not null)
        {
            Assert.Equal(opaqueFile, Assert.Single(previewResults[4].Files));
            Assert.Equal(opaqueFile, Assert.Single(runResults[4].Files));
        }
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
            new("build-string", 0, 0, new() { ["value"] = "$( {InputA} + 3 ) / $([InputB] + '!') / $({InputC} == true)",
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
            new("build-string", 0, 0, new() { ["value"] = "$([InputA] + [InputB])-{##}",
                ["input-a-type"] = "String", ["input-a"] = "", ["input-b-type"] = "String", ["input-b"] = "" })],
            [new(0, 1, "files", "files"), new(1, 2, "files", "files"), new(0, 3, "files", "files"),
             new(3, 4, "files", "files"), new(4, 5, "files", "files"), new(2, 6, "text", "input-a"), new(5, 6, "text", "input-b")]);
        foreach (var result in new[] { WorkflowRunner.Preview(graph, Folder, Folder)[6], WorkflowRunner.Run(graph, Folder, Folder)[6] })
        {
            Assert.Null(result.Error);
            var rows = Assert.IsType<ValueSeries>(result.Series).Rows;
            Assert.Equal(new[] { "c.txt", "b.txt", "a.txt" }, rows.Select(row => Path.GetFileName(row.SourcePath)));
            Assert.Equal(new object?[] { null, "22-01", "11-02" }, rows.Select(row => row.Value));
        }
    }

    [Fact]
    public void StringExpressionNestingIsBounded()
    {
        var template = "$(" + new string('(', 40) + "1" + new string(')', 41);
        var graph = new GraphData([new("variable", 0, 0, new() { ["value"] = template })], []);
        Assert.Contains("nesting exceeds", WorkflowRunner.Preview(graph, Folder, Folder)[0].Error);
    }

    [Theory]
    [InlineData("$(1 .. 2)", "Invalid NCalc expression")]
    [InlineData("$({##} + 1)", "Unknown parameter reference")]
    [InlineData("$(UnknownFunction())", "UnknownFunction")]
    [InlineData("$((1, 2))", "scalar value")]
    public void StringExpressionReportsInvalidOrUnsupportedForms(string template, string error)
    {
        var graph = new GraphData([new("variable", 0, 0, new() { ["value"] = template })], []);
        foreach (var result in new[] { WorkflowRunner.Preview(graph, Folder, Folder)[0], WorkflowRunner.Run(graph, Folder, Folder)[0] })
        {
            Assert.Null(result.Scalar);
            Assert.Contains(error, result.Error);
        }
    }

    [Fact]
    public void StringExpressionBoundsAuthoredSourceAndIntermediateResults()
    {
        var graph = new GraphData([new("variable", 0, 0, new() { ["value"] = "$('" + new string('x', 4096) + "')" })], []);
        Assert.Contains("4096 characters", WorkflowRunner.Preview(graph, Folder, Folder)[0].Error);

        graph = new([new("build-string", 0, 0, new() { ["value"] = "$(EscapeLike([InputA]) = 'unused')",
            ["input-a-type"] = "String", ["input-a"] = new string('%', 40000) })], []);
        Assert.Contains("65536 characters", WorkflowRunner.Preview(graph, Folder, Folder)[0].Error);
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
    public void RenameTreatsALeadingDotAsPartOfTheStemWithoutAnotherDot()
    {
        var names = new[] { ".env", "draft.v2.txt", "keep.txt" };
        var files = names.Select(name => Path.Combine(Folder, name)).ToArray();
        for (var i = 0; i < files.Length; i++)
            File.WriteAllText(files[i], names[i]);
        var expected = new[] { "old-.env", "old-draft.v2.txt", "keep.txt" }
            .Select(name => Path.Combine(Folder, name)).ToArray();
        const string pattern = @"^(\.env|draft\.v2)$";

        var preview = FileRename.Plan(files, pattern, "old-$0", new PathReservations(), default);
        Assert.Empty(preview.Notices);
        Assert.Equal(expected, preview.Files);
        Assert.Equal(expected[..2], preview.ChangedPaths.Order(StringComparer.Ordinal));
        Assert.Equal(files, Directory.GetFiles(Folder).Order(StringComparer.Ordinal));

        var run = FileRename.Execute(files, pattern, "old-$0", default);
        Assert.Empty(run.Notices);
        Assert.Equal(expected, run.Files);
        Assert.Equal(expected[..2], run.ChangedPaths.Order(StringComparer.Ordinal));
        Assert.Equal(expected.Order(StringComparer.Ordinal), Directory.GetFiles(Folder).Order(StringComparer.Ordinal));
        Assert.Equal(names, expected.Select(File.ReadAllText));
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
