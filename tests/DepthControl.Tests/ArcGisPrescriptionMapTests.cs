using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using DepthControl.Core;
using DepthControl.Prescription;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO.Esri;

namespace DepthControl.Tests;

public sealed class ArcGisPrescriptionMapTests : IDisposable
{
    private const string Zone20 = """
        PROJCS["CGCS2000_GK_Zone_20",GEOGCS["GCS_China_Geodetic_Coordinate_System_2000",DATUM["D_China_2000",SPHEROID["CGCS2000",6378137.0,298.257222101]],PRIMEM["Greenwich",0.0],UNIT["Degree",0.0174532925199433]],PROJECTION["Gauss_Kruger"],PARAMETER["False_Easting",20500000.0],PARAMETER["False_Northing",0.0],PARAMETER["Central_Meridian",117.0],PARAMETER["Scale_Factor",1.0],PARAMETER["Latitude_Of_Origin",0.0],UNIT["Meter",1.0]]
        """;

    // Grid centres read from SHP, independently inverse-projected using the CGCS2000
    // ellipsoid. These preview coordinates are not surveyed WGS84 control points.
    private static readonly (int Id, double X, double Y, GeoPoint Preview, double Cm)[] Controls =
    [
        (602, 20322329.946991, 4081817.221038, new(115.0079657481, 36.8509004366), 0),
        (604, 20322331.731067, 4081825.025816, new(115.0079839158, 36.8509710584), 2.5),
        (13, 20322356.708147, 4081934.292713, new(115.0082382669, 36.8519597631), 5),
        (25, 20322357.600186, 4081938.195102, new(115.0082473510, 36.8519950739), 7.5),
        (403, 20322376.333009, 4082020.145276, new(115.0084381186, 36.8527366021), 10),
        (1418, 20322377.225048, 4082024.047665, new(115.0084472028, 36.8527719129), 5),
        (1584, 20322409.338485, 4082164.533681, new(115.0087742413, 36.8540431034), 0)
    ];

    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("ArcGisDepth-");
    public void Dispose() => _temp.Delete(recursive: true);

    internal static string FieldPath([CallerFilePath] string source = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "..", "..", "docs", "DepthMap", "Export_Output.shp"));

    private string WriteControlCells(string wkt)
    {
        var path = Path.Combine(_temp.FullName, "cells.shp");
        var cells = Controls.Select(c => new Feature(new Polygon(new LinearRing(
            [new(c.X - 1, c.Y - 1), new(c.X - 1, c.Y + 1), new(c.X + 1, c.Y + 1),
             new(c.X + 1, c.Y - 1), new(c.X - 1, c.Y - 1)])), new AttributesTable { { "Depth", c.Cm } }));
        Shapefile.WriteAllFeatures(cells, path, wkt, Encoding.UTF8);
        return path;
    }

    [Fact]
    public void Zone20PreviewQueriesEachGridCentreAndIndependentControlPoints()
    {
        var path = FieldPath();
        bool fieldAvailable = File.Exists(path);
        // The private field data is optional in a source-only checkout.
        if (!fieldAvailable) path = WriteControlCells(Zone20);
        var fields = ShapefileLoader.ReadFields(path);
        Assert.Contains("Depth", fields);
        if (fieldAvailable) Assert.Contains("距离", fields);
        using var map = ShapefileLoader.Load(path, "Depth", centimeters: true);
        Assert.True(map.RequiresAlignment);
        Assert.Equal(fieldAvailable ? 1620 : Controls.Length, map.Polygons.Count);

        var counts = new Dictionary<double, int>();
        foreach (var polygon in map.Polygons)
        {
            var corners = Assert.Single(polygon.Rings).Take(4).ToArray();
            var center = new MapPoint(corners.Average(p => p.East), corners.Average(p => p.North));
            var result = map.Query(map.Project(map.Unproject(center)));
            var depth = polygon.DepthMm.GetValueOrDefault();
            Assert.Equal(depth == 0, polygon.NoPrescription);
            AssertCell(result, polygon.Id, depth);
            counts[depth] = counts.GetValueOrDefault(depth) + 1;
        }
        if (fieldAvailable)
        {
            Assert.Equal(486, counts[0]);
            Assert.Equal(378, counts[25]);
            Assert.Equal(360, counts[50]);
            Assert.Equal(198, counts[75]);
            Assert.Equal(198, counts[100]);
        }

        for (int i = 0; i < Controls.Length; i++)
        {
            var c = Controls[i];
            string id = (fieldAvailable ? c.Id : i + 1).ToString(CultureInfo.InvariantCulture);
            AssertCell(map.Query(map.Project(c.Preview)), id, c.Cm * 10);
        }
    }

    private static void AssertCell(ZoneResult result, string id, double mm)
    {
        Assert.Equal(id, result.ZoneId);
        Assert.Equal(mm > 0 ? ZoneStatus.Matched : ZoneStatus.NoPrescription, result.Status);
        Assert.Equal(mm > 0 ? mm : (double?)null, result.DepthMm);
    }

    [Fact]
    public void Wgs84FixesUseTheSurveyedShiftOnceAndSimulationAppliesTheInverse()
    {
        using var map = ShapefileLoader.Load(WriteControlCells(Zone20), "Depth", true);
        var before = new FieldAlignment(map, default, false);
        Assert.True(before.NeedsFieldCheck);
        var shift = new MapPoint(2.75, -1.25);
        var aligned = new FieldAlignment(map, shift, true);
        Assert.False(aligned.NeedsFieldCheck);
        var center = map.Project(Controls[3].Preview);
        var fix = map.Unproject(new(center.East - shift.East, center.North - shift.North));
        Assert.Equal(ZoneStatus.Outside, before.Query(before.Project(fix)).Status);
        var actual = aligned.Project(fix);
        Assert.Equal(center.East, actual.East, 6);
        Assert.Equal(center.North, actual.North, 6);
        Assert.Equal(75, aligned.Query(actual).DepthMm);
        var inverse = aligned.Unproject(center);
        Assert.Equal(fix.Latitude, inverse.Latitude, 8);
        Assert.Equal(fix.Longitude, inverse.Longitude, 8);
        Assert.Throws<ArgumentException>(() => new FieldAlignment(map, new(double.NaN, 0), true));
        using var demo = ShapefileLoader.Demo();
        Assert.Throws<ArgumentException>(() => new FieldAlignment(demo, shift, true));
    }

    [Fact]
    public void Wgs84FixesFollowTheFieldThroughRmcAndRoundTripToTheCorrectedGrid()
    {
        var path = FieldPath();
        if (!File.Exists(path)) path = WriteControlCells(Zone20);
        using var layer = ShapefileLoader.Load(path, "Depth", true);
        var aligned = new FieldAlignment(layer, new(0.42, -0.31), true);
        var start = layer.Project(Controls[0].Preview);
        var end = layer.Project(Controls[^1].Preview);
        var decoder = new NmeaRmcParser(allowSimulated: true);
        var route = new SimulatedGnssSource(aligned.Unproject(start), aligned.Unproject(end), 7.2, 100, false);
        int count = 0;
        var last = start;
        foreach (var fix in route.Generate())
        {
            var rmc = Assert.IsType<GnssFix>(decoder.Parse(fix.Raw!, out _));
            Assert.True(rmc.Valid);
            Assert.InRange(rmc.CourseDeg!.Value, 11, 12);
            var current = aligned.Project(rmc.Position);
            var step = double.Hypot(current.East - last.East, current.North - last.North);
            if (count > 0) Assert.InRange(step, 0.001, 0.201);
            else Assert.InRange(step, 0, 0.001);
            last = current;
            count++;
        }
        Assert.InRange(count, 1780, 1785);
        Assert.InRange(double.Hypot(last.East - end.East, last.North - end.North), 0, 0.001);
    }

    [Fact]
    public void ZonePrefixAndProjectedNameAloneCannotEnableCgcs2000Approximation()
    {
        // Keep the authentic false easting and top-level name while changing the datum.
        var fake = Zone20.Replace("GCS_China_Geodetic_Coordinate_System_2000", "GCS_BEIJING_TEST")
            .Replace("D_China_2000", "D_Unknown")
            .Replace("\"CGCS2000\",6378137.0,298.257222101", "\"Unknown\",6378000.0,298.0");
        var path = WriteControlCells(fake);
        Assert.Throws<InvalidDataException>(() => ShapefileLoader.Load(path, "Depth", true, assumeWgs84: true));
    }
}
