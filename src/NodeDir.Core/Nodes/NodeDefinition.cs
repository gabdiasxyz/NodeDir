namespace NodeDir.Core;

public enum PortType { Files, String, Integer, Boolean }

public sealed record NodeParameter(string Id, string Label, PortType Type, string DefaultValue,
    bool IsFolder = false, bool Connectable = true, string? SuggestionSourceId = null);

public sealed record NodeDefinition(string Id, string LegacyKind, string Name, string Icon, string Description,
    PortType? FileInputType, PortType? OutputType, IReadOnlyList<NodeParameter> Parameters,
    Func<NodeContext, NodeResult> Evaluate, bool HasEffects = false)
{
    public const string FilesPort = "files";
    public bool HasFileInput => FileInputType == PortType.Files;
    public bool HasVariableOutput => OutputType is null;
    public string OutputId => OutputType == PortType.Files ? FilesPort : "value";
}
