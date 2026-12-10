using System.Diagnostics;
using System.Globalization;

namespace NodeDir.Core;

/// <summary>Launch permission supplied by the host for an explicit Run or Watch session, never by the project file.</summary>
public sealed class OpenWithAuthorization
{
    private readonly Dictionary<string, bool> _decisions;
    private readonly Action<ProcessStartInfo> _start;
    private readonly Func<string, CancellationToken, bool?>? _approveResolved;
    private static readonly HashSet<string> CommandHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd", "powershell", "powershell_ise", "pwsh", "wscript", "cscript", "mshta", "rundll32",
        "regsvr32", "msiexec", "explorer", "openwith", "bash", "sh", "zsh", "wsl", "python", "pythonw", "py", "node", "ruby", "perl"
    };

    public OpenWithAuthorization(IEnumerable<string> approvedApplications) : this(approvedApplications, StartProcess) { }

    internal OpenWithAuthorization(IEnumerable<string> approvedApplications, Action<ProcessStartInfo> start,
        Func<string, CancellationToken, bool?>? approveResolved = null)
    {
        _decisions = approvedApplications.Select(ApplicationPath).Distinct(StringComparer.Ordinal)
            .ToDictionary(path => path, _ => true, StringComparer.Ordinal);
        _start = start;
        _approveResolved = approveResolved;
    }

    /// <summary>Authorizes resolved executables through a host decision for this run or Watch session.</summary>
    /// <param name="approvedApplications">Executables already approved for the session.</param>
    /// <param name="approveResolved">Returns true for approval, false for a decline, or null if consent is unavailable.</param>
    public static OpenWithAuthorization ForSession(IEnumerable<string> approvedApplications,
        Func<string, CancellationToken, bool?> approveResolved) => new(approvedApplications, StartProcess, approveResolved);

    internal static OpenWithAuthorization ForBackgroundSession(Func<string, CancellationToken, bool?> approveResolved) =>
        new([], start =>
        {
            start.CreateNoWindow = true; // Suppress console creation; GUI applications can still show their UI.
            StartProcess(start);
        }, approveResolved);

    /// <summary>Returns effective executable literals, including promoted subnet inputs, without evaluating providers.</summary>
    public static IReadOnlyList<string> ConfiguredApplications(GraphData graph) =>
        Configurations(graph).Select(ApplicationPath).Distinct(StringComparer.Ordinal).ToArray();

    public static bool ContainsOpenWith(GraphData graph) => graph.Nodes.Any(node =>
        node.Kind == OpenWithNode.Id || node.Network is { } child && ContainsOpenWith(child));

    private static IEnumerable<string> Configurations(GraphData graph,
        Func<BoundaryPort, ParameterReferences.Part[]?>? outerBinding = null, Func<string, bool>? outerWired = null)
    {
        var incoming = graph.Links.ToLookup(link => (link.To, link.Target));
        for (var index = 0; index < graph.Nodes.Length; index++)
        {
            var node = graph.Nodes[index];
            if (node.Kind == OpenWithNode.Id && ResolveLiteral(index, OpenWithNode.Application) is { } literal &&
                !ParameterReferences.HasSequence(literal))
                yield return FormatApplication(literal);
            if (node.Network is { } child)
            {
                var subnetIndex = index;
                foreach (var path in Configurations(child, port => port.Parameter is not null || incoming[(subnetIndex, port.Id)].Any()
                    ? ResolveLiteral(subnetIndex, port.Id) : null, id => incoming[(subnetIndex, id)].Any()))
                    yield return path;
            }
        }

        ParameterReferences.Part[]? ResolveLiteral(int index, string id)
        {
            if (incoming[(index, id)].FirstOrDefault() is { } wired)
                return BoundaryLiteral(wired);
            var node = graph.Nodes[index];
            var values = new ParameterReferences.Values(node, GraphPorts.Describe(node).Parameters);
            try
            {
                return values.Resolve(id, parameter => incoming[(index, parameter)].FirstOrDefault() is { } link
                    ? BoundaryLiteral(link) ?? throw new DynamicApplicationException() : null);
            }
            catch (DynamicApplicationException) { return null; }
            catch (FormatException error) { throw new IOException($"Open With application: {error.Message}", error); }
        }

        ParameterReferences.Part[]? BoundaryLiteral(SavedLink link)
        {
            // Only Input boundaries can be traced without running a provider. A parent wire
            // takes precedence over the local toggle even if its runtime value is blank.
            while (link.Source == GraphPorts.Boundary && graph.Nodes[link.From] is { Kind: GraphPorts.Input, Port: { } port } input)
            {
                if (input.CliInput is { } cli)
                    return cli is { Error: null, Series: null, Scalar: { } scalar } ? ParameterReferences.Opaque(scalar) : null;
                if (outerWired?.Invoke(port.Id) == true)
                    return outerBinding!(port);
                if (incoming[(link.From, InputNode.SetDefault)].Any())
                    return null; // Do not evaluate a provider just to decide which value will be used.
                if (input.Parameters.GetValueOrDefault(InputNode.SetDefault) != "true")
                    return outerBinding?.Invoke(port);
                if (incoming[(link.From, InputNode.DefaultValue)].FirstOrDefault() is not { } fallback)
                    return ParameterReferences.Opaque(input.Parameters.GetValueOrDefault(InputNode.DefaultValue, ""));
                link = fallback;
            }
            return null;
        }
    }

    private static string FormatApplication(ParameterReferences.Part[] literal)
    {
        try { return ParameterReferences.Format(literal); }
        catch (FormatException error) { throw new IOException($"Open With application: {error.Message}", error); }
    }

    private sealed class DynamicApplicationException : Exception;

    internal bool CanConsider(string application) => _approveResolved is not null || _decisions.GetValueOrDefault(application);

    // Evaluations run serially within a Run or Watch session.
    internal bool Allows(string application, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_decisions.TryGetValue(application, out var approved))
            return approved;
        var decision = _approveResolved?.Invoke(application, token);
        token.ThrowIfCancellationRequested();
        if (decision is { } decided)
            _decisions.Add(application, decided);
        return decision == true;
    }

    internal void Start(ProcessStartInfo start) => _start(start);

    internal static string ApplicationPath(string value)
    {
        var path = OrdinaryAbsolutePath(value, "Application");
        if (!Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
            path.Any(c => char.GetUnicodeCategory(c) == UnicodeCategory.Format) ||
            CommandHosts.Contains(Path.GetFileNameWithoutExtension(path)))
            throw new IOException("Application must be a local .exe document viewer or editor, not a command or script host.");
        return path;
    }

    internal static string OrdinaryAbsolutePath(string path, string role)
    {
        if (OperatingSystem.IsWindows())
        {
            path = path.Replace('/', '\\');
            // Reject UNC, devices, alternate streams, trailing dots/spaces, and relative paths before any path lookup.
            if (path.Length <= 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\' ||
                path[3..].Split('\\').Any(name => name.Length == 0 || !FileSafety.IsValidFilename(name)))
                throw new IOException($"{role} requires an absolute local file path: '{path}'.");
        }
        else if (!Path.IsPathFullyQualified(path) || string.IsNullOrEmpty(Path.GetFileName(path)))
            throw new IOException($"{role} requires an absolute local file path: '{path}'.");
        return ProjectPaths.LexicalPath(path, path, Path.GetFullPath);
    }

    private static void StartProcess(ProcessStartInfo start)
    {
        // Dispose the process handle only; the application keeps running independently.
        Process? launched;
        if (OperatingSystem.IsWindows())
        {
            lock (WindowsProcessLaunch.Gate) launched = Process.Start(start);
        }
        else launched = Process.Start(start);
        using var process = launched ?? throw new InvalidOperationException("The application did not start.");
    }
}
