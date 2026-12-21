using DepthControl.Core;

namespace DepthControl.Tests;

// Compact synthetic coordinates let the tests focus on reach, heading and zone selection.
internal sealed class IdentityPrescriptionMap(Func<MapPoint, ZoneResult> query) : IPrescriptionMap
{
    public MapPoint Project(GeoPoint point) => new(point.Longitude, point.Latitude);
    public GeoPoint Unproject(MapPoint point) => new(point.East, point.North);
    public ZoneResult Query(MapPoint point) => query(point);
}

public sealed class PrescriptionPolicyTests
{
    private static GnssFix Fix => new(new(10, 20), 7.2, 0, true);
    private static ServoCalibration Motor => new()
    {
        FitA = -0.01, FitB = 80, FitValid = true, LimitsSet = true, LimitMin = 6000, LimitMax = 0
    };

    [Theory]
    [InlineData(0, 11, 18, 11, 24)]
    [InlineData(90, 8, 19, 14, 19)]
    [InlineData(180, 9, 22, 9, 16)]
    [InlineData(270, 12, 21, 6, 21)]
    [InlineData(360, 11, 18, 11, 24)]
    public void UsesThePredictedOutletWithClockwiseCourseAndManualLag(
        int course, double east, double north, double aheadEast, double aheadNorth)
    {
        MapPoint? queried = null;
        var map = new IdentityPrescriptionMap(p =>
        {
            queried = p;
            return new(ZoneStatus.Matched, "A", 50);
        });
        var options = new PrescriptionOptions(new(-2, 1), LagSeconds: 3, StableFixes: 1);
        var decision = new PrescriptionPolicy(map, options, Motor).Evaluate(Fix with { CourseDeg = course });
        Assert.True(decision.Ready);
        Assert.Equal(3000, decision.Pulse);
        var positions = decision.Points!.Value;
        Assert.Equal(east, positions.Current.East, 8);
        Assert.Equal(north, positions.Current.North, 8);
        Assert.Equal(aheadEast, positions.Ahead.East, 8);
        Assert.Equal(aheadNorth, positions.Ahead.North, 8);
        Assert.Equal(positions.Ahead, queried);
    }

    [Fact]
    public void NoInitialTargetOutsideAndRecoveryRequiresBothSpeedAndCourse()
    {
        var map = new IdentityPrescriptionMap(p => p.East < 0
            ? new(ZoneStatus.Outside) : new(ZoneStatus.Matched, "field", 30));
        var policy = new PrescriptionPolicy(map, new(new()), Motor);
        Assert.Equal(DecisionState.Outside, policy.Evaluate(Fix with { Position = new(-1, 0) }).State);
        Assert.Equal(DecisionState.MissingFix, policy.Evaluate(Fix with { Valid = false }).State);
        Assert.Equal(DecisionState.LowSpeed, policy.Evaluate(Fix with { SpeedKmh = 0 }).State);
        Assert.Equal(DecisionState.LowSpeed, policy.Evaluate(Fix with { SpeedKmh = 0.49 }).State);
        Assert.Equal(DecisionState.NoCourse, policy.Evaluate(Fix with { SpeedKmh = 0.50, CourseDeg = null }).State);
        Assert.Equal(DecisionState.Confirming, policy.Evaluate(Fix with { SpeedKmh = 0.50 }).State);
        Assert.True(policy.Evaluate(Fix with { SpeedKmh = 0.51 }).Ready);
    }

    [Fact]
    public void HoldsResetConsecutiveFixesAndResumeAtTheSpeedThreshold()
    {
        var queries = 0;
        var map = new IdentityPrescriptionMap(_ =>
        {
            queries++;
            return new(ZoneStatus.Matched, "A", 40);
        });
        var policy = new PrescriptionPolicy(map, new(new(), MinSpeedKmh: 2, StableFixes: 2), Motor);
        var moving = Fix with { SpeedKmh = 2 };
        (GnssFix fix, DecisionState state)[] holds =
        [
            (moving with { Valid = false }, DecisionState.MissingFix),
            (moving with { Position = new(0, double.NaN) }, DecisionState.MissingFix),
            (moving with { Position = new(181, 30) }, DecisionState.MissingFix),
            (moving with { SpeedKmh = double.NaN }, DecisionState.MissingFix),
            (moving with { SpeedKmh = 0 }, DecisionState.LowSpeed),
            (moving with { SpeedKmh = 1.99 }, DecisionState.LowSpeed),
            (moving with { CourseDeg = null }, DecisionState.NoCourse),
            (moving with { CourseDeg = -1 }, DecisionState.NoCourse),
            (moving with { CourseDeg = 361 }, DecisionState.NoCourse)
        ];
        foreach (var (fix, reason) in holds)
        {
            var before = queries;
            var hold = policy.Evaluate(fix);
            Assert.Equal(reason, hold.State);
            Assert.Null(hold.Pulse);
            Assert.Equal(before, queries);
            Assert.Equal(DecisionState.Confirming, policy.Evaluate(moving).State);
            Assert.True(policy.Evaluate(moving).Ready);
        }
    }

    [Theory]
    [InlineData(ZoneStatus.Outside, 40d, DecisionState.Outside)]
    [InlineData(ZoneStatus.NoPrescription, null, DecisionState.NoPrescription)]
    [InlineData(ZoneStatus.Conflict, 40d, DecisionState.Conflict)]
    [InlineData(ZoneStatus.Invalid, 40d, DecisionState.Invalid)]
    [InlineData(ZoneStatus.Error, 40d, DecisionState.Invalid)]
    [InlineData(ZoneStatus.Matched, null, DecisionState.Invalid)]
    [InlineData(ZoneStatus.Matched, double.NaN, DecisionState.Invalid)]
    [InlineData(ZoneStatus.Matched, 0d, DecisionState.Invalid)]
    [InlineData(ZoneStatus.Matched, 19.999, DecisionState.OutOfRange)]
    [InlineData(ZoneStatus.Matched, 80.001, DecisionState.OutOfRange)]
    public void InvalidZonesDoNotClampOrKeepThePreviousConfirmation(
        ZoneStatus status, double? depth, DecisionState expected)
    {
        var result = new ZoneResult(ZoneStatus.Matched, "A", 20);
        var policy = new PrescriptionPolicy(new IdentityPrescriptionMap(_ => result), new(new()), Motor);
        Assert.False(policy.Evaluate(Fix).Ready);
        Assert.Equal(6000, policy.Evaluate(Fix).Pulse);
        result = new(status, "B", depth);
        var hold = policy.Evaluate(Fix);
        Assert.Equal(expected, hold.State);
        Assert.Null(hold.Pulse);
        result = new(ZoneStatus.Matched, "A", 20);
        Assert.Equal(DecisionState.Confirming, policy.Evaluate(Fix).State);
        Assert.True(policy.Evaluate(Fix).Ready);
        result = new(ZoneStatus.Matched, "C", 80);
        Assert.Equal(DecisionState.Confirming, policy.Evaluate(Fix).State);
        Assert.Equal(0, policy.Evaluate(Fix).Pulse);
    }

    [Fact]
    public void LookupFailuresHoldAndAlternatingZonesCannotBuildConfirmation()
    {
        var map = new IdentityPrescriptionMap(p => p.East switch
        {
            < 0 => throw new IOException("模拟查图失败"),
            < 10 => new(ZoneStatus.Matched, "A", 30),
            _ => new(ZoneStatus.Matched, "B", 40)
        });
        var policy = new PrescriptionPolicy(map, new(new()), Motor);
        foreach (var x in new[] { 9, 10, 9, 10, 9, 10 })
            Assert.False(policy.Evaluate(Fix with { Position = new(x, 20) }).Ready);
        Assert.Equal(DecisionState.Invalid, policy.Evaluate(Fix with { Position = new(-1, 20) }).State);
        Assert.False(policy.Evaluate(Fix).Ready);
        Assert.True(policy.Evaluate(Fix).Ready);
    }
}
