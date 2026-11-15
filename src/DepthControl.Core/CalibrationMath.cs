namespace DepthControl.Core;

public sealed record LinearFit(double A, double B, double RSquared, double MaxResidualMm);

public static class CalibrationMath
{
    public static LinearFit Fit(IReadOnlyList<CalibrationPoint> points)
    {
        ArgumentNullException.ThrowIfNull(points);
        if (points.Count < 2) throw new ArgumentException("至少需要 2 个有效标定点。", nameof(points));
        foreach (var point in points) ValidatePoint(point);

        // Centering avoids the cancellation in n*sum(x*x)-sum(x)*sum(x)
        // when an absolute encoder is near either end of the Int32 range.
        double meanX = points.Average(p => (double)p.EncoderPos);
        double meanY = points.Average(p => p.DepthMm);
        double xx = 0, xy = 0, yy = 0;
        foreach (var point in points)
        {
            double x = point.EncoderPos - meanX, y = point.DepthMm - meanY;
            xx += x * x;
            xy += x * y;
            yy += y * y;
        }
        if (xx == 0) throw new ArgumentException("标定点的编码器位置不能全部相同。", nameof(points));
        double a = xy / xx, b = meanY - a * meanX;
        if (!double.IsFinite(a) || !double.IsFinite(b) || a == 0)
            throw new ArgumentException("拟合斜率必须为有限非零值，请检查标定点。", nameof(points));
        double squaredError = 0, maximumError = 0;
        foreach (var point in points)
        {
            double residual = point.DepthMm - (meanY + a * (point.EncoderPos - meanX));
            squaredError += residual * residual;
            maximumError = Math.Max(maximumError, Math.Abs(residual));
        }
        double rSquared = yy > 0 ? Math.Clamp(1 - squaredError / yy, 0, 1) : 1;
        if (!double.IsFinite(squaredError) || !double.IsFinite(maximumError))
            throw new ArgumentException("标定深度数值过大，无法计算拟合。", nameof(points));
        return new LinearFit(a, b, rSquared, maximumError);
    }

    public static int[] DirectPositions(ServoCalibration calibration)
    {
        ArgumentNullException.ThrowIfNull(calibration);
        if (!calibration.LimitsSet || calibration.LimitMin == calibration.LimitMax)
            throw new ArgumentException("请先记录两个不同的软件限位。", nameof(calibration));
        long span = (long)calibration.LimitMax - calibration.LimitMin;
        return Enumerable.Range(0, 5)
            .Select(i => checked((int)(calibration.LimitMin + span * i / 4))).ToArray();
    }

    public static (int RawPulse, int SafePulse) ToPulse(double depth, ServoCalibration calibration)
    {
        ValidateCalibration(calibration);
        if (!calibration.LimitsSet || !calibration.FitValid)
            throw new ArgumentException("请完成限位和深度拟合后再下发目标。", nameof(calibration));
        if (!double.IsFinite(depth) || depth <= 0)
            throw new ArgumentException("目标深度必须为大于 0 的有限数值。", nameof(depth));
        double pulse = (depth - calibration.FitB) / calibration.FitA;
        double truncated = Math.Truncate(pulse);
        if (!double.IsFinite(pulse) || truncated < int.MinValue || truncated > int.MaxValue)
            throw new ArgumentException("目标深度换算后超出 32 位编码器范围。", nameof(depth));
        int raw = (int)truncated;
        return (raw, Math.Clamp(raw, Math.Min(calibration.LimitMin, calibration.LimitMax),
            Math.Max(calibration.LimitMin, calibration.LimitMax)));
    }

    public static double DepthAt(int position, ServoCalibration calibration)
    {
        ArgumentNullException.ThrowIfNull(calibration);
        if (!calibration.FitValid || !double.IsFinite(calibration.FitA) || calibration.FitA == 0 ||
            !double.IsFinite(calibration.FitB))
            throw new ArgumentException("该电机尚无有效深度拟合。", nameof(calibration));
        double result = calibration.FitA * position + calibration.FitB;
        if (!double.IsFinite(result)) throw new ArgumentException("换算深度超出有效数值范围。", nameof(calibration));
        return result;
    }

    public static void ValidateCalibration(ServoCalibration calibration)
    {
        ArgumentNullException.ThrowIfNull(calibration);
        if (calibration.MotorIndex is < 0 or > 7) throw new ArgumentException("电机行号必须为 1–8。", nameof(calibration));
        if (calibration.NodeId is < 1 or > 127) throw new ArgumentException("CANopen 节点 ID 必须为 1–127。", nameof(calibration));
        if (!Enum.IsDefined(calibration.Mode)) throw new ArgumentException("标定模式无效。", nameof(calibration));
        if (calibration.LimitsSet && calibration.LimitMin == calibration.LimitMax)
            throw new ArgumentException("最浅和最深限位不能相同。", nameof(calibration));
        if (calibration.CalibrationPoints is null || calibration.IndirectPoints is null)
            throw new ArgumentException("标定点列表不能为空。", nameof(calibration));
        if (calibration.CalibrationPoints.Count > 5 || calibration.IndirectPoints.Count > 5)
            throw new ArgumentException("每种标定最多允许 5 个点。", nameof(calibration));
        foreach (var point in calibration.CalibrationPoints) ValidatePoint(point);
        foreach (var point in calibration.IndirectPoints)
            if (point is null || !double.IsFinite(point.DepthMm) || point.DepthMm <= 0)
                throw new ArgumentException("挡块深度必须为大于 0 的有限数值。", nameof(calibration));
        if (!double.IsFinite(calibration.FitA) || !double.IsFinite(calibration.FitB))
            throw new ArgumentException("拟合系数必须为有限数值。", nameof(calibration));
        if (!calibration.FitValid) return;
        if (calibration.FitA == 0) throw new ArgumentException("有效拟合的斜率不能为 0。", nameof(calibration));
        if (calibration.CalibrationPoints.Count >= 2)
        {
            var reference = Fit(calibration.CalibrationPoints);
            if (calibration.CalibrationPoints.Any(p =>
                Math.Abs((calibration.FitA - reference.A) * p.EncoderPos + calibration.FitB - reference.B) > 0.5))
                throw new ArgumentException("拟合系数与标定点不一致，偏差超过 0.5 mm。", nameof(calibration));
        }
    }

    private static void ValidatePoint(CalibrationPoint point)
    {
        if (point is null || !double.IsFinite(point.DepthMm) || point.DepthMm <= 0)
            throw new ArgumentException("标定点深度必须为大于 0 的有限数值。", nameof(point));
    }
}
