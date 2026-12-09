using System.Collections.Specialized;
using System.IO;
using System.Windows;
using System.Windows.Media;
using Nodify;

namespace NodeDir.Desktop;

public sealed class LoopOutlineLayer : FrameworkElement
{
    private const double Padding = 13;
    private static readonly DependencyProperty LoopFillProperty = DependencyProperty.Register("LoopFill", typeof(Brush),
        typeof(LoopOutlineLayer), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    private static readonly DependencyProperty LoopStrokeProperty = DependencyProperty.Register("LoopStroke", typeof(Brush),
        typeof(LoopOutlineLayer), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    private GraphEditor? _editor;
    private WorkflowGraph? _graph;
    private LoopScope[]? _scopes;
    private Rect[] _bounds = [];
    private readonly HashSet<ItemContainer> _containers = [];
    internal IReadOnlyList<Geometry> Outlines { get; private set; } = [];

    public LoopOutlineLayer()
    {
        SetResourceReference(LoopFillProperty, "LoopFill");
        SetResourceReference(LoopStrokeProperty, "LoopStroke");
    }

    internal void Bind(GraphEditor editor, WorkflowGraph graph)
    {
        if (_editor is null)
        {
            _editor = editor;
            LayoutUpdated += (_, _) => Refresh();
            editor.ViewportUpdated += (_, _) => { Refresh(); InvalidateVisual(); };
            editor.ItemContainerGenerator.StatusChanged += (_, _) => InvalidateVisual();
        }
        if (_graph is not null)
        {
            ((INotifyCollectionChanged)_graph.Nodes).CollectionChanged -= GraphChanged;
            ((INotifyCollectionChanged)_graph.Links).CollectionChanged -= GraphChanged;
        }
        _graph = graph;
        ((INotifyCollectionChanged)graph.Nodes).CollectionChanged += GraphChanged;
        ((INotifyCollectionChanged)graph.Links).CollectionChanged += GraphChanged;
        GraphChanged(null, null);
    }

    private void GraphChanged(object? sender, NotifyCollectionChangedEventArgs? args)
    {
        _scopes = null;
        InvalidateVisual();
    }

    private void Refresh()
    {
        if (_editor is not { } editor || _graph is not { } graph)
            return;
        var changed = _scopes is null;
        if (!changed && _scopes!.Length == 0)
            return;
        if (changed)
        {
            try { _scopes = graph.Nodes.Any(card => card.LoopId.HasValue) ? LoopScopes.Analyze(graph.CaptureData(), validateIterations: false) : []; }
            catch (InvalidDataException) { _scopes = []; } // A three-card insertion can be in progress.
        }
        var views = _scopes!.Length == 0 ? [] : graph.Nodes.Select(card => editor.ItemContainerGenerator.ContainerFromItem(card) as ItemContainer).ToArray();
        var realized = views.OfType<ItemContainer>().ToHashSet();
        foreach (var old in _containers.Except(realized).ToArray())
        {
            old.PreviewLocationChanged -= PreviewLocationChanged;
            _containers.Remove(old);
        }
        foreach (var view in realized)
            if (_containers.Add(view))
                view.PreviewLocationChanged += PreviewLocationChanged;
        if (_scopes.Length == 0)
        {
            Outlines = [];
            return;
        }
        var zoom = editor.ViewportZoom;
        var bounds = graph.Nodes.Select((card, index) =>
        {
            if (views[index] is not { ActualWidth: > 0, ActualHeight: > 0 } view)
                return new Rect(card.Location, new Size(192, 90));
            var point = editor.ViewportLocation + (Vector)view.TranslatePoint(new Point(), editor) / zoom;
            return new Rect(new Point(Math.Round(point.X, 2), Math.Round(point.Y, 2)), view.RenderSize);
        }).ToArray();
        if (!changed && _bounds.SequenceEqual(bounds))
            return;
        _bounds = bounds;
        Outlines = _scopes.Select(scope => GeometryFor(scope, bounds)).ToArray();
        InvalidateVisual();
    }

    private void PreviewLocationChanged(Point _) => InvalidateVisual();

    private static Geometry GeometryFor(LoopScope scope, Rect[] bounds)
    {
        // Trace the outside of the padded cards, not the individual cards or wires.
        var corners = scope.Members.SelectMany(index =>
        {
            var box = bounds[index];
            box.Inflate(Padding, Padding);
            return new[] { box.TopLeft, box.TopRight, box.BottomLeft, box.BottomRight };
        }).Distinct().OrderBy(point => point.X).ThenBy(point => point.Y).ToArray();
        var hull = HullHalf(corners).Concat(HullHalf(corners.Reverse())).ToArray();
        Geometry outline = RoundHull(hull);
        for (var index = 0; index < bounds.Length; index++)
        {
            var outside = bounds[index];
            if (scope.Members.Contains(index) || !outline.Bounds.IntersectsWith(outside))
                continue;
            outside.Inflate(4, 4);
            outline = Geometry.Combine(outline, new RectangleGeometry(outside, 4, 4), GeometryCombineMode.Exclude, null);
        }
        outline.Freeze();
        return outline;
    }

    private static List<Point> HullHalf(IEnumerable<Point> points)
    {
        var half = new List<Point>();
        foreach (var point in points)
        {
            while (half.Count >= 2 && Vector.CrossProduct(half[^1] - half[^2], point - half[^1]) <= 0)
                half.RemoveAt(half.Count - 1);
            half.Add(point);
        }
        half.RemoveAt(half.Count - 1); // The other half starts with this endpoint.
        return half;
    }

    private static StreamGeometry RoundHull(Point[] hull)
    {
        var outline = new StreamGeometry();
        using var path = outline.Open();
        path.BeginFigure(Toward(hull[^1], hull[0]), isFilled: true, isClosed: true);
        for (var i = 0; i < hull.Length; i++)
        {
            var corner = hull[i];
            var previous = hull[(i + hull.Length - 1) % hull.Length];
            var next = hull[(i + 1) % hull.Length];
            path.LineTo(Toward(corner, previous), isStroked: true, isSmoothJoin: false);
            path.QuadraticBezierTo(corner, Toward(corner, next), isStroked: true, isSmoothJoin: true);
        }
        return outline;

        static Point Toward(Point from, Point to)
        {
            var edge = to - from;
            return from + edge * Math.Min(0.5, 9 / edge.Length);
        }
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        Refresh();
        if (_editor is not { } editor || Outlines.Count == 0)
            return;
        var zoom = editor.ViewportZoom;
        var location = editor.ViewportLocation;
        drawingContext.PushTransform(new MatrixTransform(zoom, 0, 0, zoom, -location.X * zoom, -location.Y * zoom));
        var pen = new Pen((Brush?)GetValue(LoopStrokeProperty), 1.15 / zoom) { LineJoin = PenLineJoin.Round };
        foreach (var outline in Outlines)
            drawingContext.DrawGeometry((Brush?)GetValue(LoopFillProperty), pen, outline);
        drawingContext.Pop();
    }
}
