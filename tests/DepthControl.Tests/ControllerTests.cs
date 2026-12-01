using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using DepthControl.Core;

namespace DepthControl.Tests;

public sealed class ControllerTests
{
    private static AppSettings Settings() => new()
    {
        Motors = [new ServoCalibration { MotorIndex = 0, NodeId = 11, LimitsSet = true,
            LimitMin = -10000, LimitMax = 10000, FitValid = true, FitA = 0.01, FitB = 100 }]
    };

    [Fact]
    public async Task ConnectStartsOnlyConfiguredNodeAndDoesNotEnableMotion()
    {
        var transport = new TestTransport();
        await using var controller = new ServoController(transport, Settings());
        await controller.StartAsync(new());
        await WaitUntilAsync(() => controller.Snapshots[0].Position.HasValue);
        Assert.False(controller.MasterEnabled);
        Assert.Contains(transport.Frames, f => f.Frame.Id == 0 && f.Frame.Data.SequenceEqual(new byte[] { 1, 11 }));
        Assert.DoesNotContain(transport.Writes(), f => ProtocolTests.Index(f.Frame) == 0x6040);
        Assert.True(controller.Snapshots[0].Online);
    }

    [Fact]
    public async Task SameDepthCanBeSentTwiceWithoutAutomaticPeriodicResend()
    {
        var transport = new TestTransport();
        await using var controller = new ServoController(transport, Settings());
        await controller.StartAsync(new());
        await WaitUntilAsync(() => controller.Snapshots[0].Position.HasValue);
        await controller.SetMasterEnabledAsync(true);
        await controller.MoveDepthAsync(0, 120);
        await controller.MoveDepthAsync(0, 120);
        var writes = transport.Writes();
        Assert.Equal(2, writes.Count(f => ProtocolTests.Index(f.Frame) == 0x607A));
        Assert.All(writes.Where(f => ProtocolTests.Index(f.Frame) == 0x607A), f => Assert.Equal(2000u, ProtocolTests.Value(f.Frame)));
        await Task.Delay(550);
        Assert.Equal(2, transport.Writes().Count(f => ProtocolTests.Index(f.Frame) == 0x607A));
        for (var i = 1; i < writes.Count; i++)
            Assert.True(writes[i].AtMs - writes[i - 1].AtMs >= 18,
                $"SDO gap {writes[i].AtMs - writes[i - 1].AtMs}ms between write {i - 1} (0x{ProtocolTests.Index(writes[i - 1].Frame):X4}) " +
                $"and {i} (0x{ProtocolTests.Index(writes[i].Frame):X4}); expected at least 20ms (clock tolerance 2ms)");
        Assert.Contains(writes, f => ProtocolTests.Index(f.Frame) == 0x6040 && ProtocolTests.Value(f.Frame) == 0x003F);
    }

    [Fact]
    public async Task DelayedTransportDispatchDoesNotConsumeTheFollowingSdoGap()
    {
        var transport = new TestTransport();
        await using var controller = new ServoController(transport, Settings());
        await controller.StartAsync(new());
        await WaitUntilAsync(() => controller.Snapshots[0].Position.HasValue);
        await controller.SetMasterEnabledAsync(true);
        // Model another user of the shared USB-CAN SDK gate delaying the first mode write.
        transport.DelayWriteIndex = 0x6060;
        await controller.MoveDepthAsync(0, 120);
        var writes = transport.Writes();
        Assert.Equal(0x6060, ProtocolTests.Index(writes[0].Frame));
        Assert.Equal(0x6040, ProtocolTests.Index(writes[1].Frame));
        var gap = writes[1].AtMs - writes[0].AtMs;
        Assert.True(gap >= 18, $"Actual transport dispatches were only {gap}ms apart after a delayed send");
    }

    [Fact]
    public async Task FirstAbsoluteMoveInitializesAndStopInvalidatesInitialization()
    {
        var transport = new TestTransport();
        await using var controller = new ServoController(transport, Settings());
        await controller.StartAsync(new());
        await WaitUntilAsync(() => controller.Snapshots[0].Position.HasValue);
        await controller.SetMasterEnabledAsync(true);
        Assert.Empty(transport.Writes()); // Arming never sends an old position or enables a drive.
        await controller.MoveDepthAsync(0, 120);
        var first = transport.Writes();
        Assert.Equal(new ushort[] { 0x6060, 0x6040, 0x6040, 0x6040 }, first.Take(4).Select(f => ProtocolTests.Index(f.Frame)));
        Assert.Equal(new uint[] { 1, 6, 7, 15 }, first.Take(4).Select(f => ProtocolTests.Value(f.Frame)));
        Assert.Equal(0x6083, ProtocolTests.Index(first[4].Frame));
        var offset = transport.Frames.Count;
        await controller.MoveDepthAsync(0, 120);
        Assert.Equal(0x6083, ProtocolTests.Index(transport.Frames.Skip(offset).First(f => f.Frame.Id == 0x60B && f.Frame.Data[0] != 0x40).Frame));
        await controller.StopAllAsync();
        await controller.SetMasterEnabledAsync(true);
        offset = transport.Frames.Count;
        await controller.MoveDepthAsync(0, 120);
        var next = transport.Frames.Skip(offset).Where(f => f.Frame.Id == 0x60B && f.Frame.Data[0] != 0x40).Take(4).ToArray();
        Assert.Equal(new ushort[] { 0x6060, 0x6040, 0x6040, 0x6040 }, next.Select(f => ProtocolTests.Index(f.Frame)));
        Assert.Equal(new uint[] { 1, 6, 7, 15 }, next.Select(f => ProtocolTests.Value(f.Frame)));
    }

    [Fact]
    public async Task RepeatedCurrentTargetStaysCompletedDespiteFeedbackDuringTheSequence()
    {
        var transport = new TestTransport { EmitPositionOnWrite = true };
        await using var controller = new ServoController(transport, Settings());
        await controller.StartAsync(new());
        await WaitUntilAsync(() => controller.Snapshots[0].Position.HasValue);
        await controller.SetMasterEnabledAsync(true);
        await controller.MoveDepthAsync(0, 100); // Already at pulse 0; feedback also arrives during every write.
        Assert.Contains("已到目标", controller.Snapshots[0].CommandStatus);
        await controller.MoveDepthAsync(0, 100);
        Assert.Contains("已到目标", controller.Snapshots[0].CommandStatus);
        controller.UpdateSettings(Settings());
    }

    [Fact]
    public async Task ClampedTargetKeepsItsLimitExplanationAfterArrivalFeedback()
    {
        var transport = new TestTransport { Position = 10000, EmitPositionOnWrite = true };
        await using var controller = new ServoController(transport, Settings());
        await controller.StartAsync(new());
        await WaitUntilAsync(() => controller.Snapshots[0].Position.HasValue);
        await controller.SetMasterEnabledAsync(true);
        await controller.MoveDepthAsync(0, 1000);
        Assert.Contains("已到软件限位，原目标受限", controller.Snapshots[0].CommandStatus);
        Assert.Single(transport.Writes(), f => ProtocolTests.Index(f.Frame) == 0x607A && ProtocolTests.Value(f.Frame) == 10000);
    }

    [Fact]
    public async Task JogReleaseCompletesBothPhasesAndHasNoEnableAfterRelease()
    {
        var transport = new TestTransport();
        await using var controller = new ServoController(transport, Settings());
        await controller.StartAsync(new());
        await WaitUntilAsync(() => controller.Snapshots[0].Position.HasValue);
        await controller.BeginCalibrationAsync(0);
        await controller.JogAsync(0, 1);
        var releasedAt = transport.Frames.Count;
        await controller.StopJogAsync(0);
        var after = transport.Frames.Skip(releasedAt).Where(f => f.Frame.Id == 0x60B && f.Frame.Data[0] != 0x40).ToArray();
        var zero = after.Where(f => ProtocolTests.Index(f.Frame) == 0x60FF && ProtocolTests.Value(f.Frame) == 0).ToArray();
        Assert.Equal(3, zero.Length);
        // TickCount64 can quantize a 50ms delay to 47ms on Windows. Measure elapsed time directly.
        Assert.True(Stopwatch.GetElapsedTime(zero[0].SentAtTicks, zero[1].SentAtTicks).TotalMilliseconds >= 48);
        Assert.True(Stopwatch.GetElapsedTime(zero[1].SentAtTicks, zero[2].SentAtTicks).TotalMilliseconds >= 48);
        Assert.Equal(0x6040, ProtocolTests.Index(after[^2].Frame));
        Assert.Equal(7u, ProtocolTests.Value(after[^2].Frame));
        Assert.Equal(0x6060, ProtocolTests.Index(after[^1].Frame));
        Assert.Equal(1u, ProtocolTests.Value(after[^1].Frame));
        Assert.DoesNotContain(after, f => ProtocolTests.Index(f.Frame) == 0x6040 && ProtocolTests.Value(f.Frame) == 15);
    }

    [Fact]
    public async Task ImmediateReleaseCancelsThePendingPressBeforeItCanEnable()
    {
        var transport = new TestTransport { HoldIndex = 0x6083 };
        await using var controller = new ServoController(transport, Settings());
        await controller.StartAsync(new());
        await WaitUntilAsync(() => controller.Snapshots[0].Position.HasValue);
        await controller.BeginCalibrationAsync(0);
        using var pressCancellation = new CancellationTokenSource();
        var jog = controller.JogAsync(0, 1, pressCancellation.Token);
        await WaitUntilAsync(() => transport.Writes().Any(f => ProtocolTests.Index(f.Frame) == 0x6083));
        var releasedAt = transport.Frames.Count;
        pressCancellation.Cancel();
        await controller.StopJogAsync(0);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => jog);
        Assert.DoesNotContain(transport.Frames.Skip(releasedAt), f => f.Frame.Data.Length == 8
            && f.Frame.Id == 0x60B && ProtocolTests.Index(f.Frame) == 0x6040 && ProtocolTests.Value(f.Frame) == 15);
        Assert.Equal(0, controller.CalibrationMotorIndex);
    }

    [Fact]
    public async Task StopPreemptsSdoWaitAndCancelsQueuedMotion()
    {
        var transport = new TestTransport { HoldIndex = 0x6083 };
        await using var controller = new ServoController(transport, Settings());
        await controller.StartAsync(new());
        await WaitUntilAsync(() => controller.Snapshots[0].Position.HasValue);
        await controller.SetMasterEnabledAsync(true);
        var first = controller.MoveDepthAsync(0, 120);
        await WaitUntilAsync(() => transport.Writes().Any(f => ProtocolTests.Index(f.Frame) == 0x6083));
        var queued = controller.MoveDepthAsync(0, 140);
        var beforeStop = Environment.TickCount64;
        await controller.StopAllAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        Assert.False(controller.MasterEnabled);
        Assert.DoesNotContain(transport.Writes(), f => ProtocolTests.Index(f.Frame) == 0x607A);
        var stops = transport.Writes().Where(f => ProtocolTests.Index(f.Frame) == 0x6040).ToArray();
        var halt = stops.First(f => ProtocolTests.Value(f.Frame) == 0x010F);
        Assert.Equal(11u, ProtocolTests.Value(stops[^2].Frame));
        Assert.Equal(6u, ProtocolTests.Value(stops[^1].Frame));
        Assert.True(halt.AtMs - beforeStop < 200, "Halt must preempt the SDO timeout; final shutdown follows the confirmed zero-velocity fallback");
    }

    [Fact]
    public async Task StopHaltsBeforeModeChangeAndWaitsForConfirmedZeroVelocity()
    {
        var transport = new TestTransport { DelayZeroVelocityAck = true };
        await using var controller = new ServoController(transport, Settings());
        await controller.StartAsync(new());
        await WaitUntilAsync(() => controller.Snapshots[0].Position.HasValue);
        var offset = transport.Frames.Count;
        var stopping = controller.StopAllAsync();
        try
        {
            await WaitUntilAsync(() => transport.HasDelayedZeroVelocityAck);
            await Task.Delay(80);
            var unconfirmed = transport.Frames.Skip(offset).Where(f => f.Frame.Id == 0x60B
                && f.Frame.Data.Length == 8 && f.Frame.Data[0] != 0x40).ToArray();
            Assert.Contains(unconfirmed, f => ProtocolTests.Index(f.Frame) == 0x6040 && ProtocolTests.Value(f.Frame) == 0x010F);
            Assert.DoesNotContain(unconfirmed, f => ProtocolTests.Index(f.Frame) == 0x6060 && ProtocolTests.Value(f.Frame) == 3);
            Assert.DoesNotContain(unconfirmed, f => ProtocolTests.Index(f.Frame) == 0x6040 && (ProtocolTests.Value(f.Frame) & 0x0100) == 0);
            Assert.False(stopping.IsCompleted);
            transport.ReleaseZeroVelocityAck();
            await stopping;
            var writes = transport.Frames.Skip(offset).Where(f => f.Frame.Id == 0x60B
                && f.Frame.Data.Length == 8 && f.Frame.Data[0] != 0x40).Select(f => f.Frame).ToList();
            var haltIndex = writes.FindIndex(f => ProtocolTests.Index(f) == 0x6040 && ProtocolTests.Value(f) == 0x010F);
            var zeroIndex = writes.FindIndex(f => ProtocolTests.Index(f) == 0x60FF && ProtocolTests.Value(f) == 0);
            var modeIndex = writes.FindIndex(f => ProtocolTests.Index(f) == 0x6060 && ProtocolTests.Value(f) == 3);
            var clearHaltIndex = writes.FindIndex(f => ProtocolTests.Index(f) == 0x6040 && (ProtocolTests.Value(f) & 0x0100) == 0);
            Assert.True(haltIndex >= 0 && zeroIndex > haltIndex && modeIndex > zeroIndex,
                "The YZ stop fallback must hold the drive before acknowledging zero speed and switching velocity mode");
            Assert.True(clearHaltIndex > modeIndex, "Halt must remain set until the zero-speed velocity-mode fallback has been applied");
            Assert.False(controller.MasterEnabled);
        }
        finally
        {
            transport.ReleaseZeroVelocityAck();
            await stopping;
        }
    }

    [Fact]
    public async Task StopWithMissingZeroVelocityAckKeepsHaltAndNeverChangesMode()
    {
        var transport = new TestTransport();
        await using var controller = new ServoController(transport, Settings());
        await controller.StartAsync(new());
        await WaitUntilAsync(() => controller.Snapshots[0].Position.HasValue);
        transport.HoldIndex = 0x60FF;
        var offset = transport.Frames.Count;
        try
        {
            await Assert.ThrowsAsync<IOException>(() => controller.StopAllAsync());
            Assert.False(controller.MasterEnabled);
            var writes = transport.Frames.Skip(offset).Where(f => f.Frame.Id == 0x60B
                && f.Frame.Data.Length == 8 && f.Frame.Data[0] != 0x40).Select(f => f.Frame).ToArray();
            Assert.Contains(writes, f => ProtocolTests.Index(f) == 0x6040 && ProtocolTests.Value(f) == 0x010F);
            Assert.Contains(writes, f => ProtocolTests.Index(f) == 0x60FF && ProtocolTests.Value(f) == 0);
            Assert.DoesNotContain(writes, f => ProtocolTests.Index(f) == 0x6060);
            Assert.DoesNotContain(writes, f => ProtocolTests.Index(f) == 0x6040 && (ProtocolTests.Value(f) & 0x0100) == 0);
            Assert.Contains("停机未确认", controller.Snapshots[0].CommandStatus);
        }
        finally { transport.HoldIndex = null; }
    }

    [Fact]
    public async Task StopWithWrongZeroVelocityReadbackKeepsHaltAndNeverChangesMode()
    {
        var transport = new TestTransport { ZeroVelocityReadbackOverride = 30 };
        await using var controller = new ServoController(transport, Settings());
        await controller.StartAsync(new());
        await WaitUntilAsync(() => controller.Snapshots[0].Position.HasValue);
        var offset = transport.Frames.Count;
        try
        {
            await Assert.ThrowsAsync<IOException>(() => controller.StopAllAsync());
            var frames = transport.Frames.Skip(offset).Where(f => f.Frame.Id == 0x60B && f.Frame.Data.Length == 8)
                .Select(f => f.Frame).ToArray();
            Assert.Contains(frames, f => f.Data[0] == 0x40 && ProtocolTests.Index(f) == 0x60FF);
            Assert.DoesNotContain(frames, f => f.Data[0] != 0x40 && ProtocolTests.Index(f) == 0x6060);
            Assert.DoesNotContain(frames, f => f.Data[0] != 0x40 && ProtocolTests.Index(f) == 0x6040
                && (ProtocolTests.Value(f) & 0x0100) == 0);
            Assert.False(controller.MasterEnabled);
            Assert.Contains("停机未确认", controller.Snapshots[0].CommandStatus);
        }
        finally { transport.ZeroVelocityReadbackOverride = null; }
    }

    [Fact]
    public async Task StopWithWrongModeReadbackKeepsHaltAndNeverSendsQuickStopOrShutdown()
    {
        var transport = new TestTransport { ModeReadbackOverride = 1 };
        await using var controller = new ServoController(transport, Settings());
        await controller.StartAsync(new());
        await WaitUntilAsync(() => controller.Snapshots[0].Position.HasValue);
        var offset = transport.Frames.Count;
        try
        {
            await Assert.ThrowsAsync<IOException>(() => controller.StopAllAsync());
            var frames = transport.Frames.Skip(offset).Where(f => f.Frame.Id == 0x60B && f.Frame.Data.Length == 8)
                .Select(f => f.Frame).ToArray();
            Assert.Contains(frames, f => f.Data[0] != 0x40 && ProtocolTests.Index(f) == 0x6060 && ProtocolTests.Value(f) == 3);
            Assert.Contains(frames, f => f.Data[0] == 0x40 && ProtocolTests.Index(f) == 0x6060);
            Assert.DoesNotContain(frames, f => f.Data[0] != 0x40 && ProtocolTests.Index(f) == 0x6040
                && (ProtocolTests.Value(f) & 0x0100) == 0);
            Assert.False(controller.MasterEnabled);
            Assert.Contains("停机未确认", controller.Snapshots[0].CommandStatus);
        }
        finally { transport.ModeReadbackOverride = null; }
    }

    [Fact]
    public async Task WrongObjectAckDoesNotAuthorizeMotionAndNoAutomaticFaultResetOccurs()
    {
        var transport = new TestTransport { WrongAckIndex = 0x6083 };
        await using var controller = new ServoController(transport, Settings());
        await controller.StartAsync(new());
        await WaitUntilAsync(() => controller.Snapshots[0].Position.HasValue);
        await controller.SetMasterEnabledAsync(true);
        await Assert.ThrowsAsync<TimeoutException>(() => controller.MoveDepthAsync(0, 120));
        Assert.False(controller.MasterEnabled);
        Assert.DoesNotContain(transport.Writes(), f => ProtocolTests.Index(f.Frame) == 0x607A);
        Assert.DoesNotContain(transport.Writes(), f => ProtocolTests.Index(f.Frame) == 0x6040 && ProtocolTests.Value(f.Frame) == 0x0080);
    }

    [Fact]
    public async Task StationaryFeedbackRemainsOnlineAndReconnectNeverRestoresMasterOrMotion()
    {
        var transport = new TestTransport();
        await using var controller = new ServoController(transport, Settings());
        await controller.StartAsync(new());
        await WaitUntilAsync(() => controller.Snapshots[0].Position.HasValue);
        await controller.SetMasterEnabledAsync(true);
        await Task.Delay(2150);
        Assert.True(controller.Snapshots[0].Online);
        transport.Fail();
        Assert.False(controller.MasterEnabled);
        Assert.False(controller.IsConnected);
        var previousTargets = transport.Writes().Count(f => ProtocolTests.Index(f.Frame) == 0x607A);
        await controller.StartAsync(new());
        Assert.False(controller.MasterEnabled);
        Assert.Equal(previousTargets, transport.Writes().Count(f => ProtocolTests.Index(f.Frame) == 0x607A));
    }

    [Fact]
    public async Task MissingFeedbackGoesOfflineEvenIfThePositionNeverChanged()
    {
        var transport = new TestTransport();
        await using var controller = new ServoController(transport, Settings());
        await controller.StartAsync(new());
        await WaitUntilAsync(() => controller.Snapshots[0].Position.HasValue);
        transport.Respond = false;
        await WaitUntilAsync(() => !controller.Snapshots[0].Online, 4000);
        Assert.False(controller.Snapshots[0].Online);
    }

    [Fact]
    public async Task CalibrationIsExclusiveAndRawPositionClampsToRecordedLimits()
    {
        var transport = new TestTransport();
        await using var controller = new ServoController(transport, Settings());
        await controller.StartAsync(new());
        await WaitUntilAsync(() => controller.Snapshots[0].Position.HasValue);
        await controller.BeginCalibrationAsync(0);
        Assert.False(controller.MasterEnabled);
        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.SetMasterEnabledAsync(true));
        await controller.MovePositionAsync(0, 20000);
        Assert.Contains(transport.Writes(), f => ProtocolTests.Index(f.Frame) == 0x607A && ProtocolTests.Value(f.Frame) == 10000);
        await controller.EndCalibrationAsync();
        Assert.False(controller.MasterEnabled);
    }

    [Fact]
    public async Task OfflineRowPrecheckDoesNotDisableAnotherHealthyRow()
    {
        var settings = Settings();
        settings = settings with { Motors = [settings.Motors[0], settings.Motors[0] with { MotorIndex = 1, NodeId = 12 }] };
        var transport = new TestTransport { IgnoreNodeId = 11 };
        await using var controller = new ServoController(transport, settings);
        await controller.StartAsync(new());
        await WaitUntilAsync(() => controller.Snapshots[1].Position.HasValue);
        await controller.SetMasterEnabledAsync(true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.MoveDepthAsync(0, 120));
        Assert.True(controller.MasterEnabled);
        await controller.MoveDepthAsync(1, 120);
        Assert.Contains(transport.Writes(), f => f.Frame.Id == 0x60C && ProtocolTests.Index(f.Frame) == 0x607A);
    }

    [Fact]
    public async Task StopAttemptsBothPhasesAndReportsUnconfirmedWhenTheTransportRejectsWrites()
    {
        var transport = new TestTransport();
        await using var controller = new ServoController(transport, Settings());
        await controller.StartAsync(new());
        await WaitUntilAsync(() => controller.Snapshots[0].Position.HasValue);
        transport.FailControlWrites = true;
        try
        {
            await Assert.ThrowsAsync<IOException>(() => controller.StopAllAsync());
            Assert.False(controller.MasterEnabled);
            Assert.Contains("停机未确认", controller.Snapshots[0].CommandStatus);
            var stops = transport.Writes().Where(f => ProtocolTests.Index(f.Frame) == 0x6040).ToArray();
            Assert.Contains(stops, f => ProtocolTests.Value(f.Frame) == 11);
            Assert.Contains(stops, f => ProtocolTests.Value(f.Frame) == 6);
        }
        finally { transport.FailControlWrites = false; }
    }

    [Fact]
    public async Task PositionMoveWithFreshFeedbackCanReachTargetAfterFifteenSeconds()
    {
        var transport = new TestTransport();
        await using var controller = new ServoController(transport, Settings());
        var errors = new ConcurrentQueue<string>();
        controller.Error += errors.Enqueue;
        await controller.StartAsync(new());
        await WaitUntilAsync(() => controller.Snapshots[0].Position.HasValue);
        await controller.SetMasterEnabledAsync(true);
        await controller.MoveDepthAsync(0, 120);
        await Task.Delay(15_500);
        Assert.True(controller.MasterEnabled);
        Assert.Contains("等待实际位置反馈", controller.Snapshots[0].CommandStatus);
        Assert.Empty(errors);
        Assert.Single(transport.Writes(), f => ProtocolTests.Index(f.Frame) == 0x607A);
        Assert.DoesNotContain(transport.Writes(), f => ProtocolTests.Index(f.Frame) == 0x6040
            && ProtocolTests.Value(f.Frame) == 0x010F);

        transport.EmitPdo(11, 2000);
        Assert.Contains("已到目标", controller.Snapshots[0].CommandStatus);
        controller.UpdateSettings(Settings()); // Arrival has released the active-motor guard.
    }

    [Fact]
    public async Task NodeBootupInvalidatesPositionAndWaitsForManualNmtAndInitialization()
    {
        var transport = new TestTransport { EmitPositionOnWrite = true };
        await using var controller = new ServoController(transport, Settings());
        await controller.StartAsync(new());
        await WaitUntilAsync(() => controller.Snapshots[0].Position.HasValue);
        await controller.SetMasterEnabledAsync(true);
        await controller.MoveDepthAsync(0, 100);
        var rebootOffset = transport.Frames.Count;
        transport.Respond = false;
        transport.EmitBootup(11);
        Assert.False(controller.MasterEnabled);
        Assert.Equal(0, controller.Snapshots[0].PositionAtMs);
        await Task.Delay(180);
        Assert.DoesNotContain(transport.Frames.Skip(rebootOffset), f => f.Frame.Id == 0);
        Assert.DoesNotContain(transport.Frames.Skip(rebootOffset), f => f.Frame.Data.Length == 8
            && f.Frame.Data[0] != 0x40 && ProtocolTests.Index(f.Frame) == 0x607A);
        transport.Respond = true;
        await WaitUntilAsync(() => controller.Snapshots[0].PositionAtMs > 0);
        await controller.SetMasterEnabledAsync(true);
        var manualOffset = transport.Frames.Count;
        await controller.MoveDepthAsync(0, 100);
        var manualFrames = transport.Frames.Skip(manualOffset).Select(f => f.Frame).ToArray();
        Assert.Equal(0u, manualFrames[0].Id);
        Assert.Equal(new byte[] { 1, 11 }, manualFrames[0].Data);
        var writes = manualFrames.Where(f => f.Id == 0x60B && f.Data[0] != 0x40).ToArray();
        Assert.Equal(new ushort[] { 0x6060, 0x6040, 0x6040, 0x6040 }, writes.Take(4).Select(ProtocolTests.Index));
        var nmtCount = transport.Frames.Count(f => f.Frame.Id == 0);
        await controller.MoveDepthAsync(0, 100);
        Assert.Equal(nmtCount, transport.Frames.Count(f => f.Frame.Id == 0));
    }

    [Fact]
    public async Task BootupDuringMotionCancelsActiveAndQueuedCommandsWithoutReplayingThem()
    {
        var transport = new TestTransport { EmitPositionOnWrite = true };
        await using var controller = new ServoController(transport, Settings());
        await controller.StartAsync(new());
        await WaitUntilAsync(() => controller.Snapshots[0].Position.HasValue);
        await controller.SetMasterEnabledAsync(true);
        await controller.MoveDepthAsync(0, 100);
        transport.HoldIndex = 0x6083;
        var initialAccelWrites = transport.Writes().Count(f => ProtocolTests.Index(f.Frame) == 0x6083);
        var active = controller.MoveDepthAsync(0, 120);
        await WaitUntilAsync(() => transport.Writes().Count(f => ProtocolTests.Index(f.Frame) == 0x6083) > initialAccelWrites);
        var queued = controller.MoveDepthAsync(0, 140);
        var rebootOffset = transport.Frames.Count;
        transport.EmitBootup(11);
        Assert.False(controller.MasterEnabled);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => active);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        await WaitUntilAsync(() => transport.Frames.Skip(rebootOffset).Any(f => f.Frame.Data.Length == 8
            && f.Frame.Id == 0x60B && ProtocolTests.Index(f.Frame) == 0x6040 && ProtocolTests.Value(f.Frame) == 6));
        Assert.DoesNotContain(transport.Frames.Skip(rebootOffset), f => f.Frame.Id == 0);
        Assert.DoesNotContain(transport.Frames.Skip(rebootOffset), f => f.Frame.Data.Length == 8
            && f.Frame.Id == 0x60B && ProtocolTests.Index(f.Frame) == 0x607A);
    }

    [Fact]
    public async Task OfflineRecoveryCannotReuseOldNmtOrPositionInitialization()
    {
        var transport = new TestTransport { EmitPositionOnWrite = true };
        await using var controller = new ServoController(transport, Settings());
        await controller.StartAsync(new());
        await WaitUntilAsync(() => controller.Snapshots[0].Position.HasValue);
        await controller.SetMasterEnabledAsync(true);
        await controller.MoveDepthAsync(0, 100);
        transport.Respond = false;
        await WaitUntilAsync(() => !controller.Snapshots[0].Online, 4000);
        var recoveryAt = Environment.TickCount64;
        transport.Respond = true;
        await WaitUntilAsync(() => controller.Snapshots[0].Online && controller.Snapshots[0].PositionAtMs >= recoveryAt);
        var offset = transport.Frames.Count;
        await controller.MoveDepthAsync(0, 100);
        var frames = transport.Frames.Skip(offset).Select(f => f.Frame).ToArray();
        Assert.Equal(0u, frames[0].Id);
        Assert.Equal(new byte[] { 1, 11 }, frames[0].Data);
        Assert.Equal(new ushort[] { 0x6060, 0x6040, 0x6040, 0x6040 },
            frames.Where(f => f.Id == 0x60B && f.Data[0] != 0x40).Take(4).Select(ProtocolTests.Index));
    }

    [Fact]
    public async Task PdoAndSdoCannotEstablishOnlineOrRefreshHeartbeat()
    {
        var transport = new TestTransport { AutomaticFeedback = false };
        await using var controller = new ServoController(transport, Settings());
        await controller.StartAsync(new());
        transport.EmitPdo(11, -1234, 0x0427);
        transport.Emit(SdoFeedback(11, 0x6064, 9999, 4));
        transport.Emit(SdoFeedback(11, 0x6041, 0x0808, 2));
        var state = controller.Snapshots[0];
        Assert.False(state.Online);
        Assert.Equal(0, state.LastHeardMs);
        Assert.Equal(-1234, state.Position);
        Assert.Equal(87.66, state.DepthMm!.Value, 6);
        Assert.Equal(0x0427, state.StatusWord);
        await controller.SetMasterEnabledAsync(true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.MoveDepthAsync(0, 120));
        Assert.Empty(transport.Writes());

        transport.EmitHeartbeat(11);
        var heartbeatAt = controller.Snapshots[0].LastHeardMs;
        transport.EmitPdo(11, -1234);
        transport.Emit(SdoFeedback(11, 0x6064, 9999, 4));
        Assert.Equal(heartbeatAt, controller.Snapshots[0].LastHeardMs);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(0x7F)]
    public async Task ValidHeartbeatEstablishesOnlineWithoutInventingPosition(byte state)
    {
        var transport = new TestTransport { AutomaticFeedback = false };
        await using var controller = new ServoController(transport, Settings());
        await controller.StartAsync(new());
        transport.EmitHeartbeat(11, state);
        var snapshot = controller.Snapshots[0];
        Assert.True(snapshot.Online);
        Assert.True(snapshot.LastHeardMs > 0);
        Assert.Null(snapshot.Position);
        Assert.Null(snapshot.DepthMm);
        Assert.Equal(0, snapshot.PositionAtMs);
        await controller.SetMasterEnabledAsync(true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.MoveDepthAsync(0, 120));
        Assert.Empty(transport.Writes());
    }

    [Fact]
    public async Task InvalidHeartbeatFramesCannotEstablishOrExtendOnline()
    {
        var transport = new TestTransport { AutomaticFeedback = false };
        await using var controller = new ServoController(transport, Settings());
        await controller.StartAsync(new());
        var invalid = new[]
        {
            new CanFrame(0x70B, [1]), new CanFrame(0x70B, []), new CanFrame(0x70B, [5, 0]),
            new CanFrame(0x70B, [5], Extended: true), new CanFrame(0x70B, [5], Remote: true),
            new CanFrame(0x70C, [5])
        };
        foreach (var frame in invalid) transport.Emit(frame);
        Assert.False(controller.Snapshots[0].Online);
        Assert.Equal(0, controller.Snapshots[0].LastHeardMs);
        transport.EmitHeartbeat(11);
        var heartbeatAt = controller.Snapshots[0].LastHeardMs;
        await Task.Delay(30);
        foreach (var frame in invalid) transport.Emit(frame);
        Assert.Equal(heartbeatAt, controller.Snapshots[0].LastHeardMs);
    }

    [Fact]
    public async Task IdleConnectionSendsOnlyNmtAndStationaryPdoStaysFresh()
    {
        var transport = new TestTransport { Respond = false };
        await using var controller = new ServoController(transport, Settings());
        await controller.StartAsync(new());
        transport.Respond = true;
        await WaitUntilAsync(() => controller.Snapshots[0].Position.HasValue);
        var firstPositionAt = controller.Snapshots[0].PositionAtMs;
        await Task.Delay(1700);
        var snapshot = controller.Snapshots[0];
        Assert.True(snapshot.Online);
        Assert.Equal(0, snapshot.Position);
        Assert.Equal(100, snapshot.DepthMm);
        Assert.True(snapshot.PositionAtMs > firstPositionAt);
        Assert.True(Environment.TickCount64 - snapshot.PositionAtMs < 500);
        Assert.Single(transport.Frames);
        Assert.Equal(0u, transport.Frames.Single().Frame.Id);
        Assert.Empty(transport.Writes());
    }

    [Fact]
    public async Task HeartbeatLossGoesOfflineAfterThreeSecondsDespitePdoAndSdo()
    {
        var transport = new TestTransport();
        await using var controller = new ServoController(transport, Settings());
        await controller.StartAsync(new());
        transport.HeartbeatsEnabled = false;
        var heartbeatAt = controller.Snapshots[0].LastHeardMs;
        await Task.Delay(2150);
        Assert.True(controller.Snapshots[0].Online);
        transport.Emit(SdoFeedback(11, 0x6064, 9999, 4));
        await WaitUntilAsync(() => !controller.Snapshots[0].Online, 1800);
        Assert.True(Environment.TickCount64 - heartbeatAt > 3000);
        Assert.Equal(heartbeatAt, controller.Snapshots[0].LastHeardMs);
        Assert.True(Environment.TickCount64 - controller.Snapshots[0].PositionAtMs < 500);
        await controller.SetMasterEnabledAsync(true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.MoveDepthAsync(0, 120));
        transport.EmitHeartbeat(11);
        Assert.True(controller.Snapshots[0].Online);
        await Task.Delay(150);
        Assert.Empty(transport.Writes()); // Recovery does not replay any target.
    }

    [Fact]
    public async Task HeartbeatContinuesButStalePdoRejectsNewMotionAndKeepsLastReading()
    {
        var transport = new TestTransport { PdoEnabled = false };
        await using var controller = new ServoController(transport, Settings());
        await controller.StartAsync(new());
        transport.EmitPdo(11, 1234);
        var positionAt = controller.Snapshots[0].PositionAtMs;
        await Task.Delay(1650);
        transport.Emit(SdoFeedback(11, 0x6064, 9999, 4));
        Assert.True(controller.Snapshots[0].Online);
        Assert.Equal(1234, controller.Snapshots[0].Position);
        Assert.Equal(112.34, controller.Snapshots[0].DepthMm!.Value, 6);
        Assert.Equal(positionAt, controller.Snapshots[0].PositionAtMs);
        await controller.SetMasterEnabledAsync(true);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => controller.MoveDepthAsync(0, 120));
        Assert.Contains("位置反馈过期", error.Message);
        Assert.Empty(transport.Writes());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IndependentHeartbeatOrPdoLossDuringMotionStopsWithoutReplaying(bool loseHeartbeat)
    {
        var transport = new TestTransport();
        await using var controller = new ServoController(transport, Settings());
        await controller.StartAsync(new());
        await controller.SetMasterEnabledAsync(true);
        await controller.MoveDepthAsync(0, 120);
        if (loseHeartbeat) transport.HeartbeatsEnabled = false;
        else transport.PdoEnabled = false;
        var lastFeedbackAt = loseHeartbeat ? controller.Snapshots[0].LastHeardMs : controller.Snapshots[0].PositionAtMs;
        await WaitUntilAsync(() => !controller.MasterEnabled, 4200);
        Assert.True(Environment.TickCount64 - lastFeedbackAt >= (loseHeartbeat ? 3000 : 2000));
        Assert.Equal(!loseHeartbeat, controller.Snapshots[0].Online);
        await WaitUntilAsync(() => !controller.IsStopping);
        Assert.Contains(transport.Writes(), f => ProtocolTests.Index(f.Frame) == 0x6040 && ProtocolTests.Value(f.Frame) == 0x010F);
        transport.HeartbeatsEnabled = transport.PdoEnabled = true;
        await WaitUntilAsync(() => controller.Snapshots[0].Online);
        await Task.Delay(200);
        Assert.False(controller.MasterEnabled);
        Assert.Single(transport.Writes(), f => ProtocolTests.Index(f.Frame) == 0x607A);
    }

    [Fact]
    public async Task JogStopStillReadsSdoPositionWithoutOverwritingPdoDisplay()
    {
        var transport = new TestTransport { PdoEnabled = false, Position = -5000 };
        await using var controller = new ServoController(transport, Settings());
        await controller.StartAsync(new());
        transport.EmitPdo(11, 1234, 0x0427);
        await controller.BeginCalibrationAsync(0);
        await controller.JogAsync(0, 1);
        var beforeStop = controller.Snapshots[0];
        await controller.StopJogAsync(0);
        Assert.Equal(2, transport.Frames.Count(f => f.Frame.Id == 0x60B && f.Frame.Data[0] == 0x40
            && ProtocolTests.Index(f.Frame) == 0x6064));
        var afterStop = controller.Snapshots[0];
        Assert.Equal(beforeStop.Position, afterStop.Position);
        Assert.Equal(beforeStop.DepthMm, afterStop.DepthMm);
        Assert.Equal(beforeStop.PositionAtMs, afterStop.PositionAtMs);
        Assert.Equal(beforeStop.StatusWord, afterStop.StatusWord);
    }

    [Fact]
    public async Task ReconnectClearsOldHeartbeatAndPositionUntilNewFramesArrive()
    {
        var transport = new TestTransport();
        await using var controller = new ServoController(transport, Settings());
        await controller.StartAsync(new());
        Assert.True(controller.Snapshots[0].Online);
        Assert.NotNull(controller.Snapshots[0].Position);
        transport.Fail();
        transport.AutomaticFeedback = false;
        await controller.StartAsync(new());
        var state = controller.Snapshots[0];
        Assert.False(state.Online);
        Assert.Equal(0, state.LastHeardMs);
        Assert.Null(state.Position);
        Assert.Null(state.DepthMm);
        Assert.Equal(0, state.PositionAtMs);
        Assert.Equal(0, state.StatusWord);
        Assert.False(controller.MasterEnabled);
        transport.EmitPdo(11, 1234);
        Assert.False(controller.Snapshots[0].Online);
        transport.EmitHeartbeat(11);
        Assert.True(controller.Snapshots[0].Online);
        Assert.Empty(transport.Writes());
    }

    private static CanFrame SdoFeedback(int node, ushort index, uint value, int length)
    {
        var data = new byte[8];
        data[0] = length == 4 ? (byte)0x43 : (byte)0x4B;
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(1), index);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), value);
        return new CanFrame((uint)(0x580 + node), data);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 1500)
    {
        var until = Environment.TickCount64 + timeoutMs;
        while (!predicate())
        {
            if (Environment.TickCount64 >= until) throw new TimeoutException("Test feedback condition was not reached");
            await Task.Delay(10);
        }
    }

    private sealed class TestTransport : ICanTransport
    {
        public bool IsConnected { get; private set; }
        public bool Respond { get; set; } = true;
        public bool AutomaticFeedback { get; set; } = true;
        public bool HeartbeatsEnabled { get; set; } = true;
        public bool PdoEnabled { get; set; } = true;
        public ushort? HoldIndex { get; set; }
        public ushort? WrongAckIndex { get; init; }
        public int? IgnoreNodeId { get; init; }
        public bool FailControlWrites { get; set; }
        public bool EmitPositionOnWrite { get; init; }
        public bool DelayZeroVelocityAck { get; set; }
        public ushort? DelayWriteIndex { get; set; }
        public int? ZeroVelocityReadbackOverride { get; set; }
        public byte? ModeReadbackOverride { get; set; }
        private readonly ConcurrentDictionary<int, uint> targetVelocities = new();
        private readonly ConcurrentDictionary<int, uint> modes = new();
        private readonly ConcurrentDictionary<int, byte> startedNodes = new();
        private CancellationTokenSource feedbackLifetime = new();
        private Task feedbackTask = Task.CompletedTask;
        private CanFrame? delayedZeroVelocityAck;
        public bool HasDelayedZeroVelocityAck => Volatile.Read(ref delayedZeroVelocityAck) is not null;
        public int Position { get; init; }
        public ConcurrentQueue<(CanFrame Frame, long AtMs, long SentAtTicks)> Frames { get; } = new();
        public event Action<CanFrame>? FrameReceived;
        public event Action<string>? Faulted;
        public async Task ConnectAsync(CanConnectionOptions options, CancellationToken cancellationToken = default)
        {
            await DisconnectAsync(cancellationToken);
            feedbackLifetime.Dispose();
            feedbackLifetime = new CancellationTokenSource();
            startedNodes.Clear();
            IsConnected = true;
            feedbackTask = FeedbackAsync(feedbackLifetime.Token);
        }
        private async Task FeedbackAsync(CancellationToken token)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
            try
            {
                while (await timer.WaitForNextTickAsync(token))
                    foreach (var node in startedNodes.Keys) EmitAutomaticFeedback(node);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }
        private void EmitAutomaticFeedback(int node)
        {
            if (!IsConnected || !Respond || !AutomaticFeedback || node == IgnoreNodeId) return;
            if (HeartbeatsEnabled) EmitHeartbeat(node);
            if (PdoEnabled) EmitPdo(node, Position);
        }
        public async Task SendAsync(CanFrame frame, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsConnected) throw new InvalidOperationException("disconnected");
            if (frame.Id is >= 0x601 and <= 0x67F && frame.Data.Length == 8 && frame.Data[0] != 0x40
                && ProtocolTests.Index(frame) == DelayWriteIndex)
                await Task.Delay(40, cancellationToken);
            Frames.Enqueue((frame, Environment.TickCount64, Stopwatch.GetTimestamp()));
            if (frame.Id == 0 && frame.Data.Length == 2 && frame.Data[0] == 1)
            {
                startedNodes[frame.Data[1]] = 1;
                EmitAutomaticFeedback(frame.Data[1]);
            }
            if (Respond && frame.Id is >= 0x601 and <= 0x67F && frame.Data.Length == 8)
            {
                var index = ProtocolTests.Index(frame);
                if (FailControlWrites && index == 0x6040 && frame.Data[0] != 0x40)
                    throw new IOException("simulated transmit failure");
                if (IgnoreNodeId == (int)frame.Id - 0x600) return;
                if (index == HoldIndex || index == 0x6084) return;
                var data = new byte[8];
                var read = frame.Data[0] == 0x40;
                var node = (int)frame.Id - 0x600;
                if (!read && index == 0x60FF) targetVelocities[node] = ProtocolTests.Value(frame);
                if (!read && index == 0x6060) modes[node] = ProtocolTests.Value(frame);
                data[0] = read ? index == 0x6041 ? (byte)0x4B : index == 0x6060 ? (byte)0x4F : (byte)0x43 : (byte)0x60;
                BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(1), index == WrongAckIndex ? (ushort)(index + 1) : index);
                data[3] = frame.Data[3];
                if (read)
                {
                    var value = index switch
                    {
                        0x6041 => 0x0437u,
                        0x60FF => ZeroVelocityReadbackOverride.HasValue ? unchecked((uint)ZeroVelocityReadbackOverride.Value)
                            : targetVelocities.GetValueOrDefault(node),
                        0x6060 => ModeReadbackOverride.HasValue ? ModeReadbackOverride.Value : modes.GetValueOrDefault(node, 1u),
                        _ => unchecked((uint)Position)
                    };
                    BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), value);
                }
                var reply = new CanFrame(frame.Id - 0x80, data);
                if (!read && index == 0x60FF && ProtocolTests.Value(frame) == 0 && DelayZeroVelocityAck)
                    Volatile.Write(ref delayedZeroVelocityAck, reply);
                else FrameReceived?.Invoke(reply);
                if (!read && EmitPositionOnWrite && PdoEnabled) EmitPdo(node, Position);
            }
        }
        public List<(CanFrame Frame, long AtMs, long SentAtTicks)> Writes() => Frames.Where(f => f.Frame.Id is >= 0x601 and <= 0x67F
            && f.Frame.Data.Length == 8 && f.Frame.Data[0] != 0x40).ToList();
        public void Fail() { IsConnected = false; Faulted?.Invoke("拔出 USB"); }
        public void Emit(CanFrame frame) => FrameReceived?.Invoke(frame);
        public void EmitHeartbeat(int nodeId, byte state = 5) => Emit(new CanFrame((uint)(0x700 + nodeId), [state]));
        public void EmitBootup(int nodeId) => EmitHeartbeat(nodeId, 0);
        public void EmitPdo(int nodeId, int position, ushort status = 0x0437)
        {
            var data = new byte[6];
            BinaryPrimitives.WriteInt32LittleEndian(data, position);
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(4), status);
            Emit(new CanFrame((uint)(0x180 + nodeId), data));
        }
        public void ReleaseZeroVelocityAck()
        {
            DelayZeroVelocityAck = false;
            var reply = Interlocked.Exchange(ref delayedZeroVelocityAck, null);
            if (reply is not null) FrameReceived?.Invoke(reply);
        }
        public async Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            IsConnected = false;
            feedbackLifetime.Cancel();
            await feedbackTask;
        }
        public async ValueTask DisposeAsync()
        {
            await DisconnectAsync();
            feedbackLifetime.Dispose();
        }
    }
}
