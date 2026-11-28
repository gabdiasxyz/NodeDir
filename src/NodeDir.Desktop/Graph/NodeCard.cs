using System.ComponentModel;
using System.Windows;
using NodeDir.Core;

namespace NodeDir.Desktop;

// Names used by the starter graph and existing callers. The registry accepts any registered ID.
public static class NodeKind
{
    public const string GoTo = "goto", Scan = "scan", Sort = "sort", SelectRange = "select-range",
        Variable = "variable", Copy = "copy", Rename = "rename", RunQueue = "run-queue";
}

public sealed class NodeCard : INotifyPropertyChanged
{
    private PortType _variableType = PortType.String;
    private Dictionary<string, NodeField> _fields = new();

    internal NodeCard(SavedNode node, WorkflowGraph? network)
    {
        Definition = GraphPorts.Describe(node);
        Network = network;
        TemplateId = network is null ? null : node.TemplateId;
        Boundary = node.Port;
        _variableType = node.VariableType;
        ConfigurePorts(node);
        SetParameters(node.Parameters);
        EncodedFolderPath = node.EncodedFolderPath;
    }

    public NodeDefinition Definition { get; }
    public WorkflowGraph? Network { get; }
    public string? TemplateId { get; }
    public string IconId => TemplateId == SubnetTemplate.MoveTemplateId ? SubnetTemplate.MovePaletteId : Definition.Id;
    public BoundaryPort? Boundary { get; }
    internal bool EncodedFolderPath { get; set; }
    public bool IsVariable => Definition.HasVariableOutput;
    public bool HasFileInput => PlainInputs.Count > 0;
    public bool HasOutput => Outputs.Count > 0;
    public bool HasPortRow => HasFileInput || HasOutput;
    public IReadOnlyList<NodeField> Fields { get; private set; } = [];
    public IReadOnlyList<NodePort> Inputs { get; private set; } = [];
    public IReadOnlyList<NodePort> Outputs { get; private set; } = [];
    private IReadOnlyList<NodePort> PlainInputs { get; set; } = [];
    public IEnumerable<NodePort> ExtraInputs => PlainInputs.Skip(1);
    public IEnumerable<NodePort> ExtraOutputs => Outputs.Skip(1);
    public static IReadOnlyList<PortType> VariableTypes { get; } = [PortType.String, PortType.Integer, PortType.Boolean];
    public PortType VariableType
    {
        get => _variableType;
        set
        {
            if (!VariableTypes.Contains(value) || _variableType == value)
                return;
            _variableType = value;
            EncodedFolderPath = false;
            PropertyChanged?.Invoke(this, new(nameof(VariableType)));
            Output.NotifyTypeChanged();
        }
    }
    public Point Location { get; set; }
    public NodePort Input => PlainInputs.FirstOrDefault()!;
    public NodePort Output => Outputs.FirstOrDefault()!;
    public event PropertyChangedEventHandler? PropertyChanged;

    public NodePort? InputPort(string id) => Inputs.FirstOrDefault(p => p.Id == id);
    public NodePort? OutputPort(string id) => Outputs.FirstOrDefault(p => p.Id == id);

    internal void RefreshInterface()
    {
        var boundaries = Network!.Nodes.Where(n => n.Boundary is not null).Select(n => n.CaptureNode()).ToArray();
        ConfigurePorts(new(GraphPorts.Subnet, 0, 0, new(), Name: Definition.Name, Network: new(boundaries, [])));
        foreach (var property in new[] { nameof(Fields), nameof(Inputs), nameof(Outputs), nameof(Input), nameof(Output),
            nameof(ExtraInputs), nameof(ExtraOutputs), nameof(HasFileInput), nameof(HasOutput), nameof(HasPortRow) })
            PropertyChanged?.Invoke(this, new(property));
    }

    private void ConfigurePorts(SavedNode node)
    {
        Fields = GraphPorts.Describe(node).Parameters.Select(p =>
            _fields.GetValueOrDefault(p.Id) is { } old && old.Definition == p ? old : new NodeField(this, p)).ToArray();
        _fields = Fields.ToDictionary(f => f.Definition.Id);
        var inputs = GraphPorts.Inputs(node);
        PlainInputs = inputs.Where(p => p.Parameter is null).Select(p => Reuse(InputPort(p.Id), p, false)).ToArray();
        Inputs = [.. PlainInputs, .. Fields.Where(f => f.Definition.Connectable).Select(f => f.Port)];
        Outputs = GraphPorts.Outputs(node).Select(p => Reuse(OutputPort(p.Id), p, true)).ToArray();

        NodePort Reuse(NodePort? old, GraphPort p, bool output) => old is not null && old.Type == p.Type && old.Label == p.Label
            ? old : new(this, p.Id, p.Type, output, p.Label);
    }

    internal SavedNode CaptureNode() => new(Definition.Id, Location.X, Location.Y, CaptureParameters(), VariableType, EncodedFolderPath,
        Network is null ? null : Definition.Name, Network?.CaptureData(), Boundary, TemplateId);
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
    public string DisplayLabel => Definition.Label.ToUpperInvariant();
    public Func<string, Task<IReadOnlyList<string>>>? SuggestionSource { get; } = ParameterSuggestionSources.Resolve(definition.SuggestionSourceId);
    public NodePort Port { get; } = new(node, definition.Id, definition.Type, Label: definition.Label);
    public bool IsBoolean => Definition.Type == PortType.Boolean;
    public string Value
    {
        get => _value;
        set
        {
            if (_value == value)
                return;
            _value = value;
            if (node.IsVariable)
                node.EncodedFolderPath = false;
            PropertyChanged?.Invoke(this, new(nameof(Value)));
            PropertyChanged?.Invoke(this, new(nameof(Checked)));
        }
    }
    public bool Checked { get => Value == "true"; set => Value = value ? "true" : "false"; }
    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed class NodePort(NodeCard node, string id, PortType type, bool IsOutput = false, string Label = "") : INotifyPropertyChanged
{
    private Point _anchor;
    public NodeCard Node { get; } = node;
    public string Id { get; } = id;
    public bool IsOutput { get; } = IsOutput;
    public string Label { get; } = Label;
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
