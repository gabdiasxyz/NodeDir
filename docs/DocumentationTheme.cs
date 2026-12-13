using System.Text;
using System.Windows;
using System.Windows.Media;

namespace NodeDir.Desktop;

internal sealed record DocumentationTheme(Dictionary<string, string> Colors, byte[] Css)
{
    internal static DocumentationTheme Capture(Window window)
    {
        var ports = (PortBrushConverter.Palette)window.FindResource("PortColors");
        var roles = new (string Key, string Css, SolidColorBrush Brush)[]
        {
            ("canvas", "canvas", Get("SurfaceRecessed")),
            ("surface", "surface", Get("SurfacePanel")),
            ("hover", "hover", Get("SurfaceHover")),
            ("text", "text", Get("UiText")),
            ("muted", "muted", Get("Muted")),
            ("border", "border", Get("Line")),
            ("accent", "accent", Get("UiAccent")),
            ("files", "port-files", ports.Colors[PortType.Files]),
            ("fileGroups", "port-file-groups", ports.Colors[PortType.FileGroups]),
            ("number", "port-number", ports.Colors[PortType.Number]),
            ("string", "port-string", ports.Colors[PortType.String]),
            ("boolean", "port-boolean", ports.Colors[PortType.Boolean]),
            ("iterationFailures", "port-iteration-failures", ports.Colors[PortType.IterationFailures]),
            ("icon", "node-icon", Get("NodeIcon"))
        };
        var colors = roles.ToDictionary(role => role.Key, role => CssColor(role.Brush.Color));
        var light = VisualScheme.Luminance(Get("SurfaceRecessed").Color) > VisualScheme.Luminance(Get("UiText").Color);
        var ui = CssString(((FontFamily)window.FindResource("UiFont")).Source);
        var mono = CssString(((FontFamily)window.FindResource("MonoFont")).Source);
        var css = Encoding.UTF8.GetBytes(":root {\n" + string.Concat(roles.Select(role => $"  --{role.Css}: {colors[role.Key]};\n")) +
            $"  color-scheme: {(light ? "light" : "dark")};\n  --ui-font: {ui}, sans-serif;\n  --mono-font: {mono}, monospace;\n}}\n");
        return new(colors, css);

        SolidColorBrush Get(string key) => (SolidColorBrush)window.FindResource(key);
    }

    internal static string CssColor(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";

    // Encode custom font names as CSS strings, never as injected stylesheet syntax or URLs.
    private static string CssString(string value) => "\"" + string.Concat(value.EnumerateRunes().Select(rune => $"\\{rune.Value:X} ")) + "\"";
}
