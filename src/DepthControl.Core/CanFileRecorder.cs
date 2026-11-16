using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading.Channels;

namespace DepthControl.Core;

public enum CanRecordingState { Idle, WaitingForConnection, Recording, Stopping, Completed, Faulted }

public sealed record CanRecordingSnapshot(CanRecordingState State, string FilePath, string Error,
    long WrittenFrames, long ObservedFrames, TimeSpan Elapsed);

/// <summary>A bounded, non-blocking CAN observer with a single background CSV writer.</summary>
public sealed class CanFileRecorder
{
    private const string Header = "sequence,event,host_time,relative_us,connection_sequence,backend,device_index,channel,bitrate,listen_only,direction,can_id_hex,frame_format,frame_type,dlc,data_hex,adapter_timestamp_raw,adapter_time_flag,message";
    private readonly object gate = new();
    private readonly int queueCapacity;
    private readonly Func<string, TextWriter> writerFactory;
    private readonly TimeSpan flushInterval;
    private CanRecordingState state;
    private string filePath = "", error = "";
    private bool connected;
    private CanTrafficEntry? context;
    private Session? session;
    private Task worker = Task.CompletedTask;

    private sealed record Row(long Sequence, long ConnectionSequence, string Event, CanTrafficEntry Entry);

    private sealed class Session(string finalPath, string partialPath, Channel<Row> queue, long startTicks)
    {
        public readonly string FinalPath = finalPath;
        public readonly string PartialPath = partialPath;
        public readonly Channel<Row> Queue = queue;
        public readonly long StartTicks = startTicks;
        public readonly List<Row> StartRows = [];
        public long? EndTicks;
        public long Sequence;
        public long ConnectionSequence;
        public long WrittenFrames;
        public long ObservedFrames;
        public volatile bool Failed;
        public Row? EndRow;
    }

    // Injection is useful for validating disk failure and queue exhaustion without a CAN device.
    public CanFileRecorder(int queueCapacity = 65_536, Func<string, TextWriter>? writerFactory = null,
        TimeSpan? flushInterval = null)
    {
        if (queueCapacity < 1) throw new ArgumentOutOfRangeException(nameof(queueCapacity));
        this.queueCapacity = queueCapacity;
        this.writerFactory = writerFactory ?? OpenWriter;
        this.flushInterval = flushInterval ?? TimeSpan.FromSeconds(1);
        if (this.flushInterval <= TimeSpan.Zero || this.flushInterval.TotalMilliseconds > uint.MaxValue - 1)
            throw new ArgumentOutOfRangeException(nameof(flushInterval));
    }

    public CanRecordingSnapshot Snapshot
    {
        get
        {
            lock (gate)
            {
                var elapsed = session is null ? TimeSpan.Zero : Stopwatch.GetElapsedTime(session.StartTicks,
                    session.EndTicks ?? Stopwatch.GetTimestamp());
                return new(state, filePath, error, session?.WrittenFrames ?? 0,
                    session?.ObservedFrames ?? 0, elapsed);
            }
        }
    }

    public void Start(string finalPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(finalPath);
        lock (gate)
        {
            if (state is CanRecordingState.WaitingForConnection or CanRecordingState.Recording or CanRecordingState.Stopping || !worker.IsCompleted)
                throw new InvalidOperationException("当前记录尚未结束，请先停止记录并等待文件关闭。");
            session = null;
            error = "";
            try
            {
                var resolved = Path.GetFullPath(finalPath);
                var parent = Path.GetDirectoryName(resolved)!;
                filePath = resolved;
                var partial = Path.Combine(parent, Path.GetFileNameWithoutExtension(resolved) + ".partial" + Path.GetExtension(resolved));
                filePath = partial;
                var started = Stopwatch.GetTimestamp();
                var channel = Channel.CreateBounded<Row>(new BoundedChannelOptions(queueCapacity)
                {
                    FullMode = BoundedChannelFullMode.Wait, SingleReader = true,
                    SingleWriter = true, AllowSynchronousContinuations = false
                });
                var current = new Session(resolved, partial, channel, started)
                {
                    ConnectionSequence = connected ? 1 : 0
                };
                session = current;
                current.StartRows.Add(NewRow(current, "SessionStart", ContextAt(started, "手动开始记录")));
                if (connected)
                    current.StartRows.Add(NewRow(current, "Connected", ContextAt(started, "记录开始时 CAN 已连接")));
                state = connected ? CanRecordingState.Recording : CanRecordingState.WaitingForConnection;
                worker = Task.Run(() => WriteAsync(current));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                if (session is { } current)
                {
                    current.Failed = true;
                    current.EndTicks = Stopwatch.GetTimestamp();
                }
                state = CanRecordingState.Faulted;
                error = "无法开始 CAN 记录：" + ex.Message;
            }
        }
    }

    public void Observe(CanTrafficEntry entry)
    {
        // This method is called from transport callbacks. Never wait for queue space or disk I/O.
        lock (gate)
        {
            context = entry;
            switch (entry.Kind)
            {
                case CanTrafficKind.Connected: connected = true; break;
                case CanTrafficKind.Disconnected:
                case CanTrafficKind.Fault: connected = false; break;
            }
            if (session is not { } current || state is not (CanRecordingState.WaitingForConnection or CanRecordingState.Recording)) return;
            if (entry.Kind == CanTrafficKind.Connected) current.ConnectionSequence++;
            state = connected ? CanRecordingState.Recording : CanRecordingState.WaitingForConnection;
            if (IsFrame(entry)) current.ObservedFrames++;
            var captured = entry.Frame is null ? entry : entry with { Frame = entry.Frame with { Data = entry.Frame.Data.ToArray() } };
            if (!current.Queue.Writer.TryWrite(NewRow(current, entry.Kind.ToString(), captured)))
                FailLocked(current, "CAN 记录队列已满，已停止记录；未完成文件保留，不能视为完整总线记录。");
        }
    }

    public Task StopAsync()
    {
        lock (gate)
        {
            if (session is { } current && state is CanRecordingState.WaitingForConnection or CanRecordingState.Recording)
            {
                state = CanRecordingState.Stopping;
                var stopped = Stopwatch.GetTimestamp();
                current.EndTicks = stopped;
                // The final row is written after the queue drains, without needing queue capacity.
                current.EndRow = NewRow(current, "SessionEnd", ContextAt(stopped, "手动停止记录，队列已排空"));
                current.Queue.Writer.TryComplete();
            }
            return worker;
        }
    }

    private CanTrafficEntry ContextAt(long ticks, string message) => new(CanTrafficKind.Connected,
        DateTimeOffset.UtcNow, ticks, context?.Backend ?? "", context?.Options ?? new(), Message: message);

    private static Row NewRow(Session current, string name, CanTrafficEntry entry) =>
        new(++current.Sequence, current.ConnectionSequence, name, entry);

    private async Task WriteAsync(Session current)
    {
        TextWriter? writer = null;
        var disposed = false;
        try
        {
            // Opening and even the initial header flush happen outside the callback lock.
            if (File.Exists(current.FinalPath)) throw new IOException("目标日志已经存在，请选择新的文件名。");
            if (File.Exists(current.PartialPath)) throw new IOException("同名未完成日志已经存在，请保留原文件并选择新的文件名。");
            Directory.CreateDirectory(Path.GetDirectoryName(current.PartialPath)!);
            writer = writerFactory(current.PartialPath);
            writer.WriteLine(Header);
            foreach (var row in current.StartRows) writer.WriteLine(Format(current, row));
            await writer.FlushAsync().ConfigureAwait(false);
            using var timer = new PeriodicTimer(flushInterval);
            var readable = current.Queue.Reader.WaitToReadAsync().AsTask();
            var flush = timer.WaitForNextTickAsync().AsTask();
            while (true)
            {
                await Task.WhenAny(readable, flush).ConfigureAwait(false);
                if (flush.IsCompleted)
                {
                    if (!await flush.ConfigureAwait(false)) break;
                    await writer.FlushAsync().ConfigureAwait(false);
                    flush = timer.WaitForNextTickAsync().AsTask();
                }
                if (!readable.IsCompleted) continue;
                if (!await readable.ConfigureAwait(false)) break;
                // Limit each batch so continuous traffic does not starve periodic flushes.
                for (var count = 0; count < 1024 && current.Queue.Reader.TryRead(out var row); count++)
                {
                    await writer.WriteLineAsync(Format(current, row)).ConfigureAwait(false);
                    if (IsFrame(row.Entry)) lock (gate) current.WrittenFrames++;
                }
                readable = current.Queue.Reader.WaitToReadAsync().AsTask();
            }
            if (current.EndRow is { } ending && !current.Failed)
                await writer.WriteLineAsync(Format(current, ending)).ConfigureAwait(false);
            await writer.FlushAsync().ConfigureAwait(false);
            await writer.DisposeAsync().ConfigureAwait(false);
            disposed = true;
            if (!current.Failed)
            {
                File.Move(current.PartialPath, current.FinalPath, overwrite: false);
                lock (gate)
                {
                    filePath = current.FinalPath;
                    state = CanRecordingState.Completed;
                }
            }
        }
        catch (Exception ex)
        {
            lock (gate) FailLocked(current, writer is null
                ? "CAN 记录文件无法创建，请检查记录路径：" + ex.Message
                : "CAN 记录写入失败，未完成文件已保留：" + ex.Message);
        }
        finally
        {
            if (!disposed && writer is not null)
            {
                try { await writer.DisposeAsync().ConfigureAwait(false); }
                catch (Exception ex)
                {
                    lock (gate) FailLocked(current, "CAN 记录关闭失败，未完成文件已保留：" + ex.Message);
                }
            }
            // A failed writer has no use for its remaining in-memory backlog.
            while (current.Queue.Reader.TryRead(out _)) { }
        }
    }

    private void FailLocked(Session current, string message)
    {
        if (!current.Failed) error = message;
        current.Failed = true;
        current.EndTicks ??= Stopwatch.GetTimestamp();
        current.Queue.Writer.TryComplete();
        state = CanRecordingState.Faulted;
        filePath = current.PartialPath;
    }

    private static bool IsFrame(CanTrafficEntry entry) =>
        entry.Frame is not null && entry.Kind is CanTrafficKind.Rx or CanTrafficKind.Tx;

    private static TextWriter OpenWriter(string path) => new StreamWriter(
        new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 65_536,
            FileOptions.Asynchronous | FileOptions.SequentialScan), new UTF8Encoding(true), 65_536);

    private static string Format(Session current, Row row)
    {
        var entry = row.Entry;
        var frame = entry.Frame;
        var relative = Math.Max(0, Stopwatch.GetElapsedTime(current.StartTicks, entry.MonotonicTicks).TotalMicroseconds);
        var direction = entry.Kind switch
        {
            CanTrafficKind.Rx => "RX", CanTrafficKind.Tx => "TX", CanTrafficKind.TxFailed => "TX_FAILED", _ => ""
        };
        string[] fields =
        [
            row.Sequence.ToString(CultureInfo.InvariantCulture), row.Event,
            entry.Time.ToString("O", CultureInfo.InvariantCulture), relative.ToString("F3", CultureInfo.InvariantCulture),
            row.ConnectionSequence.ToString(CultureInfo.InvariantCulture), entry.Backend,
            entry.Options.DeviceIndex.ToString(CultureInfo.InvariantCulture), entry.Options.Channel.ToString(CultureInfo.InvariantCulture),
            entry.Options.Bitrate.ToString(CultureInfo.InvariantCulture), entry.Options.ListenOnly ? "true" : "false", direction,
            frame is null ? "" : "0x" + frame.Id.ToString(frame.Extended ? "X8" : "X3", CultureInfo.InvariantCulture),
            frame is null ? "" : frame.Extended ? "Extended" : "Standard",
            frame is null ? "" : frame.Remote ? "Remote" : "Data",
            frame?.Data.Length.ToString(CultureInfo.InvariantCulture) ?? "", frame is null || frame.Remote ? "" : Convert.ToHexString(frame.Data),
            entry.AdapterTimestampRaw?.ToString(CultureInfo.InvariantCulture) ?? "",
            entry.AdapterTimeFlag?.ToString(CultureInfo.InvariantCulture) ?? "", entry.Message
        ];
        return string.Join(',', fields.Select(Csv));
    }

    private static string Csv(string value) => value.IndexOfAny([',', '"', '\r', '\n']) < 0
        ? value : "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
}
