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

    internal enum Grammar { Text, Condition, RegexPattern, RegexReplacement, RenameReplacement, Literal }
    internal enum PartKind { Syntax, Literal, Reference, Sequence, Row, Expression, Attribute }
    internal readonly record struct Part(PartKind Kind, string Text, ValueSeries? Series = null,
        StringExpression.Program? Expression = null);

    private const int MaxExpansionDepth = 64, MaxExpandedParts = 65536;

    private static IEnumerable<Part> Walk(IEnumerable<Part> parts)
    {
        HashSet<StringExpression.Program>? seen = null;
        return Visit(parts);

        IEnumerable<Part> Visit(IEnumerable<Part> source)
        {
            foreach (var part in source)
            {
                yield return part;
                if (part.Expression is { } expression && (seen ??= []).Add(expression))
                    foreach (var argument in expression.Arguments)
                        foreach (var nested in Visit(argument))
                            yield return nested;
            }
        }
    }

    internal static Part[] Scan(string text, Grammar grammar = Grammar.Text, bool expressions = true)
    {
        if (grammar == Grammar.Condition)
            return Opaque(text);
        var parts = new List<Part>();
        var jsonClosings = JsonClosings(text, expressions);
        var start = 0;
        for (var i = 0; i + 1 < text.Length; i++)
        {
            if (expressions && text.AsSpan(i).StartsWith("$$(", StringComparison.Ordinal))
                        {
                Add(i, i + 3, PartKind.Literal, "$(");
                i += 2;
                continue;
            }
            if (expressions && text[i] == '$' && text[i + 1] == '(' && (grammar != Grammar.RegexPattern || !IsRegexEscape(i)))
            {
                var (endExpression, program) = StringExpression.Parse(text, i);
                Add(i, endExpression, PartKind.Expression, "", program);
                i = endExpression - 1;
                continue;
            }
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

        void Add(int from, int to, PartKind kind, string value, StringExpression.Program? expression = null)
        {
            if (from > start)
                parts.Add(new(PartKind.Syntax, text[start..from]));
            parts.Add(new(kind, value, Expression: expression));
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
    private static HashSet<int>? JsonClosings(string text, bool expressions)
    {
        var trimmed = text.AsSpan().TrimStart();
        if (trimmed.IsEmpty || trimmed[0] is not ('{' or '[') || !text.Contains("}}", StringComparison.Ordinal))
            return null;
        char[]? probe = null;
        var result = new HashSet<int>();
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            if (expressions && text.AsSpan(i).StartsWith("$$(", StringComparison.Ordinal)) i += 2;
            else if (expressions && text.AsSpan(i).StartsWith("$(", StringComparison.Ordinal))
            {
                int endExpression;
                try { endExpression = NativeExpression.Boundary(text, i + 2, template: true) + 1; }
                catch (FormatException) { return null; }
                probe ??= text.ToCharArray();
                probe[i] = '0';
                probe.AsSpan(i + 1, endExpression - i - 1).Fill(' ');
                i = endExpression - 1;
            }
            else if (text[i] == '"') quoted = !quoted;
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

    internal static bool HasRows(Part[] parts) => Walk(parts).Any(part => part.Kind == PartKind.Row);

    internal static ValueSeries? RowSeries(Part[] parts, CancellationToken token, out string? warning)
    {
        warning = null;
        if (Walk(parts).FirstOrDefault(part => part.Kind == PartKind.Row).Series is not { } first)
            return null;
        var template = new RowTemplate(parts);
        var rows = new ValueRow[first.Rows.Count];
        var scopes = new ExpressionRow?[rows.Length];
        var ordinals = new Ordinals();
        var hasExpressions = HasExpression(parts);
        List<string>? errors = null;
        var failures = 0;
        for (var i = 0; i < rows.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var row = first.Rows[i];
            var number = ordinals.Next(row.IsPlaceholder);
            try
            {
                var scope = first.ExpressionRows?.Invoke(i);
                var bound = template.Bind(row, first, (series, value) =>
                    (value.FileEpoch ?? series.SourceEpoch) == (row.FileEpoch ?? first.SourceEpoch),
                    (series, index) => scope = scope is { } current && series.ExpressionRows?.Invoke(index) is { } other
                        ? current.Merge(other) : null);
                scopes[i] = scope;
                rows[i] = row with { Value = bound is null ? null : Format(bound, number, token, scope) };
            }
            catch (FormatException error) when (hasExpressions)
            {
                rows[i] = row with { Value = null };
                if (row.IsPlaceholder && !row.IsPlaceholderVisible) continue;
                errors ??= [];
                if (++failures <= 8) errors.Add($"'{Path.GetFileName(row.SourcePath)}': {error.Message}");
            }
            catch (FormatException error)
            {
                throw new FormatException($"'{Path.GetFileName(row.SourcePath)}': {error.Message}", error);
            }
        }
        if (errors is not null)
        {
            if (failures > errors.Count) errors.Add($"{failures - errors.Count} more rows failed.");
            warning = string.Join("\n", errors);
        }
        return first with { Rows = rows, ExpressionRows = i => scopes[i] };
    }

    internal sealed class RowTemplate(Part[] parts)
    {
        private readonly Dictionary<ValueSeries, RowIndex> _indexes = Index(parts);

        private static Dictionary<ValueSeries, RowIndex> Index(Part[] parts)
        {
            var indexes = new Dictionary<ValueSeries, RowIndex>(ReferenceEqualityComparer.Instance);
            foreach (var part in Walk(parts))
                if (part.Series is { } series && !indexes.ContainsKey(series))
                    indexes.Add(series, new(series));
            return indexes;
        }

        internal Part[]? Bind(ValueRow target, ValueSeries? ownSeries,
            Func<ValueSeries, ValueRow, bool> current, Action<ValueSeries, int>? matched = null)
        {
            Dictionary<StringExpression.Program, StringExpression.Program>? programs = null;
            return BindParts(parts, 0);

            Part[]? BindParts(Part[] source, int depth)
            {
                if (depth >= MaxExpansionDepth)
                    throw new FormatException($"String expression expansion exceeds {MaxExpansionDepth} levels.");
                var bound = new Part[source.Length];
                for (var i = 0; i < source.Length; i++)
                {
                    var part = source[i];
                    if (part.Expression is { } expression)
                    {
                        programs ??= new();
                        if (!programs.TryGetValue(expression, out var program))
                        {
                            var arguments = new Part[expression.Arguments.Length][];
                            for (var j = 0; j < arguments.Length; j++)
                            {
                                if (BindParts(expression.Arguments[j], depth + 1) is not { } argument) return null;
                                arguments[j] = argument;
                            }
                            program = expression with { Arguments = arguments };
                            programs.Add(expression, program);
                        }
                        bound[i] = part with { Expression = program };
                        continue;
                    }
                    if (part.Series is not { } series)
                    {
                        bound[i] = part;
                        continue;
                    }
                    // The source lane itself is already unambiguous, including duplicate paths.
                    var own = ReferenceEquals(series, ownSeries);
                    var index = own ? -1 : _indexes[series].Find(target);
                    var row = own ? target : index >= 0 ? series.Rows[index] : null;
                    if (row?.Value is not { } value || (!row.IsPlaceholder && !own && !current(series, row)))
                        return null;
                    if (!own) matched?.Invoke(series, index);
                    bound[i] = new(PartKind.Literal, TypedValue.Format(value));
                }
                return bound;
            }
        }

        // Use occurrence identities for duplicates and samples; only unique exact paths
        // without an occurrence identity may pair across independent series.
        private sealed class RowIndex
        {
            private readonly ValueSeries _series;
            private readonly Dictionary<string, int> _paths = new(StringComparer.Ordinal);
            private readonly Dictionary<object, int> _files = new(ReferenceEqualityComparer.Instance);
            private readonly Dictionary<object, int> _samples = new(ReferenceEqualityComparer.Instance);

            internal RowIndex(ValueSeries series)
            {
                _series = series;
                for (var i = 0; i < series.Rows.Count; i++)
                {
                    var row = series.Rows[i];
                    if (row.IsPlaceholder)
                    {
                        if (row.PlaceholderOccurrence is { } sample) Add(_samples, sample, i);
                    }
                    else
                    {
                        Add(_paths, row.SourcePath, i);
                        if (row.FileOccurrence is { } file) Add(_files, file, i);
                    }
                }
            }

            internal int Find(ValueRow target)
            {
                var index = target.IsPlaceholder ? target.PlaceholderOccurrence is { } sample ? _samples.GetValueOrDefault(sample, -1) : -1
                    : target.FileOccurrence is { } file ? _files.GetValueOrDefault(file, -1) : PathOnly(target.SourcePath);
                return index >= 0 && StringComparer.Ordinal.Equals(_series.Rows[index].SourcePath, target.SourcePath) ? index : -1;
            }

            private int PathOnly(string path)
            {
                var index = _paths.GetValueOrDefault(path, -1);
                return index >= 0 && _series.Rows[index].FileOccurrence is null ? index : -1;
            }

            private static void Add<TKey>(Dictionary<TKey, int> entries, TKey key, int row) where TKey : notnull
            {
                if (!entries.TryAdd(key, row)) entries[key] = -1;
            }
        }
    }

    internal static bool HasSequence(IEnumerable<Part> parts) => Walk(parts).Any(part => part.Kind == PartKind.Sequence);
    internal static bool HasAttributes(IEnumerable<Part> parts) => Walk(parts).Any(part => part.Kind == PartKind.Attribute);

    internal static bool HasExpression(IEnumerable<Part> parts) => parts.Any(part => part.Kind == PartKind.Expression);

    internal static string Format(Part[] parts, int number = 0, CancellationToken token = default, ExpressionRow? row = null) =>
        new Render(number, token, row).Format(parts);

    private sealed class Render(int number, CancellationToken token, ExpressionRow? row)
    {
        internal const int MaxOutput = 4 * 1024 * 1024;
        private const int MaxPrograms = 4096;
        private Dictionary<StringExpression.Program, string>? _computed;
        private int _remaining = MaxOutput;

        internal string Format(Part[] parts)
        {
            if (!HasExpression(parts)) return string.Concat(parts.Select(part => Text(part)));
            var output = new StringBuilder();
            foreach (var part in parts)
            {
                var text = Text(part);
                if (text.Length > MaxOutput - output.Length)
                    throw new FormatException($"String template output exceeds {MaxOutput} characters.");
                output.Append(text);
            }
            return output.ToString();
        }

        internal string Text(Part part, int depth = 0) => part.Kind switch
        {
            PartKind.Sequence => FormatNumber(number, part.Text.Length),
            PartKind.Reference => "{" + part.Text + "}",
            PartKind.Row => throw new FormatException("A per-file parameter reference needs a matching file row."),
            PartKind.Expression when part.Expression is { } program => Evaluate(program, depth),
            _ => part.Text
        };

        private string Evaluate(StringExpression.Program program, int depth)
        {
            if (depth >= MaxExpansionDepth)
                throw new FormatException($"String expression expansion exceeds {MaxExpansionDepth} levels.");
            _computed ??= new();
            if (_computed.TryGetValue(program, out var value)) return value;
            if (_computed.Count >= MaxPrograms)
                throw new FormatException($"String template exceeds {MaxPrograms} expressions.");
            value = program.Expression.Evaluate(slot => program.Arguments[slot] is [{ Kind: PartKind.Attribute } attribute]
                ? ExpressionReferences.ReadAttribute(attribute.Text, row)
                : Operand(program.Arguments[slot], depth + 1), program.ArgumentTypes, token);
            if (_computed.Count >= MaxPrograms)
                throw new FormatException($"String template exceeds {MaxPrograms} expressions.");
            _remaining -= value.Length;
            if (_remaining < 0)
                throw new FormatException($"String expression results exceed {MaxOutput} characters.");
            _computed.Add(program, value);
            return value;
        }

        private string Operand(Part[] argument, int depth)
        {
            if (argument is [var single]) return Text(single, depth); // The evaluator also checks single-part bounds.
            var text = new StringBuilder();
            foreach (var part in argument)
            {
                var piece = Text(part, depth);
                if (piece.Length > NativeExpression.MaxValueLength - text.Length)
                    throw new FormatException($"String expression value exceeds {NativeExpression.MaxValueLength} characters.");
                text.Append(piece);
            }
            return text.ToString();
        }
    }

    private static string FormatNumber(int number, int width) =>
        number.ToString(CultureInfo.InvariantCulture).PadLeft(width, '0');

    internal struct Ordinals
    {
        private int _real, _sample;
        internal int Next(bool sample) => sample ? _sample++ : _real++;
    }

    internal static string Replace(Regex regex, string text, Part[] parts, int number = 0, CancellationToken token = default,
        ExpressionRow? row = null)
    {
        if (parts.All(part => part.Kind == PartKind.Syntax)) return regex.Replace(text, Format(parts));
        var render = new Render(number, token, row);
        if (!HasExpression(parts)) return regex.Replace(text, match => string.Concat(parts.Select(part => Replacement(match, part))));
        var output = new StringBuilder();
        var end = 0;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        for (var match = regex.Match(text); match.Success; match = match.NextMatch())
        {
            token.ThrowIfCancellationRequested();
            // NextMatch has its own timeout; also bound the entire replacement scan.
            if (regex.MatchTimeout != Regex.InfiniteMatchTimeout && System.Diagnostics.Stopwatch.GetElapsedTime(started) > regex.MatchTimeout)
                throw new RegexMatchTimeoutException(text, regex.ToString(), regex.MatchTimeout);
            Append(text.AsSpan(end, match.Index - end));
            foreach (var part in parts) Append(Replacement(match, part));
            end = match.Index + match.Length;
        }
        Append(text.AsSpan(end));
        return output.ToString();

        string Replacement(Match match, Part part) => part.Kind == PartKind.Syntax ? match.Result(part.Text) : render.Text(part);
        void Append(ReadOnlySpan<char> piece)
        {
            if (piece.Length > Render.MaxOutput - output.Length)
                throw new FormatException($"String template output exceeds {Render.MaxOutput} characters.");
            output.Append(piece);
        }
    }

    internal sealed class Values(SavedNode node, IReadOnlyList<NodeParameter> parameters)
    {
        private readonly Dictionary<string, NodeParameter> _parameters = parameters.ToDictionary(p => p.Id);
        private readonly ILookup<string, NodeParameter> _names = parameters.Where(p => p.Choices is null)
            .ToLookup(p => Name(p.Label), StringComparer.Ordinal);
        private readonly Dictionary<string, Part[]> _templates = [];
        private readonly Dictionary<string, Grammar> _grammars = [];

        private string Raw(NodeParameter parameter) => node.Parameters.GetValueOrDefault(parameter.Id, parameter.DefaultValue);
        internal bool Formats(NodeParameter parameter) => parameter.Type == PortType.String && parameter.Choices is null &&
            Syntax(parameter.Id) is not (Grammar.Condition or Grammar.Literal) &&
            (node.Kind != "variable" || node.VariableType == PortType.String);

        // A promoted default can stand in for an authored text field. Path wires
        // normally carry literal operands; Copy's promoted destination already has its
        // own mask and rebasing contract. Build String can promote its dynamic String
        // arguments, not its template. Run Tool's wired operands stay data.
        internal bool FormatsInputDefault(NodeParameter parameter) => Formats(parameter) &&
            (!IsPathField(parameter.Id) || (node.Kind, parameter.Id) == ("copy", "value")) &&
            node.Kind != RunToolNode.Id &&
            (node.Kind != BuildStringNode.Id || parameter.Connectable && BuildStringNode.InputIndex(parameter.Id) >= 0);

        internal Grammar Syntax(string id) => _grammars.TryGetValue(id, out var grammar) ? grammar :
            _grammars[id] = FindSyntax(node, id);

        private static Grammar FindSyntax(SavedNode node, string id)
        {
            if (node.Network is { } graph)
            {
                var index = Array.FindIndex(graph.Nodes, child => child.Kind == GraphPorts.Input && child.Port?.Id == id);
                if (index >= 0 && graph.Nodes[index].Port?.Parameter?.LiteralPath == true)
                    return Grammar.Literal;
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
                ("compare", "condition") or (SplitNode.Id, SplitNode.Expression) or (RunToolNode.Id, RunToolNode.Expression) => Grammar.Condition,
                ("rename", "replacement") => Grammar.RenameReplacement,
                ("regex-replace", "replacement") => Grammar.RegexReplacement,
                ("rename", "value") or ("regex-replace" or "regex-match" or "regex", "pattern") => Grammar.RegexPattern,
                (WriteTextFileNode.Id, "contents") or (SelectFilesNode.Id, "value") or
                    (GraphPorts.Input, InputNode.DefaultValue) => Grammar.Literal,
                _ => Grammar.Text
            };
        }

        private readonly Dictionary<string, bool> _pathFields = [];

        private bool IsPathField(string id) => _pathFields.TryGetValue(id, out var path) ? path :
            _pathFields[id] = IsPathField(node, _parameters[id]);

        private static bool IsPathField(SavedNode owner, NodeParameter field)
        {
            // Paths may come from native pickers or existing projects. A promoted literal
            // must keep the same spelling if any direct target consumes it as a path.
            if (field.IsProjectPath || field.IsExecutable || owner.EncodedFolderPath ||
                (owner.Kind, field.Id) == ("build-path", "relative"))
                return true;
            if (owner.Network is not { } graph) return false;
            var index = Array.FindIndex(graph.Nodes, child => child.Kind == GraphPorts.Input && child.Port?.Id == field.Id);
            return graph.Links.Any(link => link.From == index && link.Source == GraphPorts.Boundary &&
                GraphPorts.Describe(graph.Nodes[link.To]).Parameters.FirstOrDefault(p => p.Id == link.Target) is { } target &&
                IsPathField(graph.Nodes[link.To], target));
        }

        private Part[] Template(NodeParameter parameter) => _templates.TryGetValue(parameter.Id, out var parts) ? parts :
            _templates[parameter.Id] = Formats(parameter) ? Scan(Raw(parameter), Syntax(parameter.Id), expressions: !IsPathField(parameter.Id)) :
                Opaque(Raw(parameter));

        internal string? StaticText(string id)
        {
            var parts = Template(_parameters[id]);
            return parts.All(part => part.Kind switch
            {
                PartKind.Syntax or PartKind.Literal => true,
                // Ordinary unmatched references are rendered verbatim, not substituted.
                PartKind.Reference => !_names.Contains(part.Text) &&
                    (node.Kind != BuildStringNode.Id || !BuildStringNode.IsInputReference(part.Text)),
                _ => false
            }) ? Format(parts) : null;
        }

        internal bool HasExpression(string id) => ParameterReferences.HasExpression(Template(_parameters[id]));

        internal IEnumerable<string> ReferencedParameterIds(string id) => Walk(Template(_parameters[id]))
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
        internal string[] WiredDependencies(string id, Predicate<string> wired, Predicate<string>? authored = null)
        {
            var seen = new HashSet<string>();
            var dependencies = new List<string>();
            Visit(id);
            return dependencies.ToArray();

            void Visit(string current)
            {
                if (!seen.Add(current)) return;
                if (wired(current))
                {
                    dependencies.Add(current);
                    if (authored?.Invoke(current) != true) return;
                }
                if (!_parameters.TryGetValue(current, out var parameter)) return;
                foreach (var part in Walk(Template(parameter)))
                    if (part.Kind == PartKind.Reference && _names[part.Text].Take(2).ToArray() is [var target])
                        Visit(target.Id);
            }
        }

        internal Part[] Resolve(string id, Func<string, Part[]?> supplied)
        {
            var active = new HashSet<string>();
            var resolved = new Dictionary<string, Part[]>();
            var remainingParts = MaxExpandedParts;
            return ResolveParts(id);

            Part[] ResolveParts(string current)
            {
                if (resolved.TryGetValue(current, out var parts))
                    return parts;
                if (supplied(current) is { } value)
                    return resolved[current] = value;
                if (active.Count >= MaxExpansionDepth)
                    throw new FormatException($"Parameter reference expansion exceeds {MaxExpansionDepth} levels.");
                if (!active.Add(current))
                    throw new FormatException($"Circular parameter reference involving '{_parameters[current].Label}'.");
                try
                {
                    return resolved[current] = ResolveTemplate(Template(_parameters[current]));

                    Part[] ResolveTemplate(Part[] template, bool expressionArgument = false)
                    {
                        var expanded = template.SelectMany(ResolvePart).Take(remainingParts + 1).ToArray();
                        remainingParts -= expanded.Length;
                        if (remainingParts < 0)
                            throw new FormatException($"Parameter template expansion exceeds {MaxExpandedParts} parts.");
                        return expanded;

                        IEnumerable<Part> ResolvePart(Part part)
                        {
                            if (part.Expression is { } expression)
                                return [part with { Expression = expression with
                                {
                                    ArgumentTypes = expression.Arguments.Select(argument => argument is [{ Kind: PartKind.Reference } reference]
                                        ? Reference(reference.Text)?.Type : null).ToArray(),
                                    Arguments = expression.Arguments.Select(argument => ResolveTemplate(argument, true)).ToArray()
                                } }];
                            if (part.Kind != PartKind.Reference)
                                return [part];
                            if (Reference(part.Text) is not { } target)
                            {
                                if (expressionArgument)
                                    return [part with { Kind = PartKind.Attribute }];
                                if (node.Kind == BuildStringNode.Id && BuildStringNode.IsInputReference(part.Text))
                                    throw new FormatException($"Unknown parameter reference {{{part.Text}}}.");
                                return [part];
                            }
                            if (target.Id == current)
                                throw new FormatException($"Parameter '{target.Label}' cannot reference itself ({{{part.Text}}}).");
                            // Deferred parts stay structured. All other referenced text is opaque
                            // in the recipient's grammar, including native regex replacement syntax.
                            return ResolveParts(target.Id).Select(piece => piece.Kind is PartKind.Sequence or PartKind.Row or PartKind.Expression
                                ? piece : new Part(PartKind.Literal, Format([piece])));
                        }
                    }
                }
                finally { active.Remove(current); }
            }
        }
    }
}
