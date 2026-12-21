using System.Collections.Concurrent;
using System.Threading.Channels;
using DepthControl.Core;

namespace DepthControl.Tests;

public sealed class PrescriptionRunnerTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(6);
    private static readonly PrescriptionOptions Options = new(new(), FixTimeoutMs: 10_000, StableFixes: 1);
    private static readonly ServoCalibration Motor = new()
    {
        FitA = 0.01, FitValid = true, LimitsSet = true, LimitMax = 10_000
    };
    private static readonly IdentityPrescriptionMap Map = new(point => point.East < 0
        ? new(ZoneStatus.Outside) : new(ZoneStatus.Matched, "row", point.East));

    private sealed class Feed(GnssSourceKind kind = GnssSourceKind.Simulation) : IGnssSource
    {
        private readonly Channel<GnssFix> fixes = Channel.CreateUnbounded<GnssFix>();
        private int attempts;
        public GnssSourceKind Kind => kind;
        public bool FailFirstOpen { get; init; }
        public IAsyncEnumerable<GnssFix> ReadAsync(CancellationToken token)
        {
            if (Interlocked.Increment(ref attempts) == 1 && FailFirstOpen)
                throw new IOException("模拟串口中断");
            return fixes.Reader.ReadAllAsync(token);
        }
        public void Send(double longitude, double speed = 5) =>
            Assert.True(fixes.Writer.TryWrite(new(new(longitude, 20), speed, 0, true)));
        public void Finish() => fixes.Writer.Complete();
    }

    private static Func<Task<T>> Watch<T>(Action<Action<T>> subscribe)
    {
        var events = Channel.CreateUnbounded<T>();
        subscribe(item => events.Writer.TryWrite(item));
        return () => events.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
    }

    [Fact]
    public async Task PreviewReadsDepthWithoutCalibrationAndNeverDispatchesOrRestarts()
    {
        var feed = new Feed(GnssSourceKind.Replay);
        Assert.Throws<ArgumentException>(() => new PrescriptionRunner(feed, Map, Options,
            submit: (_, _) => Task.FromResult(true)));
        var runner = new PrescriptionRunner(feed, Map, Options);
        var events = new List<PrescriptionObservation>();
        runner.Observed += events.Add;
        feed.Send(-1);
        feed.Send(35);
        feed.Finish();
        await runner.RunAsync(default).WaitAsync(Deadline);
        Assert.Equal(DecisionState.Outside, events[0].Decision.State);
        Assert.True(events[1].Decision.Ready);
        Assert.Equal(35, runner.Latest!.Decision.Zone!.DepthMm);
        Assert.Null(runner.Latest.Decision.Pulse);
        Assert.Null(runner.LastSent);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync(default));
    }

    [Fact]
    public async Task InFlightWorkCompletesAndOnlyTheNewestDistinctPulseIsDispatchedAfterwards()
    {
        var feed = new Feed();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempted = new ConcurrentQueue<double>();
        var runner = new PrescriptionRunner(feed, Map, Options, Motor, async (depth, valid) =>
        {
            attempted.Enqueue(depth);
            if (depth == 20)
            {
                started.SetResult();
                await release.Task.WaitAsync(Deadline);
            }
            return true; // First CAN frame already sent. A hold cannot cancel this sequence.
        });
        var next = Watch<PrescriptionObservation>(handler => runner.Observed += handler);
        var sent = Watch<PrescriptionDispatch>(handler => runner.Dispatched += handler);
        using var timeout = new CancellationTokenSource(Deadline * 2);
        var run = runner.RunAsync(timeout.Token);
        feed.Send(20);
        await next();
        await started.Task.WaitAsync(Deadline);
        foreach (var depth in new[] { 30, 40, 50 })
        {
            feed.Send(depth);
            Assert.Equal(depth, (await next()).Decision.Zone!.DepthMm);
        }
        release.SetResult();
        var first = await sent();
        Assert.Equal(2000, first.Sample.Decision.Pulse);
        Assert.True(first.StartedTicks <= first.CompletedTicks);
        Assert.Equal(5000, (await sent()).Sample.Decision.Pulse);
        feed.Send(50.001); // Distinct DBF value, same truncated encoder pulse.
        Assert.Equal(5000, (await next()).Decision.Pulse);
        feed.Send(-1);
        Assert.Equal(DecisionState.Outside, (await next()).Decision.State);
        feed.Send(50, 0);
        Assert.Equal(DecisionState.LowSpeed, (await next()).Decision.State);
        Assert.Equal(5000, runner.LastSent!.Sample.Decision.Pulse);
        feed.Send(50);
        await next();
        feed.Send(60);
        Assert.Equal(6000, (await sent()).Sample.Decision.Pulse);
        feed.Finish();
        await run.WaitAsync(Deadline);
        Assert.Equal(new double[] { 20, 50, 60 }, attempted);
    }

    [Fact]
    public async Task AHoldAndReentryAtTheSameDepthInvalidateAnOlderQueuedRequest()
    {
        var feed = new Feed();
        var started = new TaskCompletionSource<Func<bool>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0;
        var runner = new PrescriptionRunner(feed, Map, Options, Motor, async (_, valid) =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                started.SetResult(valid);
                await release.Task.WaitAsync(Deadline);
            }
            return valid();
        });
        var next = Watch<PrescriptionObservation>(handler => runner.Observed += handler);
        var sent = Watch<PrescriptionDispatch>(handler => runner.Dispatched += handler);
        using var timeout = new CancellationTokenSource(Deadline * 2);
        var run = runner.RunAsync(timeout.Token);
        feed.Send(50);
        await next();
        var current = await started.Task.WaitAsync(Deadline);
        Assert.True(current());
        feed.Send(-1);
        await next();
        feed.Send(50);
        var reentry = await next();
        Assert.False(current());
        Assert.Null(runner.LastSent);
        release.SetResult();
        Assert.Same(reentry, (await sent()).Sample);
        Assert.Equal(2, attempts);
        feed.Finish();
        await run.WaitAsync(Deadline);
    }

    [Fact]
    public async Task SerialOpenFailureAndSilenceHoldThePreviousTargetThenRecoverAutomatically()
    {
        var feed = new Feed(GnssSourceKind.Serial) { FailFirstOpen = true };
        var started = new TaskCompletionSource<Func<bool>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new PrescriptionRunner(feed, Map, Options with { FixTimeoutMs = 600 }, Motor,
            async (depth, valid) =>
            {
                if (depth == 35)
                {
                    started.SetResult(valid);
                    await release.Task.WaitAsync(Deadline);
                }
                return valid();
            });
        var next = Watch<PrescriptionObservation>(handler => runner.Observed += handler);
        var sent = Watch<PrescriptionDispatch>(handler => runner.Dispatched += handler);
        using var cancellation = new CancellationTokenSource(Deadline * 2);
        var run = runner.RunAsync(cancellation.Token);
        var lost = await next();
        Assert.Equal(DecisionState.MissingFix, lost.Decision.State);
        Assert.Contains("串口", lost.Decision.Message);
        feed.Send(25);
        Assert.True((await next()).Decision.Ready);
        var previous = await sent();
        feed.Send(35);
        Assert.True((await next()).Decision.Ready);
        var current = await started.Task.WaitAsync(Deadline);
        var timeout = await next();
        Assert.Equal(DecisionState.MissingFix, timeout.Decision.State);
        Assert.Contains("超时", timeout.Decision.Message);
        Assert.False(current());
        Assert.Same(previous, runner.LastSent);
        release.SetResult();
        feed.Send(45);
        Assert.Equal(4500, (await sent()).Sample.Decision.Pulse);
        cancellation.Cancel();
        await run.WaitAsync(Deadline);
    }

    [Fact]
    public async Task DispatchFailureEndsInputAndPropagatesWithoutRecordingSuccess()
    {
        var feed = new Feed();
        var runner = new PrescriptionRunner(feed, Map, Options, Motor,
            (_, _) => throw new IOException("模拟下发中断"));
        feed.Send(20);
        await Assert.ThrowsAsync<IOException>(() => runner.RunAsync(default).WaitAsync(Deadline));
        Assert.Null(runner.LastSent);
    }
}
