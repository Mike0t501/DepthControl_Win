using DepthControl.Core;
using DepthControl.Prescription;

namespace DepthControl.Tests;

public sealed class RowPositionCalculatorTests
{
    [Theory]
    [InlineData(0, -0.3, -2.4, -0.3, 0.6)]
    [InlineData(90, -2.4, 0.3, 0.6, 0.3)]
    public void OutletAndLookaheadUseTheAntennaAsOrigin(double heading, double x, double y, double ex, double ey)
    {
        var options = new PrescriptionOptions(new(-2.4, -0.3), LagSeconds: 1.5);
        var row = RowPositionCalculator.Calculate(default, heading, 7.2, options);
        Assert.Equal(x, row.Current.East, 8);
        Assert.Equal(y, row.Current.North, 8);
        Assert.Equal(ex, row.Ahead.East, 8);
        Assert.Equal(ey, row.Ahead.North, 8);
        var zero = RowPositionCalculator.Calculate(default, heading, 7.2, options with { LagSeconds = 0 });
        Assert.Equal(row.Current, zero.Current);
        Assert.Equal(zero.Current, zero.Ahead);
    }

    [Fact]
    public async Task RecordedTrackReproducesTheTwoZonesWithoutAnyServo()
    {
        using var map = ShapefileLoader.Load(Path.Combine(AppContext.BaseDirectory, "samples", "prescription", "DepthDemo.shp"), "播深", false);
        var source = new SimulatedGnssSource(map.Unproject(new(-2.25, 0)), map.Unproject(new(2.25, 0)), 36, 50, false);
        var options = new PrescriptionOptions(new(-1.5, 0), LagSeconds: 0.2);
        var path = Path.GetTempFileName();
        try
        {
            var sentences = new List<string>();
            var depths = new List<double?>();
            await foreach (var fix in source.ReadAsync(default))
            {
                sentences.Add(fix.Raw!);
                depths.Add(Query(fix));
            }
            await File.WriteAllLinesAsync(path, sentences);
            var replayed = new List<double?>();
            await foreach (var fix in new ReplayGnssSource(path).ReadAsync(default))
                replayed.Add(Query(fix));
            Assert.Equal(depths, replayed);
            Assert.Equal(new double?[] { 30, 50 }, depths.Distinct());
        }
        finally { File.Delete(path); }

        double? Query(GnssFix fix)
        {
            var antenna = map.Project(fix.Position);
            var points = RowPositionCalculator.Calculate(antenna, fix.CourseDeg!.Value, fix.SpeedKmh, options);
            Assert.Equal(0.5, points.Ahead.East - antenna.East, 5);
            return map.Query(points.Ahead).DepthMm;
        }
    }
}
