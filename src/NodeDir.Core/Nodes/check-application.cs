namespace NodeDir.Core;

internal static class CheckApplicationNode
{
    internal const string Id = "check-application";
    private const string Name = "Check Application";

    public static NodeDefinition Definition { get; } = new(Id, Name,
        "Check whether a local .exe is available for Open With, without launching or approving it",
        null, PortType.Boolean, [OpenWithNode.ApplicationParameter], Evaluate,
        PrimaryOutput: new("value", "Available", PortType.Boolean));

    private static NodeResult Evaluate(NodeContext context)
    {
        try
        {
            var application = OpenWithAuthorization.ApplicationPath(context.Value(OpenWithNode.Application));
            OpenWithNode.VerifyFile(application, "Application", Name);
            return new([], Scalar: "true");
        }
        catch (Exception error) when (FileSafety.IsFileError(error))
        {
            return new([], Warning: error.Message, Scalar: "false");
        }
    }
}
