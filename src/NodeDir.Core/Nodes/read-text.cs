using System.Text;

namespace NodeDir.Core;

internal static class ReadTextNode
{
    public const string Id = "read-text";
    private const string Name = "Read Text", TextOutput = "text";
    private static readonly NodeParameter AttributeName = FileAttributeValues.NameParameter with { DefaultValue = "Text", Optional = true };

    public static NodeDefinition Definition { get; } = new(Id, Name,
        "Read text into a named attribute. Supports UTF-8 and BOM-tagged UTF-16/UTF-32; falls back to Windows-1252 only for invalid UTF-8 without a BOM.",
        PortType.Files, PortType.Files, [AttributeName], Evaluate,
        ExtraOutputs: [new(TextOutput, "Text", PortType.String)]);

    private static NodeResult Evaluate(NodeContext context)
    {
        if (context.Input is not { } input)
            return new([], "Connect a file list to Read Text.");

        var name = FileAttributeValues.ReadName(context, AttributeName);
        var contents = new Dictionary<int, IComparable>();
        var diagnostics = new List<NodeDiagnostic>();
        var token = context.CancellationToken;
        for (var row = 0; row < input.Files.Count; row++)
        {
            token.ThrowIfCancellationRequested();
            var path = input.Files[row];
            if (input.IsPlaceholderAt(row))
            {
                if (input.IsFileVisibleAt(row))
                    diagnostics.Add(new(path, "A Watch Folder placeholder has no file contents to read.", Skipped: true));
                continue;
            }

            try
            {
                using var stream = FileContentReader.Open(context, input, row, Name, "read", verifyLocalTextPath: true);
                contents.Add(row, ReadText(stream, token));
            }
            catch (Exception error) when (error is not PreviewDeferredException && FileSafety.IsFileError(error))
            {
                diagnostics.Add(new(path, error.Message, Skipped: false));
            }
        }

        var result = FileAttributeValues.WithRowAttribute(input.AsSelection(), name, contents) with
        {
            Error = null, Warning = null,
            Effect = new(Name, "read", contents.Count, diagnostics), SelectionEpoch = context.FileSelectionEpoch
        };
        return FileAttributeValues.WithSeries(result, context, name, (row, _) => contents.GetValueOrDefault(row), TextOutput);
    }

    private static string ReadText(FileStream stream, CancellationToken token)
    {
        var encoding = FileContentReader.DetectTextEncoding(stream);
        try { return Read(encoding); }
        catch (DecoderFallbackException) when (encoding.Preamble.IsEmpty)
        {
            stream.Position = 0;
            return Read(CodePagesEncodingProvider.Instance.GetEncoding(1252)!);
        }

        string Read(Encoding encoding)
        {
            using var reader = new StreamReader(stream, encoding, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            return reader.ReadToEndAsync(token).GetAwaiter().GetResult();
        }
    }
}