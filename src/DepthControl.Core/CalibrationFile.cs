using System.Text.Json;

namespace DepthControl.Core;

/// <summary>Android vfremake.servoCalibration schema v1 interoperability.</summary>
public static class CalibrationFile
{
    public const string Format = "vfremake.servoCalibration";
    public const int Version = 1;

    public static string Export(IEnumerable<ServoCalibration> calibrations, string appVersion = "1.0.0")
    {
        ArgumentNullException.ThrowIfNull(calibrations);
        var units = calibrations.ToList();
        if (units.Count == 0) throw new ArgumentException("没有可导出的标定数据。", nameof(calibrations));
        foreach (var unit in units)
        {
            CalibrationMath.ValidateCalibration(unit);
            if (!unit.LimitsSet && !unit.FitValid)
                throw new ArgumentException($"第 {unit.MotorIndex + 1} 路没有可导出的限位或拟合。", nameof(calibrations));
            ValidateAndroidFloatCompatibility(unit);
        }
        return JsonSerializer.Serialize(new
        {
            format = Format,
            version = Version,
            exportedAt = DateTimeOffset.UtcNow.ToString("O"),
            appVersion,
            units = units.Select(unit => new
            {
                unitLabel = unit.Label,
                sourceMotorIndex = unit.MotorIndex,
                sourceNodeId = unit.NodeId,
                limitMin = unit.LimitMin,
                limitMax = unit.LimitMax,
                limitsSet = unit.LimitsSet,
                calibrationMode = unit.Mode == CalibrationMode.Direct ? "DIRECT" : "INDIRECT",
                calibrationPoints = unit.CalibrationPoints.Select(p => new { encoderPos = p.EncoderPos, depthMm = p.DepthMm }),
                indirectPoints = unit.IndirectPoints.Select(p => new { depthMm = p.DepthMm, encoderPos = p.EncoderPos }),
                fitA = unit.FitA,
                fitB = unit.FitB,
                fitValid = unit.FitValid
            })
        }, new JsonSerializerOptions { WriteIndented = true });
    }

    public static IReadOnlyList<ServoCalibration> Import(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (String(root, "format") != Format) throw Invalid("不是伺服标定文件（format 不符）。");
            if (Integer(root, "version") != Version) throw Invalid("仅支持伺服标定文件版本 v1。");
            var units = Required(root, "units");
            if (units.ValueKind != JsonValueKind.Array || units.GetArrayLength() == 0)
                throw Invalid("文件中没有任何单体标定数据。");
            var result = new List<ServoCalibration>();
            foreach (var unit in units.EnumerateArray())
            {
                int sourceIndex = OptionalInteger(unit, "sourceMotorIndex") ?? 0;
                var mode = String(unit, "calibrationMode") switch
                {
                    "DIRECT" => CalibrationMode.Direct,
                    "INDIRECT" => CalibrationMode.Indirect,
                    _ => throw Invalid("标定模式必须为 DIRECT 或 INDIRECT。")
                };
                var points = new List<CalibrationPoint>();
                if (OptionalArray(unit, "calibrationPoints") is { } direct)
                    foreach (var point in direct.EnumerateArray())
                        points.Add(new CalibrationPoint(Integer(point, "encoderPos"), Number(point, "depthMm")));
                var indirectPoints = new List<IndirectPoint>();
                if (OptionalArray(unit, "indirectPoints") is { } indirect)
                    foreach (var point in indirect.EnumerateArray())
                        indirectPoints.Add(new IndirectPoint(Number(point, "depthMm"), OptionalInteger(point, "encoderPos")));
                if (indirectPoints.Count == 0) indirectPoints = [new(20), new(40), new(60), new(80), new(100)];
                bool fitValid = Boolean(unit, "fitValid");
                var calibration = new ServoCalibration
                {
                    MotorIndex = sourceIndex,
                    NodeId = OptionalInteger(unit, "sourceNodeId") ?? 11 + sourceIndex,
                    Label = OptionalString(unit, "unitLabel") ?? "",
                    LimitMin = Integer(unit, "limitMin"),
                    LimitMax = Integer(unit, "limitMax"),
                    LimitsSet = Boolean(unit, "limitsSet"),
                    Mode = mode,
                    CalibrationPoints = points,
                    IndirectPoints = indirectPoints,
                    FitA = fitValid ? Number(unit, "fitA") : OptionalNumber(unit, "fitA") ?? 0,
                    FitB = fitValid ? Number(unit, "fitB") : OptionalNumber(unit, "fitB") ?? 0,
                    FitValid = fitValid
                };
                CalibrationMath.ValidateCalibration(calibration);
                if (!calibration.LimitsSet && !calibration.FitValid)
                    throw Invalid("单体既未标定限位也没有有效拟合。");
                result.Add(calibration);
            }
            return result;
        }
        catch (JsonException exception)
        {
            throw new ArgumentException("文件不是有效的标定 JSON。", nameof(json), exception);
        }
        catch (InvalidOperationException exception)
        {
            throw new ArgumentException("标定 JSON 的字段类型不正确。", nameof(json), exception);
        }
    }

    public static ServoCalibration Apply(ServoCalibration source, ServoCalibration target)
    {
        CalibrationMath.ValidateCalibration(source);
        ArgumentNullException.ThrowIfNull(target);
        // A calibration describes the mechanism. Its original CAN address is only a label.
        return source with
        {
            MotorIndex = target.MotorIndex, NodeId = target.NodeId,
            Enabled = target.Enabled, Label = target.Label,
            CalibrationPoints = source.CalibrationPoints.ToList(),
            IndirectPoints = source.IndirectPoints.ToList()
        };
    }

    private static ArgumentException Invalid(string message) => new(message);

    private static void ValidateAndroidFloatCompatibility(ServoCalibration calibration)
    {
        // Android's persisted model uses Float, and its importer recomputes a
        // non-centered fit before applying the same 0.5 mm consistency check.
        // A valid PC Double fit can therefore be unusable on Android when the
        // absolute encoder base is large. Reject it explicitly instead of
        // quietly changing coefficients or writing a file Android will reject.
        foreach (var point in calibration.CalibrationPoints)
            if (!float.IsFinite((float)point.DepthMm) || (float)point.DepthMm <= 0)
                throw Invalid("标定深度超出安卓 Float 的有效范围，无法兼容导出。");
        foreach (var point in calibration.IndirectPoints)
            if (!float.IsFinite((float)point.DepthMm) || (float)point.DepthMm <= 0)
                throw Invalid("挡块深度超出安卓 Float 的有效范围，无法兼容导出。");
        float a = (float)calibration.FitA, b = (float)calibration.FitB;
        if (!float.IsFinite(a) || !float.IsFinite(b) || (calibration.FitValid && a == 0))
            throw Invalid("拟合系数超出安卓 Float 的有效范围，无法兼容导出。");
        if (!calibration.FitValid) return;

        double n = calibration.CalibrationPoints.Count;
        if (n >= 2)
        {
            double sumX = 0, sumY = 0, sumXX = 0, sumXY = 0;
            foreach (var point in calibration.CalibrationPoints)
            {
                double x = point.EncoderPos, y = (float)point.DepthMm;
                sumX += x; sumY += y;
                sumXX += Math.Pow(x, 2); sumXY += x * y;
            }
            double denominator = n * sumXX - sumX * sumX;
            if (Math.Abs(denominator) >= 1e-10)
            {
                float referenceA = (float)((n * sumXY - sumX * sumY) / denominator);
                float referenceB = (float)((sumY - referenceA * sumX) / n);
                if (!float.IsFinite(referenceA) || !float.IsFinite(referenceB) ||
                    calibration.CalibrationPoints.Any(p => Math.Abs(
                        AndroidDepth(a, b, p.EncoderPos) - AndroidDepth(referenceA, referenceB, p.EncoderPos)) > 0.5f))
                    throw Invalid("安卓 Float 重算拟合与本机系数偏差超过 0.5 mm；编码器基数过大或点距过小，无法兼容导出。请保留本机配置并重新安排标定位置。");
            }
        }
        var positions = calibration.CalibrationPoints.Select(p => p.EncoderPos).ToList();
        if (calibration.LimitsSet) positions.AddRange([calibration.LimitMin, calibration.LimitMax]);
        if (positions.Count == 0) positions.Add(0);
        if (positions.Any(position => !float.IsFinite(AndroidDepth(a, b, position)) || Math.Abs(
            AndroidDepth(a, b, position) - CalibrationMath.DepthAt(position, calibration)) > 0.5))
            throw Invalid("安卓 Float 保存后深度偏差超过 0.5 mm；编码器基数过大，无法兼容导出。请保留本机配置并重新安排标定位置。");
    }

    private static float AndroidDepth(float a, float b, int position)
    {
        float product = a * (float)position;
        return product + b;
    }

    private static JsonElement Required(JsonElement value, string name) =>
        value.TryGetProperty(name, out var property) ? property : throw Invalid($"缺少字段 {name}。");
    private static string String(JsonElement value, string name) =>
        Required(value, name).GetString() ?? throw Invalid($"字段 {name} 不能为空。");
    private static string? OptionalString(JsonElement value, string name) =>
        value.TryGetProperty(name, out var property) && property.ValueKind != JsonValueKind.Null ? property.GetString() : null;
    private static int Integer(JsonElement value, string name) =>
        Required(value, name).TryGetInt32(out int result) ? result : throw Invalid($"字段 {name} 必须为 32 位整数。");
    private static int? OptionalInteger(JsonElement value, string name) =>
        value.TryGetProperty(name, out var property) && property.ValueKind != JsonValueKind.Null
            ? property.TryGetInt32(out int result) ? result : throw Invalid($"字段 {name} 必须为 32 位整数。") : null;
    private static double Number(JsonElement value, string name) =>
        Required(value, name).TryGetDouble(out double result) && double.IsFinite(result)
            ? result : throw Invalid($"字段 {name} 必须为有限数值。");
    private static double? OptionalNumber(JsonElement value, string name) =>
        value.TryGetProperty(name, out var property) && property.ValueKind != JsonValueKind.Null ? Number(value, name) : null;
    private static bool Boolean(JsonElement value, string name) => Required(value, name).GetBoolean();
    private static JsonElement? OptionalArray(JsonElement value, string name)
    {
        if (!value.TryGetProperty(name, out var property) || property.ValueKind == JsonValueKind.Null) return null;
        return property.ValueKind == JsonValueKind.Array ? property : throw Invalid($"字段 {name} 必须为数组。");
    }
}
