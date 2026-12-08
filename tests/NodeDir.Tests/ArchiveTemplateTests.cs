using NodeDir.Core;

namespace NodeDir.Tests;

public sealed class ArchiveTemplateTests
{
    [RarFact]
    public void RarRoundTripKeepsBothFilesWithTheSameBasename()
    {
        var rar = RunToolNode.ResolveExecutable("rar.exe");
        var folder = Directory.CreateTempSubdirectory("ndir rar round trip ");
        try
        {
            var first = Path.Combine(folder.CreateSubdirectory("first input").FullName, "same.txt");
            var second = Path.Combine(folder.CreateSubdirectory("second input").FullName, "same.txt");
            byte[] firstBytes = [0, 1, 255];
            byte[] secondBytes = [0, 2, 254];
            File.WriteAllBytes(first, firstBytes);
            File.WriteAllBytes(second, secondBytes);
            var archive = Path.Combine(folder.CreateSubdirectory("archives").FullName, "sample.rar");
            var output = Path.Combine(folder.FullName, "new extraction folder");
            var pack = SubnetTemplate.Instantiate("template:rar");
            pack.Parameters["destination"] = archive;
            var extract = SubnetTemplate.Instantiate("template:unrar");
            extract.Parameters["destination"] = "new extraction folder";
            var graph = new GraphData([
                SelectFolder("first input"), SelectFolder("second input"),
                new("file-set-operations", 0, 0, new()), pack, extract],
                [new(0, 2, "files", "files"), new(1, 2, "files", "files-b"),
                    new(2, 3, "files", "source"), new(3, 4, "result", "source")]);
            var projectPath = Path.Combine(folder.FullName, "round trip.ndir");
            ProjectFile.Save(projectPath, graph, new(), folder.FullName);
            var project = ProjectFile.Load(projectPath);
            var approval = new RunToolAuthorization([rar]);

            var results = WorkflowRunner.Run(project.Graph, project.Folder, project.Folder, runTool: approval);

            Assert.Equal([archive], results[3].Ports["result"].Files);
            var files = results[4].Ports["result"].Files;
            Assert.Equal(2, files.Count);
            Assert.Equal(Directory.GetFileSystemEntries(output).Order(), files.Order());
            Assert.All(files, file => Assert.False(File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint)));
            Assert.Equal(new[] { Convert.ToHexString(firstBytes), Convert.ToHexString(secondBytes) },
                files.Select(file => Convert.ToHexString(File.ReadAllBytes(file))).Order());
            Assert.Equal(firstBytes, File.ReadAllBytes(first));
            Assert.Equal(secondBytes, File.ReadAllBytes(second));

            // Run Unrar by itself so the second check actually receives the existing archive.
            var archiveBytes = File.ReadAllBytes(archive);
            var extractedBytes = files.Select(File.ReadAllBytes).ToArray();
            var repeat = new GraphData([SelectFolder("archives"), extract], [new(0, 1, "files", "source")]);
            var repeated = WorkflowRunner.Run(repeat, folder.FullName, folder.FullName, runTool: approval)[1];
            Assert.Empty(repeated.Ports["result"].Files);
            Assert.Equal(files.Order(), Directory.GetFileSystemEntries(output).Order());
            for (var i = 0; i < files.Count; i++)
                Assert.Equal(extractedBytes[i], File.ReadAllBytes(files[i]));
            Assert.Equal(archiveBytes, File.ReadAllBytes(archive));
        }
        finally { folder.Delete(recursive: true); }
    }

    private static SavedNode SelectFolder(string folder) => new("goto", 0, 0, new() { ["value"] = folder });

    public sealed class RarFactAttribute : FactAttribute
    {
        public RarFactAttribute()
        {
            if (!OperatingSystem.IsWindows())
                Skip = "NodeDir Run Tool requires Windows.";
            else
            {
                try { _ = RunToolNode.ResolveExecutable("rar.exe"); }
                catch (IOException) { Skip = "Put a trusted rar.exe on PATH to exercise the archive templates."; }
            }
        }
    }
}
