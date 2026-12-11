using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace NodeDir.Core;

internal static class RunToolNode
{
    internal const string Id = "run-tool", Expression = "expression", Name = "Run Tool", UseShell = "use-shell", FilesIn = "FilesIn";
    internal const string OutputKind = "output-kind";
    private const string Batch = "batch", OutputPath = "output-path";
    private const string Original = "original", FileOutput = "file", FolderOutput = "folder";
    private const string StagedOutput = "StagedOutput";
    private const string StagedOutputFolder = "StagedOutputFolder";
    private const string RelativeStagedOutput = "relative-staged-output";
    private const string InputPrefix = "Input";

    internal static NodeDefinition Definition { get; } = new(Id, Name,
        "Run an approved command such as magick identify {FilesIn} once per file. Use {A} or {InputA} for a scalar or per-file input. Use Shell opts into Windows PowerShell; placeholders must be standalone arguments of a simple command. " +
        "Direct commands can return files from a new file or folder at an absolute Output Path. Pass that path to the command separately, " +
        "or use a standalone {StagedOutput} for File or {StagedOutputFolder} for Folder. The tool writes to a temporary location; " +
        "on success NodeDir publishes to a new Output Path without overwriting or retriggering the same Watch session. This does not sandbox the tool. " +
        "Relative Staged Output runs in the private staging directory and passes only the staged filename for {StagedOutput}. " +
        "Batch runs a direct command once, expanding each standalone {FilesIn} to one argument per current file in selection order. Other arguments and Output Path use scalar values or the first eligible row, but attached attribute references require exactly one eligible row. " +
        "If a tool starts but needs administrator privileges for its work, use Open with Administrator Privileges before running the project.",
        PortType.Files, PortType.Files, [new(Expression, "Expression", PortType.String, "", Connectable: false, Multiline: true),
            new(UseShell, "Use Shell", PortType.Boolean, "false", Connectable: false, Optional: true),
            new(OutputKind, "Output Kind", PortType.String, Original, Connectable: false, Choices: [Original, FileOutput, FolderOutput], Optional: true),
            new(OutputPath, "Output Path", PortType.String, "", AcceptsSeries: true, Optional: true),
            new(Batch, "Batch", PortType.Boolean, "false", Optional: true),
            new(RelativeStagedOutput, "Relative Staged Output", PortType.Boolean, "false", Connectable: false, Optional: true)],
        Evaluate, HasEffects: true, FileInputLabel: "Files In", PrimaryOutput: new(NodeDefinition.FilesPort, "Files", PortType.Files))
    {
        AdditionalParameters = BuildStringNode.DynamicParameters,
        DynamicParametersAfterFields = true,
        FileRowTemplates = new HashSet<string> { OutputPath },
        ReferencedInputs = ReferencedInputs
    };

    private static string[] ReferencedInputs(IReadOnlyDictionary<string, string> parameters)
    {
        string[] required = parameters.GetValueOrDefault(OutputKind, Original) == Original
            ? [NodeDefinition.FilesPort, Batch]
            : [NodeDefinition.FilesPort, Batch, OutputPath];
        try
        {
            var expression = parameters.GetValueOrDefault(Expression, "");
            var inputs = UsesShell(parameters)
                ? ReadShell(expression, parameters.ContainsKey).Inputs
                : ReadCommand(expression).Arguments.SelectMany(parts => parts)
                    .Where(part => part.Kind == ParameterReferences.PartKind.Reference)
                    .Select(part => ParameterId(part.Text)).OfType<string>().Where(parameters.ContainsKey);
            return [.. required, .. inputs.Distinct()];
        }
        catch (FormatException) { return required; }
        catch (IOException) { return required; }
    }

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.Input is not { } input)
            return new([], "Connect a file list to Run Tool.");
        var outputKind = context.Value(OutputKind);
        if (outputKind is not (Original or FileOutput or FolderOutput))
            return new([], "Run Tool Output Kind must be original, file, or folder.");
        var returnsOriginals = outputKind == Original;
        var folderOutput = outputKind == FolderOutput;
        var rows = Enumerable.Range(0, input.Files.Count).ToArray();
        if (context.Preview is not null)
            return (returnsOriginals
                ? context.SelectionRows(rows, rows, "Preview only: Run Tool did not launch. Showing the input files, not tool results.")
                : new NodeResult([], Warning: "Preview only: Run Tool did not launch. Output files are available only after Run."))
                with { HasLocalPreviewValues = true };

        var expression = context.Value(Expression);
        var permission = context.RunTool ?? throw new IOException("Run Tool requires explicit approval before Run.");
        var batch = context.Value(Batch) == "true";
        var useShell = context.Value(UseShell) == "true";
        var relativeStagedOutput = context.Value(RelativeStagedOutput) == "true";
        if ((!returnsOriginals || batch) && useShell)
            return new([], "Run Tool requires a direct command for Batch or new outputs; disable Use Shell.");
        var shell = useShell ? ReadShell(expression, context.ValueTypes.ContainsKey) : null;
        var command = shell is null ? ReadCommand(expression) : null;
        var executable = command is null ? null : ResolveExecutable(command.Executable);
        var stageOutput = false;
        if (shell is not null)
            permission.RequireShellApproval(shell.Authored);
        else
        {
            permission.RequireApproval(executable!);
            var arguments = command!.Arguments;
            var stagedFileReferences = arguments.SelectMany(parts => parts).Count(part => IsReference(part, StagedOutput));
            var stagedFolderReferences = arguments.SelectMany(parts => parts).Count(part => IsReference(part, StagedOutputFolder));
            if (stagedFolderReferences > 0 && (outputKind != FolderOutput || stagedFileReferences != 0 ||
                stagedFolderReferences != 1 || !arguments.Any(argument => IsStandaloneReference(argument, StagedOutputFolder))))
                return new([], "Run Tool requires exactly one standalone {StagedOutputFolder} argument with Output Kind set to folder, without {StagedOutput}.");
            if (stagedFileReferences > 0 && (outputKind != FileOutput || stagedFileReferences != 1 ||
                !arguments.Any(argument => IsStandaloneReference(argument, StagedOutput))))
                return new([], "Run Tool requires exactly one standalone {StagedOutput} argument with Output Kind set to file.");
            stageOutput = stagedFileReferences > 0 || stagedFolderReferences > 0;
            var unknown = arguments.SelectMany(parts => parts).FirstOrDefault(part => part.Kind == ParameterReferences.PartKind.Reference &&
                part.Text is not (FilesIn or StagedOutput or StagedOutputFolder) && (ParameterId(part.Text) is not { } id || !context.ValueTypes.ContainsKey(id)));
            if (unknown.Kind == ParameterReferences.PartKind.Reference)
                return new([], $"Unknown Run Tool argument reference {{{unknown.Text}}}. Escape literal braces as {{ and }} by doubling them.");
            if (batch && (!command.Arguments.Any(IsFilesArgument) || command.Arguments.Any(argument => !IsFilesArgument(argument) && argument.Any(IsFilesReference))))
                return new([], "Run Tool Batch requires standalone {FilesIn} arguments; do not embed {FilesIn} in an argument.");
        }
        if (relativeStagedOutput && (!stageOutput || outputKind != FileOutput))
            return new([], "Relative Staged Output requires {StagedOutput} with Output Kind set to file.");

        var selected = new List<int>();
        var outputs = new List<(string Path, string Root)>();
        var diagnostics = new List<NodeDiagnostic>();
        var ordinals = new ParameterReferences.Ordinals();

        if (batch)
        {
            var eligibleRows = new List<int>();
            var firstOrdinal = 0;
            foreach (var row in rows)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                if (input.IsPlaceholderAt(row))
                    continue;
                var ordinal = ordinals.Next(false);
                if (!IsEligible(row))
                {
                    diagnostics.Add(new(input.Files[row], "The input must be a current absolute file path.", Skipped: false));
                    continue;
                }
                if (eligibleRows.Count == 0)
                    firstOrdinal = ordinal;
                eligibleRows.Add(row);
            }
            if (eligibleRows.Count > 0)
                Execute(eligibleRows[0], firstOrdinal, eligibleRows);
        }
        else
        {
            foreach (var row in rows)
                if (!input.IsPlaceholderAt(row))
                    Execute(row, ordinals.Next(false));
        }

        if (!returnsOriginals)
            return new(outputs.Select(output => output.Path).ToArray())
            {
                Effect = new(Name, "succeeded", outputs.Count, diagnostics),
                FileRoots = outputs.Select(output => output.Root).ToArray(),
                FileEpochs = Enumerable.Repeat(context.CurrentEpoch, outputs.Count).ToArray()
            };
        return context.SelectionRows(rows, selected) with
        {
            Effect = new(Name, "succeeded", selected.Count, diagnostics),
            FileEpochs = selected.Select(row => input.FileEpochAt(row, context.FileSelectionEpoch)).ToArray()
        };

        bool IsEligible(int row) => Path.IsPathFullyQualified(input.Files[row]) && context.IsCurrentFile(row) && File.Exists(input.Files[row]);

        void Execute(int row, int ordinal, IReadOnlyList<int>? batchRows = null)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var path = input.Files[row];
            RunToolStaging? staging = null;
            try
            {
                if (!IsEligible(row))
                    throw new IOException("The input must be a current absolute file path.");
                string? Value(string id) => context.ValueAt(id, input, row, ordinal, bindAttributes: batchRows is not { Count: > 1 });
                var destination = returnsOriginals ? null : RequireAbsentOutput(Value(OutputPath), context, folderOutput, stageOutput);
                if (stageOutput)
                    staging = new(destination!, folderOutput);
                var exitCode = shell is not null
                    ? permission.RunShell(shell, path, Value, context.PathBase, context.ToolExecution, context.CancellationToken)
                    : permission.Run(DirectStart(executable!, command!, path, ordinal, Value,
                        batchRows?.Select(index => input.Files[index]), staging?.OutputPath, relativeStagedOutput),
                        context.ToolExecution, context.CancellationToken);
                if (exitCode != 0)
                    throw new IOException($"Tool exited with exit code {exitCode}.");
                if (batchRows is not null)
                {
                    var missing = false;
                    foreach (var index in batchRows)
                    {
                        var original = input.Files[index];
                        if (!File.Exists(original))
                        {
                            diagnostics.Add(new(original, "The tool succeeded but the original input file no longer exists.", Skipped: false));
                            missing = true;
                        }
                        else if (returnsOriginals)
                            selected.Add(index);
                    }
                    if (missing)
                        return;
                }
                else if (!File.Exists(path))
                    throw new IOException("The tool succeeded but the original input file no longer exists.");
                if (batchRows is null && returnsOriginals)
                    selected.Add(row);
                if (destination is not null)
                {
                    if (staging is null)
                        outputs.AddRange(ReadOutputs(destination, folderOutput, context));
                    else if (folderOutput)
                    {
                        var files = ReadOutputs(staging.OutputPath, true, context, stagedFolder: true);
                        if (files.Length == 0)
                            throw new IOException("Run Tool staged output folder does not contain any files.");
                        context.CancellationToken.ThrowIfCancellationRequested();
                        // The complete tree is moved to a fresh child directory. Watch Folder
                        // is nonrecursive, so none of its files is a new watched entry.
                        staging.PublishFolder(destination);
                        outputs.AddRange(files.Select(file =>
                            (Path.Combine(destination, Path.GetRelativePath(staging.OutputPath, file.Path)), destination)));
                    }
                    else
                    {
                        VerifyOutputFile(staging.OutputPath);
                        context.CancellationToken.ThrowIfCancellationRequested();
                        var publish = context.PublishStagedFile ?? FileSafety.TryMoveWithoutOverwrite;
                        if (!publish(staging.OutputPath, destination))
                            throw new IOException($"Run Tool Output Path already exists: '{destination}'.");
                        outputs.Add((destination, Path.GetDirectoryName(destination)!));
                    }
                }
            }
            catch (Exception error) when (error is FormatException or InvalidOperationException or Win32Exception || FileSafety.IsFileError(error))
            {
                diagnostics.Add(new(path, error.Message, Skipped: false));
            }
            finally
            {
                try { staging?.Dispose(); }
                catch (Exception error) when (FileSafety.IsFileError(error))
                {
                    var message = $"Could not clean up Run Tool staging at '{staging!.OutputPath}': {error.Message}";
                    Trace.TraceWarning(message);
                    diagnostics.Add(new(path, message, Skipped: false));
                }
            }
        }
    }

    private static string RequireAbsentOutput(string? path, NodeContext context, bool folderOutput, bool staged)
    {
        if (folderOutput && path is not null)
            path = Path.TrimEndingDirectorySeparator(path);
        if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path) || Path.GetDirectoryName(path) is not { } folder ||
            Path.GetFileName(path) is not { Length: > 0 } name || !ArchiveFiles.IsSafeName(name))
            throw new IOException("Run Tool Output Path must be an absolute local path with an ordinary name.");
        var (_, key) = FileEntryKeys.GetLocalDestination(folder, context.PathBase, preview: false, Name, requireOrdinaryFolders: true);
        if (!staged || context.PublishStagedFile is null)
            context.CheckWatchDestination?.Invoke(key);
        var destination = Path.Combine(key, name);
        if (FileSafety.ReadAttributes(destination) is not null)
            throw new IOException($"Run Tool Output Path already exists: '{destination}'.");
        return destination;
    }

    private static (string Path, string Root)[] ReadOutputs(string destination, bool folderOutput, NodeContext context, bool stagedFolder = false)
    {
        if (!folderOutput)
        {
            VerifyOutputFile(destination);
            return [(destination, Path.GetDirectoryName(destination)!)];
        }
        var files = new List<string>();
        var pending = new Stack<string>();
        pending.Push(destination);
        var options = new EnumerationOptions
        {
            AttributesToSkip = stagedFolder ? 0 : FileAttributes.ReparsePoint | FileAttributes.Device,
            IgnoreInaccessible = false
        };
        while (pending.TryPop(out var directory))
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            FileEntryKeys.GetLocalDestination(directory, context.PathBase, preview: false, Name, requireOrdinaryFolders: true);
            using var scope = stagedFolder ? new ArchiveFiles.DirectoryScope(directory, create: false) : null;
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory, "*", options))
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                // Enumerated names are literal directory entries, not authored paths or DOS aliases.
                var name = Path.GetFileName(entry);
                if (name.Length is not (> 0 and <= 255) || !FileSafety.IsValidFilename(name) || name.IndexOfAny(['/', '\\', ':']) >= 0 ||
                    FileSafety.ReadAttributes(entry) is not { } attributes ||
                    (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                {
                    if (stagedFolder)
                        throw new IOException($"Run Tool staged output contains an invalid entry or link: '{entry}'.");
                    continue;
                }
                if (attributes.HasFlag(FileAttributes.Directory))
                    pending.Push(entry);
                else
                    files.Add(entry);
            }
        }
        return files.Order(StringComparer.OrdinalIgnoreCase).ThenBy(path => path, StringComparer.Ordinal)
            .Select(file => (file, destination)).ToArray();
    }

    private static void VerifyOutputFile(string path)
    {
        OpenWithNode.VerifyFile(path, "Output", Name);
        if (FileSafety.ReadAttributes(path)?.HasFlag(FileAttributes.Device) == true)
            throw new IOException($"Run Tool Output must be an ordinary file: '{path}'.");
    }

    internal static bool UsesShell(IReadOnlyDictionary<string, string> parameters) => parameters.GetValueOrDefault(UseShell) == "true";

    internal static RunToolPowerShell ReadShell(string expression, Func<string, bool> hasParameter) =>
        RunToolPowerShell.Parse(expression, name => ParameterId(name) is { } id && hasParameter(id) ? id : null);

    internal static ProcessStartInfo StartInfo(string executable, string folder) => new(executable)
    {
        UseShellExecute = false, WorkingDirectory = folder, CreateNoWindow = true,
        RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
    };

    private static bool IsFilesReference(ParameterReferences.Part part) => part.Kind == ParameterReferences.PartKind.Reference && part.Text == FilesIn;
    private static bool IsFilesArgument(ParameterReferences.Part[] parts) => parts is [var part] && IsFilesReference(part);

    private static bool IsReference(ParameterReferences.Part part, string reference) =>
        part.Kind == ParameterReferences.PartKind.Reference && part.Text == reference;
    private static bool IsStandaloneReference(ParameterReferences.Part[] parts, string reference) =>
        parts is [var part] && IsReference(part, reference);

    private static ProcessStartInfo DirectStart(string executable, Command command, string path, int ordinal, Func<string, string?> value,
        IEnumerable<string>? batchPaths, string? stagedPath, bool relativeStagedOutput)
    {
        var start = StartInfo(executable, Path.GetDirectoryName(relativeStagedOutput ? stagedPath : executable)!);
        var remaining = 30_000;
        foreach (var argument in command.Arguments)
        {
            if (stagedPath is not null && (IsStandaloneReference(argument, StagedOutput) || IsStandaloneReference(argument, StagedOutputFolder)))
            {
                AddArgument(relativeStagedOutput ? Path.GetFileName(stagedPath) : stagedPath);
                continue;
            }
            if (batchPaths is not null && IsFilesArgument(argument))
            {
                foreach (var file in batchPaths)
                    AddArgument(file);
                continue;
            }
            AddArgument(ParameterReferences.Format(argument.Select(part => part.Kind != ParameterReferences.PartKind.Reference ? part :
                new ParameterReferences.Part(ParameterReferences.PartKind.Literal, part.Text == FilesIn ? path :
                    value(ParameterId(part.Text)!) ?? throw new FormatException($"No value for {{{part.Text}}} on this input file."))).ToArray(), ordinal));
        }
        // Revalidate on each launch: a preceding invocation could have moved or replaced the executable.
        OpenWithNode.VerifyFile(executable, "Executable", Name);
        return start;

        void AddArgument(string argument)
        {
            remaining -= argument.Length + 1;
            if (remaining < 0 || argument.Contains('\0'))
                throw new FormatException("Expanded Run Tool arguments are too long or contain a null character.");
            start.ArgumentList.Add(argument);
        }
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
