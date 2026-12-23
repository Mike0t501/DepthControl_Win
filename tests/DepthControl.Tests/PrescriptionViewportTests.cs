using DepthControl.Core;
using DepthControl.Prescription;

namespace DepthControl.Tests;

public sealed class PrescriptionViewportTests
{
    private static readonly ViewportBounds FieldBounds = new(-61.2, -180.35, 61.2, 180.35);
    private static readonly ViewportBounds DemoBounds = new(-15, -7, 15, 7);

    [Fact]
    public void LargeFieldAutoFollowZoomsToWorkingSpanAndCentersVehicleMidpoint()
    {
        var viewport = new PrescriptionViewport();
        viewport.SetBounds(FieldBounds);
        Assert.True(viewport.AutoFollow);
        Assert.False(viewport.EffectiveFollowing);

        // Before a fix arrives, the full field stays visible at zoom 1.
        var overview = viewport.ComputeTransform(740, 580);
        Assert.Equal(1.0, viewport.Zoom, 6);
        var centerBefore = overview.WorldToScreen(new(0, 0));
        Assert.Equal(370, centerBefore.X, 4);
        Assert.Equal(290, centerBefore.Y, 4);

        // First valid fix activates working zoom and centers midpoint(antenna, planter).
        var antenna = new MapPoint(12.0, -45.0);
        var planter = new MapPoint(10.0, -49.0);
        viewport.UpdateTarget(antenna, planter, courseDeg: 26.5, speedKmh: 7.2);
        Assert.True(viewport.EffectiveFollowing);

        var follow = viewport.ComputeTransform(740, 580);
        Assert.True(viewport.Zoom > 5.0);
        Assert.Equal(580.0 / PrescriptionViewport.DefaultFollowSpanMetres, follow.Scale, 4);
        var midpointScreen = follow.WorldToScreen(new(11.0, -47.0));
        Assert.Equal(370, midpointScreen.X, 4);
        Assert.Equal(290, midpointScreen.Y, 4);
    }

    [Fact]
    public void SmallDemoMapNeverZoomsBelowFitAllWhileFollowing()
    {
        var viewport = new PrescriptionViewport();
        viewport.SetBounds(DemoBounds);
        viewport.UpdateTarget(new(-10, 0), new(-10, 0), courseDeg: 90, speedKmh: 7.2);

        var follow = viewport.ComputeTransform(740, 580);
        Assert.Equal(1.0, viewport.Zoom, 6);
        var focused = follow.WorldToScreen(new(-10, 0));
        Assert.Equal(370, focused.X, 4);
        Assert.Equal(290, focused.Y, 4);
    }

    [Fact]
    public void ZoomWhileFollowingKeepsFollowActiveAndPreservesUserZoomAcrossFixes()
    {
        var viewport = new PrescriptionViewport();
        viewport.SetBounds(FieldBounds);
        viewport.UpdateTarget(new(5, 20), new(5, 18), 0, 7.2);
        viewport.ComputeTransform(740, 580);
        double initialZoom = viewport.Zoom;

        Assert.True(viewport.ZoomBy(1.5, 740, 580, new(100, 100)));
        Assert.True(viewport.AutoFollow);
        Assert.Equal(initialZoom * 1.5, viewport.Zoom, 4);

        viewport.UpdateTarget(new(8, 30), new(8, 28), 0, 7.2);
        var next = viewport.ComputeTransform(740, 580);
        Assert.Equal(initialZoom * 1.5, viewport.Zoom, 4);
        var mid = next.WorldToScreen(new(8, 29));
        Assert.Equal(370, mid.X, 4);
        Assert.Equal(290, mid.Y, 4);
    }

    [Fact]
    public void DragThresholdProtectsAgainstClicksAndDisengagesSeamlessly()
    {
        var viewport = new PrescriptionViewport();
        viewport.SetBounds(FieldBounds);
        var pos = new MapPoint(15, -30);
        viewport.UpdateTarget(pos, pos, 12, 7.2);
        var before = viewport.ComputeTransform(740, 580);
        var screenBefore = before.WorldToScreen(pos);

        // Micro-movement under threshold does not disengage follow.
        Assert.False(viewport.PanBy(1.5, 1.0, totalDragDistancePx: 2.0));
        Assert.True(viewport.AutoFollow);

        // Exceeding drag threshold disengages follow and pans cleanly from the exact rendered position.
        Assert.True(viewport.PanBy(20.0, -15.0, totalDragDistancePx: 10.0));
        Assert.False(viewport.AutoFollow);
        var after = viewport.ComputeTransform(740, 580);
        var screenAfter = after.WorldToScreen(pos);
        Assert.Equal(screenBefore.X + 20.0, screenAfter.X, 4);
        Assert.Equal(screenBefore.Y - 15.0, screenAfter.Y, 4);

        // Fit resets to full view and keeps AutoFollow off; re-enabling restores follow zoom.
        viewport.Fit();
        Assert.False(viewport.AutoFollow);
        Assert.Equal(1.0, viewport.Zoom, 6);
        Assert.True(viewport.SetAutoFollow(true));
        var resumed = viewport.ComputeTransform(740, 580);
        Assert.True(viewport.Zoom > 5.0);
        var centered = resumed.WorldToScreen(pos);
        Assert.Equal(370, centered.X, 4);
        Assert.Equal(290, centered.Y, 4);
    }

    [Fact]
    public void HeadingUpRotatesForwardUpwardAndRoundTripsScreenToWorld()
    {
        var viewport = new PrescriptionViewport();
        viewport.SetBounds(FieldBounds);
        viewport.SetAutoFollow(false);
        viewport.UpdateTarget(new(10, 20), new(10, 20), courseDeg: 11.5, speedKmh: 7.2);

        // Enabling Heading-Up automatically turns AutoFollow back on.
        Assert.True(viewport.SetHeadingUp(true));
        Assert.True(viewport.AutoFollow);

        var matrix = viewport.ComputeTransform(740, 580);
        Assert.Equal(11.5, matrix.RotationDeg, 6);

        // A point 10 m ahead along course 11.5 deg must appear straight above screen center.
        double rad = 11.5 * Math.PI / 180.0;
        var ahead = new MapPoint(10 + 10 * Math.Sin(rad), 20 + 10 * Math.Cos(rad));
        var aheadScreen = matrix.WorldToScreen(ahead);
        Assert.Equal(370, aheadScreen.X, 4);
        Assert.True(aheadScreen.Y < 290);
        Assert.Equal(10 * matrix.Scale, 290 - aheadScreen.Y, 4);

        // A point 10 m to the right of course 11.5 deg must appear straight right of center.
        var right = new MapPoint(10 + 10 * Math.Cos(rad), 20 - 10 * Math.Sin(rad));
        var rightScreen = matrix.WorldToScreen(right);
        Assert.Equal(290, rightScreen.Y, 4);
        Assert.Equal(10 * matrix.Scale, rightScreen.X - 370, 4);

        // Inverse transform recovers original coordinates accurately.
        Assert.True(matrix.TryScreenToWorld(aheadScreen, out var recovered));
        Assert.Equal(ahead.East, recovered.East, 6);
        Assert.Equal(ahead.North, recovered.North, 6);

        // Picking mode suspends rotation and returns to North-Up.
        viewport.SetPicking(true);
        Assert.Equal(0.0, viewport.ActiveRotationDeg, 6);
        Assert.False(viewport.EffectiveFollowing);
        viewport.SetPicking(false);
        Assert.True(viewport.EffectiveFollowing);
        Assert.Equal(11.5, viewport.ActiveRotationDeg, 6);
    }

    [Fact]
    public void MissingFixAndLowSpeedRetainLastFocusAndHeading()
    {
        var viewport = new PrescriptionViewport();
        viewport.SetBounds(FieldBounds);
        viewport.UpdateTarget(new(10, 20), new(10, 18), courseDeg: 135, speedKmh: 8.0);
        Assert.Equal(135, viewport.HeadingDeg, 6);
        Assert.Equal(new MapPoint(10, 19), viewport.Focus);

        // Low speed: antenna updates, course is noisy/low-speed, heading is preserved.
        viewport.UpdateTarget(new(10.1, 20.1), planter: null, courseDeg: 12, speedKmh: 0.2);
        Assert.Equal(135, viewport.HeadingDeg, 6);
        Assert.Equal(new MapPoint(10.1, 20.1), viewport.Focus);

        // Missing fix: antenna is null, focus stays at last valid point instead of jumping.
        viewport.UpdateTarget(antenna: null, planter: null, courseDeg: null, speedKmh: 0);
        Assert.Equal(new MapPoint(10.1, 20.1), viewport.Focus);
        Assert.Equal(135, viewport.HeadingDeg, 6);
    }

    [Fact]
    public void VehicleLayoutSeparatesOverlappingIconsAndHonorsRealOffsets()
    {
        // Case 1: Zero offset (antenna == planter), heading East (90 deg), North-Up map.
        var antenna = new ScreenPoint(300, 250);
        var zero = PrescriptionViewport.ComputeVehicleLayout(antenna, antenna, antenna, headingDeg: 90, mapRotationDeg: 0);
        Assert.Equal(antenna, zero.TractorCenter);
        Assert.True(zero.PlanterOffsetApplied);
        Assert.True(zero.HasLivePlanter);
        Assert.False(zero.ShowLookaheadLine);
        Assert.Equal(300 - PrescriptionViewport.MinIconSeparationPx, zero.PlanterCenter.X, 4);
        Assert.Equal(250, zero.PlanterCenter.Y, 4);
        Assert.True(zero.TractorHitch.X < zero.TractorCenter.X);
        Assert.True(zero.PlanterHitch.X > zero.PlanterCenter.X);

        // Case 2: Real rear offset zoomed in beyond minimum separation + lookahead.
        var rearPlanter = new ScreenPoint(300, 310); // 60 px south of antenna when heading North (0 deg)
        var ahead = new ScreenPoint(300, 280);
        var separated = PrescriptionViewport.ComputeVehicleLayout(antenna, rearPlanter, ahead, headingDeg: 0, mapRotationDeg: 0);
        Assert.Equal(antenna, separated.TractorCenter);
        Assert.Equal(rearPlanter, separated.PlanterCenter);
        Assert.False(separated.PlanterOffsetApplied);
        Assert.True(separated.ShowLookaheadLine);

        // Case 3: Front-mounted implement couples to front hitch.
        var frontImplement = new ScreenPoint(300, 235); // 15 px north (< 33 px) while heading North
        var front = PrescriptionViewport.ComputeVehicleLayout(antenna, frontImplement, frontImplement, headingDeg: 0, mapRotationDeg: 0);
        Assert.True(front.PlanterOffsetApplied);
        Assert.Equal(250 - PrescriptionViewport.MinIconSeparationPx, front.PlanterCenter.Y, 4);
        Assert.True(front.TractorHitch.Y < front.TractorCenter.Y);

        // Case 4: Heading-Up keeps screen heading at 0 deg (pointing straight up).
        var headingUp = PrescriptionViewport.ComputeVehicleLayout(antenna, antenna, antenna, headingDeg: 191.5, mapRotationDeg: 191.5);
        Assert.Equal(0.0, headingUp.ScreenHeadingDeg, 6);
        Assert.Equal(300, headingUp.PlanterCenter.X, 4);
        Assert.Equal(250 + PrescriptionViewport.MinIconSeparationPx, headingUp.PlanterCenter.Y, 4);

        // Case 5: Low speed (planter == null) still positions standby planter behind tractor.
        var lowSpeed = PrescriptionViewport.ComputeVehicleLayout(antenna, null, null, headingDeg: 180, mapRotationDeg: 0);
        Assert.False(lowSpeed.HasLivePlanter);
        Assert.Equal(300, lowSpeed.PlanterCenter.X, 4);
        Assert.Equal(250 - PrescriptionViewport.MinIconSeparationPx, lowSpeed.PlanterCenter.Y, 4);
    }
}
