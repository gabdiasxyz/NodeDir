using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace NodeDir.Core;

internal static class RunToolNode
{
    internal const string Id = "run-tool", Expression = "expression", Name = "Run Tool", UseShell = "use-shell", FilesIn = "FilesIn";
    private const string InputPrefix = "Input";

    internal static NodeDefinition Definition { get; } = new(Id, Name,
        "Run an approved command such as magick identify {FilesIn} once per file. Use {A} or {InputA} for a scalar or per-file input. Manual Run only. Use Shell opts into Windows PowerShell; placeholders must be standalone arguments of a simple command. " +
        "If a tool starts but needs administrator privileges for its work, use Open with Administrator Privileges before running the project.",
        PortType.Files, PortType.Files, [new(Expression, "Expression", PortType.String, "", Connectable: false, Multiline: true),
            new(UseShell, "Use Shell", PortType.Boolean, "false", Connectable: false, Optional: true)],
        Evaluate, HasEffects: true, FileInputLabel: "Files In", PrimaryOutput: new(NodeDefinition.FilesPort, "Files", PortType.Files))
    {
        AdditionalParameters = BuildStringNode.DynamicParameters,
        DynamicParametersAfterFields = true,
        ReferencedInputs = ReferencedInputs
    };

    private static string[] ReferencedInputs(IReadOnlyDictionary<string, string> parameters)
    {
        try
        {
            var expression = parameters.GetValueOrDefault(Expression, "");
            var inputs = UsesShell(parameters)
                ? ReadShell(expression, parameters.ContainsKey).Inputs
                : ReadCommand(expression).Arguments.SelectMany(parts => parts)
                    .Where(part => part.Kind == ParameterReferences.PartKind.Reference)
                    .Select(part => ParameterId(part.Text)).OfType<string>().Where(parameters.ContainsKey);
            return [NodeDefinition.FilesPort, .. inputs.Distinct()];
        }
        catch (FormatException) { return [NodeDefinition.FilesPort]; }
        catch (IOException) { return [NodeDefinition.FilesPort]; }
    }

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.Input is not { } input)
            return new([], "Connect a file list to Run Tool.");
        var rows = Enumerable.Range(0, input.Files.Count).ToArray();
        if (context.Preview is not null)
            return context.SelectionRows(rows, rows, "Preview only: Run Tool did not launch. Showing the input files, not tool results.")
                with { HasLocalPreviewValues = true };

        var expression = context.Value(Expression);
        var permission = context.RunTool ?? throw new IOException("Run Tool requires explicit approval before Run.");
        var shell = context.Value(UseShell) == "true" ? ReadShell(expression, context.ValueTypes.ContainsKey) : null;
        var command = shell is null ? ReadCommand(expression) : null;
        var executable = command is null ? null : ResolveExecutable(command.Executable);
        if (shell is not null)
            permission.RequireShellApproval(shell.Authored);
        else
        {
            permission.RequireApproval(executable!);
            var unknown = command!.Arguments.SelectMany(parts => parts).FirstOrDefault(part => part.Kind == ParameterReferences.PartKind.Reference &&
                part.Text != FilesIn && (ParameterId(part.Text) is not { } id || !context.ValueTypes.ContainsKey(id)));
            if (unknown.Kind == ParameterReferences.PartKind.Reference)
                return new([], $"Unknown Run Tool argument reference {{{unknown.Text}}}. Escape literal braces as {{ and }} by doubling them.");
        }
        var selected = new List<int>();
        var diagnostics = new List<NodeDiagnostic>();
        var ordinals = new ParameterReferences.Ordinals();

        foreach (var row in rows)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (input.IsPlaceholderAt(row))
                continue;
            var path = input.Files[row];
            var ordinal = ordinals.Next(false);
            try
            {
                if (!Path.IsPathFullyQualified(path) || !context.IsCurrentFile(row) || !File.Exists(path))
                    throw new IOException("The input must be a current absolute file path.");
                string? Value(string id) => context.ValueAt(id, input, row, ordinal);
                var exitCode = shell is not null
                    ? permission.RunShell(shell, path, Value, context.PathBase, context.ToolExecution, context.CancellationToken)
                    : permission.Run(DirectStart(executable!, command!, path, ordinal, Value), context.ToolExecution, context.CancellationToken);
                if (exitCode != 0)
                    throw new IOException($"Tool exited with exit code {exitCode}.");
                if (!File.Exists(path))
                    throw new IOException("The tool succeeded but the original input file no longer exists.");
                selected.Add(row);
            }
            catch (Exception error) when (error is FormatException or InvalidOperationException or Win32Exception || FileSafety.IsFileError(error))
            {
                diagnostics.Add(new(path, error.Message, Skipped: false));
            }
        }
        return context.SelectionRows(rows, selected) with
        {
            Effect = new(Name, "succeeded", selected.Count, diagnostics),
            FileEpochs = selected.Select(row => input.FileEpochAt(row, context.FileSelectionEpoch)).ToArray()
        };
    }

    internal static bool UsesShell(IReadOnlyDictionary<string, string> parameters) => parameters.GetValueOrDefault(UseShell) == "true";

    internal static RunToolPowerShell ReadShell(string expression, Func<string, bool> hasParameter) =>
        RunToolPowerShell.Parse(expression, name => ParameterId(name) is { } id && hasParameter(id) ? id : null);

    internal static ProcessStartInfo StartInfo(string executable, string folder) => new(executable)
    {
        UseShellExecute = false, WorkingDirectory = folder, CreateNoWindow = true,
        RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
    };

    private static ProcessStartInfo DirectStart(string executable, Command command, string path, int ordinal, Func<string, string?> value)
    {
        var start = StartInfo(executable, Path.GetDirectoryName(executable)!);
        var remaining = 30_000;
        foreach (var argument in command.Arguments)
        {
            var expanded = ParameterReferences.Format(argument.Select(part => part.Kind != ParameterReferences.PartKind.Reference ? part :
                new ParameterReferences.Part(ParameterReferences.PartKind.Literal, part.Text == FilesIn ? path :
                    value(ParameterId(part.Text)!) ?? throw new FormatException($"No value for {{{part.Text}}} on this input file."))).ToArray(), ordinal);
            remaining -= expanded.Length + 1;
            if (remaining < 0 || expanded.Contains('\0'))
                throw new FormatException("Expanded Run Tool arguments are too long or contain a null character.");
            start.ArgumentList.Add(expanded);
        }
        // Revalidate on each launch: a preceding invocation could have moved or replaced the executable.
        OpenWithNode.VerifyFile(executable, "Executable", Name);
        return start;
    }

    private static string? ParameterId(string reference)
    {
        var full = reference.StartsWith(InputPrefix, StringComparison.Ordinal) ? reference : InputPrefix + reference;
        return BuildStringNode.IsInputReference(full) ? "input-" + full[InputPrefix.Length..].ToLowerInvariant() : null;
    }

    internal static string ExecutablePath(string executable)
    {
        try { return OpenWithAuthorization.ApplicationPath(executable); }
        catch (IOException error)
        {
            throw new IOException($"Run Tool requires a literal absolute local .exe path (not a shell or script host): '{executable}'.", error);
        }
    }

    internal static string ResolveExecutable(string command)
    {
        if (Path.IsPathFullyQualified(command))
        {
            var absolute = ExecutablePath(command);
            OpenWithNode.VerifyFile(absolute, "Executable", Name);
            return absolute;
        }

        if (command.IndexOfAny(['/', '\\', ':']) >= 0 || !FileSafety.IsValidFilename(command))
            throw new IOException("Run Tool expects a command name on PATH or an absolute local executable path.");

        var extension = Path.GetExtension(command);
        if (extension.Length != 0 && !extension.Equals(".exe", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Run Tool expects an .exe command, not a script or shell command.");
        var name = extension.Length == 0 ? command + ".exe" : command;
        foreach (var entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            var directory = entry.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(directory))
                continue;
            try
            {
                var candidate = ExecutablePath(Path.Combine(directory, name));
                // Validate the drive and each parent before querying the candidate file.
                OpenWithNode.VerifyFile(candidate, "Executable", Name);
                return candidate;
            }
            catch (Exception error) when (FileSafety.IsFileError(error)) { }
        }
        throw new IOException($"Run Tool command '{command}' was not found on PATH as a supported local .exe.");
    }

    internal sealed record Command(string Executable, ParameterReferences.Part[][] Arguments);

    internal static Command ReadCommand(string expression)
    {
        if (expression.Length > 30_000 || expression.Contains('\0'))
            throw new FormatException("Run Tool expression is too long or contains a null character.");
        var tokens = Tokenize(expression);
        if (tokens.Count == 0 || tokens[0].Length == 0)
            throw new FormatException("Enter a command followed by its arguments, such as magick identify {FilesIn}.");
        if (tokens[0].Contains("$(", StringComparison.Ordinal) ||
            ParameterReferences.Scan(tokens[0], expressions: false).Any(part => part.Kind is ParameterReferences.PartKind.Reference or ParameterReferences.PartKind.Sequence))
            throw new FormatException("The executable path must be literal; templates are only allowed in arguments.");
        return new(tokens[0], tokens.Skip(1).Select(text => ParameterReferences.Scan(text, expressions: false)).ToArray());
    }

    // Authored syntax only: whitespace separates arguments outside double quotes. A run of
    // backslashes before a quote follows Windows quoting rules; all other backslashes are literal.
    private static List<string> Tokenize(string expression)
    {
        var tokens = new List<string>();
        var word = new StringBuilder();
        var started = false;
        var quoted = false;
        for (var i = 0; i < expression.Length; i++)
        {
            var c = expression[i];
            if (!quoted && char.IsWhiteSpace(c))
            {
                Finish();
                continue;
            }
            started = true;
            if (c == '\\')
            {
                var first = i;
                while (i + 1 < expression.Length && expression[i + 1] == '\\') i++;
                var count = i - first + 1;
                if (i + 1 < expression.Length && expression[i + 1] == '"')
                {
                    word.Append('\\', count / 2);
                    i++;
                    if (count % 2 == 0) quoted = !quoted;
                    else word.Append('"');
                }
                else word.Append('\\', count);
            }
            else if (c == '"') quoted = !quoted;
            else
            {
                if (!quoted && c is '|' or '&' or '<' or '>' or ';')
                    throw new FormatException("Run Tool does not support pipes, redirection, or chained commands. Quote literal arguments containing these characters.");
                word.Append(c);
            }
        }
        if (quoted)
            throw new FormatException("Run Tool expression has an unclosed double quote.");
        Finish();
        return tokens;

        void Finish()
        {
            if (!started) return;
            tokens.Add(word.ToString());
            word.Clear();
            started = false;
        }
    }
}
