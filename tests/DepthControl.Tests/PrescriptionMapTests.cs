using System.Text;
using DepthControl.Core;
using DepthControl.Prescription;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO.Esri;

namespace DepthControl.Tests;

public sealed class PrescriptionMapTests : IDisposable
{
    private const string Wgs84 = """
        GEOGCS["GCS_WGS_1984",DATUM["D_WGS_1984",SPHEROID["WGS_1984",6378137,298.257223563]],PRIMEM["Greenwich",0],UNIT["Degree",0.0174532925199433]]
        """;

    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("DepthMap-");
    private string PathName => Path.Combine(_directory.FullName, "处方.shp");
    public void Dispose() => _directory.Delete(recursive: true);

    private static Polygon Box(double x0, double y0, double x1, double y1) =>
        new(new LinearRing([new(x0, y0), new(x0, y1), new(x1, y1), new(x1, y0), new(x0, y0)]));

    private void Write(params (Geometry Geometry, double Depth)[] rows)
    {
        var features = rows.Select(row => new Feature(row.Geometry,
            new AttributesTable { { "DEPTH", row.Depth }, { "LABEL", "text" }, { "ID", 7 } }));
        Shapefile.WriteAllFeatures(features, PathName, Wgs84, Encoding.UTF8);
    }

    [Fact]
    public void RenamedPackagedSampleRemainsSimulationOnlyAndHasKnownDepths()
    {
        foreach (var file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "samples", "prescription"), "DepthDemo.*"))
            File.Copy(file, Path.ChangeExtension(PathName, Path.GetExtension(file)));
        using var map = ShapefileLoader.Load(PathName, "播深", false);
        Assert.True(map.IsDemo);
        Assert.Equal(30, map.Query(new(-10, 0)).DepthMm);
        Assert.Equal(50, map.Query(new(10, 0)).DepthMm);
    }

    [Fact]
    public void DemoCrossesTwoZonesAndRejectsSharedEdge()
    {
        using var map = ShapefileLoader.Demo();
        Assert.Equal(new ZoneResult(ZoneStatus.Matched, "A", 30), map.Query(new(-10, 0)));
        Assert.Equal(new ZoneResult(ZoneStatus.Matched, "B", 50), map.Query(new(10, 0)));
        Assert.Equal(ZoneStatus.Conflict, map.Query(new(0, 0)).Status);
        Assert.Equal(ZoneStatus.Outside, map.Query(new(20, 0)).Status);
        Assert.Equal(ZoneStatus.Error, map.Query(new(double.NaN, 0)).Status);
        var point = map.Project(map.Unproject(new(-10, 3)));
        Assert.Equal(-10, point.East, 6);
        Assert.Equal(3, point.North, 6);
        Assert.Throws<InvalidDataException>(() => map.Project(new(0, 91)));
    }

    [Theory]
    [InlineData("UTF-8", 65001)]
    [InlineData("936", 936)]
    [InlineData("GBK", 936)]
    public void SelectsNumericFieldsByChineseNameAndConvertsUnits(string cpg, int codePage)
    {
        Write((Box(115, 36.5, 115.001, 36.501), 3.5));
        // Independent of the writer's handling of non-ASCII dBASE field descriptors.
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        string dbf = Path.ChangeExtension(PathName, ".dbf");
        byte[] bytes = File.ReadAllBytes(dbf);
        Array.Clear(bytes, 32, 11);
        Encoding.GetEncoding(codePage).GetBytes("播深").CopyTo(bytes, 32);
        File.WriteAllBytes(dbf, bytes);
        File.WriteAllText(Path.ChangeExtension(PathName, ".cpg"), cpg);

        Assert.Equal(["播深", "ID"], ShapefileLoader.ReadFields(PathName));
        Assert.Throws<InvalidDataException>(() => ShapefileLoader.Load(PathName, "LABEL", false));
        using var cm = ShapefileLoader.Load(PathName, "播深", true);
        Assert.Equal(35, cm.Query(cm.Project(new(115.0005, 36.5005))).DepthMm);
        using var mm = ShapefileLoader.Load(PathName, "播深", false);
        Assert.Equal(3.5, mm.Query(mm.Project(new(115.0005, 36.5005))).DepthMm);
        Assert.InRange(mm.Project(new(115.001, 36.5)).East - mm.Project(new(115, 36.5)).East, 89.58, 89.60);
    }

    [Fact]
    public void ProjectsUtmEastingsToLocalMetresWithLongitudeFirst()
    {
        Write((Box(499980, -10, 500020, 10), 42));
        File.WriteAllText(Path.ChangeExtension(PathName, ".prj"),
            $"""
            PROJCS["WGS_1984_UTM_Zone_50N",{Wgs84},PROJECTION["Transverse_Mercator"],PARAMETER["False_Easting",500000],PARAMETER["False_Northing",0],PARAMETER["Central_Meridian",117],PARAMETER["Scale_Factor",0.9996],PARAMETER["Latitude_Of_Origin",0],UNIT["Meter",1]]
            """);

        using var map = ShapefileLoader.Load(PathName, "DEPTH", false);
        Assert.Equal(42, map.Query(map.Project(new(117, 0))).DepthMm);
        Assert.Equal(ZoneStatus.Outside, map.Query(map.Project(new(117.001, 0))).Status);
        Assert.Equal(117, map.Unproject(new(0, 0)).Longitude, 8);
        Assert.InRange(map.Polygons.Single().Rings[0].Max(p => p.East), 20.007, 20.009);
    }

    [Fact]
    public void MissingCrsRequiresExplicitConsentAndBadCrsCannotBeOverridden()
    {
        Write((Box(115, 36.5, 115.001, 36.501), 42));
        string prj = Path.ChangeExtension(PathName, ".prj");
        File.Delete(prj);
        Assert.Throws<InvalidDataException>(() => ShapefileLoader.Load(PathName, "DEPTH", false));
        using var map = ShapefileLoader.Load(PathName, "DEPTH", false, assumeWgs84: true);
        Assert.Equal(42, map.Query(map.Project(new(115.0005, 36.5005))).DepthMm);
        File.WriteAllText(prj, "unknown projection");
        Assert.Throws<InvalidDataException>(() => ShapefileLoader.Load(PathName, "DEPTH", false, true));
        File.Delete(Path.ChangeExtension(PathName, ".shx"));
        Assert.Throws<InvalidDataException>(() => ShapefileLoader.ReadFields(PathName));
    }

    [Fact]
    public void UnknownDatumAndProjectedNumbersCannotBeAssumedToBeWgs84()
    {
        Write((Box(499980, -10, 500020, 10), 42));
        string prj = Path.ChangeExtension(PathName, ".prj");
        File.Delete(prj);
        Assert.Throws<InvalidDataException>(() => ShapefileLoader.Load(PathName, "DEPTH", false, true));
        Write((Box(115, 36.5, 115.001, 36.501), 42));
        File.WriteAllText(prj, """
            GEOGCS["Unknown",DATUM["Unknown",SPHEROID["Unknown",6378000,298]],PRIMEM["Greenwich",0],UNIT["Degree",0.0174532925199433]]
            """);
        Assert.Throws<InvalidDataException>(() => ShapefileLoader.Load(PathName, "DEPTH", false, true));
    }

    [Fact]
    public void MultipartPreservesHolesAndZoneIdentity()
    {
        var part = new Polygon((LinearRing)Box(0, 0, .003, .003).ExteriorRing,
            [(LinearRing)Box(.001, .001, .002, .002).ExteriorRing.Reverse()]);
        Write((new MultiPolygon([part, Box(.004, 0, .005, .001)]), 32));
        using var map = ShapefileLoader.Load(PathName, "DEPTH", false);

        Assert.Equal(2, map.Polygons.Count);
        Assert.Contains(map.Polygons, p => p.Rings.Count == 2);
        Assert.Equal(ZoneStatus.Outside, map.Query(map.Project(new(.0015, .0015))).Status);
        var first = map.Query(map.Project(new(.0005, .0005)));
        Assert.Equal(32, first.DepthMm);
        Assert.Equal(first, map.Query(map.Project(new(.0045, .0005))));
    }

    [Fact]
    public void SharedGeographicEdgeRemainsASharedEdgeAfterProjection()
    {
        // A horizontal line of constant latitude is curved in the local metre projection.
        Write((Box(115, 36.5, 115.02, 36.51), 30), (Box(115, 36.51, 115.02, 36.52), 50));
        using var map = ShapefileLoader.Load(PathName, "DEPTH", false);
        ZoneResult Query(double latitude) => map.Query(map.Project(new(115.006, latitude)));

        Assert.Equal(ZoneStatus.Conflict, Query(36.51).Status);
        Assert.Equal(30, Query(36.50999999).DepthMm);
        Assert.Equal(50, Query(36.51000001).DepthMm);
    }

    [Fact]
    public void BlankAndDeletedRowsNeverInheritAnotherRecordsDepth()
    {
        Write((Box(0, 0, .001, .001), 30), (Box(.001, 0, .002, .001), 40), (Box(.002, 0, .003, .001), 50));
        string dbf = Path.ChangeExtension(PathName, ".dbf");
        byte[] bytes = File.ReadAllBytes(dbf);
        int first = BitConverter.ToUInt16(bytes, 8), stride = BitConverter.ToUInt16(bytes, 10);
        bytes[first] = (byte)'*'; // Deleted DBF row
        Array.Fill(bytes, (byte)' ', first + stride + 1, bytes[32 + 16]); // Blank DEPTH
        File.WriteAllBytes(dbf, bytes);
        using var map = ShapefileLoader.Load(PathName, "DEPTH", false);
        ZoneResult Query(double x) => map.Query(map.Project(new(x, .0005)));

        Assert.Equal(ZoneStatus.Outside, Query(.0005).Status);
        Assert.Equal(ZoneStatus.Invalid, Query(.0015).Status);
        Assert.Equal(new ZoneResult(ZoneStatus.Matched, "3", 50), Query(.0025));
    }

    [Fact]
    public void OverlapCombinesIdenticalDepthsAndRejectsConflictsAndInvalidNumbers()
    {
        Write((Box(0, 0, .005, .001), 30), (Box(.001, 0, .002, .001), 30),
            (Box(.002, 0, .003, .001), 40), (Box(.003, 0, .004, .001), -1), (Box(.006, 0, .007, .001), 0));
        using var map = ShapefileLoader.Load(PathName, "DEPTH", false);
        ZoneResult Query(double x) => map.Query(map.Project(new(x, .0005)));

        Assert.Equal(30, Query(.0015).DepthMm);
        Assert.Equal(ZoneStatus.Conflict, Query(.0025).Status);
        Assert.Equal(ZoneStatus.Invalid, Query(.0035).Status);
        Assert.Equal(ZoneStatus.NoPrescription, Query(.0065).Status);
        Assert.Null(Query(.0065).DepthMm);
        Assert.Equal(ZoneStatus.Outside, Query(.0055).Status);
    }
}
