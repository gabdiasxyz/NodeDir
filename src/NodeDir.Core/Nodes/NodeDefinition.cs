using System.Text.Json.Serialization;

namespace NodeDir.Core;

public enum PortType { Files, String, Number, Boolean, FileGroups, IterationFailures }

internal static class PortTypes
{
    public static bool IsFileFlow(this PortType type) => type is PortType.Files or PortType.FileGroups;
}

public sealed record NodeParameter(string Id, string Label, PortType Type, string DefaultValue,
    bool IsFolder = false, bool Connectable = true, string? SuggestionSourceId = null,
    bool AcceptsSeries = false, IReadOnlyList<string>? Choices = null, string? TypeSelector = null, bool Optional = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    bool AcceptsAnyValueType = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    bool Multiline = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    bool IsExecutable = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    bool IsZipPath = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    bool IsFilePath = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    bool LiteralPath = false)
{
    internal bool IsProjectPath => IsFolder || IsZipPath || IsFilePath;

    public bool AcceptsChoiceValue(string value) => Choices is null || ChoiceIndex(value) >= 0;

    public int ChoiceIndex(string value)
    {
        if (Choices is not { } choices)
            return -1;
        if (Type == PortType.Number)
            return TypedValue.TryIndex(value, out var index) && index < choices.Count ? index : -1;
        for (var i = 0; i < choices.Count; i++)
            if (choices[i] == value)
                return i;
        return -1;
    }

    public string ChoiceValue(int index) => Type == PortType.Number
        ? index.ToString(System.Globalization.CultureInfo.InvariantCulture) : Choices![index];
}

public sealed record NodeDefinition(string Id, string Name, string Description,
    PortType? FileInputType, PortType? OutputType, IReadOnlyList<NodeParameter> Parameters,
    Func<NodeContext, NodeResult> Evaluate, bool HasEffects = false, IReadOnlyList<GraphPort>? ExtraOutputs = null,
    GraphPort? PrimaryOutput = null, IReadOnlyList<GraphPort>? ExtraInputs = null, string FileInputLabel = "Files in",
    GraphPort? PrimaryInput = null, bool MergeInactiveSelections = false)
{
    internal Func<IReadOnlyDictionary<string, string>, string[]>? ReferencedInputs { get; init; }
    internal Func<SavedNode, IEnumerable<NodeParameter>>? AdditionalParameters { get; init; }
    internal bool DynamicParametersAfterFields { get; init; }
    internal bool PrimaryOutputIsAbsolutePath { get; init; }
    internal bool PreviewOnlyParameters { get; init; }
    internal bool ReadsInputTypesOnly { get; init; }
    internal bool GatesOutputsByResult { get; init; }
    internal bool ForwardsInput { get; init; }
    internal bool ReportsNotice { get; init; }
    internal IReadOnlySet<string>? FileRowTemplates { get; init; }
    internal IReadOnlySet<string>? RowSequenceExpressions { get; init; }

    public const string FilesPort = "files";
    public const string FileGroupsPort = "groups";
    public bool HasFileInput => FileInputType == PortType.Files;
    internal string InputId => PrimaryInput?.Id ?? (FileInputType == PortType.FileGroups ? FileGroupsPort : FilesPort);
    public bool HasVariableOutput => OutputType is null;
    public string OutputId => PrimaryOutput?.Id ?? (OutputType switch
    {
        PortType.Files => FilesPort,
        PortType.FileGroups => FileGroupsPort,
        _ => "value"
    });
}
