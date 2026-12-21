using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using DepthControl.Core;
using DepthControl.Prescription;

namespace DepthControl.Desktop;

public sealed class PrescriptionMapView : FrameworkElement
{
    private readonly Queue<MapPoint> trail = new();
    private readonly List<(StreamGeometry Shape, Brush Fill, string Label)> shapes = [];
    private DrawingGroup? overview;
    private Rect bounds;
    private Matrix transform = Matrix.Identity;
    private DepthDecision? decision;
    private double zoom = 1;
    private Vector pan;
    private Point? drag;
    public event Action<MapPoint>? Picked;
    public bool Picking { get; set; }
    public string Legend { get; private set; } = "";
    public IReadOnlyList<(string Label, Brush Fill)> Swatches { get; private set; } = [];
    public MapPoint Start { get; private set; }
    public MapPoint End { get; private set; }

    private static Brush DepthBrush(double t)
    {
        // Cyan, green, yellow, orange. Small legends use evenly spaced classes.
        var (from, to) = t switch
        {
            < 1 => (Color.FromRgb(146, 224, 220), Color.FromRgb(76, 180, 131)),
            < 2 => (Color.FromRgb(76, 180, 131), Color.FromRgb(250, 209, 95)),
            _ => (Color.FromRgb(250, 209, 95), Color.FromRgb(232, 128, 45))
        };
        double fraction = t - Math.Min(2, Math.Floor(t));
        byte Mix(byte low, byte high) => (byte)Math.Round(low + fraction * (high - low));
        var brush = new SolidColorBrush(Color.FromRgb(Mix(from.R, to.R), Mix(from.G, to.G), Mix(from.B, to.B)));
        brush.Freeze();
        return brush;
    }

    public void SetLayer(PrescriptionMap? map)
    {
        shapes.Clear();
        overview = null;
        Swatches = [];
        Start = End = default;
        bounds = Rect.Empty;
        Legend = "";
        ClearTrack();
        Fit();
        if (map == null) return;
        (Start, End) = map.SuggestedTrack;
        var depths = map.Polygons.Select(p => p.DepthMm).OfType<double>().Where(d => double.IsFinite(d) && d > 0)
            .Distinct().Order().ToArray();
        if (depths.Length == 0) throw new InvalidDataException("所选字段没有有效的正值播深。");
        double min = depths[0], max = depths[^1];
        Legend = $"浅 {min:0.##} — 深 {max:0.##} mm  ·  {map.Polygons.Count} 个图斑";
        var colors = new Dictionary<double, Brush>();
        var swatches = new List<(string Label, Brush Fill)>();
        for (int i = 0; i < depths.Length; i++)
        {
            var d = depths[i];
            var t = depths.Length <= 6 ? (double)i / Math.Max(1, depths.Length - 1) : (d - min) / (max - min);
            var fill = colors[d] = DepthBrush(3 * t);
            if (depths.Length <= 6) swatches.Add(($"{d:0.##}", fill));
            else if (d == min || d == max) swatches.Add(($"{(d == min ? "浅" : "深")} {d:0.##}", fill));
        }
        if (map.Polygons.Any(p => p.NoPrescription)) swatches.Add(("无处方", Brushes.Silver));
        if (map.Polygons.Any(p => !p.NoPrescription && p.DepthMm == null)) swatches.Add(("无效", Brushes.IndianRed));
        Swatches = swatches;
        foreach (var polygon in map.Polygons)
        {
            var shape = new StreamGeometry { FillRule = FillRule.EvenOdd };
            using (var ctx = shape.Open())
            {
                foreach (var ring in polygon.Rings)
                {
                    if (ring.Count < 3) continue;
                    ctx.BeginFigure(World(ring[0]), true, true);
                    for (int i = 1; i < ring.Count; i++) ctx.LineTo(World(ring[i]), true, false);
                }
            }
            shape.Freeze();
            bounds.Union(shape.Bounds);
            Brush fill = polygon.DepthMm is double d ? colors[d] : polygon.NoPrescription ? Brushes.Silver : Brushes.IndianRed;
            var label = polygon.DepthMm.HasValue ? $"{polygon.DepthMm:0.##} mm" : polygon.NoPrescription ? "无处方" : "无效";
            shapes.Add((shape, fill, label));
        }
        if (bounds.IsEmpty || bounds.Width <= 0 || bounds.Height <= 0) throw new InvalidDataException("无有效面范围。");
        // Keep the fills opaque at shared edges. Paths, labels and icons stay antialiased.
        overview = new DrawingGroup();
        RenderOptions.SetEdgeMode(overview, EdgeMode.Aliased);
        using (var drawing = overview.Open())
            foreach (var item in shapes) drawing.DrawGeometry(item.Fill, null, item.Shape);
        overview.Freeze();
    }

    public void Fit()
    {
        zoom = 1;
        pan = default;
        InvalidateVisual();
    }

    public void ClearTrack()
    {
        trail.Clear();
        decision = null;
        InvalidateVisual();
    }

    public void Show(DepthDecision current)
    {
        decision = current;
        if (current.Points is { } position)
        {
            trail.Enqueue(position.Current);
            if (trail.Count > 1800) trail.Dequeue();
        }
        InvalidateVisual();
    }

    private static Point World(MapPoint point) => new(point.East, point.North);
    private Point Screen(MapPoint point) => transform.Transform(World(point));

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        var area = new Rect(RenderSize);
        dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(235, 241, 238)), null, area);
        if (ActualWidth < 60 || ActualHeight < 60) return;
        dc.PushClip(new RectangleGeometry(area));
        if (bounds.IsEmpty || shapes.Count == 0)
        {
            Text(dc, "选择处方图或载入示例地块", new Point(20, ActualHeight / 2 - 12), 16);
            dc.Pop();
            return;
        }
        var scale = zoom * Math.Min((ActualWidth - 44) / bounds.Width, (ActualHeight - 44) / bounds.Height);
        transform = new Matrix(scale, 0, 0, -scale,
            ActualWidth / 2 + pan.X - (bounds.Left + bounds.Width / 2) * scale,
            ActualHeight / 2 + pan.Y + (bounds.Top + bounds.Height / 2) * scale);
        dc.PushTransform(new MatrixTransform(transform));
        dc.DrawDrawing(overview);
        var outline = new Pen(Brushes.DarkSlateGray, 0.7 / scale);
        foreach (var item in shapes)
        {
            var box = item.Shape.Bounds;
            if (Math.Min(box.Width, box.Height) * scale >= 16) dc.DrawGeometry(null, outline, item.Shape);
        }
        dc.Pop();
        // Keep a constant screen font size, and skip thin zones and points inside holes.
        var placed = new List<Rect>();
        void Reserve(MapPoint p)
        {
            Point pt = Screen(p);
            placed.Add(new Rect(pt.X - 10, pt.Y - 10, 20, 20));
        }
        if (decision?.Antenna is { } location) Reserve(location);
        if (decision?.Points is { } points) { Reserve(points.Current); Reserve(points.Ahead); }
        foreach (var (shape, _, label) in shapes)
        {
            var box = shape.Bounds;
            if (box.Width * scale < 115 || box.Height * scale < 72) continue;
            var center = new Point(box.Left + box.Width / 2, box.Top + box.Height * 0.75);
            var at = transform.Transform(center);
            if (!area.Contains(at)) continue;
            var text = new FormattedText(label, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface("Microsoft YaHei UI"), 17, Brushes.DarkSlateGray, VisualTreeHelper.GetDpi(this).PixelsPerDip);
            var tag = new Rect(at.X - text.Width/2 - 9, at.Y - text.Height/2 - 4, text.Width + 18, text.Height + 8);
            if (!area.Contains(tag) || !shape.FillContains(center) || placed.Any(r => r.IntersectsWith(tag))) continue;
            placed.Add(tag);
            dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(190, 255, 255, 255)), null, tag, 6, 6);
            dc.DrawText(text, new Point(tag.X + 9, tag.Y + 4));
        }
        var path = new StreamGeometry();
        using (var ctx = path.Open())
        {
            bool first = true;
            foreach (var p in trail)
            {
                if (first) ctx.BeginFigure(Screen(p), false, false);
                else ctx.LineTo(Screen(p), true, false);
                first = false;
            }
        }
        dc.DrawGeometry(null, new Pen(Brushes.Teal, 2), path);

        if (decision?.Antenna is MapPoint a)
        {
            var antenna = Screen(a);
            double size = shapes.Count > 100 && zoom < 3 ? 3 : 5;
            var ink = new Pen(Brushes.MidnightBlue, 1.5);
            dc.DrawEllipse(Brushes.MidnightBlue, new Pen(Brushes.White, 1), antenna, size, size);
            if (decision.Points is { } row)
            {
                var now = Screen(row.Current);
                var ahead = Screen(row.Ahead);
                dc.DrawLine(ink, antenna, now);
                dc.DrawLine(new Pen(Brushes.DarkRed, 1.5) { DashStyle = DashStyles.Dash }, now, ahead);
                dc.DrawRectangle(null, ink, new Rect(now.X - size, now.Y - size, size * 2, size * 2));
                dc.DrawEllipse(null, new Pen(Brushes.DarkRed, 2), ahead, size + 3, size + 3);
            }
        }
        Text(dc, "↑ 北", new Point(ActualWidth - 46, 6), 15);
        var length = Math.Pow(10, Math.Floor(Math.Log10(ActualWidth * 0.22 / scale)));
        var y = ActualHeight - 12;
        dc.DrawLine(new Pen(Brushes.DarkSlateGray, 2), new(12, y), new(12 + length * scale, y));
        Text(dc, $"{length:G3} m", new Point(12, y - 21), 13);
        dc.Pop();
    }

    private void Text(DrawingContext dc, string text, Point position, double size) =>
        dc.DrawText(new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface("Microsoft YaHei UI"), size, Brushes.DarkSlateGray,
            VisualTreeHelper.GetDpi(this).PixelsPerDip), position);

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        var next = Math.Clamp(zoom * (e.Delta > 0 ? 1.35 : 1 / 1.35), 1, 100);
        var offset = e.GetPosition(this) - new Point(ActualWidth / 2, ActualHeight / 2);
        pan = next == 1 ? default : offset - (offset - pan) * (next / zoom);
        zoom = next;
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (bounds.IsEmpty || !transform.HasInverse) return;
        var p = e.GetPosition(this);
        if (Picking)
        {
            var inverse = transform;
            inverse.Invert();
            var w = inverse.Transform(p);
            Picked?.Invoke(new(w.X, w.Y));
        }
        else if (e.ClickCount == 2) Fit();
        else { drag = p; CaptureMouse(); }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (drag is not { } from || !IsMouseCaptured) return;
        var p = e.GetPosition(this);
        pan += p - from;
        drag = p;
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        drag = null;
        ReleaseMouseCapture();
    }
}
