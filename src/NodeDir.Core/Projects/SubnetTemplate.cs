namespace NodeDir.Core;

public static class SubnetTemplate
{
    public const string MoveTemplateId = "move";
    public const string MovePaletteId = "template:" + MoveTemplateId;
    public const string HasFilesTemplateId = "has-files";
    public const string HasFilesPaletteId = "template:" + HasFilesTemplateId;
    public const string SplitByAttributePresencePaletteId = "template:split-by-attribute-presence";
    public const string FindDuplicatesTemplateId = "find-duplicates";
    public const string FindDuplicatesPaletteId = "template:" + FindDuplicatesTemplateId;
    public const string GoRecursiveTemplateId = "go-recursive";
    public const string GoRecursivePaletteId = "template:" + GoRecursiveTemplateId;
    public const string CopyMissingFilesPaletteId = "template:copy-missing-files";
    public const string PrepareHandoffPaletteId = "template:prepare-handoff";
    public const string SelectFileGroupPaletteId = "template:select-file-group";

    public const string OpenFilesByExtensionPaletteId = "template:open-files-by-extension";
    public const string OpenFirstFilePaletteId = "template:open-first-file";
    public const string FilterByNamePaletteId = "template:filter-by-name";
    public const string FilterBySizePaletteId = "template:filter-by-size";
    public const string FilterByTextPaletteId = "template:filter-by-text";

    public static NodeDefinition MovePaletteEntry { get; } = new(MovePaletteId, "Move", "Move files using an editable subnet",
        null, PortType.Files, [], _ => throw new InvalidOperationException("Insert the subnet template first."));

    public static NodeDefinition HasFilesPaletteEntry { get; } = new(HasFilesPaletteId, "Has Files", "Check whether a file selection is nonempty",
        PortType.Files, PortType.Boolean, [], _ => throw new InvalidOperationException("Insert the subnet template first."));

    public static NodeDefinition FindDuplicatesPaletteEntry { get; } = new(FindDuplicatesPaletteId, "Find Duplicates", "Select copies with identical file contents without deleting anything",
        PortType.Files, PortType.Files, [], _ => throw new InvalidOperationException("Insert the subnet template first."));

    public static NodeDefinition GoRecursivePaletteEntry { get; } = new(GoRecursivePaletteId, "Go Recursive", "Read files from a local folder up to a maximum subfolder depth",
        null, PortType.Files, [], _ => throw new InvalidOperationException("Insert the subnet template first."));

    private sealed record Template(NodeDefinition Entry, string Resource);
    private static readonly Dictionary<string, Template> Templates = new[]
    {
        new Template(MovePaletteEntry, "move"),

        new Template(new(OpenFilesByExtensionPaletteId, "Open Files by Extension", "Hand off files with one extension, such as .pdf, to a local application",
            PortType.Files, PortType.Files, [], _ => throw new InvalidOperationException("Insert the subnet template first.")), "open-files-by-extension"),
        new Template(new(OpenFirstFilePaletteId, "Open First File", "Hand off only the first file in the selection to a local application",
            PortType.Files, PortType.Files, [], _ => throw new InvalidOperationException("Insert the subnet template first.")), "open-first-file"),
        new Template(HasFilesPaletteEntry, "has-files"),
        new Template(new(SplitByAttributePresencePaletteId, "Split by Attribute Presence", "Separate files with a named attribute from those without it",
            PortType.Files, PortType.Files, [], _ => throw new InvalidOperationException("Insert the subnet template first.")), "split-by-attribute-presence"),
        new Template(FindDuplicatesPaletteEntry, "find-duplicates"),
        new Template(GoRecursivePaletteEntry, "go-recursive"),
        new Template(new(CopyMissingFilesPaletteId, "Copy Missing Files",
            "Copy paths missing from a separate destination; create needed folders, never update or delete existing files",
            null, PortType.Files, [], _ => throw new InvalidOperationException("Insert the subnet template first.")), "copy-missing-files"),
        FileFilter(PrepareHandoffPaletteId, "Prepare Handoff",
            "Manually archive a rooted file selection with a JSON manifest. Use an existing working folder and a new ZIP path outside the source roots."),
        new Template(new(SelectFileGroupPaletteId, "Select File Group", "Select files in line order and bundle them into one named group",
            null, PortType.FileGroups, [], _ => throw new InvalidOperationException("Insert the subnet template first.")), "select-file-group"),
        FileFilter(FilterByNamePaletteId, "Filter by Name", "Match a literal substring in the normalized filename (including extension), ignoring case"),
        FileFilter(FilterBySizePaletteId, "Filter by Size", "Match files at or above the minimum size in bytes; missing sizes go to Unmatched"),
        FileFilter(FilterByTextPaletteId, "Filter by Text", "Match a literal substring in file contents, ignoring case; unreadable files go to Unmatched"),
        Condition("is-blank", "Is Blank", "Check whether text is empty or contains only whitespace", "is-blank"),
        Condition("all-true", "All True", "Return one Boolean: false if any real value is false; true for an empty list", "all-true"),
        Text("prepend-text", "Prepend Text", "Add a prefix before each text value", "prepend-text"),
        Text("append-text", "Append Text", "Add a suffix after each text value", "append-text"),
        Text("trim-whitespace", "Trim Whitespace", "Remove whitespace at the start and end only", "trim-whitespace"),
        new Template(new("template:edit-json-file", "Edit JSON File", "Replace an existing JSON field and overwrite the selected files only on Run",
            PortType.Files, PortType.Files, [], _ => throw new InvalidOperationException("Insert the subnet template first.")), "edit-json-file"),
        new Template(new("template:check-json-syntax", "Check JSON Syntax", "Separate well-formed JSON files from malformed files without writing",
            PortType.Files, PortType.Files, [], _ => throw new InvalidOperationException("Insert the subnet template first.")), "check-json-syntax"),
        Media("rar", "RAR", "Create a RAR archive from the selected files (WinRAR)"),
        Media("unrar", "Unrar", "Extract a RAR archive into a new folder (WinRAR)"),
        Media("compress-image", "Compress Image", "Write a compressed image copy (ImageMagick)"),
        Media("resize-image", "Resize Image", "Fit an image within a size or stretch it to exact dimensions (ImageMagick)"),
        Media("crop-image", "Crop Image", "Trim pixels from each edge of an image (ImageMagick)"),
        Media("convert-image", "Convert Image", "Write an image in a different file format (ImageMagick)"),
        Media("rotate-image", "Rotate Image", "Rotate an image by a specified angle (ImageMagick)"),
        Media("flip-image", "Flip Image", "Mirror an image (ImageMagick)"),
        Media("change-colorspace-image", "Change Colorspace Image", "Convert to sRGB, Gray, or CMYK and write a TIFF copy (ImageMagick)"),
        Media("strip-image-metadata", "Strip Image Metadata", "Write a copy without embedded metadata (ImageMagick)"),
        Media("image-to-pdf", "Image to PDF", "Convert an image to PDF (img2pdf)"),
        Media("docs-to-pdf", "Docs to PDF", "Export documents such as DOC and DOCX to PDF (LibreOffice)"),
        Media("extract-pdf-page", "Extract PDF Page", "Create a PDF containing a selected page (qpdf)"),
        Media("combine-pdf", "Combine PDF", "Merge selected PDFs in their incoming order (qpdf)"),
        Media("extract-pdf-text", "Extract PDF Text", "Write the text layer of a PDF to a text file (Poppler)"),
        Media("ocr-pdf", "OCR", "Make a scanned PDF searchable (OCRmyPDF and Tesseract)"),
        Media("rotate-pdf", "Rotate PDF", "Rotate PDF pages without rasterizing them (qpdf)"),
        Media("compress-pdf", "Compress PDF", "Recompress PDF streams without downsampling pages (qpdf)"),
        Media("convert-audio", "Convert Audio", "Convert audio into a different format (FFmpeg)"),
        Media("convert-video", "Convert Video", "Convert video and its audio into a different format (FFmpeg)"),
        Media("extract-audio", "Extract Audio", "Save the audio track of a video as a separate file (FFmpeg)"),
        Media("remove-audio-silence", "Remove Audio Silence", "Cut quiet segments from audio or video by volume threshold"),
        Media("extract-frame", "Extract Frame", "Save a video frame as an image at a chosen time (FFmpeg)"),
        Media("add-subtitles", "Add Subtitles", "Match subtitle files to videos by stem and embed selectable subtitles (FFmpeg)"),
        Media("transcribe-audio", "Transcribe Audio", "Transcribe audio or video locally into text or subtitles (Whisper)"),
        Media("trim-media", "Trim Media", "Keep a timed segment of a video or audio file (FFmpeg)"),
        Media("normalize-audio", "Normalize Audio", "Adjust audio to a target loudness (FFmpeg)"),
        Media("mute-video", "Mute Video", "Save a video copy without its audio track (FFmpeg)")
    }.ToDictionary(template => template.Entry.Id);

    internal static IEnumerable<NodeDefinition> PaletteEntries => Templates.Values.Select(template => template.Entry);
    internal static bool IsPaletteEntry(string id) => Templates.ContainsKey(id);
    internal static SavedNode Instantiate(string id) => Load(Templates[id].Resource);
    internal static string? PaletteIconId(string? templateId) => templateId is not null && IsPaletteEntry("template:" + templateId)
        ? "template:" + templateId : null;

    private static Template Condition(string id, string name, string description, string resource) =>
        new(new("template:" + id, name, description, null, PortType.Boolean, [],
            _ => throw new InvalidOperationException("Insert the subnet template first.")), resource);

    private static Template Text(string id, string name, string description, string resource) =>
        new(new("template:" + id, name, description, null, PortType.String, [],
            _ => throw new InvalidOperationException("Insert the subnet template first.")), resource);

    private static Template FileFilter(string paletteId, string name, string description) =>
        new(new(paletteId, name, description, PortType.Files, PortType.Files, [],
            _ => throw new InvalidOperationException("Insert the subnet template first.")), paletteId["template:".Length..]);

    private static Template Media(string id, string name, string description) => FileFilter("template:" + id, name, description);

    public static SavedNode Move() => Load("move");
    public static SavedNode HasFiles() => Load("has-files");
    public static SavedNode FindDuplicates() => Load("find-duplicates");
    public static SavedNode GoRecursive() => Load("go-recursive");

    /// <summary>Metadata for a shipped subnet template, keyed by its palette ID, not its saved node kind.</summary>
    public sealed record CatalogEntry(string PaletteId, string Name, string Description);

    public static IEnumerable<CatalogEntry> Catalog => PaletteEntries.Select(entry => new CatalogEntry(entry.Id, entry.Name, entry.Description));

    /// <summary>Read the original embedded .ndir document for an exact palette ID, without instantiating or running it.</summary>
    public static string ReadDocument(string paletteId) => ReadResource(Templates[paletteId].Resource);

    private static SavedNode Load(string resourceId) => ProjectFile.Parse(ReadResource(resourceId)).Graph.Nodes.Single();

    private static string ReadResource(string resourceId)
    {
        using var resource = typeof(SubnetTemplate).Assembly.GetManifestResourceStream($"NodeDir.{resourceId}.ndir")
            ?? throw new InvalidOperationException($"The {resourceId} subnet template is missing.");
        using var reader = new StreamReader(resource);
        return reader.ReadToEnd();
    }
}
