using System.Buffers.Binary;

namespace DepthControl.Core;

/// <summary>CANopen payloads only. USB-CAN transports send native CAN frames, without UART envelopes.</summary>
public static class CanOpenProtocol
{
    public sealed record SdoResponse(int NodeId, ushort Index, byte SubIndex, byte Command,
        uint Value, int DataLength, bool IsAbort);

    public static CanFrame Write(int nodeId, ushort index, int length, long value, byte subIndex = 0)
    {
        ValidateNode(nodeId);
        byte command = length switch { 1 => 0x2F, 2 => 0x2B, 4 => 0x23,
            _ => throw new ArgumentOutOfRangeException(nameof(length), "SDO 数据长度只能为 1、2 或 4") };
        var data = new byte[8];
        data[0] = command;
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(1), index);
        data[3] = subIndex;
        for (var i = 0; i < length; i++) data[4 + i] = (byte)(value >> (8 * i));
        return new CanFrame((uint)(0x600 + nodeId), data);
    }

    public static CanFrame Read(int nodeId, ushort index, byte subIndex = 0)
    {
        ValidateNode(nodeId);
        var data = new byte[8];
        data[0] = 0x40;
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(1), index);
        data[3] = subIndex;
        return new CanFrame((uint)(0x600 + nodeId), data);
    }

    public static CanFrame StartNode(int nodeId)
    {
        ValidateNode(nodeId);
        return new CanFrame(0, [1, (byte)nodeId]);
    }

    public static bool TryParseSdo(CanFrame frame, out SdoResponse? response)
    {
        response = null;
        if (frame.Extended || frame.Remote || frame.Id is < 0x581 or > 0x5FF || frame.Data.Length != 8)
            return false;
        var data = frame.Data;
        var length = data[0] switch { 0x60 => 0, 0x4F => 1, 0x4B => 2, 0x47 => 3,
            0x43 => 4, 0x80 => 4, _ => -1 };
        if (length < 0) return false;
        uint value = 0;
        for (var i = 0; i < length; i++) value |= (uint)data[4 + i] << (8 * i);
        response = new SdoResponse((int)frame.Id - 0x580,
            BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(1)), data[3], data[0], value,
            length, data[0] == 0x80);
        return true;
    }

    public static bool TryParseTpdo1(CanFrame frame, out int nodeId, out int position, out ushort statusWord)
    {
        nodeId = position = statusWord = 0;
        if (frame.Extended || frame.Remote || frame.Id is < 0x181 or > 0x1FF || frame.Data.Length is < 6 or > 8)
            return false;
        nodeId = (int)frame.Id - 0x180;
        position = BinaryPrimitives.ReadInt32LittleEndian(frame.Data);
        statusWord = BinaryPrimitives.ReadUInt16LittleEndian(frame.Data.AsSpan(4));
        return true;
    }

    public static IReadOnlyList<CanFrame> PositionSequence(int nodeId, int pulse, AppSettings settings)
    {
        var result = new List<CanFrame>
        {
            Write(nodeId, 0x6083, 4, settings.Acceleration),
            Write(nodeId, 0x6084, 4, settings.Acceleration),
            Write(nodeId, 0x6060, 1, 1),
            Write(nodeId, 0x6081, 4, settings.PositionSpeed),
            Write(nodeId, 0x607A, 4, pulse)
        };
        if (settings.TriggerMode == PositionTriggerMode.Bit4Edge)
        {
            result.Add(Write(nodeId, 0x6040, 2, 0x002F));
            result.Add(Write(nodeId, 0x6040, 2, 0x003F));
        }
        else
        {
            result.Add(Write(nodeId, 0x6040, 2, 0x000F));
            result.Add(Write(nodeId, 0x6040, 2, 0x002F));
        }
        return result;
    }

    public static IReadOnlyList<CanFrame> InitializePositionSequence(int nodeId) =>
    [
        Write(nodeId, 0x6060, 1, 1),
        Write(nodeId, 0x6040, 2, 0x0006),
        Write(nodeId, 0x6040, 2, 0x0007),
        Write(nodeId, 0x6040, 2, 0x000F)
    ];

    public static IReadOnlyList<CanFrame> JogSequence(int nodeId, int signedSpeed, int acceleration) =>
    [
        Write(nodeId, 0x6083, 4, acceleration), Write(nodeId, 0x6084, 4, acceleration),
        Write(nodeId, 0x6040, 2, 0x0006), Write(nodeId, 0x6040, 2, 0x0007),
        Write(nodeId, 0x6060, 1, 3), Write(nodeId, 0x60FF, 4, signedSpeed),
        Write(nodeId, 0x6040, 2, 0x000F)
    ];

    private static void ValidateNode(int nodeId)
    {
        if (nodeId is < 1 or > 127) throw new ArgumentOutOfRangeException(nameof(nodeId));
    }
}
