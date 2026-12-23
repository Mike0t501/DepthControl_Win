using System.Windows;
using System.Windows.Media;
using DepthControl.Core;

namespace DepthControl.Desktop;

/// <summary>
/// Frozen top-down vector artwork for the tractor (GNSS antenna mount at origin)
/// and precision planter/seeder unit (seeding opener at origin), pointing up (-Y).
/// </summary>
internal static class MapVehicleArtwork
{
    public enum PlanterTone { Ready, Warning, Alert, Standby }

    private static readonly DrawingGroup TractorDrawing = BuildTractor();
    private static readonly DrawingGroup PlanterReady = BuildPlanter(Color.FromRgb(21, 115, 71));
    private static readonly DrawingGroup PlanterWarning = BuildPlanter(Color.FromRgb(200, 122, 8));
    private static readonly DrawingGroup PlanterAlert = BuildPlanter(Color.FromRgb(184, 40, 40));
    private static readonly DrawingGroup PlanterStandby = BuildPlanter(Color.FromRgb(90, 111, 124));

    private static readonly Pen HitchHaloPen = FrozenPen(Color.FromArgb(235, 255, 255, 255), 4.4);
    private static readonly Pen HitchBarPen = FrozenPen(Color.FromRgb(35, 51, 64), 2.2);
    private static readonly Brush HitchPinBrush = FrozenBrush(Color.FromRgb(35, 51, 64));
    private static readonly Pen HitchPinStroke = FrozenPen(Colors.White, 1.0);

    private static readonly Pen LookaheadHaloPen = FrozenPen(Color.FromArgb(220, 255, 255, 255), 3.4, DashStyles.Dash);
    private static readonly Pen LookaheadLinePen = FrozenPen(Color.FromRgb(168, 24, 24), 1.8, DashStyles.Dash);
    private static readonly Pen LookaheadRingHalo = FrozenPen(Color.FromArgb(235, 255, 255, 255), 3.8);
    private static readonly Pen LookaheadRingPen = FrozenPen(Color.FromRgb(168, 24, 24), 2.0);
    private static readonly Brush LookaheadDotBrush = FrozenBrush(Color.FromRgb(168, 24, 24));
    private static readonly Brush ExactPinBrush = FrozenBrush(Color.FromRgb(17, 107, 87));

    public static PlanterTone Classify(DepthDecision? decision) => decision?.State switch
    {
        DecisionState.Ready => PlanterTone.Ready,
        DecisionState.Confirming or DecisionState.LowSpeed or DecisionState.NoCourse
            or DecisionState.Outside or DecisionState.NoPrescription => PlanterTone.Warning,
        DecisionState.Invalid or DecisionState.Conflict or DecisionState.OutOfRange
            or DecisionState.MissingFix => PlanterTone.Alert,
        _ => PlanterTone.Standby
    };

    public static void DrawHitch(DrawingContext dc, Point from, Point to)
    {
        dc.DrawLine(HitchHaloPen, from, to);
        dc.DrawLine(HitchBarPen, from, to);
        dc.DrawEllipse(HitchPinBrush, HitchPinStroke, from, 2.3, 2.3);
        dc.DrawEllipse(HitchPinBrush, HitchPinStroke, to, 2.3, 2.3);
    }

    public static void DrawTractor(DrawingContext dc, Point center, double angleDeg, double scale)
    {
        dc.PushTransform(PoseTransform(center, angleDeg, scale));
        dc.DrawDrawing(TractorDrawing);
        dc.Pop();
    }

    public static void DrawPlanter(DrawingContext dc, Point center, double angleDeg, double scale, PlanterTone tone)
    {
        var artwork = tone switch
        {
            PlanterTone.Ready => PlanterReady,
            PlanterTone.Warning => PlanterWarning,
            PlanterTone.Alert => PlanterAlert,
            _ => PlanterStandby
        };
        dc.PushTransform(PoseTransform(center, angleDeg, scale));
        dc.DrawDrawing(artwork);
        dc.Pop();
    }

    public static void DrawExactSeedingMarker(DrawingContext dc, Point point)
    {
        dc.DrawEllipse(ExactPinBrush, HitchPinStroke, point, 3.2, 3.2);
    }

    public static void DrawLookaheadLine(DrawingContext dc, Point origin, Point ahead)
    {
        dc.DrawLine(LookaheadHaloPen, origin, ahead);
        dc.DrawLine(LookaheadLinePen, origin, ahead);
    }

    public static void DrawLookaheadTarget(DrawingContext dc, Point ahead)
    {
        dc.DrawEllipse(null, LookaheadRingHalo, ahead, 7.5, 7.5);
        dc.DrawEllipse(null, LookaheadRingPen, ahead, 7.5, 7.5);
        dc.DrawEllipse(LookaheadDotBrush, HitchPinStroke, ahead, 2.7, 2.7);
    }

    private static Transform PoseTransform(Point center, double angleDeg, double scale)
    {
        var matrix = Matrix.Identity;
        matrix.Scale(scale, scale);
        matrix.Rotate(angleDeg);
        matrix.Translate(center.X, center.Y);
        var transform = new MatrixTransform(matrix);
        transform.Freeze();
        return transform;
    }

    private static DrawingGroup BuildTractor()
    {
        var group = new DrawingGroup();
        using (var dc = group.Open())
        {
            var whiteHalo = FrozenPen(Color.FromArgb(245, 255, 255, 255), 3.4);
            var tireFill = FrozenBrush(Color.FromRgb(30, 43, 54));
            var tireStroke = FrozenPen(Color.FromRgb(18, 28, 36), 0.7);
            var treadPen = FrozenPen(Color.FromRgb(98, 118, 134), 1.1);
            var axleBrush = FrozenBrush(Color.FromRgb(44, 62, 76));
            var bodyFill = FrozenBrush(Color.FromRgb(30, 98, 178));
            var bodyStroke = FrozenPen(Color.FromRgb(16, 45, 81), 0.9);
            var hoodHighlight = FrozenBrush(Color.FromRgb(88, 154, 224));
            var grilleBrush = FrozenBrush(Color.FromRgb(16, 45, 81));
            var headlightBrush = FrozenBrush(Color.FromRgb(255, 247, 208));
            var cabGlass = FrozenBrush(Color.FromRgb(182, 223, 246));
            var cabStroke = FrozenPen(Color.FromRgb(22, 66, 111), 1.0);
            var windshield = FrozenBrush(Color.FromRgb(78, 138, 182));
            var roofFill = FrozenBrush(Color.FromRgb(234, 247, 255));
            var roofStroke = FrozenPen(Color.FromRgb(38, 93, 147), 0.8);
            var antennaRingStroke = FrozenPen(Color.FromRgb(16, 45, 81), 1.2);
            var hitchBrush = FrozenBrush(Color.FromRgb(26, 56, 82));

            var leftFrontTire = new Rect(-11.8, -16.5, 4.4, 9.8);
            var rightFrontTire = new Rect(7.4, -16.5, 4.4, 9.8);
            var leftRearTire = new Rect(-14.6, -2.5, 6.4, 16.5);
            var rightRearTire = new Rect(8.2, -2.5, 6.4, 16.5);
            var hitchRect = new Rect(-2.2, 11.2, 4.4, 5.4);
            var bodyGeometry = BuildTractorBody();

            // White contrast halo keeps the tractor clear over cyan, green, yellow, orange, and gray cells.
            dc.DrawRoundedRectangle(Brushes.White, whiteHalo, leftFrontTire, 1.8, 1.8);
            dc.DrawRoundedRectangle(Brushes.White, whiteHalo, rightFrontTire, 1.8, 1.8);
            dc.DrawRoundedRectangle(Brushes.White, whiteHalo, leftRearTire, 2.4, 2.4);
            dc.DrawRoundedRectangle(Brushes.White, whiteHalo, rightRearTire, 2.4, 2.4);
            dc.DrawRoundedRectangle(Brushes.White, whiteHalo, hitchRect, 1.2, 1.2);
            dc.DrawGeometry(Brushes.White, whiteHalo, bodyGeometry);

            // Front axle & rear hitch bracket
            dc.DrawRoundedRectangle(axleBrush, null, new Rect(-8.8, -13.0, 17.6, 2.8), 1.0, 1.0);
            dc.DrawRoundedRectangle(hitchBrush, null, hitchRect, 1.2, 1.2);

            // Four tires + treads
            dc.DrawRoundedRectangle(tireFill, tireStroke, leftFrontTire, 1.8, 1.8);
            dc.DrawRoundedRectangle(tireFill, tireStroke, rightFrontTire, 1.8, 1.8);
            dc.DrawRoundedRectangle(tireFill, tireStroke, leftRearTire, 2.4, 2.4);
            dc.DrawRoundedRectangle(tireFill, tireStroke, rightRearTire, 2.4, 2.4);

            foreach (double y in new[] { -14.2, -11.6, -9.0 })
            {
                dc.DrawLine(treadPen, new Point(-11.0, y), new Point(-8.2, y));
                dc.DrawLine(treadPen, new Point(8.2, y), new Point(11.0, y));
            }
            foreach (double y in new[] { 0.3, 3.8, 7.3, 10.8 })
            {
                dc.DrawLine(treadPen, new Point(-13.6, y), new Point(-9.2, y));
                dc.DrawLine(treadPen, new Point(9.2, y), new Point(13.6, y));
            }

            // Main blue chassis & hood
            dc.DrawGeometry(bodyFill, bodyStroke, bodyGeometry);
            dc.DrawGeometry(hoodHighlight, null, BuildHoodHighlight());
            dc.DrawRoundedRectangle(grilleBrush, null, new Rect(-3.4, -20.1, 6.8, 1.5), 0.7, 0.7);
            dc.DrawRoundedRectangle(headlightBrush, null, new Rect(-5.0, -18.7, 2.3, 1.6), 0.6, 0.6);
            dc.DrawRoundedRectangle(headlightBrush, null, new Rect(2.7, -18.7, 2.3, 1.6), 0.6, 0.6);

            // Cab glass, windshields, and roof
            dc.DrawRoundedRectangle(cabGlass, cabStroke, new Rect(-7.1, -5.6, 14.2, 14.8), 2.8, 2.8);
            dc.DrawRoundedRectangle(windshield, null, new Rect(-5.9, -4.8, 11.8, 2.6), 1.0, 1.0);
            dc.DrawRoundedRectangle(windshield, null, new Rect(-5.5, 6.0, 11.0, 2.2), 1.0, 1.0);
            dc.DrawRoundedRectangle(roofFill, roofStroke, new Rect(-5.0, -2.5, 10.0, 8.2), 2.0, 2.0);

            // Exact GNSS antenna pin at (0, 0) on cab roof
            dc.DrawEllipse(Brushes.White, antennaRingStroke, new Point(0, 0), 3.1, 3.1);
            dc.DrawEllipse(bodyFill, null, new Point(0, 0), 1.5, 1.5);
        }
        group.Freeze();
        return group;
    }

    private static StreamGeometry BuildTractorBody()
    {
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(new Point(0, -21.0), true, true);
            ctx.BezierTo(new Point(-4.5, -21.0), new Point(-6.2, -18.8), new Point(-6.4, -15.5), true, false);
            ctx.LineTo(new Point(-7.0, -5.5), true, false);
            ctx.LineTo(new Point(-8.8, -2.0), true, false);
            ctx.LineTo(new Point(-8.8, 10.0), true, false);
            ctx.LineTo(new Point(-5.8, 12.2), true, false);
            ctx.LineTo(new Point(5.8, 12.2), true, false);
            ctx.LineTo(new Point(8.8, 10.0), true, false);
            ctx.LineTo(new Point(8.8, -2.0), true, false);
            ctx.LineTo(new Point(7.0, -5.5), true, false);
            ctx.LineTo(new Point(6.4, -15.5), true, false);
            ctx.BezierTo(new Point(6.2, -18.8), new Point(4.5, -21.0), new Point(0, -21.0), true, false);
        }
        geometry.Freeze();
        return geometry;
    }

    private static StreamGeometry BuildHoodHighlight()
    {
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(new Point(0, -19.2), true, true);
            ctx.LineTo(new Point(-3.6, -16.8), true, false);
            ctx.LineTo(new Point(-4.4, -7.2), true, false);
            ctx.LineTo(new Point(0, -5.8), true, false);
            ctx.LineTo(new Point(4.4, -7.2), true, false);
            ctx.LineTo(new Point(3.6, -16.8), true, false);
        }
        geometry.Freeze();
        return geometry;
    }

    private static DrawingGroup BuildPlanter(Color hopperColor)
    {
        var group = new DrawingGroup();
        using (var dc = group.Open())
        {
            var whiteHalo = FrozenPen(Color.FromArgb(245, 255, 255, 255), 3.4);
            var frameDark = FrozenBrush(Color.FromRgb(35, 51, 64));
            var frameStroke = FrozenPen(Color.FromRgb(18, 28, 36), 0.8);
            var beamHighlight = FrozenBrush(Color.FromRgb(106, 128, 144));
            var wheelFill = FrozenBrush(Color.FromRgb(30, 43, 54));
            var treadPen = FrozenPen(Color.FromRgb(102, 122, 138), 1.0);
            var tongueHalo = FrozenPen(Color.FromArgb(245, 255, 255, 255), 4.6);
            var tonguePen = FrozenPen(Color.FromRgb(35, 51, 64), 2.2);
            var closingHalo = FrozenPen(Color.FromArgb(245, 255, 255, 255), 5.0);
            var closingPen = FrozenPen(Color.FromRgb(30, 43, 54), 2.8);
            var hopperFill = FrozenBrush(hopperColor);
            var hopperSheen = FrozenBrush(Color.FromArgb(110, 255, 255, 255));
            var centerStroke = FrozenPen(Color.FromRgb(22, 34, 42), 1.0);

            var beam = new Rect(-16.5, -5.8, 33.0, 4.4);
            var leftWheel = new Rect(-17.8, -8.4, 3.8, 9.4);
            var rightWheel = new Rect(14.0, -8.4, 3.8, 9.4);
            var leftBrace = new Rect(-11.4, -2.8, 2.8, 5.4);
            var rightBrace = new Rect(8.6, -2.8, 2.8, 5.4);
            var unitFrame = new Rect(-6.8, -5.2, 13.6, 13.4);

            var tongueLeftStart = new Point(-5.4, -4.4);
            var tongueRightStart = new Point(5.4, -4.4);
            var tongueTip = new Point(0, -10.2);

            var leftClosingTop = new Point(-4.4, 7.6);
            var leftClosingBottom = new Point(-2.3, 12.8);
            var rightClosingTop = new Point(4.4, 7.6);
            var rightClosingBottom = new Point(2.3, 12.8);

            // White contrast halo for the full planter assembly
            dc.DrawLine(tongueHalo, tongueLeftStart, tongueTip);
            dc.DrawLine(tongueHalo, tongueRightStart, tongueTip);
            dc.DrawLine(closingHalo, leftClosingTop, leftClosingBottom);
            dc.DrawLine(closingHalo, rightClosingTop, rightClosingBottom);
            dc.DrawRoundedRectangle(Brushes.White, whiteHalo, beam, 1.4, 1.4);
            dc.DrawRoundedRectangle(Brushes.White, whiteHalo, leftWheel, 1.4, 1.4);
            dc.DrawRoundedRectangle(Brushes.White, whiteHalo, rightWheel, 1.4, 1.4);
            dc.DrawRoundedRectangle(Brushes.White, whiteHalo, leftBrace, 0.9, 0.9);
            dc.DrawRoundedRectangle(Brushes.White, whiteHalo, rightBrace, 0.9, 0.9);
            dc.DrawRoundedRectangle(Brushes.White, whiteHalo, unitFrame, 2.6, 2.6);

            // A-frame hitch tongue & V-shaped closing/press wheels
            dc.DrawLine(tonguePen, tongueLeftStart, tongueTip);
            dc.DrawLine(tonguePen, tongueRightStart, tongueTip);
            dc.DrawLine(closingPen, leftClosingTop, leftClosingBottom);
            dc.DrawLine(closingPen, rightClosingTop, rightClosingBottom);

            // Toolbar beam, side gauge wheels, and frame braces
            dc.DrawRoundedRectangle(frameDark, frameStroke, leftBrace, 0.9, 0.9);
            dc.DrawRoundedRectangle(frameDark, frameStroke, rightBrace, 0.9, 0.9);
            dc.DrawRoundedRectangle(frameDark, frameStroke, beam, 1.4, 1.4);
            dc.DrawRoundedRectangle(beamHighlight, null, new Rect(-14.8, -4.9, 29.6, 1.2), 0.5, 0.5);
            dc.DrawRoundedRectangle(wheelFill, frameStroke, leftWheel, 1.4, 1.4);
            dc.DrawRoundedRectangle(wheelFill, frameStroke, rightWheel, 1.4, 1.4);
            foreach (double y in new[] { -6.0, -3.7, -1.4 })
            {
                dc.DrawLine(treadPen, new Point(-17.0, y), new Point(-14.8, y));
                dc.DrawLine(treadPen, new Point(14.8, y), new Point(17.0, y));
            }

            // Precision seeding row unit & status-coded seed hopper
            dc.DrawRoundedRectangle(frameDark, frameStroke, unitFrame, 2.6, 2.6);
            dc.DrawRoundedRectangle(hopperFill, null, new Rect(-5.4, -3.8, 10.8, 10.6), 2.0, 2.0);
            dc.DrawRoundedRectangle(hopperSheen, null, new Rect(-3.6, -2.6, 7.2, 2.0), 0.8, 0.8);

            // Exact furrow-opener / seeding-point center indicator at (0, 0)
            dc.DrawEllipse(Brushes.White, centerStroke, new Point(0, 0), 2.3, 2.3);
            dc.DrawEllipse(frameDark, null, new Point(0, 0), 1.0, 1.0);
        }
        group.Freeze();
        return group;
    }

    private static SolidColorBrush FrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Pen FrozenPen(Color color, double thickness, DashStyle? dash = null)
    {
        var pen = new Pen(FrozenBrush(color), thickness)
        {
            LineJoin = PenLineJoin.Round,
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };
        if (dash != null) pen.DashStyle = dash;
        pen.Freeze();
        return pen;
    }
}
