using System.ComponentModel;
using System.Windows;
using NodeDir.Core;

namespace NodeDir.Desktop;

// Names used by the starter graph and existing callers. The registry accepts any registered ID.
public static class NodeKind
{
    public const string GoTo = "goto", Scan = "scan", Sort = "sort", GroupRange = "group-range",
        Variable = "variable", Copy = "copy", Rename = "rename", RunQueue = "run-queue";
}

public sealed class NodeCard : INotifyPropertyChanged
{
    private PortType _variableType = PortType.String;
    private readonly Dictionary<string, NodeField> _fields;

    public NodeCard(NodeDefinition definition)
    {
        Definition = definition;
        Input = new(this, NodeDefinition.FilesPort, definition.FileInputType ?? PortType.Files);
        Output = new(this, definition.OutputId, definition.OutputType ?? PortType.String, IsOutput: true);
        Fields = definition.Parameters.Select(parameter => new NodeField(this, parameter)).ToArray();
        _fields = Fields.ToDictionary(field => field.Definition.Id);
    }

    public NodeDefinition Definition { get; }
    public bool IsVariable => Definition.HasVariableOutput;
    public bool HasFileInput => Definition.HasFileInput;
    public IReadOnlyList<NodeField> Fields { get; }
    public static IReadOnlyList<PortType> VariableTypes { get; } = [PortType.String, PortType.Integer, PortType.Boolean];
    public PortType VariableType
    {
        get => _variableType;
        set
        {
            if (!VariableTypes.Contains(value) || _variableType == value)
                return;
            _variableType = value;
            PropertyChanged?.Invoke(this, new(nameof(VariableType)));
            Output.NotifyTypeChanged();
        }
    }
    public Point Location { get; set; }
    public NodePort Input { get; }
    public NodePort Output { get; }
    public event PropertyChangedEventHandler? PropertyChanged;

    public NodePort? InputPort(string id) => id == NodeDefinition.FilesPort && HasFileInput ? Input
        : _fields.GetValueOrDefault(id) is { Definition.Connectable: true } field ? field.Port : null;
    internal Dictionary<string, string> CaptureParameters() => Fields.ToDictionary(field => field.Definition.Id, field => field.Value);
    internal void SetParameters(IReadOnlyDictionary<string, string> values)
    {
        foreach (var (id, value) in values)
            _fields[id].Value = value;
    }

    // Convenience accessors for callers of the existing model; the editor and serializer use Fields.
    public string Value { get => _fields["value"].Value; set => _fields["value"].Value = value; }
    public string End { get => _fields["end"].Value; set => _fields["end"].Value = value; }
    public string Replacement { get => _fields["replacement"].Value; set => _fields["replacement"].Value = value; }
    public bool Descending { get => _fields["descending"].Checked; set => _fields["descending"].Checked = value; }
    public NodePort ValuePort => _fields["value"].Port;
    public NodePort EndPort => _fields["end"].Port;
    public NodePort ReplacementPort => _fields["replacement"].Port;
    public NodePort DescendingPort => _fields["descending"].Port;
}

public sealed class NodeField(NodeCard node, NodeParameter definition) : INotifyPropertyChanged
{
    private string _value = definition.DefaultValue;
    public NodeParameter Definition { get; } = definition;
    public Func<string, Task<IReadOnlyList<string>>>? SuggestionSource { get; } = ParameterSuggestionSources.Resolve(definition.SuggestionSourceId);
    public NodePort Port { get; } = new(node, definition.Id, definition.Type);
    public bool IsBoolean => Definition.Type == PortType.Boolean;
    public string Value
    {
        get => _value;
        set
        {
            if (_value == value)
                return;
            _value = value;
            PropertyChanged?.Invoke(this, new(nameof(Value)));
            PropertyChanged?.Invoke(this, new(nameof(Checked)));
        }
    }
    public bool Checked { get => Value == "true"; set => Value = value ? "true" : "false"; }
    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed class NodePort(NodeCard node, string id, PortType type, bool IsOutput = false) : INotifyPropertyChanged
{
    private Point _anchor;
    public NodeCard Node { get; } = node;
    public string Id { get; } = id;
    public bool IsOutput { get; } = IsOutput;
    public PortType Type => IsOutput && Node.IsVariable ? Node.VariableType : type;
    public bool IsEditable { get; private set; } = true;

    internal void NotifyTypeChanged() => PropertyChanged?.Invoke(this, new(nameof(Type)));

    internal void SetConnected(bool connected)
    {
        if (IsEditable == !connected)
            return;
        IsEditable = !connected;
        PropertyChanged?.Invoke(this, new(nameof(IsEditable)));
    }
    public event PropertyChangedEventHandler? PropertyChanged;

    public Point Anchor
    {
        get => _anchor;
        set
        {
            if (_anchor == value)
                return;
            _anchor = value;
            PropertyChanged?.Invoke(this, new(nameof(Anchor)));
        }
    }
}
public sealed record NodeLink(NodePort From, NodePort To);
