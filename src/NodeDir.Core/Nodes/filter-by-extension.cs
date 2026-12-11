namespace NodeDir.Core;

internal static class FilterByExtensionNode
{
    public static NodeDefinition Definition { get; } = new("filter-by-extension", "Filter by Extension", "Keep files with the specified extension",
        PortType.Files, PortType.Files, [new("value", "EXTENSION", PortType.String, ".jpg")], Evaluate)
    { RowSequenceExpressions = new HashSet<string> { "value" } };

    private static NodeResult Evaluate(NodeContext context)
    {
        var rowAttributes = context.HasAttributeReferences("value");
        var extension = rowAttributes && context.Input is not null ? null : context.Value("value").Trim();
        if (extension is not null && !IsExtension(extension))
            return new([], "Enter a file extension such as .jpg.");
        if (context.Input is not { } input)
        {
            var files = context.ReadFiles();
            var sequence = new ParameterReferences.Ordinals();
            return context.Selection(files, files.Where(path => Matches(path, sequence.Next(false))).ToArray());
        }
        var rows = context.ReadFileRows();
        var numbers = context.SequenceNumbers(input, rows);
        return context.SelectionRows(rows, rows.Where((row, index) => Matches(input.Files[row], numbers[index], new(input, row))).ToArray());

        bool Matches(string path, int number, ExpressionRow? row = null) => string.Equals(Path.GetExtension(path),
            number == 0 && !rowAttributes ? extension : context.Value("value", number, row).Trim(), StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsExtension(string value) => value.Length >= 2 && value[0] == '.' && value.LastIndexOf('.') == 0
        && value.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && !value.Any(char.IsWhiteSpace);

    public static IReadOnlyList<string> FilterExtension(IEnumerable<string> paths, string extension)
        => paths.Where(path => string.Equals(Path.GetExtension(path), extension, StringComparison.OrdinalIgnoreCase)).ToArray();
}