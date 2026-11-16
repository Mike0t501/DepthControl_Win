using System.Diagnostics;

namespace DepthControl.Core;

public enum CanTrafficKind { Rx, Tx, TxFailed, Connected, Disconnected, Fault }

public sealed record CanTrafficEntry(CanTrafficKind Kind, DateTimeOffset Time, long MonotonicTicks,
    string Backend, CanConnectionOptions Options, CanFrame? Frame = null,
    uint? AdapterTimestampRaw = null, byte? AdapterTimeFlag = null, string Message = "");

/// <summary>Optional raw-traffic observation, independent of control and protocol parsing.</summary>
public interface ICanTrafficSource
{
    event Action<CanTrafficEntry>? TrafficObserved;
}

public static class CanTraffic
{
    /// <summary>Observers must only enqueue work; no observer failure may interrupt CAN control.</summary>
    public static void Publish(Action<CanTrafficEntry>? observers, CanTrafficKind kind, string backend,
        CanConnectionOptions options, CanFrame? frame = null, uint? adapterTimestampRaw = null,
        byte? adapterTimeFlag = null, string message = "")
    {
        if (observers is null) return;
        var entry = new CanTrafficEntry(kind, DateTimeOffset.UtcNow, Stopwatch.GetTimestamp(), backend,
            options, frame is null ? null : frame with { Data = frame.Data.ToArray() },
            adapterTimestampRaw, adapterTimeFlag, message);
        foreach (Action<CanTrafficEntry> observer in observers.GetInvocationList())
        {
            try
            {
                // A consumer must not change another observer's raw payload snapshot.
                observer(entry.Frame is null ? entry : entry with { Frame = entry.Frame with { Data = entry.Frame.Data.ToArray() } });
            }
            catch { /* Recording and presentation must not change hardware-facing behavior. */ }
        }
    }
}
