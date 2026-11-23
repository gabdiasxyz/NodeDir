using NodeDir.Core;

namespace NodeDir.Tests;

public class FileNodesTests
{
    [Fact]
    public void ListFolder_ReadsOnlyTopLevelFilesInStableOrder()
    {
        var folder = Directory.CreateTempSubdirectory("nodedir-test-");
        try
        {
            var photo = Path.Combine(folder.FullName, "image.JPG");
            var notes = Path.Combine(folder.FullName, "notes.txt");
            File.WriteAllText(notes, "notes");
            File.WriteAllText(photo, "sample");
            var child = folder.CreateSubdirectory("nested.jpg");
            File.WriteAllText(Path.Combine(child.FullName, "another.jpg"), "sample");

            Assert.Equal(new[] { photo, notes }, FileNodes.ListFolder(folder.FullName));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void FilterExtension_MatchesWithoutCaseSensitivity()
    {
        string[] input = ["image.JPG", "image.png", "notes.txt", "backup.jpg.zip"];

        Assert.Equal(new[] { "image.JPG" }, FileNodes.FilterExtension(input, ".jpg"));
    }
}