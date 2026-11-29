namespace NodeDir.Core;

public enum PortType { Files, String, Number, Boolean }

public sealed record NodeParameter(string Id, string Label, PortType Type, string DefaultValue,
    bool IsFolder = false, bool Connectable = true, string? SuggestionSourceId = null,
    bool AcceptsSeries = false, IReadOnlyList<string>? Choices = null, string? TypeSelector = null, bool Optional = false);

public sealed record NodeDefinition(string Id, string Name, string Description,
    PortType? FileInputType, PortType? OutputType, IReadOnlyList<NodeParameter> Parameters,
    Func<NodeContext, NodeResult> Evaluate, bool HasEffects = false, IReadOnlyList<GraphPort>? ExtraOutputs = null,
    GraphPort? PrimaryOutput = null, IReadOnlyList<GraphPort>? ExtraInputs = null, string FileInputLabel = "Files in")
{
    public const string FilesPort = "files";
    public bool HasFileInput => FileInputType == PortType.Files;
    public bool HasVariableOutput => OutputType is null;
    public string OutputId => PrimaryOutput?.Id ?? (OutputType == PortType.Files ? FilesPort : "value");
}
