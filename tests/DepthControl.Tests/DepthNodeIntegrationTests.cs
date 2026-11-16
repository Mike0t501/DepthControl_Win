using System.Buffers.Binary;
using System.Collections.Concurrent;
using DepthControl.Can;
using DepthControl.Core;

namespace DepthControl.Tests;

public sealed class DepthNodeIntegrationTests
{
    [Fact]
    public async Task SharedServoConnectionMonitorsEightBoardsWithoutEnablingMotionOrSendingConfiguration()
    {
        var transport = new SimulatedCanTransport();
        await using var controller = new ServoController(transport, ServoSettings());
        using var monitor = new DepthNodeService(transport);
        await controller.StartAsync(new());
        monitor.StartSession();
        await Until(() => monitor.Snapshots.Count(s => s.Online) == 8 && controller.Snapshots[0].Online);

        Assert.False(controller.MasterEnabled);
        Assert.False(monitor.Snapshots.Single(s => s.BaseId == DepthNodeProtocol.FactoryBase).Online);
        Assert.All(monitor.Snapshots.Where(s => s.Online), s =>
        {
            Assert.InRange(s.LatestMv!.Value, 2000, 3200);
            Assert.InRange(s.MeanMv!.Value, 2000, 3200);
            Assert.Equal((byte)0xD1, s.CfgCrc);
            Assert.NotEmpty(monitor.GetRecentSamples(s.BaseId));
        });
        Assert.DoesNotContain(transport.SentFrames, f => f.Id is >= 0x680 and <= 0x6C7);

        await controller.SetMasterEnabledAsync(true);
        var parameters = await monitor.ReadParametersAsync(0x680);
        Assert.Empty(parameters.Errors);
        Assert.Equal("0.5.8", parameters.Version);
        Assert.Equal(18, parameters.Channel.Count);
        Assert.Equal((uint)0x680, parameters.Device[0]);
        Assert.Equal(1u, parameters.Device[1]);
        Assert.Equal(0u, parameters.Device[3]);
        Assert.True(controller.MasterEnabled);
        Assert.DoesNotContain(transport.SentFrames, f => IsServoWrite(f, 0x607A));
    }

    [Fact]
    public async Task ParametersAreReadBackAndVirtualFlashSurvivesRebootButUnsavedChangesDoNot()
    {
        await using var transport = new SimulatedCanTransport();
        using var monitor = new DepthNodeService(transport);
        await transport.ConnectAsync(new());
        monitor.StartSession();
        await Until(() => Snapshot(monitor, 0x680).Online);

        await monitor.WriteParametersAsync(0x680, new Dictionary<byte, uint>
        {
            [9] = 24, [12] = 500, [13] = 4400, [14] = 150, [15] = 4700,
            [16] = DepthNodeProtocol.FloatWord(1.01f), [17] = DepthNodeProtocol.FloatWord(-2.5f)
        });
        var readback = await monitor.ReadParametersAsync(0x680);
        Assert.Equal(24u, readback.Channel[9]);
        Assert.Equal(20, Snapshot(monitor, 0x680).ReportPeriodMs);
        Assert.Equal(DepthNodeProtocol.FloatWord(1.01f), readback.Channel[16]);
        await Until(() => (Snapshot(monitor, 0x680).Flags & (byte)DepthNodeFlags.ConfigurationDirty) != 0);

        await monitor.SaveFlashAsync(0x680);
        await Until(() => (Snapshot(monitor, 0x680).Flags & (byte)DepthNodeFlags.ConfigurationDirty) == 0);
        await monitor.WriteParametersAsync(0x680, new Dictionary<byte, uint> { [9] = 100 });
        transport.RebootDepthNode(0x680);
        var restored = await monitor.ReadParametersAsync(0x680);
        Assert.Equal(24u, restored.Channel[9]);
        Assert.Equal(0u, restored.Channel[10]);
        Assert.Equal(20, Snapshot(monitor, 0x680).ReportPeriodMs);
    }

    [Fact]
    public async Task ProvisioningReceivesAddressWriteReplyAtNewBaseAndSavesTheAddress()
    {
        await using var transport = new SimulatedCanTransport();
        transport.RemoveDepthNode(0x680);
        transport.AddDepthNode(DepthNodeProtocol.FactoryBase);
        using var monitor = new DepthNodeService(transport);
        var received = new ConcurrentQueue<CanFrame>();
        transport.FrameReceived += received.Enqueue;
        await transport.ConnectAsync(new());
        monitor.StartSession();
        await Until(() => Snapshot(monitor, DepthNodeProtocol.FactoryBase).Online);

        await monitor.ProvisionAsync(0);

        Assert.Contains(received, f => f.Id == 0x680 && f.Data.Length == 8 && f.Data[0] == 2 &&
            BinaryPrimitives.ReadUInt16LittleEndian(f.Data.AsSpan(1)) == 0 && f.Data[3] == 0 &&
            BinaryPrimitives.ReadUInt32LittleEndian(f.Data.AsSpan(4)) == 0x680);
        Assert.Contains(transport.SentFrames, f => f.Id == 0x681 && f.Data.SequenceEqual(new byte[] { 30, 1, 3, 8, 0, 0, 0, 0 }));
        Assert.False(Snapshot(monitor, DepthNodeProtocol.FactoryBase).Online);
        Assert.True(Snapshot(monitor, 0x680).VersionCompatible);
        transport.RebootDepthNode(0x680);
        Assert.Equal(0x680u, (await monitor.ReadParametersAsync(0x680)).Device[0]);
    }

    [Fact]
    public async Task MissingConfigurationReplyDoesNotDelayServoHalt()
    {
        var transport = new SimulatedCanTransport();
        await using var controller = new ServoController(transport, ServoSettings());
        using var monitor = new DepthNodeService(transport);
        await controller.StartAsync(new());
        monitor.StartSession();
        await Until(() => controller.Snapshots[0].Online && Snapshot(monitor, 0x680).Online);
        await controller.BeginCalibrationAsync(0);
        await controller.JogAsync(0, 1);
        transport.SetDepthNodeOnline(0x680, false);
        using var pendingCancellation = new CancellationTokenSource();
        var read = monitor.ReadParametersAsync(0x680, pendingCancellation.Token);
        await Until(() => transport.SentFrames.Any(f => f.Id == 0x681 && f.Data[0] == 1));
        var firstStopFrame = transport.SentFrames.Count;

        var stop = controller.StopAllAsync();
        await Until(() => transport.SentFrames.Skip(firstStopFrame).Any(IsHalt), 500);
        Assert.False(read.IsCompleted);
        await stop.WaitAsync(TimeSpan.FromSeconds(2));
        pendingCancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        Assert.False(controller.MasterEnabled);
        var position = transport.ReadNodePosition(11);
        await Task.Delay(100);
        Assert.Equal(position, transport.ReadNodePosition(11));
    }

    [Fact]
    public async Task InvalidInputAndOfflineBoardsDoNotMaskOtherRowsAndUsbDisconnectClearsLiveState()
    {
        await using var transport = new SimulatedCanTransport();
        using var monitor = new DepthNodeService(transport);
        await transport.ConnectAsync(new());
        monitor.StartSession();
        await Until(() => monitor.Snapshots.Count(s => s.Online) == 8);
        transport.SetDepthNodeInput(0x680, 0);
        await Until(() => (Snapshot(monitor, 0x680).Flags & (byte)DepthNodeFlags.Fault) != 0);
        Assert.Equal(0d, Snapshot(monitor, 0x680).MeanMv);
        transport.SetDepthNodeInput(0x680, null);
        await Until(() => Snapshot(monitor, 0x680).LatestMv is null && Snapshot(monitor, 0x680).MeanMv is null);
        Assert.True(Snapshot(monitor, 0x680).Online);
        Assert.NotNull(Snapshot(monitor, 0x688).MeanMv);
        await monitor.ReadParametersAsync(0x680); // Confirm the report period before applying its watchdog timeout.
        transport.SetDepthNodeOnline(0x680, false);
        await Until(() => !Snapshot(monitor, 0x680).Online, 2000);
        Assert.True(Snapshot(monitor, 0x688).Online);
        transport.InjectDisconnect();
        Assert.False(monitor.IsActive);
        Assert.All(monitor.Snapshots, s => Assert.False(s.Online));
    }

    [Fact]
    public async Task SimulatorRejectsUnsupportedFiltersAndInvalidBurnAndResetsResearchAfterReboot()
    {
        await using var transport = new SimulatedCanTransport();
        var received = new ConcurrentQueue<CanFrame>();
        transport.FrameReceived += received.Enqueue;
        await transport.ConnectAsync(new());
        await transport.SendAsync(DepthNodeProtocol.Write(0x680, 0x2300, 0, 9));
        Assert.DoesNotContain(received, f => f.Id == 0x680 && f.Data[0] == 2);
        await transport.SendAsync(DepthNodeProtocol.Read(0x680, 0x2300, 0));
        Assert.Contains(received, f => f.Id == 0x680 && f.Data[0] == 1 && BinaryPrimitives.ReadUInt32LittleEndian(f.Data.AsSpan(4)) == 1);
        await transport.SendAsync(new CanFrame(0x681, [30, 0, 0, 0, 0, 0, 0, 0]));
        Assert.DoesNotContain(received, f => f.Id == 0x680 && f.Data[0] == 30);
        await transport.SendAsync(DepthNodeProtocol.Write(0x680, 0x2300, 10, 1));
        await Until(() => received.Any(f => f.Id == 0x684));
        await transport.SendAsync(DepthNodeProtocol.Burn(0x680));
        Assert.Contains(received, f => f.Id == 0x680 && f.Data[0] == 30 && f.Data[4] == 1);
        transport.RebootDepthNode(0x680);
        received.Clear();
        await transport.SendAsync(DepthNodeProtocol.Read(0x680, 0x2300, 10));
        Assert.Contains(received, f => f.Id == 0x680 && f.Data[0] == 1 && f.Data[3] == 10 && BinaryPrimitives.ReadUInt32LittleEndian(f.Data.AsSpan(4)) == 0);
        await Task.Delay(100);
        Assert.DoesNotContain(received, f => f.Id == 0x684);
    }

    [Fact]
    public async Task SimulatorKeepsLatestTenMillisecondMeanDistinctFromWholeReportMean()
    {
        await using var transport = new SimulatedCanTransport();
        var received = new ConcurrentQueue<CanFrame>();
        transport.FrameReceived += received.Enqueue;
        await transport.ConnectAsync(new());
        await Until(() => received.Count(f => f.Id == 0x682) >= 3);
        Assert.Contains(received.Where(f => f.Id == 0x682), f =>
            BinaryPrimitives.ReadUInt16LittleEndian(f.Data) != BinaryPrimitives.ReadUInt16LittleEndian(f.Data.AsSpan(2)));
    }

    private static AppSettings ServoSettings() => new()
    {
        JogSpeed = 30, PositionSpeed = 30,
        Motors = [new ServoCalibration { MotorIndex = 0, NodeId = 11, LimitsSet = true, LimitMin = -100_000, LimitMax = 100_000 }]
    };
    private static DepthNodeSnapshot Snapshot(DepthNodeService monitor, int baseId) => monitor.Snapshots.Single(s => s.BaseId == baseId);
    private static bool IsServoWrite(CanFrame frame, ushort index) => frame.Id == 0x60B && frame.Data.Length == 8 &&
        frame.Data[0] != 0x40 && BinaryPrimitives.ReadUInt16LittleEndian(frame.Data.AsSpan(1)) == index;
    private static bool IsHalt(CanFrame frame) => IsServoWrite(frame, 0x6040) && BinaryPrimitives.ReadUInt16LittleEndian(frame.Data.AsSpan(4)) == 0x010F;
    private static async Task Until(Func<bool> predicate, int timeout = 2000)
    {
        var deadline = Environment.TickCount64 + timeout;
        while (!predicate())
        {
            if (Environment.TickCount64 >= deadline) throw new TimeoutException("CANBoard simulator did not reach the expected state.");
            await Task.Delay(10);
        }
    }
}
