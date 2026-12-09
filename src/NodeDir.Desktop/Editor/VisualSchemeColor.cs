namespace NodeDir.Desktop;

internal sealed record VisualSchemeColor(string Group, string Key, string Label, int DefaultRgb)
{
    internal static IReadOnlyList<VisualSchemeColor> All { get; } =
    [
        new("Ports & wires", nameof(PortType.Files), "Files", 0x5EA7F2),
        new("Ports & wires", nameof(PortType.FileGroups), "File groups", 0x78D69B),
        new("Ports & wires", nameof(PortType.String), "String", 0xEBC653),
        new("Ports & wires", nameof(PortType.Number), "Number", 0xEF6E6E),
        new("Ports & wires", nameof(PortType.Boolean), "Boolean", 0xB186F5),
        new("Ports & wires", nameof(PortType.IterationFailures), "Iteration failures", 0xD3D3D3),
        new("Editor states", "AutoPreviewOn", "Auto Preview on", 0x78D69B),
        new("Editor states", "AutoPreviewOff", "Auto Preview off", 0xE47C7C),
        new("Editor states", "DebugActive", "Debug Mode active", 0x72AFF5),
        new("Editor states", "StatusDebugError", "Debug Mode error", 0xF57878),
        new("Editor states", "DebugAccent", "Debug Mode menu check", 0xD8A653),
        new("Preview & notices", "StatusInfo", "File attributes", 0x72AFF5),
        new("Preview & notices", "StatusSuccess", "Created / success", 0x78D69B),
        new("Preview & notices", "StatusWarning", "Changed / warning", 0xE6C870),
        new("Preview & notices", "StatusError", "Removed / error", 0xE47C7C),
        new("Preview & notices", "StatusWarningIcon", "Confirmation warning icon", 0xE2B85F),
        new("Preview & notices", "StatusValidation", "Invalid input", 0xFA8072)
    ];

    internal static IReadOnlyDictionary<string, VisualSchemeColor> ByKey { get; } = All.ToDictionary(role => role.Key, StringComparer.Ordinal);

    internal string DefaultHex => $"#{DefaultRgb:X6}";
    internal bool IsPort => Enum.TryParse<PortType>(Key, out _);
}
