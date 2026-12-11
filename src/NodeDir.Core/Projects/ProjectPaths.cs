namespace NodeDir.Core;

// Trace demand, not values, through scalar wires. This never evaluates the graph or probes a folder.
internal sealed class ProjectPaths
{
    [Flags]
    private enum Use { None = 0, Folder = 1, Text = 2, AuthoredCopyFolder = 4, Folders = Folder | AuthoredCopyFolder }

    private sealed class Slot
    {
        public Use Use { get; set; }
        public bool IsTemplate { get; set; }
        public bool IsLiteralPath { get; set; }
        public bool ClearsAuthoredDefault { get; set; }
        public string? StaticText { get; set; }
        public List<Slot> Sources { get; } = [];
        public Slot? DormantDefault { get; set; }
    }

    private sealed record Paths(GraphData Graph, NodePaths[] Nodes);
    private sealed record NodePaths(Dictionary<string, Slot> Inputs, Dictionary<string, Slot> Outputs,
        Dictionary<string, Slot> Literals, Paths? Child);

    private readonly Paths _root;
    private readonly Queue<Slot> _pending = new();
    private readonly List<Slot> _computedTexts = [];
    private readonly List<Slot> _explicitSelections = [];

    public ProjectPaths(GraphData data)
    {
        _root = Build(data);
        while (_pending.TryDequeue(out var slot))
        {
            foreach (var upstream in slot.Sources)
                Mark(upstream, slot.ClearsAuthoredDefault && (slot.Use & Use.AuthoredCopyFolder) != 0
                    ? (slot.Use & ~Use.AuthoredCopyFolder) | Use.Folder : slot.Use);
            if (slot.DormantDefault is { } dormant)
                Mark(dormant, slot.Use);
        }
    }

    public void ValidateSaved() => _ = ConvertSaved(folder: null);

    public GraphData Load(string folder) => ConvertSaved(folder);

    private GraphData ConvertSaved(string? folder) => Transform(_root, (node, _, use, value, literalPath) =>
    {
        var variable = node.Kind == "variable";
        // Mixed-use operands are stored verbatim. Resolve them only in the path
        // consumer, so references such as Build Path's {BaseFolder} see the original text.
        if (variable ? node.EncodedFolderPath : IsPathOnly(use))
        {
            ValidateStored(value);
            if (folder is null)
                return (value, variable);
            var resolved = LexicalPath(value, PathBase(folder, literalPath), Path.GetFullPath);
            return use == Use.Folders && NeedsLiteralBase(value, folder, resolved) ? (value, false) : (resolved, variable);
        }
        return (value, false);
    });

    public GraphData Working(string source, string target)
    {
        // Computed strings are not path literals. Never evaluate a graph just to rebase it.
        var sourceDirectory = Path.TrimEndingDirectorySeparator(source);
        var targetDirectory = Path.TrimEndingDirectorySeparator(target);
        var moving = !string.Equals(sourceDirectory, targetDirectory,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        if (moving &&
            _explicitSelections.Any(slot => SelectionText(slot) is not { } list || DependsOnSelectionBase(list, sourceDirectory, targetDirectory)))
            throw new InvalidDataException("Moving a project with relative or computed Select Files paths may change the selected files or their roots. Use an explicit absolute list to move it.");
        if (moving &&
            _computedTexts.Any(slot => (slot.Use & Use.Folders) != 0))
        {
            throw new InvalidDataException("Replace computed folder paths with folder fields or dedicated Variables before moving the graph to a different folder.");
        }
        return Transform(_root, (node, operand, use, value, literalPath) =>
        {
            if (node.Kind == GraphPorts.Input && operand == InputNode.DefaultValue && node.Port!.Type.IsFileFlow() &&
                moving)
                return (ProjectInputs.RebaseFileList(value, sourceDirectory, targetDirectory), false);
            if ((use & Use.Folders) == 0 && !node.EncodedFolderPath)
                return (value, false);
            var literal = FileEntryKeys.TrimFolderOperand(value);
            var resolved = LexicalPath(literal, PathBase(source, literalPath), Path.GetFullPath);
            if (use.HasFlag(Use.Text) || (use == Use.Folders && NeedsLiteralBase(literal, source, resolved)))
            {
                if (!Path.IsPathFullyQualified(literal) &&
                    !string.Equals(resolved, LexicalPath(literal, PathBase(target, literalPath), Path.GetFullPath), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Use separate variables for folder paths and text before moving the graph to a different folder.");
                // Preserve the verbatim string, including separators and whitespace.
                return (value, node.Kind == "variable" && string.Equals(value, resolved, StringComparison.Ordinal));
            }
            return (resolved, node.Kind == "variable");
        });
    }

    public GraphData Store(GraphData working, string folder) => Transform(_root, (node, _, use, value, literalPath) =>
    {
        var encodedVariable = node.Kind == "variable" && node.EncodedFolderPath;
        return (encodedVariable || (IsPathOnly(use) && Path.IsPathFullyQualified(value))
            ? Relative(value, PathBase(folder, literalPath)) : value, encodedVariable);
    }, working, storing: true);

    public GraphData ConvertClipboardRootFolders(SavedNode rebasedWrapper)
    {
        var templates = new ParameterReferences.Values(rebasedWrapper, GraphPorts.Describe(rebasedWrapper).Parameters);
        var graph = _root.Graph;
        return graph with { Nodes = graph.Nodes.Select(ConvertInput).ToArray() };

        SavedNode ConvertInput(SavedNode node, int index)
        {
            if (node is not { Kind: GraphPorts.Input, Port: { Type: PortType.String, Parameter: null } port } ||
                !rebasedWrapper.Parameters.TryGetValue(port.Id, out var authored))
                return node;
            var use = _root.Nodes[index].Literals[InputNode.DefaultValue].Use;
            if (!use.HasFlag(Use.Folder))
                return node;

            // The source subnet field is a template, but a root default wired to an
            // ordinary folder is opaque. Transfer the rendered scalar, not its spelling.
            string value;
            try { value = ParameterReferences.Format(templates.Resolve(port.Id, _ => null)); }
            catch (FormatException error) { throw new InvalidDataException($"'{port.Label}': {error.Message}", error); }
            if (value == authored)
                return node;
            if (use.HasFlag(Use.AuthoredCopyFolder))
                throw new InvalidDataException("Use separate inputs for authored and literal folder paths before pasting at the project root.");
            return node with { Parameters = new(node.Parameters) { [InputNode.DefaultValue] = value } };
        }
    }

    private Paths Build(GraphData graph)
    {
        var loopTypes = GraphPorts.ResolveInferredTypes(graph);
        var wired = graph.Links.ToLookup(link => link.To, link => link.Target);
        var nodes = graph.Nodes.Select((node, index) => BuildNode(node, loopTypes.GetValueOrDefault(index, PortType.String),
            wired[index].ToHashSet())).ToArray();
        foreach (var link in graph.Links)
            if (nodes[link.To].Inputs.TryGetValue(link.Target, out var target) && nodes[link.From].Outputs.TryGetValue(link.Source, out var source))
                target.Sources.Add(source);
        foreach (var loop in LoopScopes.Analyze(graph).Where(loop => loop.RepeatCount.HasValue))
        {
            var start = nodes[loop.In];
            var end = nodes[loop.Out];
            if (!start.Outputs.TryGetValue(ForEachInNode.Item, out var item))
                continue;
            var returned = end.Inputs[ForEachOutNode.Result];
            item.Sources.Add(start.Inputs[ForLoopInNode.Value]);
            start.Outputs[ForEachInNode.Previous].Sources.Add(returned);
            end.Outputs[ForEachOutNode.Result].Sources.Add(returned);
        }
        return new(graph, nodes);
    }

    private NodePaths BuildNode(SavedNode node, PortType loopType, HashSet<string> wired)
    {
        var inputs = GraphPorts.Inputs(node, loopType).Where(p => p.Type == PortType.String).ToDictionary(p => p.Id, _ => new Slot());
        if (node.Kind == SelectFilesNode.Id)
            _explicitSelections.Add(inputs["value"]);
        var outputs = GraphPorts.Outputs(node, loopType).Where(p => p.Type == PortType.String).ToDictionary(p => p.Id, _ => new Slot());
        var definition = GraphPorts.Describe(node);
        if (definition.ForwardsInput && outputs.TryGetValue(definition.OutputId, out var forwarded))
            forwarded.Sources.Add(inputs[definition.InputId]);
        else if (node.Kind is not ("variable" or GraphPorts.Subnet or GraphPorts.Input or GraphPorts.Output or ForLoopInNode.Id or ForLoopOutNode.Id))
            _computedTexts.AddRange(outputs.Where(pair => !definition.PrimaryOutputIsAbsolutePath || pair.Key != definition.OutputId)
                .Select(pair => pair.Value));
        var literals = new Dictionary<string, Slot>();
        foreach (var parameter in definition.Parameters.Where(p => p.Type == PortType.String && p.Choices is null))
        {
            if (ForLoopInNode.IsValuePort(node.Kind, parameter.Id))
            {
                // The literal is dormant under any wire; otherwise trace how Item is used.
                literals.Add(parameter.Id, wired.Contains(parameter.Id) ? new() : inputs[parameter.Id]);
                continue;
            }
            if (node.Kind == GraphPorts.Input && parameter.Id == InputNode.DefaultValue)
            {
                var output = outputs[GraphPorts.Boundary];
                var literal = new Slot { IsLiteralPath = true, StaticText = node.Parameters.GetValueOrDefault(parameter.Id, "") };
                literals.Add(parameter.Id, literal);
                var enabled = wired.Contains(InputNode.SetDefault) || node.Parameters.GetValueOrDefault(InputNode.SetDefault) == "true";
                var hasSupplier = wired.Contains(parameter.Id);
                // A wired default is opaque even if its supplier is another Input literal.
                inputs[parameter.Id].ClearsAuthoredDefault = true;
                if (enabled)
                    output.Sources.Add(hasSupplier ? inputs[parameter.Id] : literal);
                if (!enabled || hasSupplier)
                    output.DormantDefault = literal;
                continue;
            }
            var slot = definition.HasVariableOutput && parameter.Id == "value" ? outputs.GetValueOrDefault("value") ?? new()
                : inputs.GetValueOrDefault(parameter.Id) ?? new();
            if (parameter.IsProjectPath)
                Mark(slot, (node.Kind, parameter.Id) == ("copy", "value") ? Use.AuthoredCopyFolder : Use.Folder);
            else if (node.Network is null && !definition.HasVariableOutput && !definition.ReadsInputTypesOnly)
                Mark(slot, Use.Text);
            if (node.EncodedFolderPath && definition.HasVariableOutput && node.VariableType == PortType.String)
                Mark(slot, Use.Folder);
            literals.Add(parameter.Id, slot);
        }
        if (node is { Kind: GraphPorts.Input, Port: { } inputBoundary } && inputBoundary.Type.IsFileFlow())
            literals.Add(InputNode.DefaultValue, new());
        var templates = new ParameterReferences.Values(node, definition.Parameters);
        foreach (var (id, slot) in literals)
        {
            // Input literals normally carry typed values. Copy can interpret a selected
            // String literal in its own path grammar; its demand is tracked separately.
            if (node.Kind == GraphPorts.Input && id == InputNode.DefaultValue)
                continue;
            slot.IsLiteralPath = templates.Syntax(id) == ParameterReferences.Grammar.Literal;
            if (!wired.Contains(id))
                slot.StaticText = templates.StaticText(id);
            var references = templates.ReferencedParameterIds(id).ToArray();
            if (references.Length == 0 && !templates.HasExpression(id))
                continue;
            // Normalizing a raw template as a path can prefix an absolute expansion
            // or remove parts before placeholders are substituted. Treat it as computed.
            slot.IsTemplate = true;
            if (wired.Contains(id))
                continue;
            _computedTexts.Add(slot);
            foreach (var reference in references)
                if (inputs.GetValueOrDefault(reference) is { } input)
                    Mark(input, Use.Text);
                else if (literals.GetValueOrDefault(reference) is { } literal)
                    Mark(literal, Use.Text);
        }
        var child = node.Network is { } network ? Build(network) : null;
        if (child is not null)
            for (var i = 0; i < child.Nodes.Length; i++)
            {
                var boundary = child.Graph.Nodes[i];
                if (boundary is not { Port.Type: PortType.String })
                    continue;
                var id = boundary.Port.Id;
                if (boundary.Kind == GraphPorts.Input)
                    child.Nodes[i].Outputs[GraphPorts.Boundary].Sources.Add(inputs[id]);
                else
                    outputs[id].Sources.Add(child.Nodes[i].Inputs[GraphPorts.Boundary]);
            }
        return new(inputs, outputs, literals, child);
    }

    private static string? SelectionText(Slot slot)
    {
        var seen = new HashSet<Slot>();
        while (slot.Sources.Count == 1 && seen.Add(slot))
            slot = slot.Sources[0];
        return slot.Sources.Count == 0 ? slot.StaticText : null;
    }

    private static bool DependsOnSelectionBase(string list, string source, string target)
    {
        using var reader = new StringReader(list);
        while (reader.ReadLine() is { } path)
        {
            if (string.IsNullOrWhiteSpace(path))
                continue;
            // Fully qualified paths don't retarget, but a project-relative occurrence root
            // can still change what a downstream RelativePath or archive entry means.
            if (!Path.IsPathFullyQualified(path) || FileSelectionPaths.TryRelativePath(source, path, out _) ||
                FileSelectionPaths.TryRelativePath(target, path, out _))
                return true;
        }
        return false;
    }

    private void Mark(Slot slot, Use use)
    {
        if ((slot.Use | use) == slot.Use)
            return;
        slot.Use |= use;
        _pending.Enqueue(slot);
    }

    private static GraphData Transform(Paths paths, Func<SavedNode, string, Use, string, bool, (string Value, bool Encoded)> convert,
        GraphData? data = null, bool storing = false)
    {
        var graph = data ?? paths.Graph;
        var nodes = new SavedNode[graph.Nodes.Length];
        for (var i = 0; i < nodes.Length; i++)
        {
            var node = graph.Nodes[i];
            var pathsForNode = paths.Nodes[i];
            var values = new Dictionary<string, string>(node.Parameters);
            var encoded = false;
            foreach (var (operand, slot) in pathsForNode.Literals)
                if (!slot.IsTemplate && values.TryGetValue(operand, out var value) && !string.IsNullOrWhiteSpace(value))
                {
                    var use = slot.Use;
                    var literalPath = slot.IsLiteralPath;
                    if ((use & Use.AuthoredCopyFolder) != 0)
                    {
                        var inputDefault = node.Kind == GraphPorts.Input && operand == InputNode.DefaultValue && literalPath;
                        // Escape only real base components, not the authored operand. Retain both
                        // demands for a shared Input so rebasing cannot introduce escapes into opaque values.
                        if (!inputDefault || (use & Use.Folder) == 0)
                        {
                            if (inputDefault) literalPath = false;
                            use = (use & ~Use.AuthoredCopyFolder) | Use.Folder;
                        }
                    }
                    (values[operand], encoded) = convert(node, operand, use, value, literalPath);
                }
            var port = node.Port;
            if (storing && port?.Parameter is { IsProjectPath: true } parameter)
                port = port with { Parameter = parameter with { DefaultValue = "" } };
            nodes[i] = node with { Parameters = values, EncodedFolderPath = encoded, Port = port,
                Network = pathsForNode.Child is { } child ? Transform(child, convert, node.Network, storing) : null };
        }
        return graph with { Nodes = nodes };
    }

    private static void ValidateStored(string value)
    {
        if (Path.IsPathRooted(value))
            throw new InvalidDataException("Project paths must be relative.");
        if (value.Contains('\0'))
            throw new InvalidDataException("Project paths cannot contain a null character.");
    }

    // Base folders are known filesystem paths, not authored templates. Keep their braces literal
    // when combining them with operands, which may already contain escapes or live sequences.
    private static string PathBase(string folder, bool literalPath) => literalPath ? folder : folder.Replace("{", "{{").Replace("}", "}}");

    private static bool IsPathOnly(Use use) => (use & Use.Folders) != 0 && (use & Use.Text) == 0;

    private static bool NeedsLiteralBase(string operand, string folder, string resolved) =>
        !Path.IsPathFullyQualified(operand) && (folder.Contains('{') || folder.Contains('}')) &&
        !string.Equals(resolved, LexicalPath(operand, PathBase(folder, false), Path.GetFullPath), StringComparison.Ordinal);

    private static string Relative(string path, string folder)
    {
        var relative = LexicalPath(folder, path, Path.GetRelativePath);
        if (Path.IsPathRooted(relative))
            throw new InvalidDataException("Source folders and the project file must be on the same drive.");
        return relative.Replace('\\', '/');
    }

    internal static string LexicalPath(string first, string second, Func<string, string, string> transform)
    {
        if (!OperatingSystem.IsWindows() || (!first.Contains('~') && !second.Contains('~')))
            return transform(first, second);

        // Windows Path methods can expand DOS short names, following junctions before execution.
        // Mask tildes in both operands with an unused, case-invariant path character for lexical rebasing.
        for (var marker = '\uE000'; marker <= '\uF8FF'; marker++)
            if (!first.Contains(marker) && !second.Contains(marker))
                return transform(first.Replace('~', marker), second.Replace('~', marker)).Replace(marker, '~');
        throw new InvalidDataException("The project folder path cannot be normalized safely.");
    }
}
