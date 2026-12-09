using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace NodeDir.Desktop;

internal sealed record VisualScheme(string Background, string Text, string Accent, string Font, string Monospace, int FontSize,
    IReadOnlyDictionary<string, string>? ColorOverrides = null)
{
    internal const int MinimumFontSize = 11;
    internal const int MaximumFontSize = 16;
    private static readonly Lazy<string[]> FixedPitchFonts = new(() => Fonts.SystemFontFamilies
        .Where(IsFixedPitch).Select(family => family.Source).ToArray());

    internal static IReadOnlyList<string> MonospaceFonts => FixedPitchFonts.Value;

    internal static VisualScheme Dark { get; } = new("#161616", "#F0F0F0", "#BEBEBE", "Segoe UI", "Consolas", 13);
    internal static IReadOnlyList<(string Name, VisualScheme Scheme)> Presets { get; } =
    [
        ("Dark", Dark),
        ("Light", Dark with { Background = "#F5F5F5", Text = "#202020", Accent = "#316AA8", ColorOverrides = SemanticPalette("Light") }),
        ("Slate", Dark with { Background = "#202631", Text = "#EFF3FA", Accent = "#9BC3FF", ColorOverrides = SemanticPalette("Slate") }),
        ("Warm", Dark with { Background = "#28211D", Text = "#FFF3E5", Accent = "#EDBA82", ColorOverrides = SemanticPalette("Warm") }),
        ("High Contrast", Dark with
        {
            Background = "#000000", Text = "#FFFFFF", Accent = "#007AFF",
            ColorOverrides = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [nameof(PortType.Files)] = "#62CAFF",
                [nameof(PortType.FileGroups)] = "#55F795",
                [nameof(PortType.String)] = "#FFEA45",
                [nameof(PortType.Number)] = "#FF8181",
                [nameof(PortType.Boolean)] = "#D7A0FF",
                [nameof(PortType.IterationFailures)] = "#FFFFFF",
                ["AutoPreviewOn"] = "#4DFF68",
                ["AutoPreviewOff"] = "#FF8499",
                ["DebugActive"] = "#48E8FF",
                ["StatusDebugError"] = "#FF8F86",
                ["DebugAccent"] = "#FFD257",
                ["StatusInfo"] = "#8FD0FF",
                ["StatusSuccess"] = "#7AFFAF",
                ["StatusWarning"] = "#FFE66D",
                ["StatusError"] = "#FF8999",
                ["StatusWarningIcon"] = "#FFCF4D",
                ["StatusValidation"] = "#FFABAB"
            }
        })
    ];

    // Use distinct tonal palettes without changing the meaning of each color.
    private static IReadOnlyDictionary<string, string> SemanticPalette(string preset)
    {
        (string Key, string Light, string Slate, string Warm)[] tones =
        [
            (nameof(PortType.Files), "#007BE0", "#8EBEFF", "#92BDD9"),
            (nameof(PortType.FileGroups), "#00865B", "#78CAB4", "#A0C996"),
            (nameof(PortType.String), "#A96700", "#E4CC91", "#F1C877"),
            (nameof(PortType.Number), "#D73542", "#F291A0", "#E69078"),
            (nameof(PortType.Boolean), "#8747DE", "#BBAAF9", "#CDA4D7"),
            (nameof(PortType.IterationFailures), "#626E83", "#BAC5D6", "#D7C3AD"),
            ("AutoPreviewOn", "#007C49", "#81D7A2", "#AFCB8C"),
            ("AutoPreviewOff", "#C62958", "#EE9BAE", "#E99581"),
            ("DebugActive", "#00749B", "#88CBDD", "#92C9CD"),
            ("StatusDebugError", "#C32D41", "#F0A4AF", "#F1A88C"),
            ("DebugAccent", "#925600", "#E9C48F", "#F0B66F"),
            ("StatusInfo", "#006BBF", "#A0C5FC", "#A7C6DC"),
            ("StatusSuccess", "#007A54", "#85D5B9", "#B4CF9D"),
            ("StatusWarning", "#8E5800", "#E8C982", "#F5CA7A"),
            ("StatusError", "#C02F43", "#EF98A6", "#E89279"),
            ("StatusWarningIcon", "#945700", "#E7C189", "#E6B268"),
            ("StatusValidation", "#C6314C", "#F3B0B8", "#F4B29A"),
        ];
        return tones.ToDictionary(tone => tone.Key, tone => preset switch
        {
            "Light" => tone.Light,
            "Slate" => tone.Slate,
            "Warm" => tone.Warm,
            _ => throw new ArgumentOutOfRangeException(nameof(preset))
        }, StringComparer.Ordinal);
    }

    internal VisualScheme Normalize() => TryValidate(out var normalized, out _, out _) ? normalized : Dark;

    internal Color ColorFor(VisualSchemeColor role)
    {
        if (ColorOverrides?.TryGetValue(role.Key, out var value) == true && TryColor(value, out var color))
            return color;
        return FromRgb(role.DefaultRgb);
    }

    internal bool Matches(VisualScheme other) =>
        Font == other.Font && Monospace == other.Monospace && FontSize == other.FontSize && MatchesPalette(other);

    internal bool MatchesPalette(VisualScheme other) =>
        Background == other.Background && Text == other.Text && Accent == other.Accent &&
        VisualSchemeColor.All.All(role => ColorFor(role) == other.ColorFor(role));

    internal bool TryValidate(out VisualScheme scheme, out string field, out string error)
    {
        scheme = this;
        field = nameof(Background);
        error = "Enter an opaque color in #RRGGBB format.";
        if (!TryColor(Background, out var background)) return false;
        field = nameof(Text);
        if (!TryColor(Text, out var text)) return false;
        if (Contrast(background, text) < 4.5)
        {
            error = "Text and Background need more contrast (at least 4.5:1).";
            return false;
        }
        if (!VisualSchemeResources.HasReadableControlSurfaces(background, text))
        {
            error = "Text and Background need more contrast to keep control states readable (at least 4.5:1).";
            return false;
        }
        field = nameof(Accent);
        if (!TryColor(Accent, out var accent)) return false;
        var previewOn = ColorFor(VisualSchemeColor.ByKey["AutoPreviewOn"]);
        var previewOff = ColorFor(VisualSchemeColor.ByKey["AutoPreviewOff"]);
        if (VisualSchemeResources.AutoPreviewOutline(background, text, previewOn) ==
            VisualSchemeResources.AutoPreviewOutline(background, text, previewOff))
        {
            field = "AutoPreviewOff";
            error = "Choose distinct Auto Preview colors that remain different after contrast adjustment.";
            return false;
        }
        field = nameof(Font);
        error = "Choose an installed font family.";
        if (!IsInstalled(Font)) return false;
        field = nameof(Monospace);
        error = "Choose an installed monospace font family.";
        if (string.IsNullOrWhiteSpace(Monospace) || !MonospaceFonts.Contains(Monospace.Trim(), StringComparer.OrdinalIgnoreCase)) return false;
        field = nameof(FontSize);
        error = $"Enter a whole font size from {MinimumFontSize} to {MaximumFontSize}.";
        if (FontSize is < MinimumFontSize or > MaximumFontSize) return false;
        var overrides = VisualSchemeColor.All.Select(role => (Role: role, Value: Hex(ColorFor(role))))
            .Where(entry => entry.Value != entry.Role.DefaultHex)
            .ToDictionary(entry => entry.Role.Key, entry => entry.Value, StringComparer.Ordinal);
        scheme = new(Hex(background), Hex(text), Hex(accent), Font.Trim(), Monospace.Trim(), FontSize, overrides.Count == 0 ? null : overrides);
        return true;
    }

    private static bool IsInstalled(string? name) => !string.IsNullOrWhiteSpace(name) &&
        Fonts.SystemFontFamilies.Any(font => string.Equals(font.Source, name.Trim(), StringComparison.OrdinalIgnoreCase));

    private static bool IsFixedPitch(FontFamily family)
    {
        var typeface = new Typeface(family, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        if (!typeface.TryGetGlyphTypeface(out var glyphs) || !glyphs.CharacterToGlyphMap.TryGetValue(' ', out var space)) return false;
        var width = glyphs.AdvanceWidths[space];
        for (var ch = '!'; ch <= '~'; ch++)
            if (!glyphs.CharacterToGlyphMap.TryGetValue(ch, out var glyph) || Math.Abs(glyphs.AdvanceWidths[glyph] - width) > 0.0001)
                return false;
        return true;
    }

    internal static bool TryColor(string? value, out Color color)
    {
        color = default;
        var text = value.AsSpan().Trim();
        if (text.Length != 7 || text[0] != '#' || !uint.TryParse(text[1..], NumberStyles.AllowHexSpecifier,
                CultureInfo.InvariantCulture, out var rgb)) return false;
        color = FromRgb((int)rgb);
        return true;
    }

    internal static Color FromRgb(int rgb) => Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    internal static string Hex(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";

    internal static double Luminance(Color color)
    {
        static double Linear(byte value) => value <= 10 ? value / 3294.6 : Math.Pow((value / 255d + 0.055) / 1.055, 2.4);
        return 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);
    }

    internal static double Contrast(Color first, Color second)
    {
        var a = Luminance(first);
        var b = Luminance(second);
        return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
    }
}
