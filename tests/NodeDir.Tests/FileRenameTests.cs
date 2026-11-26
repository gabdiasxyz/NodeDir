using NodeDir.Core;

namespace NodeDir.Tests;

public sealed class FileRenameTests : IDisposable
{
    private readonly DirectoryInfo _sandbox = Directory.CreateTempSubdirectory("nodedir-rename-");

    [Fact]
    public void NumberingDoesNotChangeCaptureGroupSyntaxAndCountsTheInputOrder()
    {
        var untouched = Add("ignored.txt");
        var source = Add("sample_A.PNG");
        var expected = Target("A002.PNG");
        var files = new[] { untouched, source };
        var preview = FileRename.Plan(files, "^sample_(.)$", "$1{###}", new PathReservations(), default);
        Assert.Equal([untouched, expected], preview.Files);
        Assert.Equal(expected, Assert.Single(preview.ChangedPaths));
        Assert.False(File.Exists(expected));
        Assert.True(File.Exists(source));
        var run = FileRename.Execute(files, "^sample_(.)$", "$1{###}", default);
        Assert.Equal(preview.Files, run.Files);
        Assert.Equal("sample_A.PNG", File.ReadAllText(expected));
        Assert.False(File.Exists(source));
    }

    [Fact]
    public void RenameSkipsExistingDestinationsWithoutOverwritingOrStoppingTheBatch()
    {
        var source = Add("screen_A.png");
        var next = Add("screen_B.png");
        var existing = Add("photo_A.png");
        var expected = Target("photo_B.png");
        var files = new[] { source, next };
        var preview = FileRename.Plan(files, "^screen_", "photo_", new PathReservations(), default);
        Assert.Equal(expected, Assert.Single(preview.Files));
        Assert.True(Assert.Single(preview.Notices).Skipped);
        var run = FileRename.Execute(files, "^screen_", "photo_", default);
        Assert.Equal(expected, Assert.Single(run.Files));
        Assert.True(Assert.Single(run.Notices).Skipped);
        Assert.Equal("photo_A.png", File.ReadAllText(existing));
        Assert.Equal("screen_A.png", File.ReadAllText(source));
        Assert.Equal("screen_B.png", File.ReadAllText(expected));
    }

    [Theory]
    [InlineData("../elsewhere")]
    [InlineData("folder/file")]
    [InlineData("")]
    public void RenameCannotLeaveItsFolderOrRemoveTheBaseName(string replacement)
    {
        var source = Add("screen.png");
        var run = FileRename.Execute([source], "^.+$", replacement, default);
        Assert.Empty(run.Files);
        Assert.False(Assert.Single(run.Notices).Skipped);
        Assert.Equal(source, Assert.Single(Directory.EnumerateFiles(_sandbox.FullName)));
    }

    [Fact]
    public void CaseOnlyChangeRenamesTheActualDirectoryEntry()
    {
        var source = Add("photo.png");
        var run = FileRename.Execute([source], "^photo$", "PHOTO", default);
        Assert.Equal(Target("PHOTO.png"), Assert.Single(run.Files));
        Assert.Equal("PHOTO.png", Path.GetFileName(Assert.Single(Directory.EnumerateFiles(_sandbox.FullName))));
    }

    private string Target(string name) => Path.Combine(_sandbox.FullName, name);

    private string Add(string name)
    {
        var path = Target(name);
        File.WriteAllText(path, name);
        return path;
    }

    public void Dispose() => _sandbox.Delete(recursive: true);
}
