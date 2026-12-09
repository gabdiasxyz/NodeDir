using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NodeDir.Desktop;

internal sealed record WatchFolderPlaceholderPreferences(string WatchFolderPlaceholders = WorkflowRunner.DefaultWatchPlaceholders,
    int MaxDebugCacheMiB = 256, int AutosaveDelaySeconds = 2, int AutoPreviewDelayMilliseconds = 420)
{
    internal static bool IsAutosaveDelayValid(int seconds) => seconds is >= 1 and <= 120;
    internal static bool IsAutoPreviewDelayValid(int milliseconds) => milliseconds is >= 100 and <= 5000;
    private static readonly string FilePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NodeDir", "preferences.json");
    private static readonly JsonSerializerOptions SaveOptions = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public static WatchFolderPlaceholderPreferences Load(string? path = null)
    {
        try
        {
            var stored = JsonSerializer.Deserialize<WatchFolderPlaceholderPreferences>(File.ReadAllText(path ?? FilePath));
            return stored is null ? new() : stored with
            {
                WatchFolderPlaceholders = WatchWorkflow.NormalizePlaceholders(stored.WatchFolderPlaceholders ?? WorkflowRunner.DefaultWatchPlaceholders),
                MaxDebugCacheMiB = stored.MaxDebugCacheMiB > 0 ? stored.MaxDebugCacheMiB : 256,
                AutosaveDelaySeconds = IsAutosaveDelayValid(stored.AutosaveDelaySeconds) ? stored.AutosaveDelaySeconds : 2,
                AutoPreviewDelayMilliseconds = IsAutoPreviewDelayValid(stored.AutoPreviewDelayMilliseconds) ? stored.AutoPreviewDelayMilliseconds : 420
            };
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
        var placeholders = WatchWorkflow.NormalizePlaceholders(WatchFolderPlaceholders);
        var stored = new
        {
            WatchFolderPlaceholders = placeholders == WorkflowRunner.DefaultWatchPlaceholders ? null : placeholders,
            MaxDebugCacheMiB,
            AutosaveDelaySeconds,
            AutoPreviewDelayMilliseconds
        };
        Core.ProjectFile.WriteAtomically(destination, JsonSerializer.Serialize(stored, SaveOptions));
    }
}
