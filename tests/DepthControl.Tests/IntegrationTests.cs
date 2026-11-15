using System.Buffers.Binary;
using DepthControl.Can;
using DepthControl.Core;

namespace DepthControl.Tests;

public sealed class IntegrationTests
{
    private static AppSettings Settings(int count = 1) => new()
    {
        JogSpeed = 60, PositionSpeed = 60,
        Motors = Enumerable.Range(0, count).Select(i => new ServoCalibration
        {
            MotorIndex = i, NodeId = 11 + i, LimitsSet = true, LimitMin = -100_000, LimitMax = 100_000,
            FitA = 0.001, FitB = 110, FitValid = true,
            CalibrationPoints = [new(-100_000, 10), new(100_000, 210)]
        }).ToList()
    };

    [Fact]
    public async Task PhysicalFeedbackCompletesTargetAndUnlocksCalibrationChanges()
    {
        var transport = new SimulatedCanTransport();
        var settings = Settings();
        await using var controller = new ServoController(transport, settings);
        await controller.StartAsync(new());
        await Until(() => controller.Snapshots[0].Position.HasValue);
        await controller.SetMasterEnabledAsync(true);
        await controller.MoveDepthAsync(0, 120); // 10000 pulses, approximately one simulated second.
        Assert.Throws<InvalidOperationException>(() => controller.UpdateSettings(settings with { JogSpeed = 70 }));
        await Until(() => controller.Snapshots[0].Position == 10_000, 3000);
        Assert.Equal(120, controller.Snapshots[0].DepthMm);
        controller.UpdateSettings(settings with { JogSpeed = 70 });
        var targets = transport.SentFrames.Count(IsPositionTarget);
        await Task.Delay(200);
        Assert.Equal(targets, transport.SentFrames.Count(IsPositionTarget));
    }

    [Fact]
    public async Task QuickUiReleaseCancelsStartAndKeepsCalibrationAvailableForNextPress()
    {
        var transport = new SimulatedCanTransport();
        await using var controller = new ServoController(transport, Settings());
        await controller.StartAsync(new());
        await Until(() => controller.Snapshots[0].Position.HasValue);
        await controller.BeginCalibrationAsync(0);
        using var press = new CancellationTokenSource();
        var jog = controller.JogAsync(0, 1, press.Token);
        await Until(() => transport.SentFrames.Any(f => IsWrite(f, 0x6083)));
        var releasedAt = transport.SentFrames.Count;
        press.Cancel(); // Matches MainWindow.StopJog, including release before enable operation.
        await controller.StopJogAsync(0);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => jog);
        Assert.DoesNotContain(transport.SentFrames.Skip(releasedAt), IsEnableOperation);
        await controller.JogAsync(0, 1);
        await controller.StopJogAsync(0);
        Assert.False(controller.MasterEnabled);
    }

    [Fact]
    public async Task OfflineRowRejectsNewMotionAndReconnectDoesNotReplayTargets()
    {
        var transport = new SimulatedCanTransport();
        await using var controller = new ServoController(transport, Settings(2));
        await controller.StartAsync(new());
        await Until(() => controller.Snapshots.All(s => s.Position.HasValue));
        await controller.SetMasterEnabledAsync(true);
        await controller.MoveDepthAsync(0, 150);
        transport.SetNodeOnline(12, false);
        await Until(() => !controller.Snapshots[1].Online, 3500);
        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.MoveDepthAsync(1, 120));
        Assert.True(controller.MasterEnabled);
        Assert.DoesNotContain(transport.SentFrames, f => f.Id == 0x60C && IsPositionTarget(f));
        await controller.StopAllAsync();
        await Task.Delay(100);
        var position = transport.ReadNodePosition(11);
        await Task.Delay(200);
        Assert.Equal(position, transport.ReadNodePosition(11));
        var targets = transport.SentFrames.Count(IsPositionTarget);
        transport.InjectDisconnect();
        Assert.All(controller.Snapshots, s => Assert.False(s.Online));
        transport.SetNodeOnline(12, true);
        await controller.StartAsync(new());
        await Until(() => controller.Snapshots.All(s => s.Online));
        Assert.False(controller.MasterEnabled);
        Assert.Equal(targets, transport.SentFrames.Count(IsPositionTarget));
    }

    private static bool IsWrite(CanFrame f, ushort index) => f.Id is >= 0x601 and <= 0x67F && f.Data.Length == 8
        && f.Data[0] != 0x40 && BinaryPrimitives.ReadUInt16LittleEndian(f.Data.AsSpan(1)) == index;
    private static bool IsPositionTarget(CanFrame f) => IsWrite(f, 0x607A);
    private static bool IsEnableOperation(CanFrame f) => IsWrite(f, 0x6040)
        && BinaryPrimitives.ReadUInt16LittleEndian(f.Data.AsSpan(4)) is 0x000F or 0x002F or 0x003F;
    private static async Task Until(Func<bool> predicate, int timeout = 2000)
    {
        var limit = Environment.TickCount64 + timeout;
        while (!predicate())
        {
            if (Environment.TickCount64 >= limit) throw new TimeoutException("Integrated simulator feedback did not reach the expected state.");
            await Task.Delay(10);
        }
    }
}
