using DepthControl.Can;
using DepthControl.Core;
using DepthControl.Prescription;

namespace DepthControl.Tests;

public sealed class PrescriptionControllerTests
{
    private static ServoCalibration Motor => new()
    {
        MotorIndex = 3, NodeId = 11, LimitsSet = true, LimitMin = 0, LimitMax = 10_000,
        FitValid = true, FitA = -0.01, FitB = 100
    };

    private static AppSettings Settings => new() { Motors = [Motor] };

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var start = Environment.TickCount64;
        while (!condition())
        {
            Assert.True(Environment.TickCount64 - start < 6000, "等待模拟伺服状态超时");
            await Task.Delay(10);
        }
    }

    private static async Task ConnectAsync(ServoController controller)
    {
        await controller.StartAsync(new());
        await WaitForAsync(() => controller.Snapshots.Any(s => s.NodeId == 11 && s.Online && s.Position.HasValue));
    }

    private static IEnumerable<uint> Writes(SimulatedCanTransport bus, ushort index) =>
        bus.SentFrames.Where(f => f.Id == 0x60B && f.Data[0] != 0x40 && ProtocolTests.Index(f) == index)
            .Select(ProtocolTests.Value);

    [Fact]
    public async Task AnUncalibratedDisabledOrBusyMotorCannotStartAJob()
    {
        var bus = new SimulatedCanTransport();
        await using var controller = new ServoController(bus, Settings);
        await ConnectAsync(controller);
        await controller.SetMasterEnabledAsync(true);
        foreach (var motor in new[] { Motor with { LimitsSet = false }, Motor with { FitValid = false }, Motor with { Enabled = false } })
        {
            controller.UpdateSettings(new() { Motors = [motor] });
            Assert.Throws<InvalidOperationException>(() => controller.BeginPrescription(GnssSourceKind.Simulation));
        }
        controller.UpdateSettings(Settings);
        var manual = controller.MoveDepthAsync(3, 40);
        Assert.Throws<InvalidOperationException>(() => controller.BeginPrescription(GnssSourceKind.Simulation));
        await manual;
        Assert.False(controller.IsPrescriptionRunning);
    }

    [Fact]
    public async Task ExplicitStartOwnsTheCorrectRowAndRejectsAllManualChanges()
    {
        var bus = new SimulatedCanTransport();
        var settings = new AppSettings { Motors = [new() { MotorIndex = 0, NodeId = 12 }, Motor] };
        await using var controller = new ServoController(bus, settings);
        await ConnectAsync(controller);
        Assert.Throws<InvalidOperationException>(() => controller.BeginPrescription(GnssSourceKind.Simulation));
        await controller.SetMasterEnabledAsync(true);
        var session = controller.BeginPrescription(GnssSourceKind.Simulation);
        Assert.True(controller.IsPrescriptionRunning);
        Assert.Equal(3, session.MotorIndex);
        Assert.Throws<InvalidOperationException>(() => controller.BeginPrescription(GnssSourceKind.Serial));
        Assert.Throws<InvalidOperationException>(() => controller.UpdateSettings(settings));
        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.BeginCalibrationAsync(3));
        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.JogAsync(3, 1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.MovePositionAsync(3, 20));
        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.MoveDepthAsync(3, 30));
        Assert.Equal(DepthTestPhase.Failed, (await new DepthTestRunner(controller).RunAsync(new())).Phase);
        foreach (double depth in new[] { double.NaN, double.PositiveInfinity, -1, 0, 100.001 })
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => controller.MovePrescriptionAsync(session, depth, () => true));
        Assert.All(bus.SentFrames, frame => Assert.Equal(0u, frame.Id)); // Only connection NMT.

        Assert.True(await controller.MovePrescriptionAsync(session, 70, () => true));
        Assert.Equal(3000u, Assert.Single(Writes(bus, 0x607A)));
        Assert.Contains(0x003Fu, Writes(bus, 0x6040));
        await Task.WhenAll(controller.StopPrescriptionAsync(session), controller.StopPrescriptionAsync(session));
        Assert.Single(Writes(bus, 0x6040), value => value == 0x010F);
        Assert.DoesNotContain(bus.SentFrames, frame => frame.Id == 0x60C);
        Assert.True(session.Token.IsCancellationRequested);
        Assert.False(controller.MasterEnabled);
        Assert.False(controller.IsPrescriptionRunning);
    }

    [Fact]
    public async Task HoldDropsAQueuedCandidateWithoutCancellingTheInFlightSequence()
    {
        var bus = new SimulatedCanTransport();
        await using var controller = new ServoController(bus, Settings);
        await ConnectAsync(controller);
        await controller.SetMasterEnabledAsync(true);
        var session = controller.BeginPrescription(GnssSourceKind.Replay);
        // Queue from the first transmission callback to guarantee the operation gate
        // is held, then simulate a GNSS hold before the second command can start.
        Task<bool>? queued = null;
        var valid = true;
        controller.Log += entry =>
        {
            if (entry.Direction != "TX" || queued is not null) return;
            queued = controller.MovePrescriptionAsync(session, 40, () => Volatile.Read(ref valid));
            Volatile.Write(ref valid, false);
        };
        Assert.True(await controller.MovePrescriptionAsync(session, 70, () => Volatile.Read(ref valid)));
        Assert.NotNull(queued);
        Assert.False(await queued);
        Assert.Equal(3000u, Assert.Single(Writes(bus, 0x607A)));
        Assert.DoesNotContain(0x010Fu, Writes(bus, 0x6040));
        Assert.False(session.Token.IsCancellationRequested);
        Assert.True(await controller.MovePrescriptionAsync(session, 50, () => true));
        Assert.Equal(new uint[] { 3000, 5000 }, Writes(bus, 0x607A));
    }

    [Fact]
    public async Task StopAndReconnectCannotReplayAnOldCommandOrStopANewRun()
    {
        var bus = new SimulatedCanTransport();
        await using var controller = new ServoController(bus, Settings);
        await ConnectAsync(controller);
        await controller.SetMasterEnabledAsync(true);
        var first = controller.BeginPrescription(GnssSourceKind.Serial);
        await controller.SetMasterEnabledAsync(false);
        Assert.True(first.Token.IsCancellationRequested);
        await controller.SetMasterEnabledAsync(true);
        var second = controller.BeginPrescription(GnssSourceKind.Serial);
        bus.InjectDisconnect();
        Assert.True(second.Token.IsCancellationRequested);
        Assert.False(controller.MasterEnabled);
        await ConnectAsync(controller);
        Assert.Throws<InvalidOperationException>(() => controller.BeginPrescription(GnssSourceKind.Serial));
        await controller.SetMasterEnabledAsync(true);
        var current = controller.BeginPrescription(GnssSourceKind.Serial);
        await controller.StopPrescriptionAsync(first);
        await controller.StopPrescriptionAsync(second);
        Assert.False(await controller.MovePrescriptionAsync(second, 40, () => true));
        Assert.False(current.Token.IsCancellationRequested);
        Assert.True(controller.IsPrescriptionRunning);
        Assert.Empty(Writes(bus, 0x607A));
        await controller.DisconnectAsync();
        Assert.True(current.Token.IsCancellationRequested);
    }

    [Fact]
    public async Task EmergencyStopInterruptsTheFirstSequenceAndCancelsAnAlreadyQueuedTarget()
    {
        var bus = new SimulatedCanTransport();
        await using var controller = new ServoController(bus, Settings);
        await ConnectAsync(controller);
        await controller.SetMasterEnabledAsync(true);
        var session = controller.BeginPrescription(GnssSourceKind.Simulation);
        Task<bool>? queued = null;
        Task? stop = null;
        controller.Log += entry =>
        {
            if (entry.Direction != "TX" || queued is not null) return;
            queued = controller.MovePrescriptionAsync(session, 60, () => true);
            stop = controller.StopAllAsync();
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => controller.MovePrescriptionAsync(session, 70, () => true));
        Assert.NotNull(queued);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        Assert.NotNull(stop);
        await stop;
        Assert.True(session.Token.IsCancellationRequested);
        Assert.Empty(Writes(bus, 0x607A));
        Assert.Contains(0x010Fu, Writes(bus, 0x6040));
    }

    [Theory]
    [InlineData("fault")]
    [InlineData("reboot")]
    [InlineData("lost feedback")]
    public async Task ArrivalDoesNotDisableSafetyMonitoring(string failure)
    {
        var bus = new SimulatedCanTransport();
        await using var controller = new ServoController(bus, Settings);
        await ConnectAsync(controller);
        await controller.SetMasterEnabledAsync(true);
        var session = controller.BeginPrescription(GnssSourceKind.Simulation);
        Assert.True(await controller.MovePrescriptionAsync(session, 70, () => true));
        await WaitForAsync(() => controller.Snapshots.Single().CommandStatus.Contains("已到目标"));
        switch (failure)
        {
            case "fault": bus.SetNodeFault(11, true); break;
            case "reboot": await bus.SendAsync(new(0, [129, 11])); break;
            case "lost feedback": await bus.SendAsync(CanOpenProtocol.Write(11, 0x1800, 2, 0, 5)); break;
        }
        await WaitForAsync(() => session.Token.IsCancellationRequested && !controller.IsStopping);
        Assert.False(controller.MasterEnabled);
        Assert.False(controller.IsPrescriptionRunning);
        Assert.Contains(0x010Fu, Writes(bus, 0x6040));
        Assert.False(await controller.MovePrescriptionAsync(session, 50, () => true));
        Assert.Single(Writes(bus, 0x607A));
    }

    [Fact]
    public async Task FieldRouteFeedsOnlyNonzeroTargetsToNode11WithConfirmedFeedback()
    {
        var path = ArcGisPrescriptionMapTests.FieldPath();
        bool original = File.Exists(path);
        using var layer = original ? ShapefileLoader.Load(path, "Depth", true) : ShapefileLoader.Demo();
        var map = new FieldAlignment(layer, default, false);
        var bus = new SimulatedCanTransport();
        await using var controller = new ServoController(bus, Settings);
        await ConnectAsync(controller);
        await controller.SetMasterEnabledAsync(true);
        var session = controller.BeginPrescription(GnssSourceKind.Simulation, layer.IsDemo, map.NeedsFieldCheck);
        var policy = new PrescriptionPolicy(map, new(new()), session.Calibration);
        var (a, b) = layer.SuggestedTrack;
        var sim = new SimulatedGnssSource(map.Unproject(a), map.Unproject(b), 7.2, 100, false);
        var feedback = new List<double>();
        int? sentPulse = null;
        foreach (var fix in sim.Generate())
        {
            var decision = policy.Evaluate(fix);
            if (!decision.Ready || decision.Pulse == sentPulse) continue;
            Assert.True(await controller.MovePrescriptionAsync(session, decision.Zone!.DepthMm!.Value, () => true));
            sentPulse = decision.Pulse;
            await WaitForAsync(() => controller.Snapshots.Single().Position == sentPulse);
            feedback.Add(controller.Snapshots.Single().DepthMm!.Value);
        }
        Assert.Equal(original ? new double[] { 25, 50, 75, 100, 50 } : new double[] { 30, 50 }, feedback);
        Assert.Equal(feedback.Count, Writes(bus, 0x607A).Count());
        Assert.Equal(feedback.Last(), controller.Snapshots.Single().DepthMm);
        await controller.StopPrescriptionAsync(session);
        Assert.False(controller.MasterEnabled);
    }

    [Fact]
    public async Task OnlyAnExplicitSimulationTransportCanUseGeneratedOrRecordedFixes()
    {
        await using var controller = new ServoController(new UnmarkedTransport(), Settings);
        await ConnectAsync(controller);
        await controller.SetMasterEnabledAsync(true);
        Assert.Throws<InvalidOperationException>(() => controller.BeginPrescription(GnssSourceKind.Simulation));
        Assert.Throws<InvalidOperationException>(() => controller.BeginPrescription(GnssSourceKind.Replay));
        Assert.Throws<InvalidOperationException>(() => controller.BeginPrescription(GnssSourceKind.Serial, demoMap: true));
        Assert.Throws<InvalidOperationException>(() => controller.BeginPrescription(GnssSourceKind.Serial, needsFieldCheck: true));
        Assert.False(controller.IsPrescriptionRunning);
        Assert.Throws<ArgumentOutOfRangeException>(() => controller.BeginPrescription((GnssSourceKind)99));
        var session = controller.BeginPrescription(GnssSourceKind.Serial);
        await controller.StopAllAsync();
        Assert.True(session.Token.IsCancellationRequested);
    }

    // Exercise the default ICanTransport capability without loading physical drivers.
    private sealed class UnmarkedTransport : ICanTransport
    {
        private readonly SimulatedCanTransport bus = new();
        public bool IsConnected => bus.IsConnected;
        public event Action<CanFrame>? FrameReceived { add => bus.FrameReceived += value; remove => bus.FrameReceived -= value; }
        public event Action<string>? Faulted { add => bus.Faulted += value; remove => bus.Faulted -= value; }
        public Task ConnectAsync(CanConnectionOptions options, CancellationToken token) => bus.ConnectAsync(options, token);
        public Task SendAsync(CanFrame frame, CancellationToken token) => bus.SendAsync(frame, token);
        public Task DisconnectAsync(CancellationToken token) => bus.DisconnectAsync(token);
        public ValueTask DisposeAsync() => bus.DisposeAsync();
    }
}
