using DepthControl.Can;
using DepthControl.Core;

namespace DepthControl.Tests;

public sealed class DepthTestTests
{
    private static ServoCalibration Motor() => new()
    {
        MotorIndex = 3, NodeId = 11, LimitsSet = true, LimitMin = 0, LimitMax = 2000,
        FitValid = true, FitA = 0.01
    };

    private static DepthTestConfig Config() => new()
    {
        StartDepthMm = 0, EndDepthMm = 3.5, StepMm = 2, DwellMs = 0, TimeoutMs = 3000
    };

    [Fact]
    public void NonIntegralEndpointIsIncludedAndReverseCalibrationBoundsAreChecked()
    {
        var reversed = Motor() with { LimitMin = 2000, LimitMax = 0, FitA = -0.01, FitB = 20 };
        var config = Config();
        Assert.Equal(new double[] { 0, 2, 3.5, 2, 0 }, config.Validate(reversed));
        Assert.Throws<ArgumentException>(() => (config with { EndDepthMm = 20.1 }).Validate(reversed));
        Assert.Throws<InvalidOperationException>(() => config.Validate(reversed with { NodeId = 12 }));
    }

    [Fact]
    public async Task RoundTripUsesSavedNode11SlotAndOnlyStopsTheTestMotor()
    {
        var transport = new SimulatedCanTransport();
        var settings = new AppSettings { Motors = [new ServoCalibration { NodeId = 12 }, Motor()] };
        await using var controller = new ServoController(transport, settings);
        await controller.StartAsync(new());
        var progress = new List<DepthTestStatus>();
        var config = Config() with { PositionSpeed = 600 };
        var result = await new DepthTestRunner(controller, () => new DepthNodeSnapshot(0x680) { Online = true, LatestMv = 1240 })
            .RunAsync(config, new ReportProgress(progress.Add)).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(DepthTestPhase.Completed, result.Phase);
        Assert.Empty(result.TimedOutStages);
        Assert.Equal(1240, result.SensorVoltageMv);
        Assert.False(controller.MasterEnabled);
        Assert.Equal(new uint[] { 0, 200, 350, 200, 0 }, Writes(transport, 0x607A));
        Assert.All(Writes(transport, 0x6081), speed => Assert.Equal(600u, speed));
        Assert.Contains(0x010Fu, Writes(transport, 0x6040));
        Assert.DoesNotContain(transport.SentFrames, frame => frame.Id == 0x60C);
        Assert.Contains(progress, status => status.Phase == DepthTestPhase.Dwelling);
    }

    [Fact]
    public async Task GlobalStopDuringTheTestCancelsPendingStagesAndReleasesOwnership()
    {
        var transport = new SimulatedCanTransport();
        await using var controller = new ServoController(transport, new AppSettings { Motors = [Motor()] });
        await controller.StartAsync(new());
        var dwelling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var trial = new DepthTestRunner(controller).RunAsync(Config() with { DwellMs = 1000 }, new ReportProgress(status =>
        {
            if (status.Phase == DepthTestPhase.Dwelling) dwelling.TrySetResult();
        }));

        await dwelling.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.SetMasterEnabledAsync(true));
        await controller.StopAllAsync();
        var result = await trial.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(DepthTestPhase.Failed, result.Phase);
        Assert.Single(Writes(transport, 0x607A));
        Assert.Single(Writes(transport, 0x6040), value => value == 0x010F);
        await controller.SetMasterEnabledAsync(true);
    }

    [Fact]
    public async Task StageTimeoutIsRecordedAndTheRemainingStagesAreRun()
    {
        var transport = new SimulatedCanTransport();
        await using var controller = new ServoController(transport, new AppSettings { Motors = [Motor()] });
        await controller.StartAsync(new());

        var result = await new DepthTestRunner(controller).RunAsync(Config() with { EndDepthMm = 2, TimeoutMs = 1 })
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(DepthTestPhase.Completed, result.Phase);
        Assert.Equal(new[] { 1, 2, 3 }, result.TimedOutStages);
        Assert.Equal(3, Writes(transport, 0x607A).Length);
    }

    private static uint[] Writes(SimulatedCanTransport transport, ushort index) => transport.SentFrames
        .Where(frame => frame.Id == 0x60B && frame.Data[0] != 0x40 && ProtocolTests.Index(frame) == index)
        .Select(ProtocolTests.Value).ToArray();

    private sealed class ReportProgress(Action<DepthTestStatus> report) : IProgress<DepthTestStatus>
    {
        public void Report(DepthTestStatus value) => report(value);
    }
}
