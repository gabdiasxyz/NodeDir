using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace NodeDir.Desktop;

internal static class WindowIcons
{
    // WPF consults the frame's dispatcher-bound decoder to choose the native icon size.
    [ThreadStatic]
    private static BitmapFrame? _defaultIcon;

    internal static BitmapFrame DefaultApplication => _defaultIcon ??= LoadDefaultIcon();
    internal static DrawingImage Caption { get; } = CreateCaptionIcon(Brushes.White);

    internal static DrawingImage CreateCaptionIcon(Brush color)
    {
        // Match Assets/NodeDir.svg. Keep the original view box and render at the caption's DPI.
        var drawing = new DrawingGroup();
        using (var context = drawing.Open())
        {
            context.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, 256, 256));
            var wire = new Pen(color, 13) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            context.DrawGeometry(null, wire,
                Geometry.Parse("M58 87v83M86 59h57a56 56 0 0 1 56 56v55"));
            var ring = new Pen(color, 16);
            context.DrawEllipse(null, ring, new Point(58, 59), 28, 28);
            context.DrawEllipse(null, ring, new Point(58, 198), 28, 28);
            context.DrawEllipse(null, ring, new Point(199, 198), 28, 28);
        }
        var image = new DrawingImage(drawing);
        image.Freeze();
        return image;
    }

    private static BitmapFrame LoadDefaultIcon()
    {
        var uri = new Uri("pack://application:,,,/NodeDir.Desktop;component/Assets/NodeDir.ico");
        using var stream = Application.GetResourceStream(uri).Stream;
        var image = BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        image.Freeze();
        return image;
    }
}
