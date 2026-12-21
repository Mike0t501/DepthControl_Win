using DepthControl.Core;
using NetTopologySuite.Algorithm;
using NetTopologySuite.Geometries;

namespace DepthControl.Prescription;

/// <summary>Suggested simulation only. All coordinates are local east/north metres.</summary>
public sealed record FieldTrack(MapPoint Start, MapPoint End)
{
    public static FieldTrack Suggest(IReadOnlyList<MapPolygon> polygons)
    {
        var points = polygons.SelectMany(p => p.Rings[0]).Select(p => new Coordinate(p.East, p.North));
        var hull = new ConvexHull(points, new GeometryFactory()).GetConvexHull();
        var box = new MinimumDiameter(hull, true).GetMinimumRectangle().Coordinates;
        if (box.Length < 4) throw new InvalidDataException("无法为退化图层生成模拟轨迹。");
        var a = box[0];
        var b = a.Distance(box[1]) >= a.Distance(box[3]) ? box[1] : box[3];
        double length = a.Distance(b);
        double east = (b.X - a.X) / length, north = (b.Y - a.Y) / length;
        if ((Math.Abs(east) > Math.Abs(north) ? east : north) < 0)
            (east, north) = (-east, -north);
        double Along(MapPoint p) => east * p.East + north * p.North;
        double Across(MapPoint p) => north * p.East - east * p.North;

        // Lower median of cell midlines avoids the shared edge of an even number of columns.
        var offsets = polygons.Select(p => (p.Rings[0].Min(Across) + p.Rings[0].Max(Across)) / 2).Order().ToArray();
        double offset = offsets[(offsets.Length - 1) / 2];
        MapPoint At(double t) => new(east * t + north * offset, north * t - east * offset);
        var crossings = new List<double>();
        foreach (var polygon in polygons)
        foreach (var ring in polygon.Rings)
        {
            var prev = ring[^1];
            foreach (var point in ring)
            {
                double u = Across(prev), v = Across(point);
                if ((u < offset) != (v < offset))
                    crossings.Add(Along(prev) + (Along(point) - Along(prev)) * (offset - u) / (v - u));
                prev = point;
            }
        }
        // Retain the no-prescription rows at either end. Stay inside each outermost cell.
        crossings.Sort();
        if (crossings.Count < 2) throw new InvalidDataException("无可用的模拟轨迹。");
        double inset = (crossings[^1] - crossings[0]) * 0.08;
        return new(At(crossings[0] + Math.Min(inset, (crossings[1] - crossings[0]) / 2)),
            At(crossings[^1] - Math.Min(inset, (crossings[^1] - crossings[^2]) / 2)));
    }
}
