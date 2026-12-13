using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NodeDir.Core;

namespace NodeDir.Tests;

public sealed class ProjectDocumentTests
{
    private const string EmptyProject = """
        { "version": 4, "subnetExport": false, "options": {}, "graph": { "nodes": [], "links": [] } }
        """;

    [Fact]
    public void AuthoredDocumentRoundTripsRawJsonAndLoadsRelativeToTarget()
    {
        using var fixture = new ProjectDirectory();
        var path = fixture.Path;
        const string json = """
            {
              "version": 4,
              "subnetExport": true,
              "options": { "autosave": true, "automaticPreview": false },
              "graph": {
                "nodes": [
                  { "kind": "subnet", "x": 21, "y": 34, "width": 233, "name": "Démonstration",
                    "parameters": {}, "templateId": "example", "network": {
                      "nodes": [{ "kind": "goto", "x": 1, "y": 2, "parameters": { "value": "not-yet-created" } }],
                      "links": []
                    }
                  }
                ],
                "links": []
              },
              "canvasMetadata": { "zoom": 0.75 }
            }
            """;

        ProjectFile.ValidateDocument(json);
        var revision = ProjectFile.WriteDocument(path, json, expectedRevision: null);
        var bytes = File.ReadAllBytes(path);
        Assert.Equal(Encoding.UTF8.GetBytes(json), bytes);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)), revision);
        Assert.Equal((json, revision), ProjectFile.ReadDocument(path));

        var (graph, options, folder, alias) = ProjectFile.LoadWithAlias(path);
        Assert.True(options.Autosave);
        Assert.False(options.AutomaticPreview);
        Assert.True(graph.IsSubnetExport);
        var wrapper = Assert.Single(graph.Nodes);
        Assert.Equal(233d, wrapper.Width);
        Assert.Equal("example", wrapper.TemplateId);
        Assert.Equal(Path.Combine(folder, "not-yet-created"), Assert.Single(wrapper.Network!.Nodes).Parameters["value"]);
        Assert.Null(alias);
        Assert.Equal(path, Assert.Single(Directory.EnumerateFileSystemEntries(folder)));
    }

    [Fact]
    public void SavedFolderSpellingIsCheckedByAuthoringAndStructureReads()
    {
        using var fixture = new ProjectDirectory();
        var operand = Path.Combine(Path.GetDirectoryName(fixture.Path)!, "ordinary folder");
        var node = "{\"kind\":\"goto\",\"parameters\":{\"value\":" + JsonSerializer.Serialize(operand) + "}}";
        var json = EmptyProject.Replace("\"nodes\": []", "\"nodes\": [" + node + "]");
        File.WriteAllText(fixture.Path, json);

        Assert.Throws<InvalidDataException>(() => ProjectFile.Load(fixture.Path));
        Assert.Throws<InvalidDataException>(() => ProjectFile.ValidateDocument(json));
        Assert.Throws<InvalidDataException>(() => ProjectFile.ReadDocument(fixture.Path));
        Assert.Throws<InvalidDataException>(() => ProjectFile.ReadStructure(fixture.Path));
        Assert.Throws<InvalidDataException>(() => ProjectFile.WriteDocument(fixture.Path, json, expectedRevision: null));
        Assert.Equal(json, File.ReadAllText(fixture.Path));
        Assert.False(Directory.Exists(operand));
    }

    [Fact]
    public async Task EquivalentProjectSpellingUsesTheSameWriteLock()
    {
        using var fixture = new ProjectDirectory();
        var path = fixture.Path;
        var spelling = Path.Combine(Path.GetDirectoryName(path)!, ".", Path.GetFileName(path));
        using var started = new ManualResetEventSlim();
        using var firstEntered = new ManualResetEventSlim();
        using var secondEntered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var first = Task.Run(() => ProjectFile.WithNormalizedWriteLock(path, () =>
        {
            firstEntered.Set();
            Assert.True(release.Wait(TimeSpan.FromSeconds(4)));
        }));
        Assert.True(firstEntered.Wait(TimeSpan.FromSeconds(4)));
        var second = Task.Run(() =>
        {
            started.Set();
            ProjectFile.WithNormalizedWriteLock(ProjectFile.NormalizeProjectPath(spelling), secondEntered.Set);
        });
        try
        {
            Assert.True(started.Wait(TimeSpan.FromSeconds(4)));
            Assert.False(secondEntered.Wait(TimeSpan.FromMilliseconds(300)));
        }
        finally
        {
            release.Set();
            await Task.WhenAll(first, second);
        }
        Assert.True(secondEntered.IsSet);
    }

    [Fact]
    public async Task WindowsDirectoryAliasKeepsTheProjectSlotLockedAcrossReplacement()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new ProjectDirectory();
        var root = Path.GetDirectoryName(fixture.Path)!;
        var target = Directory.CreateDirectory(Path.Combine(root, "real folder"));
        using (var link = Process.Start(new ProcessStartInfo("cmd.exe")
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            ArgumentList = { "/d", "/c", "mklink", "/J", "alias", target.FullName },
        })!)
        {
            Assert.True(link.WaitForExit(5000));
            Assert.Equal(0, link.ExitCode);
        }

        var path = Path.Combine(target.FullName, "test.ndir");
        var aliasFolder = Path.Combine(root, "alias");
        var alias = Path.Combine(aliasFolder, "TEST.NDIR");
        try
        {
            var original = ProjectFile.WriteDocument(path, EmptyProject, expectedRevision: null);
            var updated = EmptyProject + "\n";
            var final = EmptyProject + "\n\n";
            using var started = new ManualResetEventSlim();
            Task<string>? second = null;
            try
            {
                ProjectFile.WithNormalizedWriteLock(path, () =>
                {
                    var revision = ProjectFile.WriteDocument(path, updated, original);
                    second = Task.Run(() =>
                    {
                        started.Set();
                        return ProjectFile.WriteDocument(alias, final, revision);
                    });
                    Assert.True(started.Wait(TimeSpan.FromSeconds(4)));
                    Assert.False(((IAsyncResult)second).AsyncWaitHandle.WaitOne(TimeSpan.FromMilliseconds(300)));
                });
            }
            finally { if (second is not null) await second; }

            Assert.Equal(Encoding.UTF8.GetBytes(final), File.ReadAllBytes(path));
            Assert.Equal(path, Assert.Single(target.EnumerateFileSystemInfos()).FullName, ignoreCase: true);
        }
        finally { Directory.Delete(aliasFolder); }
    }

    [Fact]
    public void AuthoringPreservesAliasRegisteredByCli()
    {
        using var fixture = new ProjectDirectory();
        var path = fixture.Path;
        ProjectFile.Save(path, new([], []), new());
        ProjectFile.SetAlias(path, "registered", expectedAlias: null);
        var original = ProjectFile.ReadDocument(path);
        var authored = EmptyProject.Replace("\"options\": {}", "\"options\": { \"fitOnOpen\": false }");

        var revision = ProjectFile.WriteDocument(path, authored, original.Revision);

        Assert.Equal(revision, ProjectFile.ReadDocument(path).Revision);
        Assert.NotEqual(original.Revision, revision);
        var (_, options, _, alias) = ProjectFile.LoadWithAlias(path);
        Assert.Equal("registered", alias);
        Assert.False(options.FitOnOpen);
    }

    [Theory]
    [InlineData("\"replacement\"")]
    [InlineData("null")]
    public void AuthoringRejectsAnAliasChange(string aliasValue)
    {
        using var fixture = new ProjectDirectory();
        var path = fixture.Path;
        ProjectFile.Save(path, new([], []), new());
        ProjectFile.SetAlias(path, "registered", expectedAlias: null);
        var original = File.ReadAllBytes(path);
        var (_, revision) = ProjectFile.ReadDocument(path);
        var json = EmptyProject.Insert(1, "\"ALIAS\":" + aliasValue + ",");

        Assert.Throws<InvalidDataException>(() => ProjectFile.WriteDocument(path, json, revision));

        Assert.Equal(original, File.ReadAllBytes(path));
    }

    [Fact]
    public void AuthoringCannotRegisterAliasOnCreate()
    {
        using var fixture = new ProjectDirectory();
        var json = EmptyProject.Insert(1, "\"ALIAS\": \"unregistered\",");

        Assert.Throws<InvalidDataException>(() => ProjectFile.WriteDocument(fixture.Path, json, expectedRevision: null));

        Assert.False(File.Exists(fixture.Path));
    }

    [Fact]
    public void AuthoringRejectsAmbiguousAliasPropertiesDuringValidation()
    {
        var json = EmptyProject.Insert(1, "\"alias\": \"unregistered\", \"ALIAS\": null,");

        Assert.Throws<InvalidDataException>(() => ProjectFile.ValidateDocument(json));
    }

    [Fact]
    public void CreateOnlyCannotReplaceExistingBytes()
    {
        using var fixture = new ProjectDirectory();
        var path = fixture.Path;
        File.WriteAllText(path, "preexisting sentinel");
        var original = File.ReadAllBytes(path);

        Assert.ThrowsAny<IOException>(() => ProjectFile.WriteDocument(path, EmptyProject, expectedRevision: null));

        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Equal(path, Assert.Single(Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(path)!)));
    }

    [Fact]
    public void UpdateCannotRecreateMissingTarget()
    {
        using var fixture = new ProjectDirectory();
        var path = fixture.Path;
        var revision = ProjectFile.WriteDocument(path, EmptyProject, expectedRevision: null);
        File.Delete(path);

        Assert.Throws<FileNotFoundException>(() => ProjectFile.WriteDocument(path, EmptyProject, revision));

        Assert.False(File.Exists(path));
    }

    [Fact]
    public void RevisionChangesWhenOnlyTheBomChanges()
    {
        using var fixture = new ProjectDirectory();
        var path = fixture.Path;
        var priorRevision = ProjectFile.WriteDocument(path, EmptyProject, expectedRevision: null);
        File.WriteAllText(path, EmptyProject, Encoding.UTF8);
        var original = File.ReadAllBytes(path);
        var (json, revision) = ProjectFile.ReadDocument(path);
        Assert.Equal(EmptyProject, json);
        Assert.NotEqual(priorRevision, revision);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(original)), revision);

        Assert.Throws<IOException>(() => ProjectFile.WriteDocument(path, EmptyProject, priorRevision));

        Assert.Equal(original, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData("\"version\": 4", "\"version\": 3")]
    [InlineData("\"subnetExport\": false", "\"subnetExport\": true")]
    [InlineData("\"nodes\": []", "\"nodes\": [{ \"kind\": \"unknown\", \"parameters\": {} }]")]
    public void InvalidDocumentsDoNotReplaceExistingBytes(string originalText, string replacementText)
    {
        using var fixture = new ProjectDirectory();
        var path = fixture.Path;
        var revision = ProjectFile.WriteDocument(path, EmptyProject, expectedRevision: null);
        var original = File.ReadAllBytes(path);
        var invalid = EmptyProject.Replace(originalText, replacementText);

        Assert.Throws<InvalidDataException>(() => ProjectFile.ValidateDocument(invalid));
        Assert.Throws<InvalidDataException>(() => ProjectFile.WriteDocument(path, invalid, revision));

        Assert.Equal(original, File.ReadAllBytes(path));
    }

    [Fact]
    public void InvalidJsonCannotBeReadOrReplacedByAuthoring()
    {
        using var fixture = new ProjectDirectory();
        var path = fixture.Path;
        File.WriteAllText(path, "{");
        var original = File.ReadAllBytes(path);
        var revision = Convert.ToHexString(SHA256.HashData(original));

        Assert.ThrowsAny<JsonException>(() => ProjectFile.ReadDocument(path));
        Assert.ThrowsAny<JsonException>(() => ProjectFile.WriteDocument(path, EmptyProject, revision));

        Assert.Equal(original, File.ReadAllBytes(path));
    }

    [Fact]
    public void GraphSaveAtTheByteLimitCanBeReadAndCannotGrowPastIt()
    {
        const int maxBytes = 16 * 1024 * 1024;
        using var fixture = new ProjectDirectory();
        var path = fixture.Path;
        ProjectFile.Save(path, Graph(""), new());
        var literal = new string('x', maxBytes - (int)new FileInfo(path).Length);
        ProjectFile.Save(path, Graph(literal), new());

        var original = File.ReadAllBytes(path);
        Assert.Equal(maxBytes, original.Length);
        Assert.Equal(literal, Assert.Single(ProjectFile.Load(path).Graph.Nodes).Parameters["value"]);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(original)), ProjectFile.ReadDocument(path).Revision);
        // An escaped character can exceed the byte limit without adding any characters to the literal.
        Assert.Contains("may not exceed", Assert.Throws<InvalidDataException>(() =>
            ProjectFile.Save(path, Graph(literal[..^1] + "é"), new())).Message);
        Assert.Equal(original, File.ReadAllBytes(path));

        static GraphData Graph(string value) => new([new("variable", 0, 0, new() { ["value"] = value })], []);
    }

    [Fact]
    public void AddingAnAliasCannotGrowAProjectPastTheByteLimit()
    {
        const int maxBytes = 16 * 1024 * 1024;
        using var fixture = new ProjectDirectory();
        var path = fixture.Path;
        var json = EmptyProject.Insert(1, "\"metadata\":\"\",");
        json = json.Insert(json.IndexOf("\"\"", StringComparison.Ordinal) + 1, new string('x', maxBytes - json.Length));
        var revision = ProjectFile.WriteDocument(path, json, expectedRevision: null);

        Assert.Throws<InvalidDataException>(() => ProjectFile.SetAlias(path, "registered", expectedAlias: null));
        Assert.Equal(revision, ProjectFile.ReadDocument(path).Revision);
    }

    [Fact]
    public void LocalReadersAcceptAnOversizedDocumentThatAuthoringCannotReadOrReplace()
    {
        using var fixture = new ProjectDirectory();
        var json = EmptyProject.Insert(1, "\"alias\":\"legacy\",\"metadata\":\"" + new string('x', 16 * 1024 * 1024) + "\",");
        var original = Encoding.UTF8.GetBytes(json);
        File.WriteAllBytes(fixture.Path, original);

        Assert.Equal("legacy", ProjectFile.LoadWithAlias(fixture.Path).Alias);
        Assert.Equal("legacy", ProjectFile.ReadStructure(fixture.Path).Alias);
        Assert.Equal("legacy", ProjectFile.ReadAlias(fixture.Path));
        Assert.Contains("may not exceed", Assert.Throws<InvalidDataException>(() => ProjectFile.ReadDocument(fixture.Path)).Message);
        var revision = Convert.ToHexString(SHA256.HashData(original));
        Assert.Contains("may not exceed", Assert.Throws<InvalidDataException>(() =>
            ProjectFile.WriteDocument(fixture.Path, EmptyProject, revision)).Message);
        Assert.Equal(original, File.ReadAllBytes(fixture.Path));
    }

    private sealed class ProjectDirectory : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("NodeDir-document-");
        public string Path => System.IO.Path.Combine(_directory.FullName, "test.ndir");
        public void Dispose() => _directory.Delete(recursive: true);
    }
}
