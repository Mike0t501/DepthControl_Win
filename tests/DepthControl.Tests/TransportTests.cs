using System.Collections.Concurrent;
using System.Buffers.Binary;
using DepthControl.Can;
using DepthControl.Core;
using Xunit;

namespace DepthControl.Tests;

public sealed class TransportTests
{
    [Fact]
    public void NativeLayoutMatchesOfficialHeader()
    {
        GcanNativeAbi.Validate();
        Assert.Equal(24, GcanNativeAbi.CanObjectSize);
        Assert.Equal(16, GcanNativeAbi.InitConfigSize);
        Assert.Equal(80, GcanNativeAbi.BoardInfoSize);
        Assert.Equal(((byte)0, (byte)0x1C), GcanTransport.BitTiming(500_000));
        Assert.Equal(((byte)0, (byte)0x14), GcanTransport.BitTiming(1_000_000));
    }

    [Fact]
    public async Task SimulationSupportsSdoAcknowledgementsAndSilent6084()
    {
        await using var transport = new SimulatedCanTransport();
        var frames = new ConcurrentQueue<CanFrame>();
        transport.FrameReceived += frames.Enqueue;
        await transport.ConnectAsync(new());
        await transport.SendAsync(Write(11, 0x6060, 3, 1));
        Assert.Contains(frames, f => f.Id == 0x58B && f.Data[0] == 0x60 && f.Data[1] == 0x60);
        frames.Clear();
        await transport.SendAsync(Write(11, 0x6084, 10_000));
        Assert.DoesNotContain(frames, f => f.Id == 0x58B && f.Data[1] == 0x84);
        await transport.SendAsync(Read(11, 0x6060));
        Assert.Contains(frames, f => f.Id == 0x58B && f.Data[0] == 0x4F && f.Data[4] == 3);
        await transport.SendAsync(Read(11, 0xFFFF));
        Assert.Contains(frames, f => f.Id == 0x58B && f.Data[0] == 0x80);
    }

    [Fact]
    public async Task SimulationMovesOverTimeAndProducesFeedback()
    {
        await using var transport = new SimulatedCanTransport();
        var frames = new ConcurrentQueue<CanFrame>();
        transport.FrameReceived += frames.Enqueue;
        await transport.ConnectAsync(new());
        await transport.SendAsync(new CanFrame(0, [1, 11]));
        await transport.SendAsync(Write(11, 0x6081, 60));
        await transport.SendAsync(Write(11, 0x607A, 100_000));
        await transport.SendAsync(Write(11, 0x6040, 0x002F, 2));
        await transport.SendAsync(Write(11, 0x6040, 0x003F, 2));
        Assert.Equal(0, transport.ReadNodePosition(11));
        await Task.Delay(180);
        Assert.InRange(transport.ReadNodePosition(11), 1, 99_999);
        Assert.Contains(frames, f => f.Id == 0x18B && f.Data.Length == 6);
        Assert.Contains(frames, f => f.Id == 0x38B && f.Data.Length == 8);
        await transport.SendAsync(Write(11, 0x6040, 0x010F, 2));
        await Task.Delay(100);
        var stopped = transport.ReadNodePosition(11);
        await Task.Delay(100);
        Assert.Equal(stopped, transport.ReadNodePosition(11));
    }

    [Fact]
    public async Task SimulationRequiresABit4EdgeInsteadOfAcceptingTheLegacy002FTrigger()
    {
        await using var transport = new SimulatedCanTransport();
        await transport.ConnectAsync(new());
        await transport.SendAsync(new CanFrame(0, [1, 11]));
        await transport.SendAsync(Write(11, 0x6081, 30));
        await transport.SendAsync(Write(11, 0x607A, 10_000));
        await transport.SendAsync(Write(11, 0x6040, 0x000F, 2));
        await transport.SendAsync(Write(11, 0x6040, 0x002F, 2));
        await Task.Delay(180);
        Assert.Equal(0, transport.ReadNodePosition(11));
        await transport.SendAsync(Write(11, 0x6040, 0x003F, 2));
        await Task.Delay(180);
        Assert.InRange(transport.ReadNodePosition(11), 1, 9_999);
        await transport.SendAsync(Write(11, 0x6040, 0x010F, 2));
    }

    [Theory]
    [InlineData(0x000B)]
    [InlineData(0x0006)]
    [InlineData(0x0007)]
    public async Task SimulationKeepsVelocityMotionAfterAcknowledgedStopWordsButHaltBrakes(int controlword)
    {
        await using var transport = new SimulatedCanTransport();
        var frames = new ConcurrentQueue<CanFrame>();
        transport.FrameReceived += frames.Enqueue;
        await transport.ConnectAsync(new());
        await transport.SendAsync(new CanFrame(0, [1, 11]));
        await transport.SendAsync(Write(11, 0x6060, 3, 1));
        await transport.SendAsync(Write(11, 0x60FF, 30));
        await transport.SendAsync(Write(11, 0x6040, 0x000F, 2));
        await Task.Delay(150);
        var beforeWord = transport.ReadNodePosition(11);
        frames.Clear();
        await transport.SendAsync(Write(11, 0x6040, controlword, 2));
        Assert.Contains(frames, f => f.Id == 0x58B && f.Data[0] == 0x60 && f.Data[1] == 0x40 && f.Data[2] == 0x60);
        await Task.Delay(160);
        Assert.True(transport.ReadNodePosition(11) > beforeWord + 100,
            "An ACK for 000B/0006/0007 must not falsely make the simulator stop this field firmware");
        await transport.SendAsync(Write(11, 0x6040, 0x010F, 2));
        await Task.Delay(120);
        var halted = transport.ReadNodePosition(11);
        await Task.Delay(120);
        Assert.Equal(halted, transport.ReadNodePosition(11));
        await transport.SendAsync(Write(11, 0x6040, controlword, 2));
        await Task.Delay(140);
        Assert.True(transport.ReadNodePosition(11) > halted + 100,
            "Clearing Halt without clearing the old velocity target can resume motion");
        await transport.SendAsync(Write(11, 0x60FF, 0));
        await transport.SendAsync(Write(11, 0x6060, 3, 1));
        await transport.SendAsync(Write(11, 0x6040, 0x0006, 2));
        await Task.Delay(120);
        var zeroed = transport.ReadNodePosition(11);
        await Task.Delay(120);
        Assert.Equal(zeroed, transport.ReadNodePosition(11));
        if (controlword == 6)
        {
            frames.Clear();
            await transport.SendAsync(Read(11, 0x6041));
            Assert.Contains(frames, f => f.Id == 0x58B && f.Data[0] == 0x4B
                && BinaryPrimitives.ReadUInt16LittleEndian(f.Data.AsSpan(4)) == 0x0434);
        }
    }

    [Theory]
    [InlineData(30)]
    [InlineData(-30)]
    public async Task SimulationUsesTenthsOfRpmForSdoVelocityButWholeRpmForTpdo3(int rpm)
    {
        await using var transport = new SimulatedCanTransport();
        var frames = new ConcurrentQueue<CanFrame>();
        transport.FrameReceived += frames.Enqueue;
        await transport.ConnectAsync(new());
        await transport.SendAsync(new CanFrame(0, [1, 11]));
        await transport.SendAsync(Write(11, 0x6060, 3, 1));
        await transport.SendAsync(Write(11, 0x60FF, rpm));
        await transport.SendAsync(Write(11, 0x6040, 0x000F, 2));
        await Task.Delay(240);
        await transport.SendAsync(Read(11, 0x606C));
        var sdo = frames.Last(f => f.Id == 0x58B && f.Data[1] == 0x6C && f.Data[2] == 0x60);
        var tpdo = frames.Last(f => f.Id == 0x38B);
        Assert.Equal(0x4B, sdo.Data[0]);
        Assert.Equal(8, tpdo.Data.Length);
        var sdoValue = BinaryPrimitives.ReadInt16LittleEndian(sdo.Data.AsSpan(4));
        var pdoValue = BinaryPrimitives.ReadInt32LittleEndian(tpdo.Data.AsSpan(4));
        Assert.Equal(rpm * 10, sdoValue);
        Assert.Equal(rpm, pdoValue);
        Assert.Equal(sdoValue, pdoValue * 10);
        await transport.SendAsync(Write(11, 0x6040, 0x010F, 2));
    }

    [Fact]
    public async Task OfflineAndUsbDisconnectPreventFreshCommands()
    {
        await using var transport = new SimulatedCanTransport();
        var frames = new ConcurrentQueue<CanFrame>();
        transport.FrameReceived += frames.Enqueue;
        await transport.ConnectAsync(new());
        transport.SetNodeOnline(11, false);
        await transport.SendAsync(Read(11, 0x6064));
        Assert.DoesNotContain(frames, f => f.Id == 0x58B);
        string? failure = null;
        transport.Faulted += reason => failure = reason;
        transport.InjectDisconnect("USB lost");
        Assert.False(transport.IsConnected);
        Assert.Equal("USB lost", failure);
        await Assert.ThrowsAsync<IOException>(() => transport.SendAsync(Read(12, 0x6064)));
        await transport.ConnectAsync(new());
        Assert.True(transport.IsConnected);
        Assert.Equal(0, transport.ReadNodePosition(12));
    }

    [Fact]
    public async Task ListenOnlyAndInvalidFrameAreRejected()
    {
        await using var transport = new SimulatedCanTransport();
        await transport.ConnectAsync(new(ListenOnly: true));
        await Assert.ThrowsAsync<InvalidOperationException>(() => transport.SendAsync(Read(11, 0x6064)));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => transport.SendAsync(new CanFrame(0x800, [])));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => transport.SendAsync(new CanFrame(1, new byte[9])));
    }

    private static CanFrame Read(int node, ushort index) => new((uint)(0x600 + node), [0x40, (byte)index, (byte)(index >> 8), 0, 0, 0, 0, 0]);
    private static CanFrame Write(int node, ushort index, int value, int size = 4)
    {
        byte[] data = [size == 1 ? (byte)0x2F : size == 2 ? (byte)0x2B : (byte)0x23, (byte)index, (byte)(index >> 8), 0, 0, 0, 0, 0];
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4), value);
        return new CanFrame((uint)(0x600 + node), data);
    }
}
