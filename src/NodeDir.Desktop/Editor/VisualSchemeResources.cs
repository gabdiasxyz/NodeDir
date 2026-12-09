using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace NodeDir.Desktop;

// WPF's Fluent ThemeMode is also used in App.xaml. Keep the runtime switch isolated here.
#pragma warning disable WPF0001
internal sealed class VisualSchemeResources : ResourceDictionary
{
    private readonly ThemeMode _nativeTheme;
    private const int PressedControlTone = 64;

    private VisualSchemeResources(VisualScheme scheme)
    {
        VisualScheme.TryColor(scheme.Background, out var background);
        VisualScheme.TryColor(scheme.Text, out var text);
        VisualScheme.TryColor(scheme.Accent, out var accent);
        var light = VisualScheme.Luminance(background) > VisualScheme.Luminance(text);
        var isPreset = VisualScheme.Presets.Any(preset => scheme.MatchesPalette(preset.Scheme));
        _nativeTheme = light ? ThemeMode.Light : ThemeMode.Dark;
        Color Tone(int reference) => PaletteTone(background, text, light, reference);
        void Neutral(string key, int reference) => Add(key, Brush(Tone(reference)));
        void SecondaryText(string key, int reference, int surface) => Add(key, Brush(isPreset
            ? Tone(reference) : ContrastingColor(Tone(surface), text, Tone(reference), 4.5)));
        Color ReadableFill(Color fill) => isPreset ? fill : ContrastingColor(text, background, fill, 4.5);
        void Banner(string key, int border, int fill, string colorKey)
        {
            var role = VisualSchemeColor.ByKey[colorKey];
            var seed = Rgb(role.DefaultRgb);
            var hue = scheme.ColorFor(role);
            Add(key + "Border", Brush(EnsureContrast(seed == hue ? Rgb(border) : hue, 2.5)));
            // Low-alpha semantic tint on the editable background, calibrated to the Dark palette.
            var reference = Rgb(fill);
            byte Channel(byte current, byte reference, byte seed, byte hue) => (byte)Math.Clamp(
                current + (int)Math.Round((hue - current) * (reference - 22d) / (seed - 22) * (light ? 0.8 : 1)), 0, 255);
            Add(key + "Background", Brush(ReadableFill(Color.FromRgb(Channel(background.R, reference.R, seed.R, hue.R),
                Channel(background.G, reference.G, seed.G, hue.G), Channel(background.B, reference.B, seed.B, hue.B)))));
        }
        Color EnsureContrast(Color color, double ratio) => ContrastingColor(Tone(28), text, color, ratio);

        Neutral("Surface", 22);
        Neutral("SurfaceRecessed", 18);
        Neutral("SurfacePanel", 28);
        Neutral("SurfaceControl", 37);
        Neutral("SurfaceHover", 44);
        Neutral("ControlHover", 51);
        Neutral("ControlFocused", 57);
        Neutral("ControlPressed", PressedControlTone);
        Neutral("Line", 69);
        Neutral("Frame", 85);
        Add("ChoiceHighlight", isPreset ? this["Frame"] : Brush(ContrastingColor(Tone(228), background, Tone(85), 4.5)));
        Neutral("GraphNodeSurface", 28);
        Neutral("GraphNodeOutline", 52);
        SecondaryText("Muted", 170, 44);
        Neutral("NodeIcon", 228);
        Neutral("UiText", 240);
        SecondaryText("TextSubtle", 218, 28);
        SecondaryText("TextSecondary", 200, 18);
        SecondaryText("TextHover", 224, 44);
        SecondaryText("TextDim", 156, 28);
        Neutral("CompactMenuSurface", 43);
        Neutral("CompactMenuHighlight", 56);
        Neutral("SelectionOutline", 160);
        Add("SelectionFill", Brush(WithAlpha(Tone(96), 48)));
        Add("LoopFill", Brush(WithAlpha(Tone(207), 12)));
        Add("LoopStroke", Brush(WithAlpha(Tone(207), 132)));
        Add("CanvasDots", Dots(Brush(Tone(18)), Brush(Tone(34))));
        Add("PortColors", PortBrushConverter.CreatePalette(scheme, color => EnsureContrast(color, 3)));
        var selection = EnsureContrast(accent, 3);
        Add("UiAccent", Brush(selection));
        Add("AccentPressed", Brush(Mix(selection, text, 0.7)));
        Add("CaptionImage", scheme == VisualScheme.Dark ? WindowIcons.Caption : WindowIcons.CreateCaptionIcon(Brush(Tone(255))));

        foreach (var role in VisualSchemeColor.All.Where(role => !role.IsPort))
        {
            var seed = scheme.ColorFor(role);
            // These roles are outlines, not text. Shade toward a neutral endpoint so a tinted Text
            // color cannot erase the green/red distinction of the default outlines.
            var color = !isPreset && role.Key is ("AutoPreviewOn" or "AutoPreviewOff")
                ? AutoPreviewOutline(background, text, seed)
                : EnsureContrast(seed, 4.5);
            Add(role.Key, Brush(color));
        }
        Banner("NoticeMessage", 0x5D9A6C, 0x222722, "StatusSuccess");
        Banner("NoticeWarning", 0xC5A858, 0x2B2820, "StatusWarning");
        Banner("NoticeError", 0xA75D5D, 0x272222, "StatusError");

        Add("UiFont", new FontFamily(scheme.Font));
        Add("MonoFont", new FontFamily(scheme.Monospace));
        Add("UiSize", (double)scheme.FontSize);
        Add("UiSizeLarge", scheme.FontSize + 1d);
        Add("UiSizeSmall", scheme.FontSize - 1d);
        Add("UiSizeHint", scheme.FontSize - 2d);
        Add("UiSizeEyebrow", scheme.FontSize - 3d);
        Add("FieldSize", 12.4 + (scheme.FontSize - 13));

        Add("AccentFillColorDefaultBrush", Brush(selection));
        Add("AccentFillColorSecondaryBrush", Brush(Mix(selection, background, 0.1)));
        Add("AccentFillColorTertiaryBrush", Brush(Mix(selection, background, 0.2)));
        Add("AccentFillColorSelectedTextBackgroundBrush", Brush(ReadableFill(Mix(background, selection, 58d / 168))));
        Add("TextOnAccentFillColorSelectedTextBrush", this["UiText"]);
        AddFluentRoles();
    }

    private void AddFluentRoles()
    {
        // Stock Fluent templates render their own text in focus/hover/selection states.
        // Overriding only Control.Foreground leaves those presenters on the stock palette.
        UseRole("UiText", "ComboBoxForeground", "ComboBoxForegroundPointerOver", "ComboBoxForegroundPressed",
            "ComboBoxForegroundFocused", "ComboBoxForegroundFocusedPressed", "ComboBoxItemForegroundSelected",
            "ComboBoxDropDownGlyphForegroundFocused", "ComboBoxDropDownGlyphForegroundFocusedPressed",
            "TextControlForeground", "TextControlForegroundPointerOver", "TextControlForegroundFocused", "TextControlButtonForeground",
            "TextControlButtonForegroundPointerOver", "TextControlButtonForegroundPressed", "LabelForeground", "ToolTipForegroundBrush",
            "ListBoxItemForeground", "ListBoxItemSelectedForegroundThemeBrush", "DataGridColumnHeaderForeground",
            "DataGridRowSelectedForegroundThemeBrush");
        UseRole("Muted", "ComboBoxForegroundDisabled", "ComboBoxDropDownGlyphForegroundDisabled", "TextControlForegroundDisabled");
        UseRole("SurfaceControl", "ComboBoxBackground", "ComboBoxItemBackgroundSelected", "ListBoxItemSelectedBackgroundThemeBrush",
            "DataGridColumnHeaderBackground", "DataGridHeaderBackground", "DataGridRowSelectedBackgroundThemeBrush");
        UseRole("SurfaceRecessed", "ComboBoxDropDownBackground", "ComboBoxBackgroundDisabled", "TextControlBackground",
            "TextControlBackgroundFocused", "TextControlBackgroundDisabled");
        UseRole("SurfacePanel", "ToolTipBackgroundBrush");
        UseRole("SurfaceHover", "ComboBoxBackgroundPointerOver", "TextControlBackgroundPointerOver",
            "ListBoxItemUnselectedBackgroundPointerOverThemeBrush", "ListBoxItemSelectedBackgroundPointerOverThemeBrush", "DataGridHeaderBackgroundPointerOver");
        UseRole("ControlPressed", "ComboBoxBackgroundPressed", "DataGridHeaderBackgroundPressed");
        UseRole("Frame", "ComboBoxBorderBrush", "ComboBoxDropDownBorderBrush", "ToolTipBorderBrush", "DataGridHeaderBorderBrush");
        UseRole("UiAccent", "ComboBoxItemPillFillBrush");
        Add(SystemFonts.StatusFontFamilyKey, this["UiFont"]);
        Add(SystemFonts.StatusFontSizeKey, this["UiSizeSmall"]);
        Add(SystemColors.HighlightBrushKey, this["SurfaceHover"]);
        Add(SystemColors.HighlightTextBrushKey, this["UiText"]);
        Add(SystemColors.InactiveSelectionHighlightBrushKey, this["SurfaceControl"]);
        Add(SystemColors.InactiveSelectionHighlightTextBrushKey, this["UiText"]);

        void UseRole(string role, params string[] keys)
        {
            foreach (var key in keys) Add(key, this[role]);
        }
    }

    internal static void Apply(Window window, VisualScheme scheme) => Attach(window, new VisualSchemeResources(scheme));

    internal static void Inherit(Window window, Window owner)
    {
        var palette = owner.Resources[typeof(VisualSchemeResources)] as VisualSchemeResources;
        Attach(window, palette ?? new VisualSchemeResources(VisualScheme.Dark));
    }

    internal static void ApplyMenu(ContextMenu menu, Window owner)
    {
        if (owner.Resources[typeof(VisualSchemeResources)] is VisualSchemeResources palette)
            Install(menu, palette);
    }

    private static void Attach(Window window, VisualSchemeResources palette)
    {
        window.ThemeMode = palette._nativeTheme;
        Install(window, palette);
    }

    private static void Install(FrameworkElement scope, VisualSchemeResources palette)
    {
        if (ReferenceEquals(scope.Resources[typeof(VisualSchemeResources)], palette)) return;
        foreach (System.Collections.DictionaryEntry entry in palette)
            scope.Resources[entry.Key] = entry.Value;
        scope.Resources[typeof(VisualSchemeResources)] = palette;
    }

    private static Color Rgb(int rgb) => Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
    private static Color WithAlpha(Color color, byte alpha) => Color.FromArgb(alpha, color.R, color.G, color.B);

    internal static bool HasReadableControlSurfaces(Color background, Color text)
    {
        var light = VisualScheme.Luminance(background) > VisualScheme.Luminance(text);
        // Check the range of text-bearing surfaces, including hover, focus and the pressed fill.
        for (var reference = 18; reference <= PressedControlTone; reference++)
            if (VisualScheme.Contrast(PaletteTone(background, text, light, reference), text) < 4.5)
                return false;
        return true;
    }

    // Mirror the reference Dark grays around the background and text for light schemes.
    private static Color PaletteTone(Color background, Color text, bool light, int reference) => reference switch
    {
        < 22 => Mix(light ? Colors.White : Colors.Black, background, reference / 22d),
        > 240 => Mix(text, light ? Colors.Black : Colors.White, (reference - 240) / 15d),
        _ => Mix(background, text, (reference - 22) / 218d)
    };

    internal static Color AutoPreviewOutline(Color background, Color text, Color seed)
    {
        var light = VisualScheme.Luminance(background) > VisualScheme.Luminance(text);
        var surfaces = new[] { PaletteTone(background, text, light, 22), PaletteTone(background, text, light, 44),
            PaletteTone(background, text, light, 57) };
        return AdjustContrast(seed, light ? Colors.Black : Colors.White,
            candidate => surfaces.All(surface => VisualScheme.Contrast(surface, candidate) >= 3));
    }

    internal static Color ContrastingColor(Color surface, Color text, Color color, double ratio) =>
        AdjustContrast(color, text, candidate => VisualScheme.Contrast(surface, candidate) >= ratio);

    private static Color AdjustContrast(Color color, Color target, Func<Color, bool> hasContrast)
    {
        for (var step = 0; step < 20; step++)
        {
            var candidate = Mix(color, target, step / 20d);
            if (hasContrast(candidate))
                return candidate;
        }
        return target;
    }

    private static Color Mix(Color first, Color second, double amount)
    {
        byte Channel(byte a, byte b) => (byte)Math.Round(a + (b - a) * amount);
        return Color.FromRgb(Channel(first.R, second.R), Channel(first.G, second.G), Channel(first.B, second.B));
    }

    private static SolidColorBrush Brush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static DrawingBrush Dots(Brush surface, Brush color)
    {
        var pattern = new DrawingGroup();
        pattern.Children.Add(new GeometryDrawing(surface, null, new RectangleGeometry(new Rect(0, 0, 20, 20))));
        pattern.Children.Add(new GeometryDrawing(color, null, new EllipseGeometry(new Point(1, 1), 0.7, 0.7)));
        var brush = new DrawingBrush(pattern)
        {
            TileMode = TileMode.Tile, Viewport = new Rect(0, 0, 20, 20), ViewportUnits = BrushMappingMode.Absolute,
            Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top
        };
        brush.Freeze();
        return brush;
    }
}
