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
    private static readonly Brush CanvasBackground = FrozenBrush(Color.FromRgb(235, 241, 238));
    private static readonly Brush LabelTagBackground = FrozenBrush(Color.FromArgb(200, 255, 255, 255));
    private static readonly Brush ScaleBarBackground = FrozenBrush(Color.FromArgb(210, 255, 255, 255));
    private static readonly Pen ScaleBarBorder = FrozenPen(Color.FromRgb(195, 210, 201), 1.0);
    private static readonly Pen ScaleBarInk = FrozenPen(Color.FromRgb(47, 79, 79), 2.0);
    private static readonly Pen TrailHaloPen = FrozenPen(Color.FromArgb(190, 255, 255, 255), 4.6);
    private static readonly Pen TrailPen = FrozenPen(Color.FromRgb(14, 118, 112), 2.4);
    private static readonly Typeface UiTypeface = new("Microsoft YaHei UI");

    private readonly Queue<MapPoint> trail = new();
    private readonly List<(StreamGeometry Shape, Brush Fill, string Label)> shapes = [];
    private readonly PrescriptionViewport viewport = new();
    private DrawingGroup? overview;
    private Rect bounds;
    private ViewportMatrix viewMatrix = new(1, 0, 0, 1, 0, 0, 1, 0);
    private DepthDecision? decision;
    private Point? drag;
    private Point dragOrigin;
    private bool picking;

    public event Action<MapPoint>? Picked;
    public event Action? ViewStateChanged;

    public bool Picking
    {
        get => picking;
        set
        {
            if (picking == value) return;
            picking = value;
            viewport.SetPicking(value);
            Cursor = value ? Cursors.Cross : null;
            InvalidateVisual();
            ViewStateChanged?.Invoke();
        }
    }

    public bool AutoFollow
    {
        get => viewport.AutoFollow;
        set
        {
            if (value && picking)
            {
                picking = false;
                Cursor = null;
            }
            if (!viewport.SetAutoFollow(value)) return;
            InvalidateVisual();
            ViewStateChanged?.Invoke();
        }
    }

    public bool HeadingUp
    {
        get => viewport.HeadingUp;
        set
        {
            if (value && picking)
            {
                picking = false;
                Cursor = null;
            }
            if (!viewport.SetHeadingUp(value)) return;
            InvalidateVisual();
            ViewStateChanged?.Invoke();
        }
    }

    public bool HasLayer => !bounds.IsEmpty && shapes.Count > 0;
    public bool HasLivePosition => decision?.Antenna != null;
    public bool HasFocus => viewport.HasFocus;
    public bool EffectiveFollowing => viewport.EffectiveFollowing;
    public double ActiveRotationDeg => viewport.ActiveRotationDeg;
    public double ZoomLevel => viewport.Zoom;
    public string Legend { get; private set; } = "";
    public IReadOnlyList<(string Label, Brush Fill)> Swatches { get; private set; } = [];
    public MapPoint Start { get; private set; }
    public MapPoint End { get; private set; }

    private static SolidColorBrush FrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Pen FrozenPen(Color color, double thickness)
    {
        var pen = new Pen(FrozenBrush(color), thickness)
        {
            LineJoin = PenLineJoin.Round,
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };
        pen.Freeze();
        return pen;
    }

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
        return FrozenBrush(Color.FromRgb(Mix(from.R, to.R), Mix(from.G, to.G), Mix(from.B, to.B)));
    }

    public void SetLayer(PrescriptionMap? map)
    {
        shapes.Clear();
        overview = null;
        Swatches = [];
        Start = End = default;
        bounds = Rect.Empty;
        Legend = "";
        trail.Clear();
        decision = null;
        viewport.ClearBounds();
        if (map == null)
        {
            InvalidateVisual();
            ViewStateChanged?.Invoke();
            return;
        }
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
        viewport.SetBounds(new(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom));
        // Keep the fills opaque at shared edges. Paths, labels and icons stay antialiased.
        overview = new DrawingGroup();
        RenderOptions.SetEdgeMode(overview, EdgeMode.Aliased);
        using (var drawing = overview.Open())
            foreach (var item in shapes) drawing.DrawGeometry(item.Fill, null, item.Shape);
        overview.Freeze();
        InvalidateVisual();
        ViewStateChanged?.Invoke();
    }

    public void Fit()
    {
        viewport.Fit();
        InvalidateVisual();
        ViewStateChanged?.Invoke();
    }

    public void ZoomIn() => ZoomAtCenter(1.35);
    public void ZoomOut() => ZoomAtCenter(1 / 1.35);

    private void ZoomAtCenter(double factor)
    {
        if (!HasLayer || ActualWidth < 60 || ActualHeight < 60) return;
        if (viewport.ZoomBy(factor, ActualWidth, ActualHeight))
        {
            InvalidateVisual();
            ViewStateChanged?.Invoke();
        }
    }

    public void ClearTrack()
    {
        trail.Clear();
        decision = null;
        viewport.ClearTracking();
        InvalidateVisual();
        ViewStateChanged?.Invoke();
    }

    public void Show(DepthDecision current, double? courseDeg = null, double? speedKmh = null)
    {
        bool hadFocus = viewport.HasFocus;
        double previousRotation = viewport.ActiveRotationDeg;
        decision = current;
        if (current.Points is { } position)
        {
            trail.Enqueue(position.Current);
            if (trail.Count > 1800) trail.Dequeue();
        }
        viewport.UpdateTarget(current.Antenna, current.Points?.Current, courseDeg, speedKmh);
        InvalidateVisual();
        if (hadFocus != viewport.HasFocus || Math.Abs(previousRotation - viewport.ActiveRotationDeg) > 0.25)
            ViewStateChanged?.Invoke();
    }

    private static Point World(MapPoint point) => new(point.East, point.North);

    private Point Screen(MapPoint point)
    {
        var p = viewMatrix.WorldToScreen(point);
        return new(p.X, p.Y);
    }

    private ScreenPoint ScreenStruct(MapPoint point) => viewMatrix.WorldToScreen(point);

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        var area = new Rect(RenderSize);
        dc.DrawRectangle(CanvasBackground, null, area);
        if (ActualWidth < 60 || ActualHeight < 60) return;
        dc.PushClip(new RectangleGeometry(area));
        if (!HasLayer)
        {
            Text(dc, "选择处方图或载入示例地块", new Point(20, ActualHeight / 2 - 12), 16);
            dc.Pop();
            return;
        }

        viewMatrix = viewport.ComputeTransform(ActualWidth, ActualHeight);
        var scale = viewMatrix.Scale;
        var wpfMatrix = new Matrix(viewMatrix.M11, viewMatrix.M12, viewMatrix.M21, viewMatrix.M22,
            viewMatrix.OffsetX, viewMatrix.OffsetY);
        var visibleBounds = viewMatrix.VisibleWorldBounds(ActualWidth, ActualHeight);
        var visibleRect = visibleBounds.IsValid
            ? new Rect(visibleBounds.MinEast, visibleBounds.MinNorth, visibleBounds.Width, visibleBounds.Height)
            : bounds;

        dc.PushTransform(new MatrixTransform(wpfMatrix));
        dc.DrawDrawing(overview);
        var outline = new Pen(Brushes.DarkSlateGray, 0.7 / scale);
        outline.Freeze();
        foreach (var item in shapes)
        {
            var box = item.Shape.Bounds;
            if (!box.IntersectsWith(visibleRect)) continue;
            if (Math.Min(box.Width, box.Height) * scale >= 16) dc.DrawGeometry(null, outline, item.Shape);
        }
        dc.Pop();

        VehicleScreenLayout? vehicle = null;
        double iconScale = Math.Min(ActualWidth, ActualHeight) < 340 ? 0.85 : 1.0;
        if (decision?.Antenna is MapPoint a)
        {
            var antennaScreen = ScreenStruct(a);
            ScreenPoint? planterScreen = decision.Points is { } row ? ScreenStruct(row.Current) : null;
            ScreenPoint? aheadScreen = decision.Points is { } rowAhead ? ScreenStruct(rowAhead.Ahead) : null;
            vehicle = PrescriptionViewport.ComputeVehicleLayout(
                antennaScreen, planterScreen, aheadScreen,
                viewport.HeadingDeg, viewMatrix.RotationDeg, iconScale);
        }

        // Keep polygon text tags clear of vehicle icons and corner map HUD overlays.
        var placed = new List<Rect>
        {
            new(0, 0, 170, 50),
            new(Math.Max(0, ActualWidth - 115), 0, 115, 52),
            new(Math.Max(0, ActualWidth - 58), Math.Max(0, ActualHeight - 98), 58, 98),
            new(0, Math.Max(0, ActualHeight - 44), 160, 44)
        };
        void Reserve(ScreenPoint pt, double halfWidth, double halfHeight) =>
            placed.Add(new Rect(pt.X - halfWidth, pt.Y - halfHeight, halfWidth * 2, halfHeight * 2));

        if (vehicle is { } pose)
        {
            Reserve(pose.TractorCenter, 22 * iconScale, 24 * iconScale);
            Reserve(pose.PlanterCenter, 22 * iconScale, 18 * iconScale);
            if (pose.ExactAheadPoint is { } ah) Reserve(ah, 12, 12);
        }

        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        foreach (var (shape, _, label) in shapes)
        {
            var box = shape.Bounds;
            if (!box.IntersectsWith(visibleRect)) continue;
            if (box.Width * scale < 115 || box.Height * scale < 72) continue;
            var center = new Point(box.Left + box.Width / 2, box.Top + box.Height * 0.75);
            var at = wpfMatrix.Transform(center);
            if (!area.Contains(at)) continue;
            var text = new FormattedText(label, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                UiTypeface, 17, Brushes.DarkSlateGray, dpi);
            var tag = new Rect(at.X - text.Width / 2 - 9, at.Y - text.Height / 2 - 4, text.Width + 18, text.Height + 8);
            if (!area.Contains(tag) || !shape.FillContains(center) || placed.Any(r => r.IntersectsWith(tag))) continue;
            placed.Add(tag);
            dc.DrawRoundedRectangle(LabelTagBackground, null, tag, 6, 6);
            dc.DrawText(text, new Point(tag.X + 9, tag.Y + 4));
        }

        if (trail.Count > 1)
        {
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
            path.Freeze();
            dc.DrawGeometry(null, TrailHaloPen, path);
            dc.DrawGeometry(null, TrailPen, path);
        }

        if (vehicle is { } rig)
        {
            var tractorCenter = new Point(rig.TractorCenter.X, rig.TractorCenter.Y);
            var planterCenter = new Point(rig.PlanterCenter.X, rig.PlanterCenter.Y);
            var tractorHitch = new Point(rig.TractorHitch.X, rig.TractorHitch.Y);
            var planterHitch = new Point(rig.PlanterHitch.X, rig.PlanterHitch.Y);

            bool showAheadTarget = false;
            Point aheadPt = default;
            if (rig.ExactAheadPoint is { } ah)
            {
                aheadPt = new Point(ah.X, ah.Y);
                double distFromAntenna = double.Hypot(ah.X - rig.TractorCenter.X, ah.Y - rig.TractorCenter.Y);
                showAheadTarget = rig.ShowLookaheadLine || distFromAntenna >= 3.0;
                if (rig.ShowLookaheadLine && rig.ExactSeedingPoint is { } seed)
                    MapVehicleArtwork.DrawLookaheadLine(dc, new Point(seed.X, seed.Y), aheadPt);
            }

            MapVehicleArtwork.DrawHitch(dc, tractorHitch, planterHitch);
            var tone = rig.HasLivePlanter ? MapVehicleArtwork.Classify(decision) : MapVehicleArtwork.PlanterTone.Standby;
            MapVehicleArtwork.DrawPlanter(dc, planterCenter, rig.ScreenHeadingDeg, iconScale, tone);
            MapVehicleArtwork.DrawTractor(dc, tractorCenter, rig.ScreenHeadingDeg, iconScale);

            if (rig.PlanterOffsetApplied && rig.ExactSeedingPoint is { } exactSeed &&
                double.Hypot(exactSeed.X - rig.TractorCenter.X, exactSeed.Y - rig.TractorCenter.Y) >= 3.0)
            {
                MapVehicleArtwork.DrawExactSeedingMarker(dc, new Point(exactSeed.X, exactSeed.Y));
            }

            if (showAheadTarget)
                MapVehicleArtwork.DrawLookaheadTarget(dc, aheadPt);
        }

        DrawScaleBar(dc, scale, dpi);
        dc.Pop();
    }

    private void DrawScaleBar(DrawingContext dc, double scale, double dpi)
    {
        double raw = ActualWidth * 0.22 / scale;
        if (!double.IsFinite(raw) || raw <= 0) return;
        double magnitude = Math.Pow(10, Math.Floor(Math.Log10(raw)));
        double factor = raw / magnitude;
        double length = (factor >= 5 ? 5 : factor >= 2 ? 2 : 1) * magnitude;
        double barWidth = Math.Clamp(length * scale, 26, Math.Max(40, ActualWidth * 0.35));

        var label = new FormattedText($"{length:G3} m", CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            UiTypeface, 12.5, Brushes.DarkSlateGray, dpi);
        double boxWidth = Math.Max(barWidth, label.Width) + 18;
        var box = new Rect(10, ActualHeight - 36, boxWidth, 26);
        dc.DrawRoundedRectangle(ScaleBarBackground, ScaleBarBorder, box, 6, 6);
        dc.DrawText(label, new Point(box.X + 9, box.Y + 2));
        double y = box.Bottom - 5;
        dc.DrawLine(ScaleBarInk, new Point(box.X + 9, y), new Point(box.X + 9 + barWidth, y));
        dc.DrawLine(ScaleBarInk, new Point(box.X + 9, y - 3), new Point(box.X + 9, y));
        dc.DrawLine(ScaleBarInk, new Point(box.X + 9 + barWidth, y - 3), new Point(box.X + 9 + barWidth, y));
    }

    private void Text(DrawingContext dc, string text, Point position, double size) =>
        dc.DrawText(new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            UiTypeface, size, Brushes.DarkSlateGray,
            VisualTreeHelper.GetDpi(this).PixelsPerDip), position);

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (!HasLayer || ActualWidth < 60 || ActualHeight < 60) return;
        var pos = e.GetPosition(this);
        double factor = e.Delta > 0 ? 1.35 : 1 / 1.35;
        if (viewport.ZoomBy(factor, ActualWidth, ActualHeight, new(pos.X, pos.Y)))
        {
            InvalidateVisual();
            ViewStateChanged?.Invoke();
        }
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (!HasLayer) return;
        var p = e.GetPosition(this);
        if (picking)
        {
            if (viewMatrix.TryScreenToWorld(new(p.X, p.Y), out var world))
                Picked?.Invoke(world);
        }
        else if (e.ClickCount == 2)
        {
            Fit();
        }
        else
        {
            dragOrigin = p;
            drag = p;
            CaptureMouse();
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (drag is not { } from || !IsMouseCaptured) return;
        var p = e.GetPosition(this);
        var delta = p - from;
        double totalDrag = (p - dragOrigin).Length;
        bool wasFollowing = viewport.EffectiveFollowing;
        bool disengaged = viewport.PanBy(delta.X, delta.Y, totalDrag);
        drag = p;
        if (disengaged || !wasFollowing) InvalidateVisual();
        if (disengaged) ViewStateChanged?.Invoke();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        drag = null;
        ReleaseMouseCapture();
    }
}
