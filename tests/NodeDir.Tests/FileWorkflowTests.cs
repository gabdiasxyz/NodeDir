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
}
