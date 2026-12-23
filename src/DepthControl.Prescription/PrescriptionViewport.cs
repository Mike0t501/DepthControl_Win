using DepthControl.Core;

namespace DepthControl.Prescription;

public readonly record struct ScreenPoint(double X, double Y);

public readonly record struct ViewportBounds(double MinEast, double MinNorth, double MaxEast, double MaxNorth)
{
    public double Width => MaxEast - MinEast;
    public double Height => MaxNorth - MinNorth;
    public double CenterEast => (MinEast + MaxEast) * 0.5;
    public double CenterNorth => (MinNorth + MaxNorth) * 0.5;
    public bool IsValid => double.IsFinite(MinEast) && double.IsFinite(MinNorth) &&
        double.IsFinite(MaxEast) && double.IsFinite(MaxNorth) && Width > 0 && Height > 0;
}

public readonly record struct ViewportMatrix(double M11, double M12, double M21, double M22, double OffsetX, double OffsetY,
    double Scale, double RotationDeg)
{
    public ScreenPoint WorldToScreen(MapPoint point) =>
        new(point.East * M11 + point.North * M21 + OffsetX, point.East * M12 + point.North * M22 + OffsetY);

    public bool TryScreenToWorld(ScreenPoint screen, out MapPoint world)
    {
        double det = M11 * M22 - M12 * M21;
        if (!double.IsFinite(det) || Math.Abs(det) < 1e-18)
        {
            world = default;
            return false;
        }
        double dx = screen.X - OffsetX;
        double dy = screen.Y - OffsetY;
        world = new((dx * M22 - dy * M21) / det, (-dx * M12 + dy * M11) / det);
        return double.IsFinite(world.East) && double.IsFinite(world.North);
    }

    public ViewportBounds VisibleWorldBounds(double width, double height)
    {
        Span<ScreenPoint> corners = [new(0, 0), new(width, 0), new(width, height), new(0, height)];
        double minE = double.PositiveInfinity, minN = double.PositiveInfinity;
        double maxE = double.NegativeInfinity, maxN = double.NegativeInfinity;
        foreach (var corner in corners)
        {
            if (!TryScreenToWorld(corner, out var world)) return default;
            minE = Math.Min(minE, world.East);
            minN = Math.Min(minN, world.North);
            maxE = Math.Max(maxE, world.East);
            maxN = Math.Max(maxN, world.North);
        }
        return new(minE, minN, maxE, maxN);
    }
}

public readonly record struct VehicleScreenLayout(
    ScreenPoint TractorCenter,
    ScreenPoint PlanterCenter,
    ScreenPoint TractorHitch,
    ScreenPoint PlanterHitch,
    ScreenPoint? ExactSeedingPoint,
    ScreenPoint? ExactAheadPoint,
    double ScreenHeadingDeg,
    bool PlanterOffsetApplied,
    bool ShowLookaheadLine,
    bool HasLivePlanter);

/// <summary>
/// Pure camera and icon-layout controller for the prescription map view.
/// Supports North-up and Heading-up auto-follow, scale-preserving zoom while following,
/// drag-threshold disengagement, and coupled tractor/planter icon geometry.
/// </summary>
public sealed class PrescriptionViewport
{
    public const double PaddingPx = 22.0;
    public const double DefaultFollowSpanMetres = 55.0;
    public const double DragDisengageThresholdPx = 4.0;
    public const double MaxScalePxPerMetre = 120.0;
    public const double MinIconSeparationPx = 33.0;

    private ViewportBounds bounds;
    private double panX, panY;
    private bool hasAppliedFollowZoom;
    private bool userAdjustedZoom;
    private bool needsFollowZoom;

    public bool AutoFollow { get; private set; } = true;
    public bool HeadingUp { get; private set; }
    public bool SuspendedForPicking { get; private set; }
    public double Zoom { get; private set; } = 1.0;
    public MapPoint? Focus { get; private set; }
    public double HeadingDeg { get; private set; }
    public bool HasHeading { get; private set; }
    public bool HasBounds => bounds.IsValid;
    public bool HasFocus => Focus.HasValue;
    public bool EffectiveFollowing => AutoFollow && HasFocus && !SuspendedForPicking;
    public double ActiveRotationDeg => EffectiveFollowing && HeadingUp && HasHeading ? HeadingDeg : 0.0;
    public double PanX => panX;
    public double PanY => panY;

    public static double NormalizeAngle(double degrees)
    {
        if (!double.IsFinite(degrees)) return 0.0;
        double normalized = degrees % 360.0;
        return normalized < 0 ? normalized + 360.0 : normalized;
    }

    public void SetBounds(ViewportBounds layerBounds)
    {
        bounds = layerBounds;
        ResetCamera();
    }

    public void ClearBounds()
    {
        bounds = default;
        ResetCamera();
        ClearTracking();
    }

    public void ResetCamera()
    {
        Zoom = 1.0;
        panX = panY = 0.0;
        hasAppliedFollowZoom = false;
        userAdjustedZoom = false;
        needsFollowZoom = AutoFollow;
    }

    public void ClearTracking()
    {
        Focus = null;
        HeadingDeg = 0.0;
        HasHeading = false;
        hasAppliedFollowZoom = false;
        needsFollowZoom = AutoFollow;
        if (AutoFollow)
        {
            panX = panY = 0.0;
            if (!userAdjustedZoom) Zoom = 1.0;
        }
    }

    public bool Fit()
    {
        bool changed = AutoFollow;
        AutoFollow = false;
        Zoom = 1.0;
        panX = panY = 0.0;
        hasAppliedFollowZoom = false;
        userAdjustedZoom = false;
        needsFollowZoom = false;
        return changed;
    }

    public bool SetAutoFollow(bool enabled)
    {
        if (AutoFollow == enabled) return false;
        AutoFollow = enabled;
        if (enabled)
        {
            SuspendedForPicking = false;
            needsFollowZoom = true;
        }
        return true;
    }

    public bool SetHeadingUp(bool enabled)
    {
        bool changed = HeadingUp != enabled;
        HeadingUp = enabled;
        if (enabled && !AutoFollow)
        {
            AutoFollow = true;
            SuspendedForPicking = false;
            needsFollowZoom = true;
            changed = true;
        }
        return changed;
    }

    public void SetPicking(bool picking)
    {
        SuspendedForPicking = picking;
    }

    public void UpdateTarget(MapPoint? antenna, MapPoint? planter, double? courseDeg, double? speedKmh = null)
    {
        if (courseDeg is double c && double.IsFinite(c) && c is >= 0 and <= 360)
        {
            if (planter.HasValue || !HasHeading || (speedKmh is double s && double.IsFinite(s) && s >= 0.5))
            {
                HeadingDeg = NormalizeAngle(c);
                HasHeading = true;
            }
        }
        if (antenna is MapPoint a && double.IsFinite(a.East) && double.IsFinite(a.North))
        {
            if (planter is MapPoint p && double.IsFinite(p.East) && double.IsFinite(p.North))
                Focus = new((a.East + p.East) * 0.5, (a.North + p.North) * 0.5);
            else
                Focus = a;
        }
    }

    public double FitScale(double width, double height)
    {
        if (!bounds.IsValid || width <= 2 * PaddingPx || height <= 2 * PaddingPx) return 0.0;
        return Math.Min((width - 2 * PaddingPx) / bounds.Width, (height - 2 * PaddingPx) / bounds.Height);
    }

    public double MaxZoom(double fitScale) =>
        fitScale > 0 ? Math.Max(100.0, MaxScalePxPerMetre / fitScale) : 100.0;

    public double DefaultFollowZoom(double width, double height, double fitScale)
    {
        if (fitScale <= 0 || width <= 0 || height <= 0) return 1.0;
        double targetScale = Math.Min(width, height) / DefaultFollowSpanMetres;
        return Math.Clamp(targetScale / fitScale, 1.0, MaxZoom(fitScale));
    }

    public bool ZoomBy(double factor, double width, double height, ScreenPoint? pivot = null)
    {
        if (!double.IsFinite(factor) || factor <= 0) return false;
        double fit = FitScale(width, height);
        if (fit <= 0) return false;
        double max = MaxZoom(fit);
        double next = Math.Clamp(Zoom * factor, 1.0, max);
        if (Math.Abs(next - Zoom) < 1e-9) return false;

        if (EffectiveFollowing)
        {
            Zoom = next;
            userAdjustedZoom = true;
            hasAppliedFollowZoom = true;
            needsFollowZoom = false;
            return true;
        }

        var anchor = pivot ?? new ScreenPoint(width * 0.5, height * 0.5);
        double ox = anchor.X - width * 0.5;
        double oy = anchor.Y - height * 0.5;
        if (next <= 1.0 + 1e-9)
        {
            panX = panY = 0.0;
        }
        else
        {
            double ratio = next / Zoom;
            panX = ox - (ox - panX) * ratio;
            panY = oy - (oy - panY) * ratio;
        }
        Zoom = next;
        userAdjustedZoom = next > 1.0 + 1e-9;
        return true;
    }

    public bool PanBy(double deltaX, double deltaY, double totalDragDistancePx)
    {
        if (!double.IsFinite(deltaX) || !double.IsFinite(deltaY)) return false;
        bool disengaged = false;
        if (EffectiveFollowing)
        {
            if (totalDragDistancePx < DragDisengageThresholdPx) return false;
            AutoFollow = false;
            needsFollowZoom = false;
            disengaged = true;
        }
        else if (AutoFollow && !SuspendedForPicking && totalDragDistancePx >= DragDisengageThresholdPx)
        {
            AutoFollow = false;
            needsFollowZoom = false;
            disengaged = true;
        }
        panX += deltaX;
        panY += deltaY;
        return disengaged;
    }

    public ViewportMatrix ComputeTransform(double width, double height)
    {
        double fit = FitScale(width, height);
        if (fit <= 0) return new(1, 0, 0, 1, 0, 0, 1, 0);
        double max = MaxZoom(fit);

        if (EffectiveFollowing && Focus is MapPoint target)
        {
            if (!hasAppliedFollowZoom || needsFollowZoom)
            {
                double desired = DefaultFollowZoom(width, height, fit);
                if (!userAdjustedZoom || Zoom <= 1.001) Zoom = Math.Max(Zoom, desired);
                hasAppliedFollowZoom = true;
                needsFollowZoom = false;
            }
            Zoom = Math.Clamp(Zoom, 1.0, max);
            double scale = Zoom * fit;
            double rotationDeg = HeadingUp && HasHeading ? HeadingDeg : 0.0;

            // Keep north-up pan synchronized on the target so manual drag starts with zero jump.
            panX = (bounds.CenterEast - target.East) * scale;
            panY = (target.North - bounds.CenterNorth) * scale;

            double rad = -rotationDeg * Math.PI / 180.0;
            var (sin, cos) = Math.SinCos(rad);
            double m11 = scale * cos;
            double m12 = scale * sin;
            double m21 = scale * sin;
            double m22 = -scale * cos;
            double offsetX = width * 0.5 - (target.East * m11 + target.North * m21);
            double offsetY = height * 0.5 - (target.East * m12 + target.North * m22);
            return new(m11, m12, m21, m22, offsetX, offsetY, scale, rotationDeg);
        }

        Zoom = Math.Clamp(Zoom, 1.0, max);
        double manualScale = Zoom * fit;
        return new(
            manualScale, 0,
            0, -manualScale,
            width * 0.5 + panX - bounds.CenterEast * manualScale,
            height * 0.5 + panY + bounds.CenterNorth * manualScale,
            manualScale,
            0.0);
    }

    public static VehicleScreenLayout ComputeVehicleLayout(
        ScreenPoint antenna,
        ScreenPoint? planter,
        ScreenPoint? ahead,
        double headingDeg,
        double mapRotationDeg,
        double iconScale = 1.0)
    {
        double scale = Math.Clamp(iconScale, 0.5, 2.0);
        double screenHeading = NormalizeAngle(headingDeg - mapRotationDeg);
        double rad = screenHeading * Math.PI / 180.0;
        double fwdX = Math.Sin(rad);
        double fwdY = -Math.Cos(rad);
        double minSep = MinIconSeparationPx * scale;

        ScreenPoint planterCenter;
        bool offsetApplied;
        bool hasLivePlanter = planter.HasValue;
        if (planter is ScreenPoint actualPlanter)
        {
            double dx = actualPlanter.X - antenna.X;
            double dy = actualPlanter.Y - antenna.Y;
            double dist = double.Hypot(dx, dy);
            if (dist >= minSep)
            {
                planterCenter = actualPlanter;
                offsetApplied = false;
            }
            else
            {
                double ux = dist > 0.5 ? dx / dist : -fwdX;
                double uy = dist > 0.5 ? dy / dist : -fwdY;
                planterCenter = new(antenna.X + ux * minSep, antenna.Y + uy * minSep);
                offsetApplied = true;
            }
        }
        else
        {
            planterCenter = new(antenna.X - fwdX * minSep, antenna.Y - fwdY * minSep);
            offsetApplied = true;
        }

        bool frontMounted = (planterCenter.X - antenna.X) * fwdX + (planterCenter.Y - antenna.Y) * fwdY > 0;
        double tractorHitchOffset = frontMounted ? 20.0 * scale : -16.0 * scale;
        double planterHitchOffset = frontMounted ? -10.0 * scale : 10.0 * scale;
        var tractorHitch = new ScreenPoint(antenna.X + fwdX * tractorHitchOffset, antenna.Y + fwdY * tractorHitchOffset);
        var planterHitch = new ScreenPoint(planterCenter.X + fwdX * planterHitchOffset, planterCenter.Y + fwdY * planterHitchOffset);

        bool showLookahead = planter is ScreenPoint ps && ahead is ScreenPoint ah &&
            double.Hypot(ah.X - ps.X, ah.Y - ps.Y) >= 3.0;

        return new(
            antenna,
            planterCenter,
            tractorHitch,
            planterHitch,
            planter,
            ahead,
            screenHeading,
            offsetApplied,
            showLookahead,
            hasLivePlanter);
    }
}
