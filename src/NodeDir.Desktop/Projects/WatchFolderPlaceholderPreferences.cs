using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NodeDir.Desktop;

internal sealed record WatchFolderPlaceholderPreferences(string WatchFolderPlaceholders = WorkflowRunner.DefaultWatchPlaceholders,
    int MaxDebugCacheMiB = 256, int AutosaveDelaySeconds = 2, int AutoPreviewDelayMilliseconds = 420,
    [property: JsonConverter(typeof(WatchFolderPlaceholderPreferences.StoredVisualSchemeConverter))] VisualScheme? VisualScheme = null)
{
    internal static bool IsAutosaveDelayValid(int seconds) => seconds is >= 1 and <= 120;
    internal static bool IsAutoPreviewDelayValid(int milliseconds) => milliseconds is >= 100 and <= 5000;
    private static readonly string FilePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NodeDir", "preferences.json");
    private static readonly JsonSerializerOptions SaveOptions = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public static WatchFolderPlaceholderPreferences Load(string? path = null)
    {
        try { return Read(path ?? FilePath) ?? new(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { return new(); }
    }

    private static WatchFolderPlaceholderPreferences? Read(string path)
    {
        try
        {
            using var reader = new StreamReader(File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete));
            var stored = JsonSerializer.Deserialize<WatchFolderPlaceholderPreferences>(reader.ReadToEnd());
            return stored is null ? new() : stored with
            {
                WatchFolderPlaceholders = WatchWorkflow.NormalizePlaceholders(stored.WatchFolderPlaceholders ?? WorkflowRunner.DefaultWatchPlaceholders),
                MaxDebugCacheMiB = stored.MaxDebugCacheMiB > 0 ? stored.MaxDebugCacheMiB : 256,
                AutosaveDelaySeconds = IsAutosaveDelayValid(stored.AutosaveDelaySeconds) ? stored.AutosaveDelaySeconds : 2,
                AutoPreviewDelayMilliseconds = IsAutoPreviewDelayValid(stored.AutoPreviewDelayMilliseconds) ? stored.AutoPreviewDelayMilliseconds : 420,
                VisualScheme = stored.VisualScheme?.Normalize()
            };
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
        catch (JsonException) { return new(); }
    }

    internal void SaveVisualScheme(string? path, VisualScheme? scheme) =>
        Update(path, latest => latest with { VisualScheme = scheme });

    internal void SaveOperationalChanges(string? path, WatchFolderPlaceholderPreferences edited) =>
        Update(path, latest => latest with
        {
            WatchFolderPlaceholders = edited.WatchFolderPlaceholders != WatchFolderPlaceholders
                ? edited.WatchFolderPlaceholders : latest.WatchFolderPlaceholders,
            MaxDebugCacheMiB = edited.MaxDebugCacheMiB != MaxDebugCacheMiB ? edited.MaxDebugCacheMiB : latest.MaxDebugCacheMiB,
            AutosaveDelaySeconds = edited.AutosaveDelaySeconds != AutosaveDelaySeconds ? edited.AutosaveDelaySeconds : latest.AutosaveDelaySeconds,
            AutoPreviewDelayMilliseconds = edited.AutoPreviewDelayMilliseconds != AutoPreviewDelayMilliseconds
                ? edited.AutoPreviewDelayMilliseconds : latest.AutoPreviewDelayMilliseconds
        });

    public void Save(string? path = null) => WithWriteLock(path, Write);

    private void Update(string? path, Func<WatchFolderPlaceholderPreferences, WatchFolderPlaceholderPreferences> merge) =>
        // Start from the window's snapshot only if there is no file yet.
        WithWriteLock(path, destination => merge(Read(destination) ?? this).Write(destination));

    private static void WithWriteLock(string? path, Action<string> write)
    {
        var destination = Path.GetFullPath(path ?? FilePath);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        // A sibling lock inherits the profile directory's permissions for both normal and elevated editors.
        // Keep it on disk: removing the lock name could let two writers lock different files.
        using var held = AcquireWriteLock(destination + ".lock");
        write(destination);
    }

    private static FileStream AcquireWriteLock(string path)
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            try { return File.Open(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33) // Windows sharing or lock violation.
            {
                if (elapsed.Elapsed >= TimeSpan.FromSeconds(2))
                    throw new IOException("Preferences are busy in another editor. Try saving again.", error);
                Thread.Sleep(25);
            }
        }
    }

    private void Write(string destination)
    {
        var placeholders = WatchWorkflow.NormalizePlaceholders(WatchFolderPlaceholders);
        var stored = new
        {
            WatchFolderPlaceholders = placeholders == WorkflowRunner.DefaultWatchPlaceholders ? null : placeholders,
            MaxDebugCacheMiB,
            AutosaveDelaySeconds,
            AutoPreviewDelayMilliseconds,
            VisualScheme
        };
        Core.ProjectFile.WriteAtomically(destination, JsonSerializer.Serialize(stored, SaveOptions));
    }

    private sealed class StoredVisualSchemeConverter : JsonConverter<VisualScheme>
    {
        public override VisualScheme? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            // Consume the complete value before handling type errors; the containing preferences remain readable.
            using var value = JsonDocument.ParseValue(ref reader);
            try { return value.RootElement.Deserialize<VisualScheme>(options); }
            catch (JsonException) { return null; }
        }

        public override void Write(Utf8JsonWriter writer, VisualScheme value, JsonSerializerOptions options) =>
            JsonSerializer.Serialize(writer, value, options);
    }
}
