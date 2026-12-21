using DepthControl.Core;
using NetTopologySuite.Geometries;
using NetTopologySuite.Index.Strtree;

namespace DepthControl.Prescription;

public sealed record MapPolygon(string Id, double? DepthMm, IReadOnlyList<IReadOnlyList<MapPoint>> Rings,
    bool NoPrescription = false);

/// <summary>Immutable, indexed layer. Ring zero is the shell, subsequent rings are holes.</summary>
public sealed class PrescriptionMap : IPrescriptionMap, IDisposable
{
    private sealed record Zone(string Id, double? DepthMm, Polygon Shape);

    private readonly MapProjection _projection;
    private readonly STRtree<Zone> _index = new();
    private volatile bool _disposed;

    public IReadOnlyList<MapPolygon> Polygons { get; }
    public bool IsDemo { get; }
    public bool RequiresAlignment => _projection.RequiresAlignment;
    public string SourceName => _projection.SourceName;
    public FieldTrack SuggestedTrack { get; }

    internal PrescriptionMap(MapProjection projection, IEnumerable<(string Id, double? DepthMm, Polygon Shape)> zones,
        bool isDemo = false)
    {
        _projection = projection;
        IsDemo = isDemo;
        try
        {
            var polygons = new List<MapPolygon>();
            foreach (var (id, depth, shape) in zones)
            {
                if (shape.IsEmpty || !shape.IsValid)
                    throw new InvalidDataException($"分区 {id} 的面几何无效。");
                _index.Insert(shape.EnvelopeInternal, new Zone(id, depth, shape));
                var rings = new List<IReadOnlyList<MapPoint>> { Points(shape.ExteriorRing) };
                for (int i = 0; i < shape.NumInteriorRings; ++i)
                    rings.Add(Points(shape.GetInteriorRingN(i)));
                polygons.Add(new MapPolygon(id, depth == 0 ? null : depth, rings.AsReadOnly(), depth == 0));
            }

            if (!polygons.Any(p => p.DepthMm.HasValue))
                throw new InvalidDataException("处方图没有有效的正数播深，请检查字段和单位。");
            _index.Build();
            Polygons = polygons.AsReadOnly();
            SuggestedTrack = FieldTrack.Suggest(Polygons);
        }
        catch
        {
            projection.Dispose();
            throw;
        }
    }

    private IReadOnlyList<MapPoint> Points(LineString ring) =>
        Array.AsReadOnly(Array.ConvertAll(ring.Coordinates, _projection.ProjectVertex));

    public MapPoint Project(GeoPoint point) => _projection.Project(point);
    public GeoPoint Unproject(MapPoint point) => _projection.Unproject(point);

    public ZoneResult Query(MapPoint point)
    {
        if (_disposed || !double.IsFinite(point.East) || !double.IsFinite(point.North))
            return new ZoneResult(ZoneStatus.Error);

        // Include both polygons on a common edge. Never dispatch a depth based on feature order.
        var location = _projection.QueryPoint(point);
        var envelope = location.EnvelopeInternal;
        envelope.ExpandBy(_projection.EdgeTolerance);
        Zone? first = null;
        bool conflict = false, covered = false;
        string? noPrescription = null;
        foreach (var zone in _index.Query(envelope))
        {
            if (zone.Shape.Covers(location)) covered = true;
            else if (!zone.Shape.IsWithinDistance(location, _projection.EdgeTolerance)) continue;
            if (zone.DepthMm == null) return new ZoneResult(ZoneStatus.Invalid, zone.Id);
            if (zone.DepthMm == 0) noPrescription = zone.Id;
            first ??= zone;
            conflict |= first.DepthMm != zone.DepthMm;
        }

        if (!covered || first == null) return new ZoneResult(ZoneStatus.Outside);
        if (noPrescription != null) return new ZoneResult(ZoneStatus.NoPrescription, noPrescription);
        if (conflict) return new ZoneResult(ZoneStatus.Conflict);
        return new ZoneResult(ZoneStatus.Matched, first.Id, first.DepthMm);
    }

    public void Dispose()
    {
        _disposed = true;
        _projection.Dispose();
    }
}
