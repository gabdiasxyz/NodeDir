using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace NodeDir.Desktop;

public sealed class PortBrushConverter : IMultiValueConverter
{
    public static readonly DependencyProperty PaletteProperty = DependencyProperty.RegisterAttached("Palette", typeof(Palette),
        typeof(PortBrushConverter), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.Inherits));
    private static readonly Palette Default = CreatePalette(VisualScheme.Dark, color => color);

    public static Palette? GetPalette(DependencyObject target) => (Palette?)target.GetValue(PaletteProperty);
    public static void SetPalette(DependencyObject target, Palette? value) => target.SetValue(PaletteProperty, value);

    public object Convert(object[] values, Type targetType, object? parameter, CultureInfo culture)
    {
        var palette = values[1] as Palette ?? Default;
        return values[0] is PortType type && palette.Colors.TryGetValue(type, out var brush) ? brush : palette.Fallback;
    }

    public object[] ConvertBack(object? value, Type[] targetTypes, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    public sealed class Palette
    {
        internal IReadOnlyDictionary<PortType, SolidColorBrush> Colors { get; }
        internal SolidColorBrush Fallback { get; }

        internal Palette(IReadOnlyDictionary<PortType, SolidColorBrush> colors, SolidColorBrush fallback) => (Colors, Fallback) = (colors, fallback);
    }

    internal static Palette CreatePalette(VisualScheme scheme, Func<Color, Color> adjust)
    {
        return new(Enum.GetValues<PortType>().ToDictionary(type => type,
            type => Make(scheme.ColorFor(VisualSchemeColor.ByKey[type.ToString()]))), Make(Colors.LightGray));

        SolidColorBrush Make(Color color)
        {
            var brush = new SolidColorBrush(adjust(color));
            brush.Freeze();
            return brush;
        }
    }
}
