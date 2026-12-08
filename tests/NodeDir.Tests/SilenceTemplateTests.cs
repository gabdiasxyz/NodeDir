using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using NodeDir.Core;

namespace NodeDir.Tests;

public sealed class SilenceTemplateTests
{
    [Fact]
    public void ResourceUsesOneDirectToolAndExportsItsDeclaredDerivative()
    {
        var template = SubnetTemplate.Instantiate("template:remove-audio-silence");
        Assert.Equal("remove-audio-silence", template.TemplateId);
        Assert.Equal("0.04", template.Parameters["threshold"]);
        var network = Assert.IsType<GraphData>(template.Network);
        var tool = Assert.Single(network.Nodes, node => node.Kind == "run-tool");
        var index = Array.IndexOf(network.Nodes, tool);
        Assert.Equal("false", tool.Parameters["use-shell"]);
        Assert.Equal("file", tool.Parameters["output-kind"]);
        var command = RunToolNode.ReadCommand(tool.Parameters["expression"]);
        Assert.Equal("auto-editor.exe", command.Executable);
        Assert.Contains("StagedOutput", command.Arguments.SelectMany(parts => parts).Select(part => part.Text));
        var outputPath = Assert.Single(network.Links, link => link.To == index && link.Target == "output-path");
        Assert.Equal("build-string", network.Nodes[outputPath.From].Kind);
        Assert.DoesNotContain(network.Links, link => link.To == index && link.Target == "input-a");
        Assert.Contains(network.Links, link => link.From == index && link.Source == "files" &&
            network.Nodes[link.To].Kind == "output" && network.Nodes[link.To].Port is { Id: "files", Type: PortType.Files });
    }

    private const string Audio = """aevalsrc=if(between(t\,0.5\,1.5)\,0.4*sin(2*PI*440*t)\,if(between(t\,2.5\,3.5)\,0.1*sin(2*PI*880*t)\,0)):s=48000:d=4""";
    private const string Video = "color=black:s=64x64:r=30:d=4,drawbox=c=red:t=fill:enable='gte(t,0.5)*lt(t,1.5)',drawbox=c=lime:t=fill:enable='gte(t,2.5)*lt(t,3.5)'";

    [MediaTheory]
    [InlineData(true, null, 2)]
    [InlineData(true, "0.20", 1)]
    [InlineData(false, null, 2)]
    [InlineData(false, "0.20", 1)]
    public void RealMediaIsShorterAndPictureCutsStayInSync(bool video, string? threshold, double seconds)
    {
        using var fixture = new Fixture();
        var source = fixture.Generate(video, audio: true);
        var original = File.ReadAllBytes(source);
        var path = fixture.Save(threshold);
        var project = ProjectFile.Load(path);
        Assert.Empty(WorkflowRunner.Preview(project.Graph, project.Folder, project.Folder)[project.Graph.Nodes.Length - 1].Ports["files"].Files);
        Assert.Empty(Directory.GetFiles(fixture.Output));

        var (files, tool, log) = Run(path);
        var effect = Assert.IsType<NodeEffect>(tool.Effect);
        Assert.True(effect.Succeeded == 1, string.Join(Environment.NewLine, log.Concat(effect.Diagnostics.Select(item => item.Reason))));
        Assert.Empty(effect.Diagnostics);
        var output = Assert.Single(files);
        Assert.Equal(output, Assert.Single(Directory.GetFileSystemEntries(fixture.Output)));
        Assert.EndsWith("-remove-audio-silence-" + Path.GetFileNameWithoutExtension(source) + ".mkv", output, StringComparison.Ordinal);
        Assert.Equal(original, File.ReadAllBytes(source));
        Assert.InRange(Duration(source), 3.99, 4.01);
        Assert.InRange(Duration(output), seconds - 0.04, seconds + 0.04);
        using var probe = JsonDocument.Parse(Capture("ffprobe.exe", "-v", "error", "-show_entries", "stream=codec_name,start_time", "-of", "json", output));
        var streams = probe.RootElement.GetProperty("streams").EnumerateArray().ToArray();
        Assert.Equal(video ? ["h264", "flac"] : new[] { "flac" }, streams.Select(stream => stream.GetProperty("codec_name").GetString()));
        Assert.All(streams, stream => Assert.InRange(double.Parse(stream.GetProperty("start_time").GetString()!, CultureInfo.InvariantCulture), -0.001, 0.001));
        if (video && threshold is null)
            AssertSynchronized(output);
    }

    private static void AssertSynchronized(string output)
    {
        // Red frames belong to the 440 Hz tone, green frames to the 880 Hz tone.
        var rgb = Capture("ffmpeg.exe", "-v", "error", "-i", output, "-map", "0:v:0", "-vf", "scale=1:1",
            "-fps_mode", "passthrough", "-pix_fmt", "rgb24", "-f", "rawvideo", "-");
        var pcm = Capture("ffmpeg.exe", "-v", "error", "-i", output, "-map", "0:a:0", "-ac", "1", "-ar", "48000", "-f", "s16le", "-");
        const int samplesPerFrame = 48000 / 30;
        var colors = rgb.Chunk(3).Select(frame => frame[0] > 150 && frame[1] < 60 ? 'R' :
            frame[1] > 150 && frame[0] < 60 ? 'G' : '?').ToArray();
        Assert.InRange(colors.Length, 59, 61);
        var green = Array.IndexOf(colors, 'G');
        Assert.InRange(green, 29, 31);
        Assert.All(colors.Take(green), color => Assert.Equal('R', color));
        Assert.All(colors.Skip(green), color => Assert.Equal('G', color));

        var frames = pcm.Length / (2 * samplesPerFrame);
        Assert.InRange(frames, 59, 61);
        var tones = Enumerable.Range(0, frames).Select(frame =>
        {
            // Positive zero crossings per 30 fps tick: about 15 at 440 Hz and 29 at 880 Hz.
            var crossings = 0;
            var start = frame * samplesPerFrame;
            for (var i = start + 1; i < start + samplesPerFrame; i++)
                if (BitConverter.ToInt16(pcm, 2 * (i - 1)) <= 0 && BitConverter.ToInt16(pcm, 2 * i) > 0)
                    crossings++;
            return crossings is >= 13 and <= 17 ? 'R' : crossings is >= 27 and <= 31 ? 'G' : '?';
        }).ToArray();
        var highTone = Array.IndexOf(tones, 'G');
        Assert.InRange(highTone, green - 1, green + 1);
        Assert.All(tones.Take(highTone - 1), tone => Assert.Equal('R', tone));
        Assert.All(tones.Skip(highTone), tone => Assert.Equal('G', tone));
    }

    [MediaTheory]
    [InlineData("collision", null)]
    [InlineData("silent", null)]
    [InlineData("mute", null)]
    [InlineData("invalid", "0")]
    [InlineData("invalid", "0.000000")]
    [InlineData("invalid", "1.1")]
    [InlineData("invalid", "0.04,stream=1")]
    public void RejectedInputReportsFailureWithoutPublishingADerivative(string mode, string? threshold)
    {
        using var fixture = new Fixture();
        var source = fixture.Generate(video: mode == "mute", audio: mode is not ("silent" or "mute"));
        var original = File.ReadAllBytes(source);
        var path = fixture.Save(threshold);
        string? collision = null;
        byte[] sentinel = [12, 3, 57, 0, 99];
        if (mode == "collision")
        {
            collision = Assert.Single(Run(path).Files);
            File.WriteAllBytes(collision, sentinel);
        }

        var (files, tool, log) = Run(path);
        Assert.Empty(files);
        Assert.Equal(original, File.ReadAllBytes(source));
        if (mode == "invalid")
        {
            Assert.Contains("No matching value", tool.Error);
            Assert.Null(tool.Effect);
            Assert.Empty(log);
            Assert.Empty(Directory.GetFiles(fixture.Output));
            return;
        }

        var effect = Assert.IsType<NodeEffect>(tool.Effect);
        Assert.Equal(0, effect.Succeeded);
        var diagnostic = Assert.Single(effect.Diagnostics);
        Assert.Equal(source, diagnostic.Path);
        Assert.False(diagnostic.Skipped);
        if (collision is not null)
        {
            Assert.Contains("already exists", diagnostic.Reason);
            Assert.Empty(log);
            Assert.Equal(collision, Assert.Single(Directory.GetFiles(fixture.Output)));
            Assert.Equal(sentinel, File.ReadAllBytes(collision));
        }
        else
            Assert.Empty(Directory.GetFiles(fixture.Output));
        if (mode is "silent" or "mute")
        {
            Assert.Contains("exit code 1", diagnostic.Reason);
            Assert.Contains("Timeline is empty", string.Concat(log), StringComparison.Ordinal);
        }
        else
            Assert.Empty(log);
    }

    [MediaTheory]
    [InlineData(".json")]
    [InlineData(".v3")]
    public void TimelineImportCannotBypassSilenceAnalysisOrBlockTheNextFile(string extension)
    {
        using var fixture = new Fixture();
        var source = fixture.Generate(video: false, audio: true);
        var input = Path.GetDirectoryName(source)!;
        var wav = Path.Combine(input, "z-audio.WAV");
        File.Move(source, wav);
        var timeline = Path.Combine(input, "a-timeline" + extension);
        Capture("auto-editor.exe", wav, "--edit", "1", "--no-cache", "--no-open", "--progress", "none", "--output", timeline);
        var original = File.ReadAllBytes(timeline);

        var (files, tool, log) = Run(fixture.Save(threshold: null));

        var effect = Assert.IsType<NodeEffect>(tool.Effect);
        Assert.Equal(1, effect.Succeeded);
        Assert.Equal(timeline, Assert.Single(effect.Diagnostics).Path);
        var output = Assert.Single(files);
        Assert.Equal(output, Assert.Single(Directory.GetFiles(fixture.Output)));
        Assert.EndsWith("-z-audio.mkv", output, StringComparison.Ordinal);
        Assert.InRange(Duration(output), 1.96, 2.04);
        Assert.Contains("Finished", string.Concat(log), StringComparison.Ordinal);
        Assert.Equal(original, File.ReadAllBytes(timeline));
    }

    private static (IReadOnlyList<string> Files, NodeResult Tool, string[] Log) Run(string path)
    {
        var project = ProjectFile.Load(path);
        var messages = new ConcurrentQueue<string>();
        var executable = RunToolNode.ResolveExecutable("auto-editor.exe");
        var authorization = new RunToolAuthorization([executable], (text, _, _) => messages.Enqueue(text));
        var network = project.Graph.Nodes[^1].Network!;
        var result = WorkflowRunner.Run(project.Graph, project.Folder, project.Folder, runTool: authorization)[project.Graph.Nodes.Length - 1];
        var child = result.Children![Array.FindIndex(network.Nodes, node => node.Kind == "run-tool")];
        return (result.Ports["files"].Files, child, messages.ToArray());
    }

    private static double Duration(string path)
    {
        var probe = Capture("ffprobe.exe", "-v", "error", "-show_entries", "format=duration", "-of", "csv=p=0", path);
        return double.Parse(System.Text.Encoding.UTF8.GetString(probe), CultureInfo.InvariantCulture);
    }

    private static byte[] Capture(string executable, params string[] arguments)
    {
        var start = new ProcessStartInfo(RunToolNode.ResolveExecutable(executable))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        using var output = new MemoryStream();
        var stdout = process.StandardOutput.BaseStream.CopyToAsync(output);
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(20_000))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"{executable} did not finish.");
        }
        stdout.GetAwaiter().GetResult();
        Assert.True(process.ExitCode == 0, stderr.GetAwaiter().GetResult());
        return output.ToArray();
    }

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("ndir silence ");
        public string Output => Path.Combine(_root.FullName, "output café");
        public Fixture() => Directory.CreateDirectory(Output);

        public string Generate(bool video, bool audio)
        {
            string[] videoArgs = video ? ["-f", "lavfi", "-i", Video] : [];
            string[] audioArgs = audio || !video ? ["-f", "lavfi", "-i", audio ? Audio : "anullsrc=r=48000:d=4"] : [];
            string[] videoCodec = video ? ["-c:v", "ffv1"] : [];
            var source = Path.Combine(_root.CreateSubdirectory("input").FullName, "spoken café “test”" + (video ? ".mkv" : ".wav"));
            Capture("ffmpeg.exe", ["-v", "error", ..videoArgs, ..audioArgs, ..videoCodec, "-c:a", "pcm_s16le", source]);
            return source;
        }

        public string Save(string? threshold)
        {
            var template = SubnetTemplate.Instantiate("template:remove-audio-silence");
            template.Parameters["output-folder"] = "output café";
            var input = new SavedNode("goto", 0, 0, new() { ["value"] = "input" });
            var graph = threshold is null
                ? new GraphData([input, template], [new(0, 1, "files", "files")])
                : new GraphData([input, new("variable", 0, 0, new() { ["value"] = threshold }), template],
                    [new(0, 2, "files", "files"), new(1, 2, "value", "threshold")]);
            var path = Path.Combine(_root.FullName, "remove silence.ndir");
            ProjectFile.Save(path, graph, new(), _root.FullName);
            return path;
        }

        public void Dispose() => _root.Delete(recursive: true);
    }

    public sealed class MediaTheoryAttribute : TheoryAttribute
    {
        public MediaTheoryAttribute()
        {
            if (!OperatingSystem.IsWindows())
            {
                Skip = "NodeDir Run Tool requires Windows.";
                return;
            }
            foreach (var executable in new[] { "auto-editor.exe", "ffmpeg.exe", "ffprobe.exe" })
            {
                try { _ = RunToolNode.ResolveExecutable(executable); }
                catch (IOException) { Skip = $"Put a trusted {executable} on PATH to exercise the silence template."; }
            }
        }
    }
}
