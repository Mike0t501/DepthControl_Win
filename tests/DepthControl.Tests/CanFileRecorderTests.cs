using System.Diagnostics;
using System.Globalization;
using System.Text;
using DepthControl.Core;

namespace DepthControl.Tests;

public sealed class CanFileRecorderTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "DepthControl.Tests", Guid.NewGuid().ToString("N"));
    private static readonly CanConnectionOptions Options = new(3, 1, 250_000, true);
    private string FilePath(string name = "capture.csv") => Path.Combine(directory, name);

    [Fact]
    public async Task CapturesMoreThanUiBufferAndCompletesWithBomAndSessionMarkers()
    {
        var recorder = new CanFileRecorder();
        recorder.Start(FilePath());
        Assert.Equal(CanRecordingState.WaitingForConnection, recorder.Snapshot.State);
        Assert.EndsWith("capture.partial.csv", recorder.Snapshot.FilePath);
        recorder.Observe(Entry(CanTrafficKind.Connected));
        for (var i = 0; i < 6000; i++)
            recorder.Observe(Entry(CanTrafficKind.Rx, new CanFrame(0x18B, BitConverter.GetBytes(i))));
        await recorder.StopAsync();
        var snapshot = recorder.Snapshot;
        Assert.Equal(CanRecordingState.Completed, snapshot.State);
        Assert.Equal(6000, snapshot.ObservedFrames);
        Assert.Equal(snapshot.ObservedFrames, snapshot.WrittenFrames);
        Assert.Equal(FilePath(), snapshot.FilePath);
        Assert.False(File.Exists(FilePath("capture.partial.csv")));
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, File.ReadAllBytes(FilePath()).Take(3));
        var rows = ReadRows(FilePath());
        Assert.Equal("SessionStart", rows[0]["event"]);
        Assert.Equal("SessionEnd", rows[^1]["event"]);
        var frames = rows.Where(row => row["event"] == "Rx").ToList();
        Assert.Equal(6000, frames.Count);
        Assert.Equal(Convert.ToHexString(BitConverter.GetBytes(0)), frames[0]["data_hex"]);
        Assert.Equal(Convert.ToHexString(BitConverter.GetBytes(5999)), frames[^1]["data_hex"]);
        Assert.Equal(Enumerable.Range(1, rows.Count).Select(n => n.ToString(CultureInfo.InvariantCulture)), rows.Select(row => row["sequence"]));
    }

    [Fact]
    public async Task ReconnectStaysInSameSessionAndConnectionContextIsKnownBeforeStart()
    {
        var recorder = new CanFileRecorder();
        recorder.Observe(Entry(CanTrafficKind.Connected));
        recorder.Start(FilePath());
        Assert.Equal(CanRecordingState.Recording, recorder.Snapshot.State);
        recorder.Observe(Entry(CanTrafficKind.Rx, new CanFrame(0x001, [1])));
        recorder.Observe(Entry(CanTrafficKind.Disconnected));
        Assert.Equal(CanRecordingState.WaitingForConnection, recorder.Snapshot.State);
        recorder.Observe(Entry(CanTrafficKind.Connected));
        Assert.Equal(CanRecordingState.Recording, recorder.Snapshot.State);
        recorder.Observe(Entry(CanTrafficKind.Tx, new CanFrame(0x002, [2])));
        recorder.Observe(Entry(CanTrafficKind.Fault, message: "USB 断开"));
        Assert.Equal(CanRecordingState.WaitingForConnection, recorder.Snapshot.State);
        await recorder.StopAsync();
        var rows = ReadRows(FilePath());
        Assert.Single(rows, row => row["event"] == "SessionStart");
        Assert.Equal(new[] { "1", "2" }, rows.Where(row => row["event"] is "Rx" or "Tx").Select(row => row["connection_sequence"]));
        Assert.Equal(new[] { "Connected", "Disconnected", "Connected", "Fault" },
            rows.Where(row => row["event"] is "Connected" or "Disconnected" or "Fault").Select(row => row["event"]));
        Assert.All(rows, row =>
        {
            Assert.Equal("GCAN", row["backend"]);
            Assert.Equal("3", row["device_index"]);
            Assert.Equal("1", row["channel"]);
            Assert.Equal("250000", row["bitrate"]);
            Assert.Equal("true", row["listen_only"]);
        });
        Assert.Equal(2, recorder.Snapshot.WrittenFrames);
    }

    [Fact]
    public async Task KeepsHostOffsetMonotonicTimeHardwareFieldsAndRemoteExtendedFrames()
    {
        var recorder = new CanFileRecorder();
        recorder.Start(FilePath());
        var localTime = new DateTimeOffset(2026, 11, 15, 10, 20, 30, 456, TimeSpan.FromHours(8));
        var before = Entry(CanTrafficKind.Rx, new CanFrame(0x1ABCDEFF, [0, 1, 254, 255], Extended: true, Remote: true)) with
        {
            Time = localTime, AdapterTimestampRaw = uint.MaxValue, AdapterTimeFlag = 1
        };
        var after = Entry(CanTrafficKind.Tx, new CanFrame(0x000, [])) with
        {
            Time = localTime.AddMinutes(-1), MonotonicTicks = before.MonotonicTicks + Stopwatch.Frequency
        };
        recorder.Observe(before);
        recorder.Observe(after);
        recorder.Observe(Entry(CanTrafficKind.TxFailed, new CanFrame(0x7FF, [42]), message: "发送失败, \"保留\"\r\n错误详情"));
        await recorder.StopAsync();
        var rows = ReadRows(FilePath());
        var rx = Assert.Single(rows, row => row["event"] == "Rx");
        var tx = Assert.Single(rows, row => row["event"] == "Tx");
        Assert.Equal(localTime.ToString("O", CultureInfo.InvariantCulture), rx["host_time"]);
        Assert.Equal("0x1ABCDEFF", rx["can_id_hex"]);
        Assert.Equal("Extended", rx["frame_format"]);
        Assert.Equal("Remote", rx["frame_type"]);
        Assert.Equal("4", rx["dlc"]);
        Assert.Equal("", rx["data_hex"]); // RTR preserves requested DLC, but has no data payload.
        Assert.Equal(uint.MaxValue.ToString(CultureInfo.InvariantCulture), rx["adapter_timestamp_raw"]);
        Assert.Equal("1", rx["adapter_time_flag"]);
        Assert.Equal("0x000", tx["can_id_hex"]);
        Assert.Equal("", tx["data_hex"]);
        Assert.Equal("0", tx["dlc"]);
        Assert.Equal("", tx["adapter_timestamp_raw"]);
        Assert.Equal(1_000_000d, double.Parse(tx["relative_us"], CultureInfo.InvariantCulture) - double.Parse(rx["relative_us"], CultureInfo.InvariantCulture), 2);
        var failure = Assert.Single(rows, row => row["event"] == "TxFailed");
        Assert.Equal("TX_FAILED", failure["direction"]);
        Assert.Equal("发送失败, \"保留\"\r\n错误详情", failure["message"]);
        Assert.Equal(2, recorder.Snapshot.WrittenFrames);
    }

    [Fact]
    public async Task ConcurrentObserversAreOrderedWithoutLostFramesAndDataIsCopied()
    {
        var recorder = new CanFileRecorder();
        recorder.Start(FilePath());
        await Task.WhenAll(Enumerable.Range(0, 6).Select(worker => Task.Run(() =>
        {
            for (var i = 0; i < 1000; i++)
            {
                byte[] payload = [(byte)worker, (byte)i, (byte)(i >> 8)];
                recorder.Observe(Entry(i % 2 == 0 ? CanTrafficKind.Rx : CanTrafficKind.Tx, new CanFrame((uint)(0x100 + worker), payload)));
                Array.Fill<byte>(payload, 255);
            }
        })));
        await recorder.StopAsync();
        var rows = ReadRows(FilePath()).Where(row => row["event"] is "Rx" or "Tx").ToList();
        Assert.Equal(6000, rows.Count);
        Assert.DoesNotContain(rows, row => row["data_hex"] == "FFFFFF");
        Assert.Equal(6000, rows.Select(row => row["data_hex"]).Distinct().Count());
        Assert.Equal(6000, recorder.Snapshot.WrittenFrames);
    }

    [Fact]
    public async Task QueueOverflowStopsRecordingAndPreservesPartialFileAndPersistentError()
    {
        var opened = new TaskCompletionSource<ControlledWriter>(TaskCreationOptions.RunContinuationsAsynchronously);
        var recorder = new CanFileRecorder(queueCapacity: 2, writerFactory: path =>
        {
            var result = new ControlledWriter(path, block: true);
            opened.TrySetResult(result);
            return result;
        });
        recorder.Start(FilePath());
        var writer = await opened.Task.WaitAsync(TimeSpan.FromSeconds(10));
        recorder.Observe(Entry(CanTrafficKind.Rx, new CanFrame(1, [1])));
        await writer.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        recorder.Observe(Entry(CanTrafficKind.Rx, new CanFrame(2, [2])));
        recorder.Observe(Entry(CanTrafficKind.Rx, new CanFrame(3, [3])));
        recorder.Observe(Entry(CanTrafficKind.Rx, new CanFrame(4, [4])));
        Assert.Equal(CanRecordingState.Faulted, recorder.Snapshot.State);
        Assert.Contains("队列已满", recorder.Snapshot.Error);
        writer.Release.TrySetResult();
        await recorder.StopAsync();
        Assert.Equal(CanRecordingState.Faulted, recorder.Snapshot.State);
        Assert.Equal(4, recorder.Snapshot.ObservedFrames);
        Assert.Equal(3, recorder.Snapshot.WrittenFrames);
        Assert.False(File.Exists(FilePath()));
        Assert.True(File.Exists(recorder.Snapshot.FilePath));
        recorder.Observe(Entry(CanTrafficKind.Connected));
        recorder.Observe(Entry(CanTrafficKind.Rx, new CanFrame(5, [5])));
        Assert.Equal(CanRecordingState.Faulted, recorder.Snapshot.State);
        Assert.Equal(4, recorder.Snapshot.ObservedFrames);
        Assert.DoesNotContain(ReadRows(recorder.Snapshot.FilePath), row => row["event"] == "SessionEnd");
    }

    [Fact]
    public async Task StoppingWithFullQueueStillDrainsAndCompletesWithoutLosingFinalMarker()
    {
        var opened = new TaskCompletionSource<ControlledWriter>(TaskCreationOptions.RunContinuationsAsynchronously);
        var recorder = new CanFileRecorder(queueCapacity: 2, writerFactory: path =>
        {
            var result = new ControlledWriter(path, block: true);
            opened.TrySetResult(result);
            return result;
        });
        recorder.Start(FilePath());
        var writer = await opened.Task.WaitAsync(TimeSpan.FromSeconds(10));
        recorder.Observe(Entry(CanTrafficKind.Rx, new CanFrame(1, [1])));
        await writer.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Task stopped;
        try
        {
            recorder.Observe(Entry(CanTrafficKind.Rx, new CanFrame(2, [2])));
            recorder.Observe(Entry(CanTrafficKind.Rx, new CanFrame(3, [3])));
            stopped = recorder.StopAsync();
            Assert.Equal(CanRecordingState.Stopping, recorder.Snapshot.State);
            Assert.False(stopped.IsCompleted);
        }
        finally { writer.Release.TrySetResult(); }
        await stopped;
        Assert.Equal(CanRecordingState.Completed, recorder.Snapshot.State);
        Assert.Equal(3, recorder.Snapshot.WrittenFrames);
        Assert.Equal("SessionEnd", ReadRows(FilePath())[^1]["event"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiskWriteOrFlushFailureNeverEscapesObserverAndNeverProducesCompleteFile(bool failFlush)
    {
        var recorder = new CanFileRecorder(writerFactory: path => new ControlledWriter(path, failWrite: !failFlush, failFlush: failFlush),
            flushInterval: TimeSpan.FromMilliseconds(10));
        recorder.Start(FilePath());
        var exception = Record.Exception(() => recorder.Observe(Entry(CanTrafficKind.Rx, new CanFrame(1, [1]))));
        Assert.Null(exception);
        await recorder.StopAsync();
        Assert.Equal(CanRecordingState.Faulted, recorder.Snapshot.State);
        Assert.Contains("injected", recorder.Snapshot.Error);
        Assert.False(File.Exists(FilePath()));
        Assert.True(File.Exists(recorder.Snapshot.FilePath));
        string error = recorder.Snapshot.Error;
        await recorder.StopAsync();
        recorder.Observe(Entry(CanTrafficKind.Disconnected));
        Assert.Equal(error, recorder.Snapshot.Error);
        Assert.Equal(CanRecordingState.Faulted, recorder.Snapshot.State);
    }

    [Fact]
    public async Task IdleWriterFlushesRegularlyBeforeStopAndStopIsIdempotent()
    {
        var opened = new TaskCompletionSource<ControlledWriter>(TaskCreationOptions.RunContinuationsAsynchronously);
        var recorder = new CanFileRecorder(writerFactory: path =>
        {
            var result = new ControlledWriter(path);
            opened.TrySetResult(result);
            return result;
        }, flushInterval: TimeSpan.FromMilliseconds(10));
        recorder.Start(FilePath());
        var writer = await opened.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await writer.Flushed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(CanRecordingState.WaitingForConnection, recorder.Snapshot.State);
        await recorder.StopAsync();
        await recorder.StopAsync();
        var elapsed = recorder.Snapshot.Elapsed;
        Assert.Equal(CanRecordingState.Completed, recorder.Snapshot.State);
        Assert.Equal(2, ReadRows(FilePath()).Count);
        Assert.Equal(elapsed, recorder.Snapshot.Elapsed);
        recorder.Start(FilePath("next.csv"));
        await recorder.StopAsync();
        Assert.Equal(0, recorder.Snapshot.ObservedFrames);
        Assert.True(File.Exists(FilePath("next.csv")));
    }

    [Fact]
    public async Task SlowFileOpeningDoesNotBlockTransportCallbackAndKeepsEarlyFrames()
    {
        using var release = new ManualResetEventSlim();
        var opening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recorder = new CanFileRecorder(writerFactory: path =>
        {
            opening.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(10));
            return new ControlledWriter(path);
        });
        recorder.Start(FilePath());
        await opening.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            await Task.Run(() => recorder.Observe(Entry(CanTrafficKind.Rx, new CanFrame(0x321, [1, 2]))))
                .WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(1, recorder.Snapshot.ObservedFrames);
        }
        finally { release.Set(); }
        await recorder.StopAsync();
        Assert.Equal(CanRecordingState.Completed, recorder.Snapshot.State);
        Assert.Equal(1, recorder.Snapshot.WrittenFrames);
        Assert.Single(ReadRows(FilePath()), row => row["can_id_hex"] == "0x321");
    }

    [Theory]
    [InlineData("capture.csv")]
    [InlineData("capture.partial.csv")]
    public async Task ExistingCompleteOrPartialFileIsNeverOverwritten(string existingName)
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(FilePath(existingName), "keep original");
        var recorder = new CanFileRecorder();
        recorder.Start(FilePath());
        await recorder.StopAsync();
        Assert.Equal(CanRecordingState.Faulted, recorder.Snapshot.State);
        Assert.Equal("keep original", File.ReadAllText(FilePath(existingName)));
        Assert.Single(Directory.GetFiles(directory));
    }

    [Fact]
    public void PublishSnapshotsDataAndIsolatesFailingObservers()
    {
        CanTrafficEntry? received = null;
        byte[] bytes = [1, 2, 3];
        Action<CanTrafficEntry> observers = _ => throw new IOException("observer failed");
        observers += entry => Array.Fill<byte>(entry.Frame!.Data, 0);
        observers += entry => received = entry;
        CanTraffic.Publish(observers, CanTrafficKind.Rx, "GCAN", Options, new CanFrame(0x123, bytes), 42, 1, "raw");
        Array.Fill<byte>(bytes, 255);
        Assert.NotNull(received);
        Assert.Equal(new byte[] { 1, 2, 3 }, received.Frame!.Data);
        Assert.Equal(TimeSpan.Zero, received.Time.Offset);
        Assert.True(received.MonotonicTicks > 0);
        Assert.Equal(42u, received.AdapterTimestampRaw);
        Assert.Equal((byte)1, received.AdapterTimeFlag);
    }

    private static CanTrafficEntry Entry(CanTrafficKind kind, CanFrame? frame = null, string message = "") =>
        new(kind, DateTimeOffset.UtcNow, Stopwatch.GetTimestamp(), "GCAN", Options, frame, Message: message);

    private static List<Dictionary<string, string>> ReadRows(string path)
    {
        var records = new List<List<string>>();
        var fields = new List<string>();
        var field = new StringBuilder();
        bool quoted = false;
        var content = File.ReadAllText(path);
        for (var i = 0; i < content.Length; i++)
        {
            char ch = content[i];
            if (ch == '"')
            {
                if (quoted && i + 1 < content.Length && content[i + 1] == '"') { field.Append('"'); i++; }
                else quoted = !quoted;
            }
            else if (ch == ',' && !quoted) { fields.Add(field.ToString()); field.Clear(); }
            else if ((ch is '\r' or '\n') && !quoted)
            {
                if (ch == '\r' && i + 1 < content.Length && content[i + 1] == '\n') i++;
                fields.Add(field.ToString()); field.Clear(); records.Add(fields); fields = [];
            }
            else field.Append(ch);
        }
        if (field.Length > 0 || fields.Count > 0) { fields.Add(field.ToString()); records.Add(fields); }
        Assert.False(quoted);
        var header = records[0];
        return records.Skip(1).Select(row =>
        {
            Assert.Equal(header.Count, row.Count);
            return header.Zip(row).ToDictionary(pair => pair.First, pair => pair.Second);
        }).ToList();
    }

    private sealed class ControlledWriter : TextWriter
    {
        private readonly StreamWriter inner;
        private readonly bool block, failWrite, failFlush;
        private int flushCount;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Flushed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ControlledWriter(string path, bool block = false, bool failWrite = false, bool failFlush = false)
        {
            inner = new(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read), new UTF8Encoding(true));
            this.block = block; this.failWrite = failWrite; this.failFlush = failFlush;
        }
        public override Encoding Encoding => inner.Encoding;
        public override void WriteLine(string? value) => inner.WriteLine(value);
        public override void Flush() => inner.Flush();
        public override async Task WriteLineAsync(string? value)
        {
            Entered.TrySetResult();
            if (block) await Release.Task;
            if (failWrite) throw new IOException("injected write failure");
            await inner.WriteLineAsync(value);
        }
        public override async Task FlushAsync()
        {
            if (failFlush) throw new IOException("injected flush failure");
            await inner.FlushAsync();
            if (Interlocked.Increment(ref flushCount) >= 2) Flushed.TrySetResult();
        }
        public override ValueTask DisposeAsync() => inner.DisposeAsync();
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
    }

    public void Dispose()
    {
        string expectedRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "DepthControl.Tests")) + Path.DirectorySeparatorChar;
        string resolved = Path.GetFullPath(directory);
        if (resolved.StartsWith(expectedRoot, StringComparison.OrdinalIgnoreCase) && Directory.Exists(resolved))
            Directory.Delete(resolved, recursive: true);
    }
}
