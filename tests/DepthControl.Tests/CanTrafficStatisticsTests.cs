using System.Diagnostics;
using DepthControl.Core;

namespace DepthControl.Tests;

public sealed class CanTrafficStatisticsTests
{
    private static readonly DateTimeOffset Origin = new(2026, 11, 15, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public void GroupsByCompleteIdAndFrameFlagsAndCountsOnlySuccessfulFrames()
    {
        var statistics = new CanTrafficStatistics();
        statistics.Observe(Entry(CanTrafficKind.Rx, 0x18B, [1], 1));
        statistics.Observe(Entry(CanTrafficKind.Tx, 0x18B, [2], 2));
        statistics.Observe(Entry(CanTrafficKind.TxFailed, 0x18B, [3], 3));
        statistics.Observe(Entry(CanTrafficKind.Rx, 0x18B, [4], 4, extended: true));
        statistics.Observe(Entry(CanTrafficKind.Rx, 0x18B, [5, 6], 5, remote: true));
        statistics.Observe(Entry(CanTrafficKind.Rx, 0x18C, [7], 6));

        var rows = statistics.Snapshot(Ticks(6));
        Assert.Equal(4, rows.Count);
        var normal = rows.Single(row => row.Id == 0x18B && !row.Extended && !row.Remote);
        Assert.Equal(1, normal.RxCount);
        Assert.Equal(1, normal.TxCount);
        Assert.Equal("01", normal.DataHex);
        var remote = rows.Single(row => row.Remote);
        Assert.Equal(2, remote.Dlc);
        Assert.Empty(remote.DataHex);
        Assert.Equal("未知", rows.Single(row => row.Extended).NodeLabel);
    }

    [Fact]
    public void MostRecentRxWinsOverLaterTransmittedPayloadAndIsCopiedAsText()
    {
        var statistics = new CanTrafficStatistics();
        statistics.Observe(Entry(CanTrafficKind.Tx, 0x123, [0xAB], 1));
        Assert.Equal("AB", Assert.Single(statistics.Snapshot(Ticks(1))).DataHex);
        var data = new byte[] { 0x12, 0x00, 0xFF };
        statistics.Observe(Entry(CanTrafficKind.Rx, 0x123, data, 2));
        data[0] = 0;
        statistics.Observe(Entry(CanTrafficKind.Tx, 0x123, [0xCD], 3));
        var row = Assert.Single(statistics.Snapshot(Ticks(3)));
        Assert.Equal("1200FF", row.DataHex);
        Assert.Equal(3, row.Dlc);
        Assert.Equal(Origin.AddMilliseconds(2), row.LastRxTime);
    }

    [Fact]
    public void FrequencyUsesAOneSecondSlidingWindowAndIntervalUsesMonotonicTime()
    {
        var statistics = new CanTrafficStatistics();
        statistics.Observe(Entry(CanTrafficKind.Rx, 0x680, [1], 0));
        statistics.Observe(Entry(CanTrafficKind.Rx, 0x680, [2], 500));
        statistics.Observe(Entry(CanTrafficKind.Rx, 0x680, [3], 1000));
        var row = Assert.Single(statistics.Snapshot(Ticks(1000)));
        Assert.Equal(2, row.RxRateHz);
        Assert.Equal(500, row.LastRxIntervalMs);
        Assert.Equal(3, row.RxCount);
        Assert.Equal(1, Assert.Single(statistics.Snapshot(Ticks(1500))).RxRateHz);
        Assert.Equal(0, Assert.Single(statistics.Snapshot(Ticks(2000))).RxRateHz);
        Assert.Equal(3, Assert.Single(statistics.Snapshot(Ticks(10000))).RxCount);
    }

    [Fact]
    public void OutOfOrderConcurrentObservationsDoNotRegressLatestDataOrMakeNegativeIntervals()
    {
        var statistics = new CanTrafficStatistics();
        statistics.Observe(Entry(CanTrafficKind.Rx, 1, [1], 100));
        statistics.Observe(Entry(CanTrafficKind.Rx, 1, [3], 300));
        statistics.Observe(Entry(CanTrafficKind.Rx, 1, [2], 200));
        var row = Assert.Single(statistics.Snapshot(Ticks(300)));
        Assert.Equal("03", row.DataHex);
        Assert.Equal(Origin.AddMilliseconds(300), row.LastRxTime);
        Assert.Equal(100, row.LastRxIntervalMs);
        Assert.Equal(3, row.RxRateHz);
    }

    [Theory]
    [InlineData(0x680, "CANBoard 第1行")]
    [InlineData(0x687, "CANBoard 第1行")]
    [InlineData(0x6BF, "CANBoard 第8行")]
    [InlineData(0x6C0, "CANBoard 未配号板")]
    [InlineData(0x6C7, "CANBoard 未配号板")]
    [InlineData(0x18C, "CANopen 节点12 · TPDO1")]
    [InlineData(0x58C, "CANopen 节点12 · SDO 应答")]
    [InlineData(0x60C, "CANopen 节点12 · SDO 请求")]
    [InlineData(0x70C, "CANopen 节点12 · 心跳")]
    [InlineData(0x08C, "CANopen 节点12 · EMCY")]
    [InlineData(0, "CANopen NMT 广播")]
    [InlineData(0x80, "CANopen SYNC 广播")]
    [InlineData(0x100, "CANopen TIME 广播")]
    [InlineData(0x180, "未知")]
    [InlineData(0x580, "未知")]
    [InlineData(0x600, "未知")]
    [InlineData(0x6C8, "未知")]
    [InlineData(0x700, "未知")]
    [InlineData(0x780, "未知")]
    public void ClassifiesOnlyKnownStandardIdentifierRanges(uint id, string expectedPrefix)
    {
        var statistics = new CanTrafficStatistics();
        statistics.Observe(Entry(CanTrafficKind.Rx, id, [], 0));
        Assert.StartsWith(expectedPrefix, Assert.Single(statistics.Snapshot(Ticks(0))).NodeLabel);
    }

    [Fact]
    public void ConnectionAndManualResetClearCountsButDisconnectLeavesLastEvidenceVisible()
    {
        var statistics = new CanTrafficStatistics();
        statistics.Observe(Entry(CanTrafficKind.Rx, 0x701, [5], 1));
        statistics.Observe(Entry(CanTrafficKind.Disconnected, 0, [], 2));
        Assert.Single(statistics.Snapshot(Ticks(2)));
        statistics.Observe(Entry(CanTrafficKind.Connected, 0, [], 3));
        Assert.Empty(statistics.Snapshot(Ticks(3)));
        statistics.Observe(Entry(CanTrafficKind.Tx, 0x601, [1], 4));
        statistics.Reset();
        Assert.Empty(statistics.Snapshot(Ticks(4)));
    }

    [Fact]
    public void ConcurrentRxAndTxCountsRemainExact()
    {
        var statistics = new CanTrafficStatistics();
        Parallel.For(0, 5000, index => statistics.Observe(Entry(
            index % 2 == 0 ? CanTrafficKind.Rx : CanTrafficKind.Tx, 0x680, [(byte)index], index)));
        var row = Assert.Single(statistics.Snapshot(Ticks(5000)));
        Assert.Equal(2500, row.RxCount);
        Assert.Equal(2500, row.TxCount);
    }

    private static long Ticks(double milliseconds) => (long)Math.Round(milliseconds * Stopwatch.Frequency / 1000d);

    private static CanTrafficEntry Entry(CanTrafficKind kind, uint id, byte[] data, double milliseconds,
        bool extended = false, bool remote = false) => new(kind, Origin.AddMilliseconds(milliseconds),
            Ticks(milliseconds), "模拟设备", new(), new CanFrame(id, data, Extended: extended, Remote: remote));
}
