using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NodeDir.Core;

public static class ParameterReferences
{
    /// <summary>Returns the ASCII PascalCase reference name for a parameter label.</summary>
    public static string Name(string label)
    {
        var name = new StringBuilder(label.Length);
        for (var i = 0; i < label.Length; i++)
        {
            var c = label[i];
            if (!char.IsAsciiLetterOrDigit(c))
                continue;
            var previous = i == 0 ? '\0' : label[i - 1];
            var next = i + 1 == label.Length ? '\0' : label[i + 1];
            var boundary = !char.IsAsciiLetter(previous) || char.IsAsciiLetterUpper(c) &&
                (char.IsAsciiLetterLower(previous) || char.IsAsciiLetterLower(next));
            name.Append(boundary ? char.ToUpperInvariant(c) : char.ToLowerInvariant(c));
        }
        return name.ToString();
    }

    internal enum Grammar { Text, Condition, RegexPattern, RegexReplacement, RenameReplacement }
    internal enum PartKind { Syntax, Literal, Reference, Sequence, Row }
    internal readonly record struct Part(PartKind Kind, string Text, ValueSeries? Series = null);

    internal static Part[] Scan(string text, Grammar grammar = Grammar.Text)
    {
        if (grammar == Grammar.Condition)
            return Opaque(text);
        var parts = new List<Part>();
        var jsonClosings = JsonClosings(text);
        var start = 0;
        for (var i = 0; i + 1 < text.Length; i++)
        {
            var brace = text[i];
            if (brace is not ('{' or '}'))
                continue;
            if (grammar == Grammar.RegexPattern && IsRegexEscape(i))
                continue;
            if (text[i + 1] == brace && (brace != '}' || jsonClosings?.Contains(i) != true))
            {
                Add(i, i + 2, PartKind.Literal, brace.ToString());
                i++;
                continue;
            }
            if (brace != '{')
                continue;
            if (NativeClosing(i) is { } nativeEnd)
            {
                i = nativeEnd;
                continue;
            }
            var sequence = text[i + 1] == '#';
            if (TemplateClosing(text, i) is not { } end)
                continue;

            Add(i, end + 1, sequence ? PartKind.Sequence : PartKind.Reference, text[(i + 1)..end]);
            i = end;
        }
        if (start < text.Length)
            parts.Add(new(PartKind.Syntax, text[start..]));
        return parts.ToArray();

        bool IsRegexEscape(int position)
        {
            var backslashes = position;
            while (backslashes > 0 && text[backslashes - 1] == '\\') backslashes--;
            return (position - backslashes) % 2 != 0;
        }

        // Keep structural closings of native regex tokens out of the escape pass.
        int? NativeClosing(int position)
        {
            var end = position + 1;
            if (grammar is Grammar.RegexReplacement or Grammar.RenameReplacement)
            {
                var dollars = position;
                while (dollars > 0 && text[dollars - 1] == '$') dollars--;
                if ((position - dollars) % 2 != 0)
                    while (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] == '_')) end++;
            }
            else if (grammar == Grammar.RegexPattern)
            {
                if (position >= 2 && text[position - 2] == '\\' && text[position - 1] is 'p' or 'P')
                    while (end < text.Length && (char.IsAsciiLetterOrDigit(text[end]) || text[end] is '_' or '-')) end++;
                else
                {
                    while (end < text.Length && char.IsAsciiDigit(text[end])) end++;
                    if (end > position + 1 && end < text.Length && text[end] == ',')
                    {
                        end++;
                        while (end < text.Length && char.IsAsciiDigit(text[end])) end++;
                    }
                }
            }
            return end > position + 1 && end < text.Length && text[end] == '}' ? end : null;
        }

        void Add(int from, int to, PartKind kind, string value)
        {
            if (from > start)
                parts.Add(new(PartKind.Syntax, text[start..from]));
            parts.Add(new(kind, value));
            start = to;
        }
    }

    private static int? TemplateClosing(string text, int start)
    {
        var end = start + 1;
        if (end < text.Length && text[end] == '#')
            while (end < text.Length && text[end] == '#') end++;
        else
            while (end < text.Length && char.IsAsciiLetterOrDigit(text[end])) end++;
        return end > start + 1 && end < text.Length && text[end] == '}' ? end : null;
    }

    // Validate a JSON template with neutral numbers in place of unquoted template tokens.
    // The probe preserves offsets and does not modify string contents or rendered values.
    private static HashSet<int>? JsonClosings(string text)
    {
        var trimmed = text.AsSpan().TrimStart();
        if (trimmed.IsEmpty || trimmed[0] is not ('{' or '[') || !text.Contains("}}", StringComparison.Ordinal))
            return null;
        char[]? probe = null;
        var result = new HashSet<int>();
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '"') quoted = !quoted;
            else if (quoted && text[i] == '\\') i++;
            else if (!quoted && text[i] == '}') result.Add(i);
            else if (!quoted && text[i] == '{' && TemplateClosing(text, i) is { } end)
            {
                probe ??= text.ToCharArray();
                probe[i] = '0';
                probe.AsSpan(i + 1, end - i).Fill(' ');
                i = end;
            }
        }
        try { using var document = JsonDocument.Parse(probe is null ? text : new string(probe)); }
        catch (JsonException) { return null; }
        return result;
    }

    internal static Part[] Opaque(string value) => [new(PartKind.Syntax, value)];

    internal static bool HasRows(Part[] parts) => parts.Any(part => part.Kind == PartKind.Row);

    internal static ValueSeries? RowSeries(Part[] parts, CancellationToken token)
    {
        if (parts.FirstOrDefault(part => part.Kind == PartKind.Row).Series is not { } first)
            return null;
        var template = new RowTemplate(parts);
        var rows = new ValueRow[first.Rows.Count];
        var ordinals = new Ordinals();
        for (var i = 0; i < rows.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var row = first.Rows[i];
            var number = ordinals.Next(row.IsPlaceholder);
            var bound = template.Bind(row, first, (series, value) =>
                (value.FileEpoch ?? series.SourceEpoch) == (row.FileEpoch ?? first.SourceEpoch));
            rows[i] = row with { Value = bound is null ? null : Format(bound, number) };
        }
        return first with { Rows = rows };
    }

    internal sealed class RowTemplate(Part[] parts)
    {
        private readonly Dictionary<ValueSeries, RowIndex> _indexes = Index(parts);

        private static Dictionary<ValueSeries, RowIndex> Index(Part[] parts)
        {
            var indexes = new Dictionary<ValueSeries, RowIndex>(ReferenceEqualityComparer.Instance);
            foreach (var part in parts)
                if (part.Series is { } series && !indexes.ContainsKey(series))
                    indexes.Add(series, new(series));
            return indexes;
        }

        internal Part[]? Bind(ValueRow target, ValueSeries? ownSeries,
            Func<ValueSeries, ValueRow, bool> current)
        {
            var bound = new Part[parts.Length];
            for (var i = 0; i < parts.Length; i++)
            {
                var part = parts[i];
                if (part.Series is not { } series)
                {
                    bound[i] = part;
                    continue;
                }
                // The source lane itself is already unambiguous, including duplicate paths.
                var row = ReferenceEquals(series, ownSeries) ? target : _indexes[series].Find(target);
                if (row?.Value is not { } value || (!row.IsPlaceholder && !ReferenceEquals(series, ownSeries) && !current(series, row)))
                    return null;
                bound[i] = new(PartKind.Literal, TypedValue.Format(value));
            }
            return bound;
        }

        // Use occurrence identities for duplicates and samples; only unique exact paths
        // without an occurrence identity may pair across independent series.
        private sealed class RowIndex
        {
            private readonly Dictionary<string, ValueRow?> _paths = new(StringComparer.Ordinal);
            private readonly Dictionary<object, ValueRow?> _files = new(ReferenceEqualityComparer.Instance);
            private readonly Dictionary<object, ValueRow?> _samples = new(ReferenceEqualityComparer.Instance);

            internal RowIndex(ValueSeries series)
            {
                foreach (var row in series.Rows)
                    if (row.IsPlaceholder)
                    {
                        if (row.PlaceholderOccurrence is { } sample) Add(_samples, sample, row);
                    }
                    else
                    {
                        Add(_paths, row.SourcePath, row);
                        if (row.FileOccurrence is { } file) Add(_files, file, row);
                    }
            }

            internal ValueRow? Find(ValueRow target)
            {
                var row = target.IsPlaceholder ? target.PlaceholderOccurrence is { } sample ? _samples.GetValueOrDefault(sample) : null
                    : target.FileOccurrence is { } file ? _files.GetValueOrDefault(file) : PathOnly(target.SourcePath);
                return row is not null && StringComparer.Ordinal.Equals(row.SourcePath, target.SourcePath) ? row : null;
            }

            private ValueRow? PathOnly(string path) => _paths.GetValueOrDefault(path) is { FileOccurrence: null } row ? row : null;

            private static void Add<TKey>(Dictionary<TKey, ValueRow?> entries, TKey key, ValueRow row) where TKey : notnull
            {
                if (!entries.TryAdd(key, row)) entries[key] = null;
            }
        }
    }

    internal static bool HasSequence(IEnumerable<Part> parts) => parts.Any(part => part.Kind == PartKind.Sequence);

    internal static string Format(IEnumerable<Part> parts, int number = 0) => string.Concat(parts.Select(part => part.Kind switch
    {
        PartKind.Sequence => FormatNumber(number, part.Text.Length),
        PartKind.Reference => "{" + part.Text + "}",
        PartKind.Row => throw new FormatException("A per-file parameter reference needs a matching file row."),
        _ => part.Text
    }));

    private static string FormatNumber(int number, int width) =>
        number.ToString(CultureInfo.InvariantCulture).PadLeft(width, '0');

    internal struct Ordinals
    {
        private int _real, _sample;
        internal int Next(bool sample) => sample ? _sample++ : _real++;
    }

    internal static string Replace(Regex regex, string text, Part[] parts, int number = 0) =>
        parts.All(part => part.Kind == PartKind.Syntax) ? regex.Replace(text, Format(parts)) :
        regex.Replace(text, match => string.Concat(parts.Select(part => part.Kind switch
        {
            PartKind.Syntax => match.Result(part.Text),
            PartKind.Sequence => FormatNumber(number, part.Text.Length),
            PartKind.Reference => "{" + part.Text + "}",
            _ => part.Text
        })));

    internal sealed class Values(SavedNode node, IReadOnlyList<NodeParameter> parameters)
    {
        private readonly Dictionary<string, NodeParameter> _parameters = parameters.ToDictionary(p => p.Id);
        private readonly ILookup<string, NodeParameter> _names = parameters.Where(p => p.Choices is null)
            .ToLookup(p => Name(p.Label), StringComparer.Ordinal);
        private readonly Dictionary<string, Part[]> _templates = [];
        private readonly Dictionary<string, Grammar> _grammars = [];

        private string Raw(NodeParameter parameter) => node.Parameters.GetValueOrDefault(parameter.Id, parameter.DefaultValue);
        internal bool Formats(NodeParameter parameter) => parameter.Type == PortType.String && parameter.Choices is null &&
            Syntax(parameter.Id) != Grammar.Condition &&
            (node.Kind != "variable" || node.VariableType == PortType.String);
        internal Grammar Syntax(string id) => _grammars.TryGetValue(id, out var grammar) ? grammar :
            _grammars[id] = FindSyntax(node, id);

        private static Grammar FindSyntax(SavedNode node, string id)
        {
            if (node.Network is { } graph)
            {
                var index = Array.FindIndex(graph.Nodes, child => child.Kind == GraphPorts.Input && child.Port?.Id == id);
                var uses = graph.Links.Where(link => link.From == index && link.Source == GraphPorts.Boundary)
                    .Select(link => FindSyntax(graph.Nodes[link.To], link.Target)).Distinct().ToArray();
                if (uses is [var single])
                    return single;
                // Keep native capture tokens intact across mixed-use promotions. Text
                // consumers render this syntax without interpreting it.
                return uses.Any(use => use is Grammar.RegexReplacement or Grammar.RenameReplacement)
                    ? Grammar.RegexReplacement : Grammar.Text;
            }
            return (node.Kind, id) switch
            {
                ("compare", "condition") or (SplitNode.Id, SplitNode.Expression) => Grammar.Condition,
                ("rename", "replacement") => Grammar.RenameReplacement,
                ("regex-replace", "replacement") => Grammar.RegexReplacement,
                ("rename", "value") or ("regex-replace" or "regex-match" or "regex", "pattern") => Grammar.RegexPattern,
                _ => Grammar.Text
            };
        }

        private Part[] Template(NodeParameter parameter) => _templates.TryGetValue(parameter.Id, out var parts) ? parts :
            _templates[parameter.Id] = Formats(parameter) ? Scan(Raw(parameter), Syntax(parameter.Id)) : [new(PartKind.Syntax, Raw(parameter))];

        internal IEnumerable<string> ReferencedParameterIds(string id) => Template(_parameters[id])
            .Where(part => part.Kind == PartKind.Reference).SelectMany(part => _names[part.Text]).Select(parameter => parameter.Id).Distinct();

        private NodeParameter? Reference(string name)
        {
            var matches = _names[name].ToArray();
            return matches.Length switch
            {
                0 => null,
                1 => matches[0],
                _ => throw new FormatException($"Parameter reference {{{name}}} is ambiguous on this node.")
            };
        }

        // The conditional evaluator uses the same lexical walk to demand only the wires needed by a promoted literal.
        // Invalid references are reported when the value is requested, not while probing activation.
        internal string[] WiredDependencies(string id, Predicate<string> wired)
        {
            var seen = new HashSet<string>();
            var dependencies = new List<string>();
            Visit(id);
            return dependencies.ToArray();

            void Visit(string current)
            {
                if (!seen.Add(current)) return;
                if (wired(current)) { dependencies.Add(current); return; }
                if (!_parameters.TryGetValue(current, out var parameter)) return;
                foreach (var part in Template(parameter))
                    if (part.Kind == PartKind.Reference && _names[part.Text].Take(2).ToArray() is [var target])
                        Visit(target.Id);
            }
        }

        internal Part[] Resolve(string id, Func<string, Part[]?> supplied)
        {
            var active = new HashSet<string>();
            var resolved = new Dictionary<string, Part[]>();
            return ResolveParts(id);

            Part[] ResolveParts(string current)
            {
                if (resolved.TryGetValue(current, out var parts))
                    return parts;
                if (supplied(current) is { } value)
                    return resolved[current] = value;
                if (!active.Add(current))
                    throw new FormatException($"Circular parameter reference involving '{_parameters[current].Label}'.");
                try
                {
                    return resolved[current] = Template(_parameters[current]).SelectMany(part =>
                    {
                        if (part.Kind != PartKind.Reference || Reference(part.Text) is not { } target)
                            return [part];
                        if (target.Id == current)
                            throw new FormatException($"Parameter '{target.Label}' cannot reference itself ({{{part.Text}}}).");
                        // Referenced text is literal in the recipient's grammar; a mask is
                        // still a deferred sequence, not a brace spelling to scan again.
                        return ResolveParts(target.Id).Select(piece => piece.Kind is PartKind.Sequence or PartKind.Row
                            ? piece : new Part(PartKind.Literal, Format([piece])));
                    }).ToArray();
                }
                finally { active.Remove(current); }
            }
        }
    }
}
