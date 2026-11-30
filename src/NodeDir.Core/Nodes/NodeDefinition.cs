namespace NodeDir.Core;

public enum PortType { Files, String, Number, Boolean, FileGroups }

internal static class PortTypes
{
    public static bool IsFileFlow(this PortType type) => type is PortType.Files or PortType.FileGroups;
}

public sealed record NodeParameter(string Id, string Label, PortType Type, string DefaultValue,
    bool IsFolder = false, bool Connectable = true, string? SuggestionSourceId = null,
    bool AcceptsSeries = false, IReadOnlyList<string>? Choices = null, string? TypeSelector = null, bool Optional = false);

public sealed record NodeDefinition(string Id, string Name, string Description,
    PortType? FileInputType, PortType? OutputType, IReadOnlyList<NodeParameter> Parameters,
    Func<NodeContext, NodeResult> Evaluate, bool HasEffects = false, IReadOnlyList<GraphPort>? ExtraOutputs = null,
    GraphPort? PrimaryOutput = null, IReadOnlyList<GraphPort>? ExtraInputs = null, string FileInputLabel = "Files in")
{
    public const string FilesPort = "files";
    public const string FileGroupsPort = "groups";
    public bool HasFileInput => FileInputType == PortType.Files;
    internal string InputId => FileInputType == PortType.FileGroups ? FileGroupsPort : FilesPort;
    public bool HasVariableOutput => OutputType is null;
    public string OutputId => PrimaryOutput?.Id ?? (OutputType switch
    {
        PortType.Files => FilesPort,
        PortType.FileGroups => FileGroupsPort,
        _ => "value"
    });
}
