using System.Runtime.InteropServices;
using System.Text;
using NodeDir.Core;

namespace NodeDir.Tests;

public sealed class FileCopyTests
{
    [Fact]
    public void CopyDoesNotTreatDosAliasesAsLiteralNames()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var sandbox = Directory.CreateTempSubdirectory("nodedir-copy-");
        try
        {
            var destination = sandbox.CreateSubdirectory("out");
            var original = Path.Combine(destination.FullName, "Long Ordinary Filename.txt");
            File.WriteAllText(original, "sentinel");
            var shortPath = new StringBuilder(32768);
            Assert.NotEqual(0u, GetShortPathName(original, shortPath, (uint)shortPath.Capacity));
            var name = Path.GetFileName(shortPath.ToString());
            if (name == Path.GetFileName(original))
                return; // 8.3 generation may be disabled on the volume.
            var alias = Path.Combine(destination.FullName, name);
            var literal = Path.Combine(sandbox.FullName, name);
            File.WriteAllText(literal, "source");
            Assert.Equal("sentinel", File.ReadAllText(alias));

            var other = Path.Combine(sandbox.FullName, "absent");
            foreach (var (source, target) in new[] { (alias, other), (literal, destination.FullName) })
                foreach (var reservations in new PathReservations?[] { new(), null })
                {
                    var result = FileCopy.Process([source], target, reservations, default, null, sandbox.FullName,
                        captureProvenance: true, renameOnCollision: true);
                    Assert.Empty(result.Files);
                    Assert.Contains("short-name alias", Assert.Single(result.Notices).Reason);
                }
            Assert.False(Directory.Exists(other));
            Assert.Equal([original], Directory.GetFileSystemEntries(destination.FullName));
            Assert.Equal("sentinel", File.ReadAllText(original));
            Assert.Equal("source", File.ReadAllText(literal));
        }
        finally { sandbox.Delete(recursive: true); }
    }

    [DllImport("kernel32.dll", EntryPoint = "GetShortPathNameW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetShortPathName(string longPath, StringBuilder shortPath, uint capacity);

    [Fact]
    public void MovePreflightDoesNotCopyATildeSourceThatRemoveStillRejects()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var sandbox = Directory.CreateTempSubdirectory("nodedir-copy-");
        try
        {
            var source = Path.Combine(sandbox.FullName, "draft~final.txt");
            var destination = Path.Combine(sandbox.FullName, "out");
            File.WriteAllText(source, "source");
            foreach (var reservations in new PathReservations?[] { new(), null })
            {
                var result = FileCopy.Process([source], destination, reservations, default, null, sandbox.FullName,
                    captureProvenance: true, renameOnCollision: true, requireWritableSource: true);
                Assert.Empty(result.Files);
                Assert.Contains("ordinary file name", Assert.Single(result.Notices).Reason);
                Assert.False(Directory.Exists(destination));
            }
            Assert.Equal("source", File.ReadAllText(source));
        }
        finally { sandbox.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PreserveRelativePathsWillNotInferAnUnknownOrOutsideRoot(bool outside)
    {
        var sandbox = Directory.CreateTempSubdirectory();
        try
        {
            var original = Path.Combine(sandbox.FullName, "source.txt");
            File.WriteAllText(original, "keep source");
            var destination = Path.Combine(sandbox.FullName, "out");
            var root = outside ? Path.Combine(sandbox.FullName, "other") : null;
            foreach (var reservations in new PathReservations?[] { new(), null })
            {
                var result = FileCopy.Process([original], destination, reservations, default, null, sandbox.FullName,
                    preserveRelativePaths: true, sourceRoots: [root]);
                Assert.Empty(result.Files);
                var error = Assert.Single(result.Notices);
                Assert.False(error.Skipped);
                Assert.Contains(outside ? "no safe relative path" : "needs a source folder", error.Reason);
                Assert.False(Directory.Exists(destination));
                Assert.Equal("keep source", File.ReadAllText(original));
            }
        }
        finally { sandbox.Delete(recursive: true); }
    }

    [Fact]
    public void PreviewDoesNotPlanAFileWhereAnEarlierCopyNeedsAFolder()
    {
        var sandbox = Directory.CreateTempSubdirectory("nodedir-copy-");
        try
        {
            var leaf = Path.Combine(sandbox.FullName, "leaf.txt");
            var other = Path.Combine(sandbox.FullName, "occupied.txt");
            var destination = Path.Combine(sandbox.FullName, "out");
            var nested = Path.Combine(destination, "occupied.txt");
            var planned = new PathReservations();
            Assert.Single(FileCopy.Plan([leaf], nested, planned, default).Files);
            var second = FileCopy.Plan([other], destination, planned, default);
            Assert.Empty(second.Files);
            Assert.True(Assert.Single(second.Notices).Skipped);
            Assert.False(Directory.Exists(destination));
        }
        finally { sandbox.Delete(recursive: true); }
    }

    [Fact]
    public void WindowsCopyPreservesMarkOfTheWeb()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var sandbox = Directory.CreateTempSubdirectory("nodedir-copy-");
        try
        {
            var source = Path.Combine(sandbox.FullName, "file.txt");
            var destination = Path.Combine(sandbox.FullName, "out");
            File.WriteAllText(source, "original");
            using (var zone = File.Create(source + ":Zone.Identifier"))
                zone.Write("[ZoneTransfer]\r\nZoneId=3\r\n"u8);

            var copied = Assert.Single(FileCopy.Execute([source], destination, default).Files);

            using var copiedZone = File.OpenRead(copied + ":Zone.Identifier");
            using var reader = new StreamReader(copiedZone);
            Assert.Contains("ZoneId=3", reader.ReadToEnd());
        }
        finally { sandbox.Delete(recursive: true); }
    }

    [Fact]
    public void PreviewRejectsADestinationBelowAnExistingFile()
    {
        var sandbox = Directory.CreateTempSubdirectory("nodedir-copy-");
        try
        {
            var source = Path.Combine(sandbox.FullName, "photo.jpg");
            var obstacle = Path.Combine(sandbox.FullName, "occupied");
            File.WriteAllText(source, "source");
            File.WriteAllText(obstacle, "do not touch");
            var destination = Path.Combine(obstacle, "nested");

            var preview = FileCopy.Plan([source], destination, new PathReservations(), default);

            Assert.Empty(preview.Files);
            Assert.False(Assert.Single(preview.Notices).Skipped);
            Assert.Equal("do not touch", File.ReadAllText(obstacle));
        }
        finally { sandbox.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(@"Z:\out")]
    [InlineData(@"\\?\Z:\out")]
    [InlineData(@"Z:\OUT~1")]
    [InlineData(@"\OUT~1")]
    public void CopyRejectsMappedDrivesBeforeReadingEntries(string destination)
    {
        if (!OperatingSystem.IsWindows())
            return;
        var probe = new FileEntryKeys.FolderProbe(drive =>
        {
            Assert.Equal("Z:", drive);
            return @"\Device\Mup\fake-mapping";
        }, _ => throw new InvalidOperationException("Unexpected directory read."),
            _ => throw new InvalidOperationException("Unexpected link read."));

        foreach (var preview in new[] { true, false })
            AssertNetworkRejection(() => FileEntryKeys.GetCopyFolder(destination, @"Z:\base", preview, probe));
    }

    [Theory]
    [InlineData(@"\\nodedir.invalid\fixture")]
    [InlineData(@"Z:\folder")]
    public void CopyDoesNotFollowARemoteDirectoryLink(string target)
    {
        if (!OperatingSystem.IsWindows())
            return;
        const string link = @"C:\link";
        var probe = new FileEntryKeys.FolderProbe(drive => drive == "C:" ? @"\Device\HarddiskVolume1" : @"\Device\Mup\fake-mapping",
            path =>
            {
                Assert.Equal(link, path);
                return FileAttributes.Directory | FileAttributes.ReparsePoint;
            }, path =>
            {
                Assert.Equal(link, path);
                return target;
            });

        foreach (var preview in new[] { true, false })
            AssertNetworkRejection(() => FileEntryKeys.GetCopyFolder(link + @"\out", @"C:\", preview, probe));
    }

    private static void AssertNetworkRejection(Action action) => Assert.Equal(
        "Copy does not support network destinations. Choose a local folder.", Assert.Throws<IOException>(action).Message);

    [Fact]
    public void RunOutputsOnlySuccessfulCopiesAndContinuesAfterFailures()
    {
        var sandbox = Directory.CreateTempSubdirectory("nodedir-copy-");
        try
        {
            var source = Path.Combine(sandbox.FullName, "photo.jpg");
            var missing = Path.Combine(sandbox.FullName, "missing.jpg");
            var destination = Path.Combine(sandbox.FullName, "out");
            File.WriteAllText(source, "original");

            var run = FileCopy.Execute([missing, source, source], destination, default);

            var copied = Path.Combine(destination, "photo.jpg");
            Assert.Equal(copied, Assert.Single(run.Files));
            Assert.Collection(run.Notices, notice => Assert.False(notice.Skipped), notice => Assert.True(notice.Skipped));
            Assert.Equal("original", File.ReadAllText(copied));
            Assert.Equal("original", File.ReadAllText(source));
            Assert.Equal(copied, Assert.Single(Directory.EnumerateFiles(destination)));
        }
        finally { sandbox.Delete(recursive: true); }
    }
}
