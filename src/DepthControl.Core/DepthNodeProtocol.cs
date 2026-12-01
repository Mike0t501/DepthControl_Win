using System.Buffers.Binary;

namespace DepthControl.Core;

/// <summary>DEPTH_NODE_ICD v1.0. This dingo parameter protocol is not CANopen SDO.</summary>
public static class DepthNodeProtocol
{
    public const int FactoryBase = 0x6C0;
    public const byte IcdVersion = 0x10;
    public const ushort ChannelIndex = 0x2300;
    public sealed record Status(double? LatestMv, double? MeanMv, double SpanMv, byte CfgCrc, byte Flags, byte Sequence);
    public sealed record Info(byte IcdVersion, byte FirmwareRevision, ushort UptimeSeconds,
        ushort VddaMv, sbyte TemperatureC, byte TxDrop);
    public sealed record Reply(byte Command, ushort Index, byte SubIndex, uint Value);

    public static int AssignedBase(int rowIndex) => rowIndex is >= 0 and < 8
        ? 0x680 + rowIndex * 8 : throw new ArgumentOutOfRangeException(nameof(rowIndex));
    public static bool IsValidBase(int baseId) => baseId is >= 0x680 and <= FactoryBase && (baseId & 7) == 0;
    public static bool IsNodeFrame(CanFrame frame) => !frame.Extended && !frame.Remote &&
        frame.Id is >= 0x680 and <= 0x6C7 && frame.Data.Length == 8;
    public static int BaseOf(uint canId) => (int)canId & ~7;

    public static CanFrame Read(int baseId, ushort index, byte subIndex) => Request(baseId, 1, index, subIndex, 0);
    public static CanFrame Write(int baseId, ushort index, byte subIndex, uint value) => Request(baseId, 2, index, subIndex, value);
    public static CanFrame Burn(int baseId) => Request(baseId, 30, 0x0301, 8, 0);
    public static CanFrame Version(int baseId) => Request(baseId, 31, 0, 0, 0);
    public static uint FloatWord(float value) => BitConverter.SingleToUInt32Bits(value);
    public static float WordFloat(uint value) => BitConverter.UInt32BitsToSingle(value);

    public static Status ParseStatus(ReadOnlySpan<byte> data)
    {
        RequireLength(data);
        return new Status(DecodeMv(BinaryPrimitives.ReadUInt16LittleEndian(data)),
            DecodeMv(BinaryPrimitives.ReadUInt16LittleEndian(data[2..])), data[4] * 2,
            data[5], data[6], data[7]);
    }
    public static Info ParseInfo(ReadOnlySpan<byte> data)
    {
        RequireLength(data);
        return new Info(data[0], data[1], BinaryPrimitives.ReadUInt16LittleEndian(data[2..]),
            BinaryPrimitives.ReadUInt16LittleEndian(data[4..]), unchecked((sbyte)data[6]), data[7]);
    }
    public static Reply? ParseReply(ReadOnlySpan<byte> data) => data.Length != 8 ||
        data[0] is not (1 or 2 or 5 or 30 or 31) ? null : new Reply(data[0],
            BinaryPrimitives.ReadUInt16LittleEndian(data[1..]), data[3], BinaryPrimitives.ReadUInt32LittleEndian(data[4..]));
    public static string ParseVersion(uint word)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, word);
        return $"{bytes[0]}.{bytes[1]}.{(bytes[2] << 8) | bytes[3]}";
    }
    public static int ActualReportPeriod(uint requested) => Math.Clamp((int)((requested + 5) / 10), 1, 100) * 10;
    public static byte FilterCrc(IEnumerable<uint> words)
    {
        byte crc = 0;
        foreach (var word in words)
            for (var i = 0; i < 4; i++)
            {
                crc ^= (byte)(word >> (8 * i));
                for (var bit = 0; bit < 8; bit++) crc = (byte)((crc << 1) ^ ((crc & 0x80) != 0 ? 7 : 0));
            }
        return crc;
    }

    public static void ValidateChannelWrite(byte sub, uint word)
    {
        var f = WordFloat(word);
        var valid = sub switch
        {
            9 => word is >= 10 and <= 1000,
            11 => word <= 3600,
            12 or 13 or 14 or 15 => word <= 5000,
            16 => float.IsFinite(f) && f is >= 0.9f and <= 1.1f,
            17 => float.IsFinite(f) && f is >= -100f and <= 100f,
            _ => false
        };
        if (!valid) throw new ArgumentOutOfRangeException(nameof(word), $"参数 {sub} 不可写或超出范围");
    }

    private static CanFrame Request(int baseId, byte cmd, ushort index, byte sub, uint value)
    {
        if (!IsValidBase(baseId)) throw new ArgumentOutOfRangeException(nameof(baseId));
        var data = new byte[8];
        data[0] = cmd;
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(1), index);
        data[3] = sub;
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), value);
        return new CanFrame((uint)(baseId + 1), data);
    }
    private static double? DecodeMv(ushort word) => word == ushort.MaxValue ? null : word / 10d;
    private static void RequireLength(ReadOnlySpan<byte> data)
    {
        if (data.Length != 8) throw new ArgumentException("检测节点帧必须为8字节", nameof(data));
    }
}
