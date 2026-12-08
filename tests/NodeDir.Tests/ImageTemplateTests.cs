using System.Diagnostics;
using System.Globalization;
using NodeDir.Core;

namespace NodeDir.Tests;

public sealed class ImageTemplateTests
{
    [Fact]
    public void ChangeColorspaceOffersOnlySupportedTiffColorspaces()
    {
        var template = SubnetTemplate.Instantiate("template:change-colorspace-image");
        var input = Assert.Single(template.Network!.Nodes, node => node.Port?.Id == "colorspace");
        Assert.Equal(new[] { "sRGB", "Gray", "CMYK" }, input.Port!.Parameter!.Choices);
    }

    [MagickTheory]
    [InlineData("RGB")]
    public void ChangeColorspaceDoesNotLaunchForUnsupportedWiredColorspace(string colorspace)
    {
        var magick = RunToolNode.ResolveExecutable("magick.exe");
        var folder = Directory.CreateTempSubdirectory("ndir-invalid-colorspace-");
        try
        {
            var input = folder.CreateSubdirectory("input").FullName;
            var output = folder.CreateSubdirectory("output").FullName;
            var source = Path.Combine(input, "color.png");
            Magick(magick, "-size", "1x1", "xc:#4080c0", source);
            var template = SubnetTemplate.Instantiate("template:change-colorspace-image");
            template.Parameters["output-folder"] = "output";
            var graph = new GraphData([
                new("goto", 0, 0, new() { ["value"] = "input" }),
                new("variable", 0, 0, new() { ["value"] = colorspace }), template],
                [new(0, 2, "files", "files"), new(1, 2, "value", "colorspace")]);
            var path = Path.Combine(folder.FullName, "colorspace.ndir");
            ProjectFile.Save(path, graph, new(), folder.FullName);
            var project = ProjectFile.Load(path);
            var launches = 0;
            var permission = new RunToolAuthorization([magick], (_, _) => { launches++; return 1; });

            var result = WorkflowRunner.Run(project.Graph, project.Folder, project.Folder, runTool: permission)[2];
            Assert.Equal(0, launches);
            Assert.Empty(result.Ports["files"].Files);
            Assert.Empty(Directory.GetFiles(output));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("compress-image", "-quality")]
    [InlineData("resize-image", "-resize")]
    [InlineData("crop-image", "-chop")]
    [InlineData("convert-image", null)]
    [InlineData("rotate-image", "-rotate")]
    [InlineData("flip-image", null)]
    [InlineData("change-colorspace-image", "-colorspace")]
    [InlineData("strip-image-metadata", "-strip")]
    public void TemplateUsesOneManualDirectToolAndExportsItsDerivative(string id, string? operation)
    {
        var template = SubnetTemplate.Instantiate("template:" + id);
        Assert.Equal(id, template.TemplateId);
        var network = Assert.IsType<GraphData>(template.Network);
        var tool = Assert.Single(network.Nodes, node => node.Kind == "run-tool");
        var toolIndex = Array.IndexOf(network.Nodes, tool);
        Assert.Equal("false", tool.Parameters["use-shell"]);
        Assert.Equal("file", tool.Parameters["output-kind"]);
        Assert.NotEqual("true", tool.Parameters.GetValueOrDefault("run-as-batch"));
        var command = RunToolNode.ReadCommand(tool.Parameters["expression"]);
        Assert.Equal("magick.exe", command.Executable);
        Assert.Equal("FilesIn", Assert.Single(command.Arguments[0]).Text);
        if (operation is not null)
            Assert.Contains(command.Arguments, argument => argument.Length == 1 && argument[0].Text == operation);
        Assert.Equal("A", Assert.Single(command.Arguments[^1]).Text);
        var path = Assert.Single(network.Links, link => link.To == toolIndex && link.Target == "output-path");
        var argument = Assert.Single(network.Links, link => link.To == toolIndex && link.Target == "input-a");
        Assert.Equal((path.From, path.Source), (argument.From, argument.Source));
        Assert.Contains(network.Links, link => link.From == toolIndex && link.Source == "files" &&
            network.Nodes[link.To].Port is { Id: "files", Type: PortType.Files } && network.Nodes[link.To].Kind == "output");
        Assert.DoesNotContain(network.Nodes, node => node.Kind is "rename" or "remove" or "copy");
    }

    [MagickTheory]
    [InlineData("compress-image", "JPEG:8x6", "quality=38")]
    [InlineData("resize-image", "PNG:4x3", "width=4", "height=4")]
    [InlineData("resize-image", "PNG:4x4", "width=4", "height=4", "preserve-aspect=false")]
    [InlineData("crop-image", "PNG:5x3", "left=2", "top=1", "right=1", "bottom=2")]
    [InlineData("convert-image", "WEBP:8x6", "extension=.webp")]
    [InlineData("rotate-image", "PNG:6x8", "degrees=90")]
    [InlineData("flip-image", "PNG:8x6")]
    [InlineData("flip-image", "PNG:8x6", "direction=Horizontal")]
    [InlineData("change-colorspace-image", "TIFF:8x6", "colorspace=Gray")]
    [InlineData("change-colorspace-image", "TIFF:8x6", "colorspace=sRGB")]
    [InlineData("change-colorspace-image", "TIFF:8x6", "colorspace=CMYK")]
    [InlineData("strip-image-metadata", "PNG:8x6")]
    public void ManualRunWritesDistinctImagesWithoutChangingSources(string id, string expected, params string[] settings)
    {
        var magick = RunToolNode.ResolveExecutable("magick.exe");
        var folder = Directory.CreateTempSubdirectory("ndir images ");
        try
        {
            var input = folder.CreateSubdirectory("input").FullName;
            var output = folder.CreateSubdirectory("output %d café").FullName;
            var extension = id == "compress-image" ? ".jpg" : ".png";
            var filenames = new[] { "a café “image”" + extension, "b—image" + extension };
            var originals = filenames.Select(name => Path.Combine(input, name)).ToArray();
            foreach (var path in originals)
                Magick(magick, "-size", "8x6", "xc:blue", "-fill", "red", "-draw", "rectangle 0,0 1,5",
                    "-fill", "lime", "-draw", "rectangle 2,1 6,1", "-fill", "yellow", "-draw", "point 0,0",
                    "-fill", "#4080c0", "-draw", "point 7,1",
                    "-set", "comment", "private fixture comment", "-quality", "95", path);
            var sourceBytes = originals.Select(File.ReadAllBytes).ToArray();
            var template = SubnetTemplate.Instantiate("template:" + id);
            template.Parameters["output-folder"] = output;
            foreach (var setting in settings)
            {
                var pair = setting.Split('=', 2);
                Assert.Contains(pair[0], template.Parameters.Keys);
                template.Parameters[pair[0]] = pair[1];
            }
            var graph = new GraphData([new("goto", 0, 0, new() { ["value"] = input }), template], [new(0, 1, "files", "files")]);
            var projectPath = Path.Combine(folder.FullName, "images.ndir");
            ProjectFile.Save(projectPath, graph, new(), folder.FullName);
            var project = ProjectFile.Load(projectPath);
            _ = WorkflowRunner.Preview(project.Graph, project.Folder, project.Folder);
            Assert.Empty(Directory.GetFiles(output));
            Assert.Throws<InvalidOperationException>(() => WorkflowRunner.Run(project.Graph, project.Folder, project.Folder));
            Assert.Empty(Directory.GetFiles(output));

            var started = new List<string[]>();
            var messages = new List<string>();
            var authorization = new RunToolAuthorization([magick], (text, _, _) => { lock (messages) messages.Add(text); },
                start => { started.Add(start.ArgumentList.ToArray()); return Process.Start(start); });
            var result = WorkflowRunner.Run(project.Graph, project.Folder, project.Folder, runTool: authorization)[1];
            Assert.Null(result.Error);
            var derivatives = result.Ports["files"].Files;
            Assert.True(derivatives.Count == originals.Length, string.Join(Environment.NewLine, messages));
            Assert.Equal(originals.Length, started.Count);
            Assert.Equal(derivatives.Order(), Directory.GetFiles(output).Order());
            var derivativeExtension = id switch
            {
                "convert-image" => ".webp",
                "change-colorspace-image" => ".tiff",
                _ => extension
            };
            for (var i = 0; i < originals.Length; i++)
            {
                Assert.Equal(originals[i], started[i][0]);
                Assert.Equal(derivatives[i], Path.GetFullPath(started[i][^1]));
                Assert.EndsWith("-" + id + "-" + Path.GetFileNameWithoutExtension(filenames[i]) + derivativeExtension,
                    Path.GetFileName(derivatives[i]), StringComparison.Ordinal);
                Assert.Equal(sourceBytes[i], File.ReadAllBytes(originals[i]));
                Assert.Equal(expected, Magick(magick, "identify", "-format", "%m:%wx%h", derivatives[i]));
            }
            var first = derivatives[0];
            switch (id)
            {
                case "compress-image": Assert.Equal("38", Magick(magick, "identify", "-format", "%Q", first)); break;
                case "crop-image": AssertRgb("0,1,0", "0,0"); break;
                case "rotate-image": AssertRgb("1,1,0", "5,0"); break;
                case "flip-image": AssertRgb("1,1,0", settings.Length == 0 ? "0,5" : "7,0"); break;
                case "change-colorspace-image":
                    var colorspace = settings.Single().Split('=')[1];
                    Assert.Equal(colorspace, Magick(magick, "identify", "-format", "%[colorspace]", first));
                    var decoded = Magick(magick, first, "-colorspace", "sRGB", "-format",
                        "%[fx:p{7,1}.r],%[fx:p{7,1}.g],%[fx:p{7,1}.b]", "info:")
                        .Split(',').Select(channel => double.Parse(channel, CultureInfo.InvariantCulture));
                    var expectedColor = colorspace == "Gray" ? new[] { 0.467, 0.467, 0.467 }
                        : new[] { 0.251, 0.502, 0.753 };
                    Assert.Collection(decoded, expectedColor.Select(channel => (Action<double>)(actual =>
                        Assert.InRange(actual, channel - 0.002, channel + 0.002))).ToArray());
                    break;
                case "strip-image-metadata":
                    Assert.Equal("private fixture comment", Magick(magick, "identify", "-format", "%c", originals[0]));
                    Assert.Empty(Magick(magick, "identify", "-format", "%c", first));
                    break;
            }

            void AssertRgb(string expectedColor, string coordinate) => Assert.Equal(expectedColor,
                Magick(magick, first, "-format", $"%[fx:p{{{coordinate}}}.r],%[fx:p{{{coordinate}}}.g],%[fx:p{{{coordinate}}}.b]", "info:"));
        }
        finally { folder.Delete(recursive: true); }
    }

    private static string Magick(string executable, params string[] arguments)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(15_000))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("ImageMagick fixture did not finish.");
        }
        Assert.True(process.ExitCode == 0, stderr.GetAwaiter().GetResult());
        return stdout.GetAwaiter().GetResult();
    }

    public sealed class MagickTheoryAttribute : TheoryAttribute
    {
        public MagickTheoryAttribute()
        {
            if (!OperatingSystem.IsWindows())
            {
                Skip = "NodeDir Run Tool requires Windows.";
                return;
            }
            try { _ = RunToolNode.ResolveExecutable("magick.exe"); }
            catch (IOException) { Skip = "Put a trusted magick.exe on PATH to exercise the ImageMagick templates."; }
        }
    }
}
