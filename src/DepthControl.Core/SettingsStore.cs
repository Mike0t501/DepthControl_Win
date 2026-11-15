using System.Text.Json;
using System.Text.Json.Serialization;

namespace DepthControl.Core;

public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };
    private readonly object gate = new();
    public string DirectoryPath { get; }
    private string FilePath => Path.Combine(DirectoryPath, "config.json");

    public SettingsStore(string? directory = null)
    {
        DirectoryPath = Path.GetFullPath(directory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DepthControl"));
    }

    public AppSettings Load()
    {
        lock (gate)
        {
            if (!File.Exists(FilePath)) return new AppSettings();
            try
            {
                var json = File.ReadAllText(FilePath);
                using var document = JsonDocument.Parse(json);
                if (!document.RootElement.TryGetProperty("schemaVersion", out var version) ||
                    !version.TryGetInt32(out int schema) || schema != 1)
                    throw new InvalidDataException("配置文件版本缺失或不受支持。");
                var settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions)
                    ?? throw new InvalidDataException("配置文件为空。");
                Validate(settings);
                return settings;
            }
            catch (Exception exception) when (exception is JsonException or ArgumentException or InvalidDataException or InvalidOperationException)
            {
                string backup = Path.Combine(DirectoryPath,
                    $"config.corrupt-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}.json");
                try { File.Copy(FilePath, backup, overwrite: false); }
                catch (Exception backupError) when (backupError is IOException or UnauthorizedAccessException)
                {
                    throw new InvalidDataException($"配置文件无法读取：{exception.Message} 原文件保留在 {FilePath}；备份失败：{backupError.Message}", exception);
                }
                throw new InvalidDataException($"配置文件无效：{exception.Message} 原文件未修改，已备份到 {backup}。请修复或明确重置配置。", exception);
            }
        }
    }

    public void Save(AppSettings settings)
    {
        Validate(settings);
        lock (gate)
        {
            Directory.CreateDirectory(DirectoryPath);
            string temporary = Path.Combine(DirectoryPath, $".config-{Guid.NewGuid():N}.tmp");
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 4096, FileOptions.WriteThrough))
                {
                    JsonSerializer.Serialize(stream, settings, JsonOptions);
                    stream.Flush(flushToDisk: true);
                }
                if (File.Exists(FilePath)) File.Replace(temporary, FilePath, null);
                else File.Move(temporary, FilePath);
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }
    }

    private static void Validate(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.SchemaVersion != 1) throw new ArgumentException("仅支持配置版本 1。", nameof(settings));
        if (settings.DeviceIndex > 31) throw new ArgumentException("设备索引必须为 0–31。", nameof(settings));
        if (settings.Channel > 1) throw new ArgumentException("USB-CAN 通道必须为 0 或 1。", nameof(settings));
        if (settings.Bitrate is not (125_000 or 250_000 or 500_000 or 1_000_000))
            throw new ArgumentException("CAN 波特率必须为 125、250、500 kbit/s 或 1 Mbit/s。", nameof(settings));
        if (settings.JogSpeed is < 1 or > 3000 || settings.PositionSpeed is < 1 or > 3000)
            throw new ArgumentException("点动速度和定位速度必须在 1–3000 RPM 范围内。", nameof(settings));
        if (settings.Acceleration is < 1000 or > 60000)
            throw new ArgumentException("加速度必须在 1000–60000 RPM/s 范围内。", nameof(settings));
        if (!Enum.IsDefined(settings.TriggerMode)) throw new ArgumentException("位置触发模式无效。", nameof(settings));
        if (settings.Motors is null || settings.Motors.Count != 8)
            throw new ArgumentException("电脑界面配置必须包含完整的 8 路电机，可用启用开关停用不使用的行。", nameof(settings));
        foreach (var calibration in settings.Motors) CalibrationMath.ValidateCalibration(calibration);
        if (settings.Motors.Where((motor, index) => motor.MotorIndex != index).Any())
            throw new ArgumentException("配置电机必须按第 1–8 路顺序保存（motorIndex 为 0–7）。", nameof(settings));
        if (settings.Motors.Select(m => m.NodeId).Distinct().Count() != settings.Motors.Count)
            throw new ArgumentException("CANopen 节点 ID 不能重复。", nameof(settings));
    }
}
