using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Nodify;

namespace NodeDir.Desktop;

public partial class MainWindow
{
    private SelectionType _wireMarqueeMode;
    private Rect _releasedWireMarquee = Rect.Empty;

    private void ConfigureWireMarquee()
    {
        Editor.PreviewMouseDown += (_, e) =>
        {
            if (!Editor.IsSelecting && e.ChangedButton == MouseButton.Left)
            {
                var gestures = Editor.ActualGestures.Editor.Selection;
                _wireMarqueeMode = gestures.Append.Matches(Editor, e) ? SelectionType.Append
                    : gestures.Invert.Matches(Editor, e) ? SelectionType.Invert
                    : gestures.Remove.Matches(Editor, e) ? SelectionType.Remove : SelectionType.Replace;
            }
        };
        Editor.PreviewMouseUp += (_, e) =>
        {
            _releasedWireMarquee = Editor.IsSelecting && e.ChangedButton == MouseButton.Left
                ? Editor.SelectedArea : Rect.Empty;
        };
        // Let Nodify finish the node marquee (including clearing a replaced selection) first.
        Editor.AddHandler(Mouse.MouseUpEvent, new MouseButtonEventHandler(CompleteWireMarquee), handledEventsToo: true);
    }

    private void CompleteWireMarquee(object sender, MouseButtonEventArgs e)
    {
        var area = _releasedWireMarquee;
        _releasedWireMarquee = Rect.Empty;
        if (Editor.IsSelecting || area.IsEmpty || area.Width <= 0 || area.Height <= 0 ||
            Editor.Template.FindName("PART_ConnectionsHost", Editor) is not ConnectionsMultiSelector host ||
            Editor.Template.FindName("PART_ItemsHost", Editor) is not UIElement items)
            return;

        var hits = new List<ConnectionContainer>();
        foreach (var item in host.Items)
        {
            if (host.ItemContainerGenerator.ContainerFromItem(item) is not ConnectionContainer
                { IsSelectable: true, Connection: BaseConnection wire } connection)
                continue;
            var bounds = new Rect(items.TranslatePoint(area.TopLeft, wire), items.TranslatePoint(area.BottomRight, wire));
            var stroke = new Pen(wire.Stroke, wire.StrokeThickness);
            if (wire.RenderedGeometry.StrokeContainsWithDetail(stroke, new RectangleGeometry(bounds)) != IntersectionDetail.Empty)
                hits.Add(connection);
        }

        foreach (var connection in hits)
            connection.Select(_wireMarqueeMode == SelectionType.Replace ? SelectionType.Append : _wireMarqueeMode);
    }
}
