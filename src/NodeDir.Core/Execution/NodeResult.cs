namespace NodeDir.Core;

public sealed class PreviewDeferredException(string message, Exception? cause = null) : IOException(message, cause);

public sealed record NodeDiagnostic(string Path, string Reason, bool Skipped);
public sealed record NodeEffect(string Action, string Verb, int Succeeded, IReadOnlyList<NodeDiagnostic> Diagnostics);

public sealed record NodeResult(IReadOnlyList<string> Files, string? Error = null, string? Warning = null, string? Scalar = null)
{
    public bool PreviewDeferred { get; init; }
    public IReadOnlySet<string>? PlannedFiles { get; init; }
    public NodeEffect? Effect { get; init; }
    public IReadOnlyList<string> InvalidatedPaths { get; init; } = [];
}
