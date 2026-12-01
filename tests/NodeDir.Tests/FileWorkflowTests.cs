using NodeDir.Core;

namespace NodeDir.Tests;

public class FileWorkflowTests
{
    [Fact]
    public void EmptySelectionDoesNotReloadTheDefaultFolder()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(folder.FullName, "notes.txt");
            File.WriteAllText(file, "notes");
            var workflow = new FileWorkflow(folder.FullName);
            Assert.Equal(new[] { file }, workflow.Files);

            workflow.Scan(".png");
            workflow.SelectRange(0, 10);
            Assert.Empty(workflow.Files);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void SortReturnsMissingAndEmptyFilesWithoutFormattingThem()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var notes = Path.Combine(folder.FullName, "notes.txt");
            var empty = Path.Combine(folder.FullName, "empty.png");
            File.WriteAllText(notes, "notes");
            File.WriteAllBytes(empty, []);
            var workflow = new FileWorkflow(folder.FullName);

            var result = workflow.Sort("System.Image.HorizontalSize", descending: true);

            Assert.Equal(new[] { notes }, result.MissingPaths);
            Assert.Equal(new[] { empty }, result.EmptyPaths);
            Assert.Equal(new[] { empty, notes }, workflow.Files);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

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

    [Theory]
    [InlineData(0, 2, new[] { 40, 10, 30 })]
    [InlineData(1, 2, new[] { 10, 30 })]
    [InlineData(2, 2, new[] { 30 })]
    public void SelectRange_IncludesBothEndpointsAndKeepsInputOrder(int start, int end, int[] expected)
    {
        int[] input = [40, 10, 30, 20];

        Assert.Equal(expected, ListNodes.SelectRange(input, start, end));
    }

    [Theory]
    [InlineData(1, 6, new[] { 10, 30 })]
    [InlineData(1, int.MaxValue, new[] { 10, 30 })]
    [InlineData(3, 6, new int[0])]
    public void SelectRange_SelectsOnlyIndicesThatExist(int start, int end, int[] expected)
    {
        int[] input = [40, 10, 30];

        Assert.Equal(expected, ListNodes.SelectRange(input, start, end));
    }

    [Fact]
    public void SelectRange_ReturnsEmptyForEmptyInput()
        => Assert.Empty(ListNodes.SelectRange(Array.Empty<int>(), 0, 2));

    [Theory]
    [InlineData(-1, 0, "start")]
    [InlineData(0, -1, "end")]
    [InlineData(2, 1, "end")]
    public void SelectRange_RejectsInvalidBounds(int start, int end, string parameter)
    {
        int[] input = [40, 10, 30];

        Assert.Throws<ArgumentOutOfRangeException>(parameter, () => ListNodes.SelectRange(input, start, end));
    }

    [Fact]
    public void SelectRangeRejectsAFractionalNumberWireWithoutTruncating()
    {
        var folder = Path.GetTempPath();
        var graph = new GraphData([
            new("variable", 0, 0, new() { ["value"] = "1.5" }, PortType.Number),
            new("select-range", 0, 0, new() { ["value"] = "0", ["end"] = "2" })
        ], [new(0, 1, "value", "value")]);
        Assert.Contains("zero-based indices", WorkflowRunner.Preview(graph, folder, folder)[1].Error);
    }
}
