using System.Diagnostics;

namespace DepthControl.Core;

public sealed record CanTrafficSummary(uint Id, bool Extended, bool Remote, long RxCount, long TxCount,
    DateTimeOffset? LastRxTime, double? LastRxIntervalMs, double RxRateHz, int Dlc, string DataHex,
    string NodeLabel);

/// <summary>Connection-local raw CAN statistics, independent of recording and display buffers.</summary>
public sealed class CanTrafficStatistics
{
    private readonly object gate = new();
    private readonly Dictionary<(uint Id, bool Extended, bool Remote), Row> rows = [];

    private sealed class Row
    {
        public long RxCount;
        public long TxCount;
        public DateTimeOffset? LastRxTime;
        public long? LastRxTicks;
        public long? PreviousRxTicks;
        public long? LastTxTicks;
        public int Dlc;
        public string DataHex = "";
        public readonly Queue<long> RecentRxTicks = new();
    }

    public void Observe(CanTrafficEntry entry)
    {
        lock (gate)
        {
            if (entry.Kind == CanTrafficKind.Connected)
            {
                rows.Clear();
                return;
            }
            if (entry.Kind is not (CanTrafficKind.Rx or CanTrafficKind.Tx) || entry.Frame is not { } frame)
                return;

            var key = (frame.Id, frame.Extended, frame.Remote);
            if (!rows.TryGetValue(key, out var row)) rows.Add(key, row = new Row());
            if (entry.Kind == CanTrafficKind.Rx)
            {
                row.RxCount++;
                row.RecentRxTicks.Enqueue(entry.MonotonicTicks);
                if (row.LastRxTicks is not { } previous || entry.MonotonicTicks >= previous)
                {
                    row.PreviousRxTicks = row.LastRxTicks;
                    row.LastRxTicks = entry.MonotonicTicks;
                    row.LastRxTime = entry.Time;
                    SetPayload(row, frame);
                }
                else if (row.PreviousRxTicks is not { } older || entry.MonotonicTicks > older)
                {
                    // A concurrent observer may deliver an older timestamp after the newest one.
                    row.PreviousRxTicks = entry.MonotonicTicks;
                }
                Prune(row, row.LastRxTicks!.Value);
            }
            else
            {
                row.TxCount++;
                if (row.LastTxTicks is not { } lastTx || entry.MonotonicTicks >= lastTx)
                {
                    row.LastTxTicks = entry.MonotonicTicks;
                    if (row.RxCount == 0) SetPayload(row, frame);
                }
            }
        }
    }

    public void Reset()
    {
        lock (gate) rows.Clear();
    }

    public IReadOnlyList<CanTrafficSummary> Snapshot(long? nowTicks = null)
    {
        var now = nowTicks ?? Stopwatch.GetTimestamp();
        lock (gate)
        {
            var result = new List<CanTrafficSummary>(rows.Count);
            foreach (var (key, row) in rows)
            {
                Prune(row, now);
                var rate = row.RecentRxTicks.Count(ticks => ticks <= now && now - ticks < Stopwatch.Frequency);
                double? interval = row.LastRxTicks is { } last && row.PreviousRxTicks is { } previous
                    ? (last - previous) * 1000d / Stopwatch.Frequency : null;
                result.Add(new(key.Id, key.Extended, key.Remote, row.RxCount, row.TxCount,
                    row.LastRxTime, interval, rate, row.Dlc, row.DataHex, NodeLabel(key.Id, key.Extended)));
            }
            return result.OrderBy(row => row.Id).ThenBy(row => row.Extended).ThenBy(row => row.Remote).ToArray();
        }
    }

    private static void SetPayload(Row row, CanFrame frame)
    {
        row.Dlc = frame.Data.Length;
        row.DataHex = frame.Remote ? "" : Convert.ToHexString(frame.Data);
    }

    private static void Prune(Row row, long now)
    {
        while (row.RecentRxTicks.TryPeek(out var ticks) && now - ticks >= Stopwatch.Frequency)
            row.RecentRxTicks.Dequeue();
    }

    private static string NodeLabel(uint id, bool extended)
    {
        if (extended || id > 0x7FF) return "未知";
        if (id is >= 0x680 and <= 0x6C7)
        {
            var baseId = id & ~7u;
            return baseId == 0x6C0 ? "CANBoard 未配号板 · 基址0x6C0"
                : $"CANBoard 第{(baseId - 0x680) / 8 + 1}行 · 基址0x{baseId:X3}";
        }
        if (id == 0) return "CANopen NMT 广播";
        if (id == 0x80) return "CANopen SYNC 广播";
        if (id == 0x100) return "CANopen TIME 广播";
        var service = id switch
        {
            >= 0x081 and <= 0x0FF => "EMCY",
            >= 0x181 and <= 0x1FF => "TPDO1",
            >= 0x201 and <= 0x27F => "RPDO1",
            >= 0x281 and <= 0x2FF => "TPDO2",
            >= 0x301 and <= 0x37F => "RPDO2",
            >= 0x381 and <= 0x3FF => "TPDO3",
            >= 0x401 and <= 0x47F => "RPDO3",
            >= 0x481 and <= 0x4FF => "TPDO4",
            >= 0x501 and <= 0x57F => "RPDO4",
            >= 0x581 and <= 0x5FF => "SDO 应答",
            >= 0x601 and <= 0x67F => "SDO 请求",
            >= 0x701 and <= 0x77F => "心跳",
            _ => null
        };
        return service is null ? "未知" : $"CANopen 节点{id & 0x7F} · {service}";
    }
}
