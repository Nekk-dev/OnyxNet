using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using OnyxNet.Core.Common;
using OnyxNet.Core.Models;

namespace OnyxNet.App.Controls;

/// <summary>
/// Draws the network map: this PC in the middle, the local network around it and remote hosts on the outer rings. Wheel zooms,
/// dragging pans, a click selects a node and a double click fits the map to the window. Nodes glide to their new place when the
/// graph changes so a live update does not make the picture jump.
/// </summary>
public sealed class NetworkMapCanvas : FrameworkElement
{
    public static readonly DependencyProperty GraphProperty = DependencyProperty.Register(
        nameof(Graph), typeof(NetworkMapGraph), typeof(NetworkMapCanvas),
        new FrameworkPropertyMetadata(NetworkMapGraph.Empty, (d, _) => ((NetworkMapCanvas)d).OnGraphChanged()));

    public static readonly DependencyProperty SelectedIdProperty = DependencyProperty.Register(
        nameof(SelectedId), typeof(string), typeof(NetworkMapCanvas),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault | FrameworkPropertyMetadataOptions.AffectsRender));

    public NetworkMapGraph Graph { get => (NetworkMapGraph)GetValue(GraphProperty); set => SetValue(GraphProperty, value); }
    public string? SelectedId { get => (string?)GetValue(SelectedIdProperty); set => SetValue(SelectedIdProperty, value); }

    private static readonly Brush PcFill = Frozen(new SolidColorBrush(Color.FromRgb(0xF2, 0xF2, 0xF2)));
    private static readonly Brush NodeFill = Frozen(new SolidColorBrush(Color.FromRgb(0x10, 0x10, 0x10)));
    private static readonly Brush LabelBrush = Frozen(new SolidColorBrush(Color.FromRgb(0xF2, 0xF2, 0xF2)));
    private static readonly Brush DetailBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x85, 0x85, 0x85)));
    private static readonly Pen LanLinkPen = Frozen(new Pen(new SolidColorBrush(Color.FromRgb(0x2C, 0x2C, 0x2C)), 1) { DashStyle = new DashStyle([4, 4], 0) });
    private static readonly Pen NodePen = Frozen(new Pen(new SolidColorBrush(Color.FromRgb(0x85, 0x85, 0x85)), 1.2));
    private static readonly Pen StrongNodePen = Frozen(new Pen(new SolidColorBrush(Color.FromRgb(0xF2, 0xF2, 0xF2)), 1.4));
    private static readonly Pen SelectedPen = Frozen(new Pen(new SolidColorBrush(Color.FromRgb(0xF2, 0xF2, 0xF2)), 2.4));
    private static readonly Pen RingPen = Frozen(new Pen(new SolidColorBrush(Color.FromRgb(0x16, 0x16, 0x16)), 1));
    private static readonly Pen OverflowPen = Frozen(new Pen(new SolidColorBrush(Color.FromRgb(0x85, 0x85, 0x85)), 1.2) { DashStyle = new DashStyle([2, 2], 0) });

    private readonly Dictionary<string, Point> _current = new();
    private IReadOnlyDictionary<string, (double X, double Y)> _target = new Dictionary<string, (double X, double Y)>();
    private double _zoom = 1;
    private Vector _pan;
    private bool _fitted;
    private bool _animating;
    private Point _downAt;
    private Point _panStart;
    private Vector _panOrigin;
    private bool _mouseDown, _dragged;
    private string? _hover;

    public NetworkMapCanvas()
    {
        ClipToBounds = true;
        Focusable = false;
        SizeChanged += (_, _) => { if (!_fitted) FitToView(); InvalidateVisual(); };
        Unloaded += (_, _) => StopAnimation();
    }

    private static T Frozen<T>(T f) where T : Freezable { f.Freeze(); return f; }

    public void ZoomIn() => ZoomAround(new Point(ActualWidth / 2, ActualHeight / 2), 1.25);
    public void ZoomOut() => ZoomAround(new Point(ActualWidth / 2, ActualHeight / 2), 0.8);

    public void FitToView()
    {
        if (ActualWidth < 50 || ActualHeight < 50) return;
        var maxR = 120.0;
        foreach (var (x, y) in _target.Values) maxR = Math.Max(maxR, Math.Sqrt(x * x + y * y));
        _zoom = Math.Clamp(Math.Min(ActualWidth, ActualHeight) / 2 / (maxR + 70), 0.2, 1.6);
        _pan = new Vector(0, 0);
        _fitted = true;
        InvalidateVisual();
    }

    private void OnGraphChanged()
    {
        _target = NetworkMapLayout.Compute(Graph);
        // New nodes start at the middle of the map and glide out; removed nodes just disappear.
        foreach (var id in _target.Keys) if (!_current.ContainsKey(id)) _current[id] = new Point(0, 0);
        foreach (var id in _current.Keys.Where(id => !_target.ContainsKey(id)).ToList()) _current.Remove(id);
        if (SelectedId is not null && Graph.Find(SelectedId) is null) SelectedId = null;
        if (!_fitted && Graph.Nodes.Count > 1) FitToView();
        StartAnimation();
        InvalidateVisual();
    }

    private void StartAnimation()
    {
        if (_animating) return;
        _animating = true;
        CompositionTarget.Rendering += OnFrame;
    }

    private void StopAnimation()
    {
        if (!_animating) return;
        _animating = false;
        CompositionTarget.Rendering -= OnFrame;
    }

    private void OnFrame(object? sender, EventArgs e)
    {
        var moving = false;
        foreach (var id in _current.Keys.ToList())
        {
            if (!_target.TryGetValue(id, out var t)) continue;
            var c = _current[id];
            var dx = t.X - c.X;
            var dy = t.Y - c.Y;
            if (Math.Abs(dx) < 0.4 && Math.Abs(dy) < 0.4) { _current[id] = new Point(t.X, t.Y); continue; }
            _current[id] = new Point(c.X + dx * 0.22, c.Y + dy * 0.22);
            moving = true;
        }
        InvalidateVisual();
        if (!moving) StopAnimation();
    }

    private Point ToScreen(Point world) => new(ActualWidth / 2 + _pan.X + world.X * _zoom, ActualHeight / 2 + _pan.Y + world.Y * _zoom);

    private void ZoomAround(Point screen, double factor)
    {
        var z2 = Math.Clamp(_zoom * factor, 0.15, 4);
        var cx = ActualWidth / 2;
        var cy = ActualHeight / 2;
        var wx = (screen.X - cx - _pan.X) / _zoom;
        var wy = (screen.Y - cy - _pan.Y) / _zoom;
        _pan = new Vector(screen.X - cx - wx * z2, screen.Y - cy - wy * z2);
        _zoom = z2;
        InvalidateVisual();
    }

    private string? HitTest(Point screen)
    {
        string? best = null;
        var bestD = double.MaxValue;
        foreach (var n in Graph.Nodes)
        {
            if (!_current.TryGetValue(n.Id, out var w)) continue;
            var p = ToScreen(w);
            var d = (p - screen).Length;
            if (d <= Math.Max(11, Radius(n) * Math.Min(_zoom, 1.4) + 4) && d < bestD) { best = n.Id; bestD = d; }
        }
        return best;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        ZoomAround(e.GetPosition(this), e.Delta > 0 ? 1.15 : 1 / 1.15);
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        _downAt = e.GetPosition(this);
        _panStart = _downAt;
        _panOrigin = _pan;
        _mouseDown = true;
        _dragged = false;
        CaptureMouse();
        if (e.ClickCount == 2) { FitToView(); _mouseDown = false; ReleaseMouseCapture(); }
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var p = e.GetPosition(this);
        if (_mouseDown)
        {
            if ((p - _downAt).Length > 4) _dragged = true;
            if (_dragged)
            {
                _pan = _panOrigin + (p - _panStart);
                Cursor = Cursors.SizeAll;
                InvalidateVisual();
                return;
            }
        }
        var hit = HitTest(p);
        if (hit != _hover)
        {
            _hover = hit;
            Cursor = hit is null ? Cursors.Arrow : Cursors.Hand;
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_mouseDown && !_dragged) SelectedId = HitTest(e.GetPosition(this));
        _mouseDown = false;
        Cursor = _hover is null ? Cursors.Arrow : Cursors.Hand;
        ReleaseMouseCapture();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        if (_hover is not null) { _hover = null; InvalidateVisual(); }
    }

    private static double Radius(MapNode n) => n.Kind switch
    {
        MapNodeKind.ThisPc => 15,
        MapNodeKind.Gateway => 11,
        MapNodeKind.LanDevice => 8,
        MapNodeKind.Overflow => 9,
        _ => 5 + Math.Min(5, Math.Log2(Math.Max(1, n.ConnectionCount))),
    };

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));
        if (ActualWidth < 20 || ActualHeight < 20) return;

        var pc = ToScreen(new Point(0, 0));
        // Faint rings mark the local network and the outer area.
        dc.DrawEllipse(null, RingPen, pc, NetworkMapLayout.InnerRadius * _zoom, NetworkMapLayout.InnerRadius * _zoom);
        if (Graph.Nodes.Any(n => n.Kind is MapNodeKind.RemoteEndpoint or MapNodeKind.Overflow))
            dc.DrawEllipse(null, RingPen, pc, NetworkMapLayout.OuterRadius * _zoom, NetworkMapLayout.OuterRadius * _zoom);

        var nodes = Graph.Nodes;
        var byId = nodes.ToDictionary(n => n.Id);
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        foreach (var edge in Graph.Edges)
        {
            if (!byId.ContainsKey(edge.ToId) || !_current.TryGetValue(edge.ToId, out var w)) continue;
            var to = ToScreen(w);
            var selected = edge.ToId == SelectedId;
            Pen pen;
            if (!edge.Observed) pen = LanLinkPen;
            else
            {
                var strength = Math.Min(1, 0.35 + Math.Log2(1 + edge.ConnectionCount) / 6);
                var c = (byte)(0x40 + strength * 0x80);
                pen = new Pen(new SolidColorBrush(selected ? Color.FromRgb(0xF2, 0xF2, 0xF2) : Color.FromRgb(c, c, c)), selected ? 2 : 0.8 + strength * 1.4);
            }
            dc.DrawLine(pen, pc, to);
        }

        foreach (var n in nodes)
        {
            if (!_current.TryGetValue(n.Id, out var w)) continue;
            var p = ToScreen(w);
            if (p.X < -40 || p.Y < -40 || p.X > ActualWidth + 40 || p.Y > ActualHeight + 40) continue;
            var r = Radius(n) * Math.Clamp(_zoom, 0.6, 1.4);
            var selected = n.Id == SelectedId;
            var hovered = n.Id == _hover;
            var rect = new Rect(p.X - r, p.Y - r, r * 2, r * 2);

            switch (n.Kind)
            {
                case MapNodeKind.ThisPc:
                    dc.DrawRectangle(PcFill, selected ? SelectedPen : null, rect);
                    break;
                case MapNodeKind.Gateway:
                    dc.DrawRectangle(NodeFill, selected ? SelectedPen : StrongNodePen, rect);
                    dc.DrawRectangle(PcFill, null, new Rect(p.X - r / 3, p.Y - r / 3, r * 2 / 3, r * 2 / 3));
                    break;
                case MapNodeKind.LanDevice:
                    dc.DrawRectangle(NodeFill, selected ? SelectedPen : StrongNodePen, rect);
                    break;
                case MapNodeKind.Overflow:
                    dc.DrawRectangle(NodeFill, selected ? SelectedPen : OverflowPen, rect);
                    break;
                default:
                    dc.DrawEllipse(NodeFill, selected ? SelectedPen : hovered ? StrongNodePen : NodePen, p, r, r);
                    break;
            }

            var showLabel = n.Kind != MapNodeKind.RemoteEndpoint || selected || hovered || _zoom >= 1.0;
            if (!showLabel) continue;
            var label = new FormattedText(n.Label, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface("Segoe UI"), 11.5, LabelBrush, dpi) { MaxTextWidth = 190, MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis };
            dc.DrawText(label, new Point(p.X - label.Width / 2, p.Y + r + 4));
            if (n.Kind != MapNodeKind.RemoteEndpoint && n.Detail is { } detail || (selected || hovered) && n.Detail is not null)
            {
                var d = new FormattedText(n.Detail!, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                    new Typeface("Segoe UI"), 10, DetailBrush, dpi) { MaxTextWidth = 190, MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis };
                dc.DrawText(d, new Point(p.X - d.Width / 2, p.Y + r + 18));
            }
        }
    }
}
