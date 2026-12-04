using System.IO;
using System.Text.Json;

namespace NodeDir.Desktop;

internal sealed record WatchFolderPlaceholderPreferences(string WatchFolderPlaceholders = WorkflowRunner.DefaultWatchPlaceholders,
    int MaxDebugCacheMiB = 256)
{
    private static readonly string FilePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NodeDir", "preferences.json");

    public static WatchFolderPlaceholderPreferences Load(string? path = null)
    {
        try
        {
            var stored = JsonSerializer.Deserialize<WatchFolderPlaceholderPreferences>(File.ReadAllText(path ?? FilePath));
            return stored?.WatchFolderPlaceholders is { } value
                ? new(WatchWorkflow.NormalizePlaceholders(value), stored.MaxDebugCacheMiB > 0 ? stored.MaxDebugCacheMiB : 256) : new();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return new();
        }
    }

    public void Save(string? path = null)
    {
        var destination = path ?? FilePath;
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        Core.ProjectFile.WriteAtomically(destination, JsonSerializer.Serialize(this));
    }
}
