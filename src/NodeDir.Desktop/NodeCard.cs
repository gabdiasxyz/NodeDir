using System.ComponentModel;
using System.Windows;

namespace NodeDir.Desktop;

public enum NodeKind { GoTo, Scan, Sort, GroupRange, Variable }
public enum PortType { Files, String, Integer, Boolean }
public enum PortSlot { Files, Value, End, Descending, Output }

public sealed record NodeDefinition(NodeKind Kind, string Name, string Icon, string Description,
    string Label, string DefaultValue)
{
    public static IReadOnlyList<NodeDefinition> All { get; } =
    [
        new(NodeKind.GoTo, "Go To", "\uE8B7", "Read a folder", "FOLDER PATH", ""),
        new(NodeKind.Scan, "Scan", "\uE721", "Filter by extension", "EXTENSION", ".jpg"),
        new(NodeKind.Sort, "Sort", "\uE8CB", "Order by file property", "WINDOWS PROPERTY", "System.FileName"),
        new(NodeKind.GroupRange, "Group Range", "\uE71D", "Select by position", "START INDEX", "0"),
        new(NodeKind.Variable, "Variable", "\uE8D2", "Provide a typed parameter", "VALUE", "")
    ];
}

public sealed class NodeCard : INotifyPropertyChanged
{
    private string _value;
    private string _end = "2";
    private bool _descending;
    private PortType _variableType = PortType.String;

    public NodeCard(NodeDefinition definition)
    {
        Definition = definition;
        _value = definition.DefaultValue;
        Input = new(this, PortSlot.Files, PortType.Files);
        Output = new(this, PortSlot.Output, PortType.Files);
        ValuePort = new(this, PortSlot.Value, ShowRange ? PortType.Integer : PortType.String);
        EndPort = new(this, PortSlot.End, PortType.Integer);
        DescendingPort = new(this, PortSlot.Descending, PortType.Boolean);
    }

    public NodeDefinition Definition { get; }
    public bool IsSource => Definition.Kind == NodeKind.GoTo;
    public bool IsVariable => Definition.Kind == NodeKind.Variable;
    public bool HasFileInput => !IsSource && !IsVariable;
    public static IReadOnlyList<PortType> VariableTypes { get; } = [PortType.String, PortType.Integer, PortType.Boolean];
    public PortType VariableType
    {
        get => _variableType;
        set
        {
            if (!VariableTypes.Contains(value) || _variableType == value)
                return;
            _variableType = value;
            Raise(nameof(VariableType));
            Output.NotifyTypeChanged();
        }
    }
    public bool ShowSort => Definition.Kind == NodeKind.Sort;
    public bool ShowRange => Definition.Kind == NodeKind.GroupRange;
    public event PropertyChangedEventHandler? PropertyChanged;

    public string Value
    {
        get => _value;
        set
        {
            if (_value == value)
                return;
            _value = value;
            PropertyChanged?.Invoke(this, new(nameof(Value)));
        }
    }
    public string End
    {
        get => _end;
        set { if (_end != value) { _end = value; Raise(nameof(End)); } }
    }
    public bool Descending
    {
        get => _descending;
        set { if (_descending != value) { _descending = value; Raise(nameof(Descending)); } }
    }
    private void Raise(string property) => PropertyChanged?.Invoke(this, new(property));
    public Point Location { get; set; }
    public NodePort Input { get; }
    public NodePort Output { get; }
    public NodePort ValuePort { get; }
    public NodePort EndPort { get; }
    public NodePort DescendingPort { get; }

    public NodePort? Port(PortSlot slot) => slot switch
    {
        PortSlot.Output => Output,
        PortSlot.Files when HasFileInput => Input,
        PortSlot.Value when !IsVariable => ValuePort,
        PortSlot.End when ShowRange => EndPort,
        PortSlot.Descending when ShowSort => DescendingPort,
        _ => null
    };
}

public sealed class NodePort(NodeCard node, PortSlot slot, PortType type) : INotifyPropertyChanged
{
    private Point _anchor;
    public NodeCard Node { get; } = node;
    public PortSlot Slot { get; } = slot;
    public bool IsOutput => Slot == PortSlot.Output;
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
