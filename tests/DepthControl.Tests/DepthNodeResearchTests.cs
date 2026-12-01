using System.Buffers.Binary;
using DepthControl.Can;
using DepthControl.Core;

namespace DepthControl.Tests;

public sealed class DepthNodeResearchTests
{
    [Fact]
    public async Task GeneralWritesAllowTimeoutButCannotStartResearch()
    {
        var can = new ResearchTransport();
        using var service = Active(can);
        await service.WriteParametersAsync(0x680, new Dictionary<byte, uint> { [11] = 0 });
        Assert.Equal(0u, Snapshot(service).ResearchTimeoutSeconds);
        var count = can.Sent.Count;
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => service.WriteParametersAsync(0x680,
            new Dictionary<byte, uint> { [11] = 5, [10] = 2 }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => service.WriteParametersAsync(0x680,
            new Dictionary<byte, uint> { [11] = 3601 }));
        Assert.Equal(count, can.Sent.Count);
    }

    [Theory]
    [InlineData((byte)1, 0u)]
    [InlineData((byte)2, 6u)]
    [InlineData((byte)3, 600u)]
    [InlineData((byte)4, 3600u)]
    public async Task StartWritesTimeoutBeforeModeAndAlwaysWritesSameMode(byte rate, uint timeout)
    {
        var can = new ResearchTransport();
        can.Set(0x680, 10, rate);
        using var service = Active(can);
        var result = await service.StartResearchAsync(0x680, rate, timeout);
        Assert.Equal(new DepthResearchStartResult(rate, timeout, true), result);
        var writes = can.Sent.Where(IsWrite).Select(Parse).ToArray();
        Assert.Equal(new byte[] { 11, 10 }, writes.Select(r => r.SubIndex));
        Assert.Equal(timeout, writes[0].Value);
        Assert.Equal((uint)rate, writes[1].Value);
        Assert.Equal(rate, Snapshot(service).ResearchRate);
        Assert.Equal(timeout, Snapshot(service).ResearchTimeoutSeconds);
        Assert.All(can.Sent, frame => Assert.Equal(0x681u, frame.Id));
    }

    [Fact]
    public async Task InvalidStartValuesDoNotTransmit()
    {
        var can = new ResearchTransport();
        using var service = Active(can);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => service.StartResearchAsync(0x680, 0, 6));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => service.StartResearchAsync(0x680, 5, 6));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => service.StartResearchAsync(0x680, 2, 3601));
        Assert.Empty(can.Sent);
    }

    [Theory]
    [InlineData(0x688)]
    [InlineData(0x6C0)]
    public async Task AnotherOnlineBoardOrFactoryResearchStreamBlocksAllWrites(int otherBase)
    {
        var can = new ResearchTransport();
        can.Set(otherBase, 10, 4);
        using var service = Active(can);
        can.Receive(Status(otherBase, 1, true));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartResearchAsync(0x680, 2, 6));
        Assert.Contains($"0x{otherBase:X3}", error.Message);
        Assert.DoesNotContain(can.Sent, IsWrite);
        Assert.Equal((uint)4, can.Get(otherBase, 10));
    }

    [Fact]
    public async Task RecentResearchOnBoardWithStaleStatusIsStillChecked()
    {
        var can = new ResearchTransport();
        long now = 100;
        using var service = Active(can, () => now);
        can.Set(0x688, 10, 2);
        can.Receive(Status(0x688, 1, true));
        now = 3200;
        can.Receive(new CanFrame(0x68C, new byte[8]));
        Assert.False(Snapshot(service, 0x688).Online);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartResearchAsync(0x680, 1, 6));
        Assert.DoesNotContain(can.Sent, IsWrite);
    }

    [Fact]
    public async Task UnreadableOtherBoardBlocksStartBeforeAnyWrite()
    {
        var can = new ResearchTransport { DropModeReadsFor = 0x688 };
        using var service = Active(can);
        can.Receive(Status(0x688, 1, false));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartResearchAsync(0x680, 2, 6));
        Assert.DoesNotContain(can.Sent, IsWrite);
    }

    [Fact]
    public async Task ConfirmedResearchBeforeFirstStatusBlocksStartingAnotherBoard()
    {
        var can = new ResearchTransport();
        using var service = Active(can);
        await service.StartResearchAsync(0x680, 2, 6);
        Assert.False(Snapshot(service).Online);
        var before = can.Sent.Count;
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartResearchAsync(0x688, 2, 6));
        Assert.Contains(can.Sent.Skip(before), frame => frame.Id == 0x681 && Parse(frame) is { Command: 1, SubIndex: 10 });
        Assert.DoesNotContain(can.Sent.Skip(before), IsWrite);
        Assert.Equal(0u, can.Get(0x688, 10));
    }

    [Fact]
    public async Task ConfirmedResearchRemainsGuardedAfterStatusExpiresAndDisplayedRateIsUnknown()
    {
        var can = new ResearchTransport();
        long now = 100;
        using var service = Active(can, () => now);
        can.Receive(Status(0x680, 1, true));
        await service.StartResearchAsync(0x680, 2, 6);
        now = 4000;
        Assert.False(Snapshot(service).Online);
        Assert.Null(Snapshot(service).ResearchRate);
        var before = can.Sent.Count;
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartResearchAsync(0x688, 2, 6));
        Assert.Contains(can.Sent.Skip(before), frame => frame.Id == 0x681 && Parse(frame) is { Command: 1, SubIndex: 10 });
        Assert.DoesNotContain(can.Sent.Skip(before), IsWrite);
    }

    [Fact]
    public async Task ActualReadZeroReleasesConfirmedResearchGuardAfterBoardAutomaticallyStops()
    {
        var can = new ResearchTransport();
        using var service = Active(can);
        await service.StartResearchAsync(0x680, 2, 1);
        can.Set(0x680, 10, 0);
        var before = can.Sent.Count;
        var result = await service.StartResearchAsync(0x688, 4, 6);
        Assert.True(result.WriteAcknowledged);
        Assert.Contains(can.Sent.Skip(before), frame => frame.Id == 0x681 && Parse(frame) is { Command: 1, SubIndex: 10 });
        Assert.Equal((byte)0, Snapshot(service).ResearchRate);
        Assert.Equal((byte)4, Snapshot(service, 0x688).ResearchRate);
        Assert.All(can.Sent.Skip(before).Where(IsWrite), frame => Assert.Equal(0x689u, frame.Id));
    }

    [Fact]
    public async Task LostModeAckDoesNotRetryOrClaimTimerRestartEvenForSameMode()
    {
        var can = new ResearchTransport { DropModeWriteAck = true };
        can.Set(0x680, 10, 2);
        using var service = Active(can);
        var result = await service.StartResearchAsync(0x680, 2, 6);
        Assert.False(result.WriteAcknowledged);
        Assert.Equal((byte)2, Snapshot(service).ResearchRate);
        Assert.Contains("重新计时未确认", Snapshot(service).ConfigError);
        Assert.Single(can.Sent, frame => IsWrite(frame) && Parse(frame).SubIndex == 10);
    }

    [Fact]
    public async Task FailedModeWritePreservesChangedTimeoutAndReadsActualPartialState()
    {
        var can = new ResearchTransport { IgnoreModeWrites = true };
        using var service = Active(can);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartResearchAsync(0x680, 2, 6));
        var actual = Snapshot(service);
        Assert.Equal((byte)0, actual.ResearchRate);
        Assert.Equal(6u, actual.ResearchTimeoutSeconds);
        Assert.Contains("不会自动撤销", actual.ConfigError);
        Assert.Equal(6u, can.Get(0x680, 11));
        Assert.Single(can.Sent, frame => IsWrite(frame) && Parse(frame).SubIndex == 10);
        Assert.DoesNotContain(can.Sent, frame => Parse(frame).Command == 30);
    }

    [Fact]
    public async Task StopNeedsNoPriorReadAndOnlyWritesModeZero()
    {
        var can = new ResearchTransport { DropModeWriteAck = true };
        can.Set(0x680, 10, 4);
        using var service = Active(can);
        await service.StopResearchAsync(0x680);
        var write = Assert.Single(can.Sent, IsWrite);
        Assert.Equal((byte)10, Parse(write).SubIndex);
        Assert.Equal(0u, Parse(write).Value);
        Assert.Equal((byte)0, Snapshot(service).ResearchRate);
        Assert.Equal(600u, can.Get(0x680, 11));
    }

    [Fact]
    public async Task IncompatibleInfoBetweenTimeoutAndModePreventsStartingStream()
    {
        var can = new ResearchTransport();
        using var service = Active(can);
        can.AfterReply = frame =>
        {
            var request = Parse(frame);
            if (request.Command == 1 && request.SubIndex == 11 && can.Get(0x680, 11) == 6)
                can.Receive(new CanFrame(0x683, [0x20, 1, 0, 0, 0, 0, 0, 0]));
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartResearchAsync(0x680, 2, 6));
        Assert.DoesNotContain(can.Sent, frame => IsWrite(frame) && Parse(frame).SubIndex == 10);
        Assert.Equal(6u, can.Get(0x680, 11));
    }

    [Fact]
    public async Task FreshStatusClearsModeAndFpsWhileDuplicateStatusDoesNot()
    {
        var can = new ResearchTransport();
        long now = 100;
        using var service = Active(can, () => now);
        can.Receive(Status(0x680, 1, true));
        await service.StartResearchAsync(0x680, 2, 6);
        can.Receive(new CanFrame(0x684, new byte[8]));
        can.Receive(Status(0x680, 1, false));
        Assert.Equal((byte)2, Snapshot(service).ResearchRate);
        Assert.Equal(1d, Snapshot(service).ResearchFps);
        now++;
        can.Receive(Status(0x680, 2, false));
        Assert.Equal((byte)0, Snapshot(service).ResearchRate);
        Assert.Equal(0d, Snapshot(service).ResearchFps);
        Assert.Equal(1, Snapshot(service).ResearchFrameCount);
        now++;
        can.Receive(Status(0x680, 3, true));
        Assert.Null(Snapshot(service).ResearchRate);
    }

    [Fact]
    public async Task ResearchCountersUseRollingSecondAndNeverKeepStaleStatusOnline()
    {
        var can = new ResearchTransport();
        long now = 100;
        using var service = Active(can, () => now);
        can.Receive(Status(0x680, 1, true));
        await service.StartResearchAsync(0x680, 2, 6);
        can.Receive(new CanFrame(0x684, new byte[8]));
        now = 500;
        can.Receive(new CanFrame(0x684, new byte[8]));
        now = 900;
        can.Receive(new CanFrame(0x684, new byte[8]));
        can.Receive(new CanFrame(0x684, new byte[8], Extended: true));
        can.Receive(new CanFrame(0x684, new byte[8], Remote: true));
        can.Receive(new CanFrame(0x684, new byte[7]));
        Assert.Equal(3, Snapshot(service).ResearchFrameCount);
        Assert.Equal(3d, Snapshot(service).ResearchFps);
        now = 1500;
        Assert.Equal(1d, Snapshot(service).ResearchFps);
        now = 3200;
        can.Receive(new CanFrame(0x684, new byte[8]));
        Assert.False(Snapshot(service).Online);
        Assert.Null(Snapshot(service).ResearchRate);
        Assert.Equal(0d, Snapshot(service).ResearchFps);
        Assert.Equal(4, Snapshot(service).ResearchFrameCount);
        Assert.Equal(now, Snapshot(service).LastResearchMs);
        can.Receive(new CanFrame(0x680, [0x46, 1, 0, 0, 0, 0, 0, 0]));
        Assert.Equal(0, Snapshot(service).ResearchFrameCount);
        Assert.Equal(0, Snapshot(service).LastResearchMs);
    }

    [Fact]
    public async Task DisconnectCancelsUncertainStartAndReconnectNeverReplaysMode()
    {
        var can = new ResearchTransport();
        using var service = Active(can);
        can.AfterWrite = frame =>
        {
            if (Parse(frame).SubIndex == 10) service.StopSession();
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.StartResearchAsync(0x680, 2, 0));
        Assert.False(service.IsActive);
        Assert.Null(Snapshot(service).ResearchRate);
        Assert.Null(Snapshot(service).ResearchTimeoutSeconds);
        Assert.Equal(2u, can.Get(0x680, 10));
        var count = can.Sent.Count;
        can.AfterWrite = null;
        service.StartSession();
        Assert.Equal(count, can.Sent.Count);
        var read = await service.ReadParametersAsync(0x680);
        Assert.Equal(2u, read.Channel[10]);
        Assert.Equal((byte)2, Snapshot(service).ResearchRate);
        Assert.DoesNotContain(can.Sent.Skip(count), IsWrite);
    }

    [Fact]
    public async Task IndependentSimulatorCoversAllRatesStopAutomaticCloseAndFlashPersistence()
    {
        await using var can = new SimulatedCanTransport();
        using var service = new DepthNodeService(can);
        await can.ConnectAsync(new());
        service.StartSession();
        await Until(() => service.Snapshots.Count(node => node.Online) == 8);
        for (byte rate = 1; rate <= 4; rate++)
        {
            var before = Snapshot(service).ResearchFrameCount;
            var result = await service.StartResearchAsync(0x680, rate, 0);
            Assert.True(result.WriteAcknowledged);
            await Until(() => Snapshot(service).ResearchFrameCount > before && Snapshot(service).ResearchFps > 0);
            await service.StopResearchAsync(0x680);
            await Until(() => Snapshot(service).ResearchRate == 0 && Snapshot(service).ResearchFps == 0);
        }
        await service.StartResearchAsync(0x680, 2, 1);
        await Until(() => (Snapshot(service).Flags & (byte)DepthNodeFlags.Research) != 0);
        await Until(() => Snapshot(service).ResearchRate == 0 && Snapshot(service).ResearchFps == 0, 2500);
        await service.SaveFlashAsync(0x680);
        await service.StartResearchAsync(0x680, 2, 6);
        can.RebootDepthNode(0x680);
        var restored = await service.ReadParametersAsync(0x680);
        Assert.Equal(0u, restored.Channel[10]);
        Assert.Equal(1u, restored.Channel[11]);
        Assert.All(can.SentFrames, frame => Assert.True(frame.Id is >= 0x681 and <= 0x6C1 && (frame.Id - 0x681) % 8 == 0));
        Assert.All(can.SentFrames.Where(IsWrite), frame => Assert.Equal(0x681u, frame.Id));
    }

    private static DepthNodeService Active(ResearchTransport can, Func<long>? now = null)
    {
        var service = new DepthNodeService(can, now);
        service.StartSession();
        return service;
    }
    private static DepthNodeSnapshot Snapshot(DepthNodeService service, int baseId = 0x680) =>
        service.Snapshots.Single(node => node.BaseId == baseId);
    private static DepthNodeProtocol.Reply Parse(CanFrame frame) => DepthNodeProtocol.ParseReply(frame.Data)!;
    private static bool IsWrite(CanFrame frame) => Parse(frame).Command == 2;
    private static CanFrame Status(int baseId, byte sequence, bool research) =>
        new((uint)(baseId + 2), [10, 0, 10, 0, 0, 0xD1, research ? (byte)32 : (byte)0, sequence]);
    private static async Task Until(Func<bool> predicate, int timeout = 2000)
    {
        var end = Environment.TickCount64 + timeout;
        while (!predicate())
        {
            if (Environment.TickCount64 > end) throw new TimeoutException("研究流未达到预期状态");
            await Task.Delay(10);
        }
    }

    private sealed class ResearchTransport : ICanTransport
    {
        private readonly Dictionary<(int BaseId, byte Sub), uint> _words = [];
        public bool IsConnected { get; private set; } = true;
        public event Action<CanFrame>? FrameReceived;
        public event Action<string>? Faulted { add { } remove { } }
        public List<CanFrame> Sent { get; } = [];
        public bool DropModeWriteAck { get; init; }
        public bool IgnoreModeWrites { get; init; }
        public int? DropModeReadsFor { get; init; }
        public Action<CanFrame>? AfterWrite { get; set; }
        public Action<CanFrame>? AfterReply { get; set; }
        public void Set(int baseId, byte sub, uint value) => _words[(baseId, sub)] = value;
        public uint Get(int baseId, byte sub) => _words.TryGetValue((baseId, sub), out var value) ? value
            : sub switch { 9 => 50u, 11 => 600u, _ => 0u };
        public void Receive(CanFrame frame) => FrameReceived?.Invoke(frame);
        public Task ConnectAsync(CanConnectionOptions options, CancellationToken cancellationToken = default)
        { IsConnected = true; return Task.CompletedTask; }
        public Task DisconnectAsync(CancellationToken cancellationToken = default)
        { IsConnected = false; return Task.CompletedTask; }
        public ValueTask DisposeAsync() { IsConnected = false; return ValueTask.CompletedTask; }
        public Task SendAsync(CanFrame frame, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Sent.Add(frame);
            var request = Parse(frame);
            var baseId = (int)frame.Id - 1;
            if (request.Command == 1 && request.SubIndex == 10 && DropModeReadsFor == baseId) return Task.CompletedTask;
            if (request.Command == 2)
            {
                if (request.SubIndex == 10 && IgnoreModeWrites) return Task.CompletedTask;
                Set(baseId, request.SubIndex, request.Value);
                AfterWrite?.Invoke(frame);
                if (request.SubIndex == 10 && DropModeWriteAck) return Task.CompletedTask;
            }
            var data = frame.Data.ToArray();
            if (request.Command is 1 or 2)
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), Get(baseId, request.SubIndex));
            Receive(new CanFrame((uint)baseId, data));
            AfterReply?.Invoke(frame);
            return Task.CompletedTask;
        }
    }
}
