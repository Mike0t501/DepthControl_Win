using DepthControl.Core;
using NetTopologySuite.Geometries;
using SharpProj;
using SharpProj.Proj;

namespace DepthControl.Prescription;

/// <summary>Offline source CRS → longitude/latitude → local WGS84 azimuthal equidistant metres.</summary>
internal sealed class MapProjection : IDisposable
{
    private readonly ProjContext _context = new() { EnableNetworkConnections = false };
    private readonly CoordinateTransform? _sourceToGeographic;
    private readonly CoordinateTransform _wgsToLocal;
    private readonly Lock _gate = new();
    private readonly bool _localLayer;
    private bool _disposed;

    // Allow for projection round-off only when checking ambiguity at an edge (~10 μm).
    public double EdgeTolerance { get; } = 1e-10;
    public bool RequiresAlignment { get; }
    public string SourceName { get; } = "WGS84";

    public MapProjection(string? wkt, Coordinate center, bool localLayer = false)
    {
        _localLayer = localLayer;
        try
        {
            using var wgs = CoordinateReferenceSystem.Create("OGC:CRS84", _context);
            if (wkt != null)
            {
                using var source = CoordinateReferenceSystem.CreateFromWellKnownText(wkt, _context);
                if (source.Type is not (ProjType.Geographic2DCrs or ProjType.ProjectedCrs or ProjType.BoundCrs))
                    throw new InvalidDataException("仅支持平面投影或二维地理坐标系。");

                // Shapefile stores X then Y even for CRSs whose formal first axis is latitude.
                using var normalized = source.WithAxisNormalized(_context);
                SourceName = source.Name ?? "处方图";
                if (normalized.CoordinateSystemType == CoordinateSystemType.Cartesian)
                    EdgeTolerance = 1e-5 / normalized.Axis[0].UnitConversionFactor;
                var strict = new CoordinateTransformOptions { NoBallparkConversions = true };
                try
                {
                    _sourceToGeographic = CoordinateTransform.Create(normalized, wgs, strict, _context);
                }
                catch (ProjException) when (source.Type != ProjType.BoundCrs)
                {
                    // ArcGIS WKT1 often omits the EPSG authority. Check the actual geodetic CRS,
                    // never infer the datum from a name, zone number or the file extension.
                    using var china = CoordinateReferenceSystem.Create("EPSG:4490", _context);
                    if (source.GeodeticCRS?.IsEquivalentToRelaxed(china, _context) != true) throw;
                    using var lonLat = china.WithAxisNormalized(_context);
                    _sourceToGeographic = CoordinateTransform.Create(normalized, lonLat, strict, _context);
                    // The inverse projection is exact within CGCS2000. Using those angles
                    // in the WGS84 local plane is only an initial field alignment.
                    RequiresAlignment = true;
                }
                if (!_sourceToGeographic.HasInverse)
                    throw new InvalidDataException("图层坐标系不支持反向转换。");
            }

            var origin = ToGeographic(center);
            var definition = FormattableString.Invariant(
                $"+proj=aeqd +lat_0={origin.Latitude:R} +lon_0={origin.Longitude:R} +datum=WGS84 +units=m +type=crs");
            using var local = CoordinateReferenceSystem.Create(definition, _context);
            _wgsToLocal = CoordinateTransform.Create(wgs, local, _context);
        }
        catch (Exception ex)
        {
            _sourceToGeographic?.Dispose();
            _wgsToLocal?.Dispose();
            _context.Dispose();
            throw new InvalidDataException("无法转换处方图坐标，请核对 .prj 的坐标基准、投影分带和图层范围。", ex);
        }
    }

    // Only used while loading the layer, before the snapshot is shared.
    public MapPoint ProjectVertex(Coordinate source) =>
        _localLayer ? new MapPoint(source.X, source.Y) : Project(ToGeographic(source));

    private GeoPoint ToGeographic(Coordinate source)
    {
        var p = new PPoint(source.X, source.Y);
        if (_sourceToGeographic != null)
            p = _sourceToGeographic.Apply(p);
        return CheckLonLat(new GeoPoint(p.X, p.Y));
    }

    private static GeoPoint CheckLonLat(GeoPoint point) =>
        point is { Longitude: >= -180 and <= 180, Latitude: >= -90 and <= 90 }
            ? point : throw new InvalidDataException("无效的经纬度。");

    public MapPoint Project(GeoPoint point)
    {
        CheckLonLat(point);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var p = _wgsToLocal.Apply(new PPoint(point.Longitude, point.Latitude));
            if (!double.IsFinite(p.X) || !double.IsFinite(p.Y))
                throw new InvalidDataException("无法转换为本地米制坐标。");
            return new MapPoint(p.X, p.Y);
        }
    }

    public GeoPoint Unproject(MapPoint point)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!double.IsFinite(point.East) || !double.IsFinite(point.North))
                throw new InvalidDataException("无效的本地米制坐标。");
            var p = _wgsToLocal.ApplyReversed(new PPoint(point.East, point.North));
            return CheckLonLat(new GeoPoint(p.X, p.Y));
        }
    }

    // Test the point in the original layer CRS. Replacing a curve by its projected endpoint
    // chord can otherwise put a point on a common edge inside just one of the zones.
    public Point QueryPoint(MapPoint point)
    {
        if (_localLayer) return new Point(point.East, point.North);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var p = _wgsToLocal.ApplyReversed(new PPoint(point.East, point.North));
            if (_sourceToGeographic != null)
                p = _sourceToGeographic.ApplyReversed(p);
            if (!double.IsFinite(p.X) || !double.IsFinite(p.Y))
                throw new InvalidDataException("无法将查询点转换为图层坐标。");
            return new Point(p.X, p.Y);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _wgsToLocal.Dispose();
            _sourceToGeographic?.Dispose();
            _context.Dispose();
        }
    }
}
