using System.Buffers.Binary;
using DepthControl.Core;

namespace DepthControl.Tests;

public sealed class ProtocolTests
{
    [Fact]
    public void NativeSdoUsesLittleEndianAndSignedTwosComplement()
    {
        var frame = CanOpenProtocol.Write(11, 0x607A, 4, -123456);
        Assert.Equal(0x60Bu, frame.Id);
        Assert.Equal(new byte[] { 0x23, 0x7A, 0x60, 0, 0xC0, 0x1D, 0xFE, 0xFF }, frame.Data);
        Assert.Equal(new byte[] { 0x2B, 0x40, 0x60, 0, 0x0B, 0, 0, 0 }, CanOpenProtocol.Write(18, 0x6040, 2, 11).Data);
        Assert.Equal(new byte[] { 0x2F, 0x60, 0x60, 0, 3, 0, 0, 0 }, CanOpenProtocol.Write(11, 0x6060, 1, 3).Data);
        Assert.Equal(new byte[] { 0x40, 0x64, 0x60, 0, 0, 0, 0, 0 }, CanOpenProtocol.Read(11, 0x6064).Data);
    }

    [Fact]
    public void PositionTriggerIsAnExplicitChoiceAndKeepsProductionOrder()
    {
        var settings = new AppSettings();
        var frames = CanOpenProtocol.PositionSequence(11, -1000, settings);
        Assert.Equal(new ushort[] { 0x6083, 0x6084, 0x6060, 0x6081, 0x607A, 0x6040, 0x6040 }, frames.Select(Index));
        Assert.Equal(PositionTriggerMode.Bit4Edge, settings.TriggerMode);
        Assert.Equal(0x002Fu, Value(frames[^2]));
        Assert.Equal(0x003Fu, Value(frames[^1]));
        var compatibility = CanOpenProtocol.PositionSequence(11, -1000, settings with { TriggerMode = PositionTriggerMode.AndroidCompatible });
        Assert.Equal(0x000Fu, Value(compatibility[^2]));
        Assert.Equal(0x002Fu, Value(compatibility[^1]));
        Assert.Equal(500u, Value(frames[3]));
        Assert.Equal(10000u, Value(frames[0]));
    }

    [Fact]
    public void JogEnablesOnlyAfterVelocityAndModeAreWritten()
    {
        var frames = CanOpenProtocol.JogSequence(11, -2000, 10000);
        Assert.Equal(new ushort[] { 0x6083, 0x6084, 0x6040, 0x6040, 0x6060, 0x60FF, 0x6040 }, frames.Select(Index));
        Assert.Equal(6u, Value(frames[2]));
        Assert.Equal(7u, Value(frames[3]));
        Assert.Equal(3u, Value(frames[4]));
        Assert.Equal(-2000, unchecked((int)Value(frames[5])));
        Assert.Equal(15u, Value(frames[^1]));
    }

    [Fact]
    public void ColdPositionInitializationWalksDs402BeforeEnable()
    {
        var frames = CanOpenProtocol.InitializePositionSequence(11);
        Assert.Equal(new ushort[] { 0x6060, 0x6040, 0x6040, 0x6040 }, frames.Select(Index));
        Assert.Equal(new uint[] { 1, 6, 7, 15 }, frames.Select(Value));
        Assert.DoesNotContain(frames, f => Index(f) == 0x607A);
    }

    [Fact]
    public void DecodeSignedFeedbackRejectsMalformedAndExtendedFrames()
    {
        var payload = new byte[6];
        BinaryPrimitives.WriteInt32LittleEndian(payload, -9570507);
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(4), 0x0437);
        var frame = new CanFrame(0x18B, payload);
        Assert.True(CanOpenProtocol.TryParseTpdo1(frame, out var node, out var position, out var status));
        Assert.Equal(11, node);
        Assert.Equal(-9570507, position);
        Assert.Equal(0x0437, status);
        Assert.False(CanOpenProtocol.TryParseTpdo1(frame with { Data = [1, 2, 3, 4, 5] }, out _, out _, out _));
        Assert.False(CanOpenProtocol.TryParseTpdo1(frame with { Extended = true }, out _, out _, out _));
        Assert.True(CanOpenProtocol.TryParseSdo(new CanFrame(0x58B, [0x80, 0x7A, 0x60, 0, 0, 0, 2, 6]), out var response));
        Assert.True(response!.IsAbort);
        Assert.Equal(0x06020000u, response.Value);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(128)]
    public void NmtNeverAllowsBroadcastOrInvalidNode(int node) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => CanOpenProtocol.StartNode(node));

    internal static ushort Index(CanFrame frame) => BinaryPrimitives.ReadUInt16LittleEndian(frame.Data.AsSpan(1));
    internal static uint Value(CanFrame frame) => BinaryPrimitives.ReadUInt32LittleEndian(frame.Data.AsSpan(4));
}
