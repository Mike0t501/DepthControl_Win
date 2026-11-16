using System.Buffers.Binary;
using DepthControl.Core;

namespace DepthControl.Tests;

public sealed class DepthNodeServiceTests
{
    [Fact]
    public void ConstantVoltageStaysOnlineAndInfoCannotRefreshStaleStatus()
    {
        var can = new TestTransport(); long now = 100;
        using var service = new DepthNodeService(can, () => now);
        service.StartSession();
        can.Receive(Status(0x680, 1)); now = 2000;
        can.Receive(Status(0x680, 2));
        Assert.True(service.Snapshots[0].Online);
        now = 5001; can.Receive(Info(0x680, 5));
        Assert.False(service.Snapshots[0].Online);
        Assert.Equal(2000, service.Snapshots[0].LastStatusMs);
    }

    [Fact]
    public void SequenceRolloverDuplicatesLossAndSessionResetKeepDistinctHistories()
    {
        var can = new TestTransport(); long now = 100;
        using var service = new DepthNodeService(can, () => now);
        service.StartSession();
        can.Receive(Status(0x680, 255)); now++;
        can.Receive(Status(0x680, 0)); can.Receive(Status(0x680, 0)); now++;
        can.Receive(Status(0x680, 3));
        Assert.Equal(2, service.Snapshots[0].LostFrames);
        var samples = service.GetRecentSamples(0x680);
        Assert.Equal(3, samples.Count);
        Assert.True(samples[0].BreakBefore); Assert.False(samples[1].BreakBefore); Assert.True(samples[2].BreakBefore);
        service.StopSession(); service.StartSession();
        Assert.Empty(service.GetRecentSamples(0x680));
        Assert.False(service.Snapshots[0].Online);
    }

    [Fact]
    public void UptimeWrapIsNotResetButBootClearsCachedVoltageAndBreaksChart()
    {
        var can = new TestTransport(); long now = 100;
        using var service = new DepthNodeService(can, () => now);
        service.StartSession();
        can.Receive(Info(0x680, 65535)); can.Receive(Status(0x680, 10));
        now += 1000; can.Receive(Info(0x680, 0));
        Assert.Equal(2345.6, service.Snapshots[0].LatestMv);
        can.Receive(new CanFrame(0x680, [0x46, 1, 0, 0, 0, 0, 0, 0]));
        Assert.Null(service.Snapshots[0].LatestMv);
        can.Receive(Status(0x680, 0));
        Assert.True(service.GetRecentSamples(0x680)[^1].BreakBefore);
        Assert.Equal(0, service.Snapshots[0].LostFrames);
    }

    [Fact]
    public void VersionMismatchBlocksStatusAndMalformedAndServoFramesAreIgnored()
    {
        var can = new TestTransport();
        using var service = new DepthNodeService(can);
        service.StartSession();
        can.Receive(new CanFrame(0x683, [0x20, 1, 0, 0, 0, 0, 0, 0]));
        can.Receive(Status(0x680, 1));
        Assert.False(service.Snapshots[0].VersionCompatible);
        Assert.Null(service.Snapshots[0].LatestMv);
        can.Receive(Status(0x688, 1) with { Extended = true });
        can.Receive(Status(0x688, 1) with { Remote = true });
        can.Receive(new CanFrame(0x68A, [1, 2]));
        can.Receive(new CanFrame(0x18B, new byte[8]));
        Assert.False(service.Snapshots[1].Online);
        can.Receive(Status(0x6C0, 1));
        Assert.True(service.Snapshots[8].Online);
        Assert.False(service.Snapshots[7].Online);
    }

    [Fact]
    public void HistoryIsBoundedByTimeAndCountAndLogSubscribersCannotBreakTransactions()
    {
        var can = new TestTransport(); long now = 100;
        using var service = new DepthNodeService(can, () => now);
        service.StartSession();
        for (var i = 0; i < 6100; i++) { can.Receive(Status(0x680, (byte)i)); now++; }
        Assert.Equal(6000, service.GetRecentSamples(0x680).Count);
        now += 60_001;
        Assert.Empty(service.GetRecentSamples(0x680));
    }

    [Fact]
    public async Task ReadbackPreservesMissingParametersAndVersionUsesSpecialBuildByteOrder()
    {
        var can = new TestTransport();
        can.OnSend = frame =>
        {
            var request = DepthNodeProtocol.ParseReply(frame.Data)!;
            var data = frame.Data.ToArray();
            if (request.Command == 31) data = [31, 0, 0, 0, 0, 5, 1, 2];
            else if (request.Index == 0x2300 && request.SubIndex == 7) data[0] = 5;
            else BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), request.SubIndex == 9 ? 15u : 1u);
            can.Receive(new CanFrame(frame.Id - 1, data));
        };
        using var service = new DepthNodeService(can);
        service.StartSession();
        service.Log += _ => throw new InvalidOperationException("subscriber failed");
        var read = await service.ReadParametersAsync(0x680);
        Assert.Equal(17, read.Channel.Count);
        Assert.False(read.Channel.ContainsKey(7));
        Assert.Single(read.Errors);
        Assert.Equal("0.5.258", read.Version);
        Assert.Equal(20, service.Snapshots[0].ReportPeriodMs);
        Assert.NotNull(service.Snapshots[0].ConfigError);
    }

    [Fact]
    public async Task LostWriteAckIsReadVerifiedAndRejectedValueFails()
    {
        var can = new TestTransport(); uint actual = 50;
        can.OnSend = frame =>
        {
            var request = DepthNodeProtocol.ParseReply(frame.Data)!;
            if (request.Command == 2) { actual = request.Value; return; }
            var data = frame.Data.ToArray();
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), actual);
            can.Receive(new CanFrame(frame.Id - 1, data));
        };
        using var service = new DepthNodeService(can);
        service.StartSession();
        await service.WriteParametersAsync(0x680, new Dictionary<byte, uint> { [9] = 20 });
        Assert.Equal(20, service.Snapshots[0].ReportPeriodMs);
        can.OnSend = frame =>
        {
            var data = frame.Data.ToArray();
            if (data[0] == 2) return;
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), 20);
            can.Receive(new CanFrame(frame.Id - 1, data));
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.WriteParametersAsync(0x680,
            new Dictionary<byte, uint> { [9] = 30 }));
        Assert.NotNull(service.Snapshots[0].ConfigError);
    }

    [Fact]
    public async Task InfoMessageAndWrongTupleCannotCompleteFlashAndFailureIsExplicit()
    {
        var can = new TestTransport();
        can.OnSend = frame =>
        {
            can.Receive(new CanFrame(frame.Id - 1, [0x46, 2, 0, 0, 0, 0, 0, 0]));
            can.Receive(new CanFrame(frame.Id - 1, [30, 1, 3, 7, 1, 0, 0, 0]));
        };
        using var service = new DepthNodeService(can);
        service.StartSession();
        await Assert.ThrowsAsync<TimeoutException>(() => service.SaveFlashAsync(0x680));
        can.OnSend = frame => can.Receive(new CanFrame(frame.Id - 1, [30, 1, 3, 8, 0, 0, 0, 0]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SaveFlashAsync(0x680));
    }

    [Fact]
    public async Task StopCancelsPendingAndNon500KSessionCannotTransmit()
    {
        var can = new TestTransport();
        using var service = new DepthNodeService(can);
        service.StartSession();
        var read = service.ReadParametersAsync(0x680);
        service.StopSession();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        var count = can.Sent.Count;
        service.StartSession(250000);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ReadParametersAsync(0x680));
        Assert.Equal(count, can.Sent.Count);
        service.Dispose();
        Assert.True(can.IsConnected);
    }

    [Fact]
    public async Task OccupiedProvisionTargetIsRejectedBeforeAnyRequestIsSent()
    {
        var can = new TestTransport();
        using var service = new DepthNodeService(can);
        service.StartSession();
        var provision = service.ProvisionAsync(0);
        can.Receive(Status(0x680, 1));
        can.Receive(Status(0x6C0, 1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => provision);
        Assert.Empty(can.Sent);
    }

    [Fact]
    public async Task CancellationAfterAddressWriteReportsNewAddressWithoutSendingBurn()
    {
        var can = new TestTransport();
        using var service = new DepthNodeService(can);
        service.StartSession();
        using var cancellation = new CancellationTokenSource();
        can.OnSend = _ => cancellation.Cancel();
        var provision = service.ProvisionAsync(0, cancellation.Token);
        await Task.Delay(100);
        can.Receive(Status(0x6C0, 1));
        var error = await Assert.ThrowsAsync<DepthNodeProvisionException>(() => provision);
        Assert.Equal(0x680, error.ActualBaseId);
        Assert.IsAssignableFrom<OperationCanceledException>(error.InnerException);
        var sent = Assert.Single(can.Sent);
        Assert.Equal(0x6C1u, sent.Id);
        Assert.Equal(2, sent.Data[0]);
        Assert.DoesNotContain(can.Sent, frame => frame.Data[0] == 30);
    }

    private static CanFrame Status(int baseId, byte seq) => new((uint)(baseId + 2), [0xA0, 0x5B, 0xCC, 0x5B, 6, 0xD1, 0, seq]);
    private static CanFrame Info(int baseId, ushort uptime) => new((uint)(baseId + 3),
        [0x10, 1, (byte)uptime, (byte)(uptime >> 8), 0xE5, 0x0C, 35, 0]);

    private sealed class TestTransport : ICanTransport
    {
        public bool IsConnected { get; private set; } = true;
        public event Action<CanFrame>? FrameReceived;
        public event Action<string>? Faulted;
        public Action<CanFrame>? OnSend;
        public List<CanFrame> Sent { get; } = [];
        public Task ConnectAsync(CanConnectionOptions options, CancellationToken cancellationToken = default) { IsConnected = true; return Task.CompletedTask; }
        public Task SendAsync(CanFrame frame, CancellationToken cancellationToken = default)
        { cancellationToken.ThrowIfCancellationRequested(); Sent.Add(frame); OnSend?.Invoke(frame); return Task.CompletedTask; }
        public Task DisconnectAsync(CancellationToken cancellationToken = default) { IsConnected = false; return Task.CompletedTask; }
        public ValueTask DisposeAsync() { IsConnected = false; return ValueTask.CompletedTask; }
        public void Receive(CanFrame frame) => FrameReceived?.Invoke(frame);
        public void Fault(string message) => Faulted?.Invoke(message);
    }
}
