namespace DepthControl.Core;

/// <summary>Offsets describe the seed outlet relative to the antenna, in metres.</summary>
public sealed record RowGeometry(double ForwardM = 0, double RightM = 0);
public sealed record PrescriptionOptions(RowGeometry Row, double LagSeconds = 0,
    double MinSpeedKmh = 0.5, int FixTimeoutMs = 2500, int StableFixes = 2)
{
    public void Validate()
    {
        if (Row is null || !double.IsFinite(Row.ForwardM) || !double.IsFinite(Row.RightM))
            throw new ArgumentException("请输入有效的前后及左右安装偏移。");
        if (!double.IsFinite(LagSeconds) || LagSeconds < 0)
            throw new ArgumentException("滞后时间必须是非负秒数。");
        if (!double.IsFinite(MinSpeedKmh) || MinSpeedKmh <= 0)
            throw new ArgumentException("最低作业速度必须大于 0 km/h。");
        if (StableFixes < 1 || FixTimeoutMs < 1) throw new ArgumentException("定位超时和稳定帧数必须为正数。");
    }
}

public readonly record struct RowPosition(MapPoint Current, MapPoint Ahead);
public static class RowPositionCalculator
{
    // Course is clockwise from north. Project() supplies a local east/north plane.
    public static RowPosition Calculate(MapPoint antenna, double courseDeg, double speedKmh, PrescriptionOptions options)
    {
        var (sin, cos) = Math.SinCos(courseDeg * Math.PI / 180);
        var row = options.Row;
        var current = new MapPoint(antenna.East + row.ForwardM * sin + row.RightM * cos,
            antenna.North + row.ForwardM * cos - row.RightM * sin);
        var advance = speedKmh / 3.6 * options.LagSeconds;
        return new(current, new(current.East + advance * sin, current.North + advance * cos));
    }
}

public enum DecisionState { Waiting, MissingFix, LowSpeed, NoCourse, Outside, Conflict, Invalid, OutOfRange, Confirming, Ready, NoPrescription }

public sealed record DepthDecision(DecisionState State, string Message, MapPoint? Antenna = null,
    RowPosition? Points = null, ZoneResult? Zone = null, int? Pulse = null)
{
    public bool Ready => State == DecisionState.Ready;
}

/// <summary>One instance per row and run. Only the decision loop advances the confirmation window.</summary>
public sealed class PrescriptionPolicy
{
    private readonly IPrescriptionMap map;
    private readonly PrescriptionOptions options;
    private readonly ServoCalibration? calibration;
    private double? candidate;
    private int hits;

    public PrescriptionPolicy(IPrescriptionMap map, PrescriptionOptions options, ServoCalibration? calibration = null)
    {
        options.Validate();
        this.options = options;
        this.map = map;
        this.calibration = calibration;
    }

    internal void ResetConfirmation()
    {
        candidate = null;
        hits = 0;
    }

    public DepthDecision Evaluate(GnssFix fix)
    {
        MapPoint? antenna = null;
        RowPosition? row = null;
        ZoneResult? zone = null;
        DepthDecision Hold(DecisionState reason, string message)
        {
            ResetConfirmation();
            return new(reason, message, antenna, row, zone);
        }
        if (!fix.Valid || !(fix.Position.Longitude is >= -180 and <= 180) ||
            !(fix.Position.Latitude is >= -90 and <= 90) || !double.IsFinite(fix.SpeedKmh) || fix.SpeedKmh < 0)
            return Hold(DecisionState.MissingFix, fix.Error ?? "定位丢失");
        try
        {
            antenna = map.Project(fix.Position);
            if (fix.SpeedKmh < options.MinSpeedKmh) return Hold(DecisionState.LowSpeed, "低速保持");
            if (fix.CourseDeg is not (>= 0 and <= 360)) return Hold(DecisionState.NoCourse, "等待有效航向");
            row = RowPositionCalculator.Calculate(antenna.Value, fix.CourseDeg.Value, fix.SpeedKmh, options);
            if (!double.IsFinite(row.Value.Ahead.East) || !double.IsFinite(row.Value.Ahead.North))
                return Hold(DecisionState.Invalid, "坐标转换异常");
            zone = map.Query(row.Value.Ahead);
        }
        catch (Exception ex)
        {
            return Hold(DecisionState.Invalid, "查图失败：" + ex.Message);
        }
        if (zone.Status == ZoneStatus.Outside) return Hold(DecisionState.Outside, "处方区外");
        if (zone.Status == ZoneStatus.NoPrescription) return Hold(DecisionState.NoPrescription, "无处方");
        if (zone.Status == ZoneStatus.Conflict) return Hold(DecisionState.Conflict, "重叠或共边播深冲突");
        if (zone.Status != ZoneStatus.Matched || zone.DepthMm is not double depth || !double.IsFinite(depth) || depth <= 0)
            return Hold(DecisionState.Invalid, "处方值无效");

        int? pulse = null;
        if (calibration is { } motor)
        {
            if (!motor.FitValid || !motor.LimitsSet) return Hold(DecisionState.Invalid, "需完成限位和标定");
            var a = CalibrationMath.DepthAt(motor.LimitMin, motor);
            var b = CalibrationMath.DepthAt(motor.LimitMax, motor);
            if (depth < Math.Min(a,b) || depth > Math.Max(a,b))
                return Hold(DecisionState.OutOfRange, "超出标定行程");
            var target = CalibrationMath.ToPulse(depth, motor);
            if (target.SafePulse != target.RawPulse) return Hold(DecisionState.OutOfRange, "目标超限");
            pulse = target.RawPulse;
        }
        double key = pulse.HasValue ? pulse.Value : depth;
        hits = candidate == key ? Math.Min(options.StableFixes, hits + 1) : 1;
        candidate = key;
        return hits < options.StableFixes
            ? new(DecisionState.Confirming, "确认分区", antenna, row, zone, pulse)
            : new(DecisionState.Ready, "分区有效", antenna, row, zone, pulse);
    }
}
