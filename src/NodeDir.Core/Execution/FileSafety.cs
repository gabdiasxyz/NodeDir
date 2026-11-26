using System.Text.RegularExpressions;

namespace NodeDir.Core;

internal static class FileSafety
{
    private static readonly Regex DeviceName = new(@"\A(?:CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|(?:COM|LPT)[1-9¹²³])\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static bool IsValidFilename(string filename) => filename.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
        filename is not ("." or "..") && (!OperatingSystem.IsWindows() ||
        (!filename.EndsWith('.') && !filename.EndsWith(' ') && !DeviceName.IsMatch(filename.Split('.')[0].TrimEnd())));

    internal static FileAttributes? ReadAttributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    internal static bool IsFileError(Exception error) => error is IOException or UnauthorizedAccessException or
        ArgumentException or NotSupportedException or System.Security.SecurityException;

    private static bool IsCollision(IOException error) => error.HResult is unchecked((int)0x80070050) or unchecked((int)0x800700B7);

    internal static bool TryMoveWithoutOverwrite(string source, string destination)
    {
        try { File.Move(source, destination, overwrite: false); return true; }
        catch (IOException error) when (IsCollision(error) || ReadAttributes(destination) is not null) { return false; }
        catch (UnauthorizedAccessException) when (ReadAttributes(destination) is not null) { return false; }
    }
}
