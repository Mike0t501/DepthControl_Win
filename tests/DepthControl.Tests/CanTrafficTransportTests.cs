using System.Collections.Concurrent;
using DepthControl.Can;
using DepthControl.Core;

namespace DepthControl.Tests;

public sealed class CanTrafficTransportTests
{
    [Fact]
    public async Task SimulationObservesAcceptedRequestBeforeItsSynchronousReply()
    {
        await using var transport = new SimulatedCanTransport();
        var entries = new ConcurrentQueue<CanTrafficEntry>();
        var replyWasAlreadyObserved = false;
        transport.TrafficObserved += entries.Enqueue;
        transport.FrameReceived += frame =>
        {
            if (frame.Id == 0x58B)
                replyWasAlreadyObserved = entries.Any(entry => entry.Kind == CanTrafficKind.Rx && entry.Frame?.Id == frame.Id);
        };
        var options = new CanConnectionOptions(2, 1, 250_000);
        await transport.ConnectAsync(options);
        await transport.SendAsync(CanOpenProtocol.Read(11, 0x6041));
        await transport.DisconnectAsync();

        var all = entries.ToArray();
        Assert.Equal(CanTrafficKind.Connected, all[0].Kind);
        Assert.Equal(CanTrafficKind.Disconnected, all[^1].Kind);
        var tx = Array.FindIndex(all, entry => entry.Kind == CanTrafficKind.Tx && entry.Frame?.Id == 0x60B);
        var rx = Array.FindIndex(all, entry => entry.Kind == CanTrafficKind.Rx && entry.Frame?.Id == 0x58B);
        Assert.True(tx > 0 && rx > tx);
        Assert.True(replyWasAlreadyObserved);
        Assert.All(all, entry =>
        {
            Assert.Equal("Simulation", entry.Backend);
            Assert.Equal(options, entry.Options);
            Assert.Null(entry.AdapterTimestampRaw);
            Assert.Null(entry.AdapterTimeFlag);
        });
    }

    [Fact]
    public async Task ThrowingTrafficObserverCannotInterruptOtherObserversOrCanReplies()
    {
        await using var transport = new SimulatedCanTransport();
        var entries = new ConcurrentQueue<CanTrafficEntry>();
        var frames = new ConcurrentQueue<CanFrame>();
        transport.TrafficObserved += _ => throw new InvalidOperationException("log observer failed");
        transport.TrafficObserved += entries.Enqueue;
        transport.FrameReceived += frames.Enqueue;

        await transport.ConnectAsync(new());
        await transport.SendAsync(CanOpenProtocol.Read(11, 0x6041));

        Assert.True(transport.IsConnected);
        Assert.Contains(entries, entry => entry.Kind == CanTrafficKind.Tx && entry.Frame?.Id == 0x60B);
        Assert.Contains(entries, entry => entry.Kind == CanTrafficKind.Rx && entry.Frame?.Id == 0x58B);
        Assert.Contains(frames, frame => frame.Id == 0x58B);
    }

    [Fact]
    public async Task TrafficSnapshotsDoNotSharePayloadsWithCallersOrReceiveSubscribers()
    {
        await using var transport = new SimulatedCanTransport();
        var entries = new ConcurrentQueue<CanTrafficEntry>();
        transport.TrafficObserved += entries.Enqueue;
        transport.FrameReceived += frame => Array.Fill(frame.Data, (byte)0xFF);
        await transport.ConnectAsync(new());

        var data = new byte[] { 0x12, 0x34 };
        await transport.SendAsync(new(0x123, data, Extended: true, Remote: true));
        Array.Fill(data, (byte)0xFF);
        await transport.SendAsync(CanOpenProtocol.Read(11, 0x6041));

        var tx = Assert.Single(entries, entry => entry.Kind == CanTrafficKind.Tx && entry.Frame?.Id == 0x123);
        Assert.Equal(new byte[] { 0x12, 0x34 }, tx.Frame!.Data);
        Assert.True(tx.Frame.Extended);
        Assert.True(tx.Frame.Remote);
        var rx = Assert.Single(entries, entry => entry.Kind == CanTrafficKind.Rx && entry.Frame?.Id == 0x58B);
        Assert.Equal(0x4B, rx.Frame!.Data[0]);
        Assert.Equal(0x41, rx.Frame.Data[1]);
    }

    [Fact]
    public async Task RejectedAndCancelledSimulationSendsNeverBecomeSuccessfulTx()
    {
        await using var transport = new SimulatedCanTransport();
        var entries = new ConcurrentQueue<CanTrafficEntry>();
        transport.TrafficObserved += entries.Enqueue;
        await Assert.ThrowsAsync<IOException>(() => transport.SendAsync(CanOpenProtocol.Read(11, 0x6041)));
        await transport.ConnectAsync(new(ListenOnly: true));
        await Assert.ThrowsAsync<InvalidOperationException>(() => transport.SendAsync(CanOpenProtocol.Read(11, 0x6041)));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => transport.SendAsync(new(0x800, [])));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transport.SendAsync(new(0x123, []), cancellation.Token));

        Assert.DoesNotContain(entries, entry => entry.Kind == CanTrafficKind.Tx);
        Assert.Equal(3, entries.Count(entry => entry.Kind == CanTrafficKind.TxFailed));
        Assert.Empty(transport.SentFrames);
    }

    [Fact]
    public async Task ExplicitDisconnectAndDisposePublishOneSessionEnd()
    {
        var transport = new SimulatedCanTransport();
        var entries = new ConcurrentQueue<CanTrafficEntry>();
        transport.TrafficObserved += entries.Enqueue;
        await transport.ConnectAsync(new());
        await transport.DisconnectAsync();
        await transport.DisconnectAsync();
        await transport.DisposeAsync();

        Assert.Single(entries, entry => entry.Kind == CanTrafficKind.Connected);
        Assert.Single(entries, entry => entry.Kind == CanTrafficKind.Disconnected);
        Assert.Equal(CanTrafficKind.Disconnected, entries.Last().Kind);
    }

    [Fact]
    public async Task InjectedFailureIsRecordedBeforeSessionEndAndReconnect()
    {
        await using var transport = new SimulatedCanTransport();
        var entries = new ConcurrentQueue<CanTrafficEntry>();
        transport.TrafficObserved += entries.Enqueue;
        await transport.ConnectAsync(new());
        transport.InjectDisconnect("unplugged");
        await transport.ConnectAsync(new());
        await transport.DisconnectAsync();

        var all = entries.Where(entry => entry.Kind is CanTrafficKind.Connected or CanTrafficKind.Disconnected or CanTrafficKind.Fault).ToArray();
        Assert.Equal(new[] { CanTrafficKind.Connected, CanTrafficKind.Fault, CanTrafficKind.Disconnected,
            CanTrafficKind.Connected, CanTrafficKind.Disconnected }, all.Select(entry => entry.Kind));
        Assert.Equal("unplugged", all[1].Message);
    }

    [Fact]
    public async Task InvalidGcanConnectionAndDisconnectedSendAreObservableWithoutOpeningHardware()
    {
        await using var transport = new GcanTransport();
        var entries = new ConcurrentQueue<CanTrafficEntry>();
        transport.TrafficObserved += entries.Enqueue;
        var invalidOptions = new CanConnectionOptions(Channel: 2);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => transport.ConnectAsync(invalidOptions));
        await Assert.ThrowsAsync<IOException>(() => transport.SendAsync(new(0x123, [1])));

        var fault = Assert.Single(entries, entry => entry.Kind == CanTrafficKind.Fault);
        Assert.Equal(invalidOptions, fault.Options);
        Assert.Single(entries, entry => entry.Kind == CanTrafficKind.TxFailed);
        Assert.DoesNotContain(entries, entry => entry.Kind is CanTrafficKind.Connected or CanTrafficKind.Tx);
        Assert.All(entries, entry => Assert.Equal("GCAN", entry.Backend));
    }
}
