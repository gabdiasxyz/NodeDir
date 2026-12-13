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
    private readonly HashSet<int> _dirty = [];
    private readonly List<CardWatch> _containers = [];
    private bool _containersChanged;
    private ClipRegion[] _clips = [];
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
            editor.ItemContainerGenerator.StatusChanged += (_, _) =>
            {
                _containersChanged = true;
                InvalidateVisual();
            };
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
        var rebuild = _scopes is null;
        if (!rebuild && !_containersChanged && _dirty.Count == 0)
            return;
        if (_scopes is null)
        {
            try { _scopes = graph.Nodes.Any(card => card.LoopId.HasValue) ? LoopScopes.Analyze(graph.CaptureData(), validateIterations: false) : []; }
            catch (InvalidDataException) { _scopes = []; } // A three-card insertion can be in progress.
            _clips = _scopes.Select(_ => new ClipRegion()).ToArray();
        }
        if (rebuild || _containersChanged)
        {
            _containersChanged = false;
            foreach (var watch in _containers)
                watch.Detach();
            _containers.Clear();
            _dirty.Clear();
            if (_scopes.Length == 0)
            {
                _bounds = [];
                Outlines = [];
                return;
            }
            if (rebuild)
                _bounds = new Rect[graph.Nodes.Count];
            for (var i = 0; i < _bounds.Length; i++)
            {
                var view = editor.ItemContainerGenerator.ContainerFromIndex(i) as ItemContainer;
                var watch = new CardWatch(this, i, view);
                watch.Attach();
                _containers.Add(watch);
                _dirty.Add(i);
            }
        }
        foreach (var index in _dirty)
        {
            var view = _containers[index].View;
            var box = new Rect(graph.Nodes[index].Location, new Size(192, 90));
            if (view is { ActualWidth: > 0, ActualHeight: > 0 })
            {
                // OnRender can precede the item's arrange after drag commit. Only a
                // preview uses a temporary transform instead of the bound location.
                var point = view.IsPreviewingLocation
                    ? editor.ViewportLocation + (Vector)view.TranslatePoint(new Point(), editor) / editor.ViewportZoom
                    : view.Location;
                box = new Rect(new Point(Math.Round(point.X, 2), Math.Round(point.Y, 2)), view.RenderSize);
            }
            var previous = _bounds[index];
            if (previous == box)
                continue;
            _bounds[index] = box;
            if (!rebuild)
                for (var i = 0; i < _scopes.Length; i++)
                    _clips[i].Update(index, previous, box, _scopes[i].Members.Contains(index));
        }
        _dirty.Clear();
        Geometry[]? next = rebuild ? new Geometry[_scopes.Length] : null;
        for (var i = 0; i < _scopes.Length; i++)
        {
            if (!rebuild && !_clips[i].Changed)
                continue;
            next ??= Outlines.ToArray();
            next[i] = GeometryFor(_scopes[i], _bounds, _clips[i]);
        }
        if (next is not null)
        {
            Outlines = next;
            InvalidateVisual();
        }
    }

    private sealed class CardWatch(LoopOutlineLayer layer, int index, ItemContainer? view)
    {
        public ItemContainer? View { get; } = view;

        public void Attach()
        {
            if (View is null) return;
            View.PreviewLocationChanged += Preview;
            View.LocationChanged += Changed;
            View.SizeChanged += Changed;
        }

        public void Detach()
        {
            if (View is null) return;
            View.PreviewLocationChanged -= Preview;
            View.LocationChanged -= Changed;
            View.SizeChanged -= Changed;
        }

        private void Changed(object sender, RoutedEventArgs args) => MarkDirty();
        private void Preview(Point _) => MarkDirty();
        private void MarkDirty()
        {
            if (layer._dirty.Add(index))
                layer.InvalidateVisual();
        }
    }

    // Keep nearby nonmembers in graph order. A member can move within the guard
    // band without searching the whole canvas for newly intersecting cards.
    private sealed class ClipRegion
    {
        private Rect _region = Rect.Empty;
        private Rect _hull;
        private readonly SortedSet<int> _nearby = [];
        public bool Changed { get; private set; }

        public void Update(int index, Rect previous, Rect current, bool member)
        {
            Changed |= member || _hull.IntersectsWith(previous) || _hull.IntersectsWith(current);
            if (member) return;
            if (_region.IntersectsWith(current)) _nearby.Add(index);
            else _nearby.Remove(index);
        }

        public SortedSet<int> Candidates(Rect hull, LoopScope scope, Rect[] bounds)
        {
            _hull = hull; // Before exclusions: moving a card away must restore the cutout.
            Changed = false;
            if (!_region.Contains(hull))
            {
                _region = Rect.Inflate(hull, 512, 512);
                _nearby.Clear();
                for (var i = 0; i < bounds.Length; i++)
                    if (_region.IntersectsWith(bounds[i]) && !scope.Members.Contains(i))
                        _nearby.Add(i);
            }
            return _nearby;
        }
    }

    private static Geometry GeometryFor(LoopScope scope, Rect[] bounds, ClipRegion clip)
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
        foreach (var index in clip.Candidates(outline.Bounds, scope, bounds))
        {
            var outside = bounds[index];
            if (!outline.Bounds.IntersectsWith(outside))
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
