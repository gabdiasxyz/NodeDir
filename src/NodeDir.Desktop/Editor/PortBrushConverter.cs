using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace NodeDir.Desktop;

public sealed class PortBrushConverter : IValueConverter
{
    private static readonly Brush Files = Create(94, 167, 242);
    private static readonly Brush FileGroups = Create(120, 214, 155);
    private static readonly Brush Number = Create(239, 110, 110);
    private static readonly Brush String = Create(235, 198, 83);
    private static readonly Brush Boolean = Create(177, 134, 245);

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        PortType.Files => Files,
        PortType.FileGroups => FileGroups,
        PortType.Number => Number,
        PortType.String => String,
        PortType.Boolean => Boolean,
        _ => Brushes.LightGray
    };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;

    private static Brush Create(byte red, byte green, byte blue)
    {
        var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
        brush.Freeze();
        return brush;
    }
}
