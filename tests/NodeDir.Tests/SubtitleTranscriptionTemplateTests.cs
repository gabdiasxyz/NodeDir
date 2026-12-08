using System.Diagnostics;
using System.Text;
using System.Text.Json;
using NodeDir.Core;

namespace NodeDir.Tests;

public sealed class SubtitleTranscriptionTemplateTests
{
    [Fact]
    public void AddSubtitlesPassesTheMatchedSubtitleAsASeparateDirectInput()
    {
        var template = SubnetTemplate.Instantiate("template:add-subtitles");
        var network = Assert.IsType<GraphData>(template.Network);
        var tool = Assert.Single(network.Nodes, node => node.Kind == "run-tool");
        Assert.Equal("false", tool.Parameters["use-shell"]);
        Assert.Equal("file", tool.Parameters["output-kind"]);
        var command = RunToolNode.ReadCommand(tool.Parameters["expression"]);
        Assert.Equal("ffmpeg.exe", command.Executable);
        var args = command.Arguments.Select(argument => Assert.Single(argument).Text).ToArray();
        Assert.Contains("-nostdin", args);
        Assert.Contains("-n", args);
        var inputPositions = Enumerable.Range(0, args.Length).Where(i => args[i] == "-i");
        Assert.Equal(new[] { "FilesIn", "A" }, inputPositions.Select(i => args[i + 1]));
        Assert.Equal("StagedOutput", args[^1]);
        var toolIndex = Array.IndexOf(network.Nodes, tool);
        var outputPath = Assert.Single(network.Links, link => link.To == toolIndex && link.Target == "output-path");
        Assert.Equal("build-string", network.Nodes[outputPath.From].Kind);
        Assert.DoesNotContain(network.Links, link => link.To == toolIndex && link.Target == "input-b");
        var subtitle = Assert.Single(network.Links, link => link.To == toolIndex && link.Target == "input-a");
        Assert.Equal("read-attribute", network.Nodes[subtitle.From].Kind);
        Assert.Equal("attribute", subtitle.Source);
        var stems = network.Nodes.Where(node => node.Kind == "read-property").ToArray();
        Assert.Equal(2, stems.Length);
        Assert.All(stems, node =>
        {
            Assert.Equal("Stem", node.Parameters["value"]);
            Assert.Equal("true", node.Parameters["raw-path"]);
        });
    }

    [FfmpegFact]
    public void AddSubtitlesMuxesOnlyExactOneToOneStemMatches()
    {
        var ffmpeg = RunToolNode.ResolveExecutable("ffmpeg.exe");
        var ffprobe = RunToolNode.ResolveExecutable("ffprobe.exe");
        var root = Directory.CreateTempSubdirectory("ndir subtitles ");
        try
        {
            var videos = root.CreateSubdirectory("videos vidéo");
            var subtitles = root.CreateSubdirectory("subtitles é");
            var moreSubtitles = root.CreateSubdirectory("more subtitles");
            var output = root.CreateSubdirectory("output é");
            var videoFixture = Path.Combine(root.FullName, "fixture.mp4");
            Run(ffmpeg, "-nostdin", "-f", "lavfi", "-i", "color=blue:size=32x32:rate=5", "-f", "lavfi", "-i",
                "anullsrc=r=8000:cl=mono", "-t", "1", "-c:v", "mpeg4", "-c:a", "aac", videoFixture);
            string Video(string name)
            {
                var file = Path.Combine(videos.FullName, name);
                File.Copy(videoFixture, file);
                return file;
            }
            string Subtitle(string name, string text, DirectoryInfo? directory = null)
            {
                var file = Path.Combine((directory ?? subtitles).FullName, name);
                File.WriteAllText(file, $"1\n00:00:00,000 --> 00:00:00,600\n{text}\n");
                return file;
            }
            var first = Video("a café’s—film.mp4");
            var second = Video("b other film.mp4");
            var punctuationDecoy = Video("c clip—one.mp4");
            var caseDecoy = Video("d Case.mp4");
            var ambiguousRight = Video("e multiple subtitles.mp4");
            var ambiguousLeft1 = Video("f multiple videos.mp4");
            var ambiguousLeft2 = Video("f multiple videos.mov");
            var firstSrt = Subtitle("a café’s—film.srt", "First subtitle café");
            var secondSrt = Subtitle("b other film.srt", "Second subtitle");
            Subtitle("c clip-one.srt", "Wrong punctuation");
            Subtitle("d case.srt", "Wrong case");
            Subtitle("e multiple subtitles.srt", "First candidate");
            Subtitle("e multiple subtitles.SRT", "Second candidate", moreSubtitles);
            Subtitle("f multiple videos.srt", "Multiple videos");
            var sourceFiles = videos.GetFiles().Concat(subtitles.GetFiles()).Concat(moreSubtitles.GetFiles())
                .Select(file => file.FullName).ToArray();
            var sourceBytes = sourceFiles.ToDictionary(file => file, File.ReadAllBytes);
            var template = SubnetTemplate.Instantiate("template:add-subtitles");
            template.Parameters["output-folder"] = output.Name;
            var graph = new GraphData([Folder(videos), Folder(subtitles), Folder(moreSubtitles),
                new("file-set-operations", 0, 0, new() { ["operation"] = "0" }), template],
                [new(1, 3, "files", "files"), new(2, 3, "files", "files-b"), new(0, 4, "files", "videos"), new(3, 4, "files", "subtitles")]);
            var projectPath = Path.Combine(root.FullName, "subtitles.ndir");
            ProjectFile.Save(projectPath, graph, new(), root.FullName);
            var project = ProjectFile.Load(projectPath);
            _ = WorkflowRunner.Preview(project.Graph, project.Folder, project.Folder);
            Assert.Empty(output.GetFileSystemInfos());

            var launched = new List<string[]>();
            var messages = new List<string>();
            var authorization = Record(ffmpeg, launched, messages);
            var result = WorkflowRunner.Run(project.Graph, project.Folder, project.Folder, runTool: authorization)[4];
            Assert.Null(result.Error);
            Assert.Equal(new[] { punctuationDecoy, caseDecoy }.Order(), result.Ports["unmatched"].Files.Order());
            Assert.Equal(new[] { ambiguousRight, ambiguousLeft1, ambiguousLeft2 }.Order(), result.Ports["ambiguous"].Files.Order());
            var derivatives = result.Ports["files"].Files;
            Assert.True(derivatives.Count == 2, string.Join(Environment.NewLine, messages));
            Assert.Equal(derivatives.Order(), Directory.GetFileSystemEntries(output.FullName).Order());
            Assert.Equal(2, launched.Count);
            Verify(first, firstSrt, "First subtitle café");
            Verify(second, secondSrt, "Second subtitle");
            var derivativeBytes = derivatives.ToDictionary(file => file, File.ReadAllBytes);
            launched.Clear();
            _ = WorkflowRunner.Run(project.Graph, project.Folder, project.Folder, runTool: authorization);
            Assert.Empty(launched);
            foreach (var (file, bytes) in sourceBytes.Concat(derivativeBytes))
                Assert.Equal(bytes, File.ReadAllBytes(file));

            void Verify(string video, string subtitle, string text)
            {
                var args = Assert.Single(launched, args => args.Contains(video));
                Assert.Contains("-n", args);
                Assert.Contains("-nostdin", args);
                var inputPositions = Enumerable.Range(0, args.Length).Where(i => args[i] == "-i").ToArray();
                Assert.Equal(new[] { video, subtitle }, inputPositions.Select(i => args[i + 1]));
                var staged = Path.GetFullPath(args[^1]);
                Assert.Equal(output.FullName, Path.GetDirectoryName(Path.GetDirectoryName(staged)));
                var file = Assert.Single(derivatives, path =>
                    Path.GetFileName(path).EndsWith("-subtitled-" + Path.GetFileNameWithoutExtension(video) + ".mkv", StringComparison.Ordinal));
                Assert.NotEqual(file, staged);
                Assert.Equal(".mkv", Path.GetExtension(file));
                using var probe = JsonDocument.Parse(Run(ffprobe, "-v", "error", "-show_streams", "-of", "json", file));
                var streams = probe.RootElement.GetProperty("streams").EnumerateArray().ToArray();
                Assert.Equal(new[] { "video", "audio", "subtitle" }, streams.Select(s => s.GetProperty("codec_type").GetString()));
                Assert.Equal("subrip", streams[^1].GetProperty("codec_name").GetString());
                Assert.Equal(0, streams[^1].GetProperty("disposition").GetProperty("default").GetInt32());
                Assert.Contains(text, Run(ffmpeg, "-v", "error", "-i", file, "-map", "0:s:0", "-f", "srt", "-"));
            }
        }
        finally { root.Delete(recursive: true); }
    }

    [FfmpegFact]
    public void AddSubtitlesDoesNotLeaveAnOutputForInvalidUtf8AndCanRetry()
    {
        var ffmpeg = RunToolNode.ResolveExecutable("ffmpeg.exe");
        var root = Directory.CreateTempSubdirectory("ndir invalid subtitles ");
        try
        {
            var videos = root.CreateSubdirectory("videos");
            var subtitles = root.CreateSubdirectory("subtitles");
            var output = root.CreateSubdirectory("output");
            Run(ffmpeg, "-v", "error", "-nostdin", "-f", "lavfi", "-i", "color=blue:size=32x32:rate=5:duration=1",
                "-c:v", "mpeg4", Path.Combine(videos.FullName, "clip.mp4"));
            var srt = Path.Combine(subtitles.FullName, "clip.srt");
            const string header = "1\n00:00:00,000 --> 00:00:00,600\n";
            File.WriteAllBytes(srt, [.. Encoding.ASCII.GetBytes(header), 0xe9, (byte)'\n']);
            var template = SubnetTemplate.Instantiate("template:add-subtitles");
            template.Parameters["output-folder"] = output.Name;
            var graph = new GraphData([Folder(videos), Folder(subtitles), template],
                [new(0, 2, "files", "videos"), new(1, 2, "files", "subtitles")]);
            var authorization = new RunToolAuthorization([ffmpeg]);
            NodeResult Execute() => WorkflowRunner.Run(graph, root.FullName, root.FullName, runTool: authorization)[2];
            var failed = Execute();
            Assert.Empty(failed.Ports["files"].Files);
            Assert.Contains(failed.Children!.Values.SelectMany(child => child.Effect?.Diagnostics ?? []),
                diagnostic => diagnostic.Reason.Contains("Tool exited with exit code", StringComparison.Ordinal));
            Assert.Empty(output.GetFileSystemInfos());

            File.WriteAllText(srt, header + "café\n");
            var succeeded = Assert.Single(Execute().Ports["files"].Files);
            Assert.Equal(succeeded, Assert.Single(output.GetFileSystemInfos()).FullName);
            Assert.Contains("café", Run(ffmpeg, "-v", "error", "-i", succeeded, "-map", "0:s:0", "-f", "srt", "-"));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void TranscribeAudioGuardsTheSameIsolatedFolderItPassesToWhisper()
    {
        var template = SubnetTemplate.Instantiate("template:transcribe-audio");
        Assert.Equal("txt", template.Parameters["format"]);
        var network = Assert.IsType<GraphData>(template.Network);
        var format = Assert.Single(network.Nodes, node => node.Port?.Id == "format");
        Assert.Equal(new[] { "txt", "srt" }, format.Port!.Parameter!.Choices);
        var tool = Assert.Single(network.Nodes, node => node.Kind == "run-tool");
        Assert.Equal("false", tool.Parameters["use-shell"]);
        Assert.Equal("folder", tool.Parameters["output-kind"]);
        var command = RunToolNode.ReadCommand(tool.Parameters["expression"]);
        Assert.Equal("whisper.exe", command.Executable);
        var args = command.Arguments.Select(argument => Assert.Single(argument).Text).ToArray();
        Assert.Equal("tiny", ArgumentAfter(args, "--model"));
        Assert.Equal("cpu", ArgumentAfter(args, "--device"));
        Assert.Equal("False", ArgumentAfter(args, "--fp16"));
        Assert.DoesNotContain("--language", args);
        Assert.Contains("FilesIn", args);
        var index = Array.IndexOf(network.Nodes, tool);
        var guard = Assert.Single(network.Links, link => link.To == index && link.Target == "output-path");
        var directory = Assert.Single(network.Links, link => link.To == index && link.Target == "input-a");
        Assert.Equal("A", ArgumentAfter(args, "--output_dir"));
        Assert.Equal((guard.From, guard.Source), (directory.From, directory.Source));
    }

    [WhisperTheory]
    [InlineData("txt")]
    [InlineData("srt")]
    public void TranscribeAudioExportsActualWhisperNamesWithoutOverwritingExistingOutputs(string format)
    {
        var whisper = RunToolNode.ResolveExecutable("whisper.exe");
        var root = Directory.CreateTempSubdirectory("ndir transcription ");
        try
        {
            var audio = root.CreateSubdirectory("audio café");
            var output = root.CreateSubdirectory("output résumé");
            const string blockedName = "a café’s—speech";
            const string liveName = "b “speech”—… {######}";
            var blockedInput = Path.Combine(audio.FullName, blockedName + ".wav");
            var liveInput = Path.Combine(audio.FullName, liveName + ".wav");
            var speech = Path.Combine(root.FullName, "speech fixture.wav");
            // PowerShell generates fixture speech only; the saved template invokes Whisper directly.
            var synth = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"));
            synth.Environment["NDIR_SPEECH_FIXTURE"] = speech;
            foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-Command", """
                $ErrorActionPreference = 'Stop'
                Add-Type -AssemblyName System.Speech
                $s = [System.Speech.Synthesis.SpeechSynthesizer]::new()
                try {
                  $english = $s.GetInstalledVoices() | Where-Object { $_.Enabled -and $_.VoiceInfo.Culture.TwoLetterISOLanguageName -eq 'en' } | Select-Object -First 1
                  if ($english) { $s.SelectVoice($english.VoiceInfo.Name) }
                  $s.SetOutputToWaveFile($env:NDIR_SPEECH_FIXTURE)
                  $s.Speak('The quick brown fox jumps over the lazy dog. This is a simple speech recognition test.')
                } finally { $s.Dispose() }
                """ }) synth.ArgumentList.Add(arg);
            Run(synth);
            File.Copy(speech, blockedInput);
            File.Copy(speech, liveInput);
            var original = File.ReadAllBytes(speech);

            var blockedDirectory = output.CreateSubdirectory("000000-transcribe-" + blockedName);
            var sentinel = Path.Combine(blockedDirectory.FullName, blockedName + "." + format);
            File.WriteAllText(sentinel, "Keep this existing transcript.");
            var projectPath = Path.Combine(root.FullName, "transcribe.ndir");
            var template = SubnetTemplate.Instantiate("template:transcribe-audio");
            template.Parameters["output-folder"] = output.Name;
            if (format != "txt") template.Parameters["format"] = format;
            var graph = new GraphData([Folder(audio), template], [new(0, 1, "files", "files")]);
            ProjectFile.Save(projectPath, graph, new(), root.FullName);
            var project = ProjectFile.Load(projectPath);
            _ = WorkflowRunner.Preview(project.Graph, project.Folder, project.Folder);
            Assert.Equal(blockedDirectory.FullName, Assert.Single(Directory.GetDirectories(output.FullName)));

            var launched = new List<string[]>();
            var messages = new List<string>();
            var authorization = Record(whisper, launched, messages);
            var result = WorkflowRunner.Run(project.Graph, project.Folder, project.Folder, runTool: authorization)[1];
            Assert.Null(result.Error);
            var files = result.Ports["files"].Files;
            Assert.True(files.Count == 1, string.Join(Environment.NewLine, messages));
            var args = Assert.Single(launched);
            Assert.Contains(liveInput, args);
            Assert.Equal(format, ArgumentAfter(args, "--output_format"));
            var directory = Path.GetFullPath(ArgumentAfter(args, "--output_dir"));
            var expected = Path.Combine(directory, liveName + "." + format);
            Assert.Equal(expected, Assert.Single(files));
            Assert.Equal(expected, Assert.Single(Directory.GetFiles(directory)));
            var transcript = File.ReadAllText(expected);
            Assert.Contains("brown fox", transcript, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(format == "srt", transcript.Contains(" --> ", StringComparison.Ordinal));
            launched.Clear();
            _ = WorkflowRunner.Run(project.Graph, project.Folder, project.Folder, runTool: authorization);
            Assert.Empty(launched);
            Assert.Equal("Keep this existing transcript.", File.ReadAllText(sentinel));
            Assert.Equal(transcript, File.ReadAllText(expected));
            Assert.Equal(original, File.ReadAllBytes(blockedInput));
            Assert.Equal(original, File.ReadAllBytes(liveInput));
        }
        finally { root.Delete(recursive: true); }
    }

    private static string ArgumentAfter(string[] args, string flag)
    {
        var at = Array.IndexOf(args, flag);
        Assert.InRange(at, 0, args.Length - 2);
        return args[at + 1];
    }

    private static SavedNode Folder(DirectoryInfo directory) => new("goto", 0, 0, new() { ["value"] = directory.Name });

    private static RunToolAuthorization Record(string executable, List<string[]> launched, List<string> messages) =>
        new([executable], (text, _, _) => { lock (messages) messages.Add(text); },
            start => { launched.Add(start.ArgumentList.ToArray()); return Process.Start(start); });

    private static string Run(string executable, params string[] arguments)
    {
        var start = new ProcessStartInfo(executable);
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        return Run(start);
    }

    private static string Run(ProcessStartInfo start)
    {
        start.UseShellExecute = false;
        start.RedirectStandardError = start.RedirectStandardOutput = start.CreateNoWindow = true;
        start.StandardOutputEncoding = start.StandardErrorEncoding = Encoding.UTF8;
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(30_000))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"Fixture command did not finish: {start.FileName}");
        }
        Assert.True(process.ExitCode == 0, stderr.GetAwaiter().GetResult());
        return stdout.GetAwaiter().GetResult();
    }

    public sealed class WhisperTheoryAttribute : TheoryAttribute
    {
        public WhisperTheoryAttribute()
        {
            Skip = MissingTool("whisper.exe", "ffmpeg.exe");
            var cache = Environment.GetEnvironmentVariable("XDG_CACHE_HOME") ??
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache");
            if (Skip is null && !File.Exists(Path.Combine(cache, "whisper", "tiny.pt")))
                Skip = "Preload the official Whisper tiny model to exercise real transcription.";
        }
    }

    public sealed class FfmpegFactAttribute : FactAttribute
    {
        public FfmpegFactAttribute() => Skip = MissingTool("ffmpeg.exe", "ffprobe.exe");
    }

    private static string? MissingTool(params string[] executables)
    {
        if (!OperatingSystem.IsWindows()) return "NodeDir Run Tool requires Windows.";
        foreach (var executable in executables)
        {
            try { _ = RunToolNode.ResolveExecutable(executable); }
            catch (IOException) { return $"Put a trusted {executable} on PATH to exercise this template."; }
        }
        return null;
    }
}
