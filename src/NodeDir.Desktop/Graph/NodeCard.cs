using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using NodeDir.Core;

namespace NodeDir.Desktop;

// Names used by the starter graph and existing callers. The registry accepts any registered ID.
public static class NodeKind
{
    public const string GoTo = "goto", WatchFolder = "watch-folder", FilterByExtension = "filter-by-extension", Sort = "sort", SelectRange = "select-range",
        Variable = "variable", Copy = "copy", Rename = "rename", RunQueue = "run-queue";
}

public sealed class NodeCard : INotifyPropertyChanged
{
    private const double DefaultWidth = 192, MaxWidth = 768;
    private double _committedWidth = DefaultWidth;
    private double? _widthPreview;
    private PortType _variableType = PortType.String;
    private Dictionary<string, NodeField> _fields = new();
    private readonly bool _hasConfigurablePorts;
    private bool _initialized;
    private readonly ObservableCollection<NodeField> _buildStringFields = [];

    internal NodeCard(SavedNode node, WorkflowGraph? network)
    {
        Definition = GraphPorts.Describe(node);
        if (node.Width is double width && double.IsFinite(width))
            _committedWidth = Math.Clamp(width, DefaultWidth, MaxWidth);
        Network = network;
        TemplateId = network is null ? null : node.TemplateId;
        Boundary = node.Port;
        LoopId = node.LoopId;
        _variableType = node.VariableType;
        _hasConfigurablePorts = HasDynamicInputs || Definition.Parameters.Any(p => p.TypeSelector is not null) ||
            Definition.PrimaryInput?.ResolveType is not null || Definition.PrimaryOutput?.ResolveType is not null || Definition.ExtraOutputs?.Any(p => p.ResolveType is not null) == true;
        ConfigurePorts(node);
        if (HasDynamicInputs)
            foreach (var field in Fields)
                _buildStringFields.Add(field);
        SetParameters(node.Parameters);
        EncodedFolderPath = node.EncodedFolderPath;
        _initialized = true;
    }

    internal Guid HistoryId { get; set; } = Guid.NewGuid();
    public NodeDefinition Definition { get; }
    public double Width => _widthPreview ?? _committedWidth;

    internal void PreviewWidth(double width)
    {
        if (double.IsFinite(width))
            SetWidthPreview(Math.Clamp(width, DefaultWidth, MaxWidth));
    }

    internal void CancelWidthPreview() => SetWidthPreview(null);

    internal bool CommitWidthPreview()
    {
        var changed = Width != _committedWidth;
        _committedWidth = Width;
        _widthPreview = null;
        return changed;
    }

    private void SetWidthPreview(double? width)
    {
        var before = Width;
        _widthPreview = width;
        if (Width != before)
            PropertyChanged?.Invoke(this, new(nameof(Width)));
    }

    public WorkflowGraph? Network { get; }
    public string? TemplateId { get; }
    public string IconId => SubnetTemplate.PaletteIconId(TemplateId) ?? Definition.Id;
    public BoundaryPort? Boundary { get; }
    internal Guid? LoopId { get; }
    internal bool EncodedFolderPath { get; set; }
    public bool IsVariable => Definition.HasVariableOutput;
    internal bool HasDynamicInputs => BuildStringNode.HasDynamicInputs(Definition.Id);
    public bool CanAddInput => HasDynamicInputs && BuildStringInputIndices().Count() < BuildStringNode.MaxInputs;
    private bool CanAddFirstInput => HasDynamicInputs && !BuildStringInputIndices().Any();
    public bool CanAddFirstInputAboveFields => Definition.Id == BuildStringNode.Id && CanAddFirstInput;
    public bool CanAddFirstInputBelowFields => Definition.Id == RunToolNode.Id && CanAddFirstInput;

    internal bool CanInsertInputAfter(NodeField? field) => field is null ? CanAddFirstInput :
        CanAddInput && field.IsBuildStringInput && _fields.GetValueOrDefault(field.Definition.Id) == field;

    internal void InsertInputAfter(NodeField? field)
    {
        if (!CanInsertInputAfter(field))
            return;
        var settings = CaptureNode();
        var order = BuildStringInputIndices().ToList();
        var used = order.ToHashSet();
        var next = 0;
        while (used.Contains(next))
            next++;
        BuildStringNode.AddInput(settings.Parameters, next);
        order.Insert(field is null ? 0 : order.IndexOf(BuildStringNode.InputIndex(field.Definition.Id)) + 1, next);
        RefreshBuildStringInputs(settings with { BuildStringInputOrder = BuildStringNode.ExplicitOrder(order.ToArray()) });
    }

    internal bool CanRemoveInput(NodeField field) => field.IsBuildStringInput && _fields.GetValueOrDefault(field.Definition.Id) == field;

    internal void RemoveInput(NodeField field)
    {
        if (!CanRemoveInput(field))
            return;
        var settings = CaptureNode();
        settings.Parameters.Remove(field.Definition.Id);
        settings.Parameters.Remove(field.Definition.TypeSelector!);
        var removed = BuildStringNode.InputIndex(field.Definition.Id);
        RefreshBuildStringInputs(settings with { BuildStringInputOrder = BuildStringNode.ExplicitOrder(BuildStringInputIndices().Where(index => index != removed).ToArray()) });
    }

    private IEnumerable<int> BuildStringInputIndices() => Inputs.Select(port => BuildStringNode.InputIndex(port.Id)).Where(index => index >= 0);

    private void RefreshBuildStringInputs(SavedNode settings)
    {
        ConfigurePorts(settings);
        // Keep the surviving containers and focused controls; replacing ItemsSource would rebuild the whole card.
        for (var i = _buildStringFields.Count - 1; i >= 0; i--)
            if (!Fields.Contains(_buildStringFields[i]))
                _buildStringFields.RemoveAt(i);
        for (var i = 0; i < Fields.Count; i++)
            if (i == _buildStringFields.Count || Fields[i] != _buildStringFields[i])
                _buildStringFields.Insert(i, Fields[i]);
        foreach (var property in new[] { nameof(Fields), nameof(Inputs), nameof(CanAddInput), nameof(CanAddFirstInputAboveFields), nameof(CanAddFirstInputBelowFields) })
            PropertyChanged?.Invoke(this, new(property));
    }
    public bool HasFileInput => PlainInputs.Count > 0;
    public bool HasOutput => Outputs.Count > 0;
    public bool HasPortRow => HasFileInput || HasOutput;
    public IReadOnlyList<NodeField> Fields { get; private set; } = [];
    public IEnumerable<NodeField> VisibleFields => HasDynamicInputs ? _buildStringFields : Definition.Id is ForEachInNode.Id or ForEachOutNode.Id
        ? Fields.Where(setting => setting.Definition.Id != ForEachInNode.Type) : Fields;
    public IReadOnlyList<NodePort> Inputs { get; private set; } = [];
    public IReadOnlyList<NodePort> Outputs { get; private set; } = [];
    private IReadOnlyList<NodePort> PlainInputs { get; set; } = [];
    public IEnumerable<NodePort> ExtraInputs => PlainInputs.Skip(1).Where(port =>
        Definition.Id != SplitNode.Id || port.Id != SplitNode.Condition);
    public IEnumerable<NodePort> ExtraOutputs => Outputs.Skip(1);
    public static IReadOnlyList<PortType> VariableTypes { get; } = [PortType.String, PortType.Number, PortType.Boolean];
    public PortType VariableType
    {
        get => _variableType;
        set
        {
            if (!IsVariable || !VariableTypes.Contains(value) || _variableType == value)
                return;
            SettingChanging?.Invoke(this, null);
            _variableType = value;
            EncodedFolderPath = false;
            Output?.SetType(value);
            PortTypesChanged?.Invoke(this, EventArgs.Empty);
            PropertyChanged?.Invoke(this, new(nameof(VariableType)));
        }
    }
    public Point Location { get; set; }
    public NodePort Input => PlainInputs.FirstOrDefault()!;
    public NodePort Output => Outputs.FirstOrDefault()!;
    internal event EventHandler? PortTypesChanged;
    internal event EventHandler<NodeField?>? SettingChanging;
    internal void BeforeFieldEdit(NodeField field) => SettingChanging?.Invoke(this, field);
    public event PropertyChangedEventHandler? PropertyChanged;

    public NodePort? InputPort(string id) => Inputs.FirstOrDefault(p => p.Id == id);
    public NodePort? OutputPort(string id) => Outputs.FirstOrDefault(p => p.Id == id);

    internal void RefreshInterface()
    {
        var boundaries = Network!.Nodes.Where(n => n.Boundary is not null).Select(n => n.CaptureNode()).ToArray();
        ConfigurePorts(new(GraphPorts.Subnet, 0, 0, new(), Name: Definition.Name, Network: new(boundaries, [])));
        foreach (var property in new[] { nameof(Fields), nameof(VisibleFields), nameof(Inputs), nameof(Outputs), nameof(Input), nameof(Output),
            nameof(ExtraInputs), nameof(ExtraOutputs), nameof(HasFileInput), nameof(HasOutput), nameof(HasPortRow) })
            PropertyChanged?.Invoke(this, new(property));
    }

    private void ConfigurePorts(SavedNode node)
    {
        var inputs = GraphPorts.Inputs(node);
        PlainInputs = inputs.Where(p => p.Parameter is null).Select(p => Reuse(InputPort(p.Id), p, false)).ToArray();
        Fields = GraphPorts.Describe(node).Parameters.Select(p =>
        {
            // Split keeps a text fallback and a Boolean wire with distinct saved IDs.
            var input = Definition.Id == SplitNode.Id && p.Id == SplitNode.Expression
                ? PlainInputs.Single(port => port.Id == SplitNode.Condition) : null;
            return _fields.GetValueOrDefault(p.Id) is { } old && old.Definition == p && (input is null || old.Port == input)
                ? old : new NodeField(this, p, input);
        }).ToArray();
        _fields = Fields.ToDictionary(f => f.Definition.Id);
        Inputs = [.. PlainInputs, .. Fields.Where(f => f.Definition.Connectable).Select(f => f.Port)];
        Outputs = GraphPorts.Outputs(node).Select(p => Reuse(OutputPort(p.Id), p, true)).ToArray();

        NodePort Reuse(NodePort? old, GraphPort p, bool output) => old is not null && old.Type == p.Type && old.Label == p.Label
            ? old : new(this, p.Id, p.Type, output, p.Label, acceptsAnyType: p.AcceptsAnyType, acceptsAnyValueType: p.AcceptsAnyValueType);
    }

    internal SavedNode CaptureNode(SavedNode? previous = null)
    {
        var parameters = previous is not null && Matches(previous.Parameters) ? previous.Parameters : CaptureParameters();
        var snapshot = new SavedNode(Definition.Id, Location.X, Location.Y, parameters, VariableType, EncodedFolderPath,
            Network is null ? null : Definition.Name, Network?.CaptureHistoryData(previous?.Network), Boundary, TemplateId, LoopId)
        {
            Width = _committedWidth == DefaultWidth ? null : _committedWidth,
            BuildStringInputOrder = HasDynamicInputs ? BuildStringNode.ExplicitOrder(BuildStringInputIndices().ToArray()) : null
        };
        return snapshot == previous ? previous : snapshot;

        bool Matches(Dictionary<string, string> values)
        {
            if (values.Count != Fields.Count) return false;
            for (var i = 0; i < Fields.Count; i++)
            {
                var field = Fields[i];
                if (!values.TryGetValue(field.Definition.Id, out var value) || value != field.Value)
                    return false;
            }
            return true;
        }
    }

    internal Dictionary<string, string> CaptureParameters() => Fields.ToDictionary(field => field.Definition.Id, field => field.Value);
    internal void SetParameters(IReadOnlyDictionary<string, string> values)
    {
        foreach (var (id, value) in values)
            _fields[id].Value = value;
    }

    internal bool UsesAutomaticPropertyType => Definition.Id == "read-property" && _fields["type"].Value == "Auto";

    internal void FieldEdited(NodeField field)
    {
        if (!_initialized || !_hasConfigurablePorts || (HasDynamicInputs && !field.HasChoices))
            return;
        var snapshot = CaptureNode();
        var changed = false;
        foreach (var parameter in GraphPorts.Describe(snapshot).Parameters)
            changed |= _fields[parameter.Id].SetType(parameter.Type,
                (Definition.Id == "compare" || HasDynamicInputs) && parameter.TypeSelector is not null);
        foreach (var input in GraphPorts.Inputs(snapshot).Where(port => port.Parameter is null))
            changed |= InputPort(input.Id)!.SetType(input.Type);
        foreach (var output in GraphPorts.Outputs(snapshot))
            changed |= OutputPort(output.Id)!.SetType(output.Type);
        if (changed)
            PortTypesChanged?.Invoke(this, EventArgs.Empty);
        if (Definition.Id == "read-property" && field.Definition.Id == "type")
            _fields["value"].NotifyCommitModeChanged();
    }

    // Convenience accessors for callers of the existing model; the editor and serializer use Fields.
    public string Value { get => _fields["value"].Value; set => _fields["value"].Value = value; }
    public string End { get => _fields["end"].Value; set => _fields["end"].Value = value; }
    public string Replacement { get => _fields["replacement"].Value; set => _fields["replacement"].Value = value; }
    public bool Descending { get => _fields["descending"].Checked; set => _fields["descending"].Checked = value; }
    public NodePort ValuePort => _fields["value"].Port;
    public NodePort EndPort => _fields["end"].Port;
    public NodePort ReplacementPort => _fields["replacement"].Port;
}

public sealed class NodeField(NodeCard node, NodeParameter definition, NodePort? input = null) : INotifyPropertyChanged
{
    private string _value = definition.DefaultValue;
    public NodeParameter Definition { get; private set; } = definition;
    public bool HasChoices => Definition.Choices is not null;
    public IReadOnlyList<string>? DisplayChoices => (node.Definition.Id, node.TemplateId, Definition.Id) switch
    {
        (RunToolNode.Id, _, RunToolNode.OutputKind) => ["Original", "File", "Folder"],
        (_, "transcribe-audio", "format") when Definition.Choices is { } choices =>
            choices.Select(choice => choice is "txt" or "srt" ? "." + choice : choice).ToArray(),
        _ => Definition.Choices
    };
    public string DisplayLabel => Definition.Label.ToUpperInvariant();
    public Func<string, Task<IReadOnlyList<string>>>? SuggestionSource { get; } = ParameterSuggestionSources.Resolve(definition.SuggestionSourceId);
    public bool ShowsConnector => Definition.Connectable || input is not null;
    public bool IsBuildStringInput => node.HasDynamicInputs && Definition.TypeSelector is not null;
    public bool IsBuildStringType => node.HasDynamicInputs && HasChoices &&
        Definition.Id.EndsWith("-type", StringComparison.Ordinal) && BuildStringNode.InputIndex(Definition.Id[..^5]) >= 0;
    public string AddInputName => $"Add after {Definition.Label}";
    public string RemoveInputName => $"Remove {Definition.Label}";
    public NodePort Port { get; } = input ?? new(node, definition.Id, definition.Type, Label: definition.Label,
        acceptsAnyValueType: definition.AcceptsAnyValueType);
    public bool IsBoolean => Definition.Type == PortType.Boolean &&
        !(node.Definition.Id == GraphPorts.Input && Definition.Id == InputNode.DefaultValue);
    public NodeField? DefaultToggle => node.Definition.Id == GraphPorts.Input && Definition.Id == InputNode.DefaultValue
        ? node.Fields.FirstOrDefault(setting => setting.Definition.Id == InputNode.SetDefault) : null;
    public bool IsMultiline => Definition.Multiline && Definition.Type == PortType.String;
    public bool CommitOnLostFocus => Definition.Id == "value" && node.UsesAutomaticPropertyType;
    public string Value
    {
        get => _value;
        set
        {
            if (_value == value || !Definition.AcceptsChoiceValue(value))
                return;
            node.BeforeFieldEdit(this);
            _value = value;
            if (node.IsVariable)
                node.EncodedFolderPath = false;
            node.FieldEdited(this);
            PropertyChanged?.Invoke(this, new(nameof(Value)));
            PropertyChanged?.Invoke(this, new(nameof(Checked)));
            PropertyChanged?.Invoke(this, new(nameof(SelectedChoiceIndex)));
        }
    }
    public int SelectedChoiceIndex
    {
        get => Definition.ChoiceIndex(Value);
        set
        {
            if (Definition.Choices is { } choices && value >= 0 && value < choices.Count)
                Value = Definition.ChoiceValue(value);
        }
    }
    public bool Checked { get => Value == "true"; set => Value = value ? "true" : "false"; }

    internal void NotifyCommitModeChanged() => PropertyChanged?.Invoke(this, new(nameof(CommitOnLostFocus)));

    internal bool SetType(PortType type, bool resetValue = false)
    {
        if (Definition.Type == type)
            return false;
        Definition = Definition with { Type = type };
        if (resetValue || type == PortType.Boolean)
        {
            _value = type switch
            {
                PortType.Number => "0",
                PortType.Boolean => !resetValue && bool.TryParse(_value, out var flag) && flag ? "true" : "false",
                _ => ""
            };
            PropertyChanged?.Invoke(this, new(nameof(Value)));
            PropertyChanged?.Invoke(this, new(nameof(Checked)));
        }
        Port.SetType(type);
        PropertyChanged?.Invoke(this, new(nameof(Definition)));
        PropertyChanged?.Invoke(this, new(nameof(IsBoolean)));
        PropertyChanged?.Invoke(this, new(nameof(IsMultiline)));
        return true;
    }
    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed class NodePort(NodeCard node, string id, PortType type, bool IsOutput = false, string Label = "",
    bool acceptsAnyValueType = false, bool acceptsAnyType = false) : INotifyPropertyChanged
{
    private Point _anchor;
    public NodeCard Node { get; } = node;
    public string Id { get; } = id;
    public bool IsOutput { get; } = IsOutput;
    public string Label { get; } = Label;
    public PortType Type => type;
    public PortType? DisplayType => acceptsAnyValueType || acceptsAnyType ? null : type;
    internal bool AcceptsSource(NodePort source) => GraphPorts.AcceptsSource(source.Type, Type, acceptsAnyValueType,
        ForLoopInNode.IsValuePort(Node.Definition.Id, Id), acceptsAnyType);
    public bool IsEditable { get; private set; } = true;

    internal bool SetType(PortType value)
    {
        if (type == value)
            return false;
        type = value;
        PropertyChanged?.Invoke(this, new(nameof(Type)));
        PropertyChanged?.Invoke(this, new(nameof(DisplayType)));
        return true;
    }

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
