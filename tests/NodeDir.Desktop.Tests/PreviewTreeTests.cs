namespace NodeDir.Desktop.Tests;

public sealed class PreviewTreeTests
{
    [Fact]
    public void UsesNearestCommonFolderForOriginalAndPlannedPaths()
    {
        var lines = PreviewTree.Format([
            @"C:\Downloads\photo.jpg",
            @"c:\downloads\Test\photo.jpg",
            @"C:\Downloads\Test\notes.txt",
            @"C:\Downloads\second.jpg"
        ]);

        Assert.Equal(new[] { "Downloads/", "├─ photo.jpg", "├─ Test/", "│  ├─ photo.jpg", "│  └─ notes.txt", "└─ second.jpg" }, lines.Select(row => row.Text));
    }

    [Fact]
    public void ShowsOutputPositionsWhenGroupingWouldHideTheOrder()
    {
        Assert.Equal(new[] { "Output order is numbered:", "Downloads/", "├─ Test/", "│  ├─ [1] first.jpg",
            "│  └─ [3] third.jpg", "└─ [2] second.jpg" },
            PreviewTree.Format([@"C:\Downloads\Test\first.jpg", @"C:\Downloads\second.jpg", @"C:\Downloads\Test\third.jpg"]).Select(row => row.Text));
    }

    [Fact]
    public void KeepsSeparateDriveRootsWhenThereIsNoCommonFolder()
    {
        Assert.Equal(new[] { "C:/", "└─ Source/", "   └─ a.txt", "D:/", "└─ Target/", "   └─ a.txt" },
            PreviewTree.Format([@"C:\Source\a.txt", @"D:\Target\a.txt"]).Select(row => row.Text));
    }

    [Fact]
    public void EmptyOutputHasNoTree() => Assert.Empty(PreviewTree.Format([]));

    [Fact]
    public void FileWithoutAttributesHasNoSuffix()
    {
        var result = new NodeDir.Core.NodeResult([@"C:\Source\photo.png"]);
        var row = Assert.Single(PreviewTree.Format(result), row => row.Name == "photo.png");
        Assert.Empty(row.Suffix);
    }
}
