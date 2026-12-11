namespace NodeDir.Core;

internal sealed partial class WorkflowEvaluation
{
    private readonly struct OperatorParameterBindings
    {
        private readonly Settings _data;
        private readonly IReadOnlyDictionary<string, Signal> _inputs;
        private readonly Dictionary<string, string> _parameters;
        private readonly Dictionary<string, ValueSeries> _seriesInputs;
        private readonly Dictionary<string, ParameterReferences.RowTemplate> _rowTemplates;

        public OperatorParameterBindings(Settings data, IReadOnlyDictionary<string, Signal> inputs)
        {
            _data = data;
            _inputs = inputs;
            _parameters = data.Definition.Parameters.ToDictionary(p => p.Id, p => data.Node.Parameters.GetValueOrDefault(p.Id, p.DefaultValue));
            _seriesInputs = new();
            _rowTemplates = new();
        }

        public IReadOnlyDictionary<string, string> Parameters => _parameters;
        public IReadOnlyDictionary<string, ValueSeries> SeriesInputs => _seriesInputs;
        public IReadOnlyDictionary<string, ParameterReferences.RowTemplate> RowTemplates => _rowTemplates;

        public string? BindWiredValues()
        {
            foreach (var parameter in _data.Definition.Parameters)
                if (_inputs.TryGetValue(parameter.Id, out var input))
                {
                    if (_data.UsesRowSequence(parameter.Id, input))
                    {
                        _parameters.Remove(parameter.Id);
                        continue;
                    }
                    if (input.Result.Series is { } series)
                    {
                        if (input.Template is { } template && ParameterReferences.HasRows(template) &&
                            _data.Definition.FileRowTemplates?.Contains(parameter.Id) == true)
                        {
                            _rowTemplates.Add(parameter.Id, new(template));
                            continue;
                        }
                        if (!parameter.AcceptsSeries)
                            return $"{parameter.Label} requires a scalar value, not a per-file series.";
                        _seriesInputs.Add(parameter.Id, series);
                        if (input.Template is { } seriesTemplate && ParameterReferences.HasRows(seriesTemplate))
                            _rowTemplates.Add(parameter.Id, new(seriesTemplate));
                        continue;
                    }
                    if (input.Result.Scalar is not { } scalar)
                        return $"No value for {parameter.Label}.";
                    if (parameter.Type == PortType.Number && parameter.Choices is { } choices && !parameter.AcceptsChoiceValue(scalar))
                        return $"{parameter.Label} requires a whole-number index from 0 to {choices.Count - 1}.";
                    _parameters[parameter.Id] = scalar;
                }
            return null;
        }

        public string? BindTemplates(CancellationToken token, out IReadOnlyDictionary<string, ParameterReferences.Part[]> stringTemplates,
            out List<string> templateWarnings)
        {
            var templates = new Dictionary<string, ParameterReferences.Part[]>();
            stringTemplates = templates;
            templateWarnings = [];
            var data = _data;
            var inputs = _inputs;
            var values = data.ParameterValues;
            HashSet<string>? authored = null;
            foreach (var parameter in data.Definition.Parameters)
                if (inputs.TryGetValue(parameter.Id, out var signal) && signal.DefaultSource != InputDefaultSource.None &&
                    (FormatsLegacyInputDefault(parameter.Id) ||
                     signal.DefaultSource == InputDefaultSource.PromotedField && values.FormatsInputDefault(parameter)))
                    (authored ??= []).Add(parameter.Id);

            // Only historical receivers should interpret both promoted fields and manually entered
            // Input defaults. Extract JSON Field opts into row rendering, not legacy default authorship.
            bool FormatsLegacyInputDefault(string id) =>
                (data.Node.Kind != ExtractJsonFieldNode.Id && data.Definition.RowSequenceExpressions?.Contains(id) == true) ||
                data.Node.Kind == "rename" || (data.Node.Kind, id) is
                    ("copy" or "set-attribute", "value") or (CompareNode.Id, ValueOperation.Left or ValueOperation.Right);

            bool IsAuthored(string id) => authored?.Contains(id) == true;
            if (authored is not null)
            {
                // Root promotion moves a saved field's text to Input. Resolve it in the
                // receiving field's grammar and reference scope, not as an ordinal-zero scalar.
                var parameters = new Dictionary<string, string>(data.Node.Parameters);
                foreach (var id in authored)
                    parameters[id] = _parameters[id];
                values = new(data.Node with { Parameters = parameters }, data.Definition.Parameters);
            }
            foreach (var parameter in data.Definition.Parameters)
            {
                if (!values.Formats(parameter) ||
                    data.ReferencedParameters?.Contains(parameter.Id) == false)
                    continue;
                var replacementField = values.Syntax(parameter.Id) is ParameterReferences.Grammar.RenameReplacement or ParameterReferences.Grammar.RegexReplacement;
                if (inputs.TryGetValue(parameter.Id, out var input) && !IsAuthored(parameter.Id))
                {
                    if (_seriesInputs.ContainsKey(parameter.Id) || _rowTemplates.ContainsKey(parameter.Id))
                        continue;
                    if (input.Template is { } template && (replacementField || ParameterReferences.HasSequence(template) || ParameterReferences.HasAttributes(template)))
                        templates.Add(parameter.Id, template);
                    else if (replacementField)
                        templates.Add(parameter.Id, ParameterReferences.Opaque(_parameters[parameter.Id]));
                    continue;
                }
                var parts = values.Resolve(parameter.Id, id => !IsAuthored(id) && inputs.TryGetValue(id, out var signal)
                    ? ReferenceParts(data, id, signal, data.Definition.RowSequenceExpressions?.Contains(parameter.Id) == true) : null);
                if (ParameterReferences.HasRows(parts) && data.Definition.FileRowTemplates?.Contains(parameter.Id) == true)
                {
                    _rowTemplates.Add(parameter.Id, new(parts));
                    continue;
                }
                if (ParameterReferences.HasRows(parts))
                {
                    if (!parameter.AcceptsSeries)
                        return $"{parameter.Label} requires a scalar value, not a per-file series.";
                    _seriesInputs.Add(parameter.Id, ParameterReferences.RowSeries(parts, token, out var warning)!);
                    if (warning is not null) templateWarnings.Add(warning);
                    _rowTemplates.Add(parameter.Id, new(parts));
                    continue;
                }
                var sequence = ParameterReferences.HasSequence(parts);
                var attributes = ParameterReferences.HasAttributes(parts);
                if (attributes || sequence && data.Definition.RowSequenceExpressions?.Contains(parameter.Id) == true && ParameterReferences.HasExpression(parts))
                    _parameters.Remove(parameter.Id);
                else
                    _parameters[parameter.Id] = ParameterReferences.Format(parts, token: token);
                if (replacementField || sequence || attributes)
                    templates.Add(parameter.Id, parts);
            }
            return null;
        }

        public IReadOnlyDictionary<string, PortType> ResolveValueTypes(Plan plan, int index)
        {
            var inputs = _inputs;
            return _data.Definition.Parameters.ToDictionary(p => p.Id, p =>
                p.AcceptsAnyValueType && inputs.ContainsKey(p.Id) &&
                (plan.Links.TryGetValue((index, p.Id), out var link) || plan.PreviewLinks.TryGetValue((index, p.Id), out link))
                    ? plan.Nodes[link.From].Outputs.Single(port => port.Id == link.Source).Type : p.Type);
        }
    }

    private Signal ResolveBinding(Settings parent, GraphPort port, IReadOnlyDictionary<string, Signal> inputs)
    {
        if (port.Parameter is null)
            return new(new([], $"Connect {port.Label} to {parent.Definition.Name}."), _epoch);
        var used = new List<Signal>();
        NodeResult result;
        var scalarRenderFailed = false;
        ParameterReferences.Part[]? template = null;
        try
        {
            template = parent.ParameterValues.Resolve(port.Id, id =>
            {
                if (!inputs.TryGetValue(id, out var signal)) return null;
                used.Add(signal);
                return ReferenceParts(parent, id, signal, allowRowSequence: true);
            });
            if (ParameterReferences.RowSeries(template, token, out var warning) is { } series)
                result = new([], Warning: warning) { Series = series };
            else
            {
                try { result = new([], Scalar: ParameterReferences.Format(template, token: token)); }
                catch (FormatException error) when (ParameterReferences.HasAttributes(template) ||
                    ParameterReferences.HasSequence(template) && ParameterReferences.HasExpression(template))
                {
                    // A scalar still fails at ordinal zero. Row-aware consumers can use the parsed
                    // template instead, and diagnose that failure on the affected file occurrence.
                    result = new([], error.Message);
                    scalarRenderFailed = true;
                }
            }
        }
        catch (PreviewDeferredException error) when (!execute) { result = new([], error.Message) { PreviewDeferred = true }; }
        catch (FormatException error) { result = new([], error.Message); }
        if (!execute && used.Any(input => input.Result.HasLocalPreviewValues))
            result = MarkLocalPreview(result);
        return new(result, _epoch, execute ? null : MutationAncestry.Combine(used, null), template, scalarRenderFailed && !result.PreviewDeferred);
    }

    private static ParameterReferences.Part[] ReferenceParts(Settings data, string id, Signal signal, bool allowRowSequence = false)
    {
        var result = signal.Result;
        var parameter = data.Definition.Parameters.Single(parameter => parameter.Id == id);
        var label = parameter.Label;
        if (result.PreviewDeferred)
            throw new PreviewDeferredException(result.Error ?? LocalPreviewOnly);
        if (signal.ScalarRenderFailed && signal.Template is { } deferred && data.ParameterValues.Formats(parameter) &&
            (allowRowSequence || ParameterReferences.HasAttributes(deferred)))
            return deferred;
        if (result.Error is { } error)
            throw new FormatException($"Parameter reference {{{ParameterReferences.Name(label)}}}: {error}");
        if (result.Series is { } series)
            return signal.Template is { } template && ParameterReferences.HasRows(template)
                ? template : [new(ParameterReferences.PartKind.Row, "", series)];
        if (result.Scalar is not { } scalar)
            throw new FormatException($"Parameter reference {{{ParameterReferences.Name(label)}}} requires a scalar value, not a per-file series or missing value.");
        return data.ParameterValues.Formats(parameter)
            ? signal.Template ?? ParameterReferences.Opaque(scalar) : ParameterReferences.Opaque(scalar);
    }
}
