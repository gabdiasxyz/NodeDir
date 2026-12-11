using System.Globalization;

namespace NodeDir.Core;

internal static class BuildStringNode
{
    internal const string Id = "build-string";
    internal const int MaxInputs = 128;
    // Preserve saved cards that reached 129 inputs under the previous editor limit.
    private const int MaxSavedInputs = MaxInputs + 1;
    private const string Value = "value";

    internal static NodeDefinition Definition { get; } = new(Id, "Build String",
        "Build a string from a template. Use {InputA} for text or an NCalc expression such as $([InputA] + 1) with a Number input.",
        null, PortType.String, [ValueOperation.Operand(Value, "Value Expression", PortType.String) with { Connectable = false, Multiline = true }],
        context => ValueOperation.Apply(context, [Value], values => values[0]), PrimaryOutput: new(Value, "Value", PortType.String))
    {
        ReferencedInputs = _ => [Value],
        AdditionalParameters = DynamicParameters
    };

    private static IEnumerable<int> StoredIndices(IReadOnlyDictionary<string, string> settings) => settings.Keys
        .Where(key => key.EndsWith("-type", StringComparison.Ordinal))
        .Select(key => InputIndex(key[..^5])).Where(index => index >= 0);

    internal static int InputIndex(string id) => id.StartsWith("input-", StringComparison.Ordinal) ? SuffixIndex(id.AsSpan(6), 'a') : -1;

    internal static bool IsInputReference(string name) =>
        name.StartsWith("Input", StringComparison.Ordinal) && SuffixIndex(name.AsSpan(5), 'A') >= 0;

    internal static bool HasValidOrder(SavedNode node) => node.BuildStringInputOrder is not { } order ||
        (HasDynamicInputs(node.Kind) && order.Length <= MaxSavedInputs && order.Order().SequenceEqual(StoredIndices(node.Parameters).Order()));

    internal static bool HasDynamicInputs(string kind) => kind is Id or RunToolNode.Id;

    internal static int[]? ExplicitOrder(int[] order) => order.SequenceEqual(order.Order()) ? null : order;

    internal static (NodeParameter Type, NodeParameter Input) InputParameters(int index)
    {
        var id = InputId(index);
        var label = "Input " + Suffix(index);
        var type = NodeTypes.Selector(id + "-type", label + " Type");
        return (type, ValueOperation.Operand(id, label, PortType.String) with { TypeSelector = type.Id });
    }

    internal static void AddInput(Dictionary<string, string> settings, int index)
    {
        var (type, input) = InputParameters(index);
        settings.Add(type.Id, type.DefaultValue);
        settings.Add(input.Id, input.DefaultValue);
    }

    internal static IEnumerable<NodeParameter> DynamicParameters(SavedNode node)
    {
        IEnumerable<int> order = node.BuildStringInputOrder is { } saved ? saved : StoredIndices(node.Parameters).Order();
        foreach (var index in order.Take(MaxSavedInputs))
        {
            var (type, input) = InputParameters(index);
            yield return input;
            yield return type;
        }
    }

    private static string InputId(int index) => "input-" + Suffix(index).ToLowerInvariant();
    private static string Suffix(int index) => index < 26 ? ((char)('A' + index)).ToString() :
        (index - 26).ToString(CultureInfo.InvariantCulture);

    private static int SuffixIndex(ReadOnlySpan<char> suffix, char firstLetter)
    {
        if (suffix.Length == 1 && (uint)(suffix[0] - firstLetter) < 26)
            return suffix[0] - firstLetter;
        foreach (var character in suffix)
            if (!char.IsAsciiDigit(character)) return -1;
        if ((suffix.Length > 1 && suffix[0] == '0') ||
            !int.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number >= int.MaxValue - 26)
            return -1;
        return number + 26;
    }
}
