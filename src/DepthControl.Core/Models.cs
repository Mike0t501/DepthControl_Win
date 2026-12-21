namespace DepthControl.Core;

public enum CalibrationMode { Direct, Indirect }
public enum PositionTriggerMode { AndroidCompatible, Bit4Edge }
public sealed record CalibrationPoint(int EncoderPos, double DepthMm);
public sealed record IndirectPoint(double DepthMm, int? EncoderPos = null);

public sealed record ServoCalibration
{
    public int MotorIndex { get; init; }
    public int NodeId { get; init; } = 11;
    public bool Enabled { get; init; } = true;
    public string Label { get; init; } = "";
    public int LimitMin { get; init; }
    public int LimitMax { get; init; }
    public bool LimitsSet { get; init; }
    public CalibrationMode Mode { get; init; }
    public List<CalibrationPoint> CalibrationPoints { get; init; } = [];
    public List<IndirectPoint> IndirectPoints { get; init; } = [new(20), new(40), new(60), new(80), new(100)];
    public double FitA { get; init; }
    public double FitB { get; init; }
    public bool FitValid { get; init; }
}

public sealed record AppSettings
{
    public int SchemaVersion { get; init; } = 1;
    public uint DeviceIndex { get; init; }
    public uint Channel { get; init; }
    public int Bitrate { get; init; } = 500_000;
    public int JogSpeed { get; init; } = 2000;
    public int PositionSpeed { get; init; } = 500;
    public int Acceleration { get; init; } = 10_000;
    public PositionTriggerMode TriggerMode { get; init; } = PositionTriggerMode.Bit4Edge;
    public List<ServoCalibration> Motors { get; init; } = Enumerable.Range(0, 8)
        .Select(i => new ServoCalibration { MotorIndex = i, NodeId = 11 + i, Enabled = i == 0 }).ToList();
}

public sealed record CanConnectionOptions(uint DeviceIndex = 0, uint Channel = 0, int Bitrate = 500_000, bool ListenOnly = false);
public sealed record CanFrame(uint Id, byte[] Data, long TimestampMs = 0, bool Extended = false, bool Remote = false);
public sealed record CanLogEntry(DateTimeOffset Time, string Direction, uint Id, byte[] Data, string Message = "");
// LastHeardMs is the last valid CANopen heartbeat only; PositionAtMs is the last TPDO1.
public sealed record ServoSnapshot(int MotorIndex, int NodeId, bool Online = false, int? Position = null,
    double? DepthMm = null, ushort StatusWord = 0, long LastHeardMs = 0, long PositionAtMs = 0,
    string CommandStatus = "未下发");

public interface ICanTransport : IAsyncDisposable
{
    bool IsConnected { get; }
    // Unknown backends are treated as physical equipment.
    bool IsSimulation => false;
    event Action<CanFrame>? FrameReceived;
    event Action<string>? Faulted;
    Task ConnectAsync(CanConnectionOptions options, CancellationToken cancellationToken = default);
    Task SendAsync(CanFrame frame, CancellationToken cancellationToken = default);
    Task DisconnectAsync(CancellationToken cancellationToken = default);
}
