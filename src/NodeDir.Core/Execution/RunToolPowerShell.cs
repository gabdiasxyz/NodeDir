using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace NodeDir.Core;

internal sealed class RunToolPowerShell(string authored, RunToolPowerShell.Argument[] arguments)
{
    // Stay below CreateProcess's command-line limit after UTF-16 Base64 encoding.
    private const int MaxScriptLength = 11_000;
    private const string Utf8Output = "[System.Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false);\n";
    // Only prefix recognizable command/expression starts. A using/param/attribute or named-block
    // header must stay first. Unknown starts (e.g. escaped heads) stay untouched;
    // those scripts can set Console.OutputEncoding themselves after their headers.
    private static readonly Regex PrefixableStart = new(
        """\A[ \t\r\n]*(?:(?:#[^\r\n]*[\r\n]|<#(?>(?s:.*?)#>))[ \t\r\n]*)*(?:[&$'"(.{0-9]|@[({'"]|\[[A-Za-z_][A-Za-z0-9_.]*\]::|(?!(?:using|param|begin|process|end|dynamicparam)\b)[A-Za-z_][A-Za-z0-9_.-]*(?=[ \t\r\n;|]|\z))""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private const string SafeCharacters = "-A-Za-z0-9_.:/\\\\";
    private static readonly Regex Reference = new(@"\{([A-Za-z0-9]+)\}", RegexOptions.CultureInvariant);
    private static readonly Regex SimpleName = new(@"\A[A-Za-z0-9_][A-Za-z0-9_.-]*\z", RegexOptions.CultureInvariant);
    private static readonly Regex SimpleArgument = new($"\\G[ \\t]+(?:'[{SafeCharacters} ]*'|\"[{SafeCharacters} ]*\"|[{SafeCharacters}]+)(?=[ \\t]|\\z)", RegexOptions.CultureInvariant);
    private static readonly Regex SafeValue = new($"\\A[{SafeCharacters} ]*\\z", RegexOptions.CultureInvariant);
    // Reject obvious evaluators; this is not a sandbox for the approved child programs.
    private static readonly HashSet<string> ScriptInterpreters = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd", "powershell", "pwsh", "call", "Invoke-Expression", "iex", "Invoke-Command", "icm",
        "wscript", "cscript", "mshta", "bash", "sh", "wsl", "python", "python3", "py", "node",
        "Start-Process", "start", "saps"
    };
    // Windows PowerShell 5.1 treats these bare names at the start of a script as language
    // syntax, not command invocations. Contextual keywords that can be commands are omitted.
    private static readonly HashSet<string> StatementNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "begin", "break", "class", "configuration", "continue", "data", "define", "do", "dynamicparam",
        "end", "enum", "exit", "filter", "for", "foreach", "from", "function", "if", "parallel", "process",
        "return", "sequence", "switch", "throw", "trap", "try", "using", "var", "while", "workflow"
    };

    internal readonly record struct Argument(int Offset, int Length, string Name, string? ParameterId);
    internal IEnumerable<string> Inputs => arguments.Select(argument => argument.ParameterId).OfType<string>();
    internal string Authored { get; } = authored;

    internal static RunToolPowerShell Parse(string script, Func<string, string?> parameterId)
    {
        ValidateLength(script);
        if (string.IsNullOrWhiteSpace(script))
            throw new FormatException("Enter a PowerShell command.");

        // Keep control characters that could hide or reorder code out of the consent display.
        foreach (var rune in script.EnumerateRunes())
            if (rune.Value is not ('\r' or '\n' or '\t') && Rune.GetUnicodeCategory(rune) is
                UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                throw new FormatException("Run Tool PowerShell expressions cannot contain hidden control or formatting characters.");

        // Unknown braces belong to PowerShell, not to the Run Tool template language.
        var arguments = new List<Argument>();
        foreach (Match match in Reference.Matches(script))
        {
            var name = match.Groups[1].Value;
            var id = parameterId(name);
            if (name == RunToolNode.FilesIn || id is not null)
                arguments.Add(new(match.Index, match.Length, name, id));
        }
        var simple = TryReadSimpleCommand(script, arguments, out var hasEmptyLiteral);
        if (!simple && arguments.Count > 0)
            throw new FormatException("Run Tool PowerShell placeholders must be standalone arguments in a simple command with a bare command name. " +
                "Do not use placeholders in quotes, pipelines, script blocks, or commands that evaluate or forward script text.");
        if (simple && hasEmptyLiteral)
            throw new FormatException("Run Tool simple PowerShell commands do not support empty quoted arguments: Windows PowerShell may drop them when forwarding to native tools. " +
                "For PowerShell code that uses empty strings, author a script block without Run Tool placeholders.");
        return new(script, arguments.ToArray());
    }

    private static bool TryReadSimpleCommand(string script, List<Argument> arguments, out bool hasEmptyLiteral)
    {
        // Substitutions require a single bare command with simple static arguments and whole,
        // unquoted placeholder arguments. Only check authored empty arguments within that same
        // grammar; unrestricted authored scripts keep their native PowerShell semantics.
        hasEmptyLiteral = false;
        var start = 0;
        while (start < script.Length && script[start] is ' ' or '\t') start++;
        var position = start;
        while (position < script.Length && script[position] is not (' ' or '\t')) position++;
        var name = script[start..position];
        if (!SimpleName.IsMatch(name) || StatementNames.Contains(name) ||
            ScriptInterpreters.Contains(name) || ScriptInterpreters.Contains(Path.GetFileNameWithoutExtension(name)))
            return false;

        var reference = 0;
        while (position < script.Length)
        {
            var next = position;
            while (next < script.Length && script[next] is ' ' or '\t') next++;
            if (next == script.Length) break;
            if (next == position) return false;
            if (reference < arguments.Count && arguments[reference].Offset == next)
            {
                position = next + arguments[reference++].Length;
                if (position != script.Length && script[position] is not (' ' or '\t')) return false;
                continue;
            }
            var literal = SimpleArgument.Match(script, position);
            if (!literal.Success) return false;
            position += literal.Length;
            hasEmptyLiteral |= position == next + 2 && script[next] is '\'' or '"';
        }
        return reference == arguments.Count;
    }

    internal string Bind(string path, Func<string, string?> value)
    {
        if (arguments.Length == 0) return Authored;
        var script = new StringBuilder();
        var previous = 0;
        foreach (var argument in arguments)
        {
            var text = argument.ParameterId is { } id ? value(id) : path;
            if (text is null)
                throw new FormatException($"No value for {{{argument.Name}}} on this input file.");
            if (text.Length == 0)
                throw new FormatException($"The value for {{{argument.Name}}} is empty. " +
                    "Windows PowerShell may drop empty arguments when forwarding to native tools.");
            // Windows PowerShell may forward native arguments through cmd.exe for a .cmd file.
            // A PowerShell string escape alone would not protect that second parse. Keep row data
            // within a non-syntactic alphabet instead of guessing how the child is implemented.
            if (text.Length > MaxScriptLength || !SafeValue.IsMatch(text) || text.EndsWith('\\'))
                throw new FormatException($"The value for {{{argument.Name}}} contains unsupported characters for a PowerShell placeholder. " +
                    "Use ASCII letters, digits, spaces, and _ . : / \\ -; a value cannot end in a backslash.");
            script.Append(Authored, previous, argument.Offset - previous).Append('\'').Append(text).Append('\'');
            if (script.Length > MaxScriptLength) throw TooLong();
            previous = argument.Offset + argument.Length;
        }
        script.Append(Authored, previous, Authored.Length - previous);
        var expanded = script.ToString();
        ValidateLength(expanded);
        return expanded;
    }

    internal static string ResolveShell()
    {
        if (!OperatingSystem.IsWindows())
            throw new IOException("Run Tool PowerShell mode requires Windows.");
        var shell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        OpenWithNode.VerifyFile(shell, "Windows PowerShell executable", RunToolNode.Name);
        return shell;
    }

    internal static ProcessStartInfo StartInfo(string script, string projectFolder)
    {
        var start = RunToolNode.StartInfo(ResolveShell(), projectFolder);
        foreach (var flag in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand" })
            start.ArgumentList.Add(flag);
        // With no console, Windows PowerShell defaults to an OEM code page even for redirected
        // host text. Set the producer to UTF-8 without wrapping the script (which hides failures).
        // Leave $OutputEncoding (stdin sent to native tools) alone; native tools own their encodings.
        var command = PrefixableStart.IsMatch(script) ? Utf8Output + script : script;
        // Windows PowerShell expects UTF-16LE, and encoding keeps authored quotes and newlines intact.
        start.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(command)));
        return start;
    }

    private static void ValidateLength(string script)
    {
        if (script.Length > MaxScriptLength || script.Contains('\0'))
            throw TooLong();
    }

    private static FormatException TooLong() => new("Run Tool PowerShell expression is too long or contains a null character.");
}
