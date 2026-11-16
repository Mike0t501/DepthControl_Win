namespace DepthControl.Core;

[Flags]
public enum DepthNodeFlags : byte
{
    Fault = 1, Saturated = 2, LowStop = 4, HighStop = 8, Settling = 16,
    Research = 32, ConfigurationDirty = 64, Overrun = 128
}

/// <summary>Voltages are sensor terminal voltages in mV, not sowing depth.</summary>
public sealed record DepthNodeSnapshot(int BaseId)
{
    public bool Online { get; init; }
    public double? LatestMv { get; init; }
    public double? MeanMv { get; init; }
    public double? SpanMv { get; init; }
    public byte Flags { get; init; }
    public byte Sequence { get; init; }
    public byte? CfgCrc { get; init; }
    public long LastStatusMs { get; init; }
    public long LastActivityMs { get; init; }
    public bool VersionCompatible { get; init; } = true;
    public byte? IcdVersion { get; init; }
    public byte? FirmwareRevision { get; init; }
    public ushort? UptimeSeconds { get; init; }
    public ushort? VddaMv { get; init; }
    public sbyte? TemperatureC { get; init; }
    public byte? TxDrop { get; init; }
    public long LostFrames { get; init; }
    public int? ReportPeriodMs { get; init; }
    public string? ConfigError { get; init; }
}

public sealed record DepthVoltageSample(long TimestampMs, double? LatestMv, double? MeanMv, bool BreakBefore = false);

public sealed record DepthNodeParameterSet(IReadOnlyDictionary<byte, uint> Channel,
    IReadOnlyDictionary<byte, uint> Device, string Version, IReadOnlyList<string> Errors);

/// <summary>A base write may have succeeded even when later verification or Flash saving failed.</summary>
public sealed class DepthNodeProvisionException(string message, int actualBaseId, Exception innerException)
    : InvalidOperationException(message, innerException)
{
    public int ActualBaseId { get; } = actualBaseId;
}
