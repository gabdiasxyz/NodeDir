using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using NodeDir.Core;

namespace NodeDir.Tests;

public sealed class AudioVideoTemplateTests
{
    [Theory]
    [InlineData("convert-audio", ".mp3", ".mp3", ".wav", ".flac", ".m4a")]
    [InlineData("convert-video", ".mp4", ".mp4", ".webm")]
    [InlineData("extract-audio", ".wav", ".wav", ".mp3", ".flac", ".m4a")]
    [InlineData("extract-frame", null)]
    [InlineData("trim-media", null)]
    [InlineData("normalize-audio", null)]
    [InlineData("mute-video", null)]
    public void TemplateUsesGuardedDirectFfmpeg(string id, string? defaultExtension, params string[] choices)
    {
        var template = LoadTemplate(id);
        Assert.Equal(id, template.TemplateId);
        var network = Assert.IsType<GraphData>(template.Network);
        var tool = Assert.Single(network.Nodes, node => node.Kind == "run-tool");
        var toolIndex = Array.IndexOf(network.Nodes, tool);
        Assert.Equal("false", tool.Parameters["use-shell"]);
        Assert.Equal("file", tool.Parameters["output-kind"]);
        Assert.NotEqual("true", tool.Parameters.GetValueOrDefault("batch"));
        var command = RunToolNode.ReadCommand(tool.Parameters["expression"]);
        Assert.Equal("ffmpeg.exe", command.Executable);
        var arguments = command.Arguments.SelectMany(parts => parts).Select(part => part.Text).ToArray();
        Assert.Contains("-n", arguments);
        Assert.Contains("-nostdin", arguments);
        Assert.Equal(new[] { "-protocol_whitelist", "file", "-i", "FilesIn" },
            arguments.SkipWhile(argument => argument != "-protocol_whitelist").Take(4));
        Assert.Equal("StagedOutput", arguments[^1]);
        var path = Assert.Single(network.Links, link => link.To == toolIndex && link.Target == "output-path");
        Assert.Equal("build-string", network.Nodes[path.From].Kind);
        Assert.DoesNotContain(network.Links, link => link.To == toolIndex && link.Target == "input-a");
        Assert.Contains(network.Links, link => link.From == toolIndex && link.Source == "files" &&
            network.Nodes[link.To] is { Kind: "output", Port: { Id: "files", Type: PortType.Files } });
        Assert.DoesNotContain(network.Nodes, node => node.Kind is "rename" or "remove" or "copy");
        if (choices.Length > 0)
        {
            Assert.Equal(defaultExtension, template.Parameters["extension"]);
            var extension = Assert.Single(network.Nodes, node => node.Port?.Id == "extension");
            Assert.Equal(choices, extension.Port!.Parameter!.Choices);
        }
    }

    [FfmpegTheory]
    [InlineData(".mp3", "mp3")]
    [InlineData(".wav", "pcm_s16le")]
    [InlineData(".flac", "flac")]
    [InlineData(".m4a", "aac")]
    public void ConvertAudioWritesTheSelectedAudioFormat(string extension, string codec)
    {
        RunTemplate("convert-audio", ".wav", extension, ["audio:" + codec], settings: ["extension=" + extension]);
    }

    private static SavedNode LoadTemplate(string id) => SubnetTemplate.Instantiate("template:" + id);

    [FfmpegTheory]
    [InlineData(".mp4", "h264", "aac")]
    [InlineData(".webm", "vp9", "opus")]
    public void ConvertVideoWritesPictureAndSoundInTheSelectedFormat(string extension, string video, string audio)
    {
        RunTemplate("convert-video", ".mkv", extension, ["video:" + video, "audio:" + audio],
            (_, _, _, duration) => Assert.InRange(duration, 3.9, 4.1), "extension=" + extension);
    }

    [FfmpegTheory]
    [InlineData(".wav", "pcm_s16le")]
    [InlineData(".mp3", "mp3")]
    [InlineData(".flac", "flac")]
    [InlineData(".m4a", "aac")]
    public void ExtractAudioWritesOnlyTheSoundtrack(string extension, string codec)
    {
        RunTemplate("extract-audio", ".mkv", extension, ["audio:" + codec],
            (_, _, _, duration) => Assert.InRange(duration, 3.9, 4.1), "extension=" + extension);
    }

    [FfmpegTheory]
    [InlineData("2.25")]
    public void ExtractFrameWritesThePictureAtTheRequestedTime(string time)
    {
        RunTemplate("extract-frame", ".mkv", ".png", ["video:png"],
            (ffmpeg, _, output, _) => AssertBlueFirstFrame(ffmpeg, output), "time=" + time);
    }

    [FfmpegTheory]
    [InlineData(".mkv", true)]
    [InlineData(".wav", false)]
    public void TrimMediaWritesTheRequestedInterval(string inputExtension, bool hasVideo)
    {
        RunTemplate("trim-media", inputExtension, ".mkv", hasVideo ? ["video:h264", "audio:aac"] : ["audio:aac"],
            (ffmpeg, _, output, duration) =>
            {
                Assert.InRange(duration, 0.74, 0.82);
                if (hasVideo) AssertBlueFirstFrame(ffmpeg, output);
            }, "start=2.25", "duration=0.75");
    }

    [FfmpegTheory]
    [InlineData(-16)]
    [InlineData(-28)]
    public void NormalizeAudioChangesIntegratedLoudness(int target)
    {
        RunTemplate("normalize-audio", ".wav", ".wav", ["audio:pcm_s16le"], (ffmpeg, source, output, duration) =>
        {
            Assert.InRange(duration, 3.99, 4.01);
            Assert.True(Math.Abs(IntegratedLufs(ffmpeg, source) - target) > 1);
            Assert.InRange(IntegratedLufs(ffmpeg, output), target - 0.5, target + 0.5);
        }, $"target-lufs={target.ToString(CultureInfo.InvariantCulture)}");
    }

    [FfmpegTheory]
    [InlineData(".mkv")]
    public void MuteVideoKeepsTheVideoCodecAndRemovesAudio(string extension)
    {
        RunTemplate("mute-video", extension, ".mkv", ["video:mpeg4"],
            (_, _, _, duration) => Assert.InRange(duration, 3.9, 4.1));
    }

    [FfmpegTheory]
    [InlineData("convert-audio")]
    [InlineData("convert-video")]
    [InlineData("extract-audio")]
    public void UnsupportedWiredFormatCannotFallBackToTheSourceStemsExtension(string id)
    {
        var ffmpeg = RunToolNode.ResolveExecutable("ffmpeg.exe");
        var folder = Directory.CreateTempSubdirectory("ndir media format ");
        try
        {
            var input = folder.CreateSubdirectory("input").FullName;
            var output = folder.CreateSubdirectory("output").FullName;
            WriteFixture(ffmpeg, Path.Combine(input, "sample.m3u8.mkv"), audioOnly: false);
            var template = LoadTemplate(id);
            template.Parameters["output-folder"] = output;
            var graph = new GraphData([new("goto", 0, 0, new() { ["value"] = input }),
                new("variable", 0, 0, new() { ["value"] = ".m3u8" }), template],
                [new(0, 2, "files", "files"), new(1, 2, "value", "extension")]);
            var launches = 0;
            var auth = new RunToolAuthorization([ffmpeg], (_, _) => { launches++; return 1; });
            var result = WorkflowRunner.Run(graph, folder.FullName, folder.FullName, runTool: auth)[2];
            Assert.Equal(0, launches);
            Assert.Empty(result.Ports["files"].Files);
            Assert.Empty(Directory.GetFiles(output));
        }
        finally { folder.Delete(recursive: true); }
    }

    [FfmpegTheory]
    [InlineData("trim-media", ".mkv")]
    [InlineData("convert-video", ".mp4")]
    [InlineData("convert-video", ".webm")]
    public void OddVideoSizeIsPaddedToEvenDimensions(string id, string extension)
    {
        using var fixture = new ShortVideoFixture(id, odd: true);
        if (id == "convert-video") fixture.Template.Parameters["extension"] = extension;
        var result = fixture.Run();
        var derivative = AssertPublished(result);
        Assert.Equal(extension, Path.GetExtension(derivative));
        var ffprobe = RunToolNode.ResolveExecutable("ffprobe.exe");
        string Size(string file) => Capture(ffprobe, "-v", "error", "-select_streams", "v:0",
            "-show_entries", "stream=width,height", "-of", "csv=p=0", file).Output.Trim();
        Assert.Equal("33,25", Size(fixture.Source));
        Assert.Equal("34,26", Size(derivative));
    }

    [FfmpegTheory]
    [InlineData("3")]
    public void FailedTrimLeavesNoArtifactAndAllowsCorrectedRetry(string startPastEnd)
    {
        using var fixture = new ShortVideoFixture("trim-media", odd: false);
        fixture.Template.Parameters["start"] = startPastEnd;
        var failed = fixture.Run();
        Assert.Empty(failed.Ports["files"].Files);
        Assert.Contains(failed.Children!.Values.SelectMany(child => child.Effect?.Diagnostics ?? []),
            diagnostic => diagnostic.Reason.Contains("Tool exited with exit code", StringComparison.Ordinal));
        Assert.Empty(Directory.GetFileSystemEntries(fixture.Output));

        fixture.Template.Parameters["start"] = "0.5";
        fixture.Template.Parameters["duration"] = "0.5";
        var derivative = AssertPublished(fixture.Run());
        Assert.Equal(derivative, Assert.Single(Directory.GetFileSystemEntries(fixture.Output)));
        var ffprobe = RunToolNode.ResolveExecutable("ffprobe.exe");
        var duration = Capture(ffprobe, "-v", "error", "-show_entries", "format=duration", "-of", "csv=p=0", derivative).Output;
        Assert.InRange(double.Parse(duration, CultureInfo.InvariantCulture), 0.49, 0.51);
    }

    [FfmpegTheory]
    [InlineData("cancelled.mkv")]
    public async Task CancellingLiveFfmpegDiscardsAnOpenedStagedFile(string name)
    {
        using var fixture = new ShortVideoFixture("trim-media", odd: false);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var destination = Path.Combine(fixture.Output, name);
        var run = Task.Run(() => fixture.RunCancellableTool(destination, cancel.Token));
        try
        {
            while (!Directory.EnumerateFiles(fixture.Output, "*.mkv", SearchOption.AllDirectories).Any())
            {
                Assert.False(run.IsCompleted, "FFmpeg finished without opening its staged output.");
                await Task.Delay(20, cancel.Token);
            }
            Assert.False(File.Exists(destination));
        }
        finally { cancel.Cancel(); }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Empty(Directory.GetFileSystemEntries(fixture.Output));
    }

    private static string AssertPublished(NodeResult result)
    {
        var files = result.Ports["files"].Files;
        Assert.True(files.Count == 1, string.Join(Environment.NewLine, result.Children!.Values
            .SelectMany(child => child.Effect?.Diagnostics.Select(diagnostic => diagnostic.Reason) ?? [])));
        return Assert.Single(files);
    }

    private sealed class ShortVideoFixture : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("ndir short media ");
        private readonly string _ffmpeg = RunToolNode.ResolveExecutable("ffmpeg.exe");
        private readonly GraphData _graph;
        public string Output { get; }
        public string Source { get; }
        public SavedNode Template { get; }

        public ShortVideoFixture(string id, bool odd)
        {
            var input = _root.CreateSubdirectory("input").FullName;
            Output = _root.CreateSubdirectory("output").FullName;
            Source = Path.Combine(input, "input.mkv");
            Capture(_ffmpeg, "-v", "error", "-nostdin", "-f", "lavfi", "-i",
                $"testsrc=size={(odd ? "33x25" : "32x24")}:rate=20:duration=2", "-c:v", "ffv1", Source);
            Template = LoadTemplate(id);
            Template.Parameters["output-folder"] = Output;
            _graph = new GraphData([new("goto", 0, 0, new() { ["value"] = input }), Template], [new(0, 1, "files", "files")]);
        }

        public NodeResult Run() => WorkflowRunner.Run(_graph, _root.FullName, _root.FullName,
            runTool: new RunToolAuthorization([_ffmpeg]))[1];

        public NodeResult RunCancellableTool(string destination, CancellationToken token)
        {
            SavedNode tool = new("run-tool", 0, 0, new()
            {
                ["expression"] = "ffmpeg.exe -v error -n -nostdin -re -stream_loop -1 -i {FilesIn} -c:v copy {StagedOutput}",
                ["output-kind"] = "file", ["output-path"] = destination
            });
            var graph = new GraphData([_graph.Nodes[0], tool], _graph.Links);
            return WorkflowRunner.Run(graph, _root.FullName, _root.FullName, token, runTool: new RunToolAuthorization([_ffmpeg]))[1];
        }

        public void Dispose() => _root.Delete(recursive: true);
    }

    private static void AssertBlueFirstFrame(string ffmpeg, string path)
    {
        var pixels = Path.Combine(Path.GetDirectoryName(path)!, "decoded.rgb");
        string[] png = Path.GetExtension(path) == ".png" ? ["-f", "png_pipe"] : [];
        Capture(ffmpeg, ["-v", "error", "-n", "-nostdin", .. png, "-i", path, "-map", "0:v:0", "-frames:v", "1",
            "-pix_fmt", "rgb24", "-f", "rawvideo", pixels]);
        var rgb = File.ReadAllBytes(pixels);
        Assert.Equal(32 * 24 * 3, rgb.Length);
        Assert.InRange(rgb[0], 0, 10);
        Assert.InRange(rgb[1], 0, 10);
        Assert.InRange(rgb[2], 240, 255);
    }

    private static double IntegratedLufs(string ffmpeg, string path)
    {
        var (_, stderr) = Capture(ffmpeg, "-hide_banner", "-nostdin", "-i", path,
            "-af", "ebur128=framelog=verbose", "-f", "null", "-");
        var match = Regex.Matches(stderr, @"I:\s+(-?\d+\.\d+) LUFS").Cast<Match>().Last();
        return double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
    }

    private static void RunTemplate(string id, string inputExtension, string outputExtension, string[] streams,
        Action<string, string, string, double>? verify = null, params string[] settings)
    {
        var ffmpeg = RunToolNode.ResolveExecutable("ffmpeg.exe");
        var ffprobe = RunToolNode.ResolveExecutable("ffprobe.exe");
        var folder = Directory.CreateTempSubdirectory("ndir media ");
        try
        {
            var input = folder.CreateSubdirectory("input").FullName;
            var output = folder.CreateSubdirectory("output %d café").FullName;
            var name = "a café “sample” %04d";
            var source = Path.Combine(input, name + inputExtension);
            var second = Path.Combine(input, "b—sample" + inputExtension);
            WriteFixture(ffmpeg, source, inputExtension == ".wav");
            File.Copy(source, second);
            var original = File.ReadAllBytes(source);
            var template = LoadTemplate(id);
            template.Parameters["output-folder"] = output;
            foreach (var setting in settings)
            {
                var pair = setting.Split('=', 2);
                Assert.Contains(pair[0], template.Parameters.Keys);
                template.Parameters[pair[0]] = pair[1];
            }
            var graph = new GraphData([new("goto", 0, 0, new() { ["value"] = input }), template],
                [new(0, 1, "files", "files")]);
            var path = Path.Combine(folder.FullName, "media.ndir");
            ProjectFile.Save(path, graph, new(), folder.FullName);
            var project = ProjectFile.Load(path);
            var messages = new List<string>();
            var started = new List<string[]>();
            var auth = new RunToolAuthorization([ffmpeg], (text, _, _) => { lock (messages) messages.Add(text); },
                start => { started.Add(start.ArgumentList.ToArray()); return Process.Start(start); });
            _ = WorkflowRunner.Preview(project.Graph, project.Folder, project.Folder);
            Assert.Empty(Directory.GetFiles(output));
            Assert.Throws<InvalidOperationException>(() => WorkflowRunner.Run(project.Graph, project.Folder, project.Folder));
            Assert.Empty(Directory.GetFiles(output));

            var collision = Path.Combine(output, $"000001-{id}-b—sample{outputExtension}");
            byte[] sentinel = [1, 2, 3, 4];
            File.WriteAllBytes(collision, sentinel);
            var run = WorkflowRunner.Run(project.Graph, project.Folder, project.Folder, runTool: auth);
            Assert.Null(run[0].Error);
            Assert.Equal(new[] { source, second }, run[0].Files);
            var result = run[1];
            Assert.Null(result.Error);
            var files = result.Ports["files"].Files;
            Assert.True(files.Count == 1, string.Join(Environment.NewLine, messages.Concat(result.Children!.Values
                .SelectMany(child => child.Effect?.Diagnostics.Select(diagnostic => diagnostic.Reason) ?? []))));
            var derivative = Assert.Single(files);
            var args = Assert.Single(started);
            Assert.Equal(source, args[Array.IndexOf(args, "-i") + 1]);
            var staged = Path.GetFullPath(args[^1]);
            Assert.NotEqual(derivative, staged);
            Assert.Equal(output, Path.GetDirectoryName(Path.GetDirectoryName(staged)));
            Assert.Equal(outputExtension, Path.GetExtension(staged));
            Assert.Equal(Path.Combine(output, $"000000-{id}-{name}{outputExtension}"), derivative);
            Assert.Equal(new[] { collision, derivative }.Order(), Directory.GetFileSystemEntries(output).Order());
            Assert.Equal(sentinel, File.ReadAllBytes(collision));
            Assert.Equal(original, File.ReadAllBytes(source));
            Assert.Equal(original, File.ReadAllBytes(second));

            string[] png = outputExtension == ".png" ? ["-f", "png_pipe"] : [];
            using var probe = JsonDocument.Parse(Capture(ffprobe, ["-v", "error", .. png, "-show_entries",
                "stream=codec_type,codec_name:format=duration", "-of", "json", derivative]).Output);
            Assert.Equal(streams, probe.RootElement.GetProperty("streams").EnumerateArray().Select(stream =>
                $"{stream.GetProperty("codec_type").GetString()}:{stream.GetProperty("codec_name").GetString()}"));
            var duration = probe.RootElement.GetProperty("format").TryGetProperty("duration", out var value)
                ? double.Parse(value.GetString()!, CultureInfo.InvariantCulture) : double.NaN;
            verify?.Invoke(ffmpeg, source, derivative, duration);
        }
        finally { folder.Delete(recursive: true); }
    }

    private static void WriteFixture(string ffmpeg, string path, bool audioOnly)
    {
        string[] input = audioOnly ? [] : ["-f", "lavfi", "-i", "color=red:size=32x24:rate=20:duration=4,drawbox=color=blue:t=fill:enable='gte(t,2)'"];
        string[] video = audioOnly ? [] : ["-c:v", "mpeg4", "-g", "40"];
        Capture(ffmpeg, ["-hide_banner", "-loglevel", "error", "-n", "-nostdin", .. input,
            "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=4",
            .. video, "-c:a", "pcm_s16le", path]);
    }

    private static (string Output, string Error) Capture(string executable, params string[] arguments)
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
        if (!process.WaitForExit(30_000))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"{Path.GetFileName(executable)} fixture did not finish.");
        }
        var error = stderr.GetAwaiter().GetResult();
        Assert.True(process.ExitCode == 0, error);
        return (stdout.GetAwaiter().GetResult(), error);
    }

    public sealed class FfmpegTheoryAttribute : TheoryAttribute
    {
        public FfmpegTheoryAttribute()
        {
            if (!OperatingSystem.IsWindows())
            {
                Skip = "NodeDir Run Tool requires Windows.";
                return;
            }
            try
            {
                _ = RunToolNode.ResolveExecutable("ffmpeg.exe");
                _ = RunToolNode.ResolveExecutable("ffprobe.exe");
            }
            catch (IOException) { Skip = "Put trusted ffmpeg.exe and ffprobe.exe on PATH to exercise the audio/video templates."; }
        }
    }
}
