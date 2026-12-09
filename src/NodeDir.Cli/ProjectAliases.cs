using System.Text.Json;
using NodeDir.Core;

internal static class ProjectAliases
{
    private static readonly StringComparer AliasNames = StringComparer.OrdinalIgnoreCase;
    private static readonly StringComparer Paths = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal static bool IsProjectPath(string value) =>
        string.Equals(Path.GetExtension(value), ".ndir", StringComparison.OrdinalIgnoreCase);

    internal static bool IsAlias(string value) => value.Length is > 0 and <= 64 && char.IsAsciiLetterOrDigit(value[0]) &&
        value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    internal static void Register(string path, string alias)
    {
        path = Path.GetFullPath(path);
        Access(index =>
        {
            var (_, _, _, previous) = ProjectFile.LoadWithAlias(path);
            if (index.Paths.TryGetValue(alias, out var existing) && !Paths.Equals(existing, path) &&
                AliasNames.Equals(ProjectFile.ReadAlias(existing), alias))
                throw new IOException($"Alias '{alias}' is already registered for '{existing}'.");

            // Publish the locator before the project grants the alias. If writing the project fails,
            // this locator alone cannot authorize a lookup and can be reused on the next registration.
            index.Paths[alias] = path;
            index.Save();
            ProjectFile.SetAlias(path, alias, previous);
            return true;
        });
    }

    internal static string Remove(string reference) => Access(index =>
    {
        var path = IsProjectPath(reference) ? Path.GetFullPath(reference) : index.GetPath(reference);
        var alias = ProjectFile.ReadAlias(path);
        if (!IsProjectPath(reference) && !AliasNames.Equals(reference, alias))
            throw index.Forget(reference);
        if (alias is null)
            throw new IOException($"Project '{path}' has no alias.");
        ProjectFile.SetAlias(path, null, alias);
        if (index.Paths.TryGetValue(alias, out var registered) && Paths.Equals(registered, path))
        {
            index.Paths.Remove(alias);
            index.Save();
        }
        return alias;
    });

    internal static (GraphData Graph, string Folder) Load(string alias) => Access(index =>
    {
        var path = index.GetPath(alias);
        try
        {
            var (graph, _, folder, storedAlias) = ProjectFile.LoadWithAlias(path);
            if (!AliasNames.Equals(alias, storedAlias))
                throw index.Forget(alias);
            return (graph, folder);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            throw index.Forget(alias);
        }
    });

    private static T Access<T>(Func<Index, T> action)
    {
        var folder = Environment.GetEnvironmentVariable("NODEDIR_CLI_HOME");
        if (string.IsNullOrWhiteSpace(folder))
            folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NodeDir");
        var path = Path.GetFullPath(Path.Combine(folder, "aliases.json"));
        T result = default!;
        ProjectFile.WithWriteLock(path, () => result = action(new Index(path)));
        return result;
    }

    private sealed class Index(string path)
    {
        internal Dictionary<string, string> Paths { get; } = Read(path);

        internal string GetPath(string alias) => Paths.TryGetValue(alias, out var project) ? project :
            throw new IOException($"Alias '{alias}' is not registered.");

        internal IOException Forget(string alias)
        {
            Paths.Remove(alias);
            Save();
            return new IOException($"Alias '{alias}' no longer points to a project with that alias.");
        }

        internal void Save()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            ProjectFile.WriteAtomically(path, JsonSerializer.Serialize(Paths));
        }

        private static Dictionary<string, string> Read(string path)
        {
            try
            {
                var location = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path));
                if (location is null || location.Any(entry => !IsAlias(entry.Key) || entry.Value is null ||
                        !Path.IsPathFullyQualified(entry.Value) || !IsProjectPath(entry.Value)))
                    throw new InvalidDataException("Invalid NodeDir alias index.");
                return new(location, AliasNames);
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                return new(AliasNames);
            }
        }
    }
}
