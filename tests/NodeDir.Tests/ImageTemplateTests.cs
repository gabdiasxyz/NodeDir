using System.Diagnostics;
using System.Globalization;
using NodeDir.Core;

namespace NodeDir.Tests;

public sealed class ImageTemplateTests
{
    [MagickTheory]
    [InlineData((byte)6, "RightTop", "20x40")]
    [InlineData((byte)2, "TopRight", "40x20")]
    public void StripImageMetadataBakesExifOrientationIntoJpegPixels(byte orientation, string label, string size)
    {
        var magick = RunToolNode.ResolveExecutable("magick.exe");
        var folder = Directory.CreateTempSubdirectory("ndir-jpeg-orientation-");
        try
        {
            var input = folder.CreateSubdirectory("input").FullName;
            var output = folder.CreateSubdirectory("output").FullName;
            var source = Path.Combine(input, "oriented.jpg");
            Magick(magick, "-size", "40x20", "xc:blue", "-fill", "red", "-draw", "rectangle 0,0 19,9", source);
            var jpeg = File.ReadAllBytes(source);
            // APP1 Exif segment with a little-endian TIFF IFD containing only the orientation tag.
            byte[] exif = [0xff, 0xe1, 0, 34, (byte)'E', (byte)'x', (byte)'i', (byte)'f', 0, 0,
                (byte)'I', (byte)'I', 42, 0, 8, 0, 0, 0, 1, 0, 0x12, 1, 3, 0, 1, 0, 0, 0,
                orientation, 0, 0, 0, 0, 0, 0, 0];
            byte[] original = [.. jpeg[..2], .. exif, .. jpeg[2..]];
            File.WriteAllBytes(source, original);
            Assert.Equal($"JPEG:40x20:{label}", Describe(source));

            var template = SubnetTemplate.Instantiate("template:strip-image-metadata");
            template.Parameters["output-folder"] = "output";
            var graph = new GraphData([new("goto", 0, 0, new() { ["value"] = "input" }), template],
                [new(0, 1, "files", "files")]);
            var projectPath = Path.Combine(folder.FullName, "orientation.ndir");
            ProjectFile.Save(projectPath, graph, new(), folder.FullName);
            var project = ProjectFile.Load(projectPath);
            var run = WorkflowRunner.Run(project.Graph, project.Folder, project.Folder, runTool: new([magick]))[1];

            var derivative = Assert.Single(run.Ports["files"].Files);
            Assert.Equal($"JPEG:{size}:Undefined", Describe(derivative));
            Assert.Equal("0,1,0", Magick(magick, derivative, "-format",
                "%[fx:round(p{4,4}.r)],%[fx:round(p{w-5,4}.r)],%[fx:round(p{w-5,h-5}.r)]", "info:"));
            Assert.Equal(original, File.ReadAllBytes(source));
            Assert.Equal([derivative], Directory.GetFileSystemEntries(output));

            string Describe(string path) => Magick(magick, "identify", "-format", "%m:%wx%h:%[orientation]", path);
        }
        finally { folder.Delete(recursive: true); }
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

    [MagickTheory]
    [InlineData("strip-image-metadata", "8x6", "gif", 7, 19)]
    [InlineData("strip-image-metadata", "8x6", "webp", 70, 190)]
    [InlineData("compress-image", "8x6", "gif", 7, 19)]
    [InlineData("compress-image", "8x6", "webp", 70, 190)]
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
    [InlineData("crop-image", "gif", "gif", "7:6x4:1,0;19:6x4:1,1;", "left=1", "top=1", "right=1", "bottom=1")]
    [InlineData("flip-image", "webp", "webp", "70:8x6:1,0;190:8x6:1,1;")]
    [InlineData("rotate-image", "gif", "gif", "7:6x8:1,0;19:6x8:1,1;")]
    [InlineData("convert-image", "gif", "webp", "70:8x6:1,0;190:8x6:1,1;", "extension=.webp")]
    [InlineData("convert-image", "webp", "gif", "7:8x6:1,0;19:8x6:1,1;", "extension=.gif")]
    public void ImageTransformPreservesCompositedAnimation(string id, string sourceExtension, string outputExtension,
        string expectedFrames, params string[] settings)
    {
        var magick = RunToolNode.ResolveExecutable("magick.exe");
        var folder = Directory.CreateTempSubdirectory("ndir-transform-");
        try
        {
            var fixture = CreateAnimation(magick, folder.FullName, sourceExtension);
            var input = folder.CreateSubdirectory("input %d").FullName;
            var output = folder.CreateSubdirectory("output %d %[name]").FullName;
            var source = Path.Combine(input, $"anim %02d.{sourceExtension}");
            File.Move(fixture, source);
            var original = File.ReadAllBytes(source);
            var project = SaveImageGraph(folder.FullName, id, input, output, settings);
            var authorization = new RunToolAuthorization([magick]);

            var derivative = Assert.Single(Run().Ports["files"].Files);
            Assert.EndsWith($"-{id}-anim %02d.{outputExtension}", derivative, StringComparison.Ordinal);
            Assert.Equal([derivative], Directory.GetFileSystemEntries(output));
            var blueCorner = id switch { "flip-image" => "w-1,0", "rotate-image" => "0,h-1", _ => "w-1,h-1" };
            var redCorner = id == "rotate-image" ? "w-1,0" : "0,0";
            Assert.Equal(expectedFrames, Magick(magick, derivative, "-coalesce", "-format",
                $"%T:%wx%h:%[fx:round(p{{{redCorner}}}.r)],%[fx:round(p{{{blueCorner}}}.b)];", "info:"));
            Assert.Contains("Iterations: 3", Magick(magick, "identify", "-verbose", derivative), StringComparison.Ordinal);

            byte[] sentinel = [0x31, 0x75, 0xCD];
            File.WriteAllBytes(derivative, sentinel);
            Assert.Empty(Run().Ports["files"].Files);
            Assert.Equal(sentinel, File.ReadAllBytes(derivative));
            Assert.Equal([derivative], Directory.GetFileSystemEntries(output));
            Assert.Equal([source], Directory.GetFileSystemEntries(input));
            Assert.Equal(original, File.ReadAllBytes(source));

            NodeResult Run() => WorkflowRunner.Run(project.Graph, project.Folder, project.Folder,
                runTool: authorization)[1];
        }
        finally { folder.Delete(recursive: true); }
    }

    [MagickTheory]
    [InlineData("change-colorspace-image", "gif")]
    [InlineData("convert-image", "gif", "extension=.png")]
    [InlineData("convert-image", "gif", "extension=.tiff")]
    [InlineData("crop-image", "jpg", "left=1")]
    [InlineData("flip-image", "jpg")]
    [InlineData("rotate-image", "jpg")]
    public void ImageTransformRejectsAnimationWithoutAnAnimatedDestination(string id, string extension, params string[] settings)
    {
        var magick = RunToolNode.ResolveExecutable("magick.exe");
        var folder = Directory.CreateTempSubdirectory("ndir-refuse-animation-");
        try
        {
            var fixture = CreateAnimation(magick, folder.FullName, "gif");
            var input = folder.CreateSubdirectory("input").FullName;
            var output = folder.CreateSubdirectory("output").FullName;
            var source = Path.Combine(input, $"animated.{extension}");
            File.Move(fixture, source);
            var original = File.ReadAllBytes(source);
            var project = SaveImageGraph(folder.FullName, id, input, output, settings);
            var messages = new List<string>();
            var authorization = new RunToolAuthorization([magick], (text, _, _) => { lock (messages) messages.Add(text); });

            Assert.Empty(WorkflowRunner.Run(project.Graph, project.Folder, project.Folder,
                runTool: authorization)[1].Ports["files"].Files);
            Assert.Contains(messages, text => text.Contains("list length", StringComparison.OrdinalIgnoreCase));
            Assert.Empty(Directory.GetFileSystemEntries(output));
            Assert.Equal(original, File.ReadAllBytes(source));
        }
        finally { folder.Delete(recursive: true); }
    }

    private static string CreateAnimation(string magick, string folder, string extension)
    {
        var gif = Path.Combine(folder, "fixture.gif");
        // The second frame changes only the bottom-right quarter of the logical canvas.
        Magick(magick, "-size", "8x6", "-delay", "7", "xc:red", "-delay", "19",
            "(", "+page", "-size", "4x3", "xc:blue", "-set", "page", "+4+3", ")", "-loop", "3", gif);
        if (extension == "gif")
            return gif;
        var webp = Path.ChangeExtension(gif, ".webp");
        Magick(magick, gif, "-coalesce", webp);
        return webp;
    }

    private static (GraphData Graph, string Folder) SaveImageGraph(string folder, string id, string input, string output,
        string[] settings)
    {
        var template = SubnetTemplate.Instantiate("template:" + id);
        template.Parameters["output-folder"] = output;
        foreach (var setting in settings)
        {
            var pair = setting.Split('=', 2);
            Assert.Contains(pair[0], template.Parameters.Keys);
            template.Parameters[pair[0]] = pair[1];
        }
        var graph = new GraphData([new("goto", 0, 0, new() { ["value"] = input }), template],
            [new(0, 1, "files", "files")]);
        var projectPath = Path.Combine(folder, "transform.ndir");
        ProjectFile.Save(projectPath, graph, new(), folder);
        var project = ProjectFile.Load(projectPath);
        return (project.Graph, project.Folder);
    }

    [MagickTheory]
    [InlineData("change-colorspace-image", "png")]
    [InlineData("convert-image", "png", "extension=.webp")]
    [InlineData("crop-image", "png", "left=1")]
    [InlineData("flip-image", "png")]
    [InlineData("rotate-image", "png")]
    [InlineData("strip-image-metadata", "png")]
    [InlineData("strip-image-metadata", "gif")]
    [InlineData("compress-image", "png")]
    [InlineData("compress-image", "webp")]
    [InlineData("resize-image", "png")]
    [InlineData("resize-image", "gif")]
    public void ImageTransformRejectsAnimatedPngInsteadOfProcessingItsFallbackImage(string id, string extension,
        params string[] settings)
    {
        var magick = RunToolNode.ResolveExecutable("magick.exe");
        var folder = Directory.CreateTempSubdirectory("ndir-refuse-apng-");
        try
        {
            var input = folder.CreateSubdirectory("input").FullName;
            var output = folder.CreateSubdirectory("output").FullName;
            var source = Path.Combine(input, $"animated.{extension}");
            // Two-frame APNG (red then blue), including when named for a supported animated output format.
            var original = Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAgAAAAGCAIAAABxZ0isAAAACXBIWXMAAAAAAAAAAQCEeRdzAAAACGFjVEwAAAACAAAAA2qEwsoA" +
                "AAAaZmNUTAAAAAAAAAAIAAAABgAAAAAAAAAAAAcAZAAA0jSxnQAAABZJREFUeJxj/MvAyIANsGAVZWCgiwQAmtwBFIc0V3UAAAAa" +
                "ZmNUTAAAAAEAAAAIAAAABgAAAAAAAAAAAAcAZAAASUdbSQAAABpmZEFUAAAAAnicY2Rk+MuADbBgFWVgoIsEAJjkARTV6uVKAAAAAElFTkSuQmCC");
            File.WriteAllBytes(source, original);
            var project = SaveImageGraph(folder.FullName, id, input, output, settings);
            var messages = new List<string>();
            var authorization = new RunToolAuthorization([magick], (text, _, _) => { lock (messages) messages.Add(text); });

            Assert.Empty(WorkflowRunner.Run(project.Graph, project.Folder, project.Folder,
                runTool: authorization)[1].Ports["files"].Files);
            Assert.Contains(messages, text => text.Contains("Animated PNG is not supported", StringComparison.Ordinal));
            Assert.Empty(Directory.GetFileSystemEntries(output));
            Assert.Equal(original, File.ReadAllBytes(source));
        }
        finally { folder.Delete(recursive: true); }
    }

    [MagickTheory]
    [InlineData("compress-image")]
    [InlineData("flip-image")]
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
    [InlineData("change-colorspace-image", "TIFF:8x6", "colorspace=Gray")]
    [InlineData("convert-image", "WEBP:8x6", "extension=.webp")]
    [InlineData("crop-image", "PNG:6x4", "left=2", "top=1", "bottom=1")]
    [InlineData("flip-image", "PNG:8x6")]
    [InlineData("flip-image", "PNG:8x6", "direction=Horizontal")]
    [InlineData("rotate-image", "PNG:6x8", "degrees=90")]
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
