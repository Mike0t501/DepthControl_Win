using DepthControl.Core;

namespace DepthControl.Prescription;

/// <summary>
/// Registers WGS84 fixes with one field in the local east/north plane. The correction is
/// surveyed map position minus uncorrected GNSS position, independent of vehicle heading.
/// A simulation uses the exact inverse when creating its synthetic WGS84 positions.
/// </summary>
public sealed class FieldAlignment : IPrescriptionMap
{
    private readonly PrescriptionMap layer;
    public MapPoint Correction { get; }
    public bool NeedsFieldCheck { get; }

    public FieldAlignment(PrescriptionMap layer, MapPoint correction, bool fieldChecked)
    {
        if (!double.IsFinite(correction.East) || !double.IsFinite(correction.North))
            throw new ArgumentException("请输入有效的东向和北向校正量。");
        if (!layer.RequiresAlignment && correction != default)
            throw new ArgumentException("当前图层无需 CGCS2000 校正。");
        this.layer = layer;
        Correction = correction;
        NeedsFieldCheck = layer.RequiresAlignment && !fieldChecked;
    }

    public MapPoint Project(GeoPoint position)
    {
        var p = layer.Project(position);
        return new(p.East + Correction.East, p.North + Correction.North);
    }

    public GeoPoint Unproject(MapPoint point) =>
        layer.Unproject(new(point.East - Correction.East, point.North - Correction.North));

    public ZoneResult Query(MapPoint point) => layer.Query(point);
}
