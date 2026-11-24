namespace NodeDir.Desktop;

// Format examples describe groups of properties, not individual support guarantees.
internal static class FilePropertyGuide
{
    private static readonly Dictionary<string, string> Descriptions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["System.Size"] = "File size in bytes.",
        ["System.FileName"] = "Name of the file, including its extension.",
        ["System.FileExtension"] = "Filename suffix, including the dot when present.",
        ["System.FileAttributes"] = "Windows file attribute flags, such as hidden or read-only.",
        ["System.FileOwner"] = "Owner recorded by the file system, when available.",
        ["System.DateCreated"] = "When the file was created.",
        ["System.DateModified"] = "When the file was last modified.",
        ["System.DateAccessed"] = "When the file was last accessed.",
        ["System.ItemPathDisplay"] = "Display path of the file.",
        ["System.ItemFolderPathDisplay"] = "Display path of the containing folder.",
        ["System.ItemNameDisplay"] = "Name shown in Windows Explorer.",
        ["System.ItemType"] = "Windows Shell identifier for the file type.",
        ["System.ItemTypeText"] = "Human-readable file type shown by Windows.",
        ["System.Kind"] = "Windows Shell category, such as picture or music.",
        ["System.ParsingPath"] = "Path or identifier Windows Shell uses to open the item.",
        ["System.Image.HorizontalSize"] = "Image width in pixels.",
        ["System.Image.VerticalSize"] = "Image height in pixels.",
        ["System.Image.Dimensions"] = "Formatted image width and height.",
        ["System.Image.BitDepth"] = "Image color depth in bits per pixel.",
        ["System.Photo.DateTaken"] = "When the photo was captured, not when the file was created.",
        ["System.Photo.CameraManufacturer"] = "Camera manufacturer from the photo metadata.",
        ["System.Photo.CameraModel"] = "Camera model reported by the photo metadata.",
        ["System.Photo.Orientation"] = "Rotation or mirroring recorded for display.",
        ["System.Photo.FocalLength"] = "Lens focal length, in millimeters.",
        ["System.Photo.FocalLengthInFilm"] = "Focal length expressed as a 35 mm equivalent.",
        ["System.Photo.FNumber"] = "Lens aperture expressed as an f-number.",
        ["System.Photo.ExposureTime"] = "Exposure duration, in seconds.",
        ["System.Photo.ExposureBias"] = "Exposure compensation recorded by the camera.",
        ["System.Photo.ExposureProgram"] = "Camera exposure program, such as aperture priority.",
        ["System.Photo.ISOSpeed"] = "ISO sensitivity recorded by the camera.",
        ["System.Photo.Flash"] = "Whether and how the flash fired.",
        ["System.Photo.MeteringMode"] = "Sensor metering mode used for exposure.",
        ["System.Photo.WhiteBalance"] = "White balance mode recorded by the camera.",
        ["System.Photo.DigitalZoom"] = "Digital zoom ratio recorded by the camera.",
        ["System.Photo.LensModel"] = "Lens model recorded in the photo metadata.",
        ["System.Photo.LensManufacturer"] = "Lens maker recorded in the photo metadata.",
        ["System.Image.HorizontalResolution"] = "Horizontal resolution, in dots per inch.",
        ["System.Image.VerticalResolution"] = "Vertical resolution, in dots per inch.",
        ["System.GPS.Latitude"] = "Recorded geographic latitude as a numeric coordinate.",
        ["System.GPS.Longitude"] = "Recorded geographic longitude as a numeric coordinate.",
        ["System.GPS.Altitude"] = "Recorded altitude in meters.",
        ["System.Music.TrackNumber"] = "Track number within the album.",
        ["System.Music.Artist"] = "Performer metadata; Sort uses the first artist.",
        ["System.Music.AlbumArtist"] = "Artist credited for the album as a whole.",
        ["System.Music.AlbumTitle"] = "Title of the album containing the track.",
        ["System.Music.Genre"] = "Musical genre tags.",
        ["System.Music.Composer"] = "Composer metadata; Sort uses the first listed name.",
        ["System.Music.BeatsPerMinute"] = "Tempo reported by the music tags.",
        ["System.Audio.SampleRate"] = "Audio samples per second, in hertz.",
        ["System.Audio.ChannelCount"] = "Number of audio channels.",
        ["System.Audio.EncodingBitrate"] = "Encoded audio bitrate, in bits per second.",
        ["System.Audio.SampleSize"] = "Number of bits in each audio sample.",
        ["System.Media.Duration"] = "Media duration in 100-nanosecond units.",
        ["System.Media.Year"] = "Year recorded in the media metadata.",
        ["System.Media.Publisher"] = "Publisher credited by the media metadata.",
        ["System.Video.FrameWidth"] = "Video frame width in pixels.",
        ["System.Video.FrameHeight"] = "Video frame height in pixels.",
        ["System.Video.FrameRate"] = "Video frame rate, in frames per thousand seconds.",
        ["System.Video.EncodingBitrate"] = "Encoded video bitrate, in bits per second.",
        ["System.Video.TotalBitrate"] = "Combined bitrate of the media streams, in bits per second.",
        ["System.Title"] = "Title stored in the file metadata.",
        ["System.Subject"] = "Subject stored in the file metadata.",
        ["System.Author"] = "Author metadata; Sort uses the first author.",
        ["System.Comment"] = "Comment or description stored in the file metadata.",
        ["System.Keywords"] = "Keyword tags associated with the file.",
        ["System.Category"] = "Category assigned in the file metadata.",
        ["System.Document.RevisionNumber"] = "Revision number stored in the document metadata.",
        ["System.Document.LastAuthor"] = "Last saved-by author reported by the document.",
        ["System.Document.DateCreated"] = "Creation date stored inside the document, not the filesystem date.",
        ["System.Document.DateSaved"] = "Last save date recorded inside the document.",
        ["System.Document.PageCount"] = "Page count reported by the document metadata.",
        ["System.Document.WordCount"] = "Word count reported by the document metadata.",
        ["System.Document.CharacterCount"] = "Character count reported by the document metadata.",
        ["System.Document.LineCount"] = "Line count reported by the document metadata.",
        ["System.Document.ParagraphCount"] = "Paragraph count reported by the document metadata.",
        ["System.Document.Template"] = "Template used to create the document.",
        ["System.Document.SlideCount"] = "Number of slides reported by the presentation.",
        ["System.Document.HiddenSlideCount"] = "Number of hidden slides reported by the presentation.",
        ["System.FileDescription"] = "Description from the Windows executable version resource.",
        ["System.FileVersion"] = "File version from the Windows executable version resource.",
        ["System.ProductName"] = "Product name stored in the executable version resource.",
        ["System.ProductVersion"] = "Product version stored in the executable version resource.",
        ["System.Company"] = "Company associated with the file, from available metadata.",
        ["System.Copyright"] = "Copyright statement associated with the file.",
        ["System.MIMEType"] = "MIME media type if Windows or the file handler reports one.",
        ["System.Link.TargetParsingPath"] = "Shell parsing path of the shortcut target.",
        ["System.Link.TargetExtension"] = "File extension of the shortcut target.",
    };

    private static readonly Dictionary<string, string> NamespaceFormats = new(StringComparer.OrdinalIgnoreCase)
    {
        ["System.Image"] = ".jpg, .png, .bmp",
        ["System.Photo"] = ".jpg, .jpeg, .tiff, .tif",
        ["System.GPS"] = ".jpg, .jpeg, .tiff, .tif",
        ["System.Audio"] = ".wav, .mp3, .flac",
        ["System.Music"] = ".mp3, .m4a, .wma, .flac",
        ["System.Video"] = ".mp4, .mov, .avi, .wmv",
        ["System.Media"] = ".mp3, .wav, .mp4, .wmv",
        ["System.Document"] = ".docx, .doc, .xlsx, .xls, .pptx, .ppt",
        ["System.DRM"] = "",
        ["System.RecordedTV"] = "",
        ["System.Link"] = ".lnk, .url",
        ["System.Software"] = ".exe, .dll, .sys, .bat, .cmd",
        ["System.FilePlaceholder"] = "",
        ["System.StorageProviderFile"] = ""
    };

    private static readonly (string Formats, HashSet<string> Names)[] SharedProperties =
    [
        ("All", new(StringComparer.OrdinalIgnoreCase)
        {
            "System.Size", "System.FileName", "System.FileExtension",
            "System.FileAttributes", "System.FileOwner", "System.DateCreated",
            "System.DateModified", "System.DateAccessed", "System.ItemPathDisplay",
            "System.ItemFolderPathDisplay", "System.ItemNameDisplay", "System.ItemType",
            "System.ItemTypeText", "System.Kind", "System.ParsingPath",
        }),
        (".docx, .doc, .xlsx, .xls, .pptx, .ppt", new(StringComparer.OrdinalIgnoreCase)
        {
            "System.Title", "System.Subject", "System.Author",
            "System.Comment", "System.Keywords", "System.Category",
        }),
        (".exe, .dll, .sys", new(StringComparer.OrdinalIgnoreCase)
        {
            "System.FileDescription", "System.FileVersion", "System.ProductName",
            "System.ProductVersion", "System.Company", "System.Copyright",
        }),
        (".html", new(StringComparer.OrdinalIgnoreCase)
        {
            "System.MIMEType",
        }),
    ];

    public static string? DescriptionFor(string name) => Descriptions.GetValueOrDefault(name);

    public static bool IsFileProperty(string name) => FindFormatGroup(name) is not null;

    public static string FormatsFor(string name) => FindFormatGroup(name) ?? "";

    private static string? FindFormatGroup(string name)
    {
        var namespaceEnd = name.IndexOf('.', "System.".Length);
        if (namespaceEnd >= 0 && NamespaceFormats.TryGetValue(name[..namespaceEnd], out var formats))
            return formats;
        foreach (var group in SharedProperties)
            if (group.Names.Contains(name))
                return group.Formats;
        return null;
    }
}
