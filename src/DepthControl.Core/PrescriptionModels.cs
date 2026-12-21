namespace DepthControl.Core;

public readonly record struct GeoPoint(double Longitude, double Latitude);
public readonly record struct MapPoint(double East, double North);
public enum ZoneStatus { Matched, Outside, Invalid, Conflict, Error, NoPrescription }
public sealed record ZoneResult(ZoneStatus Status, string? ZoneId = null, double? DepthMm = null);

/// <summary>Immutable layer snapshot. Coordinates are metres east and north of the local origin.</summary>
public interface IPrescriptionMap
{
    MapPoint Project(GeoPoint point);
    GeoPoint Unproject(MapPoint point);
    ZoneResult Query(MapPoint point);
}

public enum GnssSourceKind { Serial, Simulation, Replay }
public sealed record GnssFix(GeoPoint Position, double SpeedKmh, double? CourseDeg, bool Valid,
    string? Raw = null, string? Error = null);

public interface IGnssSource
{
    GnssSourceKind Kind { get; }
    IAsyncEnumerable<GnssFix> ReadAsync(CancellationToken cancellationToken);
}
