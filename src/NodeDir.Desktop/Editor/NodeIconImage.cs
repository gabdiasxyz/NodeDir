using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace NodeDir.Desktop;

// Keep the shared vector assets frozen and use their alpha as the shape of the themed ink.
internal sealed class NodeIconImage : Image
{
    private static readonly DependencyProperty InkProperty = DependencyProperty.Register("Ink", typeof(Brush),
        typeof(NodeIconImage), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public NodeIconImage() => SetResourceReference(InkProperty, "NodeIcon");

    protected override void OnRender(DrawingContext drawingContext)
    {
        if (Source is null || GetValue(InkProperty) is not Brush ink)
        {
            base.OnRender(drawingContext);
            return;
        }
        drawingContext.PushOpacityMask(new ImageBrush(Source) { Stretch = Stretch.Fill });
        drawingContext.DrawRectangle(ink, null, new Rect(RenderSize));
        drawingContext.Pop();
    }
}
