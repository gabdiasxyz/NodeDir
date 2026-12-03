using System.Security.Cryptography;

namespace NodeDir.Core;

internal static class HashFilesNode
{
    private const string Hash = "Hash";
    public const string Id = "hash-files";

    public static NodeDefinition Definition { get; } = new(Id, "Hash Files", "Attach a SHA-256 content hash to readable files",
        PortType.Files, PortType.Files, [], Evaluate);

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.Input is not { } input)
            return new([], "Connect a file list to Hash Files.");

        var token = context.CancellationToken;
        var output = new List<int>();
        var hashes = new Dictionary<int, IComparable>();
        var failures = new List<NodeDiagnostic>();
        for (var row = 0; row < input.Files.Count; row++)
        {
            token.ThrowIfCancellationRequested();
            var path = input.Files[row];
            if (input.IsPlaceholderAt(row))
            {
                output.Add(row);
                if (input.IsFileVisibleAt(row))
                    failures.Add(new(path, "A Watch Folder placeholder has no file contents to hash.", Skipped: true));
                continue;
            }
            try
            {
                using var stream = FileContentReader.Open(context, input, row, "Hash Files", "hash");
                var digest = SHA256.HashDataAsync(stream, token).GetAwaiter().GetResult();
                hashes.Add(output.Count, Convert.ToHexString(digest));
                output.Add(row);
            }
            catch (Exception error) when (error is not PreviewDeferredException && FileSafety.IsFileError(error))
            {
                failures.Add(new(path, error.Message, Skipped: false));
            }
        }

        var result = input.SelectRows(output).AsSelection();
        var attributes = FileAttributeValues.Copy(input);
        attributes.Remove(Hash);
        var rowAttributes = result.RowAttributes?.Without(Hash) ?? new();
        rowAttributes.Add(Hash, hashes);
        return result with
        {
            Error = null, Warning = null, Attributes = attributes, RowAttributes = rowAttributes,
            Effect = new("Hash Files", "hashed", hashes.Count, failures), SelectionEpoch = context.FileSelectionEpoch
        };
    }
}