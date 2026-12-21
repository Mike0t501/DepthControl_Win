using System.Diagnostics;
using System.Threading.Channels;

namespace DepthControl.Core;

public sealed record PrescriptionObservation(long ReceivedTicks, GnssFix Fix, DepthDecision Decision);
public sealed record PrescriptionDispatch(PrescriptionObservation Sample, long StartedTicks, long CompletedTicks);

/// <summary>
/// One immutable map, input and row per run. The producer never waits on a CAN response.
/// Holding clears the candidate without cancelling a sequence that has already begun.
/// </summary>
public sealed class PrescriptionRunner
{
    private readonly IGnssSource source;
    private readonly PrescriptionOptions options;
    private readonly PrescriptionPolicy policy;
    private readonly Func<double, Func<bool>, Task<bool>>? submit;
    private readonly record struct Candidate(PrescriptionObservation Sample, long Generation);
    private readonly Channel<Candidate> pending = Channel.CreateBounded<Candidate>(
        new BoundedChannelOptions(1) { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest });
    private PrescriptionObservation? latest;
    private PrescriptionDispatch? sent;
    private long generation;
    private int started;

    public PrescriptionRunner(IGnssSource source, IPrescriptionMap map, PrescriptionOptions options,
        ServoCalibration? motor = null, Func<double, Func<bool>, Task<bool>>? submit = null)
    {
        if (submit != null && motor == null) throw new ArgumentException("自动作业缺少标定信息。");
        this.source = source;
        this.options = options;
        this.submit = submit;
        policy = new(map, options, motor);
    }

    public PrescriptionObservation? Latest => Volatile.Read(ref latest);
    public PrescriptionDispatch? LastSent => Volatile.Read(ref sent);
    public event Action<PrescriptionObservation>? Observed;
    public event Action<PrescriptionDispatch>? Dispatched;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref started, 1) != 0) throw new InvalidOperationException("不能复用旧作业。");
        using var run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var input = Task.Run(() => ReceiveAsync(run.Token));
        var output = Task.Run(() => SendAsync(run.Token));
        try
        {
            await Task.WhenAny(input, output).ConfigureAwait(false);
        }
        finally
        {
            run.Cancel();
            try { await Task.WhenAll(input, output).ConfigureAwait(false); }
            catch (OperationCanceledException) when (run.IsCancellationRequested && !input.IsFaulted && !output.IsFaulted) { }
        }
    }

    private async Task ReceiveAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                await using var fixes = source.ReadAsync(token).GetAsyncEnumerator(token);
                while (!token.IsCancellationRequested)
                {
                    var next = fixes.MoveNextAsync().AsTask();
                    try
                    {
                        if (!await next.WaitAsync(TimeSpan.FromMilliseconds(options.FixTimeoutMs), token).ConfigureAwait(false))
                            return;
                    }
                    catch (TimeoutException) when (!next.IsFaulted)
                    {
                        Accept(new(default, 0, null, false, Error: "定位超时"));
                        if (!await next.ConfigureAwait(false)) return;
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        // Complete MoveNext before disposing an async iterator.
                        try { await next.ConfigureAwait(false); } catch (OperationCanceledException) { }
                        return;
                    }
                    token.ThrowIfCancellationRequested();
                    Accept(fixes.Current);
                }
            }
            catch (Exception ex) when (source.Kind == GnssSourceKind.Serial &&
                ex is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException)
            {
                token.ThrowIfCancellationRequested();
                Accept(new(default, 0, null, false, Error: "定位串口异常：" + ex.Message));
            }
            if (source.Kind != GnssSourceKind.Serial) return;
            await Task.Delay(1000, token).ConfigureAwait(false);
        }
    }

    private void Accept(GnssFix fix)
    {
        var now = Stopwatch.GetTimestamp();
        var previous = Latest;
        // The iterator can produce a burst after a slow query, bypassing WaitAsync's timer.
        // No pre-gap confirmation may count towards the first target on recovery.
        if (previous is { Fix.Valid: true } && Stopwatch.GetElapsedTime(previous.ReceivedTicks, now).TotalMilliseconds >= options.FixTimeoutMs)
        {
            Interlocked.Increment(ref generation);
            policy.ResetConfirmation();
        }
        var decision = policy.Evaluate(fix);
        if (fix.Valid && Stopwatch.GetElapsedTime(now).TotalMilliseconds >= options.FixTimeoutMs)
            decision = policy.Evaluate(new(default, 0, null, false, Error: "定位结果已过期"));
        var sample = new PrescriptionObservation(now, fix, decision);
        if (previous?.Decision.Pulse != sample.Decision.Pulse || previous?.Decision.Ready != sample.Decision.Ready)
            Interlocked.Increment(ref generation);
        Volatile.Write(ref latest, sample);
        Observed?.Invoke(sample);
        if (submit != null) pending.Writer.TryWrite(new(sample, Interlocked.Read(ref generation)));
    }

    private async Task SendAsync(CancellationToken token)
    {
        await foreach (var candidate in pending.Reader.ReadAllAsync(token).ConfigureAwait(false))
        {
            var sample = candidate.Sample;
            var decision = sample.Decision;
            if (!decision.Ready || decision.Pulse == LastSent?.Sample.Decision.Pulse) continue;
            bool StillValid() => !token.IsCancellationRequested && candidate.Generation == Interlocked.Read(ref generation)
                && Latest is { Decision.Ready: true } current && current.Decision.Pulse == decision.Pulse
                && Stopwatch.GetElapsedTime(current.ReceivedTicks).TotalMilliseconds < options.FixTimeoutMs;
            var start = Stopwatch.GetTimestamp();
            if (!StillValid() || !await submit!(decision.Zone!.DepthMm!.Value, StillValid).ConfigureAwait(false))
                continue;
            var result = new PrescriptionDispatch(sample, start, Stopwatch.GetTimestamp());
            Volatile.Write(ref sent, result);
            Dispatched?.Invoke(result);
        }
    }
}
