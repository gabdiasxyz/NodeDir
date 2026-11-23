using NodeDir.Core;

var missingExtensions = new SortedSet<string>(StringComparer.Ordinal);
var emptyExtensions = new SortedSet<string>(StringComparer.Ordinal);
var commands = new Dictionary<string, (string Usage, Func<string[], Action<FileWorkflow>?> Bind)>
{
    ["goto"] = ("<folder>", values => values is [var folder] && !string.IsNullOrWhiteSpace(folder)
        ? flow => flow.GoTo(folder) : null),
    ["scan"] = ("<extension>", values => values is [var extension] && IsExtension(extension)
        ? flow => flow.Scan(extension) : null),
    ["sort"] = ("<property> <asc/dsc>", values => values is [var property, var order]
        && !string.IsNullOrWhiteSpace(property) && order is "asc" or "dsc"
        ? flow => Sort(flow, property, descending: order == "dsc") : null),
    ["group-range"] = ("<start> <end>", values => values is [var first, var last]
        && int.TryParse(first, out var start) && start >= 0 && int.TryParse(last, out var end) && end >= start
        ? flow => flow.GroupRange(start, end) : null)
};

if (args is ["--help"] or ["-h"])
{
    Console.WriteLine("Usage: <command> [arguments] [-- <command> [arguments] ...]");
    foreach (var (name, command) in commands)
        Console.WriteLine($"  {name} {command.Usage}");
    return 0;
}

var steps = new List<Action<FileWorkflow>>();
for (var start = 0; ;)
{
    var separator = Array.IndexOf(args, "--", start);
    var end = separator < 0 ? args.Length : separator;
    if (start == end)
        return Error("Expected a command at the start of the pipeline or after --.", 2);

    var name = args[start];
    if (!commands.TryGetValue(name, out var command))
        return Error($"Unknown command: {name}", 2);

    var step = command.Bind(args[(start + 1)..end]);
    if (step is null)
        return Error($"Invalid Syntax: {name} {command.Usage}", 2);

    steps.Add(step);
    if (separator < 0)
        break;
    start = separator + 1;
}

try
{
    var flow = new FileWorkflow(Path.GetPathRoot(Environment.SystemDirectory) ?? Path.GetFullPath("/"));
    foreach (var step in steps)
        step(flow);

    PrintExtensionWarning("Some files in the current group does not support this property:", missingExtensions);
    PrintExtensionWarning("Some files in the current group are empty:", emptyExtensions);
    foreach (var path in flow.Files)
        Console.WriteLine(path);
    return 0;
}
catch (ArgumentException error) when (error.ParamName == "property")
{
    return Error(error.Message.Split(Environment.NewLine, 2)[0], 2);
}
catch (Exception error) when (error is PlatformNotSupportedException or System.Runtime.InteropServices.COMException)
{
    return Error($"Could not sort by Windows property: {error.Message}", 1);
}
catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
{
    return Error($"Could not list the directory: {error.Message}", 1);
}

static bool IsExtension(string value) => value.Length >= 2 && value[0] == '.' && value.LastIndexOf('.') == 0
    && value.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && !value.Any(char.IsWhiteSpace);

static int Error(string message, int code)
{
    Console.Error.WriteLine(message);
    return code;
}

void Sort(FileWorkflow flow, string property, bool descending)
{
    var (missing, empty) = flow.Sort(property, descending);
    missingExtensions.UnionWith(missing.Select(Extension));
    emptyExtensions.UnionWith(empty.Select(Extension));
}

static string Extension(string path) => Path.GetExtension(path).ToLowerInvariant();

static void PrintExtensionWarning(string message, SortedSet<string> extensions)
{
    if (extensions.Count == 0)
        return;

    var suffix = string.Join(", ", extensions.Where(extension => extension.Length > 0));
    Console.WriteLine(suffix.Length == 0 ? message : $"{message} {suffix}");
}
