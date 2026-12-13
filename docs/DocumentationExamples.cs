using System.IO;
using System.Text.Json;

namespace NodeDir.Desktop;

internal sealed class DocumentationExamples
{
    internal static DocumentationExamples Bundled { get; } = new();
    internal Dictionary<string, Entry> ById { get; } = new(StringComparer.Ordinal);

    internal sealed record Info(string Description, string Url, string? Setup = null, string? ExpectedOutput = null,
        string? Composition = null, string? WindowsTool = null, string[]? Warnings = null);
    internal sealed record Entry(Info Metadata, byte[] Bytes);

    private DocumentationExamples()
    {
        using var nodes = Load("nodes.json");
        foreach (var fixture in nodes.RootElement.EnumerateObject())
        {
            var detail = fixture.Value;
            Add(fixture.Name, detail.GetProperty("document").GetRawText(), detail.GetProperty("description").GetString()!,
                composition: detail.GetProperty("example").GetString());
        }
        Alias(NodePaletteCatalog.ForEachFile, "for-each-in");
        Alias(NodePaletteCatalog.ForLoop, "for-loop-in");

        AddStandalone(NodePaletteCatalog.ForEachGroup, "for-each-group.ndir",
            "Create example-data/note.txt and example-data/second.txt. Group wraps both in Packet. " +
            "The loop runs once for the group and returns Packet with both unchanged files.");

        AddStandalone("typed", "typed.ndir", "Doubles the saved Batch Count input and returns a named String.");
    }

    private void Alias(string id, string original)
    {
        var entry = ById[original];
        ById.Add(id, entry with { Metadata = entry.Metadata with { Url = ExampleUrl(id) } });
    }

    private void Add(string id, string document, string description, string? setup = null, string? expected = null,
        string? composition = null, string? tool = null, string[]? warnings = null) => ById.Add(id,
        new(new(description, ExampleUrl(id), setup, expected, composition, tool, warnings), System.Text.Encoding.UTF8.GetBytes(document)));

    private static string ExampleUrl(string id) => "/examples/" + Uri.EscapeDataString(id) + ".ndir";

    private void AddStandalone(string id, string name, string description)
    {
        using var source = Open(name);
        using var bytes = new MemoryStream();
        source.CopyTo(bytes);
        ById.Add(id, new(new(description, ExampleUrl(id)), bytes.ToArray()));
    }

    private static JsonDocument Load(string name)
    {
        using var stream = Open(name);
        return JsonDocument.Parse(stream);
    }

    private static Stream Open(string name) =>
        typeof(DocumentationExamples).Assembly.GetManifestResourceStream("NodeDir.Documentation.Examples." + name)
        ?? throw new InvalidDataException($"The bundled documentation fixture '{name}' is missing.");

}
