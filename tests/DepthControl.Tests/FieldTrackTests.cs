using DepthControl.Core;
using DepthControl.Prescription;

namespace DepthControl.Tests;

public sealed class FieldTrackTests
{
    [Fact]
    public void DemoKeepsItsWestToEastRoute()
    {
        using var map = ShapefileLoader.Demo();
        var route = FieldTrack.Suggest(map.Polygons);
        Assert.Equal(-12.6, route.Start.East, 6);
        Assert.Equal(12.6, route.End.East, 6);
        Assert.Equal(0, route.Start.North, 6);
        Assert.Equal(0, route.End.North, 6);
    }

    [Fact]
    public void NarrowNorthboundGridAvoidsTheSharedCentreLine()
    {
        MapPolygon Strip(double left, double right) => new("cell", 40,
            [[new(left, 0), new(left, 100), new(right, 100), new(right, 0), new(left, 0)]]);
        var route = FieldTrack.Suggest([Strip(2, 4), Strip(0, 2)]);
        Assert.Equal(new MapPoint(1, 8), route.Start);
        Assert.Equal(new MapPoint(1, 92), route.End);
    }

    [Fact]
    public void SlantedFieldCrossesAllDepthBandsIncludingTheTwoNoPrescriptionEnds()
    {
        var path = ArcGisPrescriptionMapTests.FieldPath();
        using var field = File.Exists(path) ? ShapefileLoader.Load(path, "Depth", true) : null;
        // Keep testing a rotated grid even when the private field is absent.
        var route = FieldTrack.Suggest(field?.Polygons ?? SyntheticGrid());
        double dx = route.End.East - route.Start.East, dy = route.End.North - route.Start.North;
        Assert.InRange(Math.Atan2(dx, dy) * 180 / Math.PI, 11, 12);
        Assert.InRange(double.Hypot(dx, dy), 355, 357);
        if (field == null) return;

        var depths = new List<double?>();
        for (int row = 0; row < 90; row++)
        {
            var cell = field.Query(new MapPoint(route.Start.East + dx * row / 89, route.Start.North + dy * row / 89));
            Assert.True(cell.Status is ZoneStatus.Matched or ZoneStatus.NoPrescription);
            if (depths.Count == 0 || depths[^1] != cell.DepthMm) depths.Add(cell.DepthMm);
        }
        Assert.Equal(new double?[] { null, 25, 50, 75, 100, 50, null }, depths);
    }

    private static MapPolygon[] SyntheticGrid()
    {
        var (s, c) = Math.SinCos(11.68 * Math.PI / 180);
        MapPoint P(double x, double y) => new(c * x + s * y, c * y - s * x);
        return Enumerable.Range(0, 90).Select(i =>
        {
            int y = i * 4;
            return new MapPolygon("cell", 40, [[P(-1, y), P(-1, y + 4), P(1, y + 4), P(1, y), P(-1, y)]]);
        }).ToArray();
    }
}
