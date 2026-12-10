using System.Diagnostics;
using System.Globalization;
using NodeDir.Core;

namespace NodeDir.Tests;

public sealed class ImageTemplateTests
{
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

    [MagickTheory]
    [InlineData("strip-image-metadata", "8x6", "gif", 7, 19)]
    [InlineData("compress-image", "8x6", "gif", 7, 19)]
    [InlineData("resize-image", "4x3", "gif", 7, 19)]
    [InlineData("resize-image", "4x3", "webp", 70, 190)]
    public void SameFormatImageTemplatesPreserveAnimation(string id, string dimensions, string extension,
        int firstDelay, int secondDelay)
    {
        var magick = RunToolNode.ResolveExecutable("magick.exe");
        var folder = Directory.CreateTempSubdirectory("ndir-animation-");
        try
        {
            var input = folder.CreateSubdirectory("input").FullName;
            var output = folder.CreateSubdirectory("output %d %[name]").FullName;
            var source = Path.Combine(input, $"anim %02d.{extension}");
            var fixture = Path.Combine(folder.FullName, "fixture.gif");
            // The second frame covers only the bottom-right quarter of the logical canvas.
            Magick(magick, "-size", "8x6", "-delay", "7", "xc:red", "-delay", "19",
                "(", "+page", "-size", "4x3", "xc:blue", "-set", "page", "+4+3", ")",
                "-loop", "3", "-set", "comment", "fixture metadata", fixture);
            var unsupported = Path.Combine(input, "multiframe.jpg");
            File.Copy(fixture, unsupported);
            var unsupportedOriginal = File.ReadAllBytes(unsupported);
            if (extension == "gif")
                File.Move(fixture, source);
            else
            {
                var webpFixture = Path.ChangeExtension(fixture, ".webp");
                Magick(magick, fixture, "-coalesce", webpFixture);
                File.Move(webpFixture, source);
            }
            var original = File.ReadAllBytes(source);
            var template = SubnetTemplate.Instantiate("template:" + id);
            template.Parameters["output-folder"] = output;
            if (id == "resize-image")
            {
                template.Parameters["width"] = "4";
                template.Parameters["height"] = "4";
            }
            var graph = new GraphData([new("goto", 0, 0, new() { ["value"] = input }), template],
                [new(0, 1, "files", "files")]);
            var projectPath = Path.Combine(folder.FullName, "animation.ndir");
            ProjectFile.Save(projectPath, graph, new(), folder.FullName);
            var project = ProjectFile.Load(projectPath);
            var launches = 0;
            var authorization = new RunToolAuthorization([magick], (_, _, _) => { },
                start => { launches++; return Process.Start(start); });

            var existingFiles = Directory.GetFiles(folder.FullName, "*", SearchOption.AllDirectories);
            var derivatives = Run().Ports["files"].Files;
            var derivative = Assert.Single(derivatives,
                path => path.EndsWith($"-{id}-anim %02d.{extension}", StringComparison.Ordinal));
            Assert.Equal($"0:{firstDelay}:{dimensions}:1,0;1:{secondDelay}:{dimensions}:1,1;",
                Magick(magick, derivative, "-coalesce", "-format",
                    "%s:%T:%wx%h:%[fx:round(p{0,0}.r)],%[fx:round(p{w-1,h-1}.b)];", "info:"));
            if (extension == "gif")
                Assert.Contains("Iterations: 3", Magick(magick, "identify", "-verbose", derivative), StringComparison.Ordinal);
            if (id == "strip-image-metadata")
                Assert.Empty(Magick(magick, "identify", "-format", "%c", derivative));
            Assert.Equal([derivative], derivatives);
            Assert.Equal([derivative], Directory.GetFileSystemEntries(output));
            Assert.Equal(existingFiles.Append(derivative).Order(),
                Directory.GetFiles(folder.FullName, "*", SearchOption.AllDirectories).Order());

            byte[] sentinel = [0x31, 0x75, 0xCD];
            File.WriteAllBytes(derivative, sentinel);
            Assert.Empty(Run().Ports["files"].Files);
            Assert.Equal(3, launches);
            Assert.Equal(sentinel, File.ReadAllBytes(derivative));
            Assert.Equal([derivative], Directory.GetFileSystemEntries(output));
            Assert.Equal(original, File.ReadAllBytes(source));
            Assert.Equal(unsupportedOriginal, File.ReadAllBytes(unsupported));

            NodeResult Run() => WorkflowRunner.Run(project.Graph, project.Folder, project.Folder,
                runTool: authorization)[1];
        }
        finally { folder.Delete(recursive: true); }
    }

    [MagickTheory]
    [InlineData("compress-image")]
    [InlineData("resize-image")]
    [InlineData("strip-image-metadata")]
    public void FailedImageWriteLeavesDestinationFreeForRetry(string id)
    {
        var magick = RunToolNode.ResolveExecutable("magick.exe");
        var folder = Directory.CreateTempSubdirectory("ndir-failed-image-");
        try
        {
            var input = folder.CreateSubdirectory("input").FullName;
            var output = folder.CreateSubdirectory("output %d %[name]").FullName;
            var source = Path.Combine(input, "still %02d.png");
            var fixture = Path.Combine(folder.FullName, "fixture.png");
            Magick(magick, "-size", "8x6", "xc:red", fixture);
            File.Move(fixture, source);
            var template = SubnetTemplate.Instantiate("template:" + id);
            template.Parameters["output-folder"] = output;
            var graph = new GraphData([new("goto", 0, 0, new() { ["value"] = input }), template],
                [new(0, 1, "files", "files")]);
            var messages = new List<string>();
            var failAfterWrite = new RunToolAuthorization([magick], (text, _, _) => { lock (messages) messages.Add(text); },
                start =>
                {
                    // Turn the final operand into a real ImageMagick write, followed by a forced failure.
                    start.ArgumentList.Insert(start.ArgumentList.Count - 1, "-write");
                    start.ArgumentList.Add("-print");
                    start.ArgumentList.Add("fixture reached end of write\n");
                    start.ArgumentList.Add("-not-a-real-option");
                    start.ArgumentList.Add("null:");
                    return Process.Start(start);
                });

            Assert.Empty(Run(failAfterWrite).Ports["files"].Files);
            Assert.Contains(messages, text => text.Contains("fixture reached end of write", StringComparison.Ordinal));
            Assert.Contains(messages, text => text.Contains("-not-a-real-option", StringComparison.Ordinal));
            Assert.Empty(Directory.GetFileSystemEntries(output));

            var derivative = Assert.Single(Run(new RunToolAuthorization([magick])).Ports["files"].Files);
            Assert.EndsWith($"-{id}-still %02d.png", derivative, StringComparison.Ordinal);
            Assert.Equal([derivative], Directory.GetFileSystemEntries(output));
            Assert.Equal("PNG", Magick(magick, "identify", "-format", "%m", derivative));

            NodeResult Run(RunToolAuthorization authorization) =>
                WorkflowRunner.Run(graph, folder.FullName, folder.FullName, runTool: authorization)[1];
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

    [MagickTheory]
    [InlineData("resize-image", "PNG:4x3", "width=4", "height=4")]
    [InlineData("resize-image", "GIF:4x3", "width=4", "height=4")]
    [InlineData("compress-image", "JPEG:8x6", "quality=38")]
    [InlineData("strip-image-metadata", "PNG:8x6")]
    public void ManualRunWritesDistinctImagesWithoutChangingSources(string id, string expected, params string[] settings)
    {
        var magick = RunToolNode.ResolveExecutable("magick.exe");
        var folder = Directory.CreateTempSubdirectory("ndir images ");
        try
        {
            var input = folder.CreateSubdirectory("input").FullName;
            var output = folder.CreateSubdirectory("output %d café").FullName;
            var extension = expected.Split(':')[0] switch { "JPEG" => ".jpg", "GIF" => ".gif", _ => ".png" };
            var filenames = new[] { "a café “image”" + extension, "b—image" + extension };
            var originals = filenames.Select(name => Path.Combine(input, name)).ToArray();
            string[] page = id == "resize-image" ? ["-set", "page", "16x8+4+2"] : [];
            foreach (var path in originals)
                Magick(magick, ["-size", "8x6", "xc:blue", "-fill", "red", "-draw", "rectangle 0,0 1,5",
                    "-fill", "lime", "-draw", "rectangle 2,1 6,1", "-fill", "yellow", "-draw", "point 0,0",
                    "-fill", "#4080c0", "-draw", "point 7,1",
                    "-set", "comment", "private fixture comment", "-quality", "95", .. page, path]);
            if (extension == ".gif")
                Assert.Equal("1:8x6:16x8+4+2", Magick(magick, "identify", "-format", "%n:%wx%h:%g", originals[0]));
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
                Assert.Contains(originals[i], started[i]);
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
}
