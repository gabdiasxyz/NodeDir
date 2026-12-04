namespace NodeDir.Core;

internal static class CreateFolderNode
{
    internal const string Id = "create-folder";
    private const string Name = "Create Folder";
    public static NodeDefinition Definition { get; } = new(Id, Name, "Create a local folder on Run and return its full path",
        null, PortType.String, [new("value", "FOLDER PATH", PortType.String, "", IsFolder: true)], Evaluate, HasEffects: true)
    { PrimaryOutputIsAbsolutePath = true };

    private static NodeResult Evaluate(NodeContext context)
    {
        var operand = FileEntryKeys.TrimFolderOperand(context.Value("value"));
        if (operand.Length == 0)
            return new([], "Enter a folder path.");
        var (destination, key) = FileEntryKeys.GetLocalDestination(operand, context.PathBase, context.Preview is not null, Name);
        context.CheckWatchDestination?.Invoke(key);
        context.CancellationToken.ThrowIfCancellationRequested();
        var created = context.Preview is { } preview ? preview.PlanFolder(key)
            : context.Journal?.CreateFolders(key) ?? CreateFolder(context.CheckWatchDestination is null ? destination : key);
        var warning = context.Preview is not null && created ? "Will create folder on Run." : null;
        return new([], Scalar: destination, Warning: warning)
        {
            Effect = new(Name, "created", created ? 1 : 0, created ? [] :
                [new(destination, context.Preview?.IsPlannedFolder(key) == true ? "Folder is already planned." : "Folder already exists.", Skipped: true)])
        };
    }

    private static bool CreateFolder(string destination)
    {
        if (FileSafety.ReadAttributes(destination) is { } attributes)
        {
            if (!attributes.HasFlag(FileAttributes.Directory))
                throw new IOException($"A file occupies the destination folder path: {destination}");
            return false;
        }
        Directory.CreateDirectory(destination);
        return true;
    }
}
