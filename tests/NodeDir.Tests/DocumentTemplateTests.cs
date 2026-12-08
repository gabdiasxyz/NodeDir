using NodeDir.Core;

namespace NodeDir.Tests;

public sealed class DocumentTemplateTests
{
    [Fact]
    public void CombinePdfForwardsOnlyPdfInputsInSelectionOrderAndReturnsOnlyTheNewPdf()
    {
        var folder = Directory.CreateTempSubdirectory("ndir-doc-");
        try
        {
            var input = folder.CreateSubdirectory("input");
            var first = Path.Combine(input.FullName, "z first.pdf");
            var second = Path.Combine(input.FullName, "a second.PDF");
            foreach (var file in new[] { first, second, Path.Combine(input.FullName, "ignored.txt") })
                File.WriteAllText(file, "source");
            var destination = Path.Combine(folder.FullName, "combined result.pdf");
            var (graph, app) = BuildGraph(folder, "combine-pdf", destination);
            var launches = 0;
            var permission = new RunToolAuthorization([app], (start, _) =>
            {
                launches++;
                Assert.False(start.UseShellExecute);
                Assert.Equal(["--empty", "--pages", first, second, "--", destination], start.ArgumentList);
                File.WriteAllText(destination, "new result");
                return 0;
            });

            Assert.Empty(WorkflowRunner.Preview(graph, folder.FullName, folder.FullName)[2].Ports["result"].Files);
            Assert.False(File.Exists(destination));
            Assert.Equal([destination], WorkflowRunner.Run(graph, folder.FullName, folder.FullName, runTool: permission)[2].Ports["result"].Files);
            Assert.Empty(WorkflowRunner.Run(graph, folder.FullName, folder.FullName, runTool: permission)[2].Ports["result"].Files);
            Assert.Equal(1, launches);
            Assert.Equal("new result", File.ReadAllText(destination));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void DocsToPdfTracksThePdfDerivedFromEachSupportedInputName()
    {
        if (!OperatingSystem.IsWindows()) return;
        var folder = Directory.CreateTempSubdirectory("ndir-doc-");
        try
        {
            var input = folder.CreateSubdirectory("input");
            var destination = folder.CreateSubdirectory("output folder").FullName;
            var first = Path.Combine(input.FullName, "z old version.Doc");
            var second = Path.Combine(input.FullName, "a new version.DOCX");
            foreach (var file in new[] { first, second, Path.Combine(input.FullName, "m ignore.odt") })
                File.WriteAllText(file, "source");
            var expected = new[] { Path.Combine(destination, "z old version.pdf"), Path.Combine(destination, "a new version.pdf") };
            File.WriteAllText(expected[0], "preserve existing output");
            var (graph, app) = BuildGraph(folder, "docs-to-pdf", destination);
            var launches = 0;
            var permission = new RunToolAuthorization([app], (start, _) =>
            {
                launches++;
                Assert.Equal(["--headless", "--norestore", "--convert-to", "pdf:writer_pdf_Export", "--outdir", destination, second],
                    start.ArgumentList);
                File.WriteAllText(expected[1], "new output");
                return 0;
            });

            var result = WorkflowRunner.Run(graph, folder.FullName, folder.FullName, runTool: permission)[2];
            Assert.Null(result.Error);
            Assert.Equal([expected[1]], result.Ports["result"].Files);
            Assert.Equal(1, launches);
            Assert.Equal("preserve existing output", File.ReadAllText(expected[0]));
        }
        finally { folder.Delete(recursive: true); }
    }

    [SofficeFact]
    public void SavedDocsToPdfProtectsTheExactUnicodeDestination()
    {
        var soffice = RunToolNode.ResolveExecutable("soffice.exe");
        var folder = Directory.CreateTempSubdirectory("ndir-doc-unicode-");
        try
        {
            var input = folder.CreateSubdirectory("input");
            var destination = folder.CreateSubdirectory("output folder").FullName;
            var protectedSource = Path.Combine(input.FullName, "A—B.doc");
            var freshSource = Path.Combine(input.FullName, "C—D.doc");
            // Word-compatible RTF content; LibreOffice detects the format when opening .doc.
            foreach (var file in new[] { protectedSource, freshSource })
                File.WriteAllText(file, @"{\rtf1\ansi Unicode filename regression}");
            var existing = Path.Combine(destination, "A—B.pdf");
            var preserved = "preserve existing output"u8.ToArray();
            File.WriteAllBytes(existing, preserved);
            var expected = Path.Combine(destination, "C—D.pdf");
            var template = SubnetTemplate.Instantiate("template:docs-to-pdf");
            template.Parameters["destination"] = "output folder";
            var graph = new GraphData([
                new("goto", 0, 0, new() { ["value"] = "input" }), template], [new(0, 1, "files", "source")]);
            var projectPath = Path.Combine(folder.FullName, "documents.ndir");
            ProjectFile.Save(projectPath, graph, new(), folder.FullName);
            var project = ProjectFile.Load(projectPath);

            var started = new List<string>();
            var messages = new List<string>();
            var permission = new RunToolAuthorization([soffice], (text, _, _) => { lock (messages) messages.Add(text); },
                start =>
                {
                    started.Add(start.ArgumentList[^1]);
                    // Isolate LibreOffice from the user's profile or an already running instance.
                    start.ArgumentList.Insert(0, "-env:UserInstallation=" + new Uri(Path.Combine(folder.FullName, "profile")).AbsoluteUri);
                    return System.Diagnostics.Process.Start(start);
                });
            var result = WorkflowRunner.Run(project.Graph, project.Folder, project.Folder, runTool: permission)[1];
            Assert.Equal(preserved, File.ReadAllBytes(existing));
            Assert.Equal([freshSource], started);
            Assert.Null(result.Error);
            Assert.True(result.Ports["result"].Files.SequenceEqual([expected]), string.Join(Environment.NewLine, messages));
            Assert.Equal(new[] { existing, expected }.Order(), Directory.GetFiles(destination).Order());
            Assert.StartsWith("%PDF-", System.Text.Encoding.ASCII.GetString(File.ReadAllBytes(expected)), StringComparison.Ordinal);
        }
        finally { folder.Delete(recursive: true); }
    }

    public sealed class SofficeFactAttribute : FactAttribute
    {
        public SofficeFactAttribute()
        {
            if (!OperatingSystem.IsWindows())
            {
                Skip = "NodeDir Run Tool requires Windows.";
                return;
            }
            try { _ = RunToolNode.ResolveExecutable("soffice.exe"); }
            catch (IOException) { Skip = "Put a trusted soffice.exe on PATH to exercise the LibreOffice template."; }
        }
    }

    [Fact]
    public void UnrarResolvesTheExtractionFolderRelativeToTheSavedProject()
    {
        var folder = Directory.CreateTempSubdirectory("ndir-unrar-");
        try
        {
            var input = folder.CreateSubdirectory("input");
            var archive = Path.Combine(input.FullName, "sample.rar");
            File.WriteAllText(archive, "source");
            var destination = Path.Combine(folder.FullName, "new folder");
            var output = Path.Combine(destination, "result.txt");
            var (graph, app) = BuildGraph(folder, "unrar", "new folder");
            var projectPath = Path.Combine(folder.FullName, "extract.ndir");
            ProjectFile.Save(projectPath, graph, new(), folder.FullName);
            var project = ProjectFile.Load(projectPath);
            var permission = new RunToolAuthorization([app], (start, _) =>
            {
                Assert.Contains("-op" + destination, start.ArgumentList);
                Assert.Contains(archive, start.ArgumentList);
                Directory.CreateDirectory(destination);
                File.WriteAllText(output, "extracted");
                return 0;
            });
            var result = WorkflowRunner.Run(project.Graph, project.Folder, project.Folder, runTool: permission)[2];
            Assert.Equal([output], result.Ports["result"].Files);
        }
        finally { folder.Delete(recursive: true); }
    }

    private static (GraphData Graph, string App) BuildGraph(DirectoryInfo folder, string id, string destination)
    {
        var app = Path.Combine(folder.FullName, "Fixture Tool.exe");
        File.WriteAllText(app, "The test supplies a Run Tool launch callback.");
        var template = SubnetTemplate.Instantiate("template:" + id);
        template.Parameters["destination"] = destination;
        var tool = Assert.Single(template.Network!.Nodes, node => node.Kind == "run-tool");
        var expression = tool.Parameters["expression"];
        tool.Parameters["expression"] = $"\"{app}\"" + expression[expression.IndexOf(' ')..];
        return (new GraphData([
            new("goto", 0, 0, new() { ["value"] = "input" }),
            new("sort", 0, 0, new() { ["value"] = "System.FileName", ["descending"] = "true" }), template],
            [new(0, 1, "files", "files"), new(1, 2, "files", "source")]), app);
    }

    [Theory]
    [InlineData("rar", "rar.exe", "file", true)]
    [InlineData("unrar", "rar.exe", "folder", false)]
    [InlineData("image-to-pdf", "img2pdf.exe", "file", true)]
    [InlineData("docs-to-pdf", "soffice.exe", "file", false)]
    [InlineData("extract-pdf-page", "qpdf.exe", "file", false)]
    [InlineData("combine-pdf", "qpdf.exe", "file", true)]
    [InlineData("extract-pdf-text", "pdftotext.exe", "file", false)]
    [InlineData("ocr-pdf", "ocrmypdf.exe", "file", false)]
    [InlineData("rotate-pdf", "qpdf.exe", "file", false)]
    [InlineData("compress-pdf", "qpdf.exe", "file", false)]
    public void TemplateTracksOnlyTheDestinationOfItsDirectTool(string id, string executable, string kind, bool batch)
    {
        var template = SubnetTemplate.Instantiate("template:" + id);
        Assert.Equal(id, template.TemplateId);
        var network = Assert.IsType<GraphData>(template.Network);
        var (tool, index) = Assert.Single(network.Nodes.Select((node, index) => (node, index)), item => item.node.Kind == "run-tool");
        Assert.StartsWith(executable + " ", tool.Parameters["expression"], StringComparison.Ordinal);
        Assert.NotEqual("true", tool.Parameters.GetValueOrDefault("use-shell"));
        Assert.Equal(batch, tool.Parameters.GetValueOrDefault("batch") == "true");
        Assert.Equal(kind, tool.Parameters["output-kind"]);
        var tracked = Assert.Single(network.Links, link => link.To == index && link.Target == "output-path");
        if (id != "docs-to-pdf")
        {
            var operand = Assert.Single(network.Links, link => link.To == index && link.Target == "input-a");
            Assert.Equal((tracked.From, tracked.Source), (operand.From, operand.Source));
            Assert.Contains("{InputA}", tool.Parameters["expression"], StringComparison.Ordinal);
        }
        var produced = Assert.Single(network.Links, link => link.From == index && link.Source == "files");
        Assert.Equal("output", network.Nodes[produced.To].Kind);
    }
}
